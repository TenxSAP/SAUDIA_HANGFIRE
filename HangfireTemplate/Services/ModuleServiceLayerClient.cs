using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace HangfireTemplate.Services
{
    public sealed class SlHttpResult
    {
        public bool Ok { get; set; }
        public int HttpCode { get; set; }
        public string Body { get; set; } = string.Empty;
        public string ErrorMessage { get; set; } = string.Empty;
        public bool IsUncertain { get; set; }
        public ModuleErrorCategory Category { get; set; } = ModuleErrorCategory.None;
    }

    public static class ModuleServiceLayerClient
    {
        // Test hook: (method, url, jsonBody, cookie) => SlHttpResult
        internal static Func<string, string, string, string, SlHttpResult> RequestOverride;
        internal static Func<string, string, string, string, (bool Ok, string Cookie, string Error)> LoginOverride;

        static ModuleServiceLayerClient()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12 | SecurityProtocolType.Tls11;
            ServicePointManager.Expect100Continue = false;
        }

        public static (bool Ok, string Cookie, string Error) Login(string baseUrl, string companyDb, string userName, string password, int timeoutSec = 120)
        {
            if (LoginOverride != null) return LoginOverride(baseUrl, companyDb, userName, password);

            string cleanUrl = (baseUrl ?? string.Empty).Trim().TrimEnd('/') + "/Login";
            string payload = JsonConvert.SerializeObject(new { CompanyDB = companyDb, UserName = userName, Password = password });
            var res = SendRaw("POST", cleanUrl, payload, null, timeoutSec, out string setCookie);
            if (!res.Ok) return (false, string.Empty, res.ErrorMessage);
            return (!string.IsNullOrWhiteSpace(setCookie), setCookie, string.IsNullOrWhiteSpace(setCookie) ? "No session cookie returned." : string.Empty);
        }

        public static void Logout(string baseUrl, string cookie)
        {
            if (string.IsNullOrWhiteSpace(cookie)) return;
            try
            {
                if (RequestOverride != null)
                {
                    RequestOverride("POST", (baseUrl ?? "").TrimEnd('/') + "/Logout", "{}", cookie);
                    return;
                }
                SendRaw("POST", (baseUrl ?? "").TrimEnd('/') + "/Logout", "{}", cookie, 15, out _);
            }
            catch { }
        }

        public static SlHttpResult Send(string method, string baseUrl, string relativePath, string jsonBody, ref string cookie,
            string companyDb, string userName, string password, int timeoutSec = 120, Dictionary<string, string> extraHeaders = null)
        {
            string url = (baseUrl ?? string.Empty).Trim().TrimEnd('/') + "/" + (relativePath ?? string.Empty).TrimStart('/');
            if (string.IsNullOrWhiteSpace(cookie))
            {
                var lg = Login(baseUrl, companyDb, userName, password, timeoutSec);
                if (!lg.Ok)
                    return new SlHttpResult { Ok = false, HttpCode = 401, ErrorMessage = lg.Error, Category = ModuleErrorCategory.Authentication };
                cookie = lg.Cookie;
            }

            var res = RequestOverride != null
                ? RequestOverride(method, url, jsonBody, cookie)
                : SendRaw(method, url, jsonBody, cookie, timeoutSec, out _, extraHeaders);

            if (res.HttpCode == 401)
            {
                var lg2 = Login(baseUrl, companyDb, userName, password, timeoutSec);
                if (!lg2.Ok)
                    return new SlHttpResult { Ok = false, HttpCode = 401, ErrorMessage = lg2.Error, Category = ModuleErrorCategory.Authentication };
                cookie = lg2.Cookie;
                res = RequestOverride != null
                    ? RequestOverride(method, url, jsonBody, cookie)
                    : SendRaw(method, url, jsonBody, cookie, timeoutSec, out _, extraHeaders);
            }
            return res;
        }

        private static SlHttpResult SendRaw(string method, string url, string body, string cookie, int timeoutSec, out string setCookie, Dictionary<string, string> extraHeaders = null)
        {
            setCookie = string.Empty;
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = method;
                req.ContentType = "application/json";
                req.Accept = "application/json";
                req.Timeout = Math.Max(5000, timeoutSec * 1000);
                req.ReadWriteTimeout = req.Timeout;
                req.ServerCertificateValidationCallback = (_, __, ___, ____) => true;
                if (!string.IsNullOrWhiteSpace(cookie)) req.Headers.Add("Cookie", cookie);
                if (extraHeaders != null)
                {
                    foreach (var kv in extraHeaders) req.Headers[kv.Key] = kv.Value;
                }
                if (!string.IsNullOrEmpty(body) && !string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase))
                {
                    byte[] raw = Encoding.UTF8.GetBytes(body);
                    req.ContentLength = raw.Length;
                    using (var st = req.GetRequestStream()) st.Write(raw, 0, raw.Length);
                }

                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    setCookie = resp.Headers["Set-Cookie"] ?? string.Empty;
                    using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    {
                        return new SlHttpResult { Ok = true, HttpCode = (int)resp.StatusCode, Body = sr.ReadToEnd() };
                    }
                }
            }
            catch (WebException wex)
            {
                int code = 0;
                string errBody = string.Empty;
                if (wex.Response is HttpWebResponse hr)
                {
                    code = (int)hr.StatusCode;
                    try { using (var sr = new StreamReader(hr.GetResponseStream(), Encoding.UTF8)) errBody = sr.ReadToEnd(); } catch { }
                }
                bool isTimeout = wex.Status == WebExceptionStatus.Timeout
                    || wex.Status == WebExceptionStatus.ReceiveFailure
                    || wex.Status == WebExceptionStatus.ConnectionClosed
                    || code == 0 || code == 408 || code == 504;

                string parsed = ParseSlError(errBody, wex.Message);
                return new SlHttpResult
                {
                    Ok = false,
                    HttpCode = code,
                    Body = errBody,
                    ErrorMessage = TenXLogger.Redact(parsed),
                    IsUncertain = isTimeout,
                    Category = isTimeout ? ModuleErrorCategory.Timeout : (code == 401 ? ModuleErrorCategory.Authentication : ModuleErrorCategory.SapRejection)
                };
            }
            catch (Exception ex)
            {
                return new SlHttpResult
                {
                    Ok = false,
                    HttpCode = 0,
                    ErrorMessage = TenXLogger.Redact(ex.Message),
                    IsUncertain = true,
                    Category = ModuleErrorCategory.Unexpected
                };
            }
        }

        public static string ParseSlError(string json, string fallback)
        {
            if (string.IsNullOrWhiteSpace(json)) return fallback ?? string.Empty;
            try
            {
                var jo = JObject.Parse(json);
                string val = jo["error"]?["message"]?["value"]?.ToString();
                if (!string.IsNullOrWhiteSpace(val)) return val;
            }
            catch { }
            return json.Length > 300 ? json.Substring(0, 300) : json;
        }
    }
}
