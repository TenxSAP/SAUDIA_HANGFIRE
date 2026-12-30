using System;
using System.Collections.Generic;
using System.Configuration;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Web;
using System.Web.Mvc;
using HangfireTemplate.Services;

namespace HangfireTemplate.Filters
{
    /// <summary>
    /// Protects state-changing and configuration/diagnostic endpoints using AllowedIps
    /// (default: localhost + server local IPv4 subnets) and optional Admin:Key header.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
    public sealed class AdminAccessGuardAttribute : ActionFilterAttribute
    {
        internal static Func<HttpContextBase, bool> AccessOverrideForTesting;

        public override void OnActionExecuting(ActionExecutingContext filterContext)
        {
            if (filterContext == null) return;
            var http = filterContext.HttpContext;

            if (AccessOverrideForTesting != null)
            {
                bool allowedMock = AccessOverrideForTesting(http);
                if (!allowedMock)
                {
                    Deny(filterContext, http?.Request?.UserHostAddress ?? "mock");
                }
                return;
            }

            // Direct controller invocation in unit tests without an HTTP host
            if (http == null || http.Request == null)
            {
                return;
            }

            string adminKeyCfg = (ConfigurationManager.AppSettings["Admin:Key"] ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(adminKeyCfg))
            {
                string hdrKey = (http.Request.Headers["X-Admin-Key"] ?? string.Empty).Trim();
                if (!string.Equals(hdrKey, adminKeyCfg, StringComparison.Ordinal))
                {
                    Deny(filterContext, http.Request.UserHostAddress ?? "unknown");
                    return;
                }
            }

            // Authenticated Forms users may access from any PC after signing in
            if (http.User?.Identity != null && http.User.Identity.IsAuthenticated)
            {
                return;
            }

            string remoteIp = (http.Request.UserHostAddress ?? string.Empty).Trim();
            if (!IsIpAllowed(remoteIp))
            {
                Deny(filterContext, remoteIp);
                return;
            }
        }

        internal static bool IsIpAllowed(string remoteIp)
        {
            if (string.IsNullOrWhiteSpace(remoteIp)) return false;
            if (string.Equals(remoteIp, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(remoteIp, "::1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(remoteIp, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string allowedRaw = (ConfigurationManager.AppSettings["Admin:AllowedIps"] ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(allowedRaw))
            {
                var tokens = allowedRaw.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(t => t.Trim())
                    .Where(t => t.Length > 0);
                foreach (var tok in tokens)
                {
                    if (string.Equals(tok, "*", StringComparison.OrdinalIgnoreCase)) return true;
                    if (string.Equals(tok, remoteIp, StringComparison.OrdinalIgnoreCase)) return true;
                    if (tok.EndsWith(".*", StringComparison.OrdinalIgnoreCase))
                    {
                        string prefix = tok.Substring(0, tok.Length - 1);
                        if (remoteIp.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
                    }
                }
                return false;
            }

            // Default: allow localhost + same /24 subnet as any local server IPv4 address
            if (IPAddress.TryParse(remoteIp, out var ip))
            {
                if (IPAddress.IsLoopback(ip)) return true;
                if (ip.AddressFamily == AddressFamily.InterNetwork)
                {
                    byte[] rBytes = ip.GetAddressBytes();
                    try
                    {
                        var localAddrs = Dns.GetHostAddresses(Dns.GetHostName());
                        foreach (var la in localAddrs)
                        {
                            if (la.AddressFamily == AddressFamily.InterNetwork)
                            {
                                byte[] lBytes = la.GetAddressBytes();
                                if (lBytes[0] == rBytes[0] && lBytes[1] == rBytes[1] && lBytes[2] == rBytes[2])
                                    return true;
                            }
                        }
                    }
                    catch { }
                }
            }
            return false;
        }

        private static void Deny(ActionExecutingContext filterContext, string remoteIp)
        {
            string path = filterContext.HttpContext?.Request?.RawUrl ?? "-";
            TenXLogger.Warn("Security", "-", "-", "-", "ADMIN_ACCESS_DENIED",
                $"HTTP 403 denied request to {path} from {remoteIp}");
            if (filterContext.HttpContext?.Response != null)
            {
                filterContext.HttpContext.Response.TrySkipIisCustomErrors = true;
            }
            filterContext.Result = new HttpStatusCodeResult(403, "Forbidden: admin access denied.");
        }
    }
}
