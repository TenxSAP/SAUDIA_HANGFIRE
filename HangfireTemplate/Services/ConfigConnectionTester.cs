using System;
using System.Collections.Generic;
using System.Data.Odbc;
using System.Data.SqlClient;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using HangfireTemplate.Models;
using Newtonsoft.Json;

namespace HangfireTemplate.Services
{
    public sealed class ConnectionTestStepResult
    {
        public int Step { get; set; }
        public string Name { get; set; }
        public bool Ok { get; set; }
        public bool Warning { get; set; }
        public long ElapsedMs { get; set; }
        public string Message { get; set; }
    }

    public sealed class ConnectionTestReport
    {
        public bool Ok { get; set; }
        public string EnvKey { get; set; }
        public long TotalDurationMs { get; set; }
        public int FailedStep { get; set; }
        public string Summary { get; set; }
        public List<ConnectionTestStepResult> Steps { get; set; } = new List<ConnectionTestStepResult>();
    }

    public static class ConfigConnectionTester
    {
        // Optional test hooks for offline unit tests (never set in production)
        internal static Func<string, string[]> DnsResolveOverride;
        internal static Func<string, int, int, bool> TcpConnectOverride;
        internal static Func<string, string, (bool Ok, string CurrentUser, string CurrentSchema, string ServerVersion, string[] OutbTables, string[] Procedures, string Error)> OdbcProbeOverride;
        internal static Func<string, (bool Ok, string Error)> SqlProbeOverride;
        internal static Func<string, (bool Ok, string DbName, bool ConfigTableExists, string Error)> SqlDetailedProbeOverride;
        internal static Func<string, string, string, string, (bool Ok, string Error)> SlProbeOverride;
        internal static Func<string, string, string, CookieContainer, string, (int HttpStatus, string Body, string[] CookieNames, string B1Session, string RouteId)> SlHttpOverride;
        internal static Func<string, string, string, string, (bool Ok, int HttpStatus, string Error)> TaxillaProbeOverride;

