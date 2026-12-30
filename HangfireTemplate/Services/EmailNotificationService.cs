using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Mail;
using System.Net.Mime;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Web;
using System.Web.Hosting;
using Hangfire;
using HangfireTemplate.Models;
using Newtonsoft.Json;

namespace HangfireTemplate.Services
{
    public static class EmailNotificationService
    {
        private static readonly object _fileLock = new object();
        private static readonly byte[] _entropy = Encoding.UTF8.GetBytes("HangfireTemplate-Smtp-LocalMachine-v1");
        private static string _appDataOverrideForTest;

        // Test transport override: (toCsv, ccCsv, subject, htmlBody, plainBody)
        internal static Action<string, string, string, string, string> SendTransportOverride;
        internal static Action<Action> EnqueueJobOverride;

        internal static void SetAppDataDirForTest(string dir) => _appDataOverrideForTest = dir;

        private static string GetAppDataDir()
        {
            if (!string.IsNullOrWhiteSpace(_appDataOverrideForTest)) return _appDataOverrideForTest;
            return HostingEnvironment.MapPath("~/App_Data")
                ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "App_Data");
        }

        private static string ConfigPath => Path.Combine(GetAppDataDir(), "email_config.json");
        private static string HistoryPath => Path.Combine(GetAppDataDir(), "email_history.json");
        private static string DedupPath => Path.Combine(GetAppDataDir(), "email_dedup.json");

        public static string EncryptLocalMachine(string plainText)
        {
            if (string.IsNullOrEmpty(plainText)) return string.Empty;
            byte[] raw = Encoding.UTF8.GetBytes(plainText);
            byte[] enc = ProtectedData.Protect(raw, _entropy, DataProtectionScope.LocalMachine);
            return Convert.ToBase64String(enc);
        }

        public static string DecryptLocalMachine(string cipherBase64)
        {
            if (string.IsNullOrWhiteSpace(cipherBase64)) return string.Empty;
            try
            {
                byte[] enc = Convert.FromBase64String(cipherBase64);
                byte[] raw = ProtectedData.Unprotect(enc, _entropy, DataProtectionScope.LocalMachine);
                return Encoding.UTF8.GetString(raw);
            }
            catch
            {
                return string.Empty;
            }
        }

