using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Hosting;
using Newtonsoft.Json;

namespace HangfireTemplate.Services
{
    public enum ModuleErrorCategory
    {
        None,
        Configuration,
        Authentication,
        Connection,
        Validation,
        BusinessRule,
        SapRejection,
        Database,
        Timeout,
        Uncertain,
        Duplicate,
        Unexpected
    }

    public sealed class ModuleStatusSnapshot
    {
        public string ModuleKey { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string TenantId { get; set; } = "-";
        public bool Enabled { get; set; }
        public bool Running { get; set; }
        public bool Paused { get; set; }
        public string CurrentExecutionId { get; set; } = "-";
        public DateTime? LastStartUtc { get; set; }
        public DateTime? LastEndUtc { get; set; }
        public DateTime? LastSuccessUtc { get; set; }
        public DateTime? LastFailureUtc { get; set; }
        public DateTime? NextScheduledUtc { get; set; }
        public string LastError { get; set; } = string.Empty;
        public string LastResult { get; set; } = string.Empty;
        public long LastDurationMs { get; set; }
        public int TotalProcessed { get; set; }
        public int SuccessCount { get; set; }
        public int FailedCount { get; set; }
        public int PendingCount { get; set; }
        public int UncertainCount { get; set; }
        public int ActiveWorkers { get; set; }
        public int ConfiguredWorkers { get; set; }
    }

    public sealed class ModuleExecutionRecord
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N").Substring(0, 12);
        public string EntryKind { get; set; } = "JOB"; // SERVICE | JOB | METHOD | DOCUMENT | RECOVERY
        public string GroupKey { get; set; } = string.Empty;
        public string ProcessKey { get; set; } = string.Empty;
        public string ParentExecutionId { get; set; } = string.Empty;
        public string MethodName { get; set; } = string.Empty;
        public int ProcessedCount { get; set; }
        public int SuccessCount { get; set; }
        public int FailedCount { get; set; }
        public int SkippedCount { get; set; }
        public string TriggerType { get; set; } = "scheduled"; // scheduled | continuous | manual | retry
        public int ConfigVersion { get; set; }
        public int AttemptCount { get; set; } = 1;
        public string Module { get; set; } = string.Empty;
        public string JobId { get; set; } = string.Empty;
        public string ExecutionId { get; set; } = string.Empty;
        public string TenantId { get; set; } = string.Empty;
        public string CompanyDb { get; set; } = string.Empty;
        public string DocumentType { get; set; } = string.Empty;
        public string DocumentNumber { get; set; } = string.Empty;
        public string Status { get; set; } = "OK"; // OK | FAILED | UNCERTAIN | SKIPPED | DUPLICATE | RECOVERED
        public DateTime StartUtc { get; set; }
        public DateTime EndUtc { get; set; }
        public long DurationMs => (long)Math.Max(0, (EndUtc - StartUtc).TotalMilliseconds);
        public string SapDocEntry { get; set; } = string.Empty;
        public string SapDocNum { get; set; } = string.Empty;
        public string SapResponse { get; set; } = string.Empty;
        public string ErrorCategory { get; set; } = string.Empty;
        public string ErrorDetails { get; set; } = string.Empty;
        public bool RetryEligible { get; set; }
        public string RecoveryStatus { get; set; } = string.Empty;
    }

    internal sealed class ModuleLockFileState
    {
        public Dictionary<string, ModuleLockEntry> ActiveLocks { get; set; } = new Dictionary<string, ModuleLockEntry>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> CompletedDailyRuns { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, bool> PausedModules { get; set; } = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, bool> StoppedGroups { get; set; } = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, bool> PausedGroups { get; set; } = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, bool> StoppedProcesses { get; set; } = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
    }

    internal sealed class ModuleLockEntry
    {
        public string OwnerExecId { get; set; } = string.Empty;
        public DateTime AcquiredUtc { get; set; }
        public DateTime ExpiresUtc { get; set; }
    }

    public static class ModuleExecutionTracker
    {
        private static readonly object _stateLock = new object();
        private static readonly ConcurrentDictionary<string, ModuleStatusSnapshot> _statuses
            = new ConcurrentDictionary<string, ModuleStatusSnapshot>(StringComparer.OrdinalIgnoreCase);
        private static string _appDataOverrideForTest;
        internal static Func<List<Config.TenantContext>> TenantsOverrideForTest;