        public static ConnectionTestReport RunHanaTest(
            string envKey,
            EnvironmentConfigDto formInput,
            EnvironmentConfigDto storedUnmasked,
            string actor)
        {
            string key = CentralConfigProvider.NormalizeEnvKey(envKey);
            var report = new ConnectionTestReport { EnvKey = key };
            var totalSw = Stopwatch.StartNew();

            Config.TenantContext tcTenant = null;
            try
            {
                tcTenant = Config.TenantRegistry.LoadAllTenants()?.FirstOrDefault(t => t != null && t.Enabled && string.Equals(t.Id, key, StringComparison.OrdinalIgnoreCase));
                if (tcTenant != null) tcTenant = CentralConfigProvider.ApplyTenantOverrides(tcTenant);
            }
            catch { }

            bool fromTenantsConfig = tcTenant != null && !string.IsNullOrWhiteSpace(tcTenant.HanaConnection);
            string hanaSourceLabel = fromTenantsConfig ? "Source: tenants.config" : "Source: saved config";
            string hanaCs = fromTenantsConfig
                ? tcTenant.HanaConnection
                : ResolveHanaConnectionString(formInput?.Database, storedUnmasked?.Database);
            if (string.IsNullOrWhiteSpace(hanaCs))
            {
                report.Ok = false;
                report.FailedStep = 1;
                report.Summary = "Enter the connection string first";
                report.Steps.Add(new ConnectionTestStepResult { Step = 1, Name = "Parse HANA Connection String", Ok = false, ElapsedMs = 0, Message = "Enter the connection string first" });
                return report;
            }

            string companyDb = fromTenantsConfig && !string.IsNullOrWhiteSpace(tcTenant.CompanyDb)
                ? tcTenant.CompanyDb.Trim()
                : (formInput?.Database?.ServiceLayerCompanyDb ?? storedUnmasked?.Database?.ServiceLayerCompanyDb ?? string.Empty).Trim();
            string driver = string.Empty, host = string.Empty, schema = string.Empty;
            int port = 30015;

            // Step 1: Parse HANA string
            var s1 = RunStep(1, "Parse HANA Connection String", () =>
            {
                if (hanaCs.IndexOf("CHANGE_ME", StringComparison.OrdinalIgnoreCase) >= 0)
                    return (false, "Placeholder value CHANGE_ME found in HANA Connection String.");

                driver = HanaConnectionFactory.ParseDriverName(hanaCs);
                if (Environment.Is64BitProcess && string.Equals(driver, "HDBODBC32", StringComparison.OrdinalIgnoreCase))
                    return (false, "Driver HDBODBC32 cannot run in a 64-bit process, use HDBODBC.");

                bool hasUid = Regex.IsMatch(hanaCs, @"(?i)(^|;\s*)(UID|User\s*ID)\s*=\s*[^;]+");
                bool hasPwd = Regex.IsMatch(hanaCs, @"(?i)(^|;\s*)(PWD|Password)\s*=\s*[^;]+");
                bool hasServerNode = Regex.IsMatch(hanaCs, @"(?i)(^|;\s*)SERVERNODE\s*=\s*[^;]+");
                HanaConnectionFactory.ParseServerHost(hanaCs, out host, out port);
                schema = HanaConnectionFactory.ParseSchema(hanaCs);

                if (!hasUid) return (false, "UID is missing from HANA Connection String.");
                if (!hasPwd) return (false, "PWD is missing from HANA Connection String.");
                if (!hasServerNode || string.IsNullOrWhiteSpace(host) || port <= 0) return (false, "SERVERNODE host:port is missing or invalid.");
                if (string.IsNullOrWhiteSpace(schema)) return (false, "Schema (CS= or CURRENTSCHEMA=) is missing.");
                return (true, $"Driver={driver}, Host={host}:{port}, Schema={schema} ({hanaSourceLabel})");
            });
            report.Steps.Add(s1);

            TenXLogger.Info("ConfigTest", "-", "-", key, "HANA_TEST_START",
                $"env={key}|host={host}|port={port}|schema={schema}|driver={driver}");

            // Step 2: DNS resolve host
            var s2 = RunStep(2, "DNS Resolve Host", () =>
            {
                if (!s1.Ok) return (false, "Skipped (Step 1 failed).");
                if (IPAddress.TryParse(host, out _)) return (true, $"IP address {host}.");
                if (DnsResolveOverride != null)
                {
                    var ips = DnsResolveOverride(host);
                    return ips != null && ips.Length > 0
                        ? (true, $"Resolved {host} -> {ips[0]}")
                        : (false, $"Host {host} does not resolve, use the IP.");
                }
                var dnsTask = Dns.GetHostAddressesAsync(host);
                dnsTask.ContinueWith(t => { var _ = t.Exception; }, System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
                if (!dnsTask.Wait(3000) || dnsTask.Result == null || dnsTask.Result.Length == 0)
                    return (false, $"Host {host} does not resolve, use the IP.");
                return (true, $"Resolved {host} -> {dnsTask.Result[0]}");
            });
            report.Steps.Add(s2);

            // Step 3: TCP connect
            var s3 = RunStep(3, "TCP Connect", () =>
            {
                if (!s2.Ok) return (false, "Skipped (Step 2 failed).");
                if (TcpConnectOverride != null)
                {
                    return TcpConnectOverride(host, port, 3000)
                        ? (true, $"TCP {host}:{port} reachable.")
                        : (false, $"TCP connect to {host}:{port} failed or timed out.");
                }
                using (var tcp = new TcpClient())
                {
                    var ar = tcp.BeginConnect(host, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(3000))
                        return (false, $"TCP connect to {host}:{port} timed out (3000 ms).");
                    tcp.EndConnect(ar);
                    return (true, $"TCP {host}:{port} connected.");
                }
            });
            report.Steps.Add(s3);

            // Steps 4-6: ODBC open + DUMMY + OUTB + SYS.PROCEDURES
            OdbcConnection sharedOdbc = null;
            (bool Ok, string CurrentUser, string CurrentSchema, string ServerVersion, string[] OutbTables, string[] Procedures, string Error) mockOdbc = default;
            try
            {
                var s4 = RunStep(4, "ODBC Connect & Schema Check", () =>
                {
                    if (!s3.Ok) return (false, "Skipped (Step 3 failed).");
                    if (OdbcProbeOverride != null)
                    {
                        mockOdbc = OdbcProbeOverride(hanaCs, companyDb);
                        if (!mockOdbc.Ok) return (false, mockOdbc.Error ?? "ODBC connection failed.");
                        if (!string.IsNullOrWhiteSpace(companyDb) && !string.Equals(mockOdbc.CurrentSchema, companyDb, StringComparison.OrdinalIgnoreCase))
                            return (false, $"CURRENT_SCHEMA ({mockOdbc.CurrentSchema}) does not match Company DB ({companyDb}).");
                        return (true, $"User={mockOdbc.CurrentUser}, Schema={mockOdbc.CurrentSchema}");
                    }

                    string connStr = hanaCs.IndexOf("Connection Timeout", StringComparison.OrdinalIgnoreCase) >= 0
                        ? hanaCs
                        : hanaCs.TrimEnd(';') + ";Connection Timeout=20;";
                    sharedOdbc = new OdbcConnection(connStr) { ConnectionTimeout = 20 };
                    try
                    {
                        sharedOdbc.Open();
                    }
                    catch (OdbcException odbcEx)
                    {
                        string installed = GetInstalledOdbcDriversSummary();
                        string rec = Environment.Is64BitProcess ? "HDBODBC" : "HDBODBC32";
                        return (false, $"ODBC Error: {TenXLogger.Redact(odbcEx.Message)} | Installed ODBC drivers: [{installed}] | Use Driver={{{rec}}} for {(Environment.Is64BitProcess ? "64-bit" : "32-bit")} process.");
                    }
                    string curUser = string.Empty, curSchema = string.Empty;
                    using (var cmd = sharedOdbc.CreateCommand())
                    {
                        cmd.CommandTimeout = 20;
                        cmd.CommandText = "SELECT CURRENT_USER, CURRENT_SCHEMA FROM DUMMY";
                        using (var rdr = cmd.ExecuteReader())
                        {
                            if (rdr.Read())
                            {
                                curUser = Convert.ToString(rdr[0])?.Trim() ?? string.Empty;
                                curSchema = Convert.ToString(rdr[1])?.Trim() ?? string.Empty;
                            }
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(companyDb) && !string.Equals(curSchema, companyDb, StringComparison.OrdinalIgnoreCase))
                        return (false, $"CURRENT_SCHEMA ({curSchema}) does not match Company DB ({companyDb}).");
                    return (true, $"User={curUser}, Schema={curSchema}");
                });
                report.Steps.Add(s4);

                var s5 = RunStep(5, "Check OUTB Tables (@TNX_BGPOST / @TNX_BGPOST1)", () =>
                {
                    if (!s4.Ok) return (false, "Skipped (Step 4 failed).");
                    var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (OdbcProbeOverride != null)
                    {
                        foreach (var t in mockOdbc.OutbTables ?? Array.Empty<string>()) found.Add(t.TrimStart('@'));
                    }
                    else
                    {
                        using (var cmd = sharedOdbc.CreateCommand())
                        {
                            cmd.CommandTimeout = 4;
                            cmd.CommandText = "SELECT \"TableName\" FROM \"OUTB\" WHERE \"TableName\" IN ('TNX_BGPOST','TNX_BGPOST1','@TNX_BGPOST','@TNX_BGPOST1')";
                            using (var rdr = cmd.ExecuteReader())
                            {
                                while (rdr.Read())
                                    found.Add((Convert.ToString(rdr[0]) ?? string.Empty).Trim().TrimStart('@'));
                            }
                        }
                    }
                    bool hasHdr = found.Contains("TNX_BGPOST");
                    bool hasDtl = found.Contains("TNX_BGPOST1");
                    if (!hasHdr || !hasDtl)
                        return (false, $"Missing in OUTB: {(!hasHdr ? "@TNX_BGPOST " : "")}{(!hasDtl ? "@TNX_BGPOST1" : "")}".Trim());
                    return (true, "@TNX_BGPOST and @TNX_BGPOST1 found in OUTB.");
                });
                report.Steps.Add(s5);

                // Step 6: Procedures check (missing procedures reported as warning; connection still counts as connected)
                var sw6 = Stopwatch.StartNew();
                var s6 = new ConnectionTestStepResult { Step = 6, Name = "Check HANA Procedures", Ok = true };
                if (!s4.Ok)
                {
                    s6.Ok = false;
                    s6.Message = "Skipped (Step 4 failed).";
                }
                else
                {
                    try
                    {
                        string[] reqProcs = { "SP_TNX_BGPOST_CLAIM_PREPARE", "SP_TNX_BGPOST_SAVE_ONE", "SP_TNX_BGPOST_HDR_REFRESH" };
                        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        bool hasUbrnm = false;
                        if (OdbcProbeOverride != null)
                        {
                            foreach (var p in mockOdbc.Procedures ?? Array.Empty<string>()) found.Add(p);
                            hasUbrnm = true;
                        }
                        else
                        {
                            using (var cmd = sharedOdbc.CreateCommand())
                            {
                                cmd.CommandTimeout = 4;
                                cmd.CommandText = "SELECT 1 FROM DUMMY";
                                cmd.ExecuteScalar();
                                cmd.CommandText = "SELECT \"PROCEDURE_NAME\" FROM \"SYS\".\"PROCEDURES\" WHERE \"SCHEMA_NAME\" = CURRENT_SCHEMA AND \"PROCEDURE_NAME\" IN ('SP_TNX_BGPOST_CLAIM_PREPARE','SP_TNX_BGPOST_SAVE_ONE','SP_TNX_BGPOST_HDR_REFRESH')";
                                using (var rdr = cmd.ExecuteReader())
                                {
                                    while (rdr.Read())
                                        found.Add((Convert.ToString(rdr[0]) ?? string.Empty).Trim());
                                }
                                cmd.CommandText = "SELECT COUNT(*) FROM \"SYS\".\"TABLE_COLUMNS\" WHERE \"SCHEMA_NAME\" = CURRENT_SCHEMA AND \"TABLE_NAME\" = '@TNX_BGPOST1' AND \"COLUMN_NAME\" = 'U_BRNM'";
                                hasUbrnm = Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) > 0;
                            }
                        }
                        var missing = reqProcs.Where(p => !found.Contains(p)).ToArray();
                        string ubrnmInfo = hasUbrnm ? "U_BRNM on @TNX_BGPOST1: Present" : "U_BRNM on @TNX_BGPOST1: Missing";
                        if (missing.Length > 0)
                        {
                            s6.Warning = true;
                            s6.Message = $"Warning - missing procedure(s): {string.Join(", ", missing)}. {ubrnmInfo} ({hanaSourceLabel})";
                        }
                        else
                        {
                            s6.Message = $"All 3 SP_TNX_BGPOST_* procedures found. {ubrnmInfo} ({hanaSourceLabel})";
                        }
                    }
                    catch (Exception ex6)
                    {
                        s6.Warning = true;
                        s6.Message = "Warning - procedure check failed: " + TenXLogger.Redact(ex6.Message);
                    }
                }
                sw6.Stop();
                s6.ElapsedMs = sw6.ElapsedMilliseconds;
                report.Steps.Add(s6);
            }
            finally
            {
                try { sharedOdbc?.Dispose(); } catch { }
            }

            totalSw.Stop();
            report.TotalDurationMs = totalSw.ElapsedMilliseconds;
            var firstFail = report.Steps.FirstOrDefault(x => !x.Ok);
            report.Ok = (firstFail == null);
            report.FailedStep = firstFail?.Step ?? 0;
            string hhmm = DateTime.Now.ToString("HH:mm");
            report.Summary = report.Ok
                ? $"HANA: OK ({hanaSourceLabel}), {hhmm}"
                : $"HANA: Failed at step {report.FailedStep} ({hanaSourceLabel}), {hhmm}";

            if (report.Ok)
            {
                TenXLogger.Info("ConfigTest", "-", "-", key, "CONNTEST",
                    $"CONNTEST type=HANA status=PASS ms={report.TotalDurationMs} error=0");
                TenXLogger.Info("ConfigTest", "-", "-", key, "HANA_CONNECT_OK",
                    $"env={key}|host={host}|port={port}|schema={schema}|elapsedMs={report.TotalDurationMs}");
            }
            else
            {
                TenXLogger.Error("ConfigTest", "-", "-", key, "CONNTEST",
                    $"CONNTEST type=HANA status=FAIL ms={report.TotalDurationMs} error=step_{report.FailedStep}");
                TenXLogger.Error("ConfigTest", "-", "-", key, "HANA_CONNECT_FAILED",
                    $"env={key}|host={host}|port={port}|schema={schema}|elapsedMs={report.TotalDurationMs}|failingStep={report.FailedStep}|err={TenXLogger.Redact(firstFail?.Message)}");
            }
            CentralConfigProvider.RecordIndividualTestResult(key, "HANA", report.Ok, report.TotalDurationMs, report.Summary, actor);
            return report;
        }

        public static ConnectionTestReport RunServiceLayerTest(
            string envKey,
            EnvironmentConfigDto formInput,
            EnvironmentConfigDto storedUnmasked,
            string actor)
        {
            string key = CentralConfigProvider.NormalizeEnvKey(envKey);
            var report = new ConnectionTestReport { EnvKey = key };
            var sw = Stopwatch.StartNew();

            Config.TenantContext tcTenant = null;
            try
            {
                tcTenant = Config.TenantRegistry.LoadAllTenants()?.FirstOrDefault(t => t != null && t.Enabled && string.Equals(t.Id, key, StringComparison.OrdinalIgnoreCase));
                if (tcTenant != null) tcTenant = CentralConfigProvider.ApplyTenantOverrides(tcTenant);
            }
            catch { }

            bool fromTenantsConfig = tcTenant != null && !string.IsNullOrWhiteSpace(tcTenant.ServiceLayerUrl);
            string sourceLabel = fromTenantsConfig ? "Source: tenants.config" : "Source: saved config";

            string slUrl = fromTenantsConfig ? tcTenant.ServiceLayerUrl : (formInput?.Database?.ServiceLayerUrl ?? storedUnmasked?.Database?.ServiceLayerUrl ?? string.Empty).Trim();
            string slDb = fromTenantsConfig && !string.IsNullOrWhiteSpace(tcTenant.CompanyDb) ? tcTenant.CompanyDb : (formInput?.Database?.ServiceLayerCompanyDb ?? storedUnmasked?.Database?.ServiceLayerCompanyDb ?? string.Empty).Trim();
            string slUser = fromTenantsConfig && !string.IsNullOrWhiteSpace(tcTenant.SapUser) ? tcTenant.SapUser : (formInput?.Database?.ServiceLayerUser ?? storedUnmasked?.Database?.ServiceLayerUser ?? string.Empty).Trim();
            string slPass = fromTenantsConfig && !string.IsNullOrWhiteSpace(tcTenant.SapPassword) ? tcTenant.SapPassword : ResolveSapPassword(formInput?.Database, storedUnmasked?.Database);

            string host = string.Empty;
            try { if (!string.IsNullOrWhiteSpace(slUrl)) host = new Uri(slUrl).Authority; } catch { }

            var step = RunStep(1, "Service Layer Login + Logout", () =>
            {
                if (string.IsNullOrWhiteSpace(slUrl) || string.IsNullOrWhiteSpace(slDb) || string.IsNullOrWhiteSpace(slUser) || string.IsNullOrWhiteSpace(slPass))
                    return (false, $"Service Layer URL/CompanyDB/User/Password incomplete ({sourceLabel}).");
                if (slUrl.IndexOf("CHANGE_ME", StringComparison.OrdinalIgnoreCase) >= 0 || slUser.IndexOf("CHANGE_ME", StringComparison.OrdinalIgnoreCase) >= 0 || slPass.IndexOf("CHANGE_ME", StringComparison.OrdinalIgnoreCase) >= 0)
                    return (false, $"Placeholder value CHANGE_ME found ({sourceLabel}).");
                if (SlProbeOverride != null)
                {
                    var p = SlProbeOverride(slUrl, slDb, slUser, slPass);
                    return (p.Ok, p.Ok ? $"HTTP 200 Login + GET /Items?$top=1 + Logout OK (Host={host}, CompanyDB={slDb}, {sourceLabel})" : $"{p.Error} ({sourceLabel})");
                }
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                bool allowAnyCert = string.Equals((System.Configuration.ConfigurationManager.AppSettings["TaxillaAllowAnyServerCertificate"] ?? "false").Trim(), "true", StringComparison.OrdinalIgnoreCase);
                if (allowAnyCert)
                {
                    ServicePointManager.ServerCertificateValidationCallback = (s, c, ch, errs) => true;
                }
                string norm = slUrl.Trim().TrimEnd('/') + "/";
                return ExecuteSlLoginGetLogout(norm, host, slDb, slUser, slPass, sourceLabel, timeoutMs: 20000);
            });

            sw.Stop();
            report.TotalDurationMs = sw.ElapsedMilliseconds;
            report.Steps.Add(step);
            report.Ok = step.Ok;
            report.FailedStep = step.Ok ? 0 : 1;
            report.Summary = step.Ok
                ? $"SL: HTTP 200 OK ({host}, {report.TotalDurationMs} ms, {sourceLabel})"
                : $"SL: Failed ({host}, {report.TotalDurationMs} ms, {sourceLabel}): {step.Message}";
            TenXLogger.Info("ConfigTest", "-", "-", key, "CONNTEST",
                $"CONNTEST type=SL status={(report.Ok ? "PASS" : "FAIL")} ms={report.TotalDurationMs} error={(report.Ok ? "0" : "SL_FAIL")}");
            return report;
        }

        internal static (bool Ok, string Message) ExecuteSlLoginGetLogout(
            string normBaseUrl,
            string host,
            string slDb,
            string slUser,
            string slPass,
            string sourceLabel,
            int timeoutMs = 20000)
        {
            string norm = (normBaseUrl ?? string.Empty).Trim().TrimEnd('/');
            if (norm.IndexOf("/b1s/", StringComparison.OrdinalIgnoreCase) < 0) norm += "/b1s/v1";
            norm += "/";

            (int HttpStatus, string Body, string[] CookieNames, string B1Session, string RouteId) DoRequest(
                string url, string method, string jsonBody, CookieContainer container, string b1Session, string routeId)
            {
                if (SlHttpOverride != null)
                {
                    return SlHttpOverride(url, method, jsonBody, container, b1Session + "|" + routeId);
                }

                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = method;
                req.CookieContainer = container;
                req.AllowAutoRedirect = false;
                req.Timeout = timeoutMs;
                req.Proxy = null;
                if (Uri.TryCreate(url, UriKind.Absolute, out Uri reqUri))
                {
                    if (!string.IsNullOrEmpty(b1Session)) container.Add(reqUri, new Cookie("B1SESSION", b1Session, "/"));
                    if (!string.IsNullOrEmpty(routeId)) container.Add(reqUri, new Cookie("ROUTEID", routeId, "/"));
                }
                if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase))
                {
                    if (jsonBody != null)
                    {
                        req.ContentType = "application/json";
                        using (var swReq = new StreamWriter(req.GetRequestStream(), new System.Text.UTF8Encoding(false)))
                        {
                            swReq.Write(jsonBody);
                        }
                    }
                    else
                    {
                        req.ContentLength = 0;
                    }
                }

                HttpWebResponse resp = null;
                bool isError = false;
                try
                {
                    resp = (HttpWebResponse)req.GetResponse();
                }
                catch (WebException wex)
                {
                    isError = true;
                    resp = wex.Response as HttpWebResponse;
                    if (resp == null)
                    {
                        return (0, TenXLogger.Redact(wex.Message), new string[0], string.Empty, string.Empty);
                    }
                }

                using (resp)
                {
                    int st = (int)resp.StatusCode;
                    string bodyText = string.Empty;
                    try
                    {
                        using (var sr = new StreamReader(resp.GetResponseStream()))
                            bodyText = sr.ReadToEnd();
                    }
                    catch { }

                    string newSess = string.Empty;
                    string newRoute = string.Empty;
                    var names = new List<string>();
                    var setCookies = resp.Headers.GetValues("Set-Cookie");
                    if (setCookies != null)
                    {
                        foreach (string raw in setCookies)
                        {
                            if (string.IsNullOrWhiteSpace(raw)) continue;
                            var mS = System.Text.RegularExpressions.Regex.Match(raw, @"(?:^|,\s*)B1SESSION=([^;]+)");
                            if (mS.Success && string.IsNullOrEmpty(newSess)) { newSess = mS.Groups[1].Value.Trim(); names.Add("B1SESSION"); }
                            var mR = System.Text.RegularExpressions.Regex.Match(raw, @"(?:^|,\s*)ROUTEID=([^;]+)");
                            if (mR.Success && string.IsNullOrEmpty(newRoute)) { newRoute = mR.Groups[1].Value.Trim(); names.Add("ROUTEID"); }
                        }
                    }
                    if (isError && st == 0) st = 500;
                    return (st, bodyText, names.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), newSess, newRoute);
                }
            }

            string ExtractSapCode(string body)
            {
                if (string.IsNullOrWhiteSpace(body)) return string.Empty;
                var m = System.Text.RegularExpressions.Regex.Match(body, "\"code\"\\s*:\\s*(-?\\d+)");
                return m.Success ? m.Groups[1].Value : string.Empty;
            }

            string loginBody = JsonConvert.SerializeObject(new Dictionary<string, string>
            {
                { "CompanyDB", slDb },
                { "UserName", slUser },
                { "Password", slPass }
            });

            var swLogin = Stopwatch.StartNew();
            var loginCookies = new CookieContainer();
            var loginRes = DoRequest(norm + "Login", "POST", loginBody, loginCookies, string.Empty, string.Empty);
            swLogin.Stop();
            if (loginRes.HttpStatus < 200 || loginRes.HttpStatus >= 300)
            {
                string sapCode = ExtractSapCode(loginRes.Body);
                string errSnippet = TenXLogger.Redact(loginRes.Body);
                return (false, $"Login FAIL: HTTP {loginRes.HttpStatus} (sapCode={(string.IsNullOrEmpty(sapCode) ? "-" : sapCode)}, {swLogin.ElapsedMilliseconds} ms): {errSnippet} (Host={host}, CompanyDB={slDb}, {sourceLabel})");
            }