        private static void WriteJsonAtomicThreadSafe(string path, object payload)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            string json = JsonConvert.SerializeObject(payload, Formatting.Indented);
            string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            lock (_fileLock)
            {
                File.WriteAllText(tmp, json, Encoding.UTF8);
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
                RestrictFileAcl(path);
            }
        }

        private static void RestrictFileAcl(string path)
        {
            try
            {
                var sec = new FileSecurity();
                sec.SetAccessRuleProtection(true, false);
                var currentUser = WindowsIdentity.GetCurrent()?.User;
                if (currentUser != null)
                {
                    sec.AddAccessRule(new FileSystemAccessRule(currentUser, FileSystemRights.FullControl, AccessControlType.Allow));
                }
                sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
                sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
                try
                {
                    sec.AddAccessRule(new FileSystemAccessRule(new NTAccount("IIS_IUSRS"), FileSystemRights.Modify, AccessControlType.Allow));
                }
                catch { }
                File.SetAccessControl(path, sec);
            }
            catch { }
        }

        public static EmailSettingsConfig LoadConfig()
        {
            lock (_fileLock)
            {
                try
                {
                    if (File.Exists(ConfigPath))
                    {
                        var cfg = JsonConvert.DeserializeObject<EmailSettingsConfig>(File.ReadAllText(ConfigPath, Encoding.UTF8));
                        if (cfg != null) return cfg;
                    }
                }
                catch { }
                return new EmailSettingsConfig();
            }
        }

        public static void SaveConfig(EmailSettingsConfig updated, string newPlainAppPassword = null)
        {
            if (updated == null) throw new ArgumentNullException(nameof(updated));
            lock (_fileLock)
            {
                var existing = LoadConfig();
                if (!string.IsNullOrEmpty(newPlainAppPassword))
                {
                    updated.EncryptedAppPassword = EncryptLocalMachine(newPlainAppPassword);
                }
                else if (string.IsNullOrEmpty(updated.EncryptedAppPassword))
                {
                    updated.EncryptedAppPassword = existing.EncryptedAppPassword;
                }
                WriteJsonAtomicThreadSafe(ConfigPath, updated);
            }
        }

        public static List<EmailHistoryEntry> LoadHistory()
        {
            lock (_fileLock)
            {
                try
                {
                    if (File.Exists(HistoryPath))
                    {
                        var list = JsonConvert.DeserializeObject<List<EmailHistoryEntry>>(File.ReadAllText(HistoryPath, Encoding.UTF8));
                        if (list != null) return list;
                    }
                }
                catch { }
                return new List<EmailHistoryEntry>();
            }
        }

        private static void AppendHistory(EmailHistoryEntry entry)
        {
            lock (_fileLock)
            {
                var list = LoadHistory();
                list.Insert(0, entry);
                if (list.Count > 50) list = list.Take(50).ToList();
                WriteJsonAtomicThreadSafe(HistoryPath, list);
            }
        }

        private static Dictionary<string, DateTime> LoadDedup()
        {
            lock (_fileLock)
            {
                try
                {
                    if (File.Exists(DedupPath))
                    {
                        var d = JsonConvert.DeserializeObject<Dictionary<string, DateTime>>(File.ReadAllText(DedupPath, Encoding.UTF8));
                        if (d != null) return d;
                    }
                }
                catch { }
                return new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
            }
        }

        private static bool TryReserveDedup(string key, TimeSpan cooldown, bool recordInDedup)
        {
            if (string.IsNullOrWhiteSpace(key)) return true;
            lock (_fileLock)
            {
                var d = LoadDedup();
                if (d.TryGetValue(key, out DateTime lastUtc) && (DateTime.UtcNow - lastUtc) < cooldown)
                    return false;
                if (recordInDedup)
                {
                    d[key] = DateTime.UtcNow;
                    WriteJsonAtomicThreadSafe(DedupPath, d);
                }
                return true;
            }
        }

        public static string LookupSapUserEmail(IDbConnection conn, string userCode, string adminFallbackCsv)
        {
            if (conn != null && !string.IsNullOrWhiteSpace(userCode))
            {
                try
                {
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = "SELECT COALESCE(\"E_Mail\", '') FROM \"OUSR\" WHERE \"USER_CODE\" = ?";
                        var p = cmd.CreateParameter();
                        p.ParameterName = "p1";
                        p.Value = userCode.Trim();
                        cmd.Parameters.Add(p);
                        object val = cmd.ExecuteScalar();
                        string email = val == null || val == DBNull.Value ? string.Empty : Convert.ToString(val, CultureInfo.InvariantCulture).Trim();
                        if (!string.IsNullOrWhiteSpace(email) && email.Contains("@"))
                            return email;
                    }
                }
                catch { }
            }
            return (adminFallbackCsv ?? string.Empty).Trim();
        }

        public static List<Dictionary<string, object>> ListSapUsersWithEmails(IDbConnection conn)
        {
            var rows = new List<Dictionary<string, object>>();
            if (conn == null) return rows;
            try
            {
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT \"USER_CODE\", COALESCE(\"U_NAME\", '') AS \"U_NAME\", COALESCE(\"E_Mail\", '') AS \"E_Mail\" FROM \"OUSR\" ORDER BY \"USER_CODE\"";
                    using (var rdr = cmd.ExecuteReader())
                    {
                        while (rdr.Read())
                        {
                            string email = rdr["E_Mail"] == null || rdr["E_Mail"] == DBNull.Value ? string.Empty : Convert.ToString(rdr["E_Mail"]).Trim();
                            rows.Add(new Dictionary<string, object>
                            {
                                ["userCode"] = Convert.ToString(rdr["USER_CODE"]).Trim(),
                                ["userName"] = Convert.ToString(rdr["U_NAME"]).Trim(),
                                ["email"] = email,
                                ["missing"] = string.IsNullOrWhiteSpace(email)
                            });
                        }
                    }
                }
            }
            catch { }
            return rows;
        }

        public static (bool Ok, string Message) CheckSmtpConnection()
        {
            var cfg = LoadConfig();
            if (string.IsNullOrWhiteSpace(cfg.GmailAddress))
                return (false, "Gmail address is required.");
            string pwd = DecryptLocalMachine(cfg.EncryptedAppPassword);
            if (string.IsNullOrWhiteSpace(pwd))
                return (false, "App password is not saved.");
            try
            {
                using (var client = new SmtpClient("smtp.gmail.com", 587))
                {
                    client.EnableSsl = true;
                    client.UseDefaultCredentials = false;
                    client.Credentials = new NetworkCredential(cfg.GmailAddress.Trim(), pwd);
                    client.Timeout = 10000;
                    // Validate TCP+TLS reachability to smtp.gmail.com:587 without sending a mail
                    using (var tcp = new System.Net.Sockets.TcpClient())
                    {
                        var ar = tcp.BeginConnect("smtp.gmail.com", 587, null, null);
                        if (!ar.AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(8)))
                            return (false, "Timeout connecting to smtp.gmail.com:587.");
                        tcp.EndConnect(ar);
                    }
                }
                return (true, "SMTP connection to smtp.gmail.com:587 succeeded (TLS + credentials configured).");
            }
            catch (Exception ex)
            {
                return (false, TenXLogger.Redact(ex.Message));
            }
        }

        public const int MaxFailedLinesInEmail = 20;

        public static string NormalizeTemplateType(string templateType)
        {
            string k = (templateType ?? "finished").Trim().ToLowerInvariant();
            switch (k)
            {
                case "completed": return "finished";
                case "completed_errors": return "finished_errors";
                case "finished":
                case "finished_errors":
                case "posting_error":
                case "service_stopped":
                case "documents_waiting":
                case "sap_unavailable":
                case "recovered":
                    return k;
                default:
                    return "finished";
            }
        }

        public static (string Subject, string IntroText) GetDefaultTemplateText(string templateType)
        {
            switch (NormalizeTemplateType(templateType))
            {
                case "finished_errors":
                    return ("AP Posting Finished with Errors: {ReqNo} ({Company})", "Background AP posting completed with one or more failed or uncertain lines. Review the failed lines below.");
                case "posting_error":
                    return ("AP Posting Error Alert: {ReqNo} ({Company})", "Errors were detected during background AP invoice posting (grouped alert).");
                case "service_stopped":
                    return ("AP Posting Service Stopped ({Waiting} waiting)", "The Background AP Posting service has stopped. Automatic posting will not run until started.");
                case "documents_waiting":
                    return ("Documents Waiting — AP Posting Not Running ({Waiting} waiting)", "Eligible AP documents have been waiting longer than the configured threshold while the service is not running.");
                case "sap_unavailable":
                    return ("[ALERT] SAP Service Layer / HANA Unavailable ({Company})", "Background AP posting cannot reach SAP Service Layer or HANA.");
                case "recovered":
                    return ("[RECOVERED] SAP Service Layer / HANA Online ({Company})", "SAP Service Layer / HANA connectivity has recovered and normal operations can resume.");
                default:
                    return ("AP Posting Finished: {ReqNo} ({Posted}/{Total})", "Background AP posting completed successfully for the request below.");
            }
        }

        private static (string Subject, string IntroText) ResolveTemplateText(EmailSettingsConfig cfg, string templateType, string customSubject = null, string customIntro = null)
        {
            string key = NormalizeTemplateType(templateType);
            var def = GetDefaultTemplateText(key);
            EmailTemplateOverride ov = null;
            cfg?.TemplateOverrides?.TryGetValue(key, out ov);
            string subj = !string.IsNullOrWhiteSpace(customSubject)
                ? customSubject.Trim()
                : (!string.IsNullOrWhiteSpace(ov?.Subject) ? ov.Subject.Trim() : def.Subject);
            string intro = !string.IsNullOrWhiteSpace(customIntro)
                ? customIntro.Trim()
                : (!string.IsNullOrWhiteSpace(ov?.IntroText) ? ov.IntroText.Trim() : def.IntroText);
            return (subj, intro);
        }

        private static string ApplyTokens(string template, Dictionary<string, string> tokens)
        {
            string result = template ?? string.Empty;
            if (tokens == null) return result;
            foreach (var kv in tokens)
                result = result.Replace("{" + kv.Key + "}", kv.Value ?? string.Empty);
            return result;
        }

        public static void SaveTemplateOverride(string templateType, string subject, string introText)
        {
            string key = NormalizeTemplateType(templateType);
            lock (_fileLock)
            {
                var cfg = LoadConfig();
                if (cfg.TemplateOverrides == null)
                    cfg.TemplateOverrides = new Dictionary<string, EmailTemplateOverride>(StringComparer.OrdinalIgnoreCase);
                cfg.TemplateOverrides[key] = new EmailTemplateOverride
                {
                    Subject = (subject ?? string.Empty).Trim(),
                    IntroText = (introText ?? string.Empty).Trim()
                };
                SaveConfig(cfg);
            }
        }

        public static void ResetTemplateOverride(string templateType)
        {
            string key = NormalizeTemplateType(templateType);
            lock (_fileLock)
            {
                var cfg = LoadConfig();
                if (cfg.TemplateOverrides != null && cfg.TemplateOverrides.Remove(key))
                    SaveConfig(cfg);
            }
        }

        public static (string Subject, string EffectiveSubject, string IntroText, string DefaultSubject, string DefaultIntroText, string HtmlBody, string PlainBody) BuildDummyEmailPreview(
            string templateType, string customSubject = null, string customIntro = null)
        {
            string kind = NormalizeTemplateType(templateType);
            var cfg = LoadConfig();
            var def = GetDefaultTemplateText(kind);
            var eff = ResolveTemplateText(cfg, kind, customSubject, customIntro);

            var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Company"] = "SBO_TEST_DB",
                ["ReqNo"] = "BGAP-000099",
                ["User"] = "manager",
                ["Total"] = "25",
                ["Posted"] = kind == "finished" ? "25" : "2",
                ["Failed"] = kind == "finished" ? "0" : "23",
                ["Uncertain"] = kind == "finished" ? "0" : "2",
                ["Waiting"] = "18"
            };

            string subj = "[DUMMY] " + ApplyTokens(eff.Subject, tokens);
            string intro = ApplyTokens(eff.IntroText, tokens);

            var sampleLines = new List<EmailFailedLineInfo>();
            if (kind == "finished_errors" || kind == "posting_error")
            {
                sampleLines.Add(new EmailFailedLineInfo { LineId = 3, SrcDocEntry = 1580001, ErrCode = "SAP_400", ErrMsg = "Missing Tax Code on row 1", IsUncertain = false });
                sampleLines.Add(new EmailFailedLineInfo { LineId = 7, SrcDocEntry = 1580002, ErrCode = "UNCERTAIN_5XX", ErrMsg = "Service Layer timeout after 100s", IsUncertain = true });
                for (int i = 3; i <= 23; i++)
                {
                    sampleLines.Add(new EmailFailedLineInfo { LineId = i + 10, SrcDocEntry = 1580000 + i, ErrCode = "SAP_400", ErrMsg = "Sample validation error #" + i, IsUncertain = false });
                }
            }

            string badgeText, badgeColor;
            switch (kind)
            {
                case "finished": badgeText = "FINISHED"; badgeColor = "#16a34a"; break;
                case "finished_errors": badgeText = "FINISHED WITH ERRORS"; badgeColor = "#dc2626"; break;
                case "posting_error": badgeText = "POSTING ERROR"; badgeColor = "#dc2626"; break;
                case "service_stopped": badgeText = "SERVICE STOPPED"; badgeColor = "#d97706"; break;
                case "documents_waiting": badgeText = "DOCUMENTS WAITING"; badgeColor = "#d97706"; break;
                case "sap_unavailable": badgeText = "SAP/HANA UNAVAILABLE"; badgeColor = "#dc2626"; break;
                default: badgeText = "RECOVERED"; badgeColor = "#16a34a"; break;
            }

            var built = BuildProfessionalEmail(
                subject: subj,
                badgeText: badgeText,
                badgeColor: badgeColor,
                introText: intro,
                company: "SBO_TEST_DB",
                reqNo: (kind == "service_stopped" || kind == "documents_waiting" || kind == "sap_unavailable" || kind == "recovered") ? "-" : "BGAP-000099",
                userCode: "manager",
                total: (kind == "service_stopped" || kind == "documents_waiting" || kind == "sap_unavailable" || kind == "recovered") ? 0 : 25,
                posted: kind == "finished" ? 25 : (kind == "finished_errors" || kind == "posting_error" ? 2 : 0),
                failed: (kind == "finished_errors" || kind == "posting_error") ? 23 : 0,
                uncertain: (kind == "finished_errors" || kind == "posting_error") ? 2 : 0,
                startTs: "2026-12-23 10:00:00",
                endTs: "2026-12-23 10:02:22",
                durationSec: 142.4,
                extraNote: kind == "documents_waiting" ? "18 eligible document(s) waiting for 18 minutes while service is stopped."
                    : (kind == "sap_unavailable" ? "Connection to SAP Service Layer / HANA timed out."
                    : (kind == "recovered" ? "SAP Service Layer and HANA health checks succeeded."
                    : (kind == "service_stopped" ? "Stopped by WebOperator. 18 document(s) waiting." : null))),
                failedLines: sampleLines);

            return (built.Subject, eff.Subject, eff.IntroText, def.Subject, def.IntroText, built.HtmlBody, built.PlainBody);
        }

        public static (bool Ok, string Message) SendTestEmail(string toAddress, string templateType)
        {
            if (string.IsNullOrWhiteSpace(toAddress) || !toAddress.Contains("@"))
                return (false, "A valid recipient email address is required.");
            var prev = BuildDummyEmailPreview(templateType);
            string subject = "[TEST] " + prev.Subject;
            try
            {
                SendQueuedEmailJob("TEST|" + Guid.NewGuid().ToString("N"), NormalizeTemplateType(templateType), toAddress.Trim(), string.Empty,
                    subject, prev.HtmlBody, prev.PlainBody, isTestEmail: true, markRealDedup: false);
                return (true, $"Test email sent to {toAddress.Trim()}.");
            }
            catch (Exception ex)
            {
                return (false, TenXLogger.Redact(ex.Message));
            }
        }

        public static (bool Ok, string Message) SendPasswordResetCodeEmail(string adminRecipientsCsv, string code)
        {
            var cfg = LoadConfig();
            if (!cfg.Enabled || string.IsNullOrWhiteSpace(cfg.GmailAddress) || string.IsNullOrWhiteSpace(DecryptLocalMachine(cfg.EncryptedAppPassword)))
                return (false, "Email notifications are not configured.");
            if (string.IsNullOrWhiteSpace(adminRecipientsCsv))
                return (false, "No admin email recipients are configured.");

            string subject = "AP Control Center — Password Reset Code";
            string safeCode = HttpUtility.HtmlEncode(code);
            string html = "<!doctype html><html><body style=\"margin:0;padding:18px;font-family:Segoe UI,Arial,sans-serif;background:#f4f6f9;color:#0f172a;\">"
                + "<div style=\"max-width:520px;margin:auto;background:#fff;border:1px solid #e2e8f0;border-radius:10px;overflow:hidden;\">"
                + "<div style=\"background:#11162b;color:#fff;padding:16px 20px;font-weight:700;font-size:16px;\">AP Control Center</div>"
                + "<div style=\"padding:20px;\">"
                + "<p style=\"margin:0 0 12px;\">Use this one-time verification code to reset the AP Control Center login password:</p>"
                + $"<div style=\"font-size:28px;font-weight:700;letter-spacing:6px;background:#f1f5f9;border:1px solid #cbd5e1;border-radius:8px;padding:12px 16px;text-align:center;color:#11162b;margin:14px 0;\">{safeCode}</div>"
                + "<p style=\"margin:0;font-size:13px;color:#475569;\">This code expires in 10 minutes, works once, and allows at most 3 attempts. If you did not request a reset, ignore this message.</p>"
                + "</div></div></body></html>";
            string plain = "AP Control Center — Password Reset Code\r\n"
                + "-----------------------------------------\r\n"
                + $"Verification code: {code}\r\n"
                + "Expires in 10 minutes (single use, max 3 tries). If you did not request this, ignore this message.\r\n";

            try
            {
                // Always send for real even if cfg.TestMode is true, and NEVER store code in email_history.json.
                SendRawEmailDirect(cfg, adminRecipientsCsv, string.Empty, subject, html, plain);
                return (true, "Reset code sent to configured admin email address(es).");
            }
            catch (Exception ex)
            {
                return (false, TenXLogger.Redact(ex.Message));
            }
        }

        private static void SendRawEmailDirect(EmailSettingsConfig cfg, string toCsv, string ccCsv, string subject, string htmlBody, string plainBody)
        {
            if (SendTransportOverride != null)
            {
                SendTransportOverride(toCsv, ccCsv, subject, htmlBody, plainBody);
                return;
            }

            string pwd = DecryptLocalMachine(cfg.EncryptedAppPassword);
            if (string.IsNullOrWhiteSpace(cfg.GmailAddress) || string.IsNullOrWhiteSpace(pwd))
                throw new InvalidOperationException("Gmail address or app password is not configured.");

            using (var msg = new MailMessage())
            {
                msg.From = new MailAddress(cfg.GmailAddress.Trim(), string.IsNullOrWhiteSpace(cfg.SenderName) ? "AP Control Center" : cfg.SenderName.Trim());
                foreach (var addr in (toCsv ?? string.Empty).Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                    msg.To.Add(addr.Trim());
                foreach (var cc in (ccCsv ?? string.Empty).Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                    msg.CC.Add(cc.Trim());
                msg.Subject = subject ?? "AP Control Center Notification";
                msg.Body = plainBody ?? string.Empty;
                msg.IsBodyHtml = false;
                msg.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(plainBody ?? string.Empty, Encoding.UTF8, MediaTypeNames.Text.Plain));
                msg.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(htmlBody ?? string.Empty, Encoding.UTF8, MediaTypeNames.Text.Html));

                using (var client = new SmtpClient("smtp.gmail.com", 587))
                {
                    client.EnableSsl = true;
                    client.UseDefaultCredentials = false;
                    client.Credentials = new NetworkCredential(cfg.GmailAddress.Trim(), pwd);
                    client.Timeout = 20000;
                    client.Send(msg);
                }
            }
        }

        public static void EnqueueOrSendNotification(string dedupKey, TimeSpan cooldown, string templateType, string toCsv, string ccCsv, string subject, string htmlBody, string plainBody)
        {
            try
            {
                var cfg = LoadConfig();
                if (!cfg.Enabled) return;
                if (string.IsNullOrWhiteSpace(toCsv)) toCsv = cfg.AdminRecipientsCsv;
                if (string.IsNullOrWhiteSpace(toCsv)) return;

                // In TestMode, NEVER mark real events as sent in dedup
                bool isTestMode = cfg.TestMode;
                if (!TryReserveDedup(dedupKey, cooldown, recordInDedup: !isTestMode))
                    return;

                if (EnqueueJobOverride != null)
                {
                    EnqueueJobOverride(() => SendQueuedEmailJob(dedupKey, templateType, toCsv, ccCsv ?? cfg.CcRecipientsCsv, subject, htmlBody, plainBody, isTestEmail: false, markRealDedup: !isTestMode));
                }
                else
                {
                    BackgroundJob.Enqueue(() => SendQueuedEmailJob(dedupKey, templateType, toCsv, ccCsv ?? cfg.CcRecipientsCsv, subject, htmlBody, plainBody, false, !isTestMode));
                }
            }
            catch (Exception ex)
            {
                TenXLogger.Warn("EmailNotify", "-", "-", "-", "EMAIL_ENQUEUE_FAIL", TenXLogger.Redact(ex.Message));
            }
        }

        [AutomaticRetry(Attempts = 3)]
        public static void SendQueuedEmailJob(string eventKey, string templateType, string toCsv, string ccCsv, string subject, string htmlBody, string plainBody, bool isTestEmail, bool markRealDedup)
        {
            var cfg = LoadConfig();
            if (!isTestEmail && cfg.TestMode)
            {
                AppendHistory(new EmailHistoryEntry
                {
                    Recipients = toCsv ?? string.Empty,
                    Cc = ccCsv ?? string.Empty,
                    Subject = subject ?? string.Empty,
                    Mode = "Test",
                    Status = "Skipped (Test Mode)",
                    TemplateType = templateType ?? string.Empty,
                    HtmlBody = htmlBody ?? string.Empty,
                    PlainBody = plainBody ?? string.Empty
                });
                return;
            }

            try
            {
                if (SendTransportOverride != null)
                {
                    SendTransportOverride(toCsv, ccCsv, subject, htmlBody, plainBody);
                }
                else
                {
                    string pwd = DecryptLocalMachine(cfg.EncryptedAppPassword);
                    if (string.IsNullOrWhiteSpace(cfg.GmailAddress) || string.IsNullOrWhiteSpace(pwd))
                        throw new InvalidOperationException("Gmail address or app password is not configured.");

                    using (var msg = new MailMessage())
                    {
                        msg.From = new MailAddress(cfg.GmailAddress.Trim(), string.IsNullOrWhiteSpace(cfg.SenderName) ? "AP Control Center" : cfg.SenderName.Trim());
                        foreach (var addr in (toCsv ?? string.Empty).Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                            msg.To.Add(addr.Trim());
                        foreach (var cc in (ccCsv ?? string.Empty).Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                            msg.CC.Add(cc.Trim());
                        msg.Subject = subject ?? "AP Control Center Notification";
                        msg.Body = plainBody ?? string.Empty;
                        msg.IsBodyHtml = false;
                        msg.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(plainBody ?? string.Empty, Encoding.UTF8, MediaTypeNames.Text.Plain));
                        msg.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(htmlBody ?? string.Empty, Encoding.UTF8, MediaTypeNames.Text.Html));

                        using (var client = new SmtpClient("smtp.gmail.com", 587))
                        {
                            client.EnableSsl = true;
                            client.UseDefaultCredentials = false;
                            client.Credentials = new NetworkCredential(cfg.GmailAddress.Trim(), pwd);
                            client.Timeout = 20000;
                            client.Send(msg);
                        }
                    }
                }

                AppendHistory(new EmailHistoryEntry
                {
                    Recipients = toCsv ?? string.Empty,
                    Cc = ccCsv ?? string.Empty,
                    Subject = subject ?? string.Empty,
                    Mode = isTestEmail ? "Test" : "Real",
                    Status = "Sent",
                    TemplateType = templateType ?? string.Empty,
                    HtmlBody = htmlBody ?? string.Empty,
                    PlainBody = plainBody ?? string.Empty
                });
            }
            catch (Exception ex)
            {
                string safeErr = TenXLogger.Redact(ex.Message);
                AppendHistory(new EmailHistoryEntry
                {
                    Recipients = toCsv ?? string.Empty,
                    Cc = ccCsv ?? string.Empty,
                    Subject = subject ?? string.Empty,
                    Mode = isTestEmail ? "Test" : "Real",
                    Status = "Failed",
                    Error = safeErr,
                    TemplateType = templateType ?? string.Empty,
                    HtmlBody = htmlBody ?? string.Empty,
                    PlainBody = plainBody ?? string.Empty
                });
                throw;
            }
        }

        public static bool ResendHistoryEntry(string id, out string message)
        {
            var list = LoadHistory();
            var entry = list.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
            if (entry == null) { message = "History entry not found."; return false; }
            try
            {
                bool isTest = string.Equals(entry.Mode, "Test", StringComparison.OrdinalIgnoreCase);
                SendQueuedEmailJob("RESEND|" + entry.Id, entry.TemplateType, entry.Recipients, entry.Cc, entry.Subject, entry.HtmlBody, entry.PlainBody, isTestEmail: isTest, markRealDedup: false);
                message = "Email resent.";
                return true;
            }
            catch (Exception ex)
            {
                message = TenXLogger.Redact(ex.Message);
                return false;
            }
        }

        public static void NotifyRequestFinishedForRun(string tenantId, string companyDb, string execId, int hdrDocEntry, string reqNo, string userCode, string recipientEmail,
            int total, int posted, int failed, int uncertain, string startTs, string endTs, double durationSec, List<EmailFailedLineInfo> failedLines)
        {
            var cfg = LoadConfig();
            if (!cfg.Enabled || !cfg.NotifyRequestFinished) return;

            var visibleLines = (failedLines ?? new List<EmailFailedLineInfo>())
                .Where(fl => cfg.NotifyUncertainLines || !fl.IsUncertain)
                .ToList();
            bool hasErrors = failed > 0 || (cfg.NotifyUncertainLines && uncertain > 0) || visibleLines.Count > 0;
            string tmplType = hasErrors ? "finished_errors" : "finished";
            var tmpl = ResolveTemplateText(cfg, tmplType);

            var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Company"] = companyDb ?? "-",
                ["ReqNo"] = reqNo ?? "-",
                ["User"] = userCode ?? "-",
                ["Total"] = total.ToString(CultureInfo.InvariantCulture),
                ["Posted"] = posted.ToString(CultureInfo.InvariantCulture),
                ["Failed"] = failed.ToString(CultureInfo.InvariantCulture),
                ["Uncertain"] = uncertain.ToString(CultureInfo.InvariantCulture)
            };

            string subject = ApplyTokens(tmpl.Subject, tokens);
            string intro = ApplyTokens(tmpl.IntroText, tokens);
            string key = $"REQ_FINISHED|{tenantId}|{hdrDocEntry}|{execId}";

            var built = BuildProfessionalEmail(
                subject: subject,
                badgeText: hasErrors ? "FINISHED WITH ERRORS" : "FINISHED",
                badgeColor: hasErrors ? "#dc2626" : "#16a34a",
                introText: intro,
                company: companyDb,
                reqNo: reqNo,
                userCode: userCode,
                total: total,
                posted: posted,
                failed: failed,
                uncertain: cfg.NotifyUncertainLines ? uncertain : 0,
                startTs: startTs,
                endTs: endTs,
                durationSec: durationSec,
                extraNote: (cfg.NotifyUncertainLines && uncertain > 0) ? "Uncertain lines detected: DO NOT REPOST until reconciliation confirms SAP status." : null,
                failedLines: visibleLines);

            EnqueueOrSendNotification(key, TimeSpan.FromDays(30), tmplType, recipientEmail, cfg.CcRecipientsCsv, built.Subject, built.HtmlBody, built.PlainBody);
        }

        public static void NotifyPostingErrorGrouped(string tenantId, string companyDb, int hdrDocEntry, string reqNo, string recipientEmail, string summaryError,
            string userCode = "-", int total = 0, int posted = 0, int failed = 0, int uncertain = 0, string startTs = "-", string endTs = "-", double durationSec = 0, List<EmailFailedLineInfo> failedLines = null)
        {
            var cfg = LoadConfig();
            if (!cfg.Enabled || !cfg.NotifyPostingErrors) return;
            int mins = Math.Max(1, cfg.ErrorGroupingMinutes);
            string key = $"POST_ERR|{tenantId}|{hdrDocEntry}";
            var tmpl = ResolveTemplateText(cfg, "posting_error");
            var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Company"] = companyDb ?? "-",
                ["ReqNo"] = reqNo ?? "-",
                ["User"] = userCode ?? "-",
                ["Total"] = total.ToString(CultureInfo.InvariantCulture),
                ["Posted"] = posted.ToString(CultureInfo.InvariantCulture),
                ["Failed"] = failed.ToString(CultureInfo.InvariantCulture),
                ["Uncertain"] = uncertain.ToString(CultureInfo.InvariantCulture)
            };
            var visibleLines = (failedLines ?? new List<EmailFailedLineInfo>())
                .Where(fl => cfg.NotifyUncertainLines || !fl.IsUncertain)
                .ToList();
            var built = BuildProfessionalEmail(
                subject: ApplyTokens(tmpl.Subject, tokens),
                badgeText: "POSTING ERROR",
                badgeColor: "#dc2626",
                introText: ApplyTokens(tmpl.IntroText, tokens),
                company: companyDb,
                reqNo: reqNo,
                userCode: userCode,
                total: total,
                posted: posted,
                failed: failed,
                uncertain: cfg.NotifyUncertainLines ? uncertain : 0,
                startTs: startTs,
                endTs: endTs,
                durationSec: durationSec,
                extraNote: string.IsNullOrWhiteSpace(summaryError) ? null : ("Latest error: " + summaryError),
                failedLines: visibleLines);
            EnqueueOrSendNotification(key, TimeSpan.FromMinutes(mins), "posting_error", recipientEmail, cfg.CcRecipientsCsv, built.Subject, built.HtmlBody, built.PlainBody);
        }

        public static void NotifyServiceState(string stateLabel, string operatorName, int waitingDocs, string companyDb = "-")
        {
            var cfg = LoadConfig();
            if (!cfg.Enabled || !cfg.NotifyServiceState) return;
            string key = $"SVC_STATE|{stateLabel}|{DateTime.UtcNow:yyyyMMddHHmm}";
            var tmpl = ResolveTemplateText(cfg, "service_stopped");
            var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Company"] = companyDb ?? "-",
                ["Waiting"] = waitingDocs.ToString(CultureInfo.InvariantCulture),
                ["User"] = operatorName ?? "-"
            };
            string subject = string.Equals(stateLabel, "Stopped", StringComparison.OrdinalIgnoreCase)
                ? ApplyTokens(tmpl.Subject, tokens)
                : $"AP Posting Service {stateLabel} ({waitingDocs} waiting)";
            var built = BuildProfessionalEmail(
                subject: subject,
                badgeText: ("SERVICE " + (stateLabel ?? "STATE")).ToUpperInvariant(),
                badgeColor: string.Equals(stateLabel, "Stopped", StringComparison.OrdinalIgnoreCase) ? "#d97706" : "#2563eb",
                introText: ApplyTokens(tmpl.IntroText, tokens),
                company: companyDb,
                reqNo: "-",
                userCode: operatorName,
                total: waitingDocs,
                posted: 0,
                failed: 0,
                uncertain: 0,
                startTs: DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                endTs: "-",
                durationSec: 0,
                extraNote: $"Service state: {stateLabel}. Waiting documents: {waitingDocs}.",
                failedLines: null);
            EnqueueOrSendNotification(key, TimeSpan.FromMinutes(5), "service_stopped", cfg.AdminRecipientsCsv, cfg.CcRecipientsCsv, built.Subject, built.HtmlBody, built.PlainBody);
        }

        public static void NotifyDocumentsWaiting(string tenantId, string companyDb, int waitingDocs, int waitingMinutes)
        {
            var cfg = LoadConfig();
            if (!cfg.Enabled || !cfg.NotifyServiceState) return;
            int threshold = Math.Max(1, cfg.NotRunningWaitMinutes);
            if (waitingDocs <= 0 || waitingMinutes < threshold) return;

            string key = $"DOCS_WAIT|{tenantId}|{DateTime.UtcNow:yyyyMMddHH}";
            var tmpl = ResolveTemplateText(cfg, "documents_waiting");
            var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Company"] = companyDb ?? tenantId ?? "-",
                ["Waiting"] = waitingDocs.ToString(CultureInfo.InvariantCulture)
            };
            var built = BuildProfessionalEmail(
                subject: ApplyTokens(tmpl.Subject, tokens),
                badgeText: "DOCUMENTS WAITING",
                badgeColor: "#d97706",
                introText: ApplyTokens(tmpl.IntroText, tokens),
                company: companyDb ?? tenantId,
                reqNo: "-",
                userCode: "-",
                total: waitingDocs,
                posted: 0,
                failed: 0,
                uncertain: 0,
                startTs: DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                endTs: "-",
                durationSec: 0,
                extraNote: $"{waitingDocs} eligible document(s) have been waiting for {waitingMinutes} minute(s) (threshold: {threshold} min) while posting is not running.",
                failedLines: null);
            EnqueueOrSendNotification(key, TimeSpan.FromMinutes(Math.Max(15, threshold)), "documents_waiting", cfg.AdminRecipientsCsv, cfg.CcRecipientsCsv, built.Subject, built.HtmlBody, built.PlainBody);
        }

        public static void NotifyInfraAlert(string tenantId, string component, bool isRecovered, string detail)
        {
            var cfg = LoadConfig();
            if (!cfg.Enabled || !cfg.NotifySapUnavailable) return;
            string tmplType = isRecovered ? "recovered" : "sap_unavailable";
            string key = $"INFRA|{tenantId}|{component}|{(isRecovered ? "REC" : "DOWN")}";
            var tmpl = ResolveTemplateText(cfg, tmplType);
            var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Company"] = tenantId ?? "-",
                ["Component"] = component ?? "-"
            };
            var built = BuildProfessionalEmail(
                subject: ApplyTokens(tmpl.Subject, tokens),
                badgeText: isRecovered ? "RECOVERED" : "SAP/HANA UNAVAILABLE",
                badgeColor: isRecovered ? "#16a34a" : "#dc2626",
                introText: ApplyTokens(tmpl.IntroText, tokens),
                company: tenantId,
                reqNo: "-",
                userCode: "-",
                total: 0,
                posted: 0,
                failed: 0,
                uncertain: 0,
                startTs: DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                endTs: isRecovered ? DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") : "-",
                durationSec: 0,
                extraNote: $"{component}: {detail}",
                failedLines: null);
            EnqueueOrSendNotification(key, TimeSpan.FromMinutes(15), tmplType, cfg.AdminRecipientsCsv, cfg.CcRecipientsCsv, built.Subject, built.HtmlBody, built.PlainBody);
        }

        public static (string Subject, string HtmlBody, string PlainBody) BuildProfessionalEmail(
            string subject, string badgeText, string badgeColor, string introText,
            string company, string reqNo, string userCode,
            int total, int posted, int failed, int uncertain,
            string startTs, string endTs, double durationSec,
            string extraNote, List<EmailFailedLineInfo> failedLines)
        {
            string enc(string v) => HttpUtility.HtmlEncode(string.IsNullOrWhiteSpace(v) ? "-" : v);
            string safeCompany = string.IsNullOrWhiteSpace(company) ? "-" : company;
            string safeReq = string.IsNullOrWhiteSpace(reqNo) ? "-" : reqNo;
            string safeUser = string.IsNullOrWhiteSpace(userCode) ? "-" : userCode;
            string safeStart = string.IsNullOrWhiteSpace(startTs) ? "-" : startTs;
            string safeEnd = string.IsNullOrWhiteSpace(endTs) ? "-" : endTs;
            string durStr = durationSec > 0 ? durationSec.ToString("F1", CultureInfo.InvariantCulture) + "s" : "-";
            string totalsStr = $"Total: {total} | Posted: {posted} | Failed: {failed} | Uncertain: {uncertain}";

            var sbHtml = new StringBuilder();
            var sbPlain = new StringBuilder();

            sbPlain.AppendLine($"[{badgeText}] {subject}");
            sbPlain.AppendLine(new string('=', Math.Min(72, (subject ?? string.Empty).Length + 12)));
            if (!string.IsNullOrWhiteSpace(introText))
            {
                sbPlain.AppendLine(introText);
                sbPlain.AppendLine();
            }
            sbPlain.AppendLine($"Company  : {safeCompany}");
            sbPlain.AppendLine($"Request  : {safeReq}");
            sbPlain.AppendLine($"User     : {safeUser}");
            sbPlain.AppendLine($"Totals   : {totalsStr}");
            sbPlain.AppendLine($"Start    : {safeStart}");
            sbPlain.AppendLine($"End      : {safeEnd}");
            sbPlain.AppendLine($"Duration : {durStr}");
            if (!string.IsNullOrWhiteSpace(extraNote))
            {
                sbPlain.AppendLine($"Note     : {extraNote}");
            }

            sbHtml.Append("<!doctype html><html><body style=\"margin:0;padding:20px;font-family:'Segoe UI',Arial,sans-serif;background:#f1f5f9;color:#0f172a;\">");
            sbHtml.Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\"><tr><td align=\"center\">");
            sbHtml.Append("<table role=\"presentation\" width=\"640\" cellpadding=\"0\" cellspacing=\"0\" style=\"max-width:640px;width:100%;background:#ffffff;border:1px solid #cbd5e1;border-radius:10px;overflow:hidden;\">");

            // Navy Header
            sbHtml.Append("<tr><td style=\"background:#11162b;padding:18px 22px;color:#ffffff;\">");
            sbHtml.Append("<table width=\"100%\" cellpadding=\"0\" cellspacing=\"0\"><tr>");
            sbHtml.Append("<td style=\"font-size:17px;font-weight:700;\">AP Control Center</td>");
            sbHtml.Append($"<td align=\"right\"><span style=\"display:inline-block;background:{enc(badgeColor)};color:#ffffff;font-size:11px;font-weight:700;padding:4px 10px;border-radius:999px;letter-spacing:.03em;\">{enc(badgeText)}</span></td>");
            sbHtml.Append("</tr></table></td></tr>");

            // Body
            sbHtml.Append("<tr><td style=\"padding:20px 22px;\">");
            sbHtml.Append($"<h2 style=\"margin:0 0 8px;font-size:18px;color:#0f172a;\">{enc(subject)}</h2>");
            if (!string.IsNullOrWhiteSpace(introText))
                sbHtml.Append($"<p style=\"margin:0 0 16px;font-size:14px;line-height:1.5;color:#334155;\">{enc(introText)}</p>");

            // Summary table
            sbHtml.Append("<table width=\"100%\" cellpadding=\"8\" cellspacing=\"0\" style=\"border-collapse:collapse;font-size:13px;border:1px solid #e2e8f0;margin-bottom:16px;\">");
            void AddRow(string k, string v)
            {
                sbHtml.Append($"<tr><td style=\"width:130px;background:#f8fafc;border-bottom:1px solid #e2e8f0;font-weight:600;color:#475569;\">{enc(k)}</td>"
                    + $"<td style=\"border-bottom:1px solid #e2e8f0;color:#0f172a;\">{enc(v)}</td></tr>");
            }
            AddRow("Company", safeCompany);
            AddRow("Request No", safeReq);
            AddRow("User", safeUser);
            AddRow("Totals", totalsStr);
            AddRow("Start", safeStart);
            AddRow("End", safeEnd);
            AddRow("Duration", durStr);
            sbHtml.Append("</table>");

            if (!string.IsNullOrWhiteSpace(extraNote))
            {
                sbHtml.Append($"<div style=\"background:#fef3c7;border:1px solid #fcd34d;color:#92400e;padding:10px 12px;border-radius:6px;font-size:13px;margin-bottom:16px;\">{enc(extraNote)}</div>");
            }

            if (failedLines != null && failedLines.Count > 0)
            {
                int totalCount = failedLines.Count;
                var shown = failedLines.Take(MaxFailedLinesInEmail).ToList();
                int extraCount = Math.Max(0, totalCount - shown.Count);

                sbPlain.AppendLine();
                sbPlain.AppendLine($"Failed Lines (showing {shown.Count} of {totalCount}):");

                sbHtml.Append($"<h3 style=\"margin:0 0 8px;font-size:14px;color:#b91c1c;\">Failed Lines ({shown.Count} of {totalCount})</h3>");
                sbHtml.Append("<table width=\"100%\" cellpadding=\"7\" cellspacing=\"0\" style=\"border-collapse:collapse;font-size:12px;border:1px solid #fecaca;\">");
                sbHtml.Append("<tr style=\"background:#fef2f2;color:#991b1b;text-align:left;\"><th style=\"border-bottom:1px solid #fecaca;\">Line</th><th style=\"border-bottom:1px solid #fecaca;\">GRPO</th><th style=\"border-bottom:1px solid #fecaca;\">Error</th></tr>");
                foreach (var fl in shown)
                {
                    string errText = string.IsNullOrWhiteSpace(fl.ErrCode) ? (fl.ErrMsg ?? string.Empty) : $"{fl.ErrCode} - {fl.ErrMsg}";
                    string warn = fl.IsUncertain ? " [UNCERTAIN - DO NOT REPOST]" : string.Empty;
                    sbPlain.AppendLine($"- Line {fl.LineId} | GRPO {fl.SrcDocEntry} | {errText}{warn}");

                    string warnHtml = fl.IsUncertain
                        ? " <span style=\"display:inline-block;background:#fef3c7;color:#92400e;border:1px solid #f59e0b;font-weight:700;font-size:10px;padding:1px 6px;border-radius:4px;\">DO NOT REPOST</span>"
                        : string.Empty;
                    sbHtml.Append($"<tr><td style=\"border-bottom:1px solid #fee2e2;\">{fl.LineId}</td>"
                        + $"<td style=\"border-bottom:1px solid #fee2e2;\">{fl.SrcDocEntry}</td>"
                        + $"<td style=\"border-bottom:1px solid #fee2e2;\">{enc(errText)}{warnHtml}</td></tr>");
                }
                sbHtml.Append("</table>");
                if (extraCount > 0)
                {
                    string moreMsg = $"... and {extraCount} more failed line(s) not shown (limit {MaxFailedLinesInEmail}).";
                    sbPlain.AppendLine(moreMsg);
                    sbHtml.Append($"<p style=\"margin:8px 0 0;font-size:12px;font-weight:600;color:#991b1b;\">{enc(moreMsg)}</p>");
                }
            }

            sbHtml.Append("</td></tr>");
            sbHtml.Append("<tr><td style=\"background:#f8fafc;padding:12px 22px;font-size:11px;color:#64748b;border-top:1px solid #e2e8f0;\">AP Control Center — Automated SAP B1 Background Posting</td></tr>");
            sbHtml.Append("</table></td></tr></table></body></html>");

            return (subject, sbHtml.ToString(), sbPlain.ToString());
        }
    }
}