        internal static List<Config.TenantContext> GetEnabledTenants()
        {
            if (TenantsOverrideForTest != null) return TenantsOverrideForTest() ?? new List<Config.TenantContext>();
            return CentralConfigProvider.GetActiveEnvironmentAsTenantList()?.ToList() ?? new List<Config.TenantContext>();
        }

        internal static void SetAppDataDirForTest(string dir)
        {
            _appDataOverrideForTest = dir;
            if (!string.IsNullOrEmpty(dir)) _statuses.Clear();
        }

        private static string GetAppDataDir()
        {
            if (!string.IsNullOrWhiteSpace(_appDataOverrideForTest)) return _appDataOverrideForTest;
            return HostingEnvironment.MapPath("~/App_Data")
                ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "App_Data");
        }

        private static string HistoryPath => Path.Combine(GetAppDataDir(), "module_runs.json");
        private static string LocksPath => Path.Combine(GetAppDataDir(), "module_locks.json");

        private static void WriteJsonAtomic(string path, object payload)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tmp, JsonConvert.SerializeObject(payload, Formatting.Indented), Encoding.UTF8);
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }

        private static ModuleLockFileState LoadLockStateUnsafe()
        {
            try
            {
                if (File.Exists(LocksPath))
                {
                    var s = JsonConvert.DeserializeObject<ModuleLockFileState>(File.ReadAllText(LocksPath, Encoding.UTF8));
                    if (s != null) return s;
                }
            }
            catch { }
            return new ModuleLockFileState();
        }

        public static bool TryAcquireLock(string moduleKey, string tenantId, string execId, TimeSpan ttl)
        {
            string key = $"{moduleKey}|{tenantId}";
            lock (_stateLock)
            {
                var st = LoadLockStateUnsafe();
                DateTime now = DateTime.UtcNow;
                if (st.ActiveLocks.TryGetValue(key, out var existing) && existing.ExpiresUtc > now && existing.OwnerExecId != execId)
                    return false;
                st.ActiveLocks[key] = new ModuleLockEntry { OwnerExecId = execId, AcquiredUtc = now, ExpiresUtc = now.Add(ttl) };
                WriteJsonAtomic(LocksPath, st);
                return true;
            }
        }

        public static void ReleaseLock(string moduleKey, string tenantId, string execId)
        {
            string key = $"{moduleKey}|{tenantId}";
            lock (_stateLock)
            {
                var st = LoadLockStateUnsafe();
                if (st.ActiveLocks.TryGetValue(key, out var existing) && existing.OwnerExecId == execId)
                {
                    st.ActiveLocks.Remove(key);
                    WriteJsonAtomic(LocksPath, st);
                }
            }
        }

        public static bool HasCompletedDailyOccurrence(string jobId, string tenantId, string businessDateYmd)
        {
            string key = $"{jobId}|{tenantId}";
            lock (_stateLock)
            {
                var st = LoadLockStateUnsafe();
                return st.CompletedDailyRuns.TryGetValue(key, out string doneDate) && string.Equals(doneDate, businessDateYmd, StringComparison.Ordinal);
            }
        }

        public static void MarkDailyOccurrenceCompleted(string jobId, string tenantId, string businessDateYmd)
        {
            string key = $"{jobId}|{tenantId}";
            lock (_stateLock)
            {
                var st = LoadLockStateUnsafe();
                st.CompletedDailyRuns[key] = businessDateYmd;
                WriteJsonAtomic(LocksPath, st);
            }
        }

        public static bool IsModulePaused(string moduleKey)
        {
            lock (_stateLock)
            {
                var st = LoadLockStateUnsafe();
                return st.PausedModules.TryGetValue(moduleKey, out bool p) && p;
            }
        }

        public static void SetModulePaused(string moduleKey, bool paused)
        {
            lock (_stateLock)
            {
                var st = LoadLockStateUnsafe();
                st.PausedModules[moduleKey] = paused;
                WriteJsonAtomic(LocksPath, st);
            }
            var snap = _statuses.GetOrAdd(moduleKey, k => new ModuleStatusSnapshot { ModuleKey = k, DisplayName = k });
            snap.Paused = paused;
        }

        public static bool IsGroupStopped(string groupKey)
        {
            lock (_stateLock)
            {
                var st = LoadLockStateUnsafe();
                return st.StoppedGroups.TryGetValue(groupKey, out bool v) && v;
            }
        }

        public static bool IsGroupPaused(string groupKey)
        {
            lock (_stateLock)
            {
                var st = LoadLockStateUnsafe();
                return st.PausedGroups.TryGetValue(groupKey, out bool v) && v;
            }
        }

        public static void SetGroupStopped(string groupKey, bool stopped)
        {
            lock (_stateLock)
            {
                var st = LoadLockStateUnsafe();
                st.StoppedGroups[groupKey] = stopped;
                WriteJsonAtomic(LocksPath, st);
            }
        }

        public static void SetGroupPaused(string groupKey, bool paused)
        {
            lock (_stateLock)
            {
                var st = LoadLockStateUnsafe();
                st.PausedGroups[groupKey] = paused;
                WriteJsonAtomic(LocksPath, st);
            }
        }

        public static bool IsProcessStopped(string processKey)
        {
            lock (_stateLock)
            {
                var st = LoadLockStateUnsafe();
                return st.StoppedProcesses.TryGetValue(processKey, out bool v) && v;
            }
        }

        public static void SetProcessStopped(string processKey, bool stopped)
        {
            lock (_stateLock)
            {
                var st = LoadLockStateUnsafe();
                st.StoppedProcesses[processKey] = stopped;
                WriteJsonAtomic(LocksPath, st);
            }
        }

        public static bool IsEffectiveProcessActive(string groupKey, string processKey, string legacyModuleKey, bool groupConfigEnabled, bool processConfigEnabled)
        {
            if (!groupConfigEnabled || !processConfigEnabled) return false;
            if (IsGroupStopped(groupKey) || IsGroupPaused(groupKey)) return false;
            if (IsProcessStopped(processKey) || IsModulePaused(processKey)) return false;
            if (!string.IsNullOrWhiteSpace(legacyModuleKey) && IsModulePaused(legacyModuleKey)) return false;
            return true;
        }

        public static ModuleExecutionRecord GetRecordById(string recordId)
        {
            if (string.IsNullOrWhiteSpace(recordId)) return null;
            lock (_stateLock)
            {
                return LoadHistoryUnsafe().FirstOrDefault(x => string.Equals(x.Id, recordId, StringComparison.OrdinalIgnoreCase));
            }
        }

        public static bool MarkRecordRecovered(string recordId, string sapDocEntry, string sapDocNum, string note)
        {
            lock (_stateLock)
            {
                var list = LoadHistoryUnsafe();
                var item = list.FirstOrDefault(x => string.Equals(x.Id, recordId, StringComparison.OrdinalIgnoreCase));
                if (item == null) return false;
                item.Status = "RECOVERED";
                item.SapDocEntry = sapDocEntry ?? item.SapDocEntry;
                item.SapDocNum = sapDocNum ?? item.SapDocNum;
                item.RecoveryStatus = note ?? "Recovered";
                item.RetryEligible = false;
                WriteJsonAtomic(HistoryPath, list);
                return true;
            }
        }

        public static void MarkJobStarted(string moduleKey, string displayName, string tenantId, string execId, int configuredWorkers)
        {
            var snap = _statuses.GetOrAdd(moduleKey, k => new ModuleStatusSnapshot { ModuleKey = k, DisplayName = displayName });
            snap.DisplayName = displayName;
            snap.TenantId = tenantId ?? "-";
            snap.Enabled = true;
            snap.Running = true;
            snap.CurrentExecutionId = execId;
            snap.LastStartUtc = DateTime.UtcNow;
            snap.ActiveWorkers = configuredWorkers;
            snap.ConfiguredWorkers = configuredWorkers;
        }

        public static void MarkJobFinished(string moduleKey, bool success, string errorMessage = null, int processed = 0, int succeeded = 0, int failed = 0, int uncertain = 0, int pending = 0, string resultSummary = null)
        {
            if (_statuses.TryGetValue(moduleKey, out var snap))
            {
                snap.Running = false;
                snap.ActiveWorkers = 0;
                snap.LastEndUtc = DateTime.UtcNow;
                snap.LastDurationMs = snap.LastStartUtc.HasValue ? (long)Math.Max(0, (snap.LastEndUtc.Value - snap.LastStartUtc.Value).TotalMilliseconds) : 0;
                if (success) snap.LastSuccessUtc = snap.LastEndUtc;
                else snap.LastFailureUtc = snap.LastEndUtc;
                if (!string.IsNullOrWhiteSpace(errorMessage)) snap.LastError = TenXLogger.Redact(errorMessage);
                if (!string.IsNullOrWhiteSpace(resultSummary)) snap.LastResult = resultSummary;
                snap.TotalProcessed += processed;
                snap.SuccessCount += succeeded;
                snap.FailedCount += failed;
                snap.UncertainCount += uncertain;
                snap.PendingCount = pending;
            }
        }

        public static List<ModuleStatusSnapshot> GetAllStatuses()
        {
            var pausedMap = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            lock (_stateLock)
            {
                pausedMap = LoadLockStateUnsafe().PausedModules;
            }
            return _statuses.Values.Select(v =>
            {
                v.Paused = pausedMap.TryGetValue(v.ModuleKey, out bool p) && p;
                return v;
            }).OrderBy(v => v.ModuleKey).ToList();
        }

        public static void RecordExecution(ModuleExecutionRecord rec)
        {
            if (rec == null) return;
            rec.ErrorDetails = TenXLogger.Redact(rec.ErrorDetails ?? string.Empty);
            rec.SapResponse = TenXLogger.Redact(rec.SapResponse ?? string.Empty);
            lock (_stateLock)
            {
                var list = LoadHistoryUnsafe();
                list.Insert(0, rec);
                if (list.Count > 300) list = list.Take(300).ToList();
                WriteJsonAtomic(HistoryPath, list);
            }
        }

        private static List<ModuleExecutionRecord> LoadHistoryUnsafe()
        {
            try
            {
                if (File.Exists(HistoryPath))
                {
                    var list = JsonConvert.DeserializeObject<List<ModuleExecutionRecord>>(File.ReadAllText(HistoryPath, Encoding.UTF8));
                    if (list != null) return list;
                }
            }
            catch { }
            return new List<ModuleExecutionRecord>();
        }

        public static List<ModuleExecutionRecord> QueryHistory(
            string module = null, string tenant = null, string company = null, string job = null,
            string docType = null, string docNumber = null, string status = null,
            DateTime? fromUtc = null, DateTime? toUtc = null, int maxRows = 200,
            string executionId = null, string errorContains = null)
        {
            lock (_stateLock)
            {
                IEnumerable<ModuleExecutionRecord> q = LoadHistoryUnsafe();
                if (!string.IsNullOrWhiteSpace(module))
                    q = q.Where(x => string.Equals(x.Module, module, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(x.ProcessKey, module, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(x.GroupKey, module, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(tenant)) q = q.Where(x => string.Equals(x.TenantId, tenant, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(company)) q = q.Where(x => string.Equals(x.CompanyDb, company, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(job)) q = q.Where(x => string.Equals(x.JobId, job, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(executionId)) q = q.Where(x => (x.ExecutionId ?? string.Empty).IndexOf(executionId, StringComparison.OrdinalIgnoreCase) >= 0);
                if (!string.IsNullOrWhiteSpace(docType)) q = q.Where(x => string.Equals(x.DocumentType, docType, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(docNumber)) q = q.Where(x => (x.DocumentNumber ?? string.Empty).IndexOf(docNumber, StringComparison.OrdinalIgnoreCase) >= 0);
                if (!string.IsNullOrWhiteSpace(status)) q = q.Where(x => string.Equals(x.Status, status, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(errorContains)) q = q.Where(x => (x.ErrorDetails ?? string.Empty).IndexOf(errorContains, StringComparison.OrdinalIgnoreCase) >= 0);
                if (fromUtc.HasValue) q = q.Where(x => x.StartUtc >= fromUtc.Value);
                if (toUtc.HasValue) q = q.Where(x => x.StartUtc <= toUtc.Value);
                return q.Take(Math.Max(1, Math.Min(500, maxRows))).ToList();
            }
        }
    }
}