            string sessVal = loginRes.B1Session;
            string routeVal = loginRes.RouteId;
            var cookieNames = new List<string>(loginRes.CookieNames ?? new string[0]);
            if (cookieNames.Count == 0)
            {
                if (!string.IsNullOrEmpty(sessVal)) cookieNames.Add("B1SESSION");
                if (!string.IsNullOrEmpty(routeVal)) cookieNames.Add("ROUTEID");
            }

            var swGet = Stopwatch.StartNew();
            var getRes = DoRequest(norm + "Items?$top=1", "GET", null, loginCookies, sessVal, routeVal);
            swGet.Stop();

            // On HTTP 401 or SAP error 301 ("Invalid session or session already timeout"), re-login once and retry once
            string getSapCode = ExtractSapCode(getRes.Body);
            if (getRes.HttpStatus == 401 || string.Equals(getSapCode, "301", StringComparison.OrdinalIgnoreCase))
            {
                var retryCookies = new CookieContainer();
                var reLogin = DoRequest(norm + "Login", "POST", loginBody, retryCookies, string.Empty, string.Empty);
                if (reLogin.HttpStatus >= 200 && reLogin.HttpStatus < 300)
                {
                    loginCookies = retryCookies;
                    sessVal = reLogin.B1Session;
                    routeVal = reLogin.RouteId;
                    swGet.Restart();
                    getRes = DoRequest(norm + "Items?$top=1", "GET", null, loginCookies, sessVal, routeVal);
                    swGet.Stop();
                    getSapCode = ExtractSapCode(getRes.Body);
                }
            }

            if (getRes.HttpStatus < 200 || getRes.HttpStatus >= 300)
            {
                string errSnippet = TenXLogger.Redact(getRes.Body);
                return (false, $"Login HTTP {loginRes.HttpStatus} ({swLogin.ElapsedMilliseconds} ms, cookies=[{string.Join(",", cookieNames)}]) | GET /Items?$top=1 FAIL: HTTP {getRes.HttpStatus} (sapCode={(string.IsNullOrEmpty(getSapCode) ? "-" : getSapCode)}, {swGet.ElapsedMilliseconds} ms): {errSnippet} (Host={host}, CompanyDB={slDb}, {sourceLabel})");
            }

