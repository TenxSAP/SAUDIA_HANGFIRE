using System;
using System.Collections.Concurrent;
using System.Configuration;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using System.Web.Hosting;
using System.Web.Mvc;
using System.Web.Security;
using System.Xml.Linq;
using HangfireTemplate.Services;

namespace HangfireTemplate.Controllers
{
    public class AccountController : Controller
    {
        private sealed class LockoutEntry
        {
            public int Failures;
            public DateTime? LockedUntilUtc;
        }

        private sealed class PasswordResetState
        {
            public string CodeHash;
            public DateTime RequestedUtc;
            public DateTime ExpiresUtc;
            public int FailedTries;
            public bool Used;
        }

        private static readonly ConcurrentDictionary<string, LockoutEntry> _lockouts
            = new ConcurrentDictionary<string, LockoutEntry>(StringComparer.OrdinalIgnoreCase);
        private static readonly object _resetLock = new object();
        private static PasswordResetState _activeReset;

        internal const int MaxFailedAttempts = 5;
        internal const int LockoutMinutes = 5;
        internal const int ResetCodeMaxTries = 3;
        internal const int ResetCodeValidMinutes = 10;
        internal const int ResetCooldownSeconds = 60;
        private const int Pbkdf2Iterations = 100000;
        private const string Pbkdf2Prefix = "PBKDF2$";

