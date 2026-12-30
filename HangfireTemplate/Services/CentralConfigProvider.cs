using System;
using System.Collections.Generic;
using System.Configuration;
using System.Data;
using System.Data.SqlClient;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Hangfire;
using HangfireTemplate.Config;
using HangfireTemplate.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace HangfireTemplate.Services
{
    public sealed class ValidationIssue
    {
        public string FieldId { get; set; }
        public string Message { get; set; }
    }

    public sealed class CentralConfigState
    {
        public string ActiveEnvironment { get; set; } = "TEST";
        public EnvironmentConfigDto Test { get; set; }
        public EnvironmentConfigDto Live { get; set; }
        public List<ConfigChangeHistoryEntry> History { get; set; } = new List<ConfigChangeHistoryEntry>();
    }

    /// <summary>
    /// Central configuration provider managing strictly TWO environments: TEST and LIVE.
    /// Persists encrypted configuration and masked change history to SQL Server (DBEntities)
    /// with an atomic App_Data/central_config.json mirror for resilience and offline testing.
    /// </summary>
    public static class CentralConfigProvider
    {
        private static readonly object SyncLock = new object();
        private static readonly Regex CronFiveFieldRegex = new Regex(@"^\s*(\S+\s+){4}\S+\s*$", RegexOptions.Compiled);

        private static CentralConfigState _cachedState;
        private static bool _schemaEnsured = false;

        [ThreadStatic]
        private static bool _isWritingDbLog;

        public static bool LastStoreReadFailed { get; private set; }
        public static string LastStoreReadError { get; private set; }
        internal static Func<string> SqlStoreReadOverrideForTests;
        internal static Func<string> SqlStoreWriteOverrideForTests;
        private static string _overrideLocalMirrorPathForTests;
        private static int _storeRetryRunning = 0;
        private static int _loggedConfigLoadedOnce = 0;
        private static readonly Dictionary<string, EnvLoadMetadata> _loadMeta =
            new Dictionary<string, EnvLoadMetadata>(StringComparer.OrdinalIgnoreCase);

        public static long DbLogSuccessCount { get; private set; }
        public static long DbLogFailureCount { get; private set; }
        public static DateTime? LastDbLogWriteUtc { get; private set; }
        public static string LastDbLogError { get; private set; }

        private static string LocalMirrorPath =>
            !string.IsNullOrWhiteSpace(_overrideLocalMirrorPathForTests)
                ? _overrideLocalMirrorPathForTests
                : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "App_Data", "central_config.json");

        internal static void SetLocalMirrorPathForTesting(string path)
        {
            _overrideLocalMirrorPathForTests = path;
        }

        public static string NormalizeEnvKey(string envKey)
        {
            string k = (envKey ?? string.Empty).Trim().ToUpperInvariant();
            if (k == "TEST" || k == "LIVE") return k;
            throw new ArgumentException($"Invalid environment '{envKey}'. Only 'TEST' and 'LIVE' are permitted.");
        }

        public static EnvironmentConfigDto GetLoadedConfigIfAvailable()
        {
            var st = _cachedState;
            if (st == null) return null;
            return string.Equals(st.ActiveEnvironment, "LIVE", StringComparison.OrdinalIgnoreCase) ? st.Live : st.Test;
        }

        public static EnvironmentConfigDto GetActiveConfig()
        {
            lock (SyncLock)
            {
                var st = EnsureLoaded();
                return string.Equals(st.ActiveEnvironment, "LIVE", StringComparison.OrdinalIgnoreCase)
                    ? CloneDto(st.Live)
                    : CloneDto(st.Test);
            }
        }

        public static string GetActiveEnvironmentKey()
        {
            lock (SyncLock)
            {
                return EnsureLoaded().ActiveEnvironment;
            }
        }

        public static CentralConfigState GetMaskedStateForUi()
        {
            lock (SyncLock)
            {
                if (LastStoreReadFailed && TryLoadFromSqlServer(out var recovered))
                {
                    bool hasMirror = TryLoadFromMirror(out var mirrorState);
                    bool testDisagree = CheckDisagree(recovered.Test, hasMirror ? mirrorState.Test : null, out string testReason);
                    bool liveDisagree = CheckDisagree(recovered.Live, hasMirror ? mirrorState.Live : null, out string liveReason);
                    BackfillMissingFromTenantsAndWebConfig(recovered);
                    WriteMirrorOnly(recovered, out _);
                    _loadMeta["TEST"] = BuildEnvLoadMetadata("TEST", recovered.Test, hasMirror ? mirrorState.Test : null, "store", testDisagree, testReason, !hasMirror);
                    _loadMeta["LIVE"] = BuildEnvLoadMetadata("LIVE", recovered.Live, hasMirror ? mirrorState.Live : null, "store", liveDisagree, liveReason, !hasMirror);
                    _cachedState = recovered;
                }
                var st = EnsureLoaded();
                return new CentralConfigState
                {
                    ActiveEnvironment = st.ActiveEnvironment,
                    Test = MaskForUi(st.Test),
                    Live = MaskForUi(st.Live),
                    History = st.History.OrderByDescending(h => h.HistoryId).Take(100).ToList()
                };
            }
        }

        public static void MarkStartupApplied(string envKey = null)
        {
            lock (SyncLock)
            {
                var st = EnsureLoaded();
                string key = string.IsNullOrWhiteSpace(envKey) ? st.ActiveEnvironment : NormalizeEnvKey(envKey);
                var dto = key == "LIVE" ? st.Live : st.Test;
                dto.AppliedVersion = dto.ConfigVersion;
                dto.RestartRequired = false;
                dto.RestartReason = string.Empty;
                PersistState(st);
            }
        }

        public static (string ActiveEnvironment, EnvironmentConfigDto Test, EnvironmentConfigDto Live) GetDatabaseConfigs()
        {
            lock (SyncLock)
            {
                var st = EnsureLoaded();
                return (st.ActiveEnvironment, MaskForUi(st.Test), MaskForUi(st.Live));
            }
        }

        public static EnvironmentConfigDto GetDatabaseConfig(string envKey)
        {
            string key = NormalizeEnvKey(envKey);
            lock (SyncLock)
            {
                var st = EnsureLoaded();
                return MaskForUi(key == "LIVE" ? st.Live : st.Test);
            }
        }

        public static (bool Ok, string Message, List<ValidationIssue> Issues, EnvironmentConfigDto Updated) SaveDatabaseConfig(
            string envKey, DatabaseConnectionSettings incoming, string user, string reason)
        {
            string key = NormalizeEnvKey(envKey);
            if (incoming == null)
            {
                return (false, "Database configuration payload is required.",
                    new List<ValidationIssue> { new ValidationIssue { FieldId = $"{key}_SqlServerHost", Message = "Missing database payload." } }, null);
            }

            var issues = new List<ValidationIssue>();
            if (string.IsNullOrWhiteSpace(incoming.SqlServerHost))
                issues.Add(new ValidationIssue { FieldId = $"{key}_SqlServerHost", Message = $"{key} Server/Host is required." });
            if (string.IsNullOrWhiteSpace(incoming.SqlServerDatabase))
                issues.Add(new ValidationIssue { FieldId = $"{key}_SqlServerDatabase", Message = $"{key} Database name is required." });
            if (incoming.SqlServerPort < 1 || incoming.SqlServerPort > 65535)
                issues.Add(new ValidationIssue { FieldId = $"{key}_SqlServerPort", Message = $"{key} Port must be between 1 and 65535." });
            if (incoming.ConnectionTimeoutSeconds < 1 || incoming.ConnectionTimeoutSeconds > 600)
                issues.Add(new ValidationIssue { FieldId = $"{key}_ConnectionTimeoutSeconds", Message = $"{key} Connection timeout must be between 1 and 600 seconds." });
            if (incoming.CommandTimeoutSeconds < 1 || incoming.CommandTimeoutSeconds > 3600)
                issues.Add(new ValidationIssue { FieldId = $"{key}_CommandTimeoutSeconds", Message = $"{key} Command timeout must be between 1 and 3600 seconds." });
            if (incoming.MinPoolSize < 0 || incoming.MaxPoolSize < 1 || incoming.MinPoolSize > incoming.MaxPoolSize)
                issues.Add(new ValidationIssue { FieldId = $"{key}_MaxPoolSize", Message = $"{key} Pool sizes invalid (Min <= Max, Max >= 1)." });

            if (issues.Count > 0)
            {
                return (false, issues[0].Message, issues, null);
            }

            lock (SyncLock)
            {
                var st = EnsureLoaded();
                var existing = key == "LIVE" ? st.Live : st.Test;
                var prevDb = JsonConvert.DeserializeObject<DatabaseConnectionSettings>(JsonConvert.SerializeObject(existing.Database));

                int newVersion = existing.ConfigVersion + 1;
                string actor = SafeUser(user);

                bool hostOrDbChanged =
                    !string.Equals(prevDb.SqlServerHost, incoming.SqlServerHost?.Trim(), StringComparison.OrdinalIgnoreCase)
                    || prevDb.SqlServerPort != incoming.SqlServerPort
                    || !string.Equals(prevDb.SqlServerDatabase, incoming.SqlServerDatabase?.Trim(), StringComparison.OrdinalIgnoreCase);

                bool passwordUpdated = IsNewPlainSecret(incoming.SqlServerPasswordMasked);
                string encryptedPwd = passwordUpdated
                    ? EncryptSecret(incoming.SqlServerPasswordMasked)
                    : prevDb.SqlServerPasswordEncrypted;

                existing.Database.ProviderType = string.IsNullOrWhiteSpace(incoming.ProviderType) ? prevDb.ProviderType : incoming.ProviderType.Trim();
                existing.Database.SqlServerHost = incoming.SqlServerHost.Trim();
                existing.Database.SqlServerPort = incoming.SqlServerPort;
                existing.Database.SqlServerDatabase = incoming.SqlServerDatabase.Trim();
                existing.Database.SqlServerUser = (incoming.SqlServerUser ?? string.Empty).Trim();
                existing.Database.SqlServerPasswordEncrypted = encryptedPwd;
                existing.Database.SqlServerPasswordMasked = MaskSecret(encryptedPwd);
                existing.Database.ConnectionTimeoutSeconds = incoming.ConnectionTimeoutSeconds;
                existing.Database.CommandTimeoutSeconds = incoming.CommandTimeoutSeconds;
                existing.Database.Pooling = incoming.Pooling;
                existing.Database.MinPoolSize = incoming.MinPoolSize;
                existing.Database.MaxPoolSize = incoming.MaxPoolSize;
                existing.Database.Encrypt = incoming.Encrypt;
                existing.Database.TrustServerCertificate = incoming.TrustServerCertificate;
                existing.Database.Enabled = incoming.Enabled;
                string rebuiltSql = BuildRawSqlConnectionStringFromFields(existing.Database);
                existing.Database.SqlConnectionStringEncrypted = !string.IsNullOrWhiteSpace(rebuiltSql) ? EncryptSecret(rebuiltSql) : string.Empty;
                existing.Database.SqlConnectionStringMasked = MaskSqlConnectionString(rebuiltSql);

                bool restartReq = existing.RestartRequired || (existing.IsActive && hostOrDbChanged);
                if (restartReq)
                {
                    existing.RestartRequired = true;
                    existing.RestartReason = BuildRestartReason(false, false, hostOrDbChanged, existing.RestartReason);
                }

                existing.ConfigVersion = newVersion;
                existing.AppliedVersion = restartReq ? existing.AppliedVersion : newVersion;
                existing.UpdatedBy = actor;
                existing.UpdatedAtUtc = DateTime.UtcNow;

                void AuditField(string field, object oldV, object newV)
                {
                    string o = Convert.ToString(oldV, CultureInfo.InvariantCulture) ?? string.Empty;
                    string n = Convert.ToString(newV, CultureInfo.InvariantCulture) ?? string.Empty;
                    if (!string.Equals(o, n, StringComparison.Ordinal))
                    {
                        RecordHistory(st, key, "Database", field, o, n, actor, reason, newVersion,
                            restartReq ? "PENDING_RESTART" : "APPLIED", restartReq, null);
                    }
                }

                AuditField("ProviderType", prevDb.ProviderType, existing.Database.ProviderType);
                AuditField("SqlServerHost", prevDb.SqlServerHost, existing.Database.SqlServerHost);
                AuditField("SqlServerPort", prevDb.SqlServerPort, existing.Database.SqlServerPort);
                AuditField("SqlServerDatabase", prevDb.SqlServerDatabase, existing.Database.SqlServerDatabase);
                AuditField("SqlServerUser", prevDb.SqlServerUser, existing.Database.SqlServerUser);
                if (passwordUpdated)
                {
                    RecordHistory(st, key, "Database", "SqlServerPassword", "********", "******** (updated)", actor, reason, newVersion,
                        restartReq ? "PENDING_RESTART" : "APPLIED", restartReq, null);
                }
                AuditField("ConnectionTimeoutSeconds", prevDb.ConnectionTimeoutSeconds, existing.Database.ConnectionTimeoutSeconds);
                AuditField("CommandTimeoutSeconds", prevDb.CommandTimeoutSeconds, existing.Database.CommandTimeoutSeconds);
                AuditField("Pooling", prevDb.Pooling, existing.Database.Pooling);
                AuditField("Encrypt", prevDb.Encrypt, existing.Database.Encrypt);
                AuditField("TrustServerCertificate", prevDb.TrustServerCertificate, existing.Database.TrustServerCertificate);
                AuditField("Enabled", prevDb.Enabled, existing.Database.Enabled);

                PersistState(st);
                return (true,
                    restartReq
                        ? $"{key} DB configuration saved (v{newVersion}). Restart required for active Hangfire storage connection."
                        : $"{key} DB configuration saved (v{newVersion}). New connections will use the updated settings.",
                    issues,
                    MaskForUi(existing));
            }
        }

        public static (bool Ok, string Message, EnvironmentConfigDto Updated) SetDatabaseEnabled(
            string envKey, bool enabled, string user, string reason)
        {
            string key = NormalizeEnvKey(envKey);
            lock (SyncLock)
            {
                var st = EnsureLoaded();
                var target = key == "LIVE" ? st.Live : st.Test;
                bool prev = target.Database.Enabled;
                string actor = SafeUser(user);

                if (prev == enabled)
                {
                    return (true, $"{key} DB is already {(enabled ? "ENABLED" : "DISABLED")}.", MaskForUi(target));
                }

                target.Database.Enabled = enabled;
                target.ConfigVersion++;
                target.AppliedVersion = target.ConfigVersion;
                target.UpdatedBy = actor;
                target.UpdatedAtUtc = DateTime.UtcNow;

                RecordHistory(st, key, "Database", "Enabled", prev.ToString(), enabled.ToString(), actor,
                    string.IsNullOrWhiteSpace(reason) ? (enabled ? $"Enabled {key} DB" : $"Disabled {key} DB") : reason,
                    target.ConfigVersion, "APPLIED", false, null);

                PersistState(st);
                return (true,
                    enabled
                        ? $"{key} DB enabled. New {key} connections are now permitted."
                        : $"{key} DB disabled. New {key} connections are blocked (no fallback to {(key == "TEST" ? "LIVE" : "TEST")}).",
                    MaskForUi(target));
            }
        }

        public static string BuildSqlConnectionString(string envKey)
        {
            string key = NormalizeEnvKey(envKey);
            EnvironmentConfigDto target;
            lock (SyncLock)
            {
                var st = EnsureLoaded();
                target = CloneDto(key == "LIVE" ? st.Live : st.Test);
            }

            if (target.Database == null)
                throw new InvalidOperationException($"{key} database configuration is missing.");
            if (!target.Database.Enabled)
                throw new InvalidOperationException($"{key} database is disabled. New {key} connections are blocked without cross-environment fallback.");

            if (!string.IsNullOrWhiteSpace(target.Database.SqlConnectionStringEncrypted))
            {
                string decryptedCs = DecryptSecret(target.Database.SqlConnectionStringEncrypted);
                if (!string.IsNullOrWhiteSpace(decryptedCs))
                {
                    var singleSb = new SqlConnectionStringBuilder(decryptedCs);
                    if (string.IsNullOrWhiteSpace(singleSb.DataSource) || string.IsNullOrWhiteSpace(singleSb.InitialCatalog))
                        throw new InvalidOperationException($"{key} SQL Connection String must include Server/Data Source and Database/Initial Catalog.");
                    singleSb.MultipleActiveResultSets = true;
                    return singleSb.ConnectionString;
                }
            }

            if (string.IsNullOrWhiteSpace(target.Database.SqlServerHost) || string.IsNullOrWhiteSpace(target.Database.SqlServerDatabase))
                throw new InvalidOperationException($"{key} database Server/Host and Database Name are required.");

            string dataSource = target.Database.SqlServerPort > 0 && target.Database.SqlServerPort != 1433 && !target.Database.SqlServerHost.Contains(",")
                ? $"{target.Database.SqlServerHost},{target.Database.SqlServerPort}"
                : target.Database.SqlServerHost;

            var sb = new SqlConnectionStringBuilder
            {
                DataSource = dataSource,
                InitialCatalog = target.Database.SqlServerDatabase,
                ConnectTimeout = Math.Max(1, target.Database.ConnectionTimeoutSeconds),
                Pooling = target.Database.Pooling,
                MinPoolSize = Math.Max(0, target.Database.MinPoolSize),
                MaxPoolSize = Math.Max(1, target.Database.MaxPoolSize),
                Encrypt = target.Database.Encrypt,
                TrustServerCertificate = target.Database.TrustServerCertificate,
                MultipleActiveResultSets = true
            };

            string pwd = DecryptSecret(target.Database.SqlServerPasswordEncrypted);
            if (!string.IsNullOrWhiteSpace(target.Database.SqlServerUser))
            {
                sb.UserID = target.Database.SqlServerUser;
                sb.Password = pwd ?? string.Empty;
                sb.IntegratedSecurity = false;
            }
            else
            {
                sb.IntegratedSecurity = true;
            }

            return sb.ConnectionString;
        }

        public static (bool Ok, string Message, long DurationMs, EnvironmentConfigDto Updated) TestDatabaseConnection(string envKey, string user)
        {
            string key = NormalizeEnvKey(envKey);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string cs;
            int cmdTimeout = 10;
            try
            {
                cs = BuildSqlConnectionString(key);
                lock (SyncLock)
                {
                    var st = EnsureLoaded();
                    var dto = key == "LIVE" ? st.Live : st.Test;
                    cmdTimeout = Math.Max(1, Math.Min(30, dto.Database.CommandTimeoutSeconds));
                }
            }
            catch (Exception exPre)
            {
                sw.Stop();
                RecordConnectionTestOutcome(key, false, sw.ElapsedMilliseconds, exPre.Message, user);
                return (false, exPre.Message, sw.ElapsedMilliseconds, GetDatabaseConfig(key));
            }

            try
            {
                using (var conn = new SqlConnection(cs))
                {
                    conn.Open();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandTimeout = cmdTimeout;
                        cmd.CommandText = "SELECT 1";
                        cmd.ExecuteScalar();
                    }
                }
                sw.Stop();
                string okMsg = $"Connected to {key} DB in {sw.ElapsedMilliseconds} ms.";
                RecordConnectionTestOutcome(key, true, sw.ElapsedMilliseconds, okMsg, user);
                return (true, okMsg, sw.ElapsedMilliseconds, GetDatabaseConfig(key));
            }
            catch (Exception ex)
            {
                sw.Stop();
                string safeErr = TenXLogger.Redact(ex.Message);
                RecordConnectionTestOutcome(key, false, sw.ElapsedMilliseconds, safeErr, user);
                return (false, $"{key} DB connection failed ({sw.ElapsedMilliseconds} ms): {safeErr}", sw.ElapsedMilliseconds, GetDatabaseConfig(key));
            }
        }

        public static void RecordIndividualTestResult(string envKey, string kind, bool success, long durationMs, string summaryText, string user)
        {
            string key = NormalizeEnvKey(envKey);
            lock (SyncLock)
            {
                var st = EnsureLoaded();
                var dto = key == "LIVE" ? st.Live : st.Test;
                if (string.Equals(kind, "HANA", StringComparison.OrdinalIgnoreCase))
                    dto.Database.LastHanaTestResult = summaryText;
                else if (string.Equals(kind, "SQL", StringComparison.OrdinalIgnoreCase))
                    dto.Database.LastSqlTestResult = summaryText;
                RecordHistory(st, key, "Database", $"{kind}ConnectionTest", "-", summaryText,
                    SafeUser(user), $"{kind} connection test", dto.ConfigVersion, success ? "TEST_OK" : "TEST_FAILED", false, success ? null : Truncate(summaryText, 500));
                PersistState(st);
            }
        }

        public static void RecordTestResultPublic(string envKey, bool success, long durationMs, string summaryText, string user)
        {
            string key = NormalizeEnvKey(envKey);
            _sessionLastTestResults[key] = summaryText ?? string.Empty;
            lock (SyncLock)
            {
                var st = EnsureLoaded();
                var dto = key == "LIVE" ? st.Live : st.Test;
                if (success) dto.Database.LastSuccessUtc = DateTime.UtcNow;
                else dto.Database.LastFailureUtc = DateTime.UtcNow;
                dto.Database.LastTestResult = summaryText;
                RecordHistory(st, key, "Database", "ConnectionTest", "-", summaryText,
                    SafeUser(user), "8-step connection test", dto.ConfigVersion, success ? "TEST_OK" : "TEST_FAILED", false, success ? null : Truncate(summaryText, 500));
                PersistState(st);
            }
            TenXLogger.Info("CentralConfig", "-", "-", key, "CONFIG_TEST_RESULT",
                $"env={key}|ok={success}|durationMs={durationMs}|result={summaryText}");
        }

        public static EnvironmentConfigDto GetUnmaskedEnvForInternalUse(string envKey)
        {
            string key = NormalizeEnvKey(envKey);
            lock (SyncLock)
            {
                var st = EnsureLoaded();
                return CloneDto(key == "LIVE" ? st.Live : st.Test);
            }
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _sessionLastTestResults =
            new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public static string GetSessionLastTestResult(string envKey)
        {
            string key = NormalizeEnvKey(envKey);
            return _sessionLastTestResults.TryGetValue(key, out string val) ? (val ?? string.Empty) : string.Empty;
        }

        private static void RecordConnectionTestOutcome(string envKey, bool success, long durationMs, string message, string user)
        {
            _sessionLastTestResults[NormalizeEnvKey(envKey)] = message ?? string.Empty;
            lock (SyncLock)
            {
                var st = EnsureLoaded();
                var dto = envKey == "LIVE" ? st.Live : st.Test;
                if (success)
                    dto.Database.LastSuccessUtc = DateTime.UtcNow;
                else
                    dto.Database.LastFailureUtc = DateTime.UtcNow;

                dto.Database.LastTestResult = $"{(success ? "SUCCESS" : "FAILED")} ({durationMs} ms): {Truncate(message, 300)}";
                RecordHistory(st, envKey, "Database", "ConnectionTest", "-", dto.Database.LastTestResult,
                    SafeUser(user), "Database connection test", dto.ConfigVersion, success ? "TEST_OK" : "TEST_FAILED", false, success ? null : Truncate(message, 500));
                PersistState(st);
            }
        }

        public static List<ConfigChangeHistoryEntry> GetDatabaseHistory(string envKey = null, int limit = 50)
        {
            lock (SyncLock)
            {
                var st = EnsureLoaded();
                IEnumerable<ConfigChangeHistoryEntry> q = st.History.Where(h => string.Equals(h.Process, "Database", StringComparison.OrdinalIgnoreCase) || string.Equals(h.Process, "Environment", StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(envKey))
                {
                    string key = NormalizeEnvKey(envKey);
                    q = q.Where(h => string.Equals(h.Environment, key, StringComparison.OrdinalIgnoreCase));
                }
                return q.OrderByDescending(h => h.HistoryId).Take(limit).ToList();
            }
        }

        public static (bool Ok, string Message, CentralConfigState State) SwitchActiveEnvironment(string envKey, string user, string reason)
        {
            string target = NormalizeEnvKey(envKey);
            lock (SyncLock)
            {
                var st = EnsureLoaded();
                string prev = st.ActiveEnvironment;
                if (prev == target)
                {
                    return (true, $"Environment is already '{target}'.", GetMaskedStateForUi());
                }

                st.ActiveEnvironment = target;
                st.Test.IsActive = (target == "TEST");
                st.Live.IsActive = (target == "LIVE");

                var targetDto = target == "LIVE" ? st.Live : st.Test;
                targetDto.ConfigVersion++;
                targetDto.UpdatedBy = SafeUser(user);
                targetDto.UpdatedAtUtc = DateTime.UtcNow;

                RecordHistory(st, target, "Environment", "ActiveEnvironment", prev, target, SafeUser(user),
                    string.IsNullOrWhiteSpace(reason) ? "Switched active environment" : reason,
                    targetDto.ConfigVersion, "APPLIED", false, null);

                PersistState(st);
                ApplyImmediateRuntimeSideEffects(targetDto, applySchedules: true);
                return (true, $"Active environment switched from {prev} to {target}.", GetMaskedStateForUi());
            }
        }

        public static (bool Ok, string Message, List<ValidationIssue> Issues, EnvironmentConfigDto Updated) SaveEnvironmentConfig(
            string envKey, EnvironmentConfigDto incoming, string user, string reason)
        {
            string key = NormalizeEnvKey(envKey);
            if (incoming == null)
            {
                return (false, "Configuration payload is required.",
                    new List<ValidationIssue> { new ValidationIssue { FieldId = "envSelect", Message = "Missing payload" } }, null);
            }

            if (LastStoreReadFailed)
            {
                return (false, $"Cannot save while SQL Server configuration store cannot be read: {LastStoreReadError}",
                    new List<ValidationIssue> { new ValidationIssue { FieldId = "storeBanner", Message = LastStoreReadError ?? "Store read failed" } }, null);
            }

            incoming.EnvKey = key;

            lock (SyncLock)
            {
                var st = EnsureLoaded();
                var existing = key == "LIVE" ? st.Live : st.Test;
                MergeUnpostedSections(existing, incoming);
                PreserveOrEncryptSecrets(existing, incoming);

                // Auto-fill Company DB from HANA CS= / CURRENTSCHEMA= if blank
                string hanaSchema = HanaConnectionFactory.ParseSchema(incoming.Database.HanaConnectionString);
                if (string.IsNullOrWhiteSpace(incoming.Database.ServiceLayerCompanyDb) && !string.IsNullOrWhiteSpace(hanaSchema))
                {
                    incoming.Database.ServiceLayerCompanyDb = hanaSchema;
                }

                var issues = ValidateEnvironmentConfig(incoming);
                if (issues.Count > 0)
                {
                    return (false, issues[0].Message, issues, null);
                }

                if (incoming.ConfigVersion > 0 && incoming.ConfigVersion != existing.ConfigVersion)
                {
                    return (false,
                        $"Configuration version conflict: expected v{existing.ConfigVersion}, received v{incoming.ConfigVersion}. Reload and try again.",
                        new List<ValidationIssue>
                        {
                            new ValidationIssue
                            {
                                FieldId = "configVersion",
                                Message = $"Version conflict (server is v{existing.ConfigVersion}, form was v{incoming.ConfigVersion}). Reload and try again."
                            }
                        },
                        null);
                }

                int newVersion = existing.ConfigVersion + 1;
                string actor = SafeUser(user);

                bool workerChanged = existing.Workers.ConfiguredWorkerCount != incoming.Workers.ConfiguredWorkerCount;
                bool queueChanged = !string.Equals(existing.Workers.QueueAssignment, incoming.Workers.QueueAssignment, StringComparison.OrdinalIgnoreCase);
                bool dbConnChanged = !string.Equals(existing.Database.SqlServerHost, incoming.Database.SqlServerHost, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(existing.Database.SqlServerDatabase, incoming.Database.SqlServerDatabase, StringComparison.OrdinalIgnoreCase)
                    || existing.Database.SqlServerPort != incoming.Database.SqlServerPort;
                bool scheduleChanged = existing.Scheduling.ApScheduleEnabled != incoming.Scheduling.ApScheduleEnabled
                    || !string.Equals(existing.Scheduling.ApCron, incoming.Scheduling.ApCron, StringComparison.Ordinal)
                    || existing.Scheduling.ArScheduleEnabled != incoming.Scheduling.ArScheduleEnabled
                    || !string.Equals(existing.Scheduling.ArCron, incoming.Scheduling.ArCron, StringComparison.Ordinal)
                    || existing.Scheduling.TaxillaScheduleEnabled != incoming.Scheduling.TaxillaScheduleEnabled
                    || !string.Equals(existing.Scheduling.TaxillaCron, incoming.Scheduling.TaxillaCron, StringComparison.Ordinal);

                bool restartReq = existing.RestartRequired || workerChanged || queueChanged || dbConnChanged;
                string restartReason = restartReq
                    ? BuildRestartReason(workerChanged, queueChanged, dbConnChanged, existing.RestartReason)
                    : string.Empty;

                incoming.IsActive = (st.ActiveEnvironment == key);
                incoming.ConfigVersion = newVersion;
                incoming.AppliedVersion = restartReq ? existing.AppliedVersion : newVersion;
                incoming.RestartRequired = restartReq;
                incoming.RestartReason = restartReason;
                incoming.UpdatedBy = actor;
                incoming.UpdatedAtUtc = DateTime.UtcNow;

                var changedNames = CollectChangedFieldNames(existing, incoming);
                var candidate = new CentralConfigState
                {
                    ActiveEnvironment = st.ActiveEnvironment,
                    Test = key == "TEST" ? CloneDto(incoming) : CloneDto(st.Test),
                    Live = key == "LIVE" ? CloneDto(incoming) : CloneDto(st.Live),
                    History = new List<ConfigChangeHistoryEntry>(st.History ?? new List<ConfigChangeHistoryEntry>())
                };
                RecordDiffHistory(candidate, key, existing, incoming, actor, reason, newVersion, restartReq);

                PersistStateWithStatus(candidate, out bool sqlAttempted, out bool sqlOk, out bool mirrorOk, out string sqlErr);
                if (sqlAttempted && !sqlOk)
                {
                    TenXLogger.Error("CentralConfig", "-", "-", key, "CONFIG_SAVE",
                        $"CONFIG_SAVE env={key} fields={changedNames.Count} store=FAIL mirror=FAIL version={newVersion} err={TenXLogger.Redact(sqlErr)}");
                    return (false,
                        $"Save failed: SQL Server configuration store write failed ({sqlErr}). Local mirror and cache were not modified.",
                        new List<ValidationIssue> { new ValidationIssue { FieldId = "storeBanner", Message = sqlErr } },
                        null);
                }

                st.Test = candidate.Test;
                st.Live = candidate.Live;
                st.History = candidate.History;
                _cachedState = st;
                UpdateLoadMetadataAfterSave(key, incoming, sqlOk ? "SQL Store" : "Local Mirror");

                TenXLogger.Info("CentralConfig", "-", "-", key, "CONFIG_SAVE",
                    $"CONFIG_SAVE env={key} fields={changedNames.Count} store={(sqlAttempted ? (sqlOk ? "OK" : "FAIL") : "SKIP")} mirror={(mirrorOk ? "OK" : "FAIL")} version={newVersion}");

                if (st.ActiveEnvironment == key)
                {
                    ApplyImmediateRuntimeSideEffects(incoming, applySchedules: scheduleChanged);
                }

                try
                {
                    TenantGuard.ResetLoggedReadyCache(key);
                    BackgroundApPostingService.InvalidateCachedConfigs();
                    TenantRegistry.LoadAllTenants();
                }
                catch { }

                return (true,
                    restartReq
                        ? $"{key} configuration saved (v{newVersion}). Application restart required for Hangfire server/worker/storage changes."
                        : $"{key} configuration saved and applied immediately (v{newVersion}).",
                    issues,
                    MaskForUi(incoming));
            }
        }

        private static void MergeUnpostedSections(EnvironmentConfigDto existing, EnvironmentConfigDto incoming)
        {
            if (existing == null || incoming == null) return;
            if (incoming.Database == null) incoming.Database = CloneDto(existing).Database;
            if (incoming.Workers == null) incoming.Workers = CloneDto(existing).Workers;
            if (incoming.Queues == null || incoming.Queues.Count == 0) incoming.Queues = CloneDto(existing).Queues;
            if (incoming.ApProcessing == null) incoming.ApProcessing = CloneDto(existing).ApProcessing;
            if (incoming.TaxillaProcessing == null) incoming.TaxillaProcessing = CloneDto(existing).TaxillaProcessing;
            if (incoming.Authentication == null) incoming.Authentication = CloneDto(existing).Authentication;
            if (incoming.Scheduling == null) incoming.Scheduling = CloneDto(existing).Scheduling;
            if (incoming.RetryRecovery == null) incoming.RetryRecovery = CloneDto(existing).RetryRecovery;
            if (incoming.Logging == null) incoming.Logging = CloneDto(existing).Logging;
            if (incoming.Performance == null) incoming.Performance = CloneDto(existing).Performance;
            if (incoming.Notifications == null) incoming.Notifications = CloneDto(existing).Notifications;
            if (incoming.Security == null) incoming.Security = CloneDto(existing).Security;
            if (incoming.LegacyService == null) incoming.LegacyService = CloneDto(existing).LegacyService;
            if (string.IsNullOrWhiteSpace(incoming.BusinessTimeZoneId)) incoming.BusinessTimeZoneId = existing.BusinessTimeZoneId ?? "Arab Standard Time";
            if (incoming.Attendance == null) incoming.Attendance = CloneDto(existing).Attendance ?? new AttendanceSettings();
            if (incoming.CloseDocs == null) incoming.CloseDocs = CloneDto(existing).CloseDocs ?? new CloseDocsSettings();
            if (incoming.BulkPrice == null) incoming.BulkPrice = CloneDto(existing).BulkPrice ?? new BulkPriceSettings();
            if (incoming.Mrp == null) incoming.Mrp = CloneDto(existing).Mrp ?? new MrpSettings();
            if (incoming.LsPos == null) incoming.LsPos = CloneDto(existing).LsPos ?? new LsPosSettings();
            if (incoming.Tenants == null || incoming.Tenants.Count == 0) incoming.Tenants = CloneDto(existing).Tenants;
            if (string.IsNullOrWhiteSpace(incoming.Database.LastTestResult))
            {
                incoming.Database.LastTestResult = existing.Database.LastTestResult;
                incoming.Database.LastSuccessUtc = existing.Database.LastSuccessUtc;
                incoming.Database.LastFailureUtc = existing.Database.LastFailureUtc;
            }
            if (string.IsNullOrWhiteSpace(incoming.Database.LastHanaTestResult))
                incoming.Database.LastHanaTestResult = existing.Database.LastHanaTestResult;
            if (string.IsNullOrWhiteSpace(incoming.Database.LastSqlTestResult))
                incoming.Database.LastSqlTestResult = existing.Database.LastSqlTestResult;
        }

        private static List<string> CollectChangedFieldNames(EnvironmentConfigDto oldDto, EnvironmentConfigDto newDto)
        {
            var names = new List<string>();
            if (!string.Equals(oldDto.Database.SqlConnectionStringEncrypted, newDto.Database.SqlConnectionStringEncrypted, StringComparison.Ordinal)) names.Add("SqlConnectionString");
            if (!string.Equals(oldDto.Database.HanaConnectionString, newDto.Database.HanaConnectionString, StringComparison.Ordinal)) names.Add("HanaConnectionString");
            if (!string.Equals(oldDto.Database.ServiceLayerUrl, newDto.Database.ServiceLayerUrl, StringComparison.OrdinalIgnoreCase)) names.Add("ServiceLayerUrl");
            if (!string.Equals(oldDto.Database.ServiceLayerCompanyDb, newDto.Database.ServiceLayerCompanyDb, StringComparison.OrdinalIgnoreCase)) names.Add("ServiceLayerCompanyDb");
            if (!string.Equals(oldDto.Database.ServiceLayerUser, newDto.Database.ServiceLayerUser, StringComparison.Ordinal)) names.Add("ServiceLayerUser");
            if (!string.Equals(oldDto.Database.SapPasswordEncrypted, newDto.Database.SapPasswordEncrypted, StringComparison.Ordinal)) names.Add("SapPassword");
            if (oldDto.ApProcessing.PostingEnabled != newDto.ApProcessing.PostingEnabled) names.Add("PostingEnabled");
            if (oldDto.ApProcessing.MaxParallelPostingWorkers != newDto.ApProcessing.MaxParallelPostingWorkers) names.Add("MaxParallelPostingWorkers");
            if (oldDto.ApProcessing.LoginStaggerMs != newDto.ApProcessing.LoginStaggerMs) names.Add("LoginStaggerMs");
            if (oldDto.ApProcessing.StalePostingRecoveryMinutes != newDto.ApProcessing.StalePostingRecoveryMinutes) names.Add("StalePostingRecoveryMinutes");
            if (oldDto.ApProcessing.ServiceLayerTimeoutMs != newDto.ApProcessing.ServiceLayerTimeoutMs) names.Add("ServiceLayerTimeoutMs");
            if (oldDto.Performance.HanaCommandTimeoutSeconds != newDto.Performance.HanaCommandTimeoutSeconds) names.Add("HanaCommandTimeoutSeconds");
            return names;
        }

        public static (bool Ok, string Message, EnvironmentConfigDto Updated) UseWebConfigDbEntitiesForEnvironment(string envKey, string user)
        {
            string key = NormalizeEnvKey(envKey);
            string dbCs = ConfigurationManager.ConnectionStrings["DBEntities"]?.ConnectionString ?? string.Empty;
            if (!SqlDiagnosticsService.ValidateSqlConnectionStringSafety(dbCs, out string err))
            {
                return (false, err, null);
            }

            lock (SyncLock)
            {
                var st = EnsureLoaded();
                var dto = key == "LIVE" ? st.Live : st.Test;
                PopulateSqlFieldsFromConnectionString(dto.Database, dbCs);
                dto.ConfigVersion++;
                dto.UpdatedBy = SafeUser(user);
                dto.UpdatedAtUtc = DateTime.UtcNow;
                RecordHistory(st, key, "Database", "SqlConnectionString", "********", MaskSqlConnectionString(dbCs),
                    SafeUser(user), "Copied Web.config DBEntities server-side", dto.ConfigVersion, "APPLIED", false, null);
                PersistState(st);
                return (true, $"Copied Web.config DBEntities into {key} DB server-side.", MaskForUi(dto));
            }
        }

        private static void StartStoreRetryLoopIfNeeded()
        {
            if (SqlStoreReadOverrideForTests != null) return;
            if (Interlocked.CompareExchange(ref _storeRetryRunning, 1, 0) != 0) return;
            System.Threading.Tasks.Task.Run(async () =>
            {
                int[] backoff = { 5, 10, 30, 60 };
                int attempt = 0;
                try
                {
                    while (LastStoreReadFailed)
                    {
                        int delaySec = backoff[Math.Min(attempt, backoff.Length - 1)];
                        attempt++;
                        await System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(delaySec)).ConfigureAwait(false);
                        lock (SyncLock)
                        {
                            if (!LastStoreReadFailed) break;
                            if (TryLoadFromSqlServer(out var recovered))
                            {
                                BackfillMissingFromTenantsAndWebConfig(recovered);
                                _cachedState = recovered;
                                TenXLogger.Info("CentralConfig", "-", "-", "STORE", "CONFIG_STORE_RECOVERED",
                                    $"SQL Server configuration store recovered after {attempt} attempt(s).");
                                break;
                            }
                        }
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _storeRetryRunning, 0);
                }
            });
        }

        public static List<string> GetEnvironmentDiagnostics(EnvironmentConfigDto dto, out string schemaFromConn, out bool hasSchemaMismatch, Config.TenantContext resolvedTenantOverride = null)
        {
            schemaFromConn = string.Empty;
            hasSchemaMismatch = false;
            var diags = new List<string>();
            if (dto?.Database == null) return diags;

            // Disabled environments (e.g. LIVE when enabled=false) are never validated or warned about
            if (!dto.Database.Enabled) return diags;

            Config.TenantContext tcMatch = resolvedTenantOverride;
            if (tcMatch == null)
            {
                try
                {
                    tcMatch = Config.TenantRegistry.LoadAllTenants()?.FirstOrDefault(t =>
                        t != null && string.Equals(t.Id, dto.EnvKey, StringComparison.OrdinalIgnoreCase));
                }
                catch { }
            }

            if (tcMatch != null && !tcMatch.Enabled)
            {
                // Tenant in tenants.config is explicitly disabled
                return diags;
            }

            // Use resolved tenants.config values when present; never warn about ignored SQL-stored values
            bool useTenantFile = tcMatch != null && tcMatch.Enabled && !string.IsNullOrWhiteSpace(tcMatch.HanaConnection);
            string hanaCs = useTenantFile ? tcMatch.HanaConnection : (dto.Database.HanaConnectionString ?? string.Empty);
            string companyDb = useTenantFile ? (tcMatch.CompanyDb ?? string.Empty).Trim() : (dto.Database.ServiceLayerCompanyDb ?? string.Empty).Trim();
            string slUrl = useTenantFile ? (tcMatch.ServiceLayerUrl ?? string.Empty) : (dto.Database.ServiceLayerUrl ?? string.Empty);
            string slUser = useTenantFile ? (tcMatch.SapUser ?? string.Empty) : (dto.Database.ServiceLayerUser ?? string.Empty);
            string slPass = useTenantFile ? (tcMatch.SapPassword ?? string.Empty) : string.Empty;

            string sqlCs = !string.IsNullOrWhiteSpace(dto.Database.SqlConnectionStringEncrypted)
                ? DecryptSecret(dto.Database.SqlConnectionStringEncrypted)
                : (dto.Database.SqlConnectionStringMasked ?? string.Empty);

            if (ContainsPlaceholder(hanaCs) || ContainsPlaceholder(companyDb) || ContainsPlaceholder(slUrl) || ContainsPlaceholder(slUser) || ContainsPlaceholder(slPass) ||
                (!useTenantFile && ContainsPlaceholder(sqlCs)))
            {
                diags.Add("Placeholder value CHANGE_ME found.");
            }

            if (!string.IsNullOrWhiteSpace(hanaCs))
            {
                schemaFromConn = HanaConnectionFactory.ParseSchema(hanaCs) ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(schemaFromConn) && !string.IsNullOrWhiteSpace(companyDb) &&
                    !string.Equals(schemaFromConn, companyDb, StringComparison.OrdinalIgnoreCase))
                {
                    hasSchemaMismatch = true;
                    diags.Add($"Schema in connection string ({schemaFromConn}) does not match Company DB ({companyDb}).");
                }

                string driver = HanaConnectionFactory.ParseDriverName(hanaCs);
                if (Environment.Is64BitProcess && string.Equals(driver, "HDBODBC32", StringComparison.OrdinalIgnoreCase))
                {
                    diags.Add("Driver HDBODBC32 cannot run in a 64-bit process, use Driver={HDBODBC}.");
                }

                HanaConnectionFactory.ParseServerHost(hanaCs, out string host, out _);
                if (!string.IsNullOrWhiteSpace(host) && !IPAddress.TryParse(host, out _))
                {
                    try
                    {
                        var dnsTask = Dns.GetHostAddressesAsync(host);
                        dnsTask.ContinueWith(t => { var _ = t.Exception; }, System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
                        if (!dnsTask.Wait(400) || dnsTask.Result == null || dnsTask.Result.Length == 0)
                            diags.Add($"Host {host} does not resolve, use the IP.");
                    }
                    catch
                    {
                        diags.Add($"Host {host} does not resolve, use the IP.");
                    }
                }
            }
            return diags;
        }

        private static bool ContainsPlaceholder(string val)
        {
            return !string.IsNullOrWhiteSpace(val) && val.IndexOf("CHANGE_ME", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static Config.TenantContext ApplyTenantOverrides(Config.TenantContext baseTenant)
        {
            if (baseTenant == null || !baseTenant.Enabled) return baseTenant;
            EnvironmentConfigDto stored = null;
            try { stored = GetUnmaskedEnvForInternalUse(baseTenant.Id); } catch { }
            var db = stored?.Database;
            if (db == null) return baseTenant;

            string hana = baseTenant.HanaConnection;
            if (!string.IsNullOrWhiteSpace(db.HanaConnectionString) && !ContainsPlaceholder(db.HanaConnectionString))
            {
                hana = db.HanaConnectionString.Trim();
                TenXLogger.Info("CentralConfig", "-", baseTenant.Id, baseTenant.CompanyDb, "CONFIG_OVERRIDE", $"CONFIG_OVERRIDE tenant={baseTenant.Id} field=HanaConnection");
            }

            string slUrl = baseTenant.ServiceLayerUrl;
            if (!string.IsNullOrWhiteSpace(db.ServiceLayerUrl) && !ContainsPlaceholder(db.ServiceLayerUrl))
            {
                slUrl = db.ServiceLayerUrl.Trim();
                TenXLogger.Info("CentralConfig", "-", baseTenant.Id, baseTenant.CompanyDb, "CONFIG_OVERRIDE", $"CONFIG_OVERRIDE tenant={baseTenant.Id} field=ServiceLayerUrl");
            }

            string compDb = baseTenant.CompanyDb;
            if (!string.IsNullOrWhiteSpace(db.ServiceLayerCompanyDb) && !ContainsPlaceholder(db.ServiceLayerCompanyDb))
            {
                compDb = db.ServiceLayerCompanyDb.Trim();
                TenXLogger.Info("CentralConfig", "-", baseTenant.Id, baseTenant.CompanyDb, "CONFIG_OVERRIDE", $"CONFIG_OVERRIDE tenant={baseTenant.Id} field=CompanyDb");
            }

            string sapUser = baseTenant.SapUser;
            if (!string.IsNullOrWhiteSpace(db.ServiceLayerUser) && !ContainsPlaceholder(db.ServiceLayerUser))
            {
                sapUser = db.ServiceLayerUser.Trim();
                TenXLogger.Info("CentralConfig", "-", baseTenant.Id, baseTenant.CompanyDb, "CONFIG_OVERRIDE", $"CONFIG_OVERRIDE tenant={baseTenant.Id} field=SapUser");
            }

            string sapPwd = baseTenant.SapPassword;
            if (!string.IsNullOrWhiteSpace(db.SapPasswordEncrypted))
            {
                if (TryDecryptSecret(db.SapPasswordEncrypted, out string decPwd, out _) && !string.IsNullOrWhiteSpace(decPwd))
                {
                    sapPwd = decPwd;
                    TenXLogger.Info("CentralConfig", "-", baseTenant.Id, baseTenant.CompanyDb, "CONFIG_OVERRIDE", $"CONFIG_OVERRIDE tenant={baseTenant.Id} field=SapPassword");
                }
            }

            return new Config.TenantContext(
                id: baseTenant.Id,
                enabled: baseTenant.Enabled,
                companyDb: compDb,
                hanaConnection: hana,
                serviceLayerUrl: slUrl,
                sapUser: sapUser,
                sapPassword: sapPwd,
                docTypeCode: baseTenant.DocTypeCode,
                arSyncEnabled: baseTenant.ArSyncEnabled,
                lookbackDays: baseTenant.LookbackDays,
                batchSize: baseTenant.BatchSize,
                timeoutMinutes: baseTenant.TimeoutMinutes,
                udoEndpoint: baseTenant.UdoEndpoint,
                childCollection: baseTenant.ChildCollection,
                setProcStatus: baseTenant.SetProcStatus,
                isLegacy: baseTenant.IsLegacy,
                hanaConnectionSource: baseTenant.HanaConnectionSource);
        }

        public static List<ValidationIssue> ValidateEnvironmentConfig(EnvironmentConfigDto cfg, Config.TenantContext tenantFallbackOverride = null)
        {
            var issues = new List<ValidationIssue>();
            Config.TenantContext tcMatch = tenantFallbackOverride;
            if (tcMatch == null)
            {
                try
                {
                    tcMatch = Config.TenantRegistry.LoadAllTenants()?.FirstOrDefault(t =>
                        t != null && t.Enabled && string.Equals(t.Id, cfg.EnvKey, StringComparison.OrdinalIgnoreCase));
                }
                catch { }
            }
            bool hasTenantFallback = tcMatch != null && tcMatch.Enabled;

            string sqlCsCheck = !string.IsNullOrWhiteSpace(cfg.Database?.SqlConnectionStringEncrypted)
                ? DecryptSecret(cfg.Database.SqlConnectionStringEncrypted)
                : (cfg.Database?.SqlConnectionStringMasked ?? string.Empty);
            if (string.IsNullOrWhiteSpace(sqlCsCheck) && (string.IsNullOrWhiteSpace(cfg.Database?.SqlServerHost) || string.IsNullOrWhiteSpace(cfg.Database?.SqlServerDatabase)))
            {
                issues.Add(new ValidationIssue { FieldId = "fSqlCs", Message = "SQL Connection String is required." });
            }
            else if (!string.IsNullOrWhiteSpace(sqlCsCheck))
            {
                try
                {
                    var sb = new SqlConnectionStringBuilder(sqlCsCheck);
                    if (string.IsNullOrWhiteSpace(sb.DataSource) || string.IsNullOrWhiteSpace(sb.InitialCatalog))
                        issues.Add(new ValidationIssue { FieldId = "fSqlCs", Message = "SQL Connection String must include Server and Database." });
                    else if (!sb.IntegratedSecurity && (string.IsNullOrWhiteSpace(sb.Password) || IsMaskedPasswordToken(sb.Password)))
                        issues.Add(new ValidationIssue { FieldId = "fSqlCs", Message = "Enter the full SQL connection string including the password" });
                }
                catch (Exception ex)
                {
                    issues.Add(new ValidationIssue { FieldId = "fSqlCs", Message = "SQL Connection String is invalid: " + ex.Message });
                }
            }

            string hanaCsCheck = !string.IsNullOrWhiteSpace(cfg.Database?.HanaConnectionString)
                ? cfg.Database.HanaConnectionString
                : (hasTenantFallback ? (tcMatch.HanaConnection ?? string.Empty) : string.Empty);
            string compDb = !string.IsNullOrWhiteSpace(cfg.Database?.ServiceLayerCompanyDb)
                ? cfg.Database.ServiceLayerCompanyDb.Trim()
                : (hasTenantFallback ? (tcMatch.CompanyDb ?? string.Empty).Trim() : string.Empty);
            string slUrlCheck = !string.IsNullOrWhiteSpace(cfg.Database?.ServiceLayerUrl)
                ? cfg.Database.ServiceLayerUrl
                : (hasTenantFallback ? (tcMatch.ServiceLayerUrl ?? string.Empty) : string.Empty);
            string slUserCheck = !string.IsNullOrWhiteSpace(cfg.Database?.ServiceLayerUser)
                ? cfg.Database.ServiceLayerUser
                : (hasTenantFallback ? (tcMatch.SapUser ?? string.Empty) : string.Empty);
            bool hasSapPass = !string.IsNullOrWhiteSpace(cfg.Database?.SapPasswordEncrypted)
                || IsNewPlainSecret(cfg.Database?.SapPasswordMasked)
                || (hasTenantFallback && !string.IsNullOrWhiteSpace(tcMatch.SapPassword));

            if (string.IsNullOrWhiteSpace(hanaCsCheck))
            {
                issues.Add(new ValidationIssue { FieldId = "fHanaCs", Message = "HANA Connection String is required." });
            }
            else
            {
                string driver = HanaConnectionFactory.ParseDriverName(hanaCsCheck);
                if (Environment.Is64BitProcess && string.Equals(driver, "HDBODBC32", StringComparison.OrdinalIgnoreCase))
                {
                    issues.Add(new ValidationIssue { FieldId = "fHanaCs", Message = "Driver HDBODBC32 cannot run in a 64-bit process, use Driver={HDBODBC}." });
                }
                string hanaSchema = HanaConnectionFactory.ParseSchema(hanaCsCheck);
                if (!string.IsNullOrWhiteSpace(hanaSchema) && !string.IsNullOrWhiteSpace(compDb) &&
                    !string.Equals(hanaSchema, compDb, StringComparison.OrdinalIgnoreCase))
                {
                    issues.Add(new ValidationIssue { FieldId = "fSlCompany", Message = $"Schema in connection string ({hanaSchema}) does not match Company DB ({compDb})." });
                }
            }

            if (string.IsNullOrWhiteSpace(compDb))
                issues.Add(new ValidationIssue { FieldId = "fSlCompany", Message = "Company DB is required." });
            if (string.IsNullOrWhiteSpace(slUrlCheck))
                issues.Add(new ValidationIssue { FieldId = "fSlUrl", Message = "Service Layer URL is required." });
            if (string.IsNullOrWhiteSpace(slUserCheck))
                issues.Add(new ValidationIssue { FieldId = "fSlUser", Message = "SL User is required." });
            if (!hasSapPass)
                issues.Add(new ValidationIssue { FieldId = "fSlPass", Message = "SL Password is required." });

            if (ContainsPlaceholder(hanaCsCheck) || ContainsPlaceholder(sqlCsCheck) ||
                ContainsPlaceholder(compDb) || ContainsPlaceholder(slUrlCheck) ||
                ContainsPlaceholder(slUserCheck) || ContainsPlaceholder(cfg.Database?.SapPasswordMasked))
            {
                issues.Add(new ValidationIssue { FieldId = "fHanaCs", Message = "Placeholder value CHANGE_ME is not allowed." });
            }
            if (cfg.Workers.ConfiguredWorkerCount < 1 || cfg.Workers.ConfiguredWorkerCount > 20)
                issues.Add(new ValidationIssue { FieldId = "cfgWorkerCount", Message = "Worker count must be between 1 and 20." });
            if (cfg.ApProcessing.BatchSize < 1 || cfg.ApProcessing.BatchSize > 1000)
                issues.Add(new ValidationIssue { FieldId = "cfgApBatchSize", Message = "AP Batch Size must be between 1 and 1000." });
            if (cfg.ApProcessing.MaxParallelPostingWorkers < 1 || cfg.ApProcessing.MaxParallelPostingWorkers > 16)
                issues.Add(new ValidationIssue { FieldId = "cfgApParallelWorkers", Message = "AP Max Parallel Posting Workers must be between 1 and 16." });
            if (cfg.ApProcessing.ServiceLayerTimeoutMs < 5000 || cfg.ApProcessing.ServiceLayerTimeoutMs > 600000)
                issues.Add(new ValidationIssue { FieldId = "cfgSlTimeoutMs", Message = "Service Layer Timeout must be between 5000 and 600000 ms." });
            int minStaleMins = (int)Math.Ceiling(cfg.ApProcessing.ServiceLayerTimeoutMs / 60000.0) + 5;
            if (cfg.ApProcessing.StalePostingRecoveryMinutes <= minStaleMins)
                issues.Add(new ValidationIssue { FieldId = "cfgStaleMins", Message = $"StalePostingRecoveryMinutes must be > ServiceLayerTimeoutMs in minutes + 5 ({minStaleMins} min)." });
            if (cfg.TaxillaProcessing.HttpTimeoutSeconds < 5 || cfg.TaxillaProcessing.HttpTimeoutSeconds > 1200)
                issues.Add(new ValidationIssue { FieldId = "cfgTaxillaTimeoutSec", Message = "Taxilla HTTP Timeout must be between 5 and 1200 seconds." });
            if (cfg.RetryRecovery.MaxAttempts < 0 || cfg.RetryRecovery.MaxAttempts > 10)
                issues.Add(new ValidationIssue { FieldId = "cfgMaxAttempts", Message = "Retry Max Attempts must be between 0 and 10." });
            if (cfg.RetryRecovery.RetryDelaySeconds < 1 || cfg.RetryRecovery.RetryDelaySeconds > 3600)
                issues.Add(new ValidationIssue { FieldId = "cfgRetryDelaySec", Message = "Retry Delay must be between 1 and 3600 seconds." });
            if (cfg.Logging.MaxFileSizeMB < 1 || cfg.Logging.MaxFileSizeMB > 500)
                issues.Add(new ValidationIssue { FieldId = "cfgLogMaxMb", Message = "Max Log File Size must be between 1 and 500 MB." });
            if (cfg.Logging.RetentionDays < 1 || cfg.Logging.RetentionDays > 365)
                issues.Add(new ValidationIssue { FieldId = "cfgLogRetentionDays", Message = "Log Retention must be between 1 and 365 days." });
            if (cfg.Performance.HanaCommandTimeoutSeconds < 10 || cfg.Performance.HanaCommandTimeoutSeconds > 1800)
                issues.Add(new ValidationIssue { FieldId = "cfgHanaCmdTimeout", Message = "HANA Command Timeout must be between 10 and 1800 seconds." });
            if (!IsValidHttpUrlOrEmpty(cfg.Database.ServiceLayerUrl))
                issues.Add(new ValidationIssue { FieldId = "cfgSlUrl", Message = "Service Layer URL must be a valid HTTP/HTTPS URL." });
            if (!IsValidHttpUrlOrEmpty(cfg.TaxillaProcessing.BaseUrl))
                issues.Add(new ValidationIssue { FieldId = "cfgTaxBaseUrl", Message = "Taxilla Base URL must be a valid HTTP/HTTPS URL." });
            if (!IsValidHttpUrlOrEmpty(cfg.TaxillaProcessing.TokenUrl))
                issues.Add(new ValidationIssue { FieldId = "cfgTaxTokenUrl", Message = "Taxilla Token URL must be a valid HTTP/HTTPS URL." });
            if (!IsValidHttpUrlOrEmpty(cfg.TaxillaProcessing.PostUrl))
                issues.Add(new ValidationIssue { FieldId = "cfgTaxPostUrl", Message = "Taxilla Post URL must be a valid HTTP/HTTPS URL." });
            if (!IsValidCron(cfg.Scheduling.ApCron))
                issues.Add(new ValidationIssue { FieldId = "cfgApCron", Message = "AP Cron expression must be a valid 5-field cron (e.g. */5 * * * *)." });
            if (!IsValidCron(cfg.Scheduling.ArCron))
                issues.Add(new ValidationIssue { FieldId = "cfgArCron", Message = "AR Cron expression must be a valid 5-field cron." });
            if (!IsValidCron(cfg.Scheduling.TaxillaCron))
                issues.Add(new ValidationIssue { FieldId = "cfgTaxillaCron", Message = "Taxilla Cron expression must be a valid 5-field cron." });

            return issues;
        }

        public static bool IsValidHttpUrlOrEmpty(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return true;
            return Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri u)
                && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);
        }

        public static bool IsValidCron(string cron)
        {
            return !string.IsNullOrWhiteSpace(cron) && CronFiveFieldRegex.IsMatch(cron.Trim());
        }

        public static string EncryptSecret(string plainText)
        {
            if (string.IsNullOrEmpty(plainText)) return string.Empty;
            byte[] key = DeriveMachineKeyBytes();
            using (var aes = Aes.Create())
            {
                aes.Key = key;
                aes.GenerateIV();
                using (var ms = new MemoryStream())
                {
                    ms.Write(aes.IV, 0, aes.IV.Length);
                    using (var cs = new CryptoStream(ms, aes.CreateEncryptor(), CryptoStreamMode.Write))
                    {
                        byte[] data = Encoding.UTF8.GetBytes(plainText);
                        cs.Write(data, 0, data.Length);
                        cs.FlushFinalBlock();
                    }
                    return "ENC:" + Convert.ToBase64String(ms.ToArray());
                }
            }
        }

        public static bool TryDecryptSecret(string encrypted, out string plainText, out bool decryptFailed)
        {
            plainText = string.Empty;
            decryptFailed = false;
            if (string.IsNullOrEmpty(encrypted)) return true;
            if (!encrypted.StartsWith("ENC:", StringComparison.Ordinal))
            {
                plainText = encrypted;
                return true;
            }
            try
            {
                byte[] all = Convert.FromBase64String(encrypted.Substring(4));
                byte[] key = DeriveMachineKeyBytes();
                using (var aes = Aes.Create())
                {
                    aes.Key = key;
                    byte[] iv = new byte[16];
                    Array.Copy(all, 0, iv, 0, 16);
                    aes.IV = iv;
                    using (var ms = new MemoryStream())
                    using (var cs = new CryptoStream(ms, aes.CreateDecryptor(), CryptoStreamMode.Write))
                    {
                        cs.Write(all, 16, all.Length - 16);
                        cs.FlushFinalBlock();
                        plainText = Encoding.UTF8.GetString(ms.ToArray());
                        return true;
                    }
                }
            }
            catch
            {
                decryptFailed = true;
                plainText = string.Empty;
                return false;
            }
        }

        public static string DecryptSecret(string encrypted)
        {
            TryDecryptSecret(encrypted, out string plain, out _);
            return plain;
        }

        public static string MaskSecret(string secret)
        {
            return string.IsNullOrWhiteSpace(secret) ? string.Empty : "********";
        }

        public static void TryPersistDbLog(string level, string area, string runId, string tenantId, string companyDb, string step, string message)
        {
            TryPersistDbLogBatch(new[] { (level, area, runId, tenantId, companyDb, step, message) });
        }

        public static void TryPersistDbLogBatch(
            IReadOnlyList<(string Level, string Area, string RunId, string TenantId, string CompanyDb, string Step, string Message)> batch,
            Func<IDbConnection> connFactory = null)
        {
            if (batch == null || batch.Count == 0 || _isWritingDbLog) return;
            if (connFactory == null && _cachedState == null) return;
            _isWritingDbLog = true;
            try
            {
                string envKey = "TEST";
                string cs = null;
                if (connFactory == null)
                {
                    var cfg = GetActiveConfig();
                    if (cfg == null || cfg.Logging == null || !cfg.Logging.DatabaseLoggingEnabled) return;
                    cs = ConfigurationManager.ConnectionStrings["DBEntities"]?.ConnectionString;
                    if (string.IsNullOrWhiteSpace(cs)) return;
                    envKey = cfg.EnvKey ?? "TEST";
                }

                DateTime nowUtc = DateTime.UtcNow;
                try
                {
                    using (var conn = connFactory != null ? connFactory() : new SqlConnection(cs))
                    {
                        conn.Open();
                        if (conn is SqlConnection sqlConn) EnsureSqlSchema(sqlConn);
                        using (var tx = conn.BeginTransaction())
                        using (var cmd = conn.CreateCommand())
                        {
                            cmd.Transaction = tx;
                            cmd.CommandTimeout = 5;
                            cmd.CommandText =
                                "INSERT INTO [dbo].[BgExecutionLog] ([Environment],[ExecId],[Level],[Area],[TenantId],[CompanyDb],[Step],[Message],[CreatedAtUtc]) " +
                                "VALUES (@Env,@ExecId,@Lvl,@Area,@Tenant,@Db,@Step,@Msg,@Ts)";
                            AddDbLogBatchParams(cmd, out var pEnv, out var pExec, out var pLvl, out var pArea, out var pTen, out var pDb, out var pStep, out var pMsg, out var pTs);

                            foreach (var e in batch)
                            {
                                SetDbLogParams(envKey, nowUtc, e, pEnv, pExec, pLvl, pArea, pTen, pDb, pStep, pMsg, pTs);
                                cmd.ExecuteNonQuery();
                            }
                            tx?.Commit();
                        }
                    }
                    DbLogSuccessCount += batch.Count;
                    LastDbLogWriteUtc = DateTime.UtcNow;
                }
                catch (Exception batchEx)
                {
                    LastDbLogError = batchEx.Message;
                    // Fallback: insert rows one by one so error logs are not lost when a batch fails.
                    foreach (var e in batch)
                    {
                        try
                        {
                            using (var connOne = connFactory != null ? connFactory() : new SqlConnection(cs))
                            {
                                connOne.Open();
                                if (connOne is SqlConnection sqlConnOne) EnsureSqlSchema(sqlConnOne);
                                using (var cmdOne = connOne.CreateCommand())
                                {
                                    cmdOne.CommandTimeout = 3;
                                    cmdOne.CommandText =
                                        "INSERT INTO [dbo].[BgExecutionLog] ([Environment],[ExecId],[Level],[Area],[TenantId],[CompanyDb],[Step],[Message],[CreatedAtUtc]) " +
                                        "VALUES (@Env,@ExecId,@Lvl,@Area,@Tenant,@Db,@Step,@Msg,@Ts)";
                                    AddDbLogBatchParams(cmdOne, out var pEnv, out var pExec, out var pLvl, out var pArea, out var pTen, out var pDb, out var pStep, out var pMsg, out var pTs);
                                    SetDbLogParams(envKey, nowUtc, e, pEnv, pExec, pLvl, pArea, pTen, pDb, pStep, pMsg, pTs);
                                    cmdOne.ExecuteNonQuery();
                                }
                            }
                            DbLogSuccessCount++;
                            LastDbLogWriteUtc = DateTime.UtcNow;
                        }
                        catch (Exception rowEx)
                        {
                            DbLogFailureCount++;
                            LastDbLogError = rowEx.Message;
                        }
                    }
                }
            }
            finally
            {
                _isWritingDbLog = false;
            }
        }

        private static void AddDbLogBatchParams(
            IDbCommand cmd,
            out IDbDataParameter pEnv, out IDbDataParameter pExec, out IDbDataParameter pLvl,
            out IDbDataParameter pArea, out IDbDataParameter pTen, out IDbDataParameter pDb,
            out IDbDataParameter pStep, out IDbDataParameter pMsg, out IDbDataParameter pTs)
        {
            pEnv = AddTypedParam(cmd, "@Env", DbType.String, 32);
            pExec = AddTypedParam(cmd, "@ExecId", DbType.String, 64);
            pLvl = AddTypedParam(cmd, "@Lvl", DbType.String, 16);
            pArea = AddTypedParam(cmd, "@Area", DbType.String, 64);
            pTen = AddTypedParam(cmd, "@Tenant", DbType.String, 64);
            pDb = AddTypedParam(cmd, "@Db", DbType.String, 128);
            pStep = AddTypedParam(cmd, "@Step", DbType.String, 64);
            pMsg = AddTypedParam(cmd, "@Msg", DbType.String, 4000);
            pTs = AddTypedParam(cmd, "@Ts", DbType.DateTime2, 0);
        }

        private static IDbDataParameter AddTypedParam(IDbCommand cmd, string name, DbType type, int size)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            p.DbType = type;
            if (size > 0) p.Size = size;
            cmd.Parameters.Add(p);
            return p;
        }

        private static void SetDbLogParams(
            string envKey, DateTime nowUtc,
            (string Level, string Area, string RunId, string TenantId, string CompanyDb, string Step, string Message) e,
            IDbDataParameter pEnv, IDbDataParameter pExec, IDbDataParameter pLvl,
            IDbDataParameter pArea, IDbDataParameter pTen, IDbDataParameter pDb,
            IDbDataParameter pStep, IDbDataParameter pMsg, IDbDataParameter pTs)
        {
            pEnv.Value = envKey;
            pExec.Value = Truncate(e.RunId, 64);
            pLvl.Value = Truncate(e.Level, 16);
            pArea.Value = Truncate(e.Area, 64);
            pTen.Value = Truncate(e.TenantId, 64);
            pDb.Value = Truncate(e.CompanyDb, 128);
            pStep.Value = Truncate(e.Step, 64);
            pMsg.Value = Truncate(TenXLogger.Redact(e.Message), 4000);
            pTs.Value = nowUtc;
        }

        public static void ResetForTesting()
        {
            lock (SyncLock)
            {
                _cachedState = null;
                _schemaEnsured = false;
                LastStoreReadFailed = false;
                LastStoreReadError = null;
                _loggedConfigLoadedOnce = 0;
                _loadMeta.Clear();
                _sessionLastTestResults.Clear();
            }
        }

        public static Dictionary<string, EnvLoadMetadata> GetLoadMetadataSnapshot()
        {
            lock (SyncLock)
            {
                EnsureLoaded();
                var res = new Dictionary<string, EnvLoadMetadata>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in _loadMeta)
                    res[kv.Key] = kv.Value;
                return res;
            }
        }

        private static bool TryLoadFromMirror(out CentralConfigState mirrorState)
        {
            mirrorState = null;
            if (!File.Exists(LocalMirrorPath)) return false;
            try
            {
                string json = File.ReadAllText(LocalMirrorPath, Encoding.UTF8);
                var loaded = JsonConvert.DeserializeObject<CentralConfigState>(json);
                if (loaded != null && loaded.Test != null && loaded.Live != null)
                {
                    loaded.Test.EnvKey = "TEST";
                    loaded.Live.EnvKey = "LIVE";
                    mirrorState = loaded;
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static void WriteMirrorOnly(CentralConfigState st, out bool mirrorOk)
        {
            mirrorOk = false;
            try
            {
                string dir = Path.GetDirectoryName(LocalMirrorPath);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(LocalMirrorPath, JsonConvert.SerializeObject(st, Formatting.Indented), Encoding.UTF8);
                mirrorOk = true;
            }
            catch { }
        }

        private static void UpdateLoadMetadataAfterSave(string envKey, EnvironmentConfigDto dto, string primarySource)
        {
            var meta = BuildEnvLoadMetadata(envKey, dto, dto, primarySource, false, string.Empty, false);
            _loadMeta[envKey] = meta;
        }

        private static bool IsTestDataMirror(EnvironmentConfigDto mirrorDto)
        {
            if (mirrorDto?.Database == null) return false;
            string host = mirrorDto.Database.SqlServerHost ?? string.Empty;
            string db = mirrorDto.Database.SqlServerDatabase ?? string.Empty;
            return host.IndexOf("10.0.0.1", StringComparison.OrdinalIgnoreCase) >= 0
                || string.Equals(db, "HfDb", StringComparison.OrdinalIgnoreCase);
        }

        private static EnvLoadMetadata BuildEnvLoadMetadata(
            string envKey,
            EnvironmentConfigDto resolved,
            EnvironmentConfigDto mirrorDto,
            string primarySource,
            bool sourcesDisagree,
            string disagreeReason,
            bool mirrorMissing = false)
        {
            var db = resolved?.Database ?? new DatabaseConnectionSettings();
            var fields = new List<FieldLoadInfo>();

            bool sqlDecryptFail = false;
            string sqlRaw = string.Empty;
            if (!string.IsNullOrWhiteSpace(db.SqlConnectionStringEncrypted))
                TryDecryptSecret(db.SqlConnectionStringEncrypted, out sqlRaw, out sqlDecryptFail);

            fields.Add(new FieldLoadInfo
            {
                Field = "SqlConnectionString",
                Source = !string.IsNullOrWhiteSpace(sqlRaw) || sqlDecryptFail ? primarySource : (!string.IsNullOrWhiteSpace(db.SqlServerHost) ? primarySource : "None"),
                Status = sqlDecryptFail ? "DECRYPT_FAILED" : (!string.IsNullOrWhiteSpace(sqlRaw) ? "OK" : "EMPTY")
            });

            TenantContext tcMatch = null;
            try
            {
                tcMatch = TenantRegistry.LoadAllTenants()?.FirstOrDefault(t => string.Equals(t.Id, envKey, StringComparison.OrdinalIgnoreCase) && t.Enabled);
            }
            catch { }

            fields.Add(new FieldLoadInfo
            {
                Field = "HanaConnectionString",
                Source = tcMatch != null && !string.IsNullOrWhiteSpace(tcMatch.HanaConnection) ? "tenants.config" : (!string.IsNullOrWhiteSpace(db.HanaConnectionString) ? primarySource : "None"),
                Status = (tcMatch != null && !string.IsNullOrWhiteSpace(tcMatch.HanaConnection)) || !string.IsNullOrWhiteSpace(db.HanaConnectionString) ? "OK" : "EMPTY"
            });

            fields.Add(new FieldLoadInfo
            {
                Field = "ServiceLayerUrl",
                Source = tcMatch != null && !string.IsNullOrWhiteSpace(tcMatch.ServiceLayerUrl) ? "tenants.config" : (!string.IsNullOrWhiteSpace(db.ServiceLayerUrl) ? primarySource : "None"),
                Status = (tcMatch != null && !string.IsNullOrWhiteSpace(tcMatch.ServiceLayerUrl)) || !string.IsNullOrWhiteSpace(db.ServiceLayerUrl) ? "OK" : "EMPTY"
            });

            fields.Add(new FieldLoadInfo
            {
                Field = "ServiceLayerCompanyDb",
                Source = tcMatch != null && !string.IsNullOrWhiteSpace(tcMatch.CompanyDb) ? "tenants.config" : (!string.IsNullOrWhiteSpace(db.ServiceLayerCompanyDb) ? primarySource : "None"),
                Status = (tcMatch != null && !string.IsNullOrWhiteSpace(tcMatch.CompanyDb)) || !string.IsNullOrWhiteSpace(db.ServiceLayerCompanyDb) ? "OK" : "EMPTY"
            });

            fields.Add(new FieldLoadInfo
            {
                Field = "ServiceLayerUser",
                Source = tcMatch != null && !string.IsNullOrWhiteSpace(tcMatch.SapUser) ? "tenants.config" : (!string.IsNullOrWhiteSpace(db.ServiceLayerUser) ? primarySource : "None"),
                Status = (tcMatch != null && !string.IsNullOrWhiteSpace(tcMatch.SapUser)) || !string.IsNullOrWhiteSpace(db.ServiceLayerUser) ? "OK" : "EMPTY"
            });

            bool sapDecryptFail = false;
            string sapRaw = string.Empty;
            if (!string.IsNullOrWhiteSpace(db.SapPasswordEncrypted))
                TryDecryptSecret(db.SapPasswordEncrypted, out sapRaw, out sapDecryptFail);

            bool hasTenantPwd = tcMatch != null && !string.IsNullOrWhiteSpace(tcMatch.SapPassword);
            fields.Add(new FieldLoadInfo
            {
                Field = "SapPassword",
                Source = hasTenantPwd ? "tenants.config" : (!string.IsNullOrWhiteSpace(sapRaw) || sapDecryptFail ? primarySource : "None"),
                Status = hasTenantPwd ? "OK" : (sapDecryptFail ? "DECRYPT_FAILED" : (!string.IsNullOrWhiteSpace(sapRaw) ? "OK" : "EMPTY"))
            });

            return new EnvLoadMetadata
            {
                EnvKey = envKey,
                Source = primarySource,
                Version = resolved?.ConfigVersion ?? 1,
                UpdatedAtUtc = resolved?.UpdatedAtUtc,
                UpdatedBy = resolved?.UpdatedBy ?? string.Empty,
                SourcesDisagree = sourcesDisagree,
                DisagreeReason = disagreeReason ?? string.Empty,
                MirrorMissing = mirrorMissing,
                MirrorHasTestData = !mirrorMissing && IsTestDataMirror(mirrorDto),
                MirrorHost = mirrorDto?.Database?.SqlServerHost ?? string.Empty,
                MirrorDatabase = mirrorDto?.Database?.SqlServerDatabase ?? string.Empty,
                MirrorVersion = mirrorDto?.ConfigVersion ?? 0,
                Fields = fields
            };
        }

        private static CentralConfigState EnsureLoaded()
        {
            if (_cachedState != null) return _cachedState;

            bool hasMirror = TryLoadFromMirror(out var mirrorState);

            if (TryLoadFromSqlServer(out var sqlState))
            {
                var testDisagree = CheckDisagree(sqlState.Test, hasMirror ? mirrorState.Test : null, out string testReason);
                var liveDisagree = CheckDisagree(sqlState.Live, hasMirror ? mirrorState.Live : null, out string liveReason);

                BackfillMissingFromTenantsAndWebConfig(sqlState);

                // Refresh local mirror when SQL store is loaded (SQL Store > Local Mirror)
                bool wroteMirror = false;
                if (!hasMirror ||
                    (sqlState.Test?.ConfigVersion ?? 0) >= (mirrorState?.Test?.ConfigVersion ?? 0) ||
                    (sqlState.Live?.ConfigVersion ?? 0) >= (mirrorState?.Live?.ConfigVersion ?? 0))
                {
                    WriteMirrorOnly(sqlState, out wroteMirror);
                }

                bool mirrorMissingNow = !hasMirror && !wroteMirror;
                _loadMeta["TEST"] = BuildEnvLoadMetadata("TEST", sqlState.Test, hasMirror ? mirrorState.Test : null, "store", testDisagree, testReason, mirrorMissingNow);
                _loadMeta["LIVE"] = BuildEnvLoadMetadata("LIVE", sqlState.Live, hasMirror ? mirrorState.Live : null, "store", liveDisagree, liveReason, mirrorMissingNow);
                LogFieldLoads("TEST", _loadMeta["TEST"]);
                LogFieldLoads("LIVE", _loadMeta["LIVE"]);

                _cachedState = sqlState;
                LogConfigLoadedOnce(_cachedState);
                return _cachedState;
            }

            if (hasMirror)
            {
                var mirrorSnapshotTest = CloneDto(mirrorState.Test);
                var mirrorSnapshotLive = CloneDto(mirrorState.Live);
                BackfillMissingFromTenantsAndWebConfig(mirrorState);
                _loadMeta["TEST"] = BuildEnvLoadMetadata("TEST", mirrorState.Test, mirrorSnapshotTest, "mirror", false, string.Empty, false);
                _loadMeta["LIVE"] = BuildEnvLoadMetadata("LIVE", mirrorState.Live, mirrorSnapshotLive, "mirror", false, string.Empty, false);
                LogFieldLoads("TEST", _loadMeta["TEST"]);
                LogFieldLoads("LIVE", _loadMeta["LIVE"]);

                _cachedState = mirrorState;
                LogConfigLoadedOnce(_cachedState);
                return _cachedState;
            }

            _cachedState = SeedInitialStateFromAppConfig();
            if (!LastStoreReadFailed)
            {
                PersistStateWithStatus(_cachedState, out _, out _, out _, out _);
            }
            _loadMeta["TEST"] = BuildEnvLoadMetadata("TEST", _cachedState.Test, null, "defaults", false, string.Empty, true);
            _loadMeta["LIVE"] = BuildEnvLoadMetadata("LIVE", _cachedState.Live, null, "defaults", false, string.Empty, true);
            LogFieldLoads("TEST", _loadMeta["TEST"]);
            LogFieldLoads("LIVE", _loadMeta["LIVE"]);
            LogConfigLoadedOnce(_cachedState);
            return _cachedState;
        }

        private static bool CheckDisagree(EnvironmentConfigDto sqlDto, EnvironmentConfigDto mirrorDto, out string reason)
        {
            reason = string.Empty;
            if (sqlDto == null || mirrorDto == null) return false;
            var diffs = new List<string>();
            if (sqlDto.ConfigVersion != mirrorDto.ConfigVersion)
                diffs.Add($"Version (SQL v{sqlDto.ConfigVersion} vs Mirror v{mirrorDto.ConfigVersion})");
            if (!string.Equals(sqlDto.Database?.SqlServerHost ?? "", mirrorDto.Database?.SqlServerHost ?? "", StringComparison.OrdinalIgnoreCase))
                diffs.Add("SqlServerHost");
            if (!string.Equals(sqlDto.Database?.SqlServerDatabase ?? "", mirrorDto.Database?.SqlServerDatabase ?? "", StringComparison.OrdinalIgnoreCase))
                diffs.Add("SqlServerDatabase");
            if (!string.Equals(sqlDto.Database?.ServiceLayerUrl ?? "", mirrorDto.Database?.ServiceLayerUrl ?? "", StringComparison.OrdinalIgnoreCase))
                diffs.Add("ServiceLayerUrl");
            if (!string.Equals(sqlDto.Database?.ServiceLayerCompanyDb ?? "", mirrorDto.Database?.ServiceLayerCompanyDb ?? "", StringComparison.OrdinalIgnoreCase))
                diffs.Add("ServiceLayerCompanyDb");
            if (diffs.Count == 0) return false;
            reason = "SQL Store and Local Mirror differ on: " + string.Join(", ", diffs);
            return true;
        }

        private static void LogFieldLoads(string envKey, EnvLoadMetadata meta)
        {
            if (meta?.Fields == null) return;
            foreach (var f in meta.Fields)
            {
                TenXLogger.Info("CentralConfig", "-", "-", envKey, "CONFIG_LOAD",
                    $"CONFIG_LOAD env={envKey} field={f.Field} source={f.Source} status={f.Status}");
            }
        }

        private static void LogConfigLoadedOnce(CentralConfigState st)
        {
            if (st == null || Interlocked.Exchange(ref _loggedConfigLoadedOnce, 1) != 0) return;
            TenXLogger.Info("CentralConfig", "-", "-", st.ActiveEnvironment ?? "TEST", "CONFIG_LOADED",
                $"active={st.ActiveEnvironment}|testV={st.Test?.ConfigVersion ?? 0}|liveV={st.Live?.ConfigVersion ?? 0}|storeReadFailed={LastStoreReadFailed}");
        }

        private static void BackfillMissingFromTenantsAndWebConfig(CentralConfigState st)
        {
            if (st == null) return;
            BackfillEnv(st.Test, "TEST");
            BackfillEnv(st.Live, "LIVE");
        }

        private static void BackfillEnv(EnvironmentConfigDto dto, string envKey)
        {
            if (dto == null) return;
            if (dto.Database == null) dto.Database = new DatabaseConnectionSettings();
            try
            {
                var tenants = TenantRegistry.LoadAllTenants();
                var matched = tenants?.FirstOrDefault(t => string.Equals(t.Id, envKey, StringComparison.OrdinalIgnoreCase))
                           ?? tenants?.FirstOrDefault();
                if (matched != null)
                {
                    if (string.IsNullOrWhiteSpace(dto.Database.HanaConnectionString) && !string.IsNullOrWhiteSpace(matched.HanaConnection))
                    {
                        dto.Database.HanaConnectionString = matched.HanaConnection;
                        dto.Database.HanaConnectionMasked = MaskHanaConnectionString(matched.HanaConnection);
                    }
                    if (string.IsNullOrWhiteSpace(dto.Database.ServiceLayerUrl) && !string.IsNullOrWhiteSpace(matched.ServiceLayerUrl))
                        dto.Database.ServiceLayerUrl = matched.ServiceLayerUrl;
                    if (string.IsNullOrWhiteSpace(dto.Database.ServiceLayerCompanyDb) && !string.IsNullOrWhiteSpace(matched.CompanyDb))
                        dto.Database.ServiceLayerCompanyDb = matched.CompanyDb;
                    if (string.IsNullOrWhiteSpace(dto.Database.ServiceLayerUser) && !string.IsNullOrWhiteSpace(matched.SapUser))
                        dto.Database.ServiceLayerUser = matched.SapUser;
                    if (string.IsNullOrWhiteSpace(dto.Database.SapPasswordEncrypted) && !string.IsNullOrWhiteSpace(matched.SapPassword))
                    {
                        dto.Database.SapPasswordEncrypted = EncryptSecret(matched.SapPassword);
                        dto.Database.SapPasswordMasked = MaskSecret(matched.SapPassword);
                    }
                }
            }
            catch { }

            if (string.IsNullOrWhiteSpace(dto.Database.ServiceLayerUrl))
                dto.Database.ServiceLayerUrl = ConfigurationManager.AppSettings["ServiceLayerBaseUrl"] ?? ConfigurationManager.AppSettings["ServiceLayerUrl"] ?? string.Empty;
            if (string.IsNullOrWhiteSpace(dto.Database.ServiceLayerCompanyDb))
                dto.Database.ServiceLayerCompanyDb = ConfigurationManager.AppSettings["ServiceLayerCompanyDB"] ?? ConfigurationManager.AppSettings["companyDB"] ?? string.Empty;
            if (string.IsNullOrWhiteSpace(dto.Database.ServiceLayerUser))
                dto.Database.ServiceLayerUser = ConfigurationManager.AppSettings["ServiceLayerUser"] ?? ConfigurationManager.AppSettings["ServiceLayerUserName"] ?? string.Empty;
            if (string.IsNullOrWhiteSpace(dto.Database.SapPasswordEncrypted))
            {
                string webPwd = ConfigurationManager.AppSettings["ServiceLayerPassword"];
                if (!string.IsNullOrWhiteSpace(webPwd))
                {
                    dto.Database.SapPasswordEncrypted = EncryptSecret(webPwd);
                    dto.Database.SapPasswordMasked = MaskSecret(webPwd);
                }
            }
            if (string.IsNullOrWhiteSpace(dto.Database.SqlConnectionStringEncrypted) && string.IsNullOrWhiteSpace(dto.Database.SqlServerHost))
            {
                string dbCs = ConfigurationManager.ConnectionStrings["DBEntities"]?.ConnectionString;
                if (!string.IsNullOrWhiteSpace(dbCs))
                {
                    try { PopulateSqlFieldsFromConnectionString(dto.Database, dbCs); } catch { }
                }
            }
        }

        private static CentralConfigState SeedInitialStateFromAppConfig()
        {
            var test = BuildSeedEnvironment("TEST", isActive: true);
            var live = BuildSeedEnvironment("LIVE", isActive: false);
            return new CentralConfigState
            {
                ActiveEnvironment = "TEST",
                Test = test,
                Live = live,
                History = new List<ConfigChangeHistoryEntry>
                {
                    new ConfigChangeHistoryEntry
                    {
                        HistoryId = 1,
                        Environment = "TEST",
                        Process = "System",
                        SettingName = "InitialSeed",
                        OldValueMasked = "-",
                        NewValueMasked = "Seeded from Web.config + tenants.config",
                        ChangedBy = "SystemStartup",
                        ChangedAtUtc = DateTime.UtcNow,
                        ChangeReason = "Initial central configuration initialization",
                        ConfigVersion = 1,
                        ApplicationStatus = "APPLIED",
                        AppliedAtUtc = DateTime.UtcNow,
                        RestartRequired = false
                    }
                }
            };
        }

        private static EnvironmentConfigDto BuildSeedEnvironment(string envKey, bool isActive)
        {
            int workers = 4;
            int.TryParse(ConfigurationManager.AppSettings["HangfireWorkerCount"], out workers);
            if (workers < 1) workers = 4;

            var dto = new EnvironmentConfigDto
            {
                EnvKey = envKey,
                IsActive = isActive,
                ConfigVersion = 1,
                AppliedVersion = 1,
                RestartRequired = false,
                UpdatedBy = "SystemSeed",
                UpdatedAtUtc = DateTime.UtcNow,
                Workers = new WorkerSettings { ConfiguredWorkerCount = workers, QueueAssignment = "default" },
                Queues = new List<QueueSettings>
                {
                    new QueueSettings { QueueName = "default", AssignedProcess = "AP Invoice Sync / AR Sync / Taxilla", Priority = 1, Enabled = true }
                },
                ApProcessing = new ApProcessingSettings
                {
                    Enabled = true,
                    Queue = "default",
                    BatchSize = 50,
                    MaxParallelPostingWorkers = 16,
                    LoginStaggerMs = 400,
                    StalePostingRecoveryMinutes = 30,
                    ServiceLayerTimeoutMs = 240000
                },
                TaxillaProcessing = new TaxillaProcessingSettings
                {
                    Enabled = false,
                    Queue = "default",
                    BaseUrl = ConfigurationManager.AppSettings["TaxillaBaseUrl"] ?? string.Empty,
                    TokenUrl = ConfigurationManager.AppSettings["TaxillaTokenUrl"] ?? string.Empty,
                    PostUrl = ConfigurationManager.AppSettings["TaxillaPostUrl"] ?? string.Empty,
                    ClientId = ConfigurationManager.AppSettings["TaxillaClientId"] ?? string.Empty,
                    ClientSecretEncrypted = EncryptSecret(ConfigurationManager.AppSettings["TaxillaClientSecret"] ?? string.Empty),
                    ClientSecretMasked = MaskSecret(ConfigurationManager.AppSettings["TaxillaClientSecret"]),
                    HttpTimeoutSeconds = 100,
                    ReadWriteTimeoutSeconds = 300,
                    AllowAnyServerCertificate = true
                },
                Scheduling = new ScheduleSettings
                {
                    ApScheduleEnabled = true,
                    ApCron = ConfigurationManager.AppSettings["APInvoiceSyncSchedule"] ?? "*/10 * * * *",
                    ArScheduleEnabled = string.Equals(ConfigurationManager.AppSettings["TaxillaArSyncEnabled"], "true", StringComparison.OrdinalIgnoreCase),
                    ArCron = ConfigurationManager.AppSettings["ARInvoiceSyncSchedule"] ?? "5-59/10 * * * *",
                    TaxillaScheduleEnabled = false,
                    TaxillaCron = "*/15 * * * *"
                },
                Logging = new LoggingSettings
                {
                    LogRoot = ConfigurationManager.AppSettings["TenXLogRoot"] ?? @"C:\10XLogs",
                    LogLevel = "INFO",
                    MaxFileSizeMB = 20,
                    RetentionDays = 30,
                    DatabaseLoggingEnabled = true,
                    MaskSecrets = true
                }
            };

            string dbCs = ConfigurationManager.ConnectionStrings["DBEntities"]?.ConnectionString;
            if (!string.IsNullOrWhiteSpace(dbCs))
            {
                try
                {
                    var sb = new SqlConnectionStringBuilder(dbCs);
                    dto.Database.SqlServerHost = sb.DataSource;
                    dto.Database.SqlServerDatabase = sb.InitialCatalog;
                    dto.Database.SqlServerUser = sb.UserID;
                    dto.Database.SqlServerPasswordEncrypted = EncryptSecret(sb.Password);
                    dto.Database.SqlServerPasswordMasked = MaskSecret(sb.Password);
                    dto.Database.Encrypt = sb.Encrypt;
                    dto.Database.TrustServerCertificate = sb.TrustServerCertificate;
                }
                catch { }
            }

            try
            {
                var tenants = TenantRegistry.LoadAllTenants();
                var matched = tenants?.FirstOrDefault(t => string.Equals(t.Id, envKey, StringComparison.OrdinalIgnoreCase))
                           ?? tenants?.FirstOrDefault();
                if (matched != null)
                {
                    dto.Database.HanaConnectionString = matched.HanaConnection ?? string.Empty;
                    dto.Database.HanaConnectionMasked = HanaConnectionFactory.Mask(dto.Database.HanaConnectionString);
                    dto.Database.ServiceLayerUrl = matched.ServiceLayerUrl ?? string.Empty;
                    dto.Database.ServiceLayerCompanyDb = matched.CompanyDb ?? string.Empty;
                    dto.Database.ServiceLayerUser = matched.SapUser ?? string.Empty;
                    dto.Database.SapPasswordEncrypted = EncryptSecret(matched.SapPassword ?? string.Empty);
                    dto.Database.SapPasswordMasked = MaskSecret(matched.SapPassword);
                    dto.ApProcessing.BatchSize = matched.BatchSize > 0 ? matched.BatchSize : 50;
                }
            }
            catch { }

            return dto;
        }

        public static (bool Ok, string Message, EnvironmentConfigDto Updated) ClearSavedTenantValues(string envKey, string user)
        {
            string key = NormalizeEnvKey(envKey);
            if (LastStoreReadFailed)
            {
                return (false, $"Cannot clear while SQL Server configuration store cannot be read: {LastStoreReadError}", null);
            }

            lock (SyncLock)
            {
                var st = EnsureLoaded();
                var target = key == "LIVE" ? st.Live : st.Test;
                if (target?.Database == null) return (false, "Environment not found.", null);

                target.Database.HanaConnectionString = string.Empty;
                target.Database.HanaConnectionMasked = string.Empty;
                target.Database.ServiceLayerUrl = string.Empty;
                target.Database.ServiceLayerCompanyDb = string.Empty;
                target.Database.ServiceLayerUser = string.Empty;
                target.Database.SapPasswordEncrypted = string.Empty;
                target.Database.SapPasswordMasked = string.Empty;
                target.ConfigVersion += 1;
                target.UpdatedBy = SafeUser(user);
                target.UpdatedAtUtc = DateTime.UtcNow;

                RecordHistory(st, key, "System", "ClearSavedTenantValues", "5 stored fields", "(cleared)", target.UpdatedBy, "Cleared saved tenant HANA/SL fields so tenants.config is sole source", target.ConfigVersion, "APPLIED", false, string.Empty);
                PersistStateWithStatus(st, out bool sqlAttempted, out bool sqlOk, out _, out string sqlErr);
                if (sqlAttempted && !sqlOk)
                {
                    return (false, $"SQL Server configuration store write failed: {sqlErr}", null);
                }
                _cachedState = st;
                BackgroundApPostingService.InvalidateCachedConfigs();
                return (true, $"Cleared saved HANA/SL values for {key} (v{target.ConfigVersion}); tenants.config values are used.", MaskForUi(target));
            }
        }

        public static IReadOnlyList<TenantContext> GetActiveEnvironmentAsTenantList()
        {
            // Single source of truth: enabled tenants in tenants.config matching active environment
            try
            {
                var resolved = BackgroundApPostingService.ResolvePostingTenantsForActiveEnvironment();
                if (resolved != null && resolved.Count > 0)
                    return resolved;
            }
            catch { }

            var cfg = GetActiveConfig();
            if (cfg?.Database == null || !cfg.Database.Enabled) return Array.Empty<TenantContext>();
            try
            {
                var all = TenantRegistry.LoadAllTenants();
                var tcMatch = all?.FirstOrDefault(t => t != null && t.Enabled && string.Equals(t.Id, cfg.EnvKey, StringComparison.OrdinalIgnoreCase));
                if (tcMatch != null) return new[] { tcMatch };
                if (all != null && all.Any(t => t != null && string.Equals(t.Id, cfg.EnvKey, StringComparison.OrdinalIgnoreCase) && !t.Enabled))
                    return Array.Empty<TenantContext>();
            }
            catch { }

            return Array.Empty<TenantContext>();
        }

        private static readonly Regex HanaPwdRegex = new Regex(@"(?i)(^|;\s*)(PWD|Password)\s*=\s*([^;]*)", RegexOptions.Compiled);
        private static readonly Regex SqlPwdRegex = new Regex(@"(?i)(^|;\s*)(Password|PWD)\s*=\s*([^;]*)", RegexOptions.Compiled);
        private const string ConnMaskToken = "•••••••";

        public static string MaskSqlConnectionString(string cs)
        {
            if (string.IsNullOrWhiteSpace(cs)) return string.Empty;
            try
            {
                var sb = new SqlConnectionStringBuilder(cs);
                if (!string.IsNullOrEmpty(sb.Password))
                    sb.Password = ConnMaskToken;
                return sb.ConnectionString;
            }
            catch
            {
                return SqlPwdRegex.Replace(cs, "$1$2=" + ConnMaskToken);
            }
        }

        public static string MaskHanaConnectionString(string cs)
        {
            if (string.IsNullOrWhiteSpace(cs)) return string.Empty;
            return HanaPwdRegex.Replace(cs, m =>
            {
                string val = m.Groups[3].Value;
                if (string.IsNullOrEmpty(val)) return m.Value;
                return m.Groups[1].Value + m.Groups[2].Value + "=" + ConnMaskToken;
            });
        }

        private static bool IsMaskedPasswordToken(string val)
        {
            if (string.IsNullOrEmpty(val)) return false;
            return val == ConnMaskToken || val == "********" || val == "*****" || val == "[REDACTED]";
        }

        private static string BuildRawSqlConnectionStringFromFields(DatabaseConnectionSettings db)
        {
            if (db == null || string.IsNullOrWhiteSpace(db.SqlServerHost) || string.IsNullOrWhiteSpace(db.SqlServerDatabase))
                return string.Empty;

            string dataSource = db.SqlServerPort > 0 && db.SqlServerPort != 1433 && !db.SqlServerHost.Contains(",")
                ? $"{db.SqlServerHost},{db.SqlServerPort}"
                : db.SqlServerHost;

            var sb = new SqlConnectionStringBuilder
            {
                DataSource = dataSource,
                InitialCatalog = db.SqlServerDatabase,
                ConnectTimeout = Math.Max(1, db.ConnectionTimeoutSeconds > 0 ? db.ConnectionTimeoutSeconds : 30),
                Pooling = db.Pooling,
                MinPoolSize = Math.Max(0, db.MinPoolSize),
                MaxPoolSize = Math.Max(1, db.MaxPoolSize > 0 ? db.MaxPoolSize : 100),
                Encrypt = db.Encrypt,
                TrustServerCertificate = db.TrustServerCertificate,
                MultipleActiveResultSets = true
            };

            string pwd = DecryptSecret(db.SqlServerPasswordEncrypted);
            if (!string.IsNullOrWhiteSpace(db.SqlServerUser))
            {
                sb.UserID = db.SqlServerUser;
                sb.Password = pwd ?? string.Empty;
                sb.IntegratedSecurity = false;
            }
            else
            {
                sb.IntegratedSecurity = true;
            }
            return sb.ConnectionString;
        }

        private static void PopulateSqlFieldsFromConnectionString(DatabaseConnectionSettings db, string rawSqlCs)
        {
            var sb = new SqlConnectionStringBuilder(rawSqlCs);
            string ds = sb.DataSource ?? string.Empty;
            int port = 1433;
            string host = ds;
            int commaIdx = ds.LastIndexOf(',');
            if (commaIdx > 0 && int.TryParse(ds.Substring(commaIdx + 1).Trim(), out int parsedPort) && parsedPort > 0)
            {
                host = ds.Substring(0, commaIdx).Trim();
                port = parsedPort;
            }

            db.SqlServerHost = host;
            db.SqlServerPort = port;
            db.SqlServerDatabase = sb.InitialCatalog ?? string.Empty;
            db.SqlServerUser = sb.UserID ?? string.Empty;
            db.Encrypt = sb.Encrypt;
            db.TrustServerCertificate = sb.TrustServerCertificate;
            db.Pooling = sb.Pooling;
            db.MinPoolSize = sb.MinPoolSize;
            db.MaxPoolSize = sb.MaxPoolSize;
            if (sb.ConnectTimeout > 0) db.ConnectionTimeoutSeconds = sb.ConnectTimeout;

            db.SqlServerPasswordEncrypted = !string.IsNullOrEmpty(sb.Password) ? EncryptSecret(sb.Password) : string.Empty;
            db.SqlServerPasswordMasked = MaskSecret(db.SqlServerPasswordEncrypted);
            db.SqlConnectionStringEncrypted = EncryptSecret(sb.ConnectionString);
            db.SqlConnectionStringMasked = MaskSqlConnectionString(sb.ConnectionString);
        }

        private static void PreserveOrEncryptSecrets(EnvironmentConfigDto existing, EnvironmentConfigDto incoming)
        {
            if (!string.IsNullOrWhiteSpace(incoming.Database.SqlConnectionStringMasked))
            {
                var sbIn = new SqlConnectionStringBuilder(incoming.Database.SqlConnectionStringMasked);
                if (IsMaskedPasswordToken(sbIn.Password) || string.IsNullOrEmpty(sbIn.Password))
                {
                    string existingRaw = !string.IsNullOrWhiteSpace(existing.Database.SqlConnectionStringEncrypted)
                        ? DecryptSecret(existing.Database.SqlConnectionStringEncrypted)
                        : BuildRawSqlConnectionStringFromFields(existing.Database);
                    string existingPwd = string.Empty;
                    if (!string.IsNullOrWhiteSpace(existingRaw))
                    {
                        try { existingPwd = new SqlConnectionStringBuilder(existingRaw).Password; } catch { }
                    }
                    if (string.IsNullOrEmpty(existingPwd))
                        existingPwd = DecryptSecret(existing.Database.SqlServerPasswordEncrypted);
                    if (!string.IsNullOrEmpty(existingPwd))
                        sbIn.Password = existingPwd;
                }
                PopulateSqlFieldsFromConnectionString(incoming.Database, sbIn.ConnectionString);
            }
            else
            {
                if (IsNewPlainSecret(incoming.Database.SqlServerPasswordMasked))
                    incoming.Database.SqlServerPasswordEncrypted = EncryptSecret(incoming.Database.SqlServerPasswordMasked);
                else
                    incoming.Database.SqlServerPasswordEncrypted = existing.Database.SqlServerPasswordEncrypted;
                incoming.Database.SqlServerPasswordMasked = MaskSecret(incoming.Database.SqlServerPasswordEncrypted);

                string rebuilt = BuildRawSqlConnectionStringFromFields(incoming.Database);
                incoming.Database.SqlConnectionStringEncrypted = !string.IsNullOrWhiteSpace(rebuilt)
                    ? EncryptSecret(rebuilt)
                    : existing.Database.SqlConnectionStringEncrypted;
                incoming.Database.SqlConnectionStringMasked = MaskSqlConnectionString(DecryptSecret(incoming.Database.SqlConnectionStringEncrypted));
            }

            if (IsNewPlainSecret(incoming.Database.SapPasswordMasked))
                incoming.Database.SapPasswordEncrypted = EncryptSecret(incoming.Database.SapPasswordMasked);
            else
                incoming.Database.SapPasswordEncrypted = existing.Database.SapPasswordEncrypted;
            incoming.Database.SapPasswordMasked = MaskSecret(incoming.Database.SapPasswordEncrypted);

            if (string.IsNullOrWhiteSpace(incoming.Database.HanaConnectionString) || incoming.Database.HanaConnectionString.Contains("[REDACTED]"))
            {
                incoming.Database.HanaConnectionString = existing.Database.HanaConnectionString;
            }
            else
            {
                var mIn = HanaPwdRegex.Match(incoming.Database.HanaConnectionString);
                if (mIn.Success && IsMaskedPasswordToken(mIn.Groups[3].Value) && !string.IsNullOrWhiteSpace(existing.Database.HanaConnectionString))
                {
                    var mEx = HanaPwdRegex.Match(existing.Database.HanaConnectionString);
                    if (mEx.Success)
                    {
                        incoming.Database.HanaConnectionString = HanaPwdRegex.Replace(
                            incoming.Database.HanaConnectionString,
                            m => m.Groups[1].Value + m.Groups[2].Value + "=" + mEx.Groups[3].Value,
                            1);
                    }
                }
            }
            incoming.Database.HanaConnectionMasked = MaskHanaConnectionString(incoming.Database.HanaConnectionString);

            if (string.IsNullOrWhiteSpace(incoming.Database.LegacyOdbcCs) || incoming.Database.LegacyOdbcCs.Contains("[REDACTED]"))
                incoming.Database.LegacyOdbcCs = existing.Database.LegacyOdbcCs;
            incoming.Database.LegacyOdbcCsMasked = HanaConnectionFactory.Mask(incoming.Database.LegacyOdbcCs);

            if (incoming.LegacyService == null) incoming.LegacyService = new LegacyServiceSettings();
            var prevLeg = existing.LegacyService ?? new LegacyServiceSettings();
            if (IsNewPlainSecret(incoming.LegacyService.DBPasswordMasked))
                incoming.LegacyService.DBPasswordEncrypted = EncryptSecret(incoming.LegacyService.DBPasswordMasked);
            else
                incoming.LegacyService.DBPasswordEncrypted = prevLeg.DBPasswordEncrypted;
            incoming.LegacyService.DBPasswordMasked = MaskSecret(incoming.LegacyService.DBPasswordEncrypted);

            if (IsNewPlainSecret(incoming.LegacyService.CompanyPasswordMasked))
                incoming.LegacyService.CompanyPasswordEncrypted = EncryptSecret(incoming.LegacyService.CompanyPasswordMasked);
            else
                incoming.LegacyService.CompanyPasswordEncrypted = prevLeg.CompanyPasswordEncrypted;
            incoming.LegacyService.CompanyPasswordMasked = MaskSecret(incoming.LegacyService.CompanyPasswordEncrypted);

            if (IsNewPlainSecret(incoming.TaxillaProcessing.ClientSecretMasked))
                incoming.TaxillaProcessing.ClientSecretEncrypted = EncryptSecret(incoming.TaxillaProcessing.ClientSecretMasked);
            else
                incoming.TaxillaProcessing.ClientSecretEncrypted = existing.TaxillaProcessing.ClientSecretEncrypted;
            incoming.TaxillaProcessing.ClientSecretMasked = MaskSecret(incoming.TaxillaProcessing.ClientSecretEncrypted);

            foreach (var t in incoming.Tenants)
            {
                var prev = existing.Tenants.FirstOrDefault(x => string.Equals(x.TenantId, t.TenantId, StringComparison.OrdinalIgnoreCase));
                if (IsNewPlainSecret(t.SapPasswordMasked))
                    t.SapPasswordEncrypted = EncryptSecret(t.SapPasswordMasked);
                else if (prev != null)
                    t.SapPasswordEncrypted = prev.SapPasswordEncrypted;
                t.SapPasswordMasked = MaskSecret(t.SapPasswordEncrypted);

                if (IsNewPlainSecret(t.HanaPasswordMasked))
                    t.HanaPasswordEncrypted = EncryptSecret(t.HanaPasswordMasked);
                else if (prev != null)
                    t.HanaPasswordEncrypted = prev.HanaPasswordEncrypted;
                t.HanaPasswordMasked = MaskSecret(t.HanaPasswordEncrypted);
            }
        }

        private static bool IsNewPlainSecret(string val)
        {
            return !string.IsNullOrWhiteSpace(val) && !val.Equals("********", StringComparison.Ordinal);
        }

        private static EnvironmentConfigDto MaskForUi(EnvironmentConfigDto src)
        {
            var c = CloneDto(src);
            string rawSql = !string.IsNullOrWhiteSpace(c.Database.SqlConnectionStringEncrypted)
                ? DecryptSecret(c.Database.SqlConnectionStringEncrypted)
                : BuildRawSqlConnectionStringFromFields(c.Database);
            c.Database.SqlConnectionStringMasked = MaskSqlConnectionString(rawSql);
            c.Database.SqlConnectionStringEncrypted = null;
            c.Database.SqlServerPasswordMasked = MaskSecret(c.Database.SqlServerPasswordEncrypted);
            c.Database.SqlServerPasswordEncrypted = null;
            c.Database.SapPasswordMasked = MaskSecret(c.Database.SapPasswordEncrypted);
            c.Database.SapPasswordEncrypted = null;
            c.Database.HanaConnectionMasked = MaskHanaConnectionString(c.Database.HanaConnectionString);
            c.Database.HanaConnectionString = null;
            c.Database.LegacyOdbcCsMasked = HanaConnectionFactory.Mask(c.Database.LegacyOdbcCs);
            c.Database.LegacyOdbcCs = null;
            if (c.LegacyService == null) c.LegacyService = new LegacyServiceSettings();
            c.LegacyService.DBPasswordMasked = MaskSecret(c.LegacyService.DBPasswordEncrypted);
            c.LegacyService.DBPasswordEncrypted = null;
            c.LegacyService.CompanyPasswordMasked = MaskSecret(c.LegacyService.CompanyPasswordEncrypted);
            c.LegacyService.CompanyPasswordEncrypted = null;
            c.TaxillaProcessing.ClientSecretMasked = MaskSecret(c.TaxillaProcessing.ClientSecretEncrypted);
            c.TaxillaProcessing.ClientSecretEncrypted = null;
            c.Tenants.Clear();
            return c;
        }

        private static void RecordDiffHistory(
            CentralConfigState st, string envKey, EnvironmentConfigDto oldDto, EnvironmentConfigDto newDto,
            string actor, string reason, int version, bool restartReq)
        {
            void Check(string proc, string name, object o, object n)
            {
                string os = Convert.ToString(o, CultureInfo.InvariantCulture) ?? "";
                string ns = Convert.ToString(n, CultureInfo.InvariantCulture) ?? "";
                if (!string.Equals(os, ns, StringComparison.Ordinal))
                {
                    RecordHistory(st, envKey, proc, name, os, ns, actor, reason, version,
                        restartReq ? "PENDING_RESTART" : "APPLIED", restartReq, null);
                }
            }

            Check("Hangfire", "ConfiguredWorkerCount", oldDto.Workers.ConfiguredWorkerCount, newDto.Workers.ConfiguredWorkerCount);
            Check("Hangfire", "QueueAssignment", oldDto.Workers.QueueAssignment, newDto.Workers.QueueAssignment);
            Check("Database", "SqlServerHost", oldDto.Database.SqlServerHost, newDto.Database.SqlServerHost);
            Check("Database", "SqlServerDatabase", oldDto.Database.SqlServerDatabase, newDto.Database.SqlServerDatabase);
            Check("AP", "BatchSize", oldDto.ApProcessing.BatchSize, newDto.ApProcessing.BatchSize);
            Check("AP", "MaxParallelPostingWorkers", oldDto.ApProcessing.MaxParallelPostingWorkers, newDto.ApProcessing.MaxParallelPostingWorkers);
            Check("AP", "ServiceLayerTimeoutMs", oldDto.ApProcessing.ServiceLayerTimeoutMs, newDto.ApProcessing.ServiceLayerTimeoutMs);
            Check("Taxilla", "Enabled", oldDto.TaxillaProcessing.Enabled, newDto.TaxillaProcessing.Enabled);
            Check("Taxilla", "HttpTimeoutSeconds", oldDto.TaxillaProcessing.HttpTimeoutSeconds, newDto.TaxillaProcessing.HttpTimeoutSeconds);
            Check("Scheduling", "ApCron", oldDto.Scheduling.ApCron, newDto.Scheduling.ApCron);
            Check("Scheduling", "ArCron", oldDto.Scheduling.ArCron, newDto.Scheduling.ArCron);
            Check("Retry", "MaxAttempts", oldDto.RetryRecovery.MaxAttempts, newDto.RetryRecovery.MaxAttempts);
            Check("Logging", "LogLevel", oldDto.Logging.LogLevel, newDto.Logging.LogLevel);
            Check("Logging", "RetentionDays", oldDto.Logging.RetentionDays, newDto.Logging.RetentionDays);
        }

        private static void RecordHistory(
            CentralConfigState st, string env, string proc, string setting, string oldVal, string newVal,
            string actor, string reason, int version, string appStatus, bool restartReq, string err)
        {
            long nextId = (st.History.Count > 0 ? st.History.Max(h => h.HistoryId) : 0) + 1;
            var entry = new ConfigChangeHistoryEntry
            {
                HistoryId = nextId,
                Environment = env,
                Process = proc,
                SettingName = setting,
                OldValueMasked = oldVal,
                NewValueMasked = newVal,
                ChangedBy = actor,
                ChangedAtUtc = DateTime.UtcNow,
                ChangeReason = string.IsNullOrWhiteSpace(reason) ? "Configuration update" : reason,
                ConfigVersion = version,
                ApplicationStatus = appStatus,
                AppliedAtUtc = restartReq ? (DateTime?)null : DateTime.UtcNow,
                RestartRequired = restartReq,
                ErrorDetails = err
            };
            st.History.Add(entry);
            if (st.History.Count > 500) st.History.RemoveRange(0, st.History.Count - 500);
        }

        private static void ApplyImmediateRuntimeSideEffects(EnvironmentConfigDto cfg, bool applySchedules)
        {
            BackgroundApPostingService.InvalidateCachedConfigs();
            if (applySchedules)
            {
                try
                {
                    if (JobStorage.Current != null)
                    {
                        RecurringJob.RemoveIfExists(Startup.LegacyApSyncJobId);
                        RecurringJob.RemoveIfExists(Startup.ArRecurringJobId);
                        if (cfg.Scheduling.ApScheduleEnabled)
                            RecurringJob.AddOrUpdate<BackgroundApPostingService>(Startup.RecurringJobId, svc => svc.RunActiveEnvironmentCycle(), cfg.Scheduling.ApCron);
                        else
                            RecurringJob.RemoveIfExists(Startup.RecurringJobId);
                    }
                }
                catch (Exception ex)
                {
                    TenXLogger.Warn("CentralConfig", "-", "-", "-", "SCHEDULE_APPLY_WARN", $"Could not update Hangfire recurring registration: {ex.Message}");
                }
            }
        }

        private static bool TryLoadFromSqlServer(out CentralConfigState state)
        {
            state = null;
            try
            {
                if (SqlStoreReadOverrideForTests != null)
                {
                    string err = SqlStoreReadOverrideForTests();
                    if (!string.IsNullOrWhiteSpace(err))
                    {
                        LastStoreReadFailed = true;
                        LastStoreReadError = TenXLogger.Redact(err);
                        return false;
                    }
                }
                string cs = ConfigurationManager.ConnectionStrings["DBEntities"]?.ConnectionString;
                if (string.IsNullOrWhiteSpace(cs))
                {
                    LastStoreReadFailed = false;
                    LastStoreReadError = null;
                    return false;
                }
                if (!SqlDiagnosticsService.ValidateSqlConnectionStringSafety(cs, out string safetyErr))
                {
                    LastStoreReadFailed = true;
                    LastStoreReadError = safetyErr;
                    TenXLogger.Error("CentralConfig", "-", "-", "STORE", "CONFIG_STORE_UNSAFE", safetyErr);
                    return false;
                }

                using (var conn = new SqlConnection(cs))
                {
                    conn.Open();
                    EnsureSqlSchema(conn);
                    var test = ReadEnvRow(conn, "TEST");
                    var live = ReadEnvRow(conn, "LIVE");
                    if (test == null || live == null) return false;

                    string active = test.IsActive ? "TEST" : (live.IsActive ? "LIVE" : "TEST");
                    var history = new List<ConfigChangeHistoryEntry>();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandTimeout = 5;
                        cmd.CommandText = "SELECT TOP 100 HistoryId, Environment, Process, SettingName, OldValueMasked, NewValueMasked, ChangedBy, ChangedAtUtc, ChangeReason, ConfigVersion, ApplicationStatus, AppliedAtUtc, RestartRequired, ErrorDetails FROM [dbo].[BgConfigHistory] ORDER BY HistoryId DESC";
                        using (var rdr = cmd.ExecuteReader())
                        {
                            while (rdr.Read())
                            {
                                history.Add(new ConfigChangeHistoryEntry
                                {
                                    HistoryId = Convert.ToInt64(rdr["HistoryId"], CultureInfo.InvariantCulture),
                                    Environment = Convert.ToString(rdr["Environment"], CultureInfo.InvariantCulture),
                                    Process = Convert.ToString(rdr["Process"], CultureInfo.InvariantCulture),
                                    SettingName = Convert.ToString(rdr["SettingName"], CultureInfo.InvariantCulture),
                                    OldValueMasked = Convert.ToString(rdr["OldValueMasked"], CultureInfo.InvariantCulture),
                                    NewValueMasked = Convert.ToString(rdr["NewValueMasked"], CultureInfo.InvariantCulture),
                                    ChangedBy = Convert.ToString(rdr["ChangedBy"], CultureInfo.InvariantCulture),
                                    ChangedAtUtc = Convert.ToDateTime(rdr["ChangedAtUtc"], CultureInfo.InvariantCulture),
                                    ChangeReason = Convert.ToString(rdr["ChangeReason"], CultureInfo.InvariantCulture),
                                    ConfigVersion = Convert.ToInt32(rdr["ConfigVersion"], CultureInfo.InvariantCulture),
                                    ApplicationStatus = Convert.ToString(rdr["ApplicationStatus"], CultureInfo.InvariantCulture),
                                    AppliedAtUtc = rdr["AppliedAtUtc"] == DBNull.Value ? (DateTime?)null : Convert.ToDateTime(rdr["AppliedAtUtc"], CultureInfo.InvariantCulture),
                                    RestartRequired = Convert.ToBoolean(rdr["RestartRequired"], CultureInfo.InvariantCulture),
                                    ErrorDetails = rdr["ErrorDetails"] == DBNull.Value ? null : Convert.ToString(rdr["ErrorDetails"], CultureInfo.InvariantCulture)
                                });
                            }
                        }
                    }

                    state = new CentralConfigState
                    {
                        ActiveEnvironment = active,
                        Test = test,
                        Live = live,
                        History = history
                    };
                    LastStoreReadFailed = false;
                    LastStoreReadError = null;
                    return true;
                }
            }
            catch (SqlException sqlEx)
            {
                LastStoreReadFailed = true;
                string hostInfo = string.Empty;
                try { hostInfo = new SqlConnectionStringBuilder(ConfigurationManager.ConnectionStrings["DBEntities"]?.ConnectionString ?? string.Empty).DataSource; } catch { }
                LastStoreReadError = $"Host='{hostInfo}', SQL Error {sqlEx.Number}: {TenXLogger.Redact(sqlEx.Message)}";
                StartStoreRetryLoopIfNeeded();
                return false;
            }
            catch (Exception ex)
            {
                LastStoreReadFailed = true;
                LastStoreReadError = TenXLogger.Redact(ex.Message);
                StartStoreRetryLoopIfNeeded();
                return false;
            }
        }

        private static void PersistState(CentralConfigState st)
        {
            PersistStateWithStatus(st, out _, out _, out _, out _);
        }

        private static void PersistStateWithStatus(
            CentralConfigState st,
            out bool sqlAttempted,
            out bool sqlOk,
            out bool mirrorOk,
            out string sqlError)
        {
            sqlAttempted = false;
            sqlOk = false;
            mirrorOk = false;
            sqlError = string.Empty;

            if (SqlStoreWriteOverrideForTests != null)
            {
                sqlAttempted = true;
                string err = SqlStoreWriteOverrideForTests();
                if (!string.IsNullOrWhiteSpace(err))
                {
                    sqlError = TenXLogger.Redact(err);
                    return;
                }
                sqlOk = true;
                WriteMirrorOnly(st, out mirrorOk);
                return;
            }

            string cs = ConfigurationManager.ConnectionStrings["DBEntities"]?.ConnectionString;
            if (!string.IsNullOrWhiteSpace(cs))
            {
                sqlAttempted = true;
                try
                {
                    if (!SqlDiagnosticsService.ValidateSqlConnectionStringSafety(cs, out string safetyErr))
                    {
                        sqlError = safetyErr;
                        return;
                    }
                    using (var conn = new SqlConnection(cs))
                    {
                        conn.Open();
                        EnsureSqlSchema(conn);
                        UpsertEnvRow(conn, st.Test);
                        UpsertEnvRow(conn, st.Live);
                        if (st.History.Count > 0)
                        {
                            var latest = st.History[st.History.Count - 1];
                            using (var cmd = conn.CreateCommand())
                            {
                                cmd.CommandTimeout = 5;
                                cmd.CommandText =
                                    "IF NOT EXISTS (SELECT 1 FROM [dbo].[BgConfigHistory] WHERE Environment=@E AND ConfigVersion=@V AND SettingName=@S AND ChangedAtUtc=@T) " +
                                    "INSERT INTO [dbo].[BgConfigHistory] (Environment,Process,SettingName,OldValueMasked,NewValueMasked,ChangedBy,ChangedAtUtc,ChangeReason,ConfigVersion,ApplicationStatus,AppliedAtUtc,RestartRequired,ErrorDetails) " +
                                    "VALUES (@E,@P,@S,@O,@N,@U,@T,@R,@V,@AS,@AT,@RR,@ED)";
                                cmd.Parameters.AddWithValue("@E", latest.Environment ?? "TEST");
                                cmd.Parameters.AddWithValue("@P", latest.Process ?? "System");
                                cmd.Parameters.AddWithValue("@S", latest.SettingName ?? "");
                                cmd.Parameters.AddWithValue("@O", latest.OldValueMasked ?? "");
                                cmd.Parameters.AddWithValue("@N", latest.NewValueMasked ?? "");
                                cmd.Parameters.AddWithValue("@U", latest.ChangedBy ?? "System");
                                cmd.Parameters.AddWithValue("@T", latest.ChangedAtUtc);
                                cmd.Parameters.AddWithValue("@R", latest.ChangeReason ?? "");
                                cmd.Parameters.AddWithValue("@V", latest.ConfigVersion);
                                cmd.Parameters.AddWithValue("@AS", latest.ApplicationStatus ?? "APPLIED");
                                cmd.Parameters.AddWithValue("@AT", (object)latest.AppliedAtUtc ?? DBNull.Value);
                                cmd.Parameters.AddWithValue("@RR", latest.RestartRequired);
                                cmd.Parameters.AddWithValue("@ED", (object)latest.ErrorDetails ?? DBNull.Value);
                                cmd.ExecuteNonQuery();
                            }
                        }
                    }
                    sqlOk = true;
                }
                catch (Exception ex)
                {
                    sqlError = TenXLogger.Redact(ex.Message);
                    return;
                }
            }

            WriteMirrorOnly(st, out mirrorOk);
        }

        private static void EnsureSqlSchema(SqlConnection conn)
        {
            if (_schemaEnsured) return;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandTimeout = 10;
                cmd.CommandText = @"
IF OBJECT_ID(N'[dbo].[BgEnvironmentConfig]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[BgEnvironmentConfig](
        [EnvKey] NVARCHAR(10) NOT NULL PRIMARY KEY,
        [IsActive] BIT NOT NULL DEFAULT(0),
        [ConfigVersion] INT NOT NULL DEFAULT(1),
        [AppliedVersion] INT NOT NULL DEFAULT(1),
        [RestartRequired] BIT NOT NULL DEFAULT(0),
        [PayloadJson] NVARCHAR(MAX) NOT NULL,
        [UpdatedBy] NVARCHAR(128) NULL,
        [UpdatedAtUtc] DATETIME2 NOT NULL DEFAULT(SYSUTCDATETIME()),
        CONSTRAINT [CK_BgEnvironmentConfig_TwoEnvs] CHECK ([EnvKey] IN (N'TEST', N'LIVE'))
    );
END
IF OBJECT_ID(N'[dbo].[BgConfigHistory]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[BgConfigHistory](
        [HistoryId] BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        [Environment] NVARCHAR(10) NOT NULL,
        [Process] NVARCHAR(64) NOT NULL,
        [SettingName] NVARCHAR(128) NOT NULL,
        [OldValueMasked] NVARCHAR(512) NULL,
        [NewValueMasked] NVARCHAR(512) NULL,
        [ChangedBy] NVARCHAR(128) NOT NULL,
        [ChangedAtUtc] DATETIME2 NOT NULL,
        [ChangeReason] NVARCHAR(512) NULL,
        [ConfigVersion] INT NOT NULL,
        [ApplicationStatus] NVARCHAR(32) NOT NULL,
        [AppliedAtUtc] DATETIME2 NULL,
        [RestartRequired] BIT NOT NULL DEFAULT(0),
        [ErrorDetails] NVARCHAR(1024) NULL
    );
END
IF OBJECT_ID(N'[dbo].[BgExecutionLog]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[BgExecutionLog](
        [LogId] BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        [Environment] NVARCHAR(10) NOT NULL,
        [ExecId] NVARCHAR(64) NULL,
        [Level] NVARCHAR(16) NOT NULL,
        [Area] NVARCHAR(64) NOT NULL,
        [TenantId] NVARCHAR(64) NULL,
        [CompanyDb] NVARCHAR(128) NULL,
        [Step] NVARCHAR(64) NULL,
        [Message] NVARCHAR(4000) NULL,
        [CreatedAtUtc] DATETIME2 NOT NULL DEFAULT(SYSUTCDATETIME())
    );
END";
                cmd.ExecuteNonQuery();
            }
            _schemaEnsured = true;
        }

        private static EnvironmentConfigDto ReadEnvRow(SqlConnection conn, string envKey)
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandTimeout = 5;
                cmd.CommandText = "SELECT PayloadJson FROM [dbo].[BgEnvironmentConfig] WHERE EnvKey = @E";
                cmd.Parameters.AddWithValue("@E", envKey);
                var obj = cmd.ExecuteScalar();
                if (obj == null || obj == DBNull.Value) return null;
                return JsonConvert.DeserializeObject<EnvironmentConfigDto>(Convert.ToString(obj, CultureInfo.InvariantCulture));
            }
        }

        private static void UpsertEnvRow(SqlConnection conn, EnvironmentConfigDto dto)
        {
            string json = JsonConvert.SerializeObject(dto);
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandTimeout = 5;
                cmd.CommandText = @"
IF EXISTS (SELECT 1 FROM [dbo].[BgEnvironmentConfig] WHERE EnvKey = @E)
    UPDATE [dbo].[BgEnvironmentConfig] SET IsActive=@A, ConfigVersion=@V, AppliedVersion=@AV, RestartRequired=@R, PayloadJson=@J, UpdatedBy=@U, UpdatedAtUtc=@T WHERE EnvKey=@E;
ELSE
    INSERT INTO [dbo].[BgEnvironmentConfig] (EnvKey,IsActive,ConfigVersion,AppliedVersion,RestartRequired,PayloadJson,UpdatedBy,UpdatedAtUtc) VALUES (@E,@A,@V,@AV,@R,@J,@U,@T);";
                cmd.Parameters.AddWithValue("@E", dto.EnvKey);
                cmd.Parameters.AddWithValue("@A", dto.IsActive);
                cmd.Parameters.AddWithValue("@V", dto.ConfigVersion);
                cmd.Parameters.AddWithValue("@AV", dto.AppliedVersion);
                cmd.Parameters.AddWithValue("@R", dto.RestartRequired);
                cmd.Parameters.AddWithValue("@J", json);
                cmd.Parameters.AddWithValue("@U", dto.UpdatedBy ?? "System");
                cmd.Parameters.AddWithValue("@T", dto.UpdatedAtUtc ?? DateTime.UtcNow);
                cmd.ExecuteNonQuery();
            }
        }

        private static byte[] DeriveMachineKeyBytes()
        {
            using (var sha = SHA256.Create())
            {
                return sha.ComputeHash(Encoding.UTF8.GetBytes("10X-HangfireTemplate-" + Environment.MachineName));
            }
        }

        private static string BuildRestartReason(bool workerChanged, bool queueChanged, bool dbConnChanged, string prev)
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(prev)) parts.Add(prev);
            if (workerChanged) parts.Add("HangfireWorkerCount changed");
            if (queueChanged) parts.Add("QueueAssignment changed");
            if (dbConnChanged) parts.Add("Storage DB connection changed");
            return string.Join("; ", parts.Distinct());
        }

        private static EnvironmentConfigDto CloneDto(EnvironmentConfigDto src)
        {
            return JsonConvert.DeserializeObject<EnvironmentConfigDto>(JsonConvert.SerializeObject(src));
        }

        private static string SafeUser(string user) => string.IsNullOrWhiteSpace(user) ? "Operator" : user.Trim();
        private static string Truncate(string s, int max) => string.IsNullOrEmpty(s) ? string.Empty : (s.Length <= max ? s : s.Substring(0, max));

        public static List<TenantSourceOverviewItem> GetMergedTenantOverview()
        {
            var list = new List<TenantSourceOverviewItem>();
            CentralConfigState st;
            Dictionary<string, EnvLoadMetadata> meta;
            lock (SyncLock)
            {
                st = EnsureLoaded();
                meta = new Dictionary<string, EnvLoadMetadata>(_loadMeta, StringComparer.OrdinalIgnoreCase);
            }

            foreach (var env in new[] { st.Test, st.Live })
            {
                if (env == null) continue;
                string src = meta.TryGetValue(env.EnvKey, out var m) ? m.Source : "Screen/SQL";
                if (string.Equals(src, "SQL Store", StringComparison.OrdinalIgnoreCase) || string.Equals(src, "store", StringComparison.OrdinalIgnoreCase)) src = "Screen/SQL";
                else if (string.Equals(src, "mirror", StringComparison.OrdinalIgnoreCase)) src = "Local Mirror";
                else if (string.Equals(src, "defaults", StringComparison.OrdinalIgnoreCase)) src = "Defaults";
                list.Add(new TenantSourceOverviewItem
                {
                    Id = env.EnvKey,
                    CompanyDb = env.Database?.ServiceLayerCompanyDb ?? string.Empty,
                    Enabled = env.Database?.Enabled ?? false,
                    IsActive = string.Equals(st.ActiveEnvironment, env.EnvKey, StringComparison.OrdinalIgnoreCase),
                    Source = src,
                    Version = env.ConfigVersion,
                    Ready = true,
                    NotReadyReason = string.Empty
                });
            }

            try
            {
                var fileTenants = Config.TenantRegistry.LoadAllTenants();
                if (fileTenants != null)
                {
                    foreach (var t in fileTenants)
                    {
                        if (t == null) continue;
                        var matchEnv = string.Equals(t.Id, "LIVE", StringComparison.OrdinalIgnoreCase) ? st.Live : (string.Equals(t.Id, "TEST", StringComparison.OrdinalIgnoreCase) ? st.Test : null);
                        string savedHana = matchEnv?.Database?.HanaConnectionString ?? string.Empty;
                        bool hasDiff = t.Enabled && !string.IsNullOrWhiteSpace(savedHana) && !string.IsNullOrWhiteSpace(t.HanaConnection)
                            && !string.Equals(savedHana.Trim(), t.HanaConnection.Trim(), StringComparison.OrdinalIgnoreCase);

                        string hanaHostPort = System.Text.RegularExpressions.Regex.Match(t.HanaConnection ?? string.Empty, @"(?i)(?:SERVERNODE|Server)\s*=\s*([^;]+)").Groups[1].Value;
                        string hanaSchema = HanaConnectionFactory.ParseSchema(t.HanaConnection ?? string.Empty);
                        string slHost = Uri.TryCreate(t.ServiceLayerUrl ?? string.Empty, UriKind.Absolute, out Uri slUri) ? slUri.Host : (t.ServiceLayerUrl ?? string.Empty);

                        list.Add(new TenantSourceOverviewItem
                        {
                            Id = t.Id,
                            CompanyDb = t.Enabled ? (t.CompanyDb ?? string.Empty) : string.Empty,
                            ServiceLayerUrl = t.Enabled ? (t.ServiceLayerUrl ?? string.Empty) : string.Empty,
                            HanaConnectionMasked = t.Enabled ? MaskHanaConnectionString(t.HanaConnection ?? string.Empty) : string.Empty,
                            HanaHostPort = t.Enabled ? hanaHostPort : string.Empty,
                            HanaSchema = t.Enabled ? hanaSchema : string.Empty,
                            SlHost = t.Enabled ? slHost : string.Empty,
                            SapUser = t.Enabled ? (t.SapUser ?? string.Empty) : string.Empty,
                            HasHanaDiff = hasDiff,
                            Enabled = t.Enabled,
                            IsActive = string.Equals(st.ActiveEnvironment, t.Id, StringComparison.OrdinalIgnoreCase),
                            Source = "tenants.config",
                            Version = matchEnv?.ConfigVersion ?? 0,
                            Ready = !t.Enabled || t.IsReady,
                            NotReadyReason = t.Enabled ? (t.NotReadyReason ?? string.Empty) : string.Empty
                        });
                    }
                }
            }
            catch { }

            return list;
        }
    }

    public class FieldLoadInfo
    {
        public string Field { get; set; }
        public string Source { get; set; }
        public string Status { get; set; }
    }

    public class EnvLoadMetadata
    {
        public string EnvKey { get; set; }
        public string Source { get; set; }
        public int Version { get; set; }
        public DateTime? UpdatedAtUtc { get; set; }
        public string UpdatedBy { get; set; }
        public bool SourcesDisagree { get; set; }
        public string DisagreeReason { get; set; }
        public bool MirrorMissing { get; set; }
        public bool MirrorHasTestData { get; set; }
        public string MirrorHost { get; set; }
        public string MirrorDatabase { get; set; }
        public int MirrorVersion { get; set; }
        public List<FieldLoadInfo> Fields { get; set; } = new List<FieldLoadInfo>();
    }

    public class TenantSourceOverviewItem
    {
        public string Id { get; set; }
        public string CompanyDb { get; set; }
        public string ServiceLayerUrl { get; set; }
        public string HanaConnectionMasked { get; set; }
        public string HanaHostPort { get; set; }
        public string HanaSchema { get; set; }
        public string SlHost { get; set; }
        public string SapUser { get; set; }
        public bool HasHanaDiff { get; set; }
        public bool Enabled { get; set; }
        public bool IsActive { get; set; }
        public string Source { get; set; }
        public int Version { get; set; }
        public bool Ready { get; set; }
        public string NotReadyReason { get; set; }
    }
}