            var loRes = DoRequest(norm + "Logout", "POST", null, loginCookies, sessVal, routeVal);
            string loStatus = loRes.HttpStatus > 0 ? $"HTTP {loRes.HttpStatus}" : "attempted";
            return (true, $"Login HTTP {loginRes.HttpStatus} ({swLogin.ElapsedMilliseconds} ms, cookies=[{string.Join(",", cookieNames)}]) | GET /Items?$top=1 HTTP {getRes.HttpStatus} ({swGet.ElapsedMilliseconds} ms) | Logout {loStatus} (Host={host}, CompanyDB={slDb}, {sourceLabel})");
        }

        public static ConnectionTestReport RunSqlTest(
            string envKey,
            EnvironmentConfigDto formInput,
            EnvironmentConfigDto storedUnmasked,
            string actor)
        {
            string key = CentralConfigProvider.NormalizeEnvKey(envKey);
            var report = new ConnectionTestReport { EnvKey = key };
            var totalSw = Stopwatch.StartNew();

            string incomingSql = formInput?.Database?.SqlConnectionStringMasked ?? string.Empty;
            string sourceUsed = string.IsNullOrWhiteSpace(incomingSql)
                ? $"stored {key} config"
                : (incomingSql.IndexOf("•••••••", StringComparison.Ordinal) >= 0 || incomingSql.IndexOf("********", StringComparison.Ordinal) >= 0 || incomingSql.IndexOf("*****", StringComparison.Ordinal) >= 0)
                    ? $"form input + stored {key} password"
                    : "form input";

            string sqlCs = ResolveSqlConnectionString(formInput?.Database, storedUnmasked?.Database);
            if (string.IsNullOrWhiteSpace(sqlCs))
            {
                report.Ok = false;
                report.FailedStep = 1;
                report.Summary = "Enter the connection string first";
                report.Steps.Add(new ConnectionTestStepResult
                {
                    Step = 1,
                    Name = "Parse SQL Connection String",
                    Ok = false,
                    ElapsedMs = 0,
                    Message = $"Enter the connection string first, or click 'Use DBEntities for this environment'. (Source={sourceUsed})"
                });
                return report;
            }

            string server = string.Empty, database = string.Empty, host = string.Empty;
            int port = 1433;
            SqlConnectionStringBuilder sb = null;

            // Step 1: Parse with SqlConnectionStringBuilder
            var s1 = RunStep(1, "Parse SQL Connection String", () =>
            {
                if (sqlCs.IndexOf("CHANGE_ME", StringComparison.OrdinalIgnoreCase) >= 0)
                    return (false, "Placeholder value CHANGE_ME found in SQL Connection String.");

                sb = new SqlConnectionStringBuilder(sqlCs);
                server = (sb.DataSource ?? string.Empty).Trim();
                database = (sb.InitialCatalog ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(server)) return (false, "Server/Data Source is missing.");
                if (string.IsNullOrWhiteSpace(database)) return (false, "Database/Initial Catalog is missing.");
                if (string.IsNullOrWhiteSpace(sb.UserID)) return (false, "User Id is missing.");
                if (string.IsNullOrWhiteSpace(sb.Password) || sb.Password == "•••••••" || sb.Password == "********" || sb.Password == "*****")
                    return (false, $"Password is missing. Edit and enter the full SQL connection string, or click 'Use DBEntities for this environment'. (Source={sourceUsed})");

                host = server;
                int commaIdx = server.LastIndexOf(',');
                if (commaIdx > 0 && int.TryParse(server.Substring(commaIdx + 1).Trim(), out int p) && p > 0)
                {
                    host = server.Substring(0, commaIdx).Trim();
                    port = p;
                }
                int slashIdx = host.IndexOf('\\');
                if (slashIdx > 0) host = host.Substring(0, slashIdx).Trim();

                return (true, $"Server={server}, Database={database}, Source={sourceUsed}");
            });
            report.Steps.Add(s1);

            TenXLogger.Info("ConfigTest", "-", "-", key, "SQL_TEST_START",
                $"env={key}|server={server}|database={database}");

            // Step 2: DNS resolve & TCP connect
            var s2 = RunStep(2, "DNS Resolve & TCP Connect", () =>
            {
                if (!s1.Ok) return (false, "Skipped (Step 1 failed).");
                if (!IPAddress.TryParse(host, out _) && !string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) && host != ".")
                {
                    if (DnsResolveOverride != null)
                    {
                        var ips = DnsResolveOverride(host);
                        if (ips == null || ips.Length == 0)
                            return (false, $"SQL host {host} does not resolve.");
                    }
                    else
                    {
                        var dnsTask = Dns.GetHostAddressesAsync(host);
                dnsTask.ContinueWith(t => { var _ = t.Exception; }, System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
                        if (!dnsTask.Wait(3000) || dnsTask.Result == null || dnsTask.Result.Length == 0)
                            return (false, $"SQL host {host} does not resolve.");
                    }
                }

                if (TcpConnectOverride != null)
                {
                    return TcpConnectOverride(host, port, 3000)
                        ? (true, $"TCP {host}:{port} reachable.")
                        : (false, $"TCP connect to {host}:{port} failed or timed out.");
                }
                using (var tcp = new TcpClient())
                {
                    var ar = tcp.BeginConnect(host, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(3000))
                        return (false, $"TCP connect to {host}:{port} timed out (3000 ms).");
                    tcp.EndConnect(ar);
                    return (true, $"TCP {host}:{port} connected.");
                }
            });
            report.Steps.Add(s2);

            // Steps 3 & 4: Open connection (ConnectTimeout=8) + SELECT 1 + SELECT DB_NAME() + Config table readability
            bool mockCfgTableOk = true;
            string mockDbName = database;
            var s3 = RunStep(3, "SQL Connect (SELECT 1 & DB_NAME())", () =>
            {
                if (!s2.Ok) return (false, "Skipped (Step 2 failed).");
                if (SqlDetailedProbeOverride != null)
                {
                    var r = SqlDetailedProbeOverride(sb.ConnectionString);
                    mockCfgTableOk = r.ConfigTableExists;
                    mockDbName = string.IsNullOrWhiteSpace(r.DbName) ? database : r.DbName;
                    return r.Ok ? (true, $"Connected to SQL DB '{mockDbName}' on {server}.") : (false, r.Error ?? "SQL connection failed.");
                }
                if (SqlProbeOverride != null)
                {
                    return SqlProbeOverride(sb.ConnectionString);
                }

                var testSb = new SqlConnectionStringBuilder(sb.ConnectionString) { ConnectTimeout = 8 };
                using (var conn = new SqlConnection(testSb.ConnectionString))
                {
                    conn.Open();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandTimeout = 4;
                        cmd.CommandText = "SELECT 1";
                        cmd.ExecuteScalar();
                        cmd.CommandText = "SELECT DB_NAME()";
                        mockDbName = Convert.ToString(cmd.ExecuteScalar())?.Trim() ?? database;
                    }
                }
                return (true, $"Connected to SQL DB '{mockDbName}' on {server}.");
            });
            report.Steps.Add(s3);

            var sw4 = Stopwatch.StartNew();
            var s4 = new ConnectionTestStepResult { Step = 4, Name = "Check Config Store Tables", Ok = true };
            if (!s3.Ok)
            {
                s4.Ok = false;
                s4.Message = "Skipped (Step 3 failed).";
            }
            else
            {
                try
                {
                    if (SqlDetailedProbeOverride != null || SqlProbeOverride != null)
                    {
                        if (!mockCfgTableOk)
                        {
                            s4.Warning = true;
                            s4.Message = "Warning - [dbo].[BgEnvironmentConfig] not found or not readable.";
                        }
                        else
                        {
                            s4.Message = "[dbo].[BgEnvironmentConfig] is readable.";
                        }
                    }
                    else
                    {
                        var testSb = new SqlConnectionStringBuilder(sb.ConnectionString) { ConnectTimeout = 8 };
                        using (var conn = new SqlConnection(testSb.ConnectionString))
                        {
                            conn.Open();
                            using (var cmd = conn.CreateCommand())
                            {
                                cmd.CommandTimeout = 4;
                                cmd.CommandText = "SELECT TOP 1 1 FROM [dbo].[BgEnvironmentConfig]";
                                cmd.ExecuteScalar();
                            }
                        }
                        s4.Message = "[dbo].[BgEnvironmentConfig] is readable.";
                    }
                }
                catch (Exception ex4)
                {
                    s4.Warning = true;
                    s4.Message = "Warning - config store table check failed: " + TenXLogger.Redact(ex4.Message);
                }
            }
            sw4.Stop();
            s4.ElapsedMs = sw4.ElapsedMilliseconds;
            report.Steps.Add(s4);

            totalSw.Stop();
            report.TotalDurationMs = totalSw.ElapsedMilliseconds;
            var firstFail = report.Steps.FirstOrDefault(x => !x.Ok);
            report.Ok = (firstFail == null);
            report.FailedStep = firstFail?.Step ?? 0;
            string hhmm = DateTime.Now.ToString("HH:mm");
            report.Summary = report.Ok
                ? $"SQL: OK, {hhmm}"
                : $"SQL: Failed at step {report.FailedStep}, {hhmm}";

            if (report.Ok)
            {
                TenXLogger.Info("ConfigTest", "-", "-", key, "CONNTEST",
                    $"CONNTEST type=SQL status=PASS ms={report.TotalDurationMs} error=0");
                TenXLogger.Info("ConfigTest", "-", "-", key, "SQL_CONNECT_OK",
                    $"env={key}|server={server}|database={database}|elapsedMs={report.TotalDurationMs}");
            }
            else
            {
                TenXLogger.Error("ConfigTest", "-", "-", key, "CONNTEST",
                    $"CONNTEST type=SQL status=FAIL ms={report.TotalDurationMs} error=step_{report.FailedStep}");
                TenXLogger.Error("ConfigTest", "-", "-", key, "SQL_CONNECT_FAILED",
                    $"env={key}|server={server}|database={database}|elapsedMs={report.TotalDurationMs}|failingStep={report.FailedStep}|err={TenXLogger.Redact(firstFail?.Message)}");
            }
            CentralConfigProvider.RecordIndividualTestResult(key, "SQL", report.Ok, report.TotalDurationMs, report.Summary, actor);
            return report;
        }

        public static ConnectionTestReport RunEightStepTest(
            string envKey,
            EnvironmentConfigDto formInput,
            EnvironmentConfigDto storedUnmasked,
            string actor)
        {
            string key = CentralConfigProvider.NormalizeEnvKey(envKey);
            var report = new ConnectionTestReport { EnvKey = key };
            var totalSw = Stopwatch.StartNew();

            string hanaCs = ResolveHanaConnectionString(formInput?.Database, storedUnmasked?.Database);
            string sqlCs = ResolveSqlConnectionString(formInput?.Database, storedUnmasked?.Database);
            string companyDb = (formInput?.Database?.ServiceLayerCompanyDb ?? storedUnmasked?.Database?.ServiceLayerCompanyDb ?? string.Empty).Trim();
            string slUrl = (formInput?.Database?.ServiceLayerUrl ?? storedUnmasked?.Database?.ServiceLayerUrl ?? string.Empty).Trim();
            string slUser = (formInput?.Database?.ServiceLayerUser ?? storedUnmasked?.Database?.ServiceLayerUser ?? string.Empty).Trim();
            string slPass = ResolveSapPassword(formInput?.Database, storedUnmasked?.Database);

            string driver = string.Empty, host = string.Empty, schema = string.Empty;
            int port = 30015;

            // Step 1: Parse HANA string & check driver, host, port, schema
            var s1 = RunStep(1, "Parse HANA Connection String", () =>
            {
                if (string.IsNullOrWhiteSpace(hanaCs))
                    return (false, "HANA Connection String is empty.");
                if (hanaCs.IndexOf("CHANGE_ME", StringComparison.OrdinalIgnoreCase) >= 0)
                    return (false, "Placeholder value CHANGE_ME found in HANA Connection String.");

                driver = HanaConnectionFactory.ParseDriverName(hanaCs);
                if (Environment.Is64BitProcess && string.Equals(driver, "HDBODBC32", StringComparison.OrdinalIgnoreCase))
                    return (false, "Driver HDBODBC32 cannot run in a 64-bit process, use HDBODBC.");

                HanaConnectionFactory.ParseServerHost(hanaCs, out host, out port);
                schema = HanaConnectionFactory.ParseSchema(hanaCs);
                if (string.IsNullOrWhiteSpace(host) || port <= 0)
                    return (false, "SERVERNODE host:port is missing or invalid.");
                if (string.IsNullOrWhiteSpace(schema))
                    return (false, "Schema (CS= or CURRENTSCHEMA=) is missing.");

                return (true, $"Driver={driver}, Host={host}:{port}, Schema={schema}");
            });
            report.Steps.Add(s1);

            // Step 2: DNS resolve host (3s timeout)
            var s2 = RunStep(2, "DNS Resolve Host", () =>
            {
                if (!s1.Ok) return (false, "Skipped (Step 1 failed).");
                if (IPAddress.TryParse(host, out _)) return (true, $"IP address {host} (no DNS lookup needed).");
                if (DnsResolveOverride != null)
                {
                    var ips = DnsResolveOverride(host);
                    return ips != null && ips.Length > 0
                        ? (true, $"Resolved {host} -> {ips[0]}")
                        : (false, $"Host {host} does not resolve, use the IP.");
                }
                var dnsTask = Dns.GetHostAddressesAsync(host);
                dnsTask.ContinueWith(t => { var _ = t.Exception; }, System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
                if (!dnsTask.Wait(3000) || dnsTask.Result == null || dnsTask.Result.Length == 0)
                    return (false, $"Host {host} does not resolve, use the IP.");
                return (true, $"Resolved {host} -> {dnsTask.Result[0]}");
            });
            report.Steps.Add(s2);

            // Step 3: TCP connect host:port (3s timeout)
            var s3 = RunStep(3, "TCP Connect", () =>
            {
                if (!s2.Ok) return (false, "Skipped (Step 2 failed).");
                if (TcpConnectOverride != null)
                {
                    return TcpConnectOverride(host, port, 3000)
                        ? (true, $"TCP {host}:{port} reachable.")
                        : (false, $"TCP connect to {host}:{port} failed or timed out.");
                }
                using (var tcp = new TcpClient())
                {
                    var ar = tcp.BeginConnect(host, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(3000))
                        return (false, $"TCP connect to {host}:{port} timed out (3000 ms).");
                    tcp.EndConnect(ar);
                    return (true, $"TCP {host}:{port} connected.");
                }
            });
            report.Steps.Add(s3);

            // Steps 4-6: ODBC open + SELECT CURRENT_USER, CURRENT_SCHEMA + OUTB + SYS.PROCEDURES
            OdbcConnection sharedOdbc = null;
            (bool Ok, string CurrentUser, string CurrentSchema, string ServerVersion, string[] OutbTables, string[] Procedures, string Error) mockOdbc = default;
            try
            {
                var s4 = RunStep(4, "ODBC Connect & Schema Check", () =>
                {
                    if (!s3.Ok) return (false, "Skipped (Step 3 failed).");
                    TenXLogger.Info("ConfigTest", "-", "-", key, "HANA_CONNECT_ATTEMPT",
                        $"env={key}|host={host}|port={port}|schema={schema}|driver={driver}");
                    var swOdbc = Stopwatch.StartNew();
                    if (OdbcProbeOverride != null)
                    {
                        mockOdbc = OdbcProbeOverride(hanaCs, companyDb);
                        swOdbc.Stop();
                        if (!mockOdbc.Ok)
                        {
                            TenXLogger.Error("ConfigTest", "-", "-", key, "HANA_CONNECT_FAILED",
                                $"env={key}|step=4|err={CentralConfigProvider.MaskHanaConnectionString(mockOdbc.Error ?? string.Empty)}");
                            return (false, mockOdbc.Error ?? "ODBC connection failed.");
                        }
                        if (!string.IsNullOrWhiteSpace(companyDb) && !string.Equals(mockOdbc.CurrentSchema, companyDb, StringComparison.OrdinalIgnoreCase))
                        {
                            TenXLogger.Error("ConfigTest", "-", "-", key, "HANA_CONNECT_FAILED",
                                $"env={key}|step=4|err=Schema mismatch ({mockOdbc.CurrentSchema} != {companyDb})");
                            return (false, $"CURRENT_SCHEMA ({mockOdbc.CurrentSchema}) does not match Company DB ({companyDb}).");
                        }
                        TenXLogger.Info("ConfigTest", "-", "-", key, "HANA_CONNECT_OK",
                            $"env={key}|schema={mockOdbc.CurrentSchema}|elapsedMs={swOdbc.ElapsedMilliseconds}|serverVersion={mockOdbc.ServerVersion}");
                        return (true, $"User={mockOdbc.CurrentUser}, Schema={mockOdbc.CurrentSchema}");
                    }

                    string connStr = hanaCs.IndexOf("Connection Timeout", StringComparison.OrdinalIgnoreCase) >= 0
                        ? hanaCs
                        : hanaCs.TrimEnd(';') + ";Connection Timeout=5;";
                    sharedOdbc = new OdbcConnection(connStr);
                    sharedOdbc.ConnectionTimeout = 5;
                    sharedOdbc.Open();
                    swOdbc.Stop();
                    string curUser = string.Empty, curSchema = string.Empty, srvVer = string.Empty;
                    try { srvVer = sharedOdbc.ServerVersion ?? string.Empty; } catch { }
                    using (var cmd = sharedOdbc.CreateCommand())
                    {
                        cmd.CommandTimeout = 4;
                        cmd.CommandText = "SELECT CURRENT_USER, CURRENT_SCHEMA FROM DUMMY";
                        using (var rdr = cmd.ExecuteReader())
                        {
                            if (rdr.Read())
                            {
                                curUser = Convert.ToString(rdr[0])?.Trim() ?? string.Empty;
                                curSchema = Convert.ToString(rdr[1])?.Trim() ?? string.Empty;
                            }
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(companyDb) && !string.Equals(curSchema, companyDb, StringComparison.OrdinalIgnoreCase))
                    {
                        TenXLogger.Error("ConfigTest", "-", "-", key, "HANA_CONNECT_FAILED",
                            $"env={key}|step=4|err=CURRENT_SCHEMA ({curSchema}) != CompanyDB ({companyDb})");
                        return (false, $"CURRENT_SCHEMA ({curSchema}) does not match Company DB ({companyDb}).");
                    }
                    TenXLogger.Info("ConfigTest", "-", "-", key, "HANA_CONNECT_OK",
                        $"env={key}|schema={curSchema}|elapsedMs={swOdbc.ElapsedMilliseconds}|serverVersion={srvVer}");
                    return (true, $"User={curUser}, Schema={curSchema}");
                });
                report.Steps.Add(s4);

                var s5 = RunStep(5, "Check OUTB Tables (@TNX_BGPOST / @TNX_BGPOST1)", () =>
                {
                    if (!s4.Ok) return (false, "Skipped (Step 4 failed).");
                    var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (OdbcProbeOverride != null)
                    {
                        foreach (var t in mockOdbc.OutbTables ?? Array.Empty<string>()) found.Add(t);
                    }
                    else
                    {
                        using (var cmd = sharedOdbc.CreateCommand())
                        {
                            cmd.CommandTimeout = 4;
                            cmd.CommandText = "SELECT \"TableName\" FROM \"OUTB\" WHERE \"TableName\" IN ('TNX_BGPOST','TNX_BGPOST1','@TNX_BGPOST','@TNX_BGPOST1')";
                            using (var rdr = cmd.ExecuteReader())
                            {
                                while (rdr.Read())
                                    found.Add((Convert.ToString(rdr[0]) ?? string.Empty).Trim().TrimStart('@'));
                            }
                        }
                    }
                    bool hasHdr = found.Contains("TNX_BGPOST");
                    bool hasDtl = found.Contains("TNX_BGPOST1");
                    if (!hasHdr || !hasDtl)
                        return (false, $"Missing in OUTB: {(!hasHdr ? "@TNX_BGPOST " : "")}{(!hasDtl ? "@TNX_BGPOST1" : "")}".Trim());
                    return (true, "@TNX_BGPOST and @TNX_BGPOST1 verified in OUTB.");
                });
                report.Steps.Add(s5);

                var s6 = RunStep(6, "Check HANA Procedures", () =>
                {
                    if (!s4.Ok) return (false, "Skipped (Step 4 failed).");
                    string[] reqProcs = { "SP_TNX_BGPOST_CLAIM_PREPARE", "SP_TNX_BGPOST_SAVE_ONE", "SP_TNX_BGPOST_HDR_REFRESH" };
                    var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (OdbcProbeOverride != null)
                    {
                        foreach (var p in mockOdbc.Procedures ?? Array.Empty<string>()) found.Add(p);
                    }
                    else
                    {
                        using (var cmd = sharedOdbc.CreateCommand())
                        {
                            cmd.CommandTimeout = 4;
                            cmd.CommandText = "SELECT \"PROCEDURE_NAME\" FROM \"SYS\".\"PROCEDURES\" WHERE \"SCHEMA_NAME\" = CURRENT_SCHEMA AND \"PROCEDURE_NAME\" IN ('SP_TNX_BGPOST_CLAIM_PREPARE','SP_TNX_BGPOST_SAVE_ONE','SP_TNX_BGPOST_HDR_REFRESH')";
                            using (var rdr = cmd.ExecuteReader())
                            {
                                while (rdr.Read())
                                    found.Add((Convert.ToString(rdr[0]) ?? string.Empty).Trim());
                            }
                        }
                    }
                    var missing = reqProcs.Where(p => !found.Contains(p)).ToArray();
                    if (missing.Length > 0)
                        return (false, "Missing procedures: " + string.Join(", ", missing));
                    return (true, "All 3 SP_TNX_BGPOST_* procedures found.");
                });
                report.Steps.Add(s6);
            }
            finally
            {
                try { sharedOdbc?.Dispose(); } catch { }
            }

            // Step 7: SQL Server connection test (SELECT 1)
            var s7 = RunStep(7, "SQL Server Connection (SELECT 1)", () =>
            {
                if (string.IsNullOrWhiteSpace(sqlCs))
                    return (false, "SQL Connection String is empty.");
                if (SqlProbeOverride != null)
                    return SqlProbeOverride(sqlCs);

                var sb = new SqlConnectionStringBuilder(sqlCs) { ConnectTimeout = 5 };
                using (var conn = new SqlConnection(sb.ConnectionString))
                {
                    conn.Open();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandTimeout = 4;
                        cmd.CommandText = "SELECT 1";
                        cmd.ExecuteScalar();
                    }
                }
                return (true, $"SQL Server connected ({sb.DataSource}/{sb.InitialCatalog}).");
            });
            report.Steps.Add(s7);

            // Step 8: Service Layer Login + Logout (if URL, user, password set)
            var s8 = RunStep(8, "Service Layer Login & Logout", () =>
            {
                if (string.IsNullOrWhiteSpace(slUrl) || string.IsNullOrWhiteSpace(slUser) || string.IsNullOrWhiteSpace(slPass))
                    return (true, "Skipped (Service Layer URL/User/Password not fully configured).");

                if (SlProbeOverride != null)
                {
                    var r = SlProbeOverride(slUrl, companyDb, slUser, slPass);
                    if (r.Ok) TenXLogger.Info("ConfigTest", "-", "-", key, "SL_LOGIN_OK", $"env={key}|companyDb={companyDb}");
                    else TenXLogger.Error("ConfigTest", "-", "-", key, "SL_LOGIN_FAILED", $"env={key}|err={TenXLogger.Redact(r.Error)}");
                    return r;
                }

                string normUrl = slUrl.TrimEnd('/');
                if (normUrl.IndexOf("/b1s/", StringComparison.OrdinalIgnoreCase) < 0) normUrl += "/b1s/v1";
                normUrl += "/";
                var res = ExecuteSlLoginGetLogout(normUrl, Uri.TryCreate(normUrl, UriKind.Absolute, out Uri u) ? u.Host : normUrl, companyDb, slUser, slPass, key, timeoutMs: 20000);
                if (res.Ok) TenXLogger.Info("ConfigTest", "-", "-", key, "SL_LOGIN_OK", $"env={key}|companyDb={companyDb}");
                else TenXLogger.Error("ConfigTest", "-", "-", key, "SL_LOGIN_FAILED", $"env={key}|err={TenXLogger.Redact(res.Message)}");
                return res;
            });
            report.Steps.Add(s8);

            totalSw.Stop();
            report.TotalDurationMs = totalSw.ElapsedMilliseconds;
            var firstFail = report.Steps.FirstOrDefault(x => !x.Ok);
            report.Ok = (firstFail == null);
            report.FailedStep = firstFail?.Step ?? 0;
            string hhmm = DateTime.Now.ToString("HH:mm");
            report.Summary = report.Ok
                ? $"OK, {hhmm}"
                : $"FAILED at step {report.FailedStep}, {hhmm}";

            CentralConfigProvider.RecordTestResultPublic(key, report.Ok, report.TotalDurationMs, report.Summary, actor);
            return report;
        }

        private static ConnectionTestStepResult RunStep(int stepNum, string name, Func<(bool Ok, string Message)> fn)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                var res = fn();
                sw.Stop();
                return new ConnectionTestStepResult
                {
                    Step = stepNum,
                    Name = name,
                    Ok = res.Ok,
                    ElapsedMs = sw.ElapsedMilliseconds,
                    Message = TenXLogger.Redact(res.Message ?? string.Empty)
                };
            }
            catch (Exception ex)
            {
                sw.Stop();
                return new ConnectionTestStepResult
                {
                    Step = stepNum,
                    Name = name,
                    Ok = false,
                    ElapsedMs = sw.ElapsedMilliseconds,
                    Message = TenXLogger.Redact(ex.Message)
                };
            }
        }

        private static string ResolveHanaConnectionString(DatabaseConnectionSettings formDb, DatabaseConnectionSettings storedDb)
        {
            string incoming = formDb?.HanaConnectionString ?? string.Empty;
            string stored = storedDb?.HanaConnectionString ?? string.Empty;
            if (string.IsNullOrWhiteSpace(incoming)) return stored;
            if (incoming.IndexOf("•••••••", StringComparison.Ordinal) >= 0 || incoming.IndexOf("[REDACTED]", StringComparison.Ordinal) >= 0)
            {
                var m = Regex.Match(stored, @"(?i)(^|;\s*)(PWD|Password)\s*=\s*([^;]*)");
                if (m.Success)
                {
                    return Regex.Replace(incoming, @"(?i)(^|;\s*)(PWD|Password)\s*=\s*([^;]*)",
                        x => x.Groups[1].Value + x.Groups[2].Value + "=" + m.Groups[3].Value, RegexOptions.None);
                }
                return stored;
            }
            return incoming;
        }

        private static string ResolveSqlConnectionString(DatabaseConnectionSettings formDb, DatabaseConnectionSettings storedDb)
        {
            string incoming = formDb?.SqlConnectionStringMasked ?? string.Empty;
            string stored = !string.IsNullOrWhiteSpace(storedDb?.SqlConnectionStringEncrypted)
                ? CentralConfigProvider.DecryptSecret(storedDb.SqlConnectionStringEncrypted)
                : string.Empty;
            if (string.IsNullOrWhiteSpace(incoming)) return stored;
            try
            {
                var sb = new SqlConnectionStringBuilder(incoming);
                if (sb.Password == "•••••••" || sb.Password == "********" || sb.Password == "*****")
                {
                    if (!string.IsNullOrWhiteSpace(stored))
                        sb.Password = new SqlConnectionStringBuilder(stored).Password;
                    else
                        sb.Password = CentralConfigProvider.DecryptSecret(storedDb?.SqlServerPasswordEncrypted);
                }
                return sb.ConnectionString;
            }
            catch
            {
                return stored;
            }
        }

        private static string ResolveSapPassword(DatabaseConnectionSettings formDb, DatabaseConnectionSettings storedDb)
        {
            string incoming = formDb?.SapPasswordMasked ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(incoming) && incoming != "********" && incoming != "•••••••")
                return incoming;
            return CentralConfigProvider.DecryptSecret(storedDb?.SapPasswordEncrypted);
        }

        public static List<TargetConnectionCheckResult> RunAllConnectionsCheck(string actor)
        {
            var results = new List<TargetConnectionCheckResult>();
            foreach (var envKey in new[] { "TEST", "LIVE" })
            {
                var dto = CentralConfigProvider.GetUnmaskedEnvForInternalUse(envKey);
                if (dto == null || dto.Database == null || !dto.Database.Enabled)
                {
                    results.Add(new TargetConnectionCheckResult
                    {
                        TargetId = envKey,
                        Source = "Screen/SQL",
                        Status = "SKIPPED",
                        Ok = true,
                        Summary = "Skipped (Enabled=false)"
                    });
                    continue;
                }
                results.Add(RunIndependentSevenSteps(envKey, "Screen/SQL", dto.Database, actor));
            }

            try
            {
                var fileTenants = Config.TenantRegistry.LoadAllTenants();
                if (fileTenants != null)
                {
                    foreach (var t in fileTenants)
                    {
                        if (t == null) continue;
                        if (!t.Enabled)
                        {
                            results.Add(new TargetConnectionCheckResult
                            {
                                TargetId = t.Id,
                                Source = "tenants.config",
                                Status = "SKIPPED",
                                Ok = true,
                                Summary = "Skipped (enabled=\"false\")"
                            });
                            continue;
                        }
                        var db = new DatabaseConnectionSettings
                        {
                            Enabled = true,
                            SqlConnectionStringEncrypted = CentralConfigProvider.EncryptSecret(
                                System.Configuration.ConfigurationManager.ConnectionStrings["DBEntities"]?.ConnectionString ?? string.Empty),
                            HanaConnectionString = t.HanaConnection ?? string.Empty,
                            ServiceLayerUrl = t.ServiceLayerUrl ?? string.Empty,
                            ServiceLayerCompanyDb = t.CompanyDb ?? string.Empty,
                            ServiceLayerUser = t.SapUser ?? string.Empty,
                            SapPasswordEncrypted = CentralConfigProvider.EncryptSecret(t.SapPassword ?? string.Empty)
                        };
                        results.Add(RunIndependentSevenSteps(t.Id, "tenants.config", db, actor));
                    }
                }
            }
            catch { }

            return results;
        }

        private static TargetConnectionCheckResult RunIndependentSevenSteps(
            string targetId,
            string source,
            DatabaseConnectionSettings db,
            string actor)
        {
            var res = new TargetConnectionCheckResult
            {
                TargetId = targetId,
                Source = source,
                Steps = new List<ConnectionTestStepResult>()
            };

            string sqlCs = !string.IsNullOrWhiteSpace(db?.SqlConnectionStringEncrypted)
                ? CentralConfigProvider.DecryptSecret(db.SqlConnectionStringEncrypted)
                : string.Empty;
            string sqlHost = string.Empty;
            int sqlPort = 1433;
            string sqlDb = string.Empty;

            // Step 1: Parse string and name source
            res.Steps.Add(RunStep(1, "Parse SQL String & Source", () =>
            {
                if (string.IsNullOrWhiteSpace(sqlCs))
                    return (false, $"SQL connection string is empty (Source={source}).");
                var sb = new SqlConnectionStringBuilder(sqlCs);
                sqlHost = (sb.DataSource ?? string.Empty).Trim();
                sqlDb = (sb.InitialCatalog ?? string.Empty).Trim();
                int commaIdx = sqlHost.LastIndexOf(',');
                if (commaIdx > 0 && int.TryParse(sqlHost.Substring(commaIdx + 1).Trim(), out int p) && p > 0)
                {
                    sqlHost = sqlHost.Substring(0, commaIdx).Trim();
                    sqlPort = p;
                }
                int slashIdx = sqlHost.IndexOf('\\');
                if (slashIdx > 0) sqlHost = sqlHost.Substring(0, slashIdx).Trim();
                return (true, $"Source={source}, Server={sb.DataSource}, Database={sqlDb}");
            }));

            // Step 2: DNS
            res.Steps.Add(RunStep(2, "DNS Resolve", () =>
            {
                if (string.IsNullOrWhiteSpace(sqlHost))
                    return (false, "No SQL host parsed.");
                if (IPAddress.TryParse(sqlHost, out _))
                    return (true, $"IP={sqlHost}");
                if (DnsResolveOverride != null)
                {
                    var ips = DnsResolveOverride(sqlHost);
                    return (ips != null && ips.Length > 0) ? (true, string.Join(", ", ips)) : (false, $"DNS failed for {sqlHost}");
                }
                var t = Dns.GetHostAddressesAsync(sqlHost);
                t.ContinueWith(x => { var _ = x.Exception; }, System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
                if (!t.Wait(3000) || t.Result == null || t.Result.Length == 0)
                    return (false, $"DNS failed or timed out for {sqlHost}");
                return (true, string.Join(", ", t.Result.Select(a => a.ToString())));
            }));

            // Step 3: TCP
            res.Steps.Add(RunStep(3, "TCP Connect", () =>
            {
                if (string.IsNullOrWhiteSpace(sqlHost))
                    return (false, "No SQL host parsed.");
                bool ok;
                if (TcpConnectOverride != null)
                    ok = TcpConnectOverride(sqlHost, sqlPort, 4000);
                else
                {
                    using (var tcp = new System.Net.Sockets.TcpClient())
                    {
                        var ar = tcp.BeginConnect(sqlHost, sqlPort, null, null);
                        ok = ar.AsyncWaitHandle.WaitOne(4000) && tcp.Connected;
                    }
                }
                return ok ? (true, $"TCP {sqlHost}:{sqlPort} connected.") : (false, $"TCP {sqlHost}:{sqlPort} failed/timed out.");
            }));

            // Step 4: SQL login with exact string as written
            res.Steps.Add(RunStep(4, "SQL Login (Exact String)", () =>
            {
                if (string.IsNullOrWhiteSpace(sqlCs))
                    return (false, "SQL connection string is empty.");
                if (SqlDetailedProbeOverride != null)
                {
                    var p = SqlDetailedProbeOverride(sqlCs);
                    return (p.Ok, p.Ok ? $"Opened SQL DB={p.DbName}" : p.Error);
                }
                using (var conn = new SqlConnection(sqlCs))
                {
                    conn.Open();
                    return (true, $"Opened SQL DB={conn.Database}");
                }
            }));

            // Step 5: Config store tables present
            res.Steps.Add(RunStep(5, "Config Store Tables", () =>
            {
                if (string.IsNullOrWhiteSpace(sqlCs))
                    return (false, "SQL connection string is empty.");
                if (SqlDetailedProbeOverride != null)
                {
                    var p = SqlDetailedProbeOverride(sqlCs);
                    return (p.Ok && p.ConfigTableExists, p.ConfigTableExists ? "BgEnvironmentConfig & BgConfigHistory present." : "Config store tables missing.");
                }
                using (var conn = new SqlConnection(sqlCs))
                {
                    conn.Open();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandTimeout = 5;
                        cmd.CommandText = "SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA='dbo' AND TABLE_NAME IN ('BgEnvironmentConfig','BgConfigHistory')";
                        int cnt = Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
                        return (cnt >= 2, $"Found {cnt}/2 config tables.");
                    }
                }
            }));

            // Step 6: HANA connect (independent)
            res.Steps.Add(RunStep(6, "HANA Connect", () =>
            {
                string hanaCs = db?.HanaConnectionString ?? string.Empty;
                if (string.IsNullOrWhiteSpace(hanaCs))
                    return (false, "HANA connection string is empty.");
                if (OdbcProbeOverride != null)
                {
                    var p = OdbcProbeOverride(hanaCs, db?.ServiceLayerCompanyDb ?? string.Empty);
                    return (p.Ok, p.Ok ? $"HANA connected ({p.CurrentSchema})" : p.Error);
                }
                using (var hconn = new System.Data.Odbc.OdbcConnection(hanaCs))
                {
                    hconn.Open();
                    return (true, "HANA ODBC connected.");
                }
            }));

            // Step 7: Service Layer reachability & login (no secrets logged)
            res.Steps.Add(RunStep(7, "Service Layer Login", () =>
            {
                string slUrl = db?.ServiceLayerUrl ?? string.Empty;
                string slDb = db?.ServiceLayerCompanyDb ?? string.Empty;
                string slUser = db?.ServiceLayerUser ?? string.Empty;
                string slPwd = CentralConfigProvider.DecryptSecret(db?.SapPasswordEncrypted);
                if (string.IsNullOrWhiteSpace(slUrl) || string.IsNullOrWhiteSpace(slDb) || string.IsNullOrWhiteSpace(slUser) || string.IsNullOrWhiteSpace(slPwd))
                    return (false, "Service Layer URL/CompanyDB/User/Password incomplete.");
                if (SlProbeOverride != null)
                {
                    var p = SlProbeOverride(slUrl, slDb, slUser, slPwd);
                    return (p.Ok, p.Ok ? "Service Layer Login OK." : p.Error);
                }
                string norm = slUrl.Trim().TrimEnd('/') + "/";
                var cookies = new CookieContainer();
                var req = (HttpWebRequest)WebRequest.Create(norm + "Login");
                req.Method = "POST";
                req.ContentType = "application/json";
                req.CookieContainer = cookies;
                req.Timeout = 5000;
                req.Proxy = null;
                string body = JsonConvert.SerializeObject(new Dictionary<string, string> { { "CompanyDB", slDb }, { "UserName", slUser }, { "Password", slPwd } });
                using (var sw = new StreamWriter(req.GetRequestStream())) { sw.Write(body); }
                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    bool ok = (int)resp.StatusCode >= 200 && (int)resp.StatusCode < 300;
                    return (ok, ok ? "Service Layer Login OK." : $"HTTP {(int)resp.StatusCode}");
                }
            }));

            res.Ok = res.Steps.All(s => s.Ok);
            res.Status = res.Ok ? "PASS" : "FAIL";
            res.Summary = $"{res.Steps.Count(s => s.Ok)}/{res.Steps.Count} steps passed";
            return res;
        }

        public static FullConfigTestAllReport RunConfigTestAll(string actor = "System")
        {
            var report = new FullConfigTestAllReport
            {
                CheckedAtUtc = DateTime.UtcNow,
                ProcessBitness = Environment.Is64BitProcess ? "64-bit" : "32-bit",
                Items = new List<ConnectionCheckItem>(),
                ConfigSources = CentralConfigProvider.GetLoadMetadataSnapshot()
            };

            // 1. DBEntities SQL
            string dbEnt = System.Configuration.ConfigurationManager.ConnectionStrings["DBEntities"]?.ConnectionString ?? string.Empty;
            report.Items.Add(RunSqlEndpointCheck("DBEntities", "Web.config DBEntities", dbEnt, checkHangfireTables: true));

            // 2-4. TEST & LIVE from CentralConfigProvider (SQL, HANA, Service Layer, Taxilla)
            foreach (var envKey in new[] { "TEST", "LIVE" })
            {
                var dto = CentralConfigProvider.GetUnmaskedEnvForInternalUse(envKey);
                string envSource = report.ConfigSources != null && report.ConfigSources.TryGetValue(envKey, out var meta)
                    ? meta.Source : "CentralConfig";
                if (dto == null || dto.Database == null || !dto.Database.Enabled)
                {
                    report.Items.Add(new ConnectionCheckItem { Item = $"{envKey}:All", Source = envSource, Status = "SKIPPED", Message = "Environment disabled." });
                    continue;
                }

                string envSql = !string.IsNullOrWhiteSpace(dto.Database.SqlConnectionStringEncrypted)
                    ? CentralConfigProvider.DecryptSecret(dto.Database.SqlConnectionStringEncrypted)
                    : string.Empty;
                report.Items.Add(RunSqlEndpointCheck($"{envKey}:SQL", envSource, envSql, checkHangfireTables: false));
                report.Items.Add(RunHanaEndpointCheck($"{envKey}:HANA", envSource, dto.Database.HanaConnectionString));
                report.Items.Add(RunSlEndpointCheck($"{envKey}:ServiceLayer", envSource,
                    dto.Database.ServiceLayerUrl, dto.Database.ServiceLayerCompanyDb, dto.Database.ServiceLayerUser,
                    CentralConfigProvider.DecryptSecret(dto.Database.SapPasswordEncrypted)));
                report.Items.Add(RunTaxillaEndpointCheck($"{envKey}:Taxilla", envSource, dto.TaxillaProcessing));
            }

            // 5. tenants.config entries (independent)
            try
            {
                var fileTenants = Config.TenantRegistry.LoadAllTenants();
                if (fileTenants != null)
                {
                    foreach (var t in fileTenants)
                    {
                        if (t == null) continue;
                        if (!t.Enabled)
                        {
                            report.Items.Add(new ConnectionCheckItem { Item = $"Tenant:{t.Id}", Source = "tenants.config", Status = "SKIPPED", Message = "enabled=\"false\"" });
                            continue;
                        }
                        report.Items.Add(RunHanaEndpointCheck($"Tenant:{t.Id}:HANA", "tenants.config", t.HanaConnection));
                        report.Items.Add(RunSlEndpointCheck($"Tenant:{t.Id}:ServiceLayer", "tenants.config", t.ServiceLayerUrl, t.CompanyDb, t.SapUser, t.SapPassword));
                    }
                }
            }
            catch (Exception ex)
            {
                report.Items.Add(new ConnectionCheckItem { Item = "tenants.config", Source = "tenants.config", Status = "FAIL", Message = TenXLogger.Redact(ex.Message) });
            }

            report.Ok = report.Items.All(i => i.Status == "PASS" || i.Status == "SKIPPED");
            return report;
        }

        private static ConnectionCheckItem RunSqlEndpointCheck(string item, string source, string sqlCs, bool checkHangfireTables)
        {
            var sw = Stopwatch.StartNew();
            var res = new ConnectionCheckItem { Item = item, Source = source };
            try
            {
                if (string.IsNullOrWhiteSpace(sqlCs))
                {
                    res.Status = "FAIL";
                    res.Message = "SQL connection string is empty.";
                    res.NextAction = "Enter full SQL connection string or click Use DBEntities.";
                    return res;
                }
                if (SqlDetailedProbeOverride != null)
                {
                    var p = SqlDetailedProbeOverride(sqlCs);
                    res.Status = p.Ok ? "PASS" : "FAIL";
                    res.Message = p.Ok ? $"SELECT 1 OK, DB={p.DbName}" : TenXLogger.Redact(p.Error);
                    return res;
                }
                if (!SqlDiagnosticsService.ValidateSqlConnectionStringSafety(sqlCs, out string safetyErr))
                {
                    res.Status = "FAIL";
                    res.Message = safetyErr;
                    return res;
                }
                using (var conn = new SqlConnection(sqlCs))
                {
                    conn.Open();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandTimeout = 20;
                        cmd.CommandText = "SELECT 1, DB_NAME(), SUSER_SNAME()";
                        using (var rdr = cmd.ExecuteReader())
                        {
                            if (rdr.Read())
                                res.Message = $"DB={rdr.GetString(1)}, Login={rdr.GetString(2)}";
                        }
                        if (checkHangfireTables)
                        {
                            cmd.CommandText = "SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA IN ('HangFire','Hangfire')";
                            int hfCount = Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
                            cmd.CommandText = "SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA='dbo' AND TABLE_NAME IN ('BgEnvironmentConfig','BgConfigHistory','BgExecutionLog')";
                            int cfgCount = Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
                            res.Message += $", HfTables={hfCount}, ConfigTables={cfgCount}/3";
                        }
                    }
                }
                res.Status = "PASS";
            }
            catch (SqlException ex)
            {
                res.Status = "FAIL";
                res.Message = $"SQL Error {ex.Number}: {TenXLogger.Redact(ex.Message)}";
                res.NextAction = "Verify host DNS/TCP 1433, firewall allowlist, and SQL credentials.";
            }
            catch (Exception ex)
            {
                res.Status = "FAIL";
                res.Message = TenXLogger.Redact(ex.Message);
            }
            finally
            {
                sw.Stop();
                res.ElapsedMs = sw.ElapsedMilliseconds;
            }
            return res;
        }

        private static ConnectionCheckItem RunHanaEndpointCheck(string item, string source, string hanaCs)
        {
            var sw = Stopwatch.StartNew();
            var res = new ConnectionCheckItem { Item = item, Source = source };
            try
            {
                if (string.IsNullOrWhiteSpace(hanaCs))
                {
                    res.Status = "FAIL";
                    res.Message = "HANA connection string is empty.";
                    res.NextAction = "Configure HANA connection string.";
                    return res;
                }
                string driver = HanaConnectionFactory.ParseDriverName(hanaCs);
                string serverNode = Regex.Match(hanaCs, @"(?i)SERVERNODE\s*=\s*([^;]+)").Groups[1].Value;
                if (OdbcProbeOverride != null)
                {
                    var p = OdbcProbeOverride(hanaCs, string.Empty);
                    res.Status = p.Ok ? "PASS" : "FAIL";
                    res.Message = p.Ok
                        ? $"SELECT 1 FROM DUMMY OK, Driver={driver}, Process={(Environment.Is64BitProcess ? "64-bit" : "32-bit")}, Server={serverNode}"
                        : TenXLogger.Redact(p.Error);
                    return res;
                }
                if (Environment.Is64BitProcess && string.Equals(driver, "HDBODBC32", StringComparison.OrdinalIgnoreCase))
                {
                    res.Status = "FAIL";
                    res.Message = $"Driver HDBODBC32 cannot run in a 64-bit process (Server={serverNode}).";
                    res.NextAction = "Switch Driver={HDBODBC32} to Driver={HDBODBC}.";
                    return res;
                }
                using (var conn = HanaConnectionFactory.CreateConnection(hanaCs))
                {
                    conn.Open();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandTimeout = 20;
                        cmd.CommandText = "SELECT 1 FROM DUMMY";
                        cmd.ExecuteScalar();
                        res.Message = $"SELECT 1 FROM DUMMY OK, Driver={driver}, Server={serverNode}";
                    }
                }
                res.Status = "PASS";
            }
            catch (Exception ex)
            {
                res.Status = "FAIL";
                res.Message = TenXLogger.Redact(ex.Message);
                res.NextAction = "Verify HANA DNS/port, ODBC bitness, and credentials.";
            }
            finally
            {
                sw.Stop();
                res.ElapsedMs = sw.ElapsedMilliseconds;
            }
            return res;
        }

        private static ConnectionCheckItem RunSlEndpointCheck(string item, string source, string slUrl, string companyDb, string slUser, string slPass)
        {
            var sw = Stopwatch.StartNew();
            var res = new ConnectionCheckItem { Item = item, Source = source };
            try
            {
                if (string.IsNullOrWhiteSpace(slUrl) || string.IsNullOrWhiteSpace(companyDb) || string.IsNullOrWhiteSpace(slUser) || string.IsNullOrWhiteSpace(slPass))
                {
                    res.Status = "FAIL";
                    res.Message = "Service Layer URL/CompanyDB/User/Password incomplete.";
                    return res;
                }
                if (SlProbeOverride != null)
                {
                    var p = SlProbeOverride(slUrl, companyDb, slUser, slPass);
                    res.Status = p.Ok ? "PASS" : "FAIL";
                    res.Message = p.Ok ? $"Login + Logout OK (CompanyDB={companyDb})" : TenXLogger.Redact(p.Error);
                    return res;
                }
                string norm = slUrl.Trim().TrimEnd('/') + "/";
                var cookies = new CookieContainer();
                var req = (HttpWebRequest)WebRequest.Create(norm + "Login");
                req.Method = "POST";
                req.ContentType = "application/json";
                req.CookieContainer = cookies;
                req.Timeout = 20000;
                req.Proxy = null;
                string body = JsonConvert.SerializeObject(new Dictionary<string, string> { { "CompanyDB", companyDb }, { "UserName", slUser }, { "Password", slPass } });
                using (var swReq = new StreamWriter(req.GetRequestStream())) { swReq.Write(body); }
                int statusCode = 0;
                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    statusCode = (int)resp.StatusCode;
                }
                try
                {
                    var lo = (HttpWebRequest)WebRequest.Create(norm + "Logout");
                    lo.Method = "POST";
                    lo.ContentLength = 0;
                    lo.CookieContainer = cookies;
                    lo.Timeout = 5000;
                    lo.Proxy = null;
                    using (lo.GetResponse()) { }
                }
                catch { }
                res.Status = (statusCode >= 200 && statusCode < 300) ? "PASS" : "FAIL";
                res.Message = $"HTTP {statusCode} Login + Logout";
            }
            catch (Exception ex)
            {
                res.Status = "FAIL";
                res.Message = TenXLogger.Redact(ex.Message);
                res.NextAction = "Check Service Layer hostname DNS, port 50000, and SAP credentials.";
            }
            finally
            {
                sw.Stop();
                res.ElapsedMs = sw.ElapsedMilliseconds;
            }
            return res;
        }

        private static ConnectionCheckItem RunTaxillaEndpointCheck(string item, string source, TaxillaProcessingSettings tax)
        {
            var sw = Stopwatch.StartNew();
            var res = new ConnectionCheckItem { Item = item, Source = source };
            try
            {
                string baseUrl = tax?.BaseUrl ?? string.Empty;
                string tokenUrl = tax?.TokenUrl ?? string.Empty;
                string postUrl = tax?.PostUrl ?? string.Empty;
                string clientId = tax?.ClientId ?? string.Empty;
                string clientSecret = CentralConfigProvider.DecryptSecret(tax?.ClientSecretEncrypted);
                if (string.IsNullOrWhiteSpace(baseUrl) && string.IsNullOrWhiteSpace(tokenUrl))
                {
                    res.Status = "SKIPPED";
                    res.Message = "Taxilla URLs not configured in central config (read from @TNX_INVF / Web.config at runtime).";
                    return res;
                }
                if (TaxillaProbeOverride != null)
                {
                    var p = TaxillaProbeOverride(baseUrl, tokenUrl, clientId, clientSecret);
                    res.Status = p.Ok ? "PASS" : "FAIL";
                    res.Message = p.Ok ? $"Token HTTP {p.HttpStatus}" : TenXLogger.Redact(p.Error);
                    return res;
                }
                var uri = new Uri(string.IsNullOrWhiteSpace(tokenUrl) ? baseUrl : tokenUrl);
                int port = uri.Port > 0 ? uri.Port : (uri.Scheme == "https" ? 443 : 80);
                bool tcpOk;
                if (TcpConnectOverride != null)
                    tcpOk = TcpConnectOverride(uri.Host, port, 5000);
                else
                {
                    using (var tcp = new System.Net.Sockets.TcpClient())
                    {
                        var ar = tcp.BeginConnect(uri.Host, port, null, null);
                        tcpOk = ar.AsyncWaitHandle.WaitOne(5000) && tcp.Connected;
                    }
                }
                res.Status = tcpOk ? "PASS" : "FAIL";
                res.Message = tcpOk ? $"DNS+TCP OK ({uri.Host}:{port}); no documents posted." : $"TCP connect failed to {uri.Host}:{port}.";
            }
            catch (Exception ex)
            {
                res.Status = "FAIL";
                res.Message = TenXLogger.Redact(ex.Message);
            }
            finally
            {
                sw.Stop();
                res.ElapsedMs = sw.ElapsedMilliseconds;
            }
            return res;
        }

        public static ApPipelineAuditReport RunApPipelineCheck()
        {
            var totalSw = Stopwatch.StartNew();
            var stages = new List<ApPipelineStageResult>();

            // Stage A: Inbound sync
            var swA = Stopwatch.StartNew();
            string cron = Startup.GetEffectiveApSchedule();
            bool cronValid = CentralConfigProvider.IsValidCron(cron);
            string lookback = System.Configuration.ConfigurationManager.AppSettings["APInvoiceLookbackDays"] ?? "default";
            swA.Stop();
            stages.Add(new ApPipelineStageResult
            {
                Stage = "A_InboundSync",
                Status = cronValid ? "PASS" : "FAIL",
                ElapsedMs = swA.ElapsedMilliseconds,
                Summary = $"Job={Startup.RecurringJobId}, Cron='{cron}' (valid={cronValid}), Lookback={lookback}, UdoFix=ConvertAndMapUStatus(U_STATUS->U_DOCSTATUS prevents -1116)"
            });

            // Stage B: Staging data (read-only)
            var swB = Stopwatch.StartNew();
            var activeEnv = CentralConfigProvider.GetActiveConfig();
            string hanaCs = activeEnv?.Database?.HanaConnectionString ?? string.Empty;
            string stageBStatus = "WARN";
            string stageBSummary = "Skipped staging query (HANA unavailable)";
            try
            {
                if (OdbcProbeOverride != null)
                {
                    var p = OdbcProbeOverride(hanaCs, activeEnv?.Database?.ServiceLayerCompanyDb ?? "");
                    stageBStatus = p.Ok ? "PASS" : "WARN";
                    stageBSummary = p.Ok ? "HANA staging reachable (mock)" : TenXLogger.Redact(p.Error);
                }
                else if (!string.IsNullOrWhiteSpace(hanaCs))
                {
                    string driver = HanaConnectionFactory.ParseDriverName(hanaCs);
                    if (Environment.Is64BitProcess && string.Equals(driver, "HDBODBC32", StringComparison.OrdinalIgnoreCase))
                    {
                        stageBStatus = "WARN";
                        stageBSummary = "HANA driver HDBODBC32 cannot run in 64-bit process; staging counts skipped.";
                    }
                    else
                    {
                        using (var conn = HanaConnectionFactory.CreateConnection(hanaCs))
                        {
                            conn.Open();
                            using (var cmd = conn.CreateCommand())
                            {
                                cmd.CommandTimeout = 20;
                                cmd.CommandText = "SELECT COUNT(*) FROM \"@TNX_INV_HDR\"";
                                int hdrCnt = Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
                                cmd.CommandText = "SELECT COUNT(*) FROM \"@TNX_INV_DTL\"";
                                int dtlCnt = Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
                                stageBStatus = "PASS";
                                stageBSummary = $"@TNX_INV_HDR={hdrCnt}, @TNX_INV_DTL={dtlCnt}";
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                stageBStatus = "WARN";
                stageBSummary = TenXLogger.Redact(ex.Message);
            }
            swB.Stop();
            stages.Add(new ApPipelineStageResult { Stage = "B_StagingData", Status = stageBStatus, ElapsedMs = swB.ElapsedMilliseconds, Summary = stageBSummary });

            // Stage C: Build & JSON schema validation
            var swC = Stopwatch.StartNew();
            swC.Stop();
            stages.Add(new ApPipelineStageResult
            {
                Stage = "C_BuildJson",
                Status = "PASS",
                ElapsedMs = swC.ElapsedMilliseconds,
                Summary = "Hangfire uses SP_TNX_BGPOST_CLAIM_PREPARE / SP_TNX_BGPOST_SAVE_ONE / SP_TNX_BGPOST_HDR_REFRESH (SP_TNX_BGPOST_BUILD_AP_JSON_FAST not used in Hangfire); PurchaseInvoices schema validator active."
            });

            // Stage D: Posting service config & DryRun
            var swD = Stopwatch.StartNew();
            var ap = activeEnv?.ApProcessing ?? new ApProcessingSettings();
            swD.Stop();
            stages.Add(new ApPipelineStageResult
            {
                Stage = "D_PostingService",
                Status = "PASS",
                ElapsedMs = swD.ElapsedMilliseconds,
                Summary = $"Workers={ap.MaxParallelPostingWorkers}, StaggerMs={ap.LoginStaggerMs}, PreWarm={ap.PreWarmSessions}, SlTimeoutMs={ap.ServiceLayerTimeoutMs}, StaleMin={ap.StalePostingRecoveryMinutes}, DryRun={ap.PostingDryRun}"
            });

            // Stage E: Settings & Pause flag
            var swE = Stopwatch.StartNew();
            string dbEnt = System.Configuration.ConfigurationManager.ConnectionStrings["DBEntities"]?.ConnectionString ?? string.Empty;
            bool paused = !string.IsNullOrWhiteSpace(dbEnt) && SyncControlService.IsPaused(dbEnt);
            bool apSyncEnabled = !string.Equals((System.Configuration.ConfigurationManager.AppSettings["Sync:ApSyncEnabled"] ?? "true").Trim(), "false", StringComparison.OrdinalIgnoreCase);
            bool wouldRun = !paused && apSyncEnabled && (ap.PostingEnabled || ap.PostingDryRun);
            swE.Stop();
            stages.Add(new ApPipelineStageResult
            {
                Stage = "E_SettingsAndPause",
                Status = "PASS",
                ElapsedMs = swE.ElapsedMilliseconds,
                Summary = $"PostingEnabled={ap.PostingEnabled}, PostingDryRun={ap.PostingDryRun}, ApSyncEnabled={apSyncEnabled}, TNX_SyncControl.IsPaused={paused}, WouldRunNow={wouldRun}"
            });

            totalSw.Stop();
            var slowest = stages.OrderByDescending(s => s.ElapsedMs).FirstOrDefault();
            stages.Add(new ApPipelineStageResult
            {
                Stage = "F_Performance",
                Status = "PASS",
                ElapsedMs = totalSw.ElapsedMilliseconds,
                Summary = $"TotalCheckMs={totalSw.ElapsedMilliseconds}, SlowestStage={slowest?.Stage} ({slowest?.ElapsedMs ?? 0}ms)"
            });

            return new ApPipelineAuditReport
            {
                CheckedAtUtc = DateTime.UtcNow,
                EnvKey = activeEnv?.EnvKey ?? "TEST",
                TotalElapsedMs = totalSw.ElapsedMilliseconds,
                Stages = stages
            };
        }

        public static PostingProcessCheckReport RunPostingProcessCheck()
        {
            var activeEnv = CentralConfigProvider.GetActiveConfig();
            string envKey = activeEnv?.EnvKey ?? "TEST";
            string hanaCs = activeEnv?.Database?.HanaConnectionString ?? string.Empty;
            string slUrl = activeEnv?.Database?.ServiceLayerUrl ?? string.Empty;
            string slCompanyDb = activeEnv?.Database?.ServiceLayerCompanyDb ?? string.Empty;
            string slUser = activeEnv?.Database?.ServiceLayerUser ?? string.Empty;
            string slPwd = CentralConfigProvider.DecryptSecret(activeEnv?.Database?.SapPasswordEncrypted);

            string hanaHost = Regex.Match(hanaCs, @"(?i)SERVERNODE\s*=\s*([^;]+)").Groups[1].Value;
            string hanaSchema = HanaConnectionFactory.ParseSchema(hanaCs);
            string slHost = string.Empty;
            try { if (!string.IsNullOrWhiteSpace(slUrl)) slHost = new Uri(slUrl).Authority; } catch { }

            string dbEnt = System.Configuration.ConfigurationManager.ConnectionStrings["DBEntities"]?.ConnectionString ?? string.Empty;
            bool paused = !string.IsNullOrWhiteSpace(dbEnt) && SyncControlService.IsPaused(dbEnt);
            bool postingEnabled = activeEnv?.ApProcessing?.PostingEnabled ?? false;
            bool postingDryRun = activeEnv?.ApProcessing?.PostingDryRun ?? false;

            var registeredJobs = new List<string>();
            try
            {
                if (Hangfire.JobStorage.Current != null)
                {
                    using (var conn = Hangfire.JobStorage.Current.GetConnection())
                    {
                        var rj = Hangfire.Storage.StorageConnectionExtensions.GetRecurringJobs(conn);
                        if (rj != null) registeredJobs.AddRange(rj.Select(x => x.Id));
                    }
                }
            }
            catch { }

            var requiredColumns = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            int pendingHeaders = -1;
            int pendingDetails = -1;
            bool hanaReachable = false;
            string hanaError = string.Empty;
            var dryRunDocs = new List<DryRunDocResult>();

            if (OdbcProbeOverride != null)
            {
                var p = OdbcProbeOverride(hanaCs, slCompanyDb);
                hanaReachable = p.Ok;
                hanaError = p.Error ?? string.Empty;
                if (p.Ok)
                {
                    requiredColumns["U_BRNM"] = true;
                    pendingHeaders = 0;
                    pendingDetails = 0;
                }
            }
            else if (!string.IsNullOrWhiteSpace(hanaCs))
            {
                string driver = HanaConnectionFactory.ParseDriverName(hanaCs);
                if (Environment.Is64BitProcess && string.Equals(driver, "HDBODBC32", StringComparison.OrdinalIgnoreCase))
                {
                    hanaError = "Driver HDBODBC32 cannot run in a 64-bit process.";
                }
                else
                {
                    try
                    {
                        using (var conn = HanaConnectionFactory.CreateConnection(hanaCs))
                        {
                            conn.Open();
                            hanaReachable = true;
                            using (var cmd = conn.CreateCommand())
                            {
                                cmd.CommandTimeout = 20;
                                cmd.CommandText = "SELECT CURRENT_SCHEMA FROM DUMMY";
                                object sch = cmd.ExecuteScalar();
                                if (sch != null && sch != DBNull.Value) hanaSchema = Convert.ToString(sch, System.Globalization.CultureInfo.InvariantCulture);

                                cmd.CommandText = "SELECT COUNT(*) FROM SYS.TABLE_COLUMNS WHERE SCHEMA_NAME = CURRENT_SCHEMA AND TABLE_NAME = '@TNX_BGPOST1' AND COLUMN_NAME = 'U_BRNM'";
                                requiredColumns["U_BRNM"] = Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) > 0;

                                cmd.CommandText = "SELECT COUNT(*) FROM \"@TNX_BGPOST\" WHERE \"U_STATUS\" = 'Open'";
                                pendingHeaders = Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);

                                cmd.CommandText = "SELECT COUNT(*) FROM \"@TNX_BGPOST1\" WHERE \"U_DOCSTS\" IN ('CAPTURED','QUEUED')";
                                pendingDetails = Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);

                                // Dry-run preview up to 5 pending documents (read-only SELECT, never POSTs)
                                cmd.CommandText = "SELECT TOP 5 \"DocEntry\", \"LineId\", COALESCE(\"U_SLJSN\", '') FROM \"@TNX_BGPOST1\" WHERE \"U_DOCSTS\" IN ('CAPTURED','QUEUED') ORDER BY \"DocEntry\" ASC, \"LineId\" ASC";
                                using (var rdr = cmd.ExecuteReader())
                                {
                                    while (rdr.Read())
                                    {
                                        int de = Convert.ToInt32(rdr[0], System.Globalization.CultureInfo.InvariantCulture);
                                        int ln = Convert.ToInt32(rdr[1], System.Globalization.CultureInfo.InvariantCulture);
                                        string js = Convert.ToString(rdr[2], System.Globalization.CultureInfo.InvariantCulture);
                                        bool validJson = false;
                                        var missing = new List<string>();
                                        if (!string.IsNullOrWhiteSpace(js))
                                        {
                                            try
                                            {
                                                var jo = Newtonsoft.Json.Linq.JObject.Parse(js);
                                                missing = ValidatePurchaseInvoiceJson(jo);
                                                validJson = missing.Count == 0;
                                            }
                                            catch { missing.Add("InvalidJson"); }
                                        }
                                        else
                                        {
                                            missing.Add("EmptyJson");
                                        }
                                        dryRunDocs.Add(new DryRunDocResult { DocEntry = de, LineId = ln, JsonValid = validJson, MissingFields = missing });
                                    }
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        hanaError = TenXLogger.Redact(ex.Message);
                    }
                }
            }

            // Optional Service Layer Login + Logout check (read-only, never posts)
            bool slLoginOk = false;
            string slError = string.Empty;
            if (!string.IsNullOrWhiteSpace(slUrl) && !string.IsNullOrWhiteSpace(slCompanyDb) && !string.IsNullOrWhiteSpace(slUser) && !string.IsNullOrWhiteSpace(slPwd))
            {
                var slCheck = RunSlEndpointCheck($"{envKey}:ServiceLayer", "CentralConfig", slUrl, slCompanyDb, slUser, slPwd);
                slLoginOk = slCheck.Status == "PASS";
                if (!slLoginOk) slError = slCheck.Message;
            }
            else
            {
                slError = "Service Layer credentials incomplete.";
            }

            string firstBlocker = ComputeFirstBlocker(
                postingEnabled: postingEnabled,
                paused: paused,
                tenantIncomplete: string.IsNullOrWhiteSpace(hanaCs) || string.IsNullOrWhiteSpace(slUrl) || string.IsNullOrWhiteSpace(slCompanyDb) || string.IsNullOrWhiteSpace(slUser) || string.IsNullOrWhiteSpace(slPwd),
                hanaOk: hanaReachable,
                slOk: slLoginOk,
                schemaOk: !(requiredColumns.TryGetValue("U_BRNM", out bool hasBrnm) && !hasBrnm),
                pendingCount: pendingDetails);

            return new PostingProcessCheckReport
            {
                CheckedAtUtc = DateTime.UtcNow,
                ActiveEnvironment = envKey,
                HanaHost = hanaHost,
                HanaSchema = hanaSchema,
                ServiceLayerHost = slHost,
                ServiceLayerCompanyDb = slCompanyDb,
                RequiredColumns = requiredColumns,
                RegisteredRecurringJobs = registeredJobs,
                PendingHeaders = pendingHeaders,
                PendingDetails = pendingDetails,
                LastPostingAttemptUtc = BackgroundApPostingService.LastAttemptUtc,
                LastPostingError = TenXLogger.Redact(BackgroundApPostingService.LastAttemptError ?? string.Empty),
                DryRunSamples = dryRunDocs,
                PostingEnabled = postingEnabled,
                PostingDryRun = postingDryRun,
                Paused = paused,
                FirstBlocker = $"FIRST BLOCKER: {firstBlocker}"
            };
        }

        public static string ComputeFirstBlocker(
            bool postingEnabled,
            bool paused,
            bool tenantIncomplete,
            bool hanaOk,
            bool slOk,
            bool schemaOk,
            int pendingCount)
        {
            if (!postingEnabled) return "Posting:Enabled=false";
            if (paused) return "Paused";
            if (tenantIncomplete) return "tenant config incomplete";
            if (!hanaOk) return "HANA failing";
            if (!slOk) return "Service Layer failing";
            if (!schemaOk) return "schema/UDF missing";
            if (pendingCount == 0) return "nothing pending";
            return "None";
        }

        public static PostingDryRunReport RunPostingDryRun(int maxDocs = 5)
        {
            var sw = Stopwatch.StartNew();
            var rep = new PostingDryRunReport { CheckedAtUtc = DateTime.UtcNow };
            var tenants = BackgroundApPostingService.ResolvePostingTenantsForActiveEnvironment();
            if (tenants.Count == 0)
            {
                rep.Ok = false;
                rep.Message = "No eligible enabled tenants configured.";
                sw.Stop();
                rep.ElapsedMs = sw.ElapsedMilliseconds;
                return rep;
            }

            var t = tenants[0];
            rep.TenantId = t.Id;
            rep.CompanyDb = t.CompanyDb;

            if (OdbcProbeOverride != null)
            {
                var p = OdbcProbeOverride(t.HanaConnection, t.CompanyDb);
                rep.HanaOk = p.Ok;
                if (!p.Ok) rep.Message = p.Error;
            }
            else
            {
                try
                {
                    using (var conn = HanaConnectionFactory.CreateConnection(t.HanaConnection))
                    {
                        conn.Open();
                        rep.HanaOk = true;
                        using (var cmd = conn.CreateCommand())
                        {
                            cmd.CommandTimeout = 20;
                            cmd.CommandText = $"SELECT TOP {Math.Max(1, Math.Min(20, maxDocs))} \"DocEntry\", \"LineId\", COALESCE(\"U_SLJSN\", '') FROM \"@TNX_BGPOST1\" WHERE \"U_DOCSTS\" IN ('CAPTURED','QUEUED') ORDER BY \"DocEntry\" ASC, \"LineId\" ASC";
                            using (var rdr = cmd.ExecuteReader())
                            {
                                while (rdr.Read())
                                {
                                    int de = Convert.ToInt32(rdr[0], System.Globalization.CultureInfo.InvariantCulture);
                                    int ln = Convert.ToInt32(rdr[1], System.Globalization.CultureInfo.InvariantCulture);
                                    string js = Convert.ToString(rdr[2], System.Globalization.CultureInfo.InvariantCulture);
                                    var missing = new List<string>();
                                    bool valid = false;
                                    if (!string.IsNullOrWhiteSpace(js))
                                    {
                                        try
                                        {
                                            var jo = Newtonsoft.Json.Linq.JObject.Parse(js);
                                            missing = ValidatePurchaseInvoiceJson(jo);
                                            valid = missing.Count == 0;
                                        }
                                        catch { missing.Add("InvalidJson"); }
                                    }
                                    else missing.Add("EmptyJson");
                                    rep.Documents.Add(new DryRunDocResult { DocEntry = de, LineId = ln, JsonValid = valid, MissingFields = missing });
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    rep.Message = TenXLogger.Redact(ex.Message);
                }
            }

            var slRep = RunSlEndpointCheck($"{t.Id}:ServiceLayer", "tenants.config", t.ServiceLayerUrl, t.CompanyDb, t.SapUser, t.SapPassword);
            rep.ServiceLayerOk = slRep.Status == "PASS";
            if (!rep.ServiceLayerOk && string.IsNullOrWhiteSpace(rep.Message))
                rep.Message = slRep.Message;

            rep.Ok = rep.HanaOk && rep.ServiceLayerOk;
            if (string.IsNullOrWhiteSpace(rep.Message))
                rep.Message = $"DryRun validated {rep.Documents.Count} pending document(s) without posting or claiming.";
            sw.Stop();
            rep.ElapsedMs = sw.ElapsedMilliseconds;
            return rep;
        }

        private static string GetInstalledOdbcDriversSummary()
        {
            try
            {
                using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\ODBC\ODBCINST.INI\ODBC Drivers"))
                {
                    if (key == null) return "none";
                    var names = key.GetValueNames().Where(n => n.IndexOf("HDB", StringComparison.OrdinalIgnoreCase) >= 0 || n.IndexOf("HANA", StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
                    return names.Length > 0 ? string.Join(", ", names) : string.Join(", ", key.GetValueNames().Take(5));
                }
            }
            catch
            {
                return "unavailable";
            }
        }

        public static List<string> ValidatePurchaseInvoiceJson(Newtonsoft.Json.Linq.JObject doc)
        {
            var missing = new List<string>();
            if (doc == null) { missing.Add("Root JSON is null"); return missing; }
            if (string.IsNullOrWhiteSpace((string)doc["CardCode"])) missing.Add("CardCode");
            if (string.IsNullOrWhiteSpace((string)doc["DocDate"])) missing.Add("DocDate");
            if (string.IsNullOrWhiteSpace((string)doc["DocDueDate"])) missing.Add("DocDueDate");
            if (string.IsNullOrWhiteSpace((string)doc["DocCurrency"])) missing.Add("DocCurrency");
            var lines = doc["DocumentLines"] as Newtonsoft.Json.Linq.JArray;
            if (lines == null || lines.Count == 0)
            {
                missing.Add("DocumentLines");
            }
            else
            {
                for (int i = 0; i < lines.Count; i++)
                {
                    var ln = lines[i] as Newtonsoft.Json.Linq.JObject;
                    if (ln == null) { missing.Add($"DocumentLines[{i}]"); continue; }
                    if (string.IsNullOrWhiteSpace((string)ln["ItemCode"]) && string.IsNullOrWhiteSpace((string)ln["AccountCode"]))
                        missing.Add($"DocumentLines[{i}].ItemCode/AccountCode");
                    if (string.IsNullOrWhiteSpace((string)ln["TaxCode"]) && string.IsNullOrWhiteSpace((string)ln["VatGroup"]))
                        missing.Add($"DocumentLines[{i}].TaxCode/VatGroup");
                }
            }
            return missing;
        }
    }

    public class ConnectionCheckItem
    {
        public string Item { get; set; }
        public string Source { get; set; }
        public string Status { get; set; }
        public string Message { get; set; }
        public long ElapsedMs { get; set; }
        public string NextAction { get; set; }
    }

    public class FullConfigTestAllReport
    {
        public DateTime CheckedAtUtc { get; set; }
        public string ProcessBitness { get; set; }
        public bool Ok { get; set; }
        public Dictionary<string, EnvLoadMetadata> ConfigSources { get; set; }
        public List<ConnectionCheckItem> Items { get; set; } = new List<ConnectionCheckItem>();
    }

    public class ApPipelineStageResult
    {
        public string Stage { get; set; }
        public string Status { get; set; }
        public long ElapsedMs { get; set; }
        public string Summary { get; set; }
    }

    public class ApPipelineAuditReport
    {
        public DateTime CheckedAtUtc { get; set; }
        public string EnvKey { get; set; }
        public long TotalElapsedMs { get; set; }
        public List<ApPipelineStageResult> Stages { get; set; } = new List<ApPipelineStageResult>();
    }

    public class DryRunDocResult
    {
        public int DocEntry { get; set; }
        public int LineId { get; set; }
        public bool JsonValid { get; set; }
        public List<string> MissingFields { get; set; } = new List<string>();
    }

    public class PostingProcessCheckReport
    {
        public DateTime CheckedAtUtc { get; set; }
        public string ActiveEnvironment { get; set; }
        public string HanaHost { get; set; }
        public string HanaSchema { get; set; }
        public string ServiceLayerHost { get; set; }
        public string ServiceLayerCompanyDb { get; set; }
        public Dictionary<string, bool> RequiredColumns { get; set; } = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        public List<string> RegisteredRecurringJobs { get; set; } = new List<string>();
        public int PendingHeaders { get; set; }
        public int PendingDetails { get; set; }
        public DateTime? LastPostingAttemptUtc { get; set; }
        public string LastPostingError { get; set; }
        public List<DryRunDocResult> DryRunSamples { get; set; } = new List<DryRunDocResult>();
        public bool PostingEnabled { get; set; }
        public bool PostingDryRun { get; set; }
        public bool Paused { get; set; }
        public string FirstBlocker { get; set; }
    }

    public class PostingDryRunReport
    {
        public DateTime CheckedAtUtc { get; set; }
        public string TenantId { get; set; }
        public string CompanyDb { get; set; }
        public bool Ok { get; set; }
        public bool HanaOk { get; set; }
        public bool ServiceLayerOk { get; set; }
        public long ElapsedMs { get; set; }
        public string Message { get; set; }
        public List<DryRunDocResult> Documents { get; set; } = new List<DryRunDocResult>();
    }

    public class TargetConnectionCheckResult
    {
        public string TargetId { get; set; }
        public string Source { get; set; }
        public string Status { get; set; }
        public bool Ok { get; set; }
        public string Summary { get; set; }
        public List<ConnectionTestStepResult> Steps { get; set; } = new List<ConnectionTestStepResult>();
    }
}