        [HttpGet]
        [AllowAnonymous]
        public ActionResult Login(string returnUrl = "")
        {
            if (User?.Identity != null && User.Identity.IsAuthenticated)
            {
                if (!string.IsNullOrWhiteSpace(returnUrl) && Url != null && Url.IsLocalUrl(returnUrl))
                    return Redirect(returnUrl);
                return RedirectToAction("Index", "Home");
            }

            ViewBag.ReturnUrl = returnUrl ?? string.Empty;
            return View();
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public ActionResult Login(string username, string password, string returnUrl = "")
        {
            string cleanUser = (username ?? string.Empty).Trim();
            string remoteIp = Request?.UserHostAddress ?? "unknown";
            string lockKey = $"LOGIN|{cleanUser}|{remoteIp}";

            if (IsLockedOut(lockKey, out int remainSec))
            {
                TenXLogger.Warn("Security", "-", "-", "-", "LOGIN_LOCKED",
                    $"Locked login attempt user={cleanUser} ip={remoteIp} remainingSec={remainSec}");
                return Json(new
                {
                    ok = false,
                    locked = true,
                    message = $"Too many failed attempts. Locked for {Math.Max(1, (int)Math.Ceiling(remainSec / 60.0))} minute(s)."
                });
            }

            if (ValidateCredentials(cleanUser, password))
            {
                ResetLockout(lockKey);
                int timeoutMin = GetTimeoutMinutes();
                string authToken = ComputeAuthToken(GetStoredPasswordValue(null));
                var ticket = new FormsAuthenticationTicket(
                    1,
                    cleanUser,
                    DateTime.Now,
                    DateTime.Now.AddMinutes(timeoutMin),
                    false,
                    authToken);
                string enc = FormsAuthentication.Encrypt(ticket);
                var cookie = new HttpCookie(FormsAuthentication.FormsCookieName, enc)
                {
                    HttpOnly = true,
                    Path = FormsAuthentication.FormsCookiePath
                };
                if (Request != null && Request.IsSecureConnection)
                    cookie.Secure = true;
                Response?.Cookies.Add(cookie);

                TenXLogger.Info("Security", "-", "-", "-", "LOGIN_SUCCESS", $"User={cleanUser} ip={remoteIp}");

                string target = (!string.IsNullOrWhiteSpace(returnUrl) && Url != null && Url.IsLocalUrl(returnUrl))
                    ? returnUrl
                    : Url.Action("Index", "Home");
                return Json(new { ok = true, redirectUrl = target });
            }

            int fails = RecordFailure(lockKey);
            TenXLogger.Warn("Security", "-", "-", "-", "LOGIN_FAILED",
                $"Failed login user={cleanUser} ip={remoteIp} attempts={fails}/{MaxFailedAttempts}");

            bool nowLocked = fails >= MaxFailedAttempts;
            return Json(new
            {
                ok = false,
                locked = nowLocked,
                message = nowLocked
                    ? $"Too many failed attempts. Locked for {LockoutMinutes} minutes."
                    : "Invalid user name or password"
            });
        }

        [HttpGet]
        public ActionResult ChangePassword()
        {
            return View();
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult ChangePassword(string currentPassword, string newPassword, string confirmPassword)
        {
            string user = User?.Identity?.Name ?? (ConfigurationManager.AppSettings["Login:UserName"] ?? string.Empty).Trim();
            string remoteIp = Request?.UserHostAddress ?? "unknown";
            string lockKey = $"CHGPWD|{user}|{remoteIp}";

            if (IsLockedOut(lockKey, out int remainSec))
            {
                return Json(new
                {
                    ok = false,
                    locked = true,
                    message = $"Too many failed attempts. Locked for {Math.Max(1, (int)Math.Ceiling(remainSec / 60.0))} minute(s)."
                });
            }

            if (!CanChangePasswordNow(out string gateReason))
            {
                return Json(new { ok = false, message = gateReason });
            }

            if (!ValidateCredentials(user, currentPassword))
            {
                int fails = RecordFailure(lockKey);
                TenXLogger.Warn("Security", "-", "-", "-", "CHGPWD_WRONG_CURRENT", $"User={user} ip={remoteIp} attempts={fails}/{MaxFailedAttempts}");
                bool nowLocked = fails >= MaxFailedAttempts;
                return Json(new
                {
                    ok = false,
                    locked = nowLocked,
                    message = nowLocked
                        ? $"Too many failed attempts. Locked for {LockoutMinutes} minutes."
                        : "Current password is incorrect."
                });
            }

            ResetLockout(lockKey);

            if (!ValidateNewPassword(user, currentPassword, newPassword, confirmPassword, out string ruleErr))
            {
                return Json(new { ok = false, message = ruleErr });
            }

            string newHash = HashPassword(newPassword);
            if (!SaveLoginPasswordToWebConfig(newHash, null, out string saveErr))
            {
                return Json(new { ok = false, message = saveErr });
            }

            FormsAuthentication.SignOut();
            TenXLogger.Info("Security", "-", "-", "-", "PASSWORD_CHANGED", $"User={user} ip={remoteIp}");
            return Json(new { ok = true, redirectUrl = Url.Action("Login", "Account") });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult Logout()
        {
            string user = User?.Identity?.Name ?? "-";
            FormsAuthentication.SignOut();
            TenXLogger.Info("Security", "-", "-", "-", "LOGOUT", $"User={user}");
            return RedirectToAction("Login", "Account");
        }

        [HttpGet]
        [AllowAnonymous]
        public ActionResult ForgotPassword()
        {
            ViewBag.EmailConfigured = IsEmailConfiguredForReset(out string adminCsv);
            ViewBag.AdminRecipientCount = string.IsNullOrWhiteSpace(adminCsv)
                ? 0
                : adminCsv.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries).Length;
            return View();
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public ActionResult RequestPasswordReset()
        {
            var res = RequestPasswordResetCore(DateTime.UtcNow);
            return Json(new
            {
                ok = res.Ok,
                emailNotConfigured = res.EmailNotConfigured,
                cooldown = res.Cooldown,
                message = res.Message
            });
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public ActionResult CompletePasswordReset(string code, string newPassword, string confirmPassword)
        {
            string user = (ConfigurationManager.AppSettings["Login:UserName"] ?? string.Empty).Trim();
            var res = CompletePasswordResetCore(user, code, newPassword, confirmPassword, DateTime.UtcNow, null);
            return Json(new
            {
                ok = res.Ok,
                message = res.Message,
                redirectUrl = res.Ok && Url != null ? Url.Action("Login", "Account") : string.Empty
            });
        }

        internal static bool IsEmailConfiguredForReset(out string adminRecipientsCsv)
        {
            var cfg = EmailNotificationService.LoadConfig();
            adminRecipientsCsv = (cfg?.AdminRecipientsCsv ?? string.Empty).Trim();
            if (cfg == null || !cfg.Enabled) return false;
            if (string.IsNullOrWhiteSpace(cfg.GmailAddress) || !cfg.GmailAddress.Contains("@")) return false;
            if (string.IsNullOrWhiteSpace(EmailNotificationService.DecryptLocalMachine(cfg.EncryptedAppPassword))) return false;
            if (string.IsNullOrWhiteSpace(adminRecipientsCsv)) return false;
            return true;
        }

        internal static (bool Ok, bool EmailNotConfigured, bool Cooldown, string Message) RequestPasswordResetCore(DateTime utcNow, Func<string, string, (bool Ok, string Message)> sendOverride = null)
        {
            if (!IsEmailConfiguredForReset(out string adminCsv))
            {
                return (false, true, false,
                    "Email is not configured. To reset the password on the server, edit Web.config (<appSettings><add key=\"Login:Password\" value=\"TemporaryPassword1\" /></appSettings>), sign in once (which converts it to a hash), and then use Change password.");
            }

            string code;
            lock (_resetLock)
            {
                if (_activeReset != null && !_activeReset.Used)
                {
                    double elapsed = (utcNow - _activeReset.RequestedUtc).TotalSeconds;
                    if (elapsed >= 0 && elapsed < ResetCooldownSeconds)
                    {
                        int wait = Math.Max(1, (int)Math.Ceiling(ResetCooldownSeconds - elapsed));
                        return (false, false, true, $"Please wait {wait} second(s) before requesting another reset code.");
                    }
                }

                byte[] buf = new byte[4];
                using (var rng = RandomNumberGenerator.Create())
                {
                    rng.GetBytes(buf);
                }
                int num = (int)(BitConverter.ToUInt32(buf, 0) % 1000000u);
                code = num.ToString("D6");

                _activeReset = new PasswordResetState
                {
                    CodeHash = ComputeResetCodeHash(code),
                    RequestedUtc = utcNow,
                    ExpiresUtc = utcNow.AddMinutes(ResetCodeValidMinutes),
                    FailedTries = 0,
                    Used = false
                };
            }

            var sendRes = sendOverride != null
                ? sendOverride(adminCsv, code)
                : EmailNotificationService.SendPasswordResetCodeEmail(adminCsv, code);

            if (!sendRes.Ok)
            {
                TenXLogger.Warn("Security", "-", "-", "-", "PASSWORD_RESET_SEND_FAIL", sendRes.Message);
                return (false, false, false, sendRes.Message);
            }

            TenXLogger.Info("Security", "-", "-", "-", "PASSWORD_RESET_REQUESTED", "6-digit reset code emailed to configured admin recipients.");
            return (true, false, false, "A 6-digit reset code was sent to the configured admin email address(es). It expires in 10 minutes.");
        }

        internal static (bool Ok, string Message) CompletePasswordResetCore(string username, string code, string newPassword, string confirmPassword, DateTime utcNow, string webConfigPathOverride)
        {
            if (!CanChangePasswordNow(out string gateReason))
                return (false, gateReason);

            string cleanCode = (code ?? string.Empty).Trim();
            if (cleanCode.Length != 6 || !cleanCode.All(char.IsDigit))
                return (false, "Enter the 6-digit verification code.");

            lock (_resetLock)
            {
                if (_activeReset == null || _activeReset.Used)
                    return (false, "No active reset code. Request a new code.");

                if (utcNow > _activeReset.ExpiresUtc)
                {
                    _activeReset.Used = true;
                    return (false, "Reset code has expired (10-minute limit). Request a new code.");
                }

                if (_activeReset.FailedTries >= ResetCodeMaxTries)
                {
                    _activeReset.Used = true;
                    return (false, "Maximum code attempts (3) exceeded. Request a new code.");
                }

                string expectedHash = _activeReset.CodeHash ?? string.Empty;
                string actualHash = ComputeResetCodeHash(cleanCode);
                if (!FixedTimeEquals(expectedHash, actualHash))
                {
                    _activeReset.FailedTries++;
                    int left = Math.Max(0, ResetCodeMaxTries - _activeReset.FailedTries);
                    if (left == 0) _activeReset.Used = true;
                    TenXLogger.Warn("Security", "-", "-", "-", "PASSWORD_RESET_BAD_CODE", $"remainingTries={left}");
                    return (false, left > 0
                        ? $"Invalid reset code. {left} attempt(s) remaining."
                        : "Invalid reset code. Maximum attempts (3) exceeded; request a new code.");
                }

                if (!ValidateNewPassword(username, null, newPassword, confirmPassword, out string ruleErr))
                    return (false, ruleErr);

                string newHash = HashPassword(newPassword);
                if (!SaveLoginPasswordToWebConfig(newHash, webConfigPathOverride, out string saveErr))
                    return (false, saveErr);

                _activeReset.Used = true;
            }

            try { FormsAuthentication.SignOut(); } catch { }
            TenXLogger.Info("Security", "-", "-", "-", "PASSWORD_RESET_COMPLETED", $"User={username}");
            return (true, "Password has been reset. Please sign in with your new password.");
        }

        private static string ComputeResetCodeHash(string code)
        {
            using (var sha = SHA256.Create())
            {
                byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes("HF-RST-V1|" + (code ?? string.Empty)));
                return Convert.ToBase64String(bytes);
            }
        }

        private static bool FixedTimeEquals(string a, string b)
        {
            byte[] ba = Encoding.UTF8.GetBytes(a ?? string.Empty);
            byte[] bb = Encoding.UTF8.GetBytes(b ?? string.Empty);
            if (ba.Length != bb.Length) return false;
            int diff = 0;
            for (int i = 0; i < ba.Length; i++) diff |= ba[i] ^ bb[i];
            return diff == 0;
        }

        internal static void ClearResetStateForTest()
        {
            lock (_resetLock) { _activeReset = null; }
        }

        internal static bool CanChangePasswordNow(out string reason)
        {
            if (!ServiceStateManager.IsStopped())
            {
                reason = "Cannot change password while background posting is active. Stop the service first (changing Web.config restarts the application).";
                return false;
            }
            if (BackgroundApPostingService.ActiveHttpWorkersForTest > 0)
            {
                reason = $"Cannot change password while {BackgroundApPostingService.ActiveHttpWorkersForTest} post(s) are still in flight. Wait for in-flight to reach 0.";
                return false;
            }
            var st = BackgroundApPostingService.GetContinuousServiceStatus();
            if (st != null && st.TryGetValue("isRunning", out object runObj) && runObj is bool isRun && isRun)
            {
                reason = "Cannot change password while background posting loop is still running. Stop the service first.";
                return false;
            }
            reason = string.Empty;
            return true;
        }

        internal static bool ValidateNewPassword(string username, string currentPassword, string newPassword, string confirmPassword, out string error)
        {
            string np = newPassword ?? string.Empty;
            if (np.Length < 8)
            {
                error = "New password must be at least 8 characters.";
                return false;
            }
            if (!np.Any(char.IsLetter) || !np.Any(char.IsDigit))
            {
                error = "New password must contain at least one letter and one number.";
                return false;
            }
            if (!string.IsNullOrWhiteSpace(username) && string.Equals(np, username.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                error = "New password cannot be the same as the user name.";
                return false;
            }
            if (string.Equals(np, "admin", StringComparison.OrdinalIgnoreCase))
            {
                error = "New password cannot be \"admin\".";
                return false;
            }
            if (string.Equals(np, currentPassword ?? string.Empty, StringComparison.Ordinal))
            {
                error = "New password must be different from the current password.";
                return false;
            }
            if (!string.Equals(np, confirmPassword ?? string.Empty, StringComparison.Ordinal))
            {
                error = "New password and confirmation do not match.";
                return false;
            }
            error = string.Empty;
            return true;
        }

        internal static bool IsPbkdf2Hash(string value) =>
            !string.IsNullOrWhiteSpace(value) && value.StartsWith(Pbkdf2Prefix, StringComparison.Ordinal);

        internal static string HashPassword(string password)
        {
            byte[] salt = new byte[16];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(salt);
            }
            using (var pbkdf2 = new Rfc2898DeriveBytes(password ?? string.Empty, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256))
            {
                byte[] hash = pbkdf2.GetBytes(32);
                return $"{Pbkdf2Prefix}{Pbkdf2Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
            }
        }

        internal static bool VerifyPbkdf2Password(string password, string storedHash)
        {
            if (!IsPbkdf2Hash(storedHash)) return false;
            string[] parts = storedHash.Split('$');
            if (parts.Length != 4) return false;
            if (!int.TryParse(parts[1], out int iterations) || iterations < 10000) return false;
            byte[] salt, expected;
            try
            {
                salt = Convert.FromBase64String(parts[2]);
                expected = Convert.FromBase64String(parts[3]);
            }
            catch { return false; }

            using (var pbkdf2 = new Rfc2898DeriveBytes(password ?? string.Empty, salt, iterations, HashAlgorithmName.SHA256))
            {
                byte[] actual = pbkdf2.GetBytes(expected.Length);
                if (actual.Length != expected.Length) return false;
                int diff = 0;
                for (int i = 0; i < actual.Length; i++) diff |= actual[i] ^ expected[i];
                return diff == 0;
            }
        }

        internal static string ComputeAuthToken(string storedPasswordValue)
        {
            using (var sha = SHA256.Create())
            {
                byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes("HF-AUTH-V1|" + (storedPasswordValue ?? string.Empty)));
                return Convert.ToBase64String(bytes).Substring(0, 16);
            }
        }

        internal static bool IsAuthTicketValidForCurrentPassword(FormsAuthenticationTicket ticket, string webConfigPathOverride = null)
        {
            if (ticket == null || ticket.Expired) return false;
            string expected = ComputeAuthToken(GetStoredPasswordValue(webConfigPathOverride));
            return string.Equals(ticket.UserData ?? string.Empty, expected, StringComparison.Ordinal);
        }

        internal static string GetStoredPasswordValue(string webConfigPathOverride)
        {
            if (!string.IsNullOrWhiteSpace(webConfigPathOverride) && System.IO.File.Exists(webConfigPathOverride))
            {
                var doc = XDocument.Load(webConfigPathOverride);
                var el = doc.Root?.Element("appSettings")?.Elements("add")
                    .FirstOrDefault(x => string.Equals((string)x.Attribute("key"), "Login:Password", StringComparison.OrdinalIgnoreCase));
                return (string)el?.Attribute("value") ?? string.Empty;
            }
            return ConfigurationManager.AppSettings["Login:Password"] ?? string.Empty;
        }

        internal static bool ValidateCredentials(string username, string password, string webConfigPathOverride = null)
        {
            string expectedUser;
            string storedPass = GetStoredPasswordValue(webConfigPathOverride);
            if (!string.IsNullOrWhiteSpace(webConfigPathOverride) && System.IO.File.Exists(webConfigPathOverride))
            {
                var doc = XDocument.Load(webConfigPathOverride);
                var uEl = doc.Root?.Element("appSettings")?.Elements("add")
                    .FirstOrDefault(x => string.Equals((string)x.Attribute("key"), "Login:UserName", StringComparison.OrdinalIgnoreCase));
                expectedUser = ((string)uEl?.Attribute("value") ?? string.Empty).Trim();
            }
            else
            {
                expectedUser = (ConfigurationManager.AppSettings["Login:UserName"] ?? string.Empty).Trim();
            }

            if (string.IsNullOrWhiteSpace(expectedUser) || !string.Equals((username ?? string.Empty).Trim(), expectedUser, StringComparison.OrdinalIgnoreCase))
                return false;

            if (string.IsNullOrEmpty(storedPass))
                return false;

            if (IsPbkdf2Hash(storedPass))
                return VerifyPbkdf2Password(password, storedPass);

            // Plain-value reset in Web.config: accept once and immediately upgrade to PBKDF2 hash
            if (string.Equals(password ?? string.Empty, storedPass, StringComparison.Ordinal))
            {
                string upgraded = HashPassword(password);
                SaveLoginPasswordToWebConfig(upgraded, webConfigPathOverride, out _);
                return true;
            }
            return false;
        }

        internal static bool SaveLoginPasswordToWebConfig(string newHash, string webConfigPathOverride, out string error)
        {
            error = string.Empty;
            string path = webConfigPathOverride;
            if (string.IsNullOrWhiteSpace(path))
            {
                path = HostingEnvironment.MapPath("~/Web.config")
                    ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Web.config");
            }
            if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path))
            {
                error = "Web.config could not be located.";
                return false;
            }

            try
            {
                string bakPath = path + ".bak_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
                System.IO.File.Copy(path, bakPath, overwrite: true);

                var doc = XDocument.Load(path, LoadOptions.PreserveWhitespace);
                var appSettings = doc.Root?.Element("appSettings");
                if (appSettings == null)
                {
                    error = "Web.config is missing <appSettings>.";
                    return false;
                }
                var node = appSettings.Elements("add")
                    .FirstOrDefault(x => string.Equals((string)x.Attribute("key"), "Login:Password", StringComparison.OrdinalIgnoreCase));
                if (node == null)
                {
                    appSettings.Add(new XElement("add", new XAttribute("key", "Login:Password"), new XAttribute("value", newHash)));
                }
                else
                {
                    node.SetAttributeValue("value", newHash);
                }

                string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                doc.Save(tmp);
                System.IO.File.Replace(tmp, path, null);
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                error = "Access denied writing Web.config. Grant Modify permission on Web.config to the IIS AppPool identity (for example, IIS AppPool\\HangfireAppPool).";
                return false;
            }
            catch (Exception ex)
            {
                error = "Failed updating Web.config: " + TenXLogger.Redact(ex.Message);
                return false;
            }
        }

        internal static int GetTimeoutMinutes()
        {
            string raw = ConfigurationManager.AppSettings["Login:TimeoutMinutes"];
            return int.TryParse(raw, out int m) && m > 0 ? m : 30;
        }

        internal static bool IsLockedOut(string key, out int remainingSeconds)
        {
            remainingSeconds = 0;
            if (_lockouts.TryGetValue(key, out var entry) && entry.LockedUntilUtc.HasValue)
            {
                var rem = entry.LockedUntilUtc.Value - DateTime.UtcNow;
                if (rem.TotalSeconds > 0)
                {
                    remainingSeconds = (int)Math.Ceiling(rem.TotalSeconds);
                    return true;
                }
                entry.LockedUntilUtc = null;
                entry.Failures = 0;
            }
            return false;
        }

        internal static int RecordFailure(string key)
        {
            var entry = _lockouts.GetOrAdd(key, _ => new LockoutEntry());
            lock (entry)
            {
                entry.Failures++;
                if (entry.Failures >= MaxFailedAttempts)
                {
                    entry.LockedUntilUtc = DateTime.UtcNow.AddMinutes(LockoutMinutes);
                }
                return entry.Failures;
            }
        }

        internal static void ResetLockout(string key) => _lockouts.TryRemove(key, out _);

        internal static void ClearAllLockoutsForTest() => _lockouts.Clear();
    }
}
