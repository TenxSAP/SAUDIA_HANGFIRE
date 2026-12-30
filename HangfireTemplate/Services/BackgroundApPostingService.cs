using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Configuration;
using System.Data;
using System.Data.Odbc;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using HangfireTemplate.Config;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Sap.Data.Hana;

namespace HangfireTemplate.Services
{
    /// <summary>
    /// Migrated TenXFrameWork Background AP Invoice Posting implementation for Hangfire.
    /// Replaces the old Taxilla XML AP sync path as the single authoritative AP posting service.
    /// Reads claimed requests from @TNX_BGPOST / @TNX_BGPOST1 via SP_TNX_BGPOST_CLAIM_PREPARE,
    /// posts PurchaseInvoices to SAP Service Layer in parallel, and persists results via SP_TNX_BGPOST_SAVE_ONE.
    /// </summary>
    public class BackgroundApPostingService : IDiagnosticAPInvoiceService
    {
        private const string TblHdr = "@TNX_BGPOST";
        private const string TblDtl = "@TNX_BGPOST1";
        private const string ProcClaimPrepare = "SP_TNX_BGPOST_CLAIM_PREPARE";
        private const string ProcSaveOne = "SP_TNX_BGPOST_SAVE_ONE";
        private const string ProcHdrRefresh = "SP_TNX_BGPOST_HDR_REFRESH";

        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);
        private static readonly object SlAuthLock = new object();
        private static readonly object NotifyLock = new object();
        private static readonly ConcurrentDictionary<string, ConcurrentQueue<string>> TenantSessionPools =
            new ConcurrentDictionary<string, ConcurrentQueue<string>>(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, string> TenantNotifyCookies =
            new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, SlConfig> CachedSlConfigs =
            new ConcurrentDictionary<string, SlConfig>(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, DateTime> HeaderSkipLastLogged =
            new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, DateTime> LastSweeperRunUtc =
            new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, byte> SweeperInFlight =
            new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, object> SweeperDocEntryLocks =
            new ConcurrentDictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, bool> VerifiedTables =
            new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, bool> VerifiedProcs =
            new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        private static readonly BlockingCollection<NotificationBatch> NotificationQueue =
            new BlockingCollection<NotificationBatch>(1024);
        private static readonly Thread NotificationWorkerThread;
        private static readonly Timer UncertainSweeperTimer;
        private static int _sweeperTickInFlight = 0;
        private static int _restartInFlight = 0;
        private static DateTime _lastIdleReasonLogUtc = DateTime.MinValue;

        internal static Func<string, string, string, int, bool, SlPostResponse> PostTransportOverride;
        internal static Func<SlConfig, string> LoginTransportOverride;
        internal static Func<string, string, int, bool> LogoutTransportOverride;
        internal static Func<int, UncertainReconcileResult> ReconcileTransportOverride;
        internal static Func<TenantContext, int, string, SlPostResponse?> PrePostCheckOverride;

        internal enum UncertainReconcileState
        {
            ConfirmedExists = 1,
            ConfirmedAbsent = 2,
            Inconclusive = 3
        }

        internal sealed class UncertainReconcileResult
        {
            public UncertainReconcileState State { get; set; }
            public string DocEntry { get; set; } = string.Empty;
            public string DocNum { get; set; } = string.Empty;
            public string Detail { get; set; } = string.Empty;
        }

        private static int _poolFillRunning = 0;
        private static int _postingRunInFlight = 0;
        private static int _activeHttpWorkers = 0;
        private static readonly object ContinuousLock = new object();
        private static Task _continuousTask;
        private static CancellationTokenSource _continuousCts;
        private static readonly ManualResetEventSlim _continuousWake = new ManualResetEventSlim(false);
        private static int _continuousGeneration = 0;
        private static string _continuousState = "Stopped";
        private static DateTime? _serviceStartedUtc;
        private static DateTime? _lastDbPollUtc;
        private static DateTime? _lastSapConnectUtc;
        private static DateTime? _lastCompletedPostUtc;
        private static DateTime? _lastRecoveryAttemptUtc;
        private static string _lastServiceError = string.Empty;
        private static int _consecutiveFailures = 0;
        private static long _totalContinuousPosted = 0;
        private static long _totalContinuousFailed = 0;
        private static long _totalContinuousUncertain = 0;
        private static DateTime _lastContinuousSkipLogUtc = DateTime.MinValue;
        internal static Func<TenantContext, CancellationToken, string> ContinuousCycleRunnerOverride;
        internal static int? ContinuousIdlePollMsOverride;
        private static readonly object TenantCacheLock = new object();
        private static List<TenantContext> _cachedEligibleTenants;
        private static string _cachedEligibleEnv;
        private static DateTime _cachedTenantsFileTime = DateTime.MinValue;

        private readonly TenantContext _tenant;

        public Exception LastException { get; private set; }
        public string LastFailureStage { get; private set; }
        public static DateTime? LastAttemptUtc { get; private set; }
        public static string LastAttemptError { get; private set; }
        internal static Func<TenantContext, string, (bool Ok, string MissingColumn, string MissingTable, string ActiveSchema)> SchemaColumnCheckOverride;
        private static readonly ConcurrentDictionary<string, (bool Ok, string MissingColumn, string MissingTable, string ActiveSchema, DateTime ExpiresUtc)> VerifiedSchemaColumns =
            new ConcurrentDictionary<string, (bool Ok, string MissingColumn, string MissingTable, string ActiveSchema, DateTime ExpiresUtc)>(StringComparer.OrdinalIgnoreCase);

        static BackgroundApPostingService()
        {
            ServicePointManager.Expect100Continue = false;
            ServicePointManager.DefaultConnectionLimit = 100;
            ServicePointManager.SecurityProtocol =
                SecurityProtocolType.Ssl3 | SecurityProtocolType.Tls | SecurityProtocolType.Tls11 | SecurityProtocolType.Tls12;
            ServicePointManager.ServerCertificateValidationCallback =
                (object sender, X509Certificate certificate, X509Chain chain, System.Net.Security.SslPolicyErrors sslPolicyErrors) => true;

            NotificationWorkerThread = new Thread(ProcessNotificationQueue)
            {
                IsBackground = true,
                Name = "BgAp-NotifyWorker"
            };
            NotificationWorkerThread.Start();

            UncertainSweeperTimer = new Timer(_ => RunIndependentSweeperTick(), null, TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(2));
        }

        internal static void RunIndependentSweeperTick()
        {
            if (Interlocked.CompareExchange(ref _sweeperTickInFlight, 1, 0) != 0) return;
            try
            {
                var tenants = ResolvePostingTenantsForActiveEnvironment();
                if (tenants == null || tenants.Count == 0) return;
                string owner = BuildHangfireOwnerId();
                int cmdTimeout = GetHanaCommandTimeoutSeconds();
                foreach (var t in tenants)
                {
                    if (t == null || string.IsNullOrWhiteSpace(t.HanaConnection)) continue;
                    try
                    {
                        var sw = Stopwatch.StartNew();
                        int rec = SweepUncertainDocuments(t, "SWEEP", t.Id, t.CompanyDb ?? "-", CentralConfigProvider.GetActiveEnvironmentKey(), cmdTimeout, owner, bypassInterval: false, out int chk, out int amb);
                        sw.Stop();
                        if (rec > 0 || amb > 0)
                        {
                            PostingLogger.LogEvent(t.Id, "SWEEP_TICK", "OK", sw.ElapsedMilliseconds, $"recovered={rec} checked={chk} ambiguous={amb}");
                        }
                    }
                    catch (Exception exTenantSweep)
                    {
                        TenXLogger.Warn("APInvoiceSync", "SWEEP", t.Id, t.CompanyDb ?? "-", "SWEEP_TICK_ERR", exTenantSweep.Message);
                        PostingLogger.LogError(t.Id, "SWEEP_TICK", "-", "SWEEP", "", exTenantSweep.Message, exTenantSweep);
                    }
                }
            }
            catch (Exception exSweep)
            {
                TenXLogger.Error("APInvoiceSync", "SWEEP", "-", "-", "SWEEP_TICK_ERR", exSweep.Message, exSweep);
                PostingLogger.LogError("-", "SWEEP_TICK", "-", "SWEEP", "", exSweep.Message, exSweep);
            }
            finally
            {
                Interlocked.Exchange(ref _sweeperTickInFlight, 0);
            }
        }

        public BackgroundApPostingService()
            : this(null)
        {
        }

        public BackgroundApPostingService(TenantContext tenant)
        {
            _tenant = tenant;
        }

        internal static List<TenantContext> ResolvePostingTenantsForActiveEnvironment(Func<IReadOnlyList<TenantContext>> tenantsLoader = null)
        {
            string activeEnv = CentralConfigProvider.GetActiveEnvironmentKey();
            if (tenantsLoader == null)
            {
                // Ensure TenantRegistry checks 30s auto-reload before comparing file write time
                var freshAll = TenantRegistry.LoadAllTenants();
                DateTime curFileTime = TenantRegistry.LastLoadedFileWriteTime;
                lock (TenantCacheLock)
                {
                    if (_cachedEligibleTenants != null &&
                        string.Equals(_cachedEligibleEnv, activeEnv, StringComparison.OrdinalIgnoreCase) &&
                        _cachedTenantsFileTime == curFileTime)
                    {
                        return new List<TenantContext>(_cachedEligibleTenants);
                    }
                }
            }

            var raw = tenantsLoader != null ? tenantsLoader() : TenantRegistry.LoadAllTenants();
            var eligible = new List<TenantContext>();
            if (raw == null) return eligible;

            foreach (var t in raw)
            {
                if (t == null) continue;
                if (!t.Enabled)
                {
                    TenXLogger.Info("APInvoiceSync", "-", t.Id, t.CompanyDb, "TENANT_SKIPPED",
                        $"TENANT_SKIPPED reason=disabled tenant={t.Id}");
                    continue;
                }

                bool isTestId = string.Equals(t.Id, "TEST", StringComparison.OrdinalIgnoreCase)
                    || t.Id.StartsWith("TEST_", StringComparison.OrdinalIgnoreCase)
                    || t.Id.EndsWith("_TEST", StringComparison.OrdinalIgnoreCase);
                bool isLiveId = string.Equals(t.Id, "LIVE", StringComparison.OrdinalIgnoreCase)
                    || t.Id.StartsWith("LIVE_", StringComparison.OrdinalIgnoreCase)
                    || t.Id.EndsWith("_LIVE", StringComparison.OrdinalIgnoreCase);

                if (string.Equals(activeEnv, "TEST", StringComparison.OrdinalIgnoreCase) && isLiveId)
                {
                    TenXLogger.Info("APInvoiceSync", "-", t.Id, t.CompanyDb, "TENANT_SKIPPED",
                        $"TENANT_SKIPPED reason=env_inactive tenant={t.Id} activeEnv={activeEnv}");
                    continue;
                }
                if (string.Equals(activeEnv, "LIVE", StringComparison.OrdinalIgnoreCase) && isTestId)
                {
                    TenXLogger.Info("APInvoiceSync", "-", t.Id, t.CompanyDb, "TENANT_SKIPPED",
                        $"TENANT_SKIPPED reason=env_inactive tenant={t.Id} activeEnv={activeEnv}");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(t.HanaConnection))
                {
                    TenXLogger.Warn("APInvoiceSync", "-", t.Id, t.CompanyDb, "TENANT_CONFIG_INCOMPLETE",
                        $"TENANT_CONFIG_INCOMPLETE tenant={t.Id} field=hanaConnection");
                    continue;
                }
                if (string.IsNullOrWhiteSpace(t.CompanyDb))
                {
                    TenXLogger.Warn("APInvoiceSync", "-", t.Id, t.CompanyDb, "TENANT_CONFIG_INCOMPLETE",
                        $"TENANT_CONFIG_INCOMPLETE tenant={t.Id} field=companyDb");
                    continue;
                }
                if (string.IsNullOrWhiteSpace(t.ServiceLayerUrl))
                {
                    TenXLogger.Warn("APInvoiceSync", "-", t.Id, t.CompanyDb, "TENANT_CONFIG_INCOMPLETE",
                        $"TENANT_CONFIG_INCOMPLETE tenant={t.Id} field=serviceLayerUrl");
                    continue;
                }
                if (string.IsNullOrWhiteSpace(t.SapUser))
                {
                    TenXLogger.Warn("APInvoiceSync", "-", t.Id, t.CompanyDb, "TENANT_CONFIG_INCOMPLETE",
                        $"TENANT_CONFIG_INCOMPLETE tenant={t.Id} field=sapUser");
                    continue;
                }
                if (string.IsNullOrWhiteSpace(t.SapPassword))
                {
                    TenXLogger.Warn("APInvoiceSync", "-", t.Id, t.CompanyDb, "TENANT_CONFIG_INCOMPLETE",
                        $"TENANT_CONFIG_INCOMPLETE tenant={t.Id} field=sapPassword");
                    continue;
                }

                var eff = (tenantsLoader == null) ? CentralConfigProvider.ApplyTenantOverrides(t) : t;
                string hanaHostPort = System.Text.RegularExpressions.Regex.Match(eff.HanaConnection, @"(?i)(?:SERVERNODE|Server)\s*=\s*([^;]+)").Groups[1].Value;
                string hanaSchema = HanaConnectionFactory.ParseSchema(eff.HanaConnection);
                TenXLogger.Info("APInvoiceSync", "-", eff.Id, eff.CompanyDb, "TENANT_LOAD",
                    $"TENANT_LOAD tenant={eff.Id} hostPort={hanaHostPort} schema={hanaSchema} companyDb={eff.CompanyDb}");
                PostingLogger.LogEvent(eff.Id, "TENANT_CONFIG", "OK", 0, $"companyDb={eff.CompanyDb} hostPort={hanaHostPort} schema={hanaSchema}");
                eligible.Add(eff);
            }
            if (tenantsLoader == null)
            {
                lock (TenantCacheLock)
                {
                    _cachedEligibleTenants = new List<TenantContext>(eligible);
                    _cachedEligibleEnv = activeEnv;
                    _cachedTenantsFileTime = TenantRegistry.LastLoadedFileWriteTime;
                }
            }
            return eligible;
        }

        public static Dictionary<string, object> GetContinuousServiceStatus()
        {
            lock (ContinuousLock)
            {
                int activeW = Volatile.Read(ref _activeHttpWorkers);
                int cfgW = ResolveIntSetting(CentralConfigProvider.GetLoadedConfigIfAvailable()?.ApProcessing?.MaxParallelPostingWorkers, "MaxParallelPostingWorkers", 16, 1, 16);
                double uptimeSec = _serviceStartedUtc.HasValue && _continuousState != "Stopped"
                    ? Math.Max(0, (DateTime.UtcNow - _serviceStartedUtc.Value).TotalSeconds)
                    : 0;
                var persisted = ServiceStateManager.GetState();
                string effectiveState = (_pendingStartAfterDrain && activeW > 0) ? "PendingStart (draining)" : _continuousState;
                return new Dictionary<string, object>
                {
                    ["state"] = effectiveState,
                    ["pendingStart"] = _pendingStartAfterDrain,
                    ["isRunning"] = _continuousTask != null && !_continuousTask.IsCompleted && _continuousState != "Stopped" && _continuousState != "Stopping" && !_pendingStartAfterDrain,
                    ["desiredState"] = persisted?.DesiredState ?? "running",
                    ["isExplicitlyStopped"] = string.Equals(persisted?.DesiredState, "stopped", StringComparison.OrdinalIgnoreCase),
                    ["stoppedBy"] = persisted?.ChangedBy ?? string.Empty,
                    ["stoppedAtUtc"] = persisted != null ? persisted.ChangedAtUtc.ToString("O", CultureInfo.InvariantCulture) : string.Empty,
                    ["stopNote"] = persisted?.Note ?? string.Empty,
                    ["configuredWorkers"] = cfgW,
                    ["lastAutoWorkers"] = _lastAutoWorkers > 0 ? _lastAutoWorkers : cfgW,
                    ["lastAutoWorkersReason"] = _lastAutoWorkersReason ?? "Configured",
                    ["activeWorkers"] = activeW,
                    ["idleWorkers"] = Math.Max(0, cfgW - activeW),
                    ["serviceStartedUtc"] = _serviceStartedUtc?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty,
                    ["uptimeSeconds"] = Math.Round(uptimeSec, 1),
                    ["lastDbPollUtc"] = _lastDbPollUtc?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty,
                    ["lastSapConnectUtc"] = _lastSapConnectUtc?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty,
                    ["lastCompletedPostUtc"] = _lastCompletedPostUtc?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty,
                    ["lastRecoveryAttemptUtc"] = _lastRecoveryAttemptUtc?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty,
                    ["lastError"] = _lastServiceError ?? string.Empty,
                    ["consecutiveFailures"] = _consecutiveFailures,
                    ["postedDocs"] = Interlocked.Read(ref _totalContinuousPosted),
                    ["failedDocs"] = Interlocked.Read(ref _totalContinuousFailed),
                    ["uncertainDocs"] = Interlocked.Read(ref _totalContinuousUncertain),
                    ["loggerQueueDepth"] = PostingLogger.GetQueueDepth(),
                    ["generation"] = _continuousGeneration
                };
            }
        }

        public static void WakeContinuousLoop()
        {
            try { _continuousWake.Set(); } catch { }
        }

        public static bool AutoResumeIfNotStopped(string customStateFilePath = null)
        {
            if (ServiceStateManager.IsStopped(customStateFilePath))
            {
                TenXLogger.Info("Hangfire", "-", "-", "-", "AUTO_RESUME_SKIPPED",
                    "Service desiredState is 'stopped'; skipping auto-resume.");
                return false;
            }
            StartContinuousService("SystemStartup", "Auto-resumed continuous AP posting at startup", persistState: false);
            return true;
        }

        public static Dictionary<string, object> StartContinuousService(string operatorName = "Operator", string reason = "Started continuous AP posting", bool persistState = true)
        {
            lock (ContinuousLock)
            {
                if (persistState)
                {
                    ServiceStateManager.SetState("running", operatorName ?? "Operator", reason ?? "Started");
                }
                if (_continuousTask != null && !_continuousTask.IsCompleted && _continuousState != "Stopping" && _continuousState != "Stopped")
                {
                    WakeContinuousLoop();
                    return GetContinuousServiceStatus();
                }

                // Never start a second worker generation while old HTTP posts are still draining;
                // queue a pending start that fires automatically once inFlight reaches 0 (unless Stop cancels it).
                if (Volatile.Read(ref _activeHttpWorkers) > 0)
                {
                    _pendingStartAfterDrain = true;
                    _continuousState = "PendingStart (draining)";
                    StartPendingStartWaiter(operatorName ?? "Operator", reason ?? "Started after drain", persistState, isRestart: false);
                    return GetContinuousServiceStatus();
                }
                _pendingStartAfterDrain = false;

                _continuousCts?.Dispose();
                _continuousCts = new CancellationTokenSource();
                var ct = _continuousCts.Token;
                int gen = ++_continuousGeneration;
                _continuousState = "Starting";
                _serviceStartedUtc = DateTime.UtcNow;
                _consecutiveFailures = 0;
                _lastServiceError = string.Empty;
                _continuousWake.Reset();

                int cfgW = ResolveIntSetting(CentralConfigProvider.GetLoadedConfigIfAvailable()?.ApProcessing?.MaxParallelPostingWorkers, "MaxParallelPostingWorkers", 16, 1, 16);
                TenXLogger.Info("APInvoiceSync", "-", "-", "-", "SERVICE_STARTING", $"Operator={operatorName}|Gen={gen}|Workers={cfgW}");
                PostingLogger.LogEvent("-", "SERVICE_START", "OK", 0, $"operator={operatorName} gen={gen} workers={cfgW}");

                _continuousTask = Task.Factory.StartNew(() => RunContinuousLoop(gen, ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                try { if (persistState) EmailNotificationService.NotifyServiceState("Started", operatorName ?? "Operator", 0); } catch { }
                return GetContinuousServiceStatus();
            }
        }

        public static Dictionary<string, object> StopContinuousService(string operatorName = "Operator", string reason = "Stopped continuous AP posting", bool persistState = true, int waitMs = 2000)
        {
            Task runningTask;
            lock (ContinuousLock)
            {
                _pendingStartAfterDrain = false;
                if (persistState)
                {
                    ServiceStateManager.SetState("stopped", operatorName ?? "Operator", reason ?? "Stopped");
                }
                if (_continuousTask == null || _continuousTask.IsCompleted)
                {
                    _continuousState = "Stopped";
                    return GetContinuousServiceStatus();
                }
                _continuousState = "Stopping";
                try { _continuousCts?.Cancel(); } catch { }
                WakeContinuousLoop();
                runningTask = _continuousTask;
            }
            if (runningTask != null && waitMs > 0)
            {
                PostingLogger.LogEvent("-", "DRAIN_START", "OK", 0, $"inFlight={Volatile.Read(ref _activeHttpWorkers)} waitMs={waitMs}");
                var swDrain = Stopwatch.StartNew();
                while (swDrain.ElapsedMilliseconds < waitMs)
                {
                    if (EvaluateDrainCompleted(runningTask.IsCompleted, Volatile.Read(ref _activeHttpWorkers)))
                        break;
                    try { runningTask.Wait(Math.Min(150, Math.Max(1, waitMs - (int)swDrain.ElapsedMilliseconds))); } catch { }
                    if (runningTask.IsCompleted && Volatile.Read(ref _activeHttpWorkers) > 0)
                        Thread.Sleep(50);
                }
                int remInFlight = Volatile.Read(ref _activeHttpWorkers);
                bool drainCompleted = EvaluateDrainCompleted(runningTask.IsCompleted, remInFlight);
                PostingLogger.LogEvent("-", "DRAIN_END", drainCompleted ? "OK" : "WARN", 0, $"completed={drainCompleted} inFlight={remInFlight}");
                if (drainCompleted)
                {
                    lock (ContinuousLock)
                    {
                        if (_continuousState == "Stopping") _continuousState = "Stopped";
                    }
                }
            }
            PostingLogger.Flush(2000);
            TenXLogger.Info("APInvoiceSync", "-", "-", "-", "SERVICE_STOPPED", $"Operator={operatorName}");
            PostingLogger.LogEvent("-", "SERVICE_STOP", "OK", 0, $"operator={operatorName}");
            try { if (persistState) EmailNotificationService.NotifyServiceState("Stopped", operatorName ?? "Operator", 0); } catch { }
            return GetContinuousServiceStatus();
        }

        private static int _lastAutoWorkers = 0;
        private static string _lastAutoWorkersReason = "Configured";

        internal static int ResolveAutoWorkerCount(int pendingDocs, double avgLines, int maxConfiguredWorkers, Models.EmailSettingsConfig cfg)
        {
            int cap = Math.Max(1, Math.Min(16, maxConfiguredWorkers));
            if (cfg == null || !cfg.AutoWorkersEnabled)
                return cap;

            bool useEight = pendingDocs <= cfg.AutoWorkersPendingThreshold || avgLines <= cfg.AutoWorkersAvgLinesThreshold;
            return useEight ? Math.Min(8, cap) : Math.Min(16, cap);
        }

        private static int ResolveAutoWorkersForRun(TenantContext tenant, int maxConfiguredWorkers, int cmdTimeout)
        {
            var cfg = EmailNotificationService.LoadConfig();
            if (cfg == null || !cfg.AutoWorkersEnabled)
            {
                _lastAutoWorkers = maxConfiguredWorkers;
                _lastAutoWorkersReason = $"AutoWorkers=OFF ({maxConfiguredWorkers}W)";
                return maxConfiguredWorkers;
            }
            try
            {
                using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                {
                    conn.Open();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandTimeout = cmdTimeout;
                        cmd.CommandText =
                            $"SELECT COUNT(*) AS \"PendingDocs\", " +
                            $"COALESCE(AVG(CAST((SELECT COUNT(*) FROM \"PDN1\" P WHERE P.\"DocEntry\" = D.\"U_SRCDE\") AS DOUBLE)), 0) AS \"AvgLines\" " +
                            $"FROM \"{TblDtl}\" D WHERE D.\"U_DOCSTS\" IN ('CAPTURED', 'QUEUED')";
                        using (var rdr = cmd.ExecuteReader())
                        {
                            if (rdr.Read())
                            {
                                int pending = rdr["PendingDocs"] == null || rdr["PendingDocs"] == DBNull.Value ? 0 : Convert.ToInt32(rdr["PendingDocs"], CultureInfo.InvariantCulture);
                                double avgLines = rdr["AvgLines"] == null || rdr["AvgLines"] == DBNull.Value ? 0.0 : Convert.ToDouble(rdr["AvgLines"], CultureInfo.InvariantCulture);
                                int chosen = ResolveAutoWorkerCount(pending, avgLines, maxConfiguredWorkers, cfg);
                                _lastAutoWorkers = chosen;
                                _lastAutoWorkersReason = $"pending={pending}, avgLines={avgLines:F1} -> {chosen}W";
                                PostingLogger.LogEvent(tenant.Id, "AUTO_WORKERS", "OK", 0, $"workers={chosen} pending={pending} avgLines={avgLines:F1}");
                                return chosen;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                TenXLogger.Warn("APInvoiceSync", "-", tenant?.Id ?? "-", "-", "AUTO_WORKERS_FALLBACK", ex.Message);
            }
            int fb = Math.Min(8, Math.Max(1, maxConfiguredWorkers));
            _lastAutoWorkers = fb;
            _lastAutoWorkersReason = $"Query fallback -> {fb}W";
            return fb;
        }

        internal static bool EvaluateDrainCompleted(bool taskCompleted, int inFlight) => taskCompleted && inFlight <= 0;

        internal static int ComputeEffectiveWorkerSlots(int configuredWorkers, int currentInFlight) => Math.Max(0, configuredWorkers - Math.Max(0, currentInFlight));

        private static bool _pendingStartAfterDrain = false;
        private static int _drainWaiterActive = 0;

        private static void StartPendingStartWaiter(string operatorName, string reason, bool persistState, bool isRestart)
        {
            if (Interlocked.CompareExchange(ref _drainWaiterActive, 1, 0) != 0)
                return;

            Task.Run(() =>
            {
                try
                {
                    int drainWaitMs = Math.Max(5000, Math.Min(300000, GetServiceLayerTimeoutMs() + 10000));
                    var sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < drainWaitMs)
                    {
                        lock (ContinuousLock)
                        {
                            if (!_pendingStartAfterDrain) return;
                        }
                        Task runningTask;
                        lock (ContinuousLock) { runningTask = _continuousTask; }
                        if (EvaluateDrainCompleted(runningTask == null || runningTask.IsCompleted, Volatile.Read(ref _activeHttpWorkers)))
                            break;
                        Thread.Sleep(100);
                    }

                    lock (ContinuousLock)
                    {
                        if (!_pendingStartAfterDrain) return;
                        if (Volatile.Read(ref _activeHttpWorkers) > 0) return;
                        _pendingStartAfterDrain = false;
                        if (isRestart)
                        {
                            _consecutiveFailures = 0;
                            _lastRecoveryAttemptUtc = DateTime.UtcNow;
                            _lastServiceError = string.Empty;
                            _continuousState = "Stopped";
                        }
                    }

                    if (isRestart)
                    {
                        CachedSlConfigs.Clear();
                        LogoutAllSessions(5000);
                        TenXLogger.Info("APInvoiceSync", "-", "-", "-", "SERVICE_RECOVERED", $"Operator={operatorName}");
                        PostingLogger.LogEvent("-", "SERVICE_RESTART", "OK", 0, $"operator={operatorName}");
                    }
                    StartContinuousService(operatorName, reason, persistState);
                }
                finally
                {
                    Interlocked.Exchange(ref _drainWaiterActive, 0);
                    Interlocked.Exchange(ref _restartInFlight, 0);
                }
            });
        }

        internal static int ActiveHttpWorkersForTest
        {
            get => Volatile.Read(ref _activeHttpWorkers);
            set => Interlocked.Exchange(ref _activeHttpWorkers, value);
        }

        public static Dictionary<string, object> RestartContinuousServiceAsync(string operatorName = "Operator", string reason = "Restarted continuous AP posting")
        {
            if (Interlocked.CompareExchange(ref _restartInFlight, 1, 0) != 0)
            {
                return GetContinuousServiceStatus();
            }

            StopContinuousService(operatorName, reason + " (draining)", persistState: false, waitMs: 0);
            lock (ContinuousLock)
            {
                _pendingStartAfterDrain = true;
                if (Volatile.Read(ref _activeHttpWorkers) > 0)
                    _continuousState = "PendingStart (draining)";
            }
            StartPendingStartWaiter(operatorName, reason, persistState: true, isRestart: true);
            return GetContinuousServiceStatus();
        }

        public static Dictionary<string, object> RestartContinuousService(string operatorName = "Operator", string reason = "Restarted continuous AP posting")
        {
            if (Interlocked.CompareExchange(ref _restartInFlight, 1, 0) != 0)
            {
                return GetContinuousServiceStatus();
            }
            try
            {
                int drainWaitMs = Math.Max(5000, Math.Min(300000, GetServiceLayerTimeoutMs() + 10000));
                StopContinuousService(operatorName, reason + " (draining)", persistState: false, waitMs: drainWaitMs);
                if (Volatile.Read(ref _activeHttpWorkers) > 0)
                {
                    return GetContinuousServiceStatus();
                }
                CachedSlConfigs.Clear();
                LogoutAllSessions(5000);
                lock (ContinuousLock)
                {
                    _consecutiveFailures = 0;
                    _lastRecoveryAttemptUtc = DateTime.UtcNow;
                    _lastServiceError = string.Empty;
                    _continuousState = "Stopped";
                }
                TenXLogger.Info("APInvoiceSync", "-", "-", "-", "SERVICE_RECOVERED", $"Operator={operatorName}");
                PostingLogger.LogEvent("-", "SERVICE_RESTART", "OK", 0, $"operator={operatorName}");
                return StartContinuousService(operatorName, reason, persistState: true);
            }
            finally
            {
                Interlocked.Exchange(ref _restartInFlight, 0);
            }
        }

        private static void RunContinuousLoop(int gen, CancellationToken ct)
        {
            int idlePollMs = ContinuousIdlePollMsOverride ?? ResolveIntSetting(null, "ContinuousIdlePollMs", 5000, 250, 60000);
            try
            {
                lock (ContinuousLock)
                {
                    if (_continuousGeneration == gen && _continuousState != "Stopping")
                        _continuousState = "Running";
                }

                while (!ct.IsCancellationRequested && !AppDomain.CurrentDomain.IsFinalizingForUnload() && !Environment.HasShutdownStarted)
                {
                    if (ServiceStateManager.IsStopped())
                    {
                        break;
                    }

                    bool hadWork = false;
                    bool hadError = false;
                    string errText = string.Empty;

                    try
                    {
                        lock (ContinuousLock) { _lastDbPollUtc = DateTime.UtcNow; }
                        var eligible = ResolvePostingTenantsForActiveEnvironment();
                        if ((eligible == null || eligible.Count == 0) && ContinuousCycleRunnerOverride != null)
                        {
                            string cycleRes = ContinuousCycleRunnerOverride(null, ct) ?? string.Empty;
                            if (cycleRes.IndexOf("Idle (0 claimed headers)", StringComparison.OrdinalIgnoreCase) < 0 &&
                                cycleRes.IndexOf("POSTING_SKIP", StringComparison.OrdinalIgnoreCase) < 0 &&
                                cycleRes.IndexOf("LOGIN_FAILED", StringComparison.OrdinalIgnoreCase) < 0 &&
                                cycleRes.IndexOf("Aborted", StringComparison.OrdinalIgnoreCase) < 0)
                            {
                                hadWork = true;
                            }
                        }
                        else if (eligible == null || eligible.Count == 0)
                        {
                            lock (ContinuousLock)
                            {
                                if (_continuousGeneration == gen && _continuousState != "Stopping")
                                {
                                    _continuousState = "Degraded";
                                    _lastServiceError = "No eligible enabled tenants configured.";
                                }
                            }
                            hadError = true;
                        }
                        else
                        {
                            foreach (var t in eligible)
                            {
                                if (ct.IsCancellationRequested || ServiceStateManager.IsStopped()) break;
                                string cycleRes;
                                if (ContinuousCycleRunnerOverride != null)
                                {
                                    cycleRes = ContinuousCycleRunnerOverride(t, ct) ?? string.Empty;
                                }
                                else if (Interlocked.CompareExchange(ref _postingRunInFlight, 1, 0) == 0)
                                {
                                    try
                                    {
                                        using (TenXLogger.BeginDatabaseScope(t.CompanyDb))
                                        {
                                            cycleRes = new BackgroundApPostingService(t).ProcessTenant(t, ct) ?? string.Empty;
                                        }
                                    }
                                    finally
                                    {
                                        Interlocked.Exchange(ref _postingRunInFlight, 0);
                                    }
                                }
                                else
                                {
                                    cycleRes = "POSTING_SKIP reason=running";
                                    if ((DateTime.UtcNow - _lastIdleReasonLogUtc).TotalSeconds >= 60)
                                    {
                                        _lastIdleReasonLogUtc = DateTime.UtcNow;
                                        PostingLogger.LogEvent(t.Id, "IDLE_REASON", "SKIP", 0, $"reason=running gen={gen} inFlight={Volatile.Read(ref _activeHttpWorkers)}");
                                    }
                                }

                                if (cycleRes.IndexOf("Idle (0 claimed headers)", StringComparison.OrdinalIgnoreCase) < 0 &&
                                    cycleRes.IndexOf("POSTING_SKIP", StringComparison.OrdinalIgnoreCase) < 0 &&
                                    cycleRes.IndexOf("LOGIN_FAILED", StringComparison.OrdinalIgnoreCase) < 0 &&
                                    cycleRes.IndexOf("Aborted", StringComparison.OrdinalIgnoreCase) < 0)
                                {
                                    hadWork = true;
                                }
                                if (cycleRes.IndexOf("LOGIN_FAILED", StringComparison.OrdinalIgnoreCase) >= 0)
                                {
                                    hadError = true;
                                    errText = cycleRes;
                                }
                            }
                        }

                        if (!hadError)
                        {
                            lock (ContinuousLock)
                            {
                                _consecutiveFailures = 0;
                                _lastServiceError = string.Empty;
                                if (_continuousGeneration == gen && _continuousState != "Stopping")
                                    _continuousState = hadWork ? "Running" : "Idle";
                            }
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception exLoop)
                    {
                        hadError = true;
                        errText = TenXLogger.Redact(exLoop.Message);
                        TenXLogger.Error("APInvoiceSync", "-", "-", "-", "CONTINUOUS_LOOP_ERROR", errText, exLoop);
                        PostingLogger.LogError("-", "CONTINUOUS_LOOP", "-", "UNEXPECTED", "", errText, exLoop);
                    }

                    if (hadError)
                    {
                        int backoffMs;
                        lock (ContinuousLock)
                        {
                            _consecutiveFailures++;
                            _lastRecoveryAttemptUtc = DateTime.UtcNow;
                            _lastServiceError = errText;
                            if (_continuousGeneration == gen && _continuousState != "Stopping")
                                _continuousState = _consecutiveFailures >= 3 ? "Degraded" : "Recovering";
                            backoffMs = ContinuousIdlePollMsOverride.HasValue
                                ? Math.Min(ContinuousIdlePollMsOverride.Value, 500)
                                : Math.Min(30000, 2000 * (1 << Math.Min(4, _consecutiveFailures - 1)));
                        }
                        CachedSlConfigs.Clear();
                        _continuousWake.Reset();
                        try { _continuousWake.Wait(backoffMs, ct); } catch (OperationCanceledException) { break; }
                        continue;
                    }

                    if (!hadWork)
                    {
                        _continuousWake.Reset();
                        try { _continuousWake.Wait(idlePollMs, ct); } catch (OperationCanceledException) { break; }
                    }
                    else
                    {
                        try { ct.WaitHandle.WaitOne(200); } catch { break; }
                    }
                }
            }
            finally
            {
                PostingLogger.Flush(2000);
                lock (ContinuousLock)
                {
                    if (_continuousGeneration == gen)
                    {
                        _continuousState = "Stopped";
                    }
                }
            }
        }

        [Hangfire.DisableConcurrentExecution(timeoutInSeconds: 0)]
        [Hangfire.AutomaticRetry(Attempts = 0)]
        public string RunActiveEnvironmentCycle()
        {
            return RunActiveEnvironmentCycleWithTrigger("schedule", null);
        }

        internal string RunActiveEnvironmentCycleWithTrigger(string trigger, bool? storageReadyOverride = null)
        {
            string trig = string.IsNullOrWhiteSpace(trigger) ? "schedule" : trigger.Trim();

            if (storageReadyOverride.HasValue && !storageReadyOverride.Value)
            {
                PostingLogger.LogEvent("-", "RUN_SKIP", "SKIP", 0, "reason=storage_not_ready");
                PostingLogger.LogEvent("-", "FIRST_BLOCKER", "FAIL", 0, "reason=storage_not_ready");
                return "POSTING_SKIP reason=storage_not_ready";
            }

            bool continuousActive;
            lock (ContinuousLock)
            {
                continuousActive = _continuousTask != null && !_continuousTask.IsCompleted && _continuousState != "Stopped" && _continuousState != "Stopping";
            }
            if (continuousActive)
            {
                WakeContinuousLoop();
                return "POSTING_SKIP reason=continuous_loop_active";
            }

            if (Interlocked.CompareExchange(ref _postingRunInFlight, 1, 0) != 0)
            {
                TenXLogger.Warn("APInvoiceSync", "-", "-", "-", "POSTING_SKIP", "POSTING_SKIP reason=running");
                return "POSTING_SKIP reason=running";
            }
            try
            {
                var activeCfg = CentralConfigProvider.GetActiveConfig();
                bool cfgPostOn = ResolveBoolSetting(activeCfg?.ApProcessing?.PostingEnabled, "Posting:Enabled", false);
                string dbConn = ConfigurationManager.ConnectionStrings["DBEntities"]?.ConnectionString;
                bool isPaused = (!string.IsNullOrWhiteSpace(dbConn) && SyncControlService.IsPaused(dbConn)) || ServiceStateManager.IsStopped();
                PostingLogger.UpdateFlags(cfgPostOn, isPaused);

                if (isPaused)
                {
                    TenXLogger.Warn("APInvoiceSync", "-", "-", "-", "POSTING_BLOCKER", "POSTING_BLOCKER reason=Paused");
                    TenXLogger.Warn("APInvoiceSync", "-", "-", "-", "JOB_PAUSED", "Background AP Posting SKIPPED - paused/stopped by operator.");
                    PostingLogger.LogEvent("-", "RUN_SKIP", "SKIP", 0, "reason=paused");
                    PostingLogger.LogEvent("-", "FIRST_BLOCKER", "FAIL", 0, "reason=paused");
                    return "Paused";
                }

                var eligible = ResolvePostingTenantsForActiveEnvironment();
                if (eligible.Count == 0)
                {
                    TenXLogger.Warn("APInvoiceSync", "-", "-", "-", "POSTING_BLOCKER", "POSTING_BLOCKER reason=TENANT_CONFIG_INCOMPLETE");
                    PostingLogger.LogEvent("-", "RUN_SKIP", "SKIP", 0, "reason=tenant_config_incomplete");
                    PostingLogger.LogEvent("-", "FIRST_BLOCKER", "FAIL", 0, "reason=tenant_config_incomplete");
                    return "No eligible enabled tenants configured in tenants.config for active environment.";
                }

                if (eligible.Count == 1)
                {
                    var t = eligible[0];
                    try
                    {
                        using (TenXLogger.BeginDatabaseScope(t.CompanyDb))
                        {
                            return ProcessTenant(t, CancellationToken.None);
                        }
                    }
                    catch (Exception ex)
                    {
                        TenXLogger.Error("APInvoiceSync", "-", t.Id, t.CompanyDb, "TENANT_POST_FAIL",
                            $"Tenant={t.Id}|Error={TenXLogger.Redact(ex.Message)}", ex);
                        return $"Tenant={t.Id}: Failed ({TenXLogger.Redact(ex.Message)})";
                    }
                }

                // Parallel tenant execution when multiple enabled tenants exist
                var tasks = eligible.Select(t => Task.Run(() =>
                {
                    try
                    {
                        using (TenXLogger.BeginDatabaseScope(t.CompanyDb))
                        {
                            return ProcessTenant(t, CancellationToken.None);
                        }
                    }
                    catch (Exception ex)
                    {
                        TenXLogger.Error("APInvoiceSync", "-", t.Id, t.CompanyDb, "TENANT_POST_FAIL",
                            $"Tenant={t.Id}|Error={TenXLogger.Redact(ex.Message)}", ex);
                        return $"Tenant={t.Id}: Failed ({TenXLogger.Redact(ex.Message)})";
                    }
                })).ToArray();
                Task.WaitAll(tasks);
                return string.Join(" | ", tasks.Select(x => x.Result));
            }
            finally
            {
                Interlocked.Exchange(ref _postingRunInFlight, 0);
            }
        }

        public string SyncAllIncomingDocuments()
        {
            return SyncAllIncomingDocuments(CancellationToken.None);
        }

        public string SyncAllIncomingDocuments(CancellationToken cancellationToken)
        {
            LastException = null;
            LastFailureStage = null;

            if (_tenant != null)
            {
                using (TenXLogger.BeginDatabaseScope(_tenant.CompanyDb))
                {
                    return ProcessTenant(_tenant, cancellationToken);
                }
            }

            var tenants = ResolvePostingTenantsForActiveEnvironment();
            if (tenants == null || tenants.Count == 0)
            {
                return "No eligible enabled tenants configured in tenants.config for Background AP Posting.";
            }

            var summaries = new List<string>();
            foreach (var t in tenants)
            {
                if (cancellationToken.IsCancellationRequested) break;
                try
                {
                    using (TenXLogger.BeginDatabaseScope(t.CompanyDb))
                    {
                        summaries.Add(ProcessTenant(t, cancellationToken));
                    }
                }
                catch (Exception ex)
                {
                    TenXLogger.Error("APInvoiceSync", "-", t.Id, t.CompanyDb, "TENANT_POST_FAIL",
                        $"Tenant={t.Id}|Error={TenXLogger.Redact(ex.Message)}", ex);
                    summaries.Add($"Tenant={t.Id}: Failed ({TenXLogger.Redact(ex.Message)})");
                }
            }
            return string.Join(" | ", summaries);
        }

        private string ProcessTenant(TenantContext tenant, CancellationToken cancellationToken)
        {
            string tenantId = string.IsNullOrWhiteSpace(tenant.Id) ? "DEFAULT" : tenant.Id;
            string companyDb = string.IsNullOrWhiteSpace(tenant.CompanyDb) ? "-" : tenant.CompanyDb;
            string tenantPoolKey = $"{companyDb}|{NormalizeServiceLayerBaseUrl(tenant.ServiceLayerUrl ?? string.Empty)}";
            string execId = "BG-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 6).ToUpperInvariant();
            DateTime execStartUtc = DateTime.UtcNow;
            string serviceInstance = BuildHangfireOwnerId();
            string execStatus = "RUNNING";

            var totalSw = Stopwatch.StartNew();
            int dbCalls = 0;
            long totalDbMs = 0;
            long totalNotifyMs = 0;
            long loginMs = 0;
            long postAndSaveMs = 0;
            int claimedHeadersCount = 0;
            int readyDocsCount = 0;
            int earlyDocsTotal = 0;
            int invalidPayloadCount = 0;
            int processedCnt = 0;
            int okCnt = 0;
            int failCnt = 0;
            int unpostedCount = 0;
            int workerCount = 0;
            int maxWorkers = 16;
            int maxConcurrentHttp = 0;
            long postMsSum = 0;
            long maxPostMs = 0;
            string slowestDocRef = "-";
            long dupCheckMsSum = 0;
            long slPostMsSum = 0;
            long sweeperMs = 0;
            int uncertainCnt = 0;
            int activeWorkers = 0;
            int queuedRemaining = 0;
            var slCfg = new SlConfig();
            var workerSessions = new ConcurrentQueue<string>();
            var sessionPool = TenantSessionPools.GetOrAdd(tenantPoolKey, _ => new ConcurrentQueue<string>());

            string envName = CentralConfigProvider.GetLoadedConfigIfAvailable()?.EnvKey ?? "TEST";
            LastAttemptUtc = execStartUtc;
            LastAttemptError = string.Empty;

            if (!string.IsNullOrWhiteSpace(tenantId) &&
                (string.Equals(tenantId, "TEST", StringComparison.OrdinalIgnoreCase) || string.Equals(tenantId, "LIVE", StringComparison.OrdinalIgnoreCase)) &&
                !string.Equals(tenantId, envName, StringComparison.OrdinalIgnoreCase))
            {
                execStatus = "ENV_ISOLATION_SKIPPED";
                TenXLogger.Warn("APInvoiceSync", execId, tenantId, companyDb, "ENV_ISOLATION_SKIP",
                    $"Refusing to process '{tenantId}' while active environment is '{envName}'.");
                return $"Tenant={tenantId}: Skipped (active environment is {envName})";
            }

            TenXLogger.Info("APInvoiceSync", execId, tenantId, companyDb, "JOB_EXEC_START",
                $"ExecId={execId}|Env={envName}|StartUtc={execStartUtc:O}|Tenant={tenantId}|CompanyDb={companyDb}|ServiceInstance={serviceInstance}");

            try
            {
                var centralCfg = CentralConfigProvider.GetActiveConfig();
                envName = string.IsNullOrWhiteSpace(centralCfg?.EnvKey) ? envName : centralCfg.EnvKey;
                bool postingEnabled = ResolveBoolSetting(centralCfg?.ApProcessing?.PostingEnabled, "Posting:Enabled", false);
                bool postingDryRun = ResolveBoolSetting(centralCfg?.ApProcessing?.PostingDryRun, "Posting:DryRun", false);
                bool notifyPerDoc = ResolveBoolSetting(centralCfg?.ApProcessing?.NotifyPerDocument, "NotifyPerDocument", false);
                bool preferNoContent = ResolveBoolSetting(centralCfg?.ApProcessing?.PostPreferNoContent, "PostPreferNoContent", false);
                bool preWarmSessions = ResolveBoolSetting(centralCfg?.ApProcessing?.PreWarmSessions, "PreWarmSessions", true);
                int loginStaggerMs = ResolveIntSetting(centralCfg?.ApProcessing?.LoginStaggerMs, "LoginStaggerMs", 400, 0, 10000);
                if (!postingEnabled && !postingDryRun)
                {
                    execStatus = "DISABLED_BY_CONFIG";
                    TenXLogger.Info("APInvoiceSync", execId, tenantId, companyDb, "POSTING_BLOCKER", "POSTING_BLOCKER reason=Posting:Enabled=false");
                    TenXLogger.Info("APInvoiceSync", execId, tenantId, companyDb, "POSTING_DISABLED_BY_CONFIG",
                        $"Env={envName}|Posting:Enabled=false — skipping background AP posting (cutover guard).");
                    PostingLogger.UpdateFlags(false, false);
                    PostingLogger.LogEvent(tenantId, "RUN_SKIP", "INFO", totalSw.ElapsedMilliseconds, "reason=posting_disabled flag=Posting:Enabled=false");
                    PostingLogger.LogEvent(tenantId, "FIRST_BLOCKER", "INFO", 0, "reason=Posting:Enabled=false");
                    return $"Tenant={tenantId}: Posting:Enabled=false (skipped)";
                }

                if (string.IsNullOrWhiteSpace(tenant.HanaConnection))
                {
                    execStatus = "CONFIG_ERROR";
                    LastFailureStage = "CONFIG";
                    LastException = new InvalidOperationException($"Tenant '{tenantId}' is missing HanaConnection.");
                    TenXLogger.Error("APInvoiceSync", execId, tenantId, companyDb, "BGPOST_CONFIG_ERROR", LastException.Message);
                    PostingLogger.LogEvent(tenantId, "TENANT_CONFIG", "FAIL", 0, "missing HanaConnection");
                    PostingLogger.LogError(tenantId, "TENANT_CONFIG", "-", "CONFIG", "", LastException.Message, LastException);
                    PostingLogger.LogEvent(tenantId, "FIRST_BLOCKER", "FAIL", 0, "reason=tenant_config_incomplete");
                    return $"Tenant={tenantId}: Missing HanaConnection";
                }

                int cmdTimeout = GetHanaCommandTimeoutSeconds();
                if (!BackgroundTablesExist(tenant, execId, tenantId, companyDb, cmdTimeout, ref dbCalls, ref totalDbMs))
                {
                    execStatus = "MISSING_TABLES";
                    PostingLogger.LogEvent(tenantId, "HANA_OBJECTS_CHECK", "FAIL", totalDbMs, "missing @TNX_BGPOST/@TNX_BGPOST1");
                    PostingLogger.LogError(tenantId, "HANA_OBJECTS_CHECK", "-", "SCHEMA", "", $"@TNX_BGPOST/@TNX_BGPOST1 not present for tenant '{tenantId}'");
                    PostingLogger.LogEvent(tenantId, "FIRST_BLOCKER", "FAIL", 0, "reason=missing_tables");
                    return $"Tenant={tenantId}: @TNX_BGPOST/@TNX_BGPOST1 not present";
                }
                if (!EnsureProceduresExist(tenant, execId, tenantId, companyDb, cmdTimeout, ref dbCalls, ref totalDbMs))
                {
                    execStatus = "MISSING_PROCEDURES";
                    LastFailureStage = "PROCEDURES";
                    LastAttemptError = $"Missing required HANA procedures ({ProcClaimPrepare}/{ProcSaveOne}/{ProcHdrRefresh})";
                    LastException = new InvalidOperationException($"Required HANA procedures ({ProcClaimPrepare}/{ProcSaveOne}/{ProcHdrRefresh}) are missing for tenant '{tenantId}'.");
                    PostingLogger.LogEvent(tenantId, "HANA_OBJECTS_CHECK", "FAIL", totalDbMs, "missing HANA procedures");
                    PostingLogger.LogError(tenantId, "HANA_OBJECTS_CHECK", "-", "SCHEMA", "", LastAttemptError, LastException);
                    PostingLogger.LogEvent(tenantId, "FIRST_BLOCKER", "FAIL", 0, "reason=missing_procedures");
                    return $"Tenant={tenantId}: Missing required HANA procedures";
                }
                if (!CheckRequiredPostingSchemaColumns(tenant, envName, cmdTimeout, out string missingCol, out string missingTbl, out string activeSchema))
                {
                    execStatus = "MISSING_SCHEMA_COLUMN";
                    LastAttemptError = $"POSTING_SCHEMA missing column={missingCol} table={missingTbl} schema={activeSchema} env={envName}";
                    TenXLogger.Error("APInvoiceSync", execId, tenantId, companyDb, "POSTING_SCHEMA",
                        $"POSTING_SCHEMA missing column={missingCol} table={missingTbl} schema={activeSchema} env={envName}");
                    PostingLogger.LogEvent(tenantId, "HANA_SCHEMA_CHECK", "FAIL", totalDbMs, $"missing={missingCol} table={missingTbl}");
                    PostingLogger.LogError(tenantId, "HANA_SCHEMA_CHECK", "-", "SCHEMA", "", LastAttemptError);
                    PostingLogger.LogEvent(tenantId, "FIRST_BLOCKER", "FAIL", 0, "reason=missing_schema_column");
                    return $"Tenant={tenantId}: Skipped (missing column {missingCol} on {missingTbl} in {activeSchema})";
                }
                // Sweeper runs independently on UncertainSweeperTimer (2m) outside the posting hot path.
                workerCount = ResolveAutoWorkersForRun(tenant, workerCount, cmdTimeout);

                int staleRecoveryMins = ResolveIntSetting(centralCfg?.ApProcessing?.StalePostingRecoveryMinutes, "StalePostingRecoveryMinutes", 30, 0, 1440);
                if (staleRecoveryMins < 5) staleRecoveryMins = 30;
                int minStaleFromTimeout = (int)Math.Ceiling(GetServiceLayerTimeoutMs() / 60000.0) + 5;
                if (staleRecoveryMins < minStaleFromTimeout) staleRecoveryMins = minStaleFromTimeout;

                int configuredMaxWorkers = ResolveIntSetting(centralCfg?.ApProcessing?.MaxParallelPostingWorkers, "MaxParallelPostingWorkers", 16, 1, 16);
                maxWorkers = configuredMaxWorkers;
                int hfWorkerCount = Math.Max(1, Math.Min(20, centralCfg?.Workers?.ConfiguredWorkerCount ?? ResolveIntSetting(null, "HangfireWorkerCount", 4, 1, 20)));
                int targetConnLimit = Math.Max(100, maxWorkers * 2 + 16);
                if (ServicePointManager.DefaultConnectionLimit < targetConnLimit)
                    ServicePointManager.DefaultConnectionLimit = targetConnLimit;

                ThreadPool.GetMinThreads(out int minWorkerThreads, out int minIoThreads);
                int targetMinThreads = Math.Max(32, maxWorkers * 2 + 8);
                if (minWorkerThreads < targetMinThreads || minIoThreads < targetMinThreads)
                {
                    ThreadPool.SetMinThreads(Math.Max(minWorkerThreads, targetMinThreads), Math.Max(minIoThreads, targetMinThreads));
                }

                TenXLogger.Info("APInvoiceSync", execId, tenantId, companyDb, "BGAP_WORKERS",
                    $"[BGAP_WORKERS] ConfiguredMaxWorkers={configuredMaxWorkers}|EffectiveMaxWorkers={maxWorkers}|HangfireWorkerCount={hfWorkerCount}|ModuleConcurrencyLimit=16|ServiceLayerConnectionLimit={ServicePointManager.DefaultConnectionLimit}");

                if (postingDryRun)
                {
                    var dryGrpos = new List<string>();
                    using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                    {
                        conn.Open();
                        using (var cmd = conn.CreateCommand())
                        {
                            cmd.CommandText =
                                $"SELECT H.\"DocEntry\", C.\"LineId\", COALESCE(C.\"U_SRCDE\", 0) AS \"U_SRCDE\", COALESCE(C.\"U_SRCDN\", '') AS \"U_SRCDN\" " +
                                $"FROM \"{TblDtl}\" C INNER JOIN \"{TblHdr}\" H ON H.\"DocEntry\" = C.\"DocEntry\" " +
                                $"WHERE H.\"U_STATUS\" = 'Open' AND H.\"U_PRCSTS\" = 'QUEUED_FOR_SERVICE' " +
                                $"AND C.\"U_DOCSTS\" IN ('CAPTURED','QUEUED') AND COALESCE(C.\"U_RESDE\", '') = '' " +
                                $"ORDER BY H.\"DocEntry\" ASC, C.\"LineId\" ASC";
                            cmd.CommandTimeout = cmdTimeout;
                            using (var rdr = cmd.ExecuteReader())
                            {
                                while (rdr.Read())
                                {
                                    dryGrpos.Add($"{GetInt(rdr, "DocEntry")}:{GetInt(rdr, "LineId")}->GRPO {GetInt(rdr, "U_SRCDE")} ({GetStr(rdr, "U_SRCDN")})");
                                }
                            }
                        }
                    }
                    execStatus = "DRY_RUN";
                    TenXLogger.Info("APInvoiceSync", execId, tenantId, companyDb, "DRY_RUN_WOULD_POST",
                        $"Posting:DryRun=true|ReadOnly=true|Count={dryGrpos.Count}|Items={string.Join(",", dryGrpos.Take(25))}");
                    return $"Tenant={tenantId}: DryRun (WouldPost={dryGrpos.Count})";
                }

                if (HasActiveForeignOwnerClaim(tenant, cmdTimeout, staleRecoveryMins, out int foreignDocEntry, out string foreignOwner))
                {
                    execStatus = "FOREIGN_OWNER_ACTIVE";
                    string ownerMsg = string.Equals(foreignOwner, "CHECK_FAILED", StringComparison.OrdinalIgnoreCase)
                        ? "Refusing to run: foreign owner check failed against HANA."
                        : $"Refusing to run: active non-Hangfire claim detected on DocEntry={foreignDocEntry}, Owner='{foreignOwner}'. Stop Windows service before enabling Posting:Enabled=true.";
                    TenXLogger.Error("APInvoiceSync", execId, tenantId, companyDb, "CUTOVER_FOREIGN_OWNER_DETECTED", ownerMsg);
                    PostingLogger.LogError(tenantId, "FOREIGN_OWNER", foreignDocEntry > 0 ? foreignDocEntry.ToString(CultureInfo.InvariantCulture) : "-", "OWNERSHIP", "", ownerMsg);
                    return $"Tenant={tenantId}: Aborted (active non-Hangfire owner '{foreignOwner}' on DocEntry={foreignDocEntry})";
                }

                string livePidsCsv = GetLiveProcessIdsCsv();
                string nowStr = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);

                var swClaimPrep = Stopwatch.StartNew();
                int dbBeforeClaim = dbCalls;
                long claimDbMs = 0;
                var claimedHeaders = new Dictionary<int, ClaimedHeaderInfo>();
                var failedEmailLinesByHdr = new ConcurrentDictionary<int, ConcurrentBag<Models.EmailFailedLineInfo>>();
                var hdrReadyCounts = new Dictionary<int, int>();
                var hdrEarlyCounts = new Dictionary<int, int>();
                var workQueue = new ConcurrentQueue<PreparedDocItem>();
                var seenGrposInBatch = new HashSet<int>();
                var invalidPayloadItems = new List<PreparedDocItem>();
                var earlyChildNotify = new List<NotificationItem>();
                var earlyHdrNotify = new List<NotificationItem>();
                var pendingNotifications = new List<NotificationItem>();

                var claimDt = new DataTable();
                DateTime claimStartUtc = DateTime.UtcNow;
                TimeSpan dbClockOffset = TimeSpan.Zero;
                bool claimDbOk = false;
                string claimDbErr = string.Empty;
                var swDbClaim = Stopwatch.StartNew();
                try
                {
                    using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                    {
                        conn.Open();
                        try
                        {
                            using (var cmdTs = conn.CreateCommand())
                            {
                                cmdTs.CommandText = "SELECT TO_NVARCHAR(CURRENT_TIMESTAMP, 'YYYY-MM-DD HH24:MI:SS.FF3') FROM DUMMY";
                                cmdTs.CommandTimeout = cmdTimeout;
                                object dbTsObj = cmdTs.ExecuteScalar();
                                if (dbTsObj != null && dbTsObj != DBNull.Value &&
                                    DateTime.TryParseExact(Convert.ToString(dbTsObj, CultureInfo.InvariantCulture).Trim(), "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime dbNowParsed))
                                {
                                    dbClockOffset = dbNowParsed - DateTime.UtcNow;
                                }
                            }
                        }
                        catch (Exception exClock)
                        {
                            TenXLogger.Warn("APInvoiceSync", execId, tenantId, companyDb, "DB_CLOCK_OFFSET_ERR", exClock.Message);
                        }
                        using (var cmd = conn.CreateCommand())
                        {
                            cmd.CommandText = $"CALL \"{ProcClaimPrepare}\"(?, ?, ?, ?)";
                            cmd.CommandTimeout = cmdTimeout;
                            AddParam(cmd, "NVarChar", serviceInstance);
                            AddParam(cmd, "NVarChar", livePidsCsv);
                            AddParam(cmd, "Integer", staleRecoveryMins);
                            AddParam(cmd, "NVarChar", nowStr);
                            dbCalls++;
                            using (var rdr = cmd.ExecuteReader())
                            {
                                claimDt.Load(rdr);
                            }
                            claimDbOk = true;
                        }
                    }
                }
                catch (Exception exClaimDb)
                {
                    claimDbErr = exClaimDb.Message;
                    throw;
                }
                finally
                {
                    swDbClaim.Stop();
                    claimDbMs = swDbClaim.ElapsedMilliseconds;
                    totalDbMs += claimDbMs;
                    LogDbOp(execId, tenantId, companyDb, ProcClaimPrepare, claimStartUtc, DateTime.UtcNow, claimDbMs, claimDbOk, claimDt.Rows.Count, claimDbErr);
                }

                foreach (DataRow row in claimDt.Rows)
                {
                    string rowType = string.Empty;
                    int rowHdrId = 0;
                    int rowLineId = 0;
                    try
                    {
                        rowType = Str(row, "RowType");
                        if (string.Equals(rowType, "SKIP", StringComparison.OrdinalIgnoreCase))
                        {
                            rowHdrId = Int(row, "DocEntry");
                            string skipKey = $"{tenantPoolKey}|{rowHdrId}";
                            DateTime nowSkip = DateTime.Now;
                            if (!HeaderSkipLastLogged.TryGetValue(skipKey, out DateTime lastLogged) || (nowSkip - lastLogged).TotalMinutes >= 10)
                            {
                                HeaderSkipLastLogged[skipKey] = nowSkip;
                                TenXLogger.Info("APInvoiceSync", execId, tenantId, companyDb, "HeaderSkip",
                                    $"Env={envName}|DocEntry={rowHdrId}|Status={Str(row, "U_STATUS")}|PrcSts={Str(row, "U_PRCSTS")}|Reason={Str(row, "SkipReason")}");
                            }
                        }
                        else if (string.Equals(rowType, "HDR", StringComparison.OrdinalIgnoreCase))
                        {
                            rowHdrId = Int(row, "DocEntry");
                            var hInfo = new ClaimedHeaderInfo
                            {
                                DocEntry = rowHdrId,
                                DocNum = Str(row, "DocNum"),
                                ReqId = Str(row, "U_REQID"),
                                ReqNo = Str(row, "U_REQNO"),
                                UsrCd = Str(row, "U_USRCD"),
                                NotRec = Str(row, "U_NOTREC"),
                                NotSts = Str(row, "U_NOTSTS"),
                                NeedStartNotification = (Int(row, "NeedStartNotification") == 1)
                            };
                            claimedHeaders[hInfo.DocEntry] = hInfo;

                            if (Int(row, "NeedHeaderEndNotification") == 1)
                            {
                                string hNotifyTo = Str(row, "HeaderNotifyTo");
                                if (!string.IsNullOrWhiteSpace(hNotifyTo))
                                {
                                    earlyHdrNotify.Add(new NotificationItem(
                                        hNotifyTo, Str(row, "HeaderNotifySubject"), Str(row, "HeaderNotifyBody"),
                                        hInfo.ReqId, string.Empty, string.Empty, Str(row, "OverallStatus")));
                                }
                            }
                        }
                        else if (string.Equals(rowType, "DTL", StringComparison.OrdinalIgnoreCase))
                        {
                            rowHdrId = Int(row, "DocEntry");
                            rowLineId = Int(row, "LineId");
                            string outcome = Str(row, "Outcome");
                            int srcDe = Int(row, "U_SRCDE");
                            string srcDn = Str(row, "U_SRCDN");
                            string cardCode = Str(row, "U_CARDCD");
                            string branch = Str(row, "U_BRANCH");
                            string series = Str(row, "U_SERIES");
                            int attemptNo = Int(row, "AttemptNo");

                            string hReqId = string.Empty;
                            string hUsrCd = string.Empty;
                            string hNotRec = string.Empty;
                            if (claimedHeaders.TryGetValue(rowHdrId, out ClaimedHeaderInfo hRef))
                            {
                                hReqId = hRef.ReqId;
                                hUsrCd = hRef.UsrCd;
                                hNotRec = hRef.NotRec;
                            }

                            if (string.Equals(outcome, "READY", StringComparison.OrdinalIgnoreCase))
                            {
                                string procPayload = Str(row, "PayloadJson");
                                string trimmedPayload = procPayload.Trim();

                                var item = new PreparedDocItem
                                {
                                    HdrDocEntry = rowHdrId,
                                    LineId = rowLineId,
                                    SrcDocEntry = srcDe,
                                    SrcDocNum = srcDn,
                                    CardCode = cardCode,
                                    Branch = branch,
                                    Series = series,
                                    AttemptNo = attemptNo,
                                    ReqId = hReqId,
                                    UsrCd = hUsrCd,
                                    HdrNotRec = hNotRec,
                                    NotRec = Str(row, "U_NOTREC"),
                                    NotSts = Str(row, "U_NOTSTS")
                                };

                                if (string.IsNullOrWhiteSpace(trimmedPayload) || !trimmedPayload.StartsWith("{") || !trimmedPayload.EndsWith("}"))
                                {
                                    TenXLogger.Warn("APInvoiceSync", execId, tenantId, companyDb, "PayloadInvalid",
                                        $"Env={envName}|DocEntry={rowHdrId}|LineId={rowLineId}|GRPO={srcDe}|Len={procPayload.Length}");
                                    PostingLogger.LogEvent(tenantId, "JSON_BUILD", "FAIL", 0, $"doc={rowHdrId}:{rowLineId} invalid");
                                    item.PayloadJson = string.Empty;
                                    invalidPayloadItems.Add(item);
                                }
                                else if (srcDe > 0 && !seenGrposInBatch.Add(srcDe))
                                {
                                    TenXLogger.Warn("APInvoiceSync", execId, tenantId, companyDb, "DUPLICATE_GRPO_GUARD",
                                        $"Env={envName}|Skipped duplicate GRPO={srcDe} in batch (DocEntry={rowHdrId}, LineId={rowLineId}).");
                                    PostingLogger.LogEvent(tenantId, "DUPLICATE_GRPO_GUARD", "WARN", 0,
                                        $"doc={rowHdrId}:{rowLineId} grpo={srcDe} action=release_single_line");
                                    long relMs = 0;
                                    ReleaseSingleLineClaim(tenant, execId, tenantId, companyDb, cmdTimeout, rowHdrId, rowLineId, serviceInstance,
                                        "DUPLICATE_GRPO_IN_BATCH", $"Skipped duplicate GRPO {srcDe} in active batch.", ref dbCalls, ref relMs);
                                    totalDbMs += relMs;
                                    unpostedCount++;
                                }
                                else
                                {
                                    item.ClaimedUtc = claimStartUtc;
                                    item.PayloadJson = procPayload;
                                    item.ItemLineCount = CountPayloadDocumentLines(trimmedPayload);
                                    workQueue.Enqueue(item);
                                    if (!hdrReadyCounts.ContainsKey(rowHdrId)) hdrReadyCounts[rowHdrId] = 0;
                                    hdrReadyCounts[rowHdrId]++;
                                }
                            }
                            else
                            {
                                if (!hdrEarlyCounts.ContainsKey(rowHdrId)) hdrEarlyCounts[rowHdrId] = 0;
                                hdrEarlyCounts[rowHdrId]++;
                                earlyDocsTotal++;
                                TenXLogger.Info("APInvoiceSync", execId, tenantId, companyDb, "EarlyChild",
                                    $"Env={envName}|HdrDocEntry={rowHdrId}|LineId={rowLineId}|GRPO={srcDe}|Outcome={outcome}|SkipReason={Str(row, "SkipReason")}");
                                if (notifyPerDoc && Int(row, "NeedChildNotification") == 1)
                                {
                                    string cNotifyTo = Str(row, "ChildNotifyTo");
                                    if (!string.IsNullOrWhiteSpace(cNotifyTo))
                                    {
                                        earlyChildNotify.Add(new NotificationItem(
                                            cNotifyTo, Str(row, "ChildNotifySubject"), Str(row, "ChildNotifyBody"),
                                            hReqId, srcDn, Str(row, "ResDocEntry"), outcome));
                                    }
                                }
                            }
                        }
                    }
                    catch (Exception exRow)
                    {
                        TenXLogger.Warn("APInvoiceSync", execId, tenantId, companyDb, "CLAIM_ROW_ERROR",
                            $"RowType={rowType}|DocEntry={rowHdrId}|LineId={rowLineId}|Err={exRow.Message}");
                    }
                }
                swClaimPrep.Stop();

                if (workQueue.Count > 1)
                {
                    var rawItems = new List<PreparedDocItem>(workQueue.Count);
                    while (workQueue.TryDequeue(out var qItem)) rawItems.Add(qItem);
                    var byVendor = rawItems
                        .GroupBy(x => x.CardCode ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                        .Select(g => new Queue<PreparedDocItem>(g))
                        .ToList();
                    bool addedAny = true;
                    while (addedAny)
                    {
                        addedAny = false;
                        foreach (var vq in byVendor)
                        {
                            if (vq.Count > 0)
                            {
                                workQueue.Enqueue(vq.Dequeue());
                                addedAny = true;
                            }
                        }
                    }
                }

                claimedHeadersCount = claimedHeaders.Count;
                readyDocsCount = workQueue.Count;
                invalidPayloadCount = invalidPayloadItems.Count;

                if (claimedHeaders.Count == 0)
                {
                    execStatus = "IDLE";
                    return $"Tenant={tenantId}: Idle (0 claimed headers)";
                }

                long prepMs = swClaimPrep.ElapsedMilliseconds;
                TenXLogger.Info("APInvoiceSync", execId, tenantId, companyDb, "CLAIM_PREPARE",
                    $"Ms={prepMs}|DbMs={claimDbMs}|DbCalls={dbCalls - dbBeforeClaim}|ClaimedHeaders={claimedHeaders.Count}|ReadyDocs={workQueue.Count}");

                foreach (var hdrDiag in claimedHeaders.Values)
                {
                    int rCnt = hdrReadyCounts.TryGetValue(hdrDiag.DocEntry, out int rc) ? rc : 0;
                    int eCnt = hdrEarlyCounts.TryGetValue(hdrDiag.DocEntry, out int ec) ? ec : 0;
                    TenXLogger.Info("APInvoiceSync", execId, tenantId, companyDb, "ClaimedHeader",
                        $"Env={envName}|DocEntry={hdrDiag.DocEntry}|DocNum={hdrDiag.DocNum}|ReadyDocs={rCnt}|EarlyDocs={eCnt}");
                }

                string dbNowStr = (DateTime.UtcNow + dbClockOffset).ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
                foreach (var invItem in invalidPayloadItems)
                {
                    long oneDbMs = 0;
                    CallSaveOne(tenant, execId, tenantId, companyDb, envName, cmdTimeout, invItem, serviceInstance, dbNowStr, "FAILED", string.Empty, string.Empty, 0,
                        "PAYLOAD_INVALID", "Prepared Service Layer payload was blank or not a JSON object", string.Empty,
                        dbNowStr, dbNowStr, 0, prepMs, notifyPerDoc, ref dbCalls, ref oneDbMs, pendingNotifications, null);
                    totalDbMs += oneDbMs;
                }

                // 2. Start & Early Notifications (async via Service Layer Messages)
                var swEarlyNot = Stopwatch.StartNew();
                var earlyNotifyBatch = new List<NotificationItem>();
                foreach (var hdr in claimedHeaders.Values)
                {
                    if (hdr.NeedStartNotification)
                    {
                        string notifyTo = !string.IsNullOrWhiteSpace(hdr.NotRec) ? hdr.NotRec : hdr.UsrCd;
                        if (!string.IsNullOrWhiteSpace(notifyTo))
                        {
                            earlyNotifyBatch.Add(new NotificationItem(
                                notifyTo, "Background AP Posting Started: " + hdr.ReqNo,
                                $"Background AP Invoice posting started for Request {hdr.ReqNo} ({hdr.ReqId}) on {serviceInstance}.",
                                hdr.ReqId, string.Empty, string.Empty, "IN_PROGRESS"));
                        }
                    }
                }
                earlyNotifyBatch.AddRange(earlyChildNotify);
                earlyNotifyBatch.AddRange(earlyHdrNotify);
                if (earlyNotifyBatch.Count > 0)
                {
                    string cfgErr = string.Empty;
                    LoadServiceLayerConfig(tenant, execId, tenantId, companyDb, tenantPoolKey, cmdTimeout, out slCfg, out cfgErr, ref dbCalls, ref totalDbMs);
                    EnqueueAsyncNotification(tenantPoolKey, slCfg, earlyNotifyBatch);
                }
                swEarlyNot.Stop();
                totalNotifyMs += swEarlyNot.ElapsedMilliseconds;

                // 3. Load SL Config & Start Non-Blocking Session Pool Fill (no worker starvation)
                var swLogin = Stopwatch.StartNew();
                string slLoginErr = string.Empty;
                int pooledBefore = 0;
                int newLogins = 0;
                int pendingFill = 0;
                int failedLogins = 0;
                Task<int> loginFillTask = null;
                if (workQueue.Count > 0)
                {
                    workerCount = Math.Max(1, Math.Min(maxWorkers, workQueue.Count));
                    if (LoadServiceLayerConfig(tenant, execId, tenantId, companyDb, tenantPoolKey, cmdTimeout, out slCfg, out slLoginErr, ref dbCalls, ref totalDbMs))
                    {
                        pooledBefore = Math.Min(sessionPool.Count, workerCount);
                        int reusedIdx = 0;
                        while (workerSessions.Count < workerCount && sessionPool.TryDequeue(out string pooledCookie))
                        {
                            if (!string.IsNullOrWhiteSpace(pooledCookie))
                            {
                                workerSessions.Enqueue(pooledCookie);
                                if (reusedIdx < pooledBefore)
                                {
                                    LogAuthEvent(execId, tenantId, companyDb, "SESSION_REUSE", "Pool", reusedIdx, 1,
                                        slCfg.BaseUrl, DateTime.UtcNow, DateTime.UtcNow, 0, 200, true, string.Empty);
                                    PostingLogger.LogEvent(tenantId, "SL_SESSION_REUSE", "OK", 0, $"worker={reusedIdx}");
                                }
                                reusedIdx++;
                            }
                        }

                        int missing = workerCount - workerSessions.Count;

                        if (missing > 0)
                        {
                            // Wait for the first session only so Worker 0 can start immediately while staggered logins finish in parallel
                            string firstErr = string.Empty;
                            loginFillTask = StartSessionPoolFillAsync(
                                execId, tenantId, companyDb, envName, slCfg, missing, loginStaggerMs,
                                workerSessions, err => { Interlocked.Increment(ref failedLogins); if (string.IsNullOrWhiteSpace(firstErr)) firstErr = err; });
                            var swFirst = Stopwatch.StartNew();
                            while (workerSessions.IsEmpty && !loginFillTask.IsCompleted && swFirst.ElapsedMilliseconds < slCfg.TimeoutMs + 5000)
                            {
                                Thread.Sleep(25);
                            }
                            newLogins = loginFillTask.IsCompleted
                                ? loginFillTask.Result
                                : Math.Max(0, workerSessions.Count - pooledBefore);
                            pendingFill = loginFillTask.IsCompleted ? 0 : Math.Max(0, missing - newLogins - Volatile.Read(ref failedLogins));
                            if (workerSessions.IsEmpty && loginFillTask.IsCompleted)
                            {
                                slLoginErr = firstErr;
                            }
                        }
                    }
                }
                swLogin.Stop();
                loginMs = swLogin.ElapsedMilliseconds;
                int failedLoginCount = Volatile.Read(ref failedLogins);
                TenXLogger.Info("APInvoiceSync", execId, tenantId, companyDb, "LoginPerf",
                    $"Env={envName}|Ms={loginMs}|Workers={workerCount}|Pooled={pooledBefore}|NewLogins={newLogins}|Pending={pendingFill}|Failed={failedLoginCount}|PoolCap={maxWorkers}");
                if (workQueue.Count > 0)
                {
                    string slLoginDetail = pendingFill > 0
                        ? $"workers={workerCount} pooled={pooledBefore} new={newLogins} pending={pendingFill} failed={failedLoginCount} poolCap={maxWorkers}"
                        : $"workers={workerCount} pooled={pooledBefore} new={newLogins} failed={failedLoginCount} poolCap={maxWorkers}";
                    PostingLogger.LogEvent(tenantId, "SL_LOGIN", workerSessions.Count > 0 ? "OK" : "FAIL", loginMs, slLoginDetail);
                }

                int dbSaveCalls = 0;
                long saveDbMs = 0;
                int postedDocCount = workQueue.Count;
                int inFlightHttp = 0;
                var swPostAndSave = Stopwatch.StartNew();

                // 4. If SL Login failed completely, clear cached config and release claims for retry
                if (workQueue.Count > 0 && workerSessions.Count == 0)
                {
                    if (loginFillTask != null && !loginFillTask.IsCompleted)
                    {
                        try { newLogins = loginFillTask.Result; } catch { }
                    }
                    if (workerSessions.Count == 0)
                    {
                        CachedSlConfigs.TryRemove(tenantPoolKey, out _);
                        string failTs = (DateTime.UtcNow + dbClockOffset).ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
                        string errMsg = "Service Layer Login Failed: " + slLoginErr;
                        long releaseDbMs = 0;
                        ReleaseClaimOnLoginFailure(tenant, execId, tenantId, companyDb, cmdTimeout, claimedHeaders.Keys, serviceInstance, failTs, "SL_LOGIN_FAILED", errMsg, ref dbCalls, ref releaseDbMs);
                        saveDbMs += releaseDbMs;
                        totalDbMs += releaseDbMs;
                        TenXLogger.Warn("APInvoiceSync", execId, tenantId, companyDb, "ClaimReleased",
                            $"Env={envName}|AbortCode=SL_LOGIN_FAILED|ClaimedHeaders={claimedHeaders.Count}|ReadyDocs={postedDocCount}|Err={slLoginErr}");
                        PostingLogger.LogError(tenantId, "SL_LOGIN", "-", "CONNECTION", "", slLoginErr);
                        PostingLogger.LogEvent(tenantId, "FIRST_BLOCKER", "FAIL", 0, "reason=SL_LOGIN_FAILED");
                        execStatus = "LOGIN_FAILED";
                        LastFailureStage = "SL_LOGIN";
                        LastException = new InvalidOperationException(errMsg);
                        unpostedCount += workQueue.Count;
                        queuedRemaining = unpostedCount;
                        workQueue = new ConcurrentQueue<PreparedDocItem>();
                    }
                }

                // 5. Parallel Worker Pool (HTTP only) + Main-Thread BlockingCollection Consumer (CallSaveOne)
                if (workQueue.Count > 0 && workerSessions.Count > 0)
                {
                    PostingLogger.LogEvent(tenantId, "START", "OK", 0, $"workers={workerCount} docs={workQueue.Count}");
                    lock (ContinuousLock) { _lastSapConnectUtc = DateTime.UtcNow; }
                    string postUrl = slCfg.BaseUrl + "PurchaseInvoices";
                    var unposted = new ConcurrentBag<PreparedDocItem>();

                    int effectiveWorkers = ComputeEffectiveWorkerSlots(workerCount, Volatile.Read(ref _activeHttpWorkers));
                    if (effectiveWorkers == 0)
                    {
                        unpostedCount += workQueue.Count;
                        queuedRemaining = unpostedCount;
                        PostingLogger.LogEvent(tenantId, "WORKERS_AT_CAP", "SKIP", 0, $"active={Volatile.Read(ref _activeHttpWorkers)} max={workerCount}");
                    }
                    else
                    using (var completedCollection = new BlockingCollection<CompletedDocResult>())
                    {
                        var tasks = new Task[effectiveWorkers];
                        for (int wIdx = 0; wIdx < effectiveWorkers; wIdx++)
                        {
                            int localWorkerIdx = wIdx;
                            tasks[localWorkerIdx] = Task.Run(() =>
                            {
                                var wSw = Stopwatch.StartNew();
                                DateTime wStartUtc = DateTime.UtcNow;
                                string cookie = string.Empty;
                                bool workerSessionReused = true;
                                long initAuthWaitMs = 0;
                                if (!workerSessions.TryDequeue(out cookie) || string.IsNullOrWhiteSpace(cookie))
                                {
                                    // Wait briefly for staggered background login if still running, otherwise acquire directly
                                    var swAuth = Stopwatch.StartNew();
                                    while (loginFillTask != null && !loginFillTask.IsCompleted && !cancellationToken.IsCancellationRequested)
                                    {
                                        if (workerSessions.TryDequeue(out cookie) && !string.IsNullOrWhiteSpace(cookie))
                                            break;
                                        Thread.Sleep(30);
                                    }
                                    if (string.IsNullOrWhiteSpace(cookie))
                                    {
                                        workerSessionReused = false;
                                        AcquireSessionWithRetry(slCfg, execId, tenantId, companyDb, ref cookie, out _, localWorkerIdx, "WorkerInit");
                                    }
                                    swAuth.Stop();
                                    initAuthWaitMs = swAuth.ElapsedMilliseconds;
                                }

                                bool firstItem = true;
                                IDbConnection workerHanaConn = null;
                                try
                                {

                                while (!cancellationToken.IsCancellationRequested && !string.IsNullOrWhiteSpace(cookie) && workQueue.TryDequeue(out PreparedDocItem docItem))
                                {
                                    try
                                    {
                                        long itemAuthWaitMs = firstItem ? initAuthWaitMs : 0;
                                        bool itemSessionReused = firstItem ? workerSessionReused : true;
                                        firstItem = false;
                                        int workerNumber = localWorkerIdx + 1;
                                        int curActiveWorkers = Interlocked.Increment(ref activeWorkers);
                                        Interlocked.Increment(ref _activeHttpWorkers);

                                        var pSw = Stopwatch.StartNew();
                                        DateTime pStartUtc = DateTime.UtcNow;
                                        docItem.PostStartUtc = pStartUtc;
                                        string pStartTs = (pStartUtc + dbClockOffset).ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
                                        bool postDispatched = false;
                                        bool hasHttpRes = false;
                                        SlPostResponse httpRes = default(SlPostResponse);
                                        try
                                        {
                                            int curInFlight = Interlocked.Increment(ref inFlightHttp);
                                            int prevMax = Volatile.Read(ref maxConcurrentHttp);
                                            while (curInFlight > prevMax)
                                            {
                                                prevMax = Interlocked.CompareExchange(ref maxConcurrentHttp, curInFlight, prevMax);
                                            }

                                            try
                                            {
                                                if (PrePostCheckOverride == null && (workerHanaConn == null || workerHanaConn.State != ConnectionState.Open))
                                                {
                                                    try
                                                    {
                                                        workerHanaConn?.Dispose();
                                                        workerHanaConn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection);
                                                        workerHanaConn.Open();
                                                    }
                                                    catch (Exception exOpenHana)
                                                    {
                                                        TenXLogger.Warn("APInvoiceSync", execId, tenantId, companyDb, "WORKER_HANA_OPEN_ERR", exOpenHana.Message);
                                                        workerHanaConn?.Dispose();
                                                        workerHanaConn = null;
                                                    }
                                                }
                                                var swDup = Stopwatch.StartNew();
                                                SlPostResponse? preCheckRes = CheckExistingSapApInvoiceBeforePost(tenant, docItem.SrcDocEntry, docItem.CardCode, workerHanaConn);
                                                swDup.Stop();
                                                Interlocked.Add(ref dupCheckMsSum, swDup.ElapsedMilliseconds);
                                                if (workerHanaConn != null && (workerHanaConn.State != ConnectionState.Open || (preCheckRes.HasValue && string.Equals(preCheckRes.Value.WebExceptionStatusName, "PrePostLookupError", StringComparison.OrdinalIgnoreCase))))
                                                {
                                                    try { workerHanaConn.Dispose(); } catch { }
                                                    workerHanaConn = null;
                                                }

                                                if (preCheckRes.HasValue)
                                                {
                                                    httpRes = preCheckRes.Value;
                                                    hasHttpRes = true;
                                                }
                                                else
                                                {
                                                    postDispatched = true;
                                                    var swSl = Stopwatch.StartNew();
                                                    httpRes = PostToServiceLayer(cookie, postUrl, docItem.PayloadJson, slCfg.TimeoutMs, preferNoContent);
                                                    hasHttpRes = true;
                                                    if (!httpRes.IsSuccess && (httpRes.StatusCode == HttpStatusCode.Unauthorized || IsSessionExpired301(httpRes)))
                                                    {
                                                        string reauthCookie = string.Empty;
                                                        var swReauth = Stopwatch.StartNew();
                                                        bool reauthOk = AcquireSessionWithRetry(slCfg, execId, tenantId, companyDb, ref reauthCookie, out _, localWorkerIdx, "Reauth")
                                                            && !string.IsNullOrWhiteSpace(reauthCookie);
                                                        swReauth.Stop();
                                                        itemAuthWaitMs += swReauth.ElapsedMilliseconds;
                                                        PostingLogger.LogEvent(tenantId, "SL_RELOGIN", reauthOk ? "OK" : "FAIL", swReauth.ElapsedMilliseconds,
                                                            $"doc={docItem.HdrDocEntry}:{docItem.LineId}");
                                                        if (reauthOk)
                                                        {
                                                            itemSessionReused = false;
                                                            cookie = reauthCookie;
                                                            httpRes = PostToServiceLayer(cookie, postUrl, docItem.PayloadJson, slCfg.TimeoutMs, preferNoContent);
                                                        }
                                                    }
                                                    swSl.Stop();
                                                    Interlocked.Add(ref slPostMsSum, swSl.ElapsedMilliseconds);
                                                }
                                            }
                                            finally
                                            {
                                                Interlocked.Decrement(ref inFlightHttp);
                                                Interlocked.Decrement(ref activeWorkers);
                                                Interlocked.Decrement(ref _activeHttpWorkers);
                                            }

                                            pSw.Stop();
                                            int postHttpCode = (int)httpRes.StatusCode;
                                            if (!httpRes.IsSuccess)
                                            {
                                                string errCategory = ClassifyPostingFailure(httpRes, ExtractServiceLayerErrorCode(httpRes.ResponseBody, postHttpCode.ToString(CultureInfo.InvariantCulture))).FailureCategory;
                                                string postOutcome = (postHttpCode == 0 || postHttpCode == 408 || postHttpCode >= 500) ? "UNCERTAIN_5XX" : "FAILED";
                                                TenXLogger.Warn("APInvoiceSync", execId, tenantId, companyDb, "BGAP_POST_ERROR",
                                                    $"[BGAP_POST_ERROR] WorkerId={workerNumber}|RequestDocEntry={docItem.HdrDocEntry}|LineId={docItem.LineId}|HttpStatus={postHttpCode}|ElapsedMs={pSw.ElapsedMilliseconds}|Outcome={postOutcome}|ErrorCategory={errCategory}");
                                            }
                                            docItem.PostEndUtc = DateTime.UtcNow;
                                            string pEndTs = (pStartUtc + dbClockOffset + TimeSpan.FromMilliseconds(pSw.ElapsedMilliseconds)).ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);

                                            if (!httpRes.IsSuccess && httpRes.StatusCode == HttpStatusCode.Unauthorized)
                                            {
                                                unposted.Add(docItem);
                                            }
                                            else
                                            {
                                                completedCollection.Add(new CompletedDocResult
                                                {
                                                    Item = docItem,
                                                    HttpRes = httpRes,
                                                    PostStartStr = pStartTs,
                                                    PostEndStr = pEndTs,
                                                    PostDurationMs = pSw.ElapsedMilliseconds,
                                                    WorkerId = localWorkerIdx,
                                                    SessionReused = itemSessionReused,
                                                    AuthWaitMs = itemAuthWaitMs
                                                });
                                            }
                                        }
                                        catch (Exception exInnerWork)
                                        {
                                            pSw.Stop();
                                            docItem.PostEndUtc = DateTime.UtcNow;
                                            string pEndErrTs = (pStartUtc + dbClockOffset + TimeSpan.FromMilliseconds(pSw.ElapsedMilliseconds)).ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
                                            TenXLogger.Error("APInvoiceSync", execId, tenantId, companyDb, "WORKER_ITEM_ERROR",
                                                $"Env={envName}|HdrDocEntry={docItem.HdrDocEntry}|LineId={docItem.LineId}|Dispatched={postDispatched}|HasHttpRes={hasHttpRes}", exInnerWork);

                                            if (hasHttpRes)
                                            {
                                                if (!httpRes.IsSuccess && httpRes.StatusCode == HttpStatusCode.Unauthorized)
                                                {
                                                    unposted.Add(docItem);
                                                }
                                                else
                                                {
                                                    completedCollection.Add(new CompletedDocResult
                                                    {
                                                        Item = docItem,
                                                        HttpRes = httpRes,
                                                        PostStartStr = pStartTs,
                                                        PostEndStr = pEndErrTs,
                                                        PostDurationMs = pSw.ElapsedMilliseconds,
                                                        WorkerId = localWorkerIdx,
                                                        SessionReused = itemSessionReused,
                                                        AuthWaitMs = itemAuthWaitMs
                                                    });
                                                }
                                            }
                                            else
                                            {
                                                var synthRes = new SlPostResponse
                                                {
                                                    IsSuccess = false,
                                                    StatusCode = 0,
                                                    StatusDescription = postDispatched ? "WorkerExceptionDuringPost" : "WorkerExceptionBeforePost",
                                                    WebExceptionStatusName = postDispatched ? "DuringPostException" : "PreDispatchException",
                                                    ExceptionType = exInnerWork.GetType().FullName,
                                                    ExceptionMessage = exInnerWork.Message ?? string.Empty,
                                                    InnerException = exInnerWork.InnerException != null ? $"{exInnerWork.InnerException.GetType().FullName}: {exInnerWork.InnerException.Message}" : string.Empty,
                                                    StackTrace = exInnerWork.StackTrace ?? string.Empty,
                                                    ResponseBody = string.Empty,
                                                    ResponseBodyEmpty = true
                                                };
                                                completedCollection.Add(new CompletedDocResult
                                                {
                                                    Item = docItem,
                                                    HttpRes = synthRes,
                                                    PostStartStr = pStartTs,
                                                    PostEndStr = pEndErrTs,
                                                    PostDurationMs = pSw.ElapsedMilliseconds,
                                                    WorkerId = localWorkerIdx,
                                                    SessionReused = itemSessionReused,
                                                    AuthWaitMs = itemAuthWaitMs
                                                });
                                            }
                                        }
                                    }
                                    catch (Exception exWork)
                                    {
                                        TenXLogger.Error("APInvoiceSync", execId, tenantId, companyDb, "WORKER_ITEM_ERROR",
                                            $"Env={envName}|HdrDocEntry={docItem.HdrDocEntry}|LineId={docItem.LineId}", exWork);
                                    }
                                }

                                wSw.Stop();
                                }
                                finally
                                {
                                    if (workerHanaConn != null)
                                    {
                                        try { workerHanaConn.Dispose(); } catch { }
                                    }
                                }
                                if (!string.IsNullOrWhiteSpace(cookie) && sessionPool.Count < maxWorkers)
                                {
                                    sessionPool.Enqueue(cookie);
                                }
                            });
                        }

                        Task.Run(() =>
                        {
                            try { Task.WaitAll(tasks); }
                            finally { completedCollection.CompleteAdding(); }
                        });

                        IDbConnection sharedSaveConn = null;
                        try
                        {
                            try
                            {
                                sharedSaveConn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection);
                                sharedSaveConn.Open();
                            }
                            catch (Exception exConn)
                            {
                                TenXLogger.Warn("APInvoiceSync", execId, tenantId, companyDb, "SHARED_SAVE_CONN_ERR", exConn.Message);
                                sharedSaveConn?.Dispose();
                                sharedSaveConn = null;
                            }

                            var swSummaryTick = Stopwatch.StartNew();
                            foreach (var compTuple in completedCollection.GetConsumingEnumerable())
                            {
                                PreparedDocItem dItem = compTuple.Item;
                                try
                                {
                                    SlPostResponse hRes = compTuple.HttpRes;
                                    string pStart = compTuple.PostStartStr;
                                    string pEnd = compTuple.PostEndStr;
                                    long pDur = compTuple.PostDurationMs;
                                    int wId = compTuple.WorkerId;
                                    bool itemReused = compTuple.SessionReused;
                                    long itemAuthWaitMs = compTuple.AuthWaitMs;
                                    string saveNowStr = (DateTime.UtcNow + dbClockOffset).ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);

                                    string outcomeStr = string.Empty;
                                    string apDe = string.Empty;
                                    string apDn = string.Empty;
                                    int httpCode = (int)hRes.StatusCode;
                                    string errCode = string.Empty;
                                    string errMsg = string.Empty;

                                    bool requiresManualReconcile = false;
                                    if (hRes.IsSuccess)
                                    {
                                        outcomeStr = "SUCCESS";
                                        apDe = ExtractPostedDocEntry(hRes.ResponseBody, hRes.LocationHeader);
                                        apDn = ExtractPostedDocNum(hRes.ResponseBody);
                                        if (!string.IsNullOrWhiteSpace(apDe) && string.IsNullOrWhiteSpace(apDn))
                                        {
                                            apDn = LookupApInvoiceDocNumFromSap(tenant, apDe);
                                        }
                                        okCnt++;
                                        Interlocked.Increment(ref _totalContinuousPosted);
                                        lock (ContinuousLock) { _lastCompletedPostUtc = DateTime.UtcNow; }
                                    }
                                    else
                                    {
                                        if (!hRes.IsSuccess)
                                        {
                                            string corrErrCode = ExtractServiceLayerErrorCode(hRes.ResponseBody, httpCode.ToString(CultureInfo.InvariantCulture));
                                            string corrErrMsg = ExtractServiceLayerErrorMessage(hRes.ResponseBody);
                                            if (ClassifyPrePostOrDispatchFailure(hRes, out errCode, out errMsg))
                                            {
                                                outcomeStr = "FAILED";
                                                failCnt++;
                                                Interlocked.Increment(ref _totalContinuousFailed);
                                            }
                                            else if (httpCode == 0 || httpCode == 408 || httpCode >= 500)
                                            {
                                                outcomeStr = ResolveUncertainPostOutcome(
                                                    tenant, dItem.SrcDocEntry, httpCode,
                                                    httpCode == 408
                                                    || string.Equals(hRes.WebExceptionStatusName, "Timeout", StringComparison.OrdinalIgnoreCase)
                                                    || (hRes.ResponseBody ?? string.Empty).IndexOf("Timeout", StringComparison.OrdinalIgnoreCase) >= 0,
                                                    corrErrCode, corrErrMsg,
                                                    out apDe, out apDn, out errCode, out errMsg, out requiresManualReconcile,
                                                    dItem.CardCode, dItem.PostStartUtc);
                                                if (outcomeStr == "SUCCESS")
                                                {
                                                    okCnt++;
                                                    Interlocked.Increment(ref _totalContinuousPosted);
                                                    lock (ContinuousLock) { _lastCompletedPostUtc = DateTime.UtcNow; }
                                                    TenXLogger.Warn("APInvoiceSync", execId, tenantId, companyDb, "UNCERTAIN_RECONCILED_EXISTS",
                                                        $"Env={envName}|HdrDocEntry={dItem.HdrDocEntry}|LineId={dItem.LineId}|GRPO={dItem.SrcDocEntry}|ApDocEntry={apDe}|ApDocNum={apDn}");
                                                }
                                                else
                                                {
                                                    failCnt++;
                                                    if (requiresManualReconcile || outcomeStr == "UNCERTAIN_5XX")
                                                    {
                                                        uncertainCnt++;
                                                        Interlocked.Increment(ref _totalContinuousUncertain);
                                                    }
                                                    else
                                                    {
                                                        Interlocked.Increment(ref _totalContinuousFailed);
                                                    }
                                                    TenXLogger.Warn("APInvoiceSync", execId, tenantId, companyDb,
                                                        requiresManualReconcile ? "UNCERTAIN_RECONCILE_INCONCLUSIVE" : "UNCERTAIN_RECONCILED_ABSENT",
                                                        $"Env={envName}|HdrDocEntry={dItem.HdrDocEntry}|LineId={dItem.LineId}|GRPO={dItem.SrcDocEntry}|HttpCode={httpCode}|Outcome={outcomeStr}");
                                                }
                                            }
                                            else
                                            {
                                                outcomeStr = "FAILED";
                                                errCode = corrErrCode;
                                                errMsg = corrErrMsg;
                                                failCnt++;
                                            }
                                            if (outcomeStr != "SUCCESS")
                                            {
                                                // Store raw SAP response details for [BACKGROUND_AP_POSTING_ERROR],
                                                // but keep the detailed timeout/reconcile message when the HTTP body was empty.
                                                dItem.LastRawErrCode = corrErrCode;
                                                dItem.LastRawErrMsg = (!string.IsNullOrWhiteSpace(hRes.ResponseBody)
                                                    && !string.Equals(corrErrMsg, "Unknown Service Layer error", StringComparison.Ordinal))
                                                    ? corrErrMsg
                                                    : errMsg;
                                                failedEmailLinesByHdr
                                                    .GetOrAdd(dItem.HdrDocEntry, _ => new ConcurrentBag<Models.EmailFailedLineInfo>())
                                                    .Add(new Models.EmailFailedLineInfo
                                                    {
                                                        LineId = dItem.LineId,
                                                        SrcDocEntry = dItem.SrcDocEntry,
                                                        ErrCode = errCode ?? string.Empty,
                                                        ErrMsg = errMsg ?? string.Empty,
                                                        IsUncertain = requiresManualReconcile
                                                    });
                                            }
                                        }
                                    }

                                    processedCnt++;
                                    postMsSum += pDur;
                                    if (pDur > maxPostMs)
                                    {
                                        maxPostMs = pDur;
                                        slowestDocRef = $"{dItem.HdrDocEntry}:{dItem.LineId}";
                                    }

                                    DateTime saveStartUtc = DateTime.UtcNow;
                                    var swSave = Stopwatch.StartNew();
                                    int dbBeforeOne = dbCalls;
                                    long oneDbMs = 0;
                                    bool saveOk = CallSaveOne(tenant, execId, tenantId, companyDb, envName, cmdTimeout, dItem, serviceInstance, saveNowStr, outcomeStr, apDe, apDn,
                                        httpCode, errCode, errMsg, hRes.ResponseBody, pStart, pEnd, pDur, prepMs, notifyPerDoc,
                                        ref dbCalls, ref oneDbMs, pendingNotifications, sharedSaveConn);
                                    if (saveOk && requiresManualReconcile)
                                    {
                                        MarkLineUncertainReconcile(tenant, cmdTimeout, dItem.HdrDocEntry, dItem.LineId, dItem.AttemptNo, errCode, errMsg, sharedSaveConn);
                                    }
                                    swSave.Stop();
                                    DateTime saveEndUtc = DateTime.UtcNow;
                                    saveDbMs += oneDbMs;
                                    totalDbMs += oneDbMs;
                                    dbSaveCalls += (dbCalls - dbBeforeOne);
                                    long totalDocMs = (long)Math.Max(0, (saveEndUtc - dItem.ClaimedUtc).TotalMilliseconds);
                                    long queueWaitMs = dItem.PostStartUtc > dItem.ClaimedUtc
                                        ? (long)Math.Max(0, (dItem.PostStartUtc - dItem.ClaimedUtc).TotalMilliseconds)
                                        : 0;

                                    if (!hRes.IsSuccess || pDur >= 5000)
                                    {
                                        TenXLogger.Info("APInvoiceSync", execId, tenantId, companyDb, "DOC_PERF",
                                            $"Env={envName}|Worker={wId}|HdrDocEntry={dItem.HdrDocEntry}|LineId={dItem.LineId}|GRPO={dItem.SrcDocEntry}|Outcome={outcomeStr}|SessionReused={itemReused}|QueueWaitMs={queueWaitMs}|AuthWaitMs={itemAuthWaitMs}|PostMs={pDur}|SetupMs={hRes.SetupMs}|WriteMs={hRes.WriteMs}|WaitMs={hRes.WaitMs}|ReadMs={hRes.ReadMs}|SaveMs={swSave.ElapsedMilliseconds}|TotalDocMs={totalDocMs}");
                                    }
                                    double docSec = pDur / 1000.0;
                                    string docErr = (!hRes.IsSuccess ? (dItem.LastRawErrMsg ?? errMsg) : (!saveOk ? "SAVE_ONE_FAILED" : string.Empty)) ?? string.Empty;
                                    PostingLogger.LogEvent(tenantId, "DOC", (hRes.IsSuccess && saveOk) ? "OK" : "FAIL", pDur,
                                        $"doc={dItem.HdrDocEntry}:{dItem.LineId} grpo={dItem.SrcDocEntry} apDocEntry={apDe} apDocNum={apDn} lines={dItem.ItemLineCount} worker={wId + 1} sec={docSec.ToString("F2", CultureInfo.InvariantCulture)} err={docErr}");
                                    if (!saveOk && !string.Equals(outcomeStr, "SUCCESS", StringComparison.OrdinalIgnoreCase))
                                    {
                                        PostingLogger.LogError(tenantId, "SAVE_ONE", $"{dItem.HdrDocEntry}:{dItem.LineId}", "SAVE_ONE_FAILED", errCode,
                                            $"SAVE_ONE failed or did not apply for GRPO={dItem.SrcDocEntry} apDocEntry={apDe} apDocNum={apDn}");
                                    }
                                    if (!hRes.IsSuccess)
                                    {
                                        EmitBackgroundApPostingErrorLog(
                                            execId, envName, tenantId, companyDb, dItem, wId, itemReused,
                                            hRes, dItem.LastRawErrCode ?? errCode, dItem.LastRawErrMsg ?? errMsg, outcomeStr, pDur, requiresManualReconcile);
                                    }
                                }
                                catch (Exception exCons)
                                {
                                    TenXLogger.Error("APInvoiceSync", execId, tenantId, companyDb, "CONSUMER_ITEM_ERROR",
                                        $"Env={envName}|HdrDocEntry={dItem.HdrDocEntry}|LineId={dItem.LineId}", exCons);
                                }
                            }
                        }
                        finally
                        {
                            if (sharedSaveConn != null && sharedSaveConn.State == ConnectionState.Open && claimedHeaders.Count > 0)
                            {
                                string batchRefreshTs = (DateTime.UtcNow + dbClockOffset).ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
                                foreach (int hdrDe in claimedHeaders.Keys)
                                {
                                    try
                                    {
                                        CallHdrRefresh(sharedSaveConn, cmdTimeout, hdrDe, serviceInstance, batchRefreshTs);
                                    }
                                    catch (Exception exBatchHdr)
                                    {
                                        TenXLogger.Warn("APInvoiceSync", execId, tenantId, companyDb, "BATCH_HDR_REFRESH_ERR",
                                            $"HdrDocEntry={hdrDe}|{exBatchHdr.Message}");
                                    }
                                }
                            }
                            sharedSaveConn?.Dispose();
                        }
                    }

                    queuedRemaining = workQueue.Count + unposted.Count;
                    if (cancellationToken.IsCancellationRequested || !workQueue.IsEmpty || !unposted.IsEmpty)
                    {
                        var leftoverHdrs = new HashSet<int>();
                        int leftoverCnt = 0;
                        while (workQueue.TryDequeue(out PreparedDocItem lItem))
                        {
                            leftoverHdrs.Add(lItem.HdrDocEntry);
                            leftoverCnt++;
                        }
                        foreach (var uItem in unposted)
                        {
                            leftoverHdrs.Add(uItem.HdrDocEntry);
                            leftoverCnt++;
                        }
                        if (leftoverCnt > 0)
                        {
                            unpostedCount += leftoverCnt;
                            string abortCode = cancellationToken.IsCancellationRequested ? "SERVICE_STOPPING" : "SL_POST_NOT_SENT";
                            string abortTs = (DateTime.UtcNow + dbClockOffset).ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
                            long releaseDbMs = 0;
                            ReleaseClaimOnLoginFailure(tenant, execId, tenantId, companyDb, cmdTimeout, leftoverHdrs, serviceInstance, abortTs, abortCode,
                                "Posting aborted or unposted due to " + abortCode, ref dbCalls, ref releaseDbMs);
                            saveDbMs += releaseDbMs;
                            totalDbMs += releaseDbMs;
                            TenXLogger.Warn("APInvoiceSync", execId, tenantId, companyDb, "ClaimReleased",
                                $"Env={envName}|AbortCode={abortCode}|Headers={leftoverHdrs.Count}|Count={leftoverCnt}");
                        }
                    }
                }
                swPostAndSave.Stop();
                postAndSaveMs = swPostAndSave.ElapsedMilliseconds;

                if (loginFillTask != null && !loginFillTask.IsCompleted)
                {
                    try { newLogins = loginFillTask.Result; }
                    catch (Exception exFill)
                    {
                        TenXLogger.Warn("APInvoiceSync", execId, tenantId, companyDb, "LOGIN_FILL_WAIT_ERR", exFill.Message);
                    }
                }

                if (!notifyPerDoc && pendingNotifications.Count > 0)
                {
                    pendingNotifications.RemoveAll(n => !string.IsNullOrWhiteSpace(n.GrpoNum));
                }
                if (pendingNotifications.Count > 0)
                {
                    if (string.IsNullOrWhiteSpace(slCfg.BaseUrl))
                    {
                        LoadServiceLayerConfig(tenant, execId, tenantId, companyDb, tenantPoolKey, cmdTimeout, out slCfg, out _, ref dbCalls, ref totalDbMs);
                    }
                    var swPostNot = Stopwatch.StartNew();
                    EnqueueAsyncNotification(tenantPoolKey, slCfg, pendingNotifications, execId, tenantId, companyDb, envName);
                    swPostNot.Stop();
                    totalNotifyMs += swPostNot.ElapsedMilliseconds;
                }

                totalSw.Stop();
                if (execStatus == "RUNNING")
                {
                    execStatus = failCnt > 0 && okCnt == 0 ? "COMPLETED_WITH_FAILURES" : (failCnt > 0 ? "PARTIAL" : "COMPLETED");
                }
                long avgPostMs = processedCnt > 0 ? (long)Math.Round(postMsSum / (double)processedCnt) : 0;
                double docsPerMin = swPostAndSave.ElapsedMilliseconds > 0
                    ? Math.Round((processedCnt * 60000.0) / swPostAndSave.ElapsedMilliseconds, 2)
                    : 0.0;

                string perfLine = $"ExecId={execId}|Env={envName}|ClaimMs={prepMs}|LoginMs={loginMs}|PostMs={postMsSum}|SaveMs={saveDbMs}|NotifyMs={totalNotifyMs}|Docs={postedDocCount}|Ok={okCnt}|Failed={failCnt}|AvgPostMs={avgPostMs}|DocsPerMin={docsPerMin.ToString("F2", CultureInfo.InvariantCulture)}|MaxParallelOverlap={maxConcurrentHttp}";
                TenXLogger.Info("APInvoiceSync", execId, tenantId, companyDb, "Perf", perfLine);
                TenXLogger.Info("APInvoiceSync", execId, tenantId, companyDb, "POSTING_RUN",
                    $"POSTING_RUN tenant={tenantId} picked={readyDocsCount} posted={okCnt} failed={failCnt} skipped={earlyDocsTotal} totalMs={totalSw.ElapsedMilliseconds}");
                if (readyDocsCount > 0)
                {
                    double runDocsPerMin = totalSw.ElapsedMilliseconds > 0
                        ? Math.Round((okCnt * 60000.0) / totalSw.ElapsedMilliseconds, 2)
                        : 0.0;
                    string timingSummary =
                        $"claimMs={prepMs} loginMs={loginMs} dupCheckMs={dupCheckMsSum} slPostMs={slPostMsSum} saveMs={saveDbMs} sweeperMs={sweeperMs} totalMs={totalSw.ElapsedMilliseconds} docsPerMin={runDocsPerMin.ToString("F2", CultureInfo.InvariantCulture)} avgDocMs={avgPostMs} slowestDocMs={maxPostMs} slowestDoc={slowestDocRef}";
                    TenXLogger.Info("APInvoiceSync", execId, tenantId, companyDb, "RUN_TIMING_SUMMARY", timingSummary);
                    PostingLogger.LogEvent(tenantId, "RUN_TIMING", "OK", totalSw.ElapsedMilliseconds, timingSummary);
                    PostingLogger.LogEvent(tenantId, "RUN_END", (execStatus == "COMPLETED" || execStatus == "IDLE") ? "OK" : "FAIL",
                        totalSw.ElapsedMilliseconds, $"status={execStatus} workers={workerCount} sec={(totalSw.ElapsedMilliseconds / 1000.0).ToString("F2", CultureInfo.InvariantCulture)} picked={readyDocsCount} posted={okCnt} failed={failCnt} uncertain={uncertainCnt} released={unpostedCount}");

                    try
                    {
                        foreach (int hdrDe in claimedHeaders.Keys)
                        {
                            string uCode = claimedHeaders.TryGetValue(hdrDe, out var hMeta) ? (hMeta.UsrCd ?? string.Empty) : string.Empty;
                            string rNo = claimedHeaders.TryGetValue(hdrDe, out var hMeta2) ? (hMeta2.ReqNo ?? $"BGAP-{hdrDe}") : $"BGAP-{hdrDe}";
                            string recEmail = string.Empty;
                            using (var eConn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                            {
                                eConn.Open();
                                recEmail = EmailNotificationService.LookupSapUserEmail(eConn, uCode, EmailNotificationService.LoadConfig().AdminRecipientsCsv);
                            }
                            var failList = failedEmailLinesByHdr.TryGetValue(hdrDe, out var bag)
                                ? bag.OrderBy(x => x.LineId).ToList()
                                : new List<Models.EmailFailedLineInfo>();
                            if (failCnt > 0 || failList.Count > 0)
                            {
                                EmailNotificationService.NotifyPostingErrorGrouped(tenantId, companyDb, hdrDe, rNo, recEmail, LastAttemptError ?? execStatus,
                                    uCode, readyDocsCount, okCnt, failCnt, uncertainCnt,
                                    execStartUtc.ToString("yyyy-MM-dd HH:mm:ss"), DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss"),
                                    totalSw.Elapsed.TotalSeconds, failList);
                            }
                            EmailNotificationService.NotifyRequestFinishedForRun(
                                tenantId, companyDb, execId, hdrDe, rNo, uCode, recEmail,
                                readyDocsCount, okCnt, failCnt, uncertainCnt,
                                execStartUtc.ToString("yyyy-MM-dd HH:mm:ss"), DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss"),
                                totalSw.Elapsed.TotalSeconds, failList);
                        }
                    }
                    catch { }
                }
                PostingStatsService.InvalidateCache();
                return $"Tenant={tenantId}: {perfLine}";
            }
            catch (Exception ex)
            {
                execStatus = "ERROR";
                LastFailureStage = "PROCESS_TENANT";
                LastException = ex;
                TenXLogger.Error("APInvoiceSync", execId, tenantId, companyDb, "BGPOST_ERROR", $"Env={envName}|{ex.Message}", ex);
                string errMsgLow = (ex.Message ?? string.Empty).ToLowerInvariant();
                string errType = (errMsgLow.Contains("column") || errMsgLow.Contains("table") || errMsgLow.Contains("procedure"))
                    ? "SCHEMA"
                    : ((ex.GetType().Name.IndexOf("Hana", StringComparison.OrdinalIgnoreCase) >= 0 || errMsgLow.Contains("timeout") || errMsgLow.Contains("connection"))
                        ? "CONNECTION"
                        : "UNEXPECTED");
                PostingLogger.LogError(tenantId, "PROCESS_TENANT", "-", errType, "", ex.Message, ex);
                PostingLogger.LogEvent(tenantId, "RUN_END", "FAIL", totalSw.ElapsedMilliseconds, $"status=ERROR");
                throw;
            }
            finally
            {
                totalSw.Stop();
                TenXLogger.Info("APInvoiceSync", execId, tenantId, companyDb, "JOB_EXEC_END",
                    $"ExecId={execId}|Env={envName}|StartUtc={execStartUtc:O}|EndUtc={DateTime.UtcNow:O}|DurationMs={totalSw.ElapsedMilliseconds}|Status={execStatus}|Claimed={claimedHeadersCount}|Ready={readyDocsCount}|Early={earlyDocsTotal}|InvalidPayload={invalidPayloadCount}|Posted={okCnt}|Failed={failCnt}|Skipped={earlyDocsTotal}|Released={unpostedCount}|Workers={workerCount}|DbCalls={dbCalls}|DbMs={totalDbMs}|LoginMs={loginMs}|PostAndSaveMs={postAndSaveMs}|NotifyMs={totalNotifyMs}|MaxOverlap={maxConcurrentHttp}");
                if (readyDocsCount > 0)
                {
                    long avgPostMsSummary = processedCnt > 0 ? (long)Math.Round(postMsSum / (double)processedCnt) : 0;
                    double elapsedMins = Math.Max(0.001, totalSw.Elapsed.TotalMinutes);
                    double docsPerMin = okCnt / elapsedMins;
                    int curActiveSummary = Volatile.Read(ref activeWorkers);
                    int idleWorkersSummary = Math.Max(0, workerCount - curActiveSummary);
                    TenXLogger.Info("APInvoiceSync", execId, tenantId, companyDb, "BGAP_CONCURRENCY_SUMMARY",
                        $"[BGAP_CONCURRENCY_SUMMARY] ConfiguredMaxWorkers={maxWorkers}|ActiveWorkers={curActiveSummary}|IdleWorkers={idleWorkersSummary}|QueuedLines={queuedRemaining}|ClaimedLines={readyDocsCount}|CompletedLines={okCnt}|FailedLines={failCnt}|UncertainLines={uncertainCnt}|AvgPostMs={avgPostMsSummary}|MaxPostMs={maxPostMs}|MaxOverlap={maxConcurrentHttp}|DocsPerMin={docsPerMin.ToString("F2", CultureInfo.InvariantCulture)}");
                }
                while (workerSessions.TryDequeue(out string retCookie))
                {
                    if (!string.IsNullOrWhiteSpace(retCookie) && sessionPool.Count < maxWorkers)
                    {
                        sessionPool.Enqueue(retCookie);
                    }
                }
                PostingLogger.Flush(2000);
            }
        }

        public static string BuildHangfireOwnerId(string machineName = null, int? pid = null)
        {
            string m = string.IsNullOrWhiteSpace(machineName) ? Environment.MachineName : machineName.Trim();
            int p = pid ?? Process.GetCurrentProcess().Id;
            return m + "-HF:" + p.ToString(CultureInfo.InvariantCulture);
        }

        public static bool IsHangfireOwner(string svcInst)
        {
            return !string.IsNullOrWhiteSpace(svcInst) && svcInst.IndexOf("-HF:", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        internal static bool HasActiveForeignOwnerClaim(TenantContext tenant, int cmdTimeout, int staleRecoveryMins, out int docEntry, out string owner, Func<IDbConnection> connFactory = null)
        {
            docEntry = 0;
            owner = string.Empty;
            try
            {
                using (var conn = connFactory != null ? connFactory() : HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                {
                    conn.Open();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandTimeout = cmdTimeout;
                        cmd.CommandText =
                            $"SELECT TOP 1 \"DocEntry\", COALESCE(\"U_SVCINST\", '') AS \"U_SVCINST\" " +
                            $"FROM \"{TblHdr}\" " +
                            $"WHERE \"U_STATUS\" = 'Posting' " +
                            $"  AND COALESCE(\"U_SVCINST\", '') <> '' " +
                            $"  AND UPPER(COALESCE(\"U_SVCINST\", '')) NOT LIKE '%-HF:%' " +
                            $"  AND TRIM(COALESCE(\"U_UPDTS\", '')) LIKE_REGEXPR '^[0-9]{{4}}-[0-9]{{2}}-[0-9]{{2}}[ T][0-9]{{2}}:[0-9]{{2}}:[0-9]{{2}}' " +
                            $"  AND SECONDS_BETWEEN(TO_TIMESTAMP(LEFT(REPLACE(TRIM(\"U_UPDTS\"), 'T', ' '), 19), 'YYYY-MM-DD HH24:MI:SS'), CURRENT_TIMESTAMP) < ? " +
                            $"ORDER BY \"DocEntry\" ASC";
                        AddParam(cmd, "Integer", staleRecoveryMins * 60);
                        using (var rdr = cmd.ExecuteReader())
                        {
                            if (rdr.Read())
                            {
                                docEntry = GetInt(rdr, "DocEntry");
                                owner = GetStr(rdr, "U_SVCINST");
                                return true;
                            }
                        }
                    }
                }
                return false;
            }
            catch (Exception ex)
            {
                owner = "CHECK_FAILED";
                TenXLogger.Error("APInvoiceSync", "-", tenant?.Id ?? "-", tenant?.CompanyDb ?? "-", "FOREIGN_OWNER_CHECK_ERR", ex.Message, ex);
                PostingLogger.LogError(tenant?.Id ?? "-", "FOREIGN_OWNER", "-", "HANA_CHECK", "", $"Foreign owner check failed: {ex.Message}", ex);
                return true;
            }
        }

        private static bool BackgroundTablesExist(TenantContext tenant, string execId, string tenantId, string companyDb, int cmdTimeout, ref int dbCallCount, ref long totalDbMs)
        {
            string key = $"{tenant.CompanyDb}|{tenant.HanaConnectionSource}";
            if (VerifiedTables.TryGetValue(key, out bool ok) && ok) return true;

            DateTime startUtc = DateTime.UtcNow;
            var sw = Stopwatch.StartNew();
            bool dbOk = false;
            int cnt = 0;
            string err = string.Empty;
            try
            {
                using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                {
                    conn.Open();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = "SELECT COUNT(*) FROM \"OUTB\" WHERE \"TableName\" IN ('TNX_BGPOST', 'TNX_BGPOST1')";
                        cmd.CommandTimeout = cmdTimeout;
                        dbCallCount++;
                        cnt = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
                        dbOk = true;
                        if (cnt >= 2)
                        {
                            VerifiedTables[key] = true;
                            return true;
                        }
                        return false;
                    }
                }
            }
            catch (Exception ex)
            {
                err = ex.Message;
                throw;
            }
            finally
            {
                sw.Stop();
                totalDbMs += sw.ElapsedMilliseconds;
                LogDbOp(execId, tenantId, companyDb, "OUTB_CHECK", startUtc, DateTime.UtcNow, sw.ElapsedMilliseconds, dbOk, cnt, err);
            }
        }

        private static bool EnsureProceduresExist(TenantContext tenant, string execId, string tenantId, string companyDb, int cmdTimeout, ref int dbCallCount, ref long totalDbMs)
        {
            string key = $"{tenant.CompanyDb}|{tenant.HanaConnectionSource}";
            if (VerifiedProcs.TryGetValue(key, out bool ok) && ok) return true;

            DateTime startUtc = DateTime.UtcNow;
            var sw = Stopwatch.StartNew();
            bool dbOk = false;
            int cnt = 0;
            string err = string.Empty;
            try
            {
                using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                {
                    conn.Open();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = $"SELECT COUNT(*) FROM SYS.PROCEDURES WHERE SCHEMA_NAME = CURRENT_SCHEMA AND PROCEDURE_NAME IN ('{ProcClaimPrepare}', '{ProcSaveOne}', '{ProcHdrRefresh}')";
                        cmd.CommandTimeout = cmdTimeout;
                        dbCallCount++;
                        cnt = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
                        dbOk = true;
                        if (cnt >= 3)
                        {
                            VerifiedProcs[key] = true;
                            return true;
                        }
                        return false;
                    }
                }
            }
            catch (Exception ex)
            {
                err = ex.Message;
                throw;
            }
            finally
            {
                sw.Stop();
                totalDbMs += sw.ElapsedMilliseconds;
                LogDbOp(execId, tenantId, companyDb, "SYS_PROCEDURES_CHECK", startUtc, DateTime.UtcNow, sw.ElapsedMilliseconds, dbOk, cnt, err);
            }
        }

        internal static bool CheckRequiredPostingSchemaColumns(
            TenantContext tenant,
            string envName,
            int cmdTimeout,
            out string missingColumn,
            out string missingTable,
            out string activeSchema)
        {
            missingColumn = string.Empty;
            missingTable = string.Empty;
            activeSchema = tenant?.CompanyDb ?? string.Empty;

            if (SchemaColumnCheckOverride != null)
            {
                var ov = SchemaColumnCheckOverride(tenant, envName);
                missingColumn = ov.MissingColumn ?? string.Empty;
                missingTable = ov.MissingTable ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(ov.ActiveSchema)) activeSchema = ov.ActiveSchema;
                return ov.Ok;
            }

            string cacheKey = $"{envName}|{tenant?.CompanyDb}|{tenant?.HanaConnection?.GetHashCode()}";
            if (VerifiedSchemaColumns.TryGetValue(cacheKey, out var cached) && DateTime.UtcNow < cached.ExpiresUtc)
            {
                missingColumn = cached.MissingColumn;
                missingTable = cached.MissingTable;
                activeSchema = cached.ActiveSchema;
                return cached.Ok;
            }

            try
            {
                using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                {
                    conn.Open();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandTimeout = cmdTimeout;
                        cmd.CommandText = "SELECT CURRENT_SCHEMA FROM DUMMY";
                        object schObj = cmd.ExecuteScalar();
                        if (schObj != null && schObj != DBNull.Value)
                            activeSchema = Convert.ToString(schObj, CultureInfo.InvariantCulture);

                        // Inspect procedure definition for U_BRNM reference
                        string procDef = string.Empty;
                        cmd.CommandText = $"SELECT DEFINITION FROM SYS.PROCEDURES WHERE SCHEMA_NAME = CURRENT_SCHEMA AND PROCEDURE_NAME IN ('{ProcClaimPrepare}', 'SP_TNX_BGPOST_BUILD_AP_JSON_FAST')";
                        using (var rdr = cmd.ExecuteReader())
                        {
                            while (rdr.Read())
                            {
                                procDef += " " + Convert.ToString(rdr[0], CultureInfo.InvariantCulture);
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(procDef) && procDef.IndexOf("U_BRNM", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            cmd.CommandText = "SELECT COUNT(*) FROM SYS.TABLE_COLUMNS WHERE SCHEMA_NAME = CURRENT_SCHEMA AND COLUMN_NAME = 'U_BRNM'";
                            int colCnt = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
                            if (colCnt == 0)
                            {
                                missingColumn = "U_BRNM";
                                missingTable = "OPCH/@TNX_BGPOST1";
                                var failRes = (false, missingColumn, missingTable, activeSchema, DateTime.UtcNow.AddMinutes(10));
                                VerifiedSchemaColumns[cacheKey] = failRes;
                                return false;
                            }
                        }
                    }
                }
                var okRes = (true, string.Empty, string.Empty, activeSchema, DateTime.UtcNow.AddMinutes(10));
                VerifiedSchemaColumns[cacheKey] = okRes;
                return true;
            }
            catch
            {
                // Do not falsely fail on transient inspection error; let normal HANA error handling report connectivity
                return true;
            }
        }

        private bool LoadServiceLayerConfig(TenantContext tenant, string execId, string tenantId, string companyDb, string cacheKey, int cmdTimeout, out SlConfig cfg, out string errOut, ref int dbCallCount, ref long totalDbMs)
        {
            errOut = string.Empty;
            if (CachedSlConfigs.TryGetValue(cacheKey, out cfg))
            {
                cfg.TimeoutMs = GetServiceLayerTimeoutMs();
                CachedSlConfigs[cacheKey] = cfg;
                return true;
            }

            cfg = new SlConfig { TimeoutMs = GetServiceLayerTimeoutMs() };
            string slUrlRaw = (tenant.ServiceLayerUrl ?? string.Empty).Trim();
            string slCompanyDb = (tenant.CompanyDb ?? string.Empty).Trim();
            string slUser = (tenant.SapUser ?? string.Empty).Trim();
            string slPass = (tenant.SapPassword ?? string.Empty).Trim();

            if (string.IsNullOrWhiteSpace(slUrlRaw) || string.IsNullOrWhiteSpace(slUser) || string.IsNullOrWhiteSpace(slPass))
            {
                DateTime startUtc = DateTime.UtcNow;
                var sw = Stopwatch.StartNew();
                bool dbOk = false;
                int rows = 0;
                string dbErr = string.Empty;
                try
                {
                    using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                    {
                        conn.Open();
                        using (var cmd = conn.CreateCommand())
                        {
                            cmd.CommandText = "SELECT COALESCE(\"U_UserID\", '') AS \"U_UserID\", COALESCE(\"U_Password\", '') AS \"U_Password\", COALESCE(\"U_URL\", '') AS \"U_URL\" FROM \"OADM\"";
                            cmd.CommandTimeout = cmdTimeout;
                            dbCallCount++;
                            using (var rdr = cmd.ExecuteReader())
                            {
                                if (rdr.Read())
                                {
                                    rows = 1;
                                    if (string.IsNullOrWhiteSpace(slUser)) slUser = Convert.ToString(rdr["U_UserID"], CultureInfo.InvariantCulture).Trim();
                                    if (string.IsNullOrWhiteSpace(slPass)) slPass = Convert.ToString(rdr["U_Password"], CultureInfo.InvariantCulture).Trim();
                                    if (string.IsNullOrWhiteSpace(slUrlRaw)) slUrlRaw = Convert.ToString(rdr["U_URL"], CultureInfo.InvariantCulture).Trim();
                                }
                            }
                            dbOk = true;
                        }
                    }
                }
                catch (Exception exDb)
                {
                    dbErr = exDb.Message;
                    throw;
                }
                finally
                {
                    sw.Stop();
                    totalDbMs += sw.ElapsedMilliseconds;
                    LogDbOp(execId, tenantId, companyDb, "OADM_SL_CONFIG", startUtc, DateTime.UtcNow, sw.ElapsedMilliseconds, dbOk, rows, dbErr);
                }
            }

            if (string.IsNullOrWhiteSpace(slUrlRaw) || string.IsNullOrWhiteSpace(slCompanyDb) || string.IsNullOrWhiteSpace(slUser) || string.IsNullOrWhiteSpace(slPass))
            {
                errOut = "Missing Service Layer configuration (ServiceLayerUrl, CompanyDb, SapUser, or SapPassword).";
                return false;
            }

            string normalizedUrl = NormalizeServiceLayerBaseUrl(slUrlRaw);
            if (!Uri.TryCreate(normalizedUrl, UriKind.Absolute, out Uri parsedUri) ||
                (parsedUri.Scheme != Uri.UriSchemeHttp && parsedUri.Scheme != Uri.UriSchemeHttps))
            {
                errOut = "Invalid ServiceLayerUrl format: " + slUrlRaw;
                return false;
            }

            cfg.BaseUrl = normalizedUrl;
            cfg.CompanyDb = slCompanyDb;
            cfg.UserName = slUser;
            cfg.Password = slPass;
            CachedSlConfigs[cacheKey] = cfg;
            return true;
        }

        private Task<int> StartSessionPoolFillAsync(
            string execId, string tenantId, string companyDb, string envName,
            SlConfig cfg, int missing, int staggerMs,
            ConcurrentQueue<string> workerSessions, Action<string> onError)
        {
            if (missing <= 0) return Task.FromResult(0);

            int createdCount = 0;
            Interlocked.Exchange(ref _poolFillRunning, 1);
            var tasks = new Task[missing];
            for (int idx = 0; idx < missing; idx++)
            {
                int localIdx = idx;
                tasks[localIdx] = Task.Run(() =>
                {
                    if (localIdx > 0 && staggerMs > 0) Thread.Sleep(localIdx * staggerMs);
                    string sCookie = string.Empty;
                    if (AcquireSessionWithRetry(cfg, execId, tenantId, companyDb, ref sCookie, out string sErr, localIdx, "Initial") && !string.IsNullOrWhiteSpace(sCookie))
                    {
                        workerSessions.Enqueue(sCookie);
                        Interlocked.Increment(ref createdCount);
                    }
                    else
                    {
                        onError?.Invoke(sErr);
                    }
                });
            }

            return Task.WhenAll(tasks).ContinueWith(_ =>
            {
                Interlocked.Exchange(ref _poolFillRunning, 0);
                return Volatile.Read(ref createdCount);
            });
        }

        private static bool AcquireSessionWithRetry(SlConfig cfg, ref string cookie, out string errOut, int idx, string mode)
        {
            return AcquireSessionWithRetry(cfg, "-", "-", cfg.CompanyDb ?? "-", ref cookie, out errOut, idx, mode);
        }

        private static bool AcquireSessionWithRetry(SlConfig cfg, string execId, string tenantId, string companyDb, ref string cookie, out string errOut, int idx, string mode)
        {
            errOut = string.Empty;
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                if (AcquireServiceLayerSession(cfg, execId, tenantId, companyDb, attempt, out cookie, out errOut, idx, mode))
                {
                    return true;
                }
                bool is299 = !string.IsNullOrEmpty(errOut) &&
                    (errOut.IndexOf("299", StringComparison.OrdinalIgnoreCase) >= 0 || errOut.IndexOf("SAML", StringComparison.OrdinalIgnoreCase) >= 0);
                if (!is299 || attempt >= 3)
                {
                    return false;
                }
                Thread.Sleep(1500 + (Math.Max(0, idx) * 250));
            }
            return false;
        }

        private static bool AcquireServiceLayerSession(SlConfig cfg, string execId, string tenantId, string companyDb, int attemptNo, out string sessionCookie, out string errOut, int sessionIdx, string authMode)
        {
            sessionCookie = string.Empty;
            errOut = string.Empty;
            if (LoginTransportOverride != null)
            {
                try
                {
                    string mockCookie = LoginTransportOverride(cfg);
                    if (!string.IsNullOrWhiteSpace(mockCookie))
                    {
                        sessionCookie = mockCookie;
                        return true;
                    }
                    errOut = "HTTP 500 (299): SAML Login Failed (mock)";
                    return false;
                }
                catch (Exception exMock)
                {
                    errOut = exMock.Message;
                    return false;
                }
            }
            string loginUrl = cfg.BaseUrl + "Login";
            DateTime startUtc = DateTime.UtcNow;
            var sw = Stopwatch.StartNew();
            int httpStatus = 0;
            bool isTimeout = false;
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(loginUrl);
                req.Method = "POST";
                req.ContentType = "application/json";
                req.ProtocolVersion = HttpVersion.Version11;
                req.KeepAlive = true;
                req.AllowAutoRedirect = false;
                req.CookieContainer = new CookieContainer();
                req.Proxy = null;
                req.Timeout = cfg.TimeoutMs;

                var payload = new Dictionary<string, string>
                {
                    { "CompanyDB", cfg.CompanyDb },
                    { "UserName", cfg.UserName },
                    { "Password", cfg.Password }
                };
                string jsonPayload = JsonConvert.SerializeObject(payload);
                using (var writer = new StreamWriter(req.GetRequestStream(), Utf8NoBom))
                {
                    writer.Write(jsonPayload);
                    writer.Flush();
                }

                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    httpStatus = (int)resp.StatusCode;
                    using (var rStream = resp.GetResponseStream())
                    {
                        if (rStream != null)
                        {
                            using (var reader = new StreamReader(rStream))
                            {
                                reader.ReadToEnd();
                            }
                        }
                    }
                    string b1Session = string.Empty;
                    string routeId = string.Empty;
                    var setCookies = resp.Headers.GetValues("Set-Cookie");
                    if (setCookies != null)
                    {
                        foreach (string rawCookie in setCookies)
                        {
                            if (string.IsNullOrWhiteSpace(rawCookie)) continue;
                            Match mSess = Regex.Match(rawCookie, @"(?:^|,\s*)B1SESSION=([^;]+)");
                            if (mSess.Success && string.IsNullOrEmpty(b1Session)) b1Session = mSess.Groups[1].Value.Trim();
                            Match mRoute = Regex.Match(rawCookie, @"(?:^|,\s*)ROUTEID=([^;]+)");
                            if (mRoute.Success && string.IsNullOrEmpty(routeId)) routeId = mRoute.Groups[1].Value.Trim();
                        }
                    }
                    if (!string.IsNullOrEmpty(b1Session))
                    {
                        sessionCookie = string.IsNullOrEmpty(routeId) ? b1Session : (b1Session + "|" + routeId);
                        sw.Stop();
                        string evType = string.Equals(authMode, "Reauth", StringComparison.OrdinalIgnoreCase) ? "REAUTH" : "NEW_LOGIN";
                        LogAuthEvent(execId, tenantId, companyDb, evType, authMode, sessionIdx, attemptNo,
                            cfg.BaseUrl, startUtc, DateTime.UtcNow, sw.ElapsedMilliseconds, httpStatus, true, string.Empty);
                        return true;
                    }
                }

                sw.Stop();
                errOut = "B1SESSION cookie not returned by Service Layer Login.";
                LogAuthEvent(execId, tenantId, companyDb, "AUTH_FAILED", authMode, sessionIdx, attemptNo,
                    cfg.BaseUrl, startUtc, DateTime.UtcNow, sw.ElapsedMilliseconds, httpStatus, false, errOut);
                return false;
            }
            catch (WebException ex)
            {
                sw.Stop();
                isTimeout = (ex.Status == WebExceptionStatus.Timeout);
                if (ex.Response is HttpWebResponse errResp)
                {
                    using (errResp)
                    {
                        httpStatus = (int)errResp.StatusCode;
                        using (var rStream = errResp.GetResponseStream())
                        {
                            if (rStream != null)
                            {
                                using (var reader = new StreamReader(rStream))
                                {
                                    errOut = reader.ReadToEnd();
                                }
                            }
                        }
                    }
                }
                else
                {
                    errOut = ex.Message;
                }
                LogAuthEvent(execId, tenantId, companyDb, isTimeout ? "TIMEOUT" : "AUTH_FAILED", authMode, sessionIdx, attemptNo,
                    cfg.BaseUrl, startUtc, DateTime.UtcNow, sw.ElapsedMilliseconds, httpStatus, false, errOut);
                TenXLogger.Warn("APInvoiceSync", execId, tenantId, companyDb, "SL_AUTH_ERROR",
                    $"Mode={authMode}|Idx={sessionIdx}|Url={SafeEndpointHost(loginUrl)}|Err={errOut}");
                return false;
            }
            catch (Exception ex)
            {
                sw.Stop();
                errOut = ex.Message;
                LogAuthEvent(execId, tenantId, companyDb, "AUTH_FAILED", authMode, sessionIdx, attemptNo,
                    cfg.BaseUrl, startUtc, DateTime.UtcNow, sw.ElapsedMilliseconds, httpStatus, false, errOut);
                TenXLogger.Error("APInvoiceSync", execId, tenantId, companyDb, "SL_AUTH_EXCEPTION",
                    $"Mode={authMode}|Idx={sessionIdx}|Url={SafeEndpointHost(loginUrl)}", ex);
                return false;
            }
        }

        private static bool IsSessionExpired301(SlPostResponse res)
        {
            string body = res.ResponseBody ?? string.Empty;
            return body.IndexOf("\"code\" : 301", StringComparison.OrdinalIgnoreCase) >= 0
                || body.IndexOf("\"code\":301", StringComparison.OrdinalIgnoreCase) >= 0
                || body.IndexOf("session already timeout", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        internal static SlPostResponse PostToServiceLayer(string sessionValue, string requestUrl, string jsonBody, int timeoutMs, bool preferNoContent = false)
        {
            if (PostTransportOverride != null)
            {
                return PostTransportOverride(sessionValue, requestUrl, jsonBody, timeoutMs, preferNoContent);
            }
            var res = new SlPostResponse();
            var swStage = Stopwatch.StartNew();
            try
            {
                var container = new CookieContainer();
                if (Uri.TryCreate(requestUrl, UriKind.Absolute, out Uri reqUri))
                {
                    string[] cookieParts = (sessionValue ?? string.Empty).Split('|');
                    if (cookieParts.Length > 0 && !string.IsNullOrWhiteSpace(cookieParts[0]))
                        container.Add(reqUri, new Cookie("B1SESSION", cookieParts[0].Trim(), "/"));
                    if (cookieParts.Length > 1 && !string.IsNullOrWhiteSpace(cookieParts[1]))
                        container.Add(reqUri, new Cookie("ROUTEID", cookieParts[1].Trim(), "/"));
                }

                var req = (HttpWebRequest)WebRequest.Create(requestUrl);
                req.CookieContainer = container;
                req.AllowAutoRedirect = false;
                req.ConnectionGroupName = sessionValue ?? string.Empty;
                req.Method = "POST";
                req.ContentType = "application/json; charset=utf-8";
                req.ProtocolVersion = HttpVersion.Version11;
                req.KeepAlive = true;
                req.Proxy = null;
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.Headers.Add(HttpRequestHeader.AcceptEncoding, "gzip,deflate");
                if (preferNoContent) req.Headers.Add("Prefer", "return-no-content");
                req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                res.SetupMs = swStage.ElapsedMilliseconds;

                swStage.Restart();
                using (var writer = new StreamWriter(req.GetRequestStream(), Utf8NoBom))
                {
                    writer.Write(jsonBody);
                    writer.Flush();
                }
                res.WriteMs = swStage.ElapsedMilliseconds;

                swStage.Restart();
                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    res.WaitMs = swStage.ElapsedMilliseconds;
                    res.StatusCode = resp.StatusCode;
                    res.StatusDescription = resp.StatusDescription ?? string.Empty;
                    res.ContentType = resp.ContentType ?? string.Empty;
                    res.SafeHeadersSummary = FormatSafeResponseHeaders(resp.Headers);
                    res.LocationHeader = resp.Headers["Location"] ?? string.Empty;
                    swStage.Restart();
                    using (var rStream = resp.GetResponseStream())
                    {
                        if (rStream != null)
                        {
                            using (var reader = new StreamReader(rStream))
                            {
                                res.ResponseBody = reader.ReadToEnd();
                            }
                        }
                        else
                        {
                            res.ResponseBody = string.Empty;
                        }
                    }
                    res.ResponseBodyEmpty = string.IsNullOrEmpty(res.ResponseBody);
                    res.ReadMs = swStage.ElapsedMilliseconds;
                    res.IsSuccess = (resp.StatusCode == HttpStatusCode.Created || resp.StatusCode == HttpStatusCode.OK || resp.StatusCode == HttpStatusCode.NoContent);
                }
            }
            catch (WebException ex)
            {
                res.WaitMs = swStage.ElapsedMilliseconds;
                res.IsSuccess = false;
                res.ExceptionType = ex.GetType().FullName;
                res.ExceptionMessage = ex.Message ?? string.Empty;
                res.InnerException = ex.InnerException != null ? $"{ex.InnerException.GetType().FullName}: {ex.InnerException.Message}" : string.Empty;
                res.StackTrace = ex.StackTrace ?? string.Empty;
                res.WebExceptionStatusName = ex.Status.ToString();

                if (ex.Response is HttpWebResponse errResp)
                {
                    using (errResp)
                    {
                        res.StatusCode = errResp.StatusCode;
                        res.StatusDescription = errResp.StatusDescription ?? string.Empty;
                        res.ContentType = errResp.ContentType ?? string.Empty;
                        res.SafeHeadersSummary = FormatSafeResponseHeaders(errResp.Headers);
                        swStage.Restart();
                        try
                        {
                            using (var rStream = errResp.GetResponseStream())
                            {
                                if (rStream != null)
                                {
                                    using (var reader = new StreamReader(rStream))
                                    {
                                        res.ResponseBody = reader.ReadToEnd();
                                    }
                                }
                                else
                                {
                                    res.ResponseBody = string.Empty;
                                }
                            }
                        }
                        catch (Exception streamEx)
                        {
                            res.ResponseReadError = $"{streamEx.GetType().Name}: {streamEx.Message}";
                            res.ResponseBody = string.Empty;
                        }
                        res.ResponseBodyEmpty = string.IsNullOrEmpty(res.ResponseBody);
                        res.ReadMs = swStage.ElapsedMilliseconds;
                        TenXLogger.Warn("APInvoiceSync", "-", "-", "-", "SL_POST_LIFECYCLE",
                            $"Stage=HttpError|Endpoint={SafeEndpointHost(requestUrl)}|HttpStatus={(int)errResp.StatusCode}|StatusDesc={res.StatusDescription}|ContentType={res.ContentType}|BodyLen={(res.ResponseBody ?? string.Empty).Length}|TimeoutMs={timeoutMs}|WaitMs={res.WaitMs}|ReadMs={res.ReadMs}");
                    }
                }
                else
                {
                    res.StatusCode = 0;
                    res.StatusDescription = ex.Status.ToString();
                    res.ResponseBody = string.Empty;
                    res.ResponseBodyEmpty = true;
                    string stage = ex.Status == WebExceptionStatus.Timeout ? "TimedOut" : "TransportError";
                    TenXLogger.Warn("APInvoiceSync", "-", "-", "-", "SL_POST_LIFECYCLE",
                        $"Stage={stage}|Endpoint={SafeEndpointHost(requestUrl)}|WebStatus={ex.Status}|TimeoutMs={timeoutMs}|ElapsedMs={res.WaitMs}|Err={ex.Message}");
                }
            }
            catch (Exception ex)
            {
                res.WaitMs = swStage.ElapsedMilliseconds;
                res.IsSuccess = false;
                res.StatusCode = 0;
                res.StatusDescription = ex.GetType().Name;
                res.ExceptionType = ex.GetType().FullName;
                res.ExceptionMessage = ex.Message ?? string.Empty;
                res.InnerException = ex.InnerException != null ? $"{ex.InnerException.GetType().FullName}: {ex.InnerException.Message}" : string.Empty;
                res.StackTrace = ex.StackTrace ?? string.Empty;
                res.ResponseBody = string.Empty;
                res.ResponseBodyEmpty = true;
                TenXLogger.Warn("APInvoiceSync", "-", "-", "-", "SL_POST_LIFECYCLE",
                    $"Stage=TransportException|Endpoint={SafeEndpointHost(requestUrl)}|TimeoutMs={timeoutMs}|ElapsedMs={res.WaitMs}|Err={ex.Message}");
            }
            return res;
        }

        internal static SlPostResponse? CheckExistingSapApInvoiceBeforePost(TenantContext tenant, int srcDocEntry, string cardCode, IDbConnection pooledConn = null, Func<IDbConnection> fallbackConnFactory = null)
        {
            if (PrePostCheckOverride != null)
            {
                return PrePostCheckOverride(tenant, srcDocEntry, cardCode);
            }
            if (tenant == null || string.IsNullOrWhiteSpace(tenant.HanaConnection) || srcDocEntry <= 0)
            {
                return null;
            }
            for (int attempt = 1; attempt <= 2; attempt++)
            {
                bool usePooled = (attempt == 1 && pooledConn != null);
                IDbConnection conn = usePooled
                    ? pooledConn
                    : (fallbackConnFactory != null ? fallbackConnFactory() : HanaConnectionFactory.CreateConnection(tenant.HanaConnection));
                bool ownsConn = !usePooled;
                try
                {
                    var matches = new List<(string DocEntry, string DocNum, string DocStatus, string Canceled)>();
                    if (conn.State != ConnectionState.Open) conn.Open();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandTimeout = 30;
                        string cardFilter = !string.IsNullOrWhiteSpace(cardCode) ? "AND T0.\"CardCode\" = ? " : string.Empty;
                        cmd.CommandText =
                            "SELECT DISTINCT T0.\"DocEntry\", T0.\"DocNum\", COALESCE(T0.\"DocStatus\", '') AS \"DocStatus\", COALESCE(T0.\"CANCELED\", 'N') AS \"CANCELED\" " +
                            "FROM \"OPCH\" T0 " +
                            "INNER JOIN \"PCH1\" T1 ON T1.\"DocEntry\" = T0.\"DocEntry\" " +
                            "WHERE T1.\"BaseType\" = 20 AND T1.\"BaseEntry\" = ? " +
                            cardFilter +
                            "LIMIT 2";
                        AddParam(cmd, "Integer", srcDocEntry);
                        if (!string.IsNullOrWhiteSpace(cardCode))
                        {
                            AddParam(cmd, "NVarChar", cardCode.Trim());
                        }
                        using (var rdr = cmd.ExecuteReader())
                        {
                            while (rdr.Read())
                            {
                                matches.Add((
                                    Convert.ToString(rdr["DocEntry"], CultureInfo.InvariantCulture)?.Trim() ?? string.Empty,
                                    Convert.ToString(rdr["DocNum"], CultureInfo.InvariantCulture)?.Trim() ?? string.Empty,
                                    Convert.ToString(rdr["DocStatus"], CultureInfo.InvariantCulture)?.Trim() ?? string.Empty,
                                    Convert.ToString(rdr["CANCELED"], CultureInfo.InvariantCulture)?.Trim() ?? "N"));
                            }
                        }
                    }
                    if (matches.Count == 0)
                    {
                        return null;
                    }
                    if (matches.Count > 1)
                    {
                        return new SlPostResponse
                        {
                            IsSuccess = false,
                            StatusCode = 0,
                            StatusDescription = "PrePostLookupAmbiguous",
                            WebExceptionStatusName = "PrePostLookupAmbiguous",
                            ExceptionMessage = $"Pre-POST check found {matches.Count} matching AP Invoices for GRPO {srcDocEntry}; kept uncertain to prevent duplicate.",
                            ResponseBody = string.Empty,
                            ResponseBodyEmpty = true
                        };
                    }
                    var m = matches[0];
                    if (string.Equals(m.Canceled, "Y", StringComparison.OrdinalIgnoreCase))
                    {
                        return new SlPostResponse
                        {
                            IsSuccess = false,
                            StatusCode = (HttpStatusCode)409,
                            StatusDescription = "CancelledSapDocumentExists",
                            ResponseBody = JsonConvert.SerializeObject(new { error = new { code = -10, message = new { value = $"Cancelled AP Invoice already exists in SAP (DocEntry={m.DocEntry}, DocNum={m.DocNum})." } } }),
                            ResponseBodyEmpty = false
                        };
                    }
                    if (string.IsNullOrWhiteSpace(m.DocStatus))
                    {
                        return new SlPostResponse
                        {
                            IsSuccess = false,
                            StatusCode = 0,
                            StatusDescription = "PrePostStatusUnknown",
                            WebExceptionStatusName = "PrePostStatusUnknown",
                            ExceptionMessage = $"Pre-POST check found AP Invoice DocEntry={m.DocEntry} but DocStatus is empty; kept uncertain.",
                            ResponseBody = string.Empty,
                            ResponseBodyEmpty = true
                        };
                    }
                    return new SlPostResponse
                    {
                        IsSuccess = true,
                        StatusCode = HttpStatusCode.OK,
                        StatusDescription = m.DocStatus == "C" ? "ExistingClosed" : "ExistingOpen",
                        ResponseBody = JsonConvert.SerializeObject(new { DocEntry = m.DocEntry, DocNum = m.DocNum, DocumentStatus = m.DocStatus }),
                        ResponseBodyEmpty = false
                    };
                }
                catch (Exception ex)
                {
                    if (usePooled)
                    {
                        try { pooledConn.Dispose(); } catch { }
                        TenXLogger.Warn("APInvoiceSync", "-", tenant.Id, tenant.CompanyDb, "PREPOST_POOLED_CONN_RETRY",
                            $"Pooled HANA lookup failed for GRPO={srcDocEntry} ({ex.Message}); retrying on fresh connection.");
                        continue;
                    }
                    return new SlPostResponse
                    {
                        IsSuccess = false,
                        StatusCode = 0,
                        StatusDescription = "PrePostLookupError",
                        WebExceptionStatusName = "PrePostLookupError",
                        ExceptionType = ex.GetType().FullName,
                        ExceptionMessage = $"Pre-POST SAP lookup failed ({ex.Message}); nothing sent to Service Layer.",
                        ResponseBody = string.Empty,
                        ResponseBodyEmpty = true
                    };
                }
                finally
                {
                    if (ownsConn && conn != null)
                    {
                        try { conn.Dispose(); } catch { }
                    }
                }
            }
            return null;
        }

        internal static string LookupApInvoiceDocNumFromSap(TenantContext tenant, string docEntry)
        {
            if (tenant == null || string.IsNullOrWhiteSpace(tenant.HanaConnection) || !int.TryParse(docEntry, out int de) || de <= 0)
            {
                return string.Empty;
            }
            try
            {
                using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                {
                    conn.Open();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandTimeout = 15;
                        cmd.CommandText = "SELECT TO_NVARCHAR(\"DocNum\") FROM \"OPCH\" WHERE \"DocEntry\" = ? LIMIT 1";
                        AddParam(cmd, "Integer", de);
                        object val = cmd.ExecuteScalar();
                        return val == null || val == DBNull.Value ? string.Empty : Convert.ToString(val, CultureInfo.InvariantCulture).Trim();
                    }
                }
            }
            catch (Exception ex)
            {
                TenXLogger.Warn("APInvoiceSync", "-", tenant?.Id ?? "-", tenant?.CompanyDb ?? "-", "LOOKUP_DOCNUM_ERR", ex.Message);
                return string.Empty;
            }
        }

        internal static int SweepUncertainDocuments(
            TenantContext tenant, string execId, string tenantId, string companyDb, string envName,
            int cmdTimeout, string serviceInstance, bool bypassInterval = false)
        {
            return SweepUncertainDocuments(tenant, execId, tenantId, companyDb, envName, cmdTimeout, serviceInstance, bypassInterval, out _, out _);
        }

        internal static int SweepUncertainDocuments(
            TenantContext tenant, string execId, string tenantId, string companyDb, string envName,
            int cmdTimeout, string serviceInstance, bool bypassInterval, out int checkedCount, out int ambiguousCount)
        {
            checkedCount = 0;
            ambiguousCount = 0;
            if (tenant == null || string.IsNullOrWhiteSpace(tenant.HanaConnection)) return 0;
            if (!bypassInterval)
            {
                DateTime nowUtc = DateTime.UtcNow;
                if (LastSweeperRunUtc.TryGetValue(tenantId, out DateTime prevUtc) && (nowUtc - prevUtc).TotalSeconds < 30)
                {
                    return 0;
                }
                LastSweeperRunUtc[tenantId] = nowUtc;
            }
            if (!SweeperInFlight.TryAdd(tenantId, 1))
            {
                return 0;
            }
            int recovered = 0;
            try
            {
                var refreshedHdrs = new HashSet<int>();
                string nowStr = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
                using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                {
                    conn.Open();
                    int staleRecoveryMins = ResolveIntSetting(CentralConfigProvider.GetLoadedConfigIfAvailable()?.ApProcessing?.StalePostingRecoveryMinutes, "StalePostingRecoveryMinutes", 30, 0, 1440);
                    if (staleRecoveryMins < 5) staleRecoveryMins = 30;
                    int minStaleFromTimeout = (int)Math.Ceiling(GetServiceLayerTimeoutMs() / 60000.0) + 5;
                    if (staleRecoveryMins < minStaleFromTimeout) staleRecoveryMins = minStaleFromTimeout;

                    int lastDocEntry = 0;
                    int lastLineId = 0;
                    const int maxPages = 100;
                    for (int page = 0; page < maxPages; page++)
                    {
                        var candidates = new List<PreparedDocItem>();
                        using (var cmd = conn.CreateCommand())
                        {
                            cmd.CommandTimeout = cmdTimeout;
                            cmd.CommandText = BuildSweeperCandidateQuery();
                            AddParam(cmd, "NVarChar", BuildHangfireOwnerId());
                            AddParam(cmd, "Integer", staleRecoveryMins * 60);
                            AddParam(cmd, "Integer", lastDocEntry);
                            AddParam(cmd, "Integer", lastDocEntry);
                            AddParam(cmd, "Integer", lastLineId);
                            using (var rdr = cmd.ExecuteReader())
                            {
                                while (rdr.Read())
                                {
                                    candidates.Add(new PreparedDocItem
                                    {
                                        HdrDocEntry = Convert.ToInt32(rdr["DocEntry"], CultureInfo.InvariantCulture),
                                        LineId = Convert.ToInt32(rdr["LineId"], CultureInfo.InvariantCulture),
                                        SrcDocEntry = Convert.ToInt32(rdr["U_SRCDE"], CultureInfo.InvariantCulture),
                                        SrcDocNum = Convert.ToString(rdr["U_SRCDN"], CultureInfo.InvariantCulture)?.Trim() ?? string.Empty,
                                        CardCode = Convert.ToString(rdr["U_CARDCD"], CultureInfo.InvariantCulture)?.Trim() ?? string.Empty,
                                        AttemptNo = Convert.ToInt32(rdr["U_ATTEMP"], CultureInfo.InvariantCulture),
                                        PayloadJson = Convert.ToString(rdr["U_RESDE"], CultureInfo.InvariantCulture)?.Trim() ?? string.Empty
                                    });
                                }
                            }
                        }
                        if (candidates.Count == 0) break;

                        foreach (var c in candidates)
                        {
                            checkedCount++;
                            string existingResDe = c.PayloadJson ?? string.Empty;
                            if (!string.IsNullOrWhiteSpace(existingResDe))
                            {
                                string docNumOnly = LookupApInvoiceDocNumFromSap(tenant, existingResDe);
                                if (!string.IsNullOrWhiteSpace(docNumOnly))
                                {
                                    int dummyCalls = 0;
                                    long dummyMs = 0;
                                    if (CallSaveOne(tenant, execId, tenantId, companyDb, envName, cmdTimeout, c, serviceInstance, nowStr,
                                        "SUCCESS", existingResDe, docNumOnly, 200, string.Empty,
                                        $"Recovered missing DocNum for existing AP Invoice DocEntry: {existingResDe}, DocNum: {docNumOnly}.",
                                        string.Empty, nowStr, nowStr, 0, 0, false, ref dummyCalls, ref dummyMs, null, conn))
                                    {
                                        recovered++;
                                        refreshedHdrs.Add(c.HdrDocEntry);
                                    }
                                }
                                continue;
                            }
                            var rec = ReconcileUncertainPostWithSap(tenant, c.SrcDocEntry, c.CardCode, null);
                            if (rec.State == UncertainReconcileState.ConfirmedExists && !string.IsNullOrWhiteSpace(rec.DocEntry))
                            {
                                object docLock = SweeperDocEntryLocks.GetOrAdd(tenantId + "|" + rec.DocEntry, _ => new object());
                                lock (docLock)
                                {
                                    string docNum = !string.IsNullOrWhiteSpace(rec.DocNum) ? rec.DocNum : LookupApInvoiceDocNumFromSap(tenant, rec.DocEntry);
                                    int dummyCalls = 0;
                                    long dummyMs = 0;
                                    using (var tx = conn.BeginTransaction())
                                    {
                                        using (var lockCmd = conn.CreateCommand())
                                        {
                                            lockCmd.Transaction = tx;
                                            lockCmd.CommandTimeout = cmdTimeout;
                                            lockCmd.CommandText = $"SELECT \"DocEntry\" FROM \"{TblDtl}\" WHERE \"DocEntry\" = ? AND \"LineId\" = ? FOR UPDATE";
                                            AddParam(lockCmd, "Integer", c.HdrDocEntry);
                                            AddParam(lockCmd, "Integer", c.LineId);
                                            lockCmd.ExecuteScalar();
                                        }
                                        bool saved = CallSaveOne(tenant, execId, tenantId, companyDb, envName, cmdTimeout, c, string.Empty, nowStr,
                                            "SUCCESS", rec.DocEntry, docNum, 200, string.Empty,
                                            $"Previous SAP posting recovered — Existing AP Invoice linked successfully. DocEntry: {rec.DocEntry}, DocNum: {docNum}.",
                                            string.Empty, nowStr, nowStr, 0, 0, false, ref dummyCalls, ref dummyMs, null, conn, tx);
                                        tx.Commit();
                                        if (saved)
                                        {
                                            recovered++;
                                            refreshedHdrs.Add(c.HdrDocEntry);
                                            PostingLogger.LogEvent(tenantId, "RECONCILE_LINKED", "OK", 0,
                                                $"doc={c.HdrDocEntry}:{c.LineId} grpo={c.SrcDocEntry} apDocEntry={rec.DocEntry} apDocNum={docNum}");
                                        }
                                    }
                                }
                            }
                            else if (rec.State == UncertainReconcileState.Inconclusive)
                            {
                                ambiguousCount++;
                                PostingLogger.LogEvent(tenantId, "UNCERTAIN_AMBIGUOUS", "WARN", 0,
                                    $"doc={c.HdrDocEntry}:{c.LineId} grpo={c.SrcDocEntry}");
                            }
                        }

                        var lastItem = candidates[candidates.Count - 1];
                        if (lastItem.HdrDocEntry < lastDocEntry || (lastItem.HdrDocEntry == lastDocEntry && lastItem.LineId <= lastLineId))
                        {
                            break;
                        }
                        lastDocEntry = lastItem.HdrDocEntry;
                        lastLineId = lastItem.LineId;
                        if (candidates.Count < 50) break;
                    }
                    if (checkedCount == 0) return 0;
                    string refreshNowStr = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
                    foreach (int hdrDe in refreshedHdrs)
                    {
                        try
                        {
                            CallHdrRefresh(conn, cmdTimeout, hdrDe, serviceInstance, refreshNowStr);
                        }
                        catch (Exception exHdr)
                        {
                            TenXLogger.Error("APInvoiceSync", execId, tenantId, companyDb, "SWEEPER_HDR_REFRESH_ERR", $"HdrDocEntry={hdrDe}|{exHdr.Message}", exHdr);
                            PostingLogger.LogError(tenantId, "HDR_REFRESH", hdrDe.ToString(CultureInfo.InvariantCulture), "SWEEP", "", exHdr.Message, exHdr);
                        }
                    }
                    try
                    {
                        using (var clrCmd = conn.CreateCommand())
                        {
                            clrCmd.CommandTimeout = cmdTimeout;
                            clrCmd.CommandText =
                                $"UPDATE \"{TblDtl}\" SET \"U_ERRCD\" = '', \"U_CURSTG\" = 'POSTING_COMPLETED' " +
                                $"WHERE \"U_DOCSTS\" = 'COMPLETED' AND COALESCE(\"U_RESDE\", '') <> '' " +
                                $"AND (COALESCE(\"U_ERRCD\", '') <> '' OR COALESCE(\"U_CURSTG\", '') LIKE 'UNCERTAIN%')";
                            clrCmd.ExecuteNonQuery();
                        }
                    }
                    catch (Exception exClr)
                    {
                        TenXLogger.Warn("APInvoiceSync", execId, tenantId, companyDb, "SWEEPER_CLEAR_ERR", exClr.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                TenXLogger.Warn("APInvoiceSync", execId, tenantId, companyDb, "UNCERTAIN_SWEEPER_ERR", ex.Message);
            }
            finally
            {
                SweeperInFlight.TryRemove(tenantId, out _);
            }
            return recovered;
        }

        internal static string ResolveUncertainPostOutcome(
            TenantContext tenant, int srcDocEntry, int httpCode, bool isTimeout,
            string rawErrCode, string rawErrMsg,
            out string apDocEntry, out string apDocNum,
            out string finalErrCode, out string finalErrMsg, out bool requiresManualReconcile,
            string cardCode = null, DateTime? postStartUtc = null)
        {
            apDocEntry = string.Empty;
            apDocNum = string.Empty;
            finalErrCode = rawErrCode;
            finalErrMsg = rawErrMsg;
            requiresManualReconcile = false;

            UncertainReconcileResult rec = ReconcileUncertainPostWithSap(tenant, srcDocEntry, cardCode, postStartUtc);
            if (rec.State == UncertainReconcileState.ConfirmedExists)
            {
                apDocEntry = rec.DocEntry ?? string.Empty;
                apDocNum = rec.DocNum ?? string.Empty;
                finalErrCode = string.Empty;
                finalErrMsg = string.Empty;
                return "SUCCESS";
            }

            if (rec.State == UncertainReconcileState.ConfirmedAbsent)
            {
                if (isTimeout || httpCode == 0 || httpCode == 408 || httpCode == 504)
                {
                    requiresManualReconcile = true;
                    finalErrCode = "UNCERTAIN_5XX";
                    finalErrMsg = $"Service Layer request timed out (HTTP {httpCode}); immediate OPCH check found 0 rows, but SAP may still commit late. Kept UNCERTAIN_RECONCILE to prevent duplicates. ({rawErrMsg})";
                    return "UNCERTAIN_5XX";
                }
                finalErrCode = rawErrCode;
                finalErrMsg = rawErrMsg;
                return "FAILED";
            }

            requiresManualReconcile = true;
            finalErrCode = "UNCERTAIN_5XX";
            finalErrMsg = $"Posting status uncertain after {(isTimeout ? "Service Layer timeout" : $"HTTP {httpCode}")} and SAP OPCH reconciliation was inconclusive ({rec.Detail}). Manual verification required before retry.";
            return "UNCERTAIN_5XX";
        }

        internal static UncertainReconcileResult ReconcileUncertainPostWithSap(TenantContext tenant, int srcDocEntry, string cardCode = null, DateTime? postStartUtc = null)
        {
            if (ReconcileTransportOverride != null)
            {
                return ReconcileTransportOverride(srcDocEntry);
            }
            if (tenant == null || string.IsNullOrWhiteSpace(tenant.HanaConnection) || srcDocEntry <= 0)
            {
                return new UncertainReconcileResult
                {
                    State = UncertainReconcileState.Inconclusive,
                    Detail = "Missing tenant HANA connection or source GRPO DocEntry"
                };
            }
            try
            {
                var matches = new List<(string DocEntry, string DocNum)>();
                using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                {
                    conn.Open();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandTimeout = 30;
                        string cardFilter = !string.IsNullOrWhiteSpace(cardCode) ? "AND T0.\"CardCode\" = ? " : string.Empty;
                        string dateFilter = (postStartUtc.HasValue && postStartUtc.Value > DateTime.MinValue) ? "AND T0.\"CreateDate\" >= ? " : string.Empty;
                        cmd.CommandText =
                            "SELECT DISTINCT T0.\"DocEntry\", T0.\"DocNum\" " +
                            "FROM \"OPCH\" T0 " +
                            "INNER JOIN \"PCH1\" T1 ON T1.\"DocEntry\" = T0.\"DocEntry\" " +
                            "WHERE T0.\"CANCELED\" = 'N' AND T1.\"BaseType\" = 20 AND T1.\"BaseEntry\" = ? " +
                            cardFilter +
                            dateFilter +
                            "AND NOT EXISTS (SELECT 1 FROM \"@TNX_BGPOST1\" R WHERE COALESCE(R.\"U_RESDE\", '') = TO_NVARCHAR(T0.\"DocEntry\")) " +
                            "LIMIT 2";
                        AddParam(cmd, "Integer", srcDocEntry);
                        if (!string.IsNullOrWhiteSpace(cardCode))
                        {
                            AddParam(cmd, "NVarChar", cardCode.Trim());
                        }
                        if (postStartUtc.HasValue && postStartUtc.Value > DateTime.MinValue)
                        {
                            AddParam(cmd, "NVarChar", postStartUtc.Value.AddHours(-12).ToString("yyyyMMdd", CultureInfo.InvariantCulture));
                        }
                        using (var rdr = cmd.ExecuteReader())
                        {
                            while (rdr.Read())
                            {
                                matches.Add((
                                    Convert.ToString(rdr["DocEntry"], CultureInfo.InvariantCulture),
                                    Convert.ToString(rdr["DocNum"], CultureInfo.InvariantCulture)
                                ));
                            }
                        }
                    }
                }
                if (matches.Count == 0)
                {
                    return new UncertainReconcileResult { State = UncertainReconcileState.ConfirmedAbsent };
                }
                if (matches.Count == 1)
                {
                    return new UncertainReconcileResult
                    {
                        State = UncertainReconcileState.ConfirmedExists,
                        DocEntry = matches[0].DocEntry,
                        DocNum = matches[0].DocNum
                    };
                }
                return new UncertainReconcileResult
                {
                    State = UncertainReconcileState.Inconclusive,
                    Detail = "Multiple unlinked OPCH candidates reference this GRPO; cannot prove unique ownership without manual verification."
                };
            }
            catch (Exception ex)
            {
                return new UncertainReconcileResult
                {
                    State = UncertainReconcileState.Inconclusive,
                    Detail = ex.Message
                };
            }
        }

        internal static string FetchFreshLineState(IDbConnection conn, IDbTransaction tx, int cmdTimeout, int hdrDocEntry, int lineId)
        {
            if (conn == null || conn.State != ConnectionState.Open) return "conn_unavailable";
            try
            {
                using (var cmd = conn.CreateCommand())
                {
                    if (tx != null) cmd.Transaction = tx;
                    cmd.CommandTimeout = cmdTimeout;
                    cmd.CommandText =
                        $"SELECT COALESCE(\"U_DOCSTS\", '') AS \"U_DOCSTS\", COALESCE(\"U_CURSTG\", '') AS \"U_CURSTG\", " +
                        $"COALESCE(\"U_SVCINST\", '') AS \"U_SVCINST\", COALESCE(\"U_ATTEMP\", 0) AS \"U_ATTEMP\", " +
                        $"COALESCE(\"U_RESDE\", '') AS \"U_RESDE\", COALESCE(\"U_RESDN\", '') AS \"U_RESDN\" " +
                        $"FROM \"{TblDtl}\" WHERE \"DocEntry\" = ? AND \"LineId\" = ?";
                    AddParam(cmd, "Integer", hdrDocEntry);
                    AddParam(cmd, "Integer", lineId);
                    using (var rdr = cmd.ExecuteReader())
                    {
                        if (rdr.Read())
                        {
                            return $"U_DOCSTS={GetStr(rdr, "U_DOCSTS")} U_CURSTG={GetStr(rdr, "U_CURSTG")} U_SVCINST={GetStr(rdr, "U_SVCINST")} U_ATTEMP={GetInt(rdr, "U_ATTEMP")} U_RESDE={GetStr(rdr, "U_RESDE")} U_RESDN={GetStr(rdr, "U_RESDN")}";
                        }
                        return "row_not_found";
                    }
                }
            }
            catch (Exception ex)
            {
                return $"state_fetch_err={ex.Message}";
            }
        }

        internal static bool HandOffNotAppliedSuccessToSweeper(
            TenantContext tenant, int cmdTimeout, PreparedDocItem item, string apDocEntry, string apDocNum,
            string freshState, IDbConnection sharedConn, IDbTransaction sharedTx = null)
        {
            if (item == null) return false;
            object lineLock = SweeperDocEntryLocks.GetOrAdd((tenant?.Id ?? "-") + "|LINE|" + item.HdrDocEntry + "|" + item.LineId, _ => new object());
            lock (lineLock)
            {
                IDbConnection conn = (sharedConn != null && sharedConn.State == ConnectionState.Open) ? sharedConn : null;
                bool ownsConn = false;
                try
                {
                    if (conn == null && tenant != null && !string.IsNullOrWhiteSpace(tenant.HanaConnection))
                    {
                        conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection);
                        conn.Open();
                        ownsConn = true;
                    }
                    if (conn == null) return false;

                    IDbTransaction localTx = (!ownsConn && sharedTx != null) ? sharedTx : conn.BeginTransaction();
                    bool ownsTx = (localTx != null && localTx != sharedTx);
                    try
                    {
                        using (var lockCmd = conn.CreateCommand())
                        {
                            if (localTx != null) lockCmd.Transaction = localTx;
                            lockCmd.CommandTimeout = cmdTimeout;
                            lockCmd.CommandText = $"SELECT \"DocEntry\" FROM \"{TblDtl}\" WHERE \"DocEntry\" = ? AND \"LineId\" = ? FOR UPDATE";
                            AddParam(lockCmd, "Integer", item.HdrDocEntry);
                            AddParam(lockCmd, "Integer", item.LineId);
                            lockCmd.ExecuteScalar();
                        }
                        using (var cmd = conn.CreateCommand())
                        {
                            if (localTx != null) cmd.Transaction = localTx;
                            cmd.CommandTimeout = cmdTimeout;
                            cmd.CommandText =
                                $"UPDATE \"{TblDtl}\" SET \"U_DOCSTS\" = 'FAILED', \"U_CURSTG\" = 'UNCERTAIN_RECONCILE', \"U_ERRCD\" = 'UNCERTAIN_5XX', " +
                                $"\"U_SVCINST\" = '', \"U_ERRMSG\" = ?, \"U_UPDTS\" = TO_NVARCHAR(CURRENT_TIMESTAMP, 'YYYY-MM-DD HH24:MI:SS.FF3') " +
                                $"WHERE \"DocEntry\" = ? AND \"LineId\" = ? " +
                                $"  AND COALESCE(\"U_RESDE\", '') = '' " +
                                $"  AND COALESCE(\"U_DOCSTS\", '') <> 'COMPLETED' " +
                                $"  AND COALESCE(\"U_CURSTG\", '') <> 'UNCERTAIN_RECONCILE' " +
                                $"  AND COALESCE(\"U_ERRCD\", '') <> 'UNCERTAIN_5XX'";
                            AddParam(cmd, "NClob", $"SAVE_ONE Applied=0 after SAP SUCCESS (grpo={item.SrcDocEntry}, apDocEntry={apDocEntry}, apDocNum={apDocNum}); handed to sweeper ({freshState}).");
                            AddParam(cmd, "Integer", item.HdrDocEntry);
                            AddParam(cmd, "Integer", item.LineId);
                            int rows = cmd.ExecuteNonQuery();
                            if (ownsTx) localTx.Commit();
                            return rows > 0;
                        }
                    }
                    catch
                    {
                        if (ownsTx) { try { localTx.Rollback(); } catch { } }
                        throw;
                    }
                    finally
                    {
                        if (ownsTx) { try { localTx.Dispose(); } catch { } }
                    }
                }
                catch (Exception ex)
                {
                    TenXLogger.Error("APInvoiceSync", "-", tenant?.Id ?? "-", tenant?.CompanyDb ?? "-", "HANDOFF_SWEEPER_ERR",
                        $"HdrDocEntry={item.HdrDocEntry}|LineId={item.LineId}|{ex.Message}", ex);
                    return false;
                }
                finally
                {
                    if (ownsConn && conn != null)
                    {
                        try { conn.Dispose(); } catch { }
                    }
                }
            }
        }

        private static void MarkLineUncertainReconcile(
            TenantContext tenant, int cmdTimeout, int hdrDocEntry, int lineId, int attemptNo, string errCode, string errMsg, IDbConnection sharedConn)
        {
            if (tenant == null || string.IsNullOrWhiteSpace(tenant.HanaConnection)) return;
            IDbConnection conn = (sharedConn != null && sharedConn.State == ConnectionState.Open) ? sharedConn : null;
            bool ownsConn = false;
            try
            {
                if (conn == null)
                {
                    conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection);
                    conn.Open();
                    ownsConn = true;
                }
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandTimeout = cmdTimeout;
                    cmd.CommandText =
                        "UPDATE \"@TNX_BGPOST1\" SET \"U_CURSTG\" = 'UNCERTAIN_RECONCILE', \"U_ERRCD\" = ?, \"U_ERRMSG\" = ? " +
                        "WHERE \"DocEntry\" = ? AND \"LineId\" = ? AND COALESCE(\"U_ATTEMP\", 0) = ?";
                    AddParam(cmd, "NVarChar", errCode ?? "UNCERTAIN_5XX");
                    AddParam(cmd, "NVarChar", errMsg ?? string.Empty);
                    AddParam(cmd, "Integer", hdrDocEntry);
                    AddParam(cmd, "Integer", lineId);
                    AddParam(cmd, "Integer", attemptNo);
                    cmd.ExecuteNonQuery();
                }
            }
            catch (Exception ex)
            {
                TenXLogger.Warn("APInvoiceSync", "-", tenant.Id, tenant.CompanyDb, "MARK_UNCERTAIN_WARN",
                    $"HdrDocEntry={hdrDocEntry}|LineId={lineId}|Err={ex.Message}");
            }
            finally
            {
                if (ownsConn && conn != null)
                {
                    try { conn.Dispose(); } catch { }
                }
            }
        }

        internal static string BuildSweeperCandidateQuery()
        {
            return
                $"SELECT C.\"DocEntry\", C.\"LineId\", COALESCE(C.\"U_SRCDE\", 0) AS \"U_SRCDE\", " +
                $"COALESCE(C.\"U_SRCDN\", '') AS \"U_SRCDN\", COALESCE(C.\"U_CARDCD\", '') AS \"U_CARDCD\", " +
                $"COALESCE(C.\"U_ATTEMP\", 1) AS \"U_ATTEMP\", COALESCE(C.\"U_RESDE\", '') AS \"U_RESDE\" " +
                $"FROM \"{TblDtl}\" C " +
                $"WHERE ((COALESCE(C.\"U_RESDE\", '') = '' AND (COALESCE(C.\"U_ERRCD\", '') = 'UNCERTAIN_5XX' OR COALESCE(C.\"U_CURSTG\", '') = 'UNCERTAIN_RECONCILE' " +
                $"   OR (C.\"U_DOCSTS\" = 'PROCESSING' AND UPPER(COALESCE(C.\"U_SVCINST\", '')) <> UPPER(?) " +
                $"       AND TRIM(COALESCE(C.\"U_UPDTS\", '')) LIKE_REGEXPR '^[0-9]{{4}}-[0-9]{{2}}-[0-9]{{2}}[ T][0-9]{{2}}:[0-9]{{2}}:[0-9]{{2}}' " +
                $"       AND SECONDS_BETWEEN(TO_TIMESTAMP(LEFT(REPLACE(TRIM(C.\"U_UPDTS\"), 'T', ' '), 19), 'YYYY-MM-DD HH24:MI:SS'), CURRENT_TIMESTAMP) >= ?))) " +
                $"   OR (COALESCE(C.\"U_RESDE\", '') <> '' AND COALESCE(C.\"U_RESDN\", '') = '' AND C.\"U_DOCSTS\" IN ('COMPLETED','FAILED'))) " +
                $"AND (C.\"DocEntry\" > ? OR (C.\"DocEntry\" = ? AND C.\"LineId\" > ?)) " +
                $"ORDER BY C.\"DocEntry\" ASC, C.\"LineId\" ASC LIMIT 50";
        }

        internal static bool CallHdrRefresh(IDbConnection conn, int cmdTimeout, int hdrDocEntry, string serviceInstance, string localNowStr)
        {
            if (conn == null) return false;
            using (var hCmd = conn.CreateCommand())
            {
                hCmd.CommandTimeout = cmdTimeout;
                hCmd.CommandText = $"CALL \"{ProcHdrRefresh}\"(?, ?, ?)";
                AddParam(hCmd, "Integer", hdrDocEntry);
                AddParam(hCmd, "NVarChar", serviceInstance ?? string.Empty);
                AddParam(hCmd, "NVarChar", string.IsNullOrWhiteSpace(localNowStr)
                    ? DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)
                    : localNowStr);
                hCmd.ExecuteNonQuery();
                return true;
            }
        }

        internal static bool CallSaveOne(
            TenantContext tenant, string execId, string tenantId, string companyDb, string envName, int cmdTimeout, PreparedDocItem item, string serviceInstance, string nowStr,
            string outcome, string apDocEntry, string apDocNum, int httpStatus, string errCode, string errMsg,
            string responseBody, string postStartTs, string postEndTs, long postMs, long prepMs, bool notifyPerDoc,
            ref int dbCallCount, ref long saveDbMs, List<NotificationItem> notifyQueue, IDbConnection sharedConn, IDbTransaction sharedTx = null)
        {
            DateTime dbStartUtc = DateTime.UtcNow;
            var swDb = Stopwatch.StartNew();
            bool dbOk = false;
            string dbErr = string.Empty;
            try
            {
                int maxAttempts = (sharedTx != null) ? 1 : 2;
                for (int saveAttempt = 1; saveAttempt <= maxAttempts; saveAttempt++)
                {
                    bool useShared = (saveAttempt == 1 && sharedConn != null && sharedConn.State == ConnectionState.Open);
                    IDbConnection conn = useShared ? sharedConn : null;
                    try
                    {
                        if (conn == null)
                        {
                            conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection);
                            conn.Open();
                        }
                        using (var cmd = conn.CreateCommand())
                        {
                            if (useShared && sharedTx != null)
                            {
                                cmd.Transaction = sharedTx;
                            }
                            cmd.CommandText = $"CALL \"{ProcSaveOne}\"(?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)";
                            cmd.CommandTimeout = cmdTimeout;
                            AddParam(cmd, "Integer", item.HdrDocEntry);
                            AddParam(cmd, "Integer", item.LineId);
                            AddParam(cmd, "Integer", item.AttemptNo);
                            AddParam(cmd, "NVarChar", serviceInstance);
                            AddParam(cmd, "NVarChar", nowStr);
                            AddParam(cmd, "NVarChar", outcome);
                            AddParam(cmd, "NVarChar", apDocEntry ?? string.Empty);
                            AddParam(cmd, "NVarChar", apDocNum ?? string.Empty);
                            AddParam(cmd, "Integer", httpStatus);
                            AddParam(cmd, "NVarChar", errCode ?? string.Empty);
                            AddParam(cmd, "NClob", errMsg ?? string.Empty);
                            AddParam(cmd, "NClob", responseBody ?? string.Empty);
                            AddParam(cmd, "NVarChar", postStartTs ?? string.Empty);
                            AddParam(cmd, "NVarChar", postEndTs ?? string.Empty);
                            AddParam(cmd, "BigInt", postMs);
                            AddParam(cmd, "BigInt", prepMs);
                            dbCallCount++;

                            using (var rdr = cmd.ExecuteReader())
                            {
                                if (!rdr.Read())
                                {
                                    dbErr = $"{ProcSaveOne} returned no result row";
                                    TenXLogger.Error("APInvoiceSync", execId, tenantId, companyDb, "SaveOneNoRow",
                                        $"Env={envName}|HdrDocEntry={item.HdrDocEntry}|LineId={item.LineId}|Attempt={item.AttemptNo}|Outcome={outcome}|ApDocEntry={apDocEntry}|ApDocNum={apDocNum}|Reason=NoResultRow");
                                    PostingLogger.LogError(tenantId, "SAVE_ONE", $"{item.HdrDocEntry}:{item.LineId}", "SAVE_ONE_NO_ROW", "", dbErr);
                                    return false;
                                }
                                int applied = GetInt(rdr, "Applied");
                                if (applied == 0)
                                {
                                    dbErr = "OwnershipLostOrNotProcessing (Applied=0)";
                                    rdr.Close();
                                    if (string.Equals(outcome, "SUCCESS", StringComparison.OrdinalIgnoreCase))
                                    {
                                        string freshState = FetchFreshLineState(conn, useShared ? sharedTx : null, cmdTimeout, item.HdrDocEntry, item.LineId);
                                        string detail = $"doc={item.HdrDocEntry}:{item.LineId} grpo={item.SrcDocEntry} apDocEntry={apDocEntry} apDocNum={apDocNum} attempt={item.AttemptNo} svcInst={serviceInstance} currentState=[{freshState}]";
                                        TenXLogger.Error("APInvoiceSync", execId, tenantId, companyDb, "SAVE_ONE_NOT_APPLIED",
                                            $"Env={envName}|{detail}");
                                        PostingLogger.LogEvent(tenantId, "SAVE_ONE_NOT_APPLIED", "FAIL", 0, detail);
                                        PostingLogger.LogError(tenantId, "SAVE_ONE_NOT_APPLIED", $"{item.HdrDocEntry}:{item.LineId}",
                                            "WRITEBACK_NOT_APPLIED", "SAVE_ONE_NOT_APPLIED",
                                            $"SAP invoice exists (grpo={item.SrcDocEntry} apDocEntry={apDocEntry} apDocNum={apDocNum}) but SAVE_ONE Applied=0; {freshState}");
                                        HandOffNotAppliedSuccessToSweeper(tenant, cmdTimeout, item, apDocEntry, apDocNum, freshState, conn, useShared ? sharedTx : null);
                                    }
                                    else
                                    {
                                        TenXLogger.Warn("APInvoiceSync", execId, tenantId, companyDb, "ResultNotApplied",
                                            $"Env={envName}|HdrDocEntry={item.HdrDocEntry}|LineId={item.LineId}|Attempt={item.AttemptNo}|ServiceInstance={serviceInstance}|ApDocEntry={apDocEntry}|ApDocNum={apDocNum}|Reason=OwnershipLostOrNotProcessing");
                                    }
                                    return false;
                                }
                                else if (notifyQueue != null)
                                {
                                    int needChild = GetInt(rdr, "NeedChildNotification");
                                    string childTo = GetStr(rdr, "ChildNotifyTo");
                                    if (notifyPerDoc && needChild == 1 && !string.IsNullOrWhiteSpace(childTo))
                                    {
                                        notifyQueue.Add(new NotificationItem(
                                            childTo, GetStr(rdr, "ChildNotifySubject"), GetStr(rdr, "ChildNotifyBody"),
                                            item.ReqId, item.SrcDocNum, GetStr(rdr, "ApDocEntry"), GetStr(rdr, "FinalOutcome")));
                                    }
                                    int needHdr = GetInt(rdr, "NeedHeaderEndNotification");
                                    string hdrTo = GetStr(rdr, "HeaderNotifyTo");
                                    if (needHdr == 1 && !string.IsNullOrWhiteSpace(hdrTo))
                                    {
                                        notifyQueue.Add(new NotificationItem(
                                            hdrTo, GetStr(rdr, "HeaderNotifySubject"), GetStr(rdr, "HeaderNotifyBody"),
                                            item.ReqId, string.Empty, string.Empty, GetStr(rdr, "OverallStatus")));
                                    }
                                }
                            }
                            dbOk = true;
                            return true;
                        }
                    }
                    catch (Exception exTry) when (saveAttempt == 1 && (exTry is HanaException || exTry is System.Data.Odbc.OdbcException || useShared))
                    {
                        dbErr = exTry.Message;
                    }
                    finally
                    {
                        if (!useShared && conn != null)
                        {
                            try { conn.Dispose(); } catch { }
                        }
                    }
                }
                return false;
            }
            catch (Exception ex)
            {
                dbErr = ex.Message;
                TenXLogger.Error("APInvoiceSync", execId, tenantId, companyDb, "SaveOneFailed",
                    $"Env={envName}|HdrDocEntry={item.HdrDocEntry}|LineId={item.LineId}|Outcome={outcome}|Err={ex.Message}", ex);
                TenXLogger.Error("APInvoiceSync", execId, tenantId, companyDb, "BACKGROUND_AP_POSTING_ERROR",
                    $"[BACKGROUND_AP_POSTING_ERROR] CorrelationId={execId}-{item.HdrDocEntry}-{item.LineId}-{item.AttemptNo}|Environment={envName}|CompanyDatabase={companyDb}|HeaderDocEntry={item.HdrDocEntry}|LineId={item.LineId}|FailureCategory=HANA_DATABASE_ERROR|FailureSource=HANA_DATABASE|Procedure={ProcSaveOne}|ExceptionType={ex.GetType().FullName}|ExceptionMessage={ex.Message}|InnerException={(ex.InnerException != null ? ex.InnerException.Message : string.Empty)}", ex);
                return false;
            }
            finally
            {
                swDb.Stop();
                saveDbMs += swDb.ElapsedMilliseconds;
                LogDbOp(execId, tenantId, companyDb, ProcSaveOne, dbStartUtc, DateTime.UtcNow, swDb.ElapsedMilliseconds, dbOk, dbOk ? 1 : 0, dbErr,
                    $"Env={envName}|HdrDocEntry={item.HdrDocEntry}|LineId={item.LineId}|Outcome={outcome}|ApDocEntry={apDocEntry}|ApDocNum={apDocNum}");
            }
        }

        internal static bool ReleaseSingleLineClaim(
            TenantContext tenant, string execId, string tenantId, string companyDb, int cmdTimeout,
            int hdrDocEntry, int lineId, string serviceInstance, string abortCode, string errMsg,
            ref int dbCallCount, ref long totalDbMs, IDbConnection mockConn = null)
        {
            if (hdrDocEntry <= 0 || lineId <= 0) return false;
            var sw = Stopwatch.StartNew();
            try
            {
                IDbConnection conn = mockConn ?? HanaConnectionFactory.CreateConnection(tenant.HanaConnection);
                bool ownsConn = (mockConn == null);
                try
                {
                    if (conn.State != ConnectionState.Open) conn.Open();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandTimeout = cmdTimeout;
                        cmd.CommandText =
                            $"UPDATE \"{TblDtl}\" SET \"U_DOCSTS\" = 'QUEUED', \"U_CURSTG\" = 'QUEUED_FOR_RETRY', \"U_SVCINST\" = '', \"U_ERRCD\" = ?, \"U_ERRMSG\" = ?, \"U_UPDTS\" = TO_NVARCHAR(CURRENT_TIMESTAMP, 'YYYY-MM-DD HH24:MI:SS.FF3') " +
                            $"WHERE \"DocEntry\" = ? AND \"LineId\" = ? AND COALESCE(\"U_SVCINST\", '') = ? AND \"U_DOCSTS\" = 'PROCESSING' AND COALESCE(\"U_RESDE\", '') = ''";
                        AddParam(cmd, "NVarChar", abortCode ?? "DUPLICATE_GRPO_IN_BATCH");
                        AddParam(cmd, "NClob", errMsg ?? string.Empty);
                        AddParam(cmd, "Integer", hdrDocEntry);
                        AddParam(cmd, "Integer", lineId);
                        AddParam(cmd, "NVarChar", serviceInstance ?? string.Empty);
                        dbCallCount++;
                        int affected = cmd.ExecuteNonQuery();
                        return affected > 0;
                    }
                }
                finally
                {
                    if (ownsConn) conn.Dispose();
                }
            }
            catch (Exception ex)
            {
                TenXLogger.Error("APInvoiceSync", execId, tenantId, companyDb, "RELEASE_SINGLE_LINE_ERR",
                    $"HdrDocEntry={hdrDocEntry}|LineId={lineId}|{ex.Message}", ex);
                PostingLogger.LogError(tenantId, "RELEASE_LINE", $"{hdrDocEntry}:{lineId}", "HANA", "", ex.Message, ex);
                return false;
            }
            finally
            {
                sw.Stop();
                totalDbMs += sw.ElapsedMilliseconds;
            }
        }

        private static int CountPayloadDocumentLines(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return 0;
            try
            {
                var obj = JObject.Parse(json);
                var lines = obj["DocumentLines"] as JArray;
                return lines != null ? lines.Count : 0;
            }
            catch (Exception ex)
            {
                TenXLogger.Warn("APInvoiceSync", "-", "-", "-", "COUNT_LINES_ERR", ex.Message);
                return 0;
            }
        }

        private static void ReleaseClaimOnLoginFailure(
            TenantContext tenant, string execId, string tenantId, string companyDb, int cmdTimeout, IEnumerable<int> hdrDocEntries, string serviceInstance,
            string nowStr, string abortCode, string errMsg, ref int dbCallCount, ref long totalDbMs)
        {
            var idList = hdrDocEntries?.Distinct().ToList();
            if (idList == null || idList.Count == 0) return;

            DateTime dbStartUtc = DateTime.UtcNow;
            var sw = Stopwatch.StartNew();
            bool dbOk = false;
            int totalRows = 0;
            string dbErr = string.Empty;
            try
            {
                string inPlaceholders = string.Join(",", idList.Select(_ => "?"));
                string sqlChild =
                    $"UPDATE \"{TblDtl}\" SET \"U_DOCSTS\" = 'QUEUED', \"U_CURSTG\" = 'QUEUED_FOR_RETRY', \"U_SVCINST\" = '', \"U_ERRCD\" = ?, \"U_ERRMSG\" = ?, \"U_UPDTS\" = TO_NVARCHAR(CURRENT_TIMESTAMP, 'YYYY-MM-DD HH24:MI:SS.FF3') " +
                    $"WHERE \"DocEntry\" IN ({inPlaceholders}) AND COALESCE(\"U_SVCINST\", '') = ? AND \"U_DOCSTS\" = 'PROCESSING' AND COALESCE(\"U_RESDE\", '') = ''";
                string sqlHdr =
                    $"UPDATE \"{TblHdr}\" SET \"U_STATUS\" = 'Open', \"U_PRCSTS\" = 'QUEUED_FOR_SERVICE', \"U_SVCINST\" = '', \"U_UPDTS\" = TO_NVARCHAR(CURRENT_TIMESTAMP, 'YYYY-MM-DD HH24:MI:SS.FF3') " +
                    $"WHERE \"DocEntry\" IN ({inPlaceholders}) AND COALESCE(\"U_SVCINST\", '') = ? AND \"U_STATUS\" = 'Posting' AND \"U_PRCSTS\" = 'IN_PROGRESS'";

                using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                {
                    conn.Open();
                    using (var cmdChild = conn.CreateCommand())
                    {
                        cmdChild.CommandText = sqlChild;
                        cmdChild.CommandTimeout = cmdTimeout;
                        AddParam(cmdChild, "NVarChar", abortCode ?? "SL_LOGIN_FAILED");
                        AddParam(cmdChild, "NClob", errMsg ?? string.Empty);
                        foreach (int idVal in idList) AddParam(cmdChild, "Integer", idVal);
                        AddParam(cmdChild, "NVarChar", serviceInstance);
                        dbCallCount++;
                        totalRows += cmdChild.ExecuteNonQuery();
                    }
                    using (var cmdHdr = conn.CreateCommand())
                    {
                        cmdHdr.CommandText = sqlHdr;
                        cmdHdr.CommandTimeout = cmdTimeout;
                        foreach (int idVal in idList) AddParam(cmdHdr, "Integer", idVal);
                        AddParam(cmdHdr, "NVarChar", serviceInstance);
                        dbCallCount++;
                        totalRows += cmdHdr.ExecuteNonQuery();
                    }
                    dbOk = true;
                }
            }
            catch (Exception ex)
            {
                dbErr = ex.Message;
                throw;
            }
            finally
            {
                sw.Stop();
                totalDbMs += sw.ElapsedMilliseconds;
                LogDbOp(execId, tenantId, companyDb, "RELEASE_CLAIM", dbStartUtc, DateTime.UtcNow, sw.ElapsedMilliseconds, dbOk, totalRows, dbErr,
                    $"AbortCode={abortCode}|Headers={idList.Count}");
            }
        }

        private sealed class NotificationBatch
        {
            public string TenantPoolKey;
            public SlConfig Config;
            public List<NotificationItem> Items;
            public string ExecId;
            public string TenantId;
            public string CompanyDb;
            public string EnvName;
            public ManualResetEventSlim FlushSignal;
        }

        private static void EnqueueAsyncNotification(string tenantPoolKey, SlConfig cfg, List<NotificationItem> items, string execId = "-", string tenantId = "-", string companyDb = "-", string envName = "-")
        {
            if (items == null || items.Count == 0 || string.IsNullOrWhiteSpace(cfg.BaseUrl)) return;
            NotificationQueue.TryAdd(new NotificationBatch
            {
                TenantPoolKey = tenantPoolKey,
                Config = cfg,
                Items = new List<NotificationItem>(items),
                ExecId = execId,
                TenantId = tenantId,
                CompanyDb = companyDb,
                EnvName = envName
            });
        }

        private static void ProcessNotificationQueue()
        {
            foreach (var batch in NotificationQueue.GetConsumingEnumerable())
            {
                if (batch.FlushSignal != null)
                {
                    batch.FlushSignal.Set();
                    continue;
                }
                if (batch.Items == null || batch.Items.Count == 0 || string.IsNullOrWhiteSpace(batch.Config.BaseUrl))
                    continue;

                var swNot = Stopwatch.StartNew();
                int sent = 0;
                int failed = 0;
                lock (NotifyLock)
                {
                    int waitPoolMs = 0;
                    bool sawPoolFill = (Interlocked.CompareExchange(ref _poolFillRunning, 0, 0) == 1);
                    while (Interlocked.CompareExchange(ref _poolFillRunning, 0, 0) == 1 && waitPoolMs < 5000)
                    {
                        Thread.Sleep(200);
                        waitPoolMs += 200;
                    }
                    if (sawPoolFill && !TenantNotifyCookies.ContainsKey(batch.TenantPoolKey)) Thread.Sleep(1000);

                    foreach (var it in batch.Items)
                    {
                        if (string.IsNullOrWhiteSpace(it.Recipient)) continue;
                        try
                        {
                            string cookie = string.Empty;
                            lock (SlAuthLock)
                            {
                                if (!TenantNotifyCookies.TryGetValue(batch.TenantPoolKey, out cookie) || string.IsNullOrWhiteSpace(cookie))
                                {
                                    if (!AcquireSessionWithRetry(batch.Config, ref cookie, out _, -1, "NotifyInit"))
                                    {
                                        TenantNotifyCookies[batch.TenantPoolKey] = string.Empty;
                                        failed++;
                                        continue;
                                    }
                                    TenantNotifyCookies[batch.TenantPoolKey] = cookie;
                                }
                            }

                            var msgObj = new JObject
                            {
                                ["Subject"] = it.Subject ?? string.Empty,
                                ["Text"] = it.Body ?? string.Empty,
                                ["RecipientCollection"] = new JArray(new JObject { ["UserCode"] = it.Recipient, ["SendInternal"] = "tYES" })
                            };
                            var colsArr = new JArray
                            {
                                new JObject { ["ColumnName"] = "Request ID", ["MessageDataLines"] = new JArray(new JObject { ["Value"] = it.ReqId ?? string.Empty }) }
                            };
                            if (!string.IsNullOrEmpty(it.GrpoNum))
                                colsArr.Add(new JObject { ["ColumnName"] = "GRPO No", ["MessageDataLines"] = new JArray(new JObject { ["Value"] = it.GrpoNum }) });
                            if (!string.IsNullOrEmpty(it.ApInvEntry))
                                colsArr.Add(new JObject { ["ColumnName"] = "AP Invoice DocEntry", ["MessageDataLines"] = new JArray(new JObject { ["Value"] = it.ApInvEntry }) });
                            colsArr.Add(new JObject { ["ColumnName"] = "Status", ["MessageDataLines"] = new JArray(new JObject { ["Value"] = it.StatusText ?? string.Empty }) });
                            msgObj["MessageDataColumns"] = colsArr;

                            string msgUrl = batch.Config.BaseUrl + "Messages";
                            string jsonPayload = msgObj.ToString(Formatting.None);
                            var res = PostToServiceLayer(cookie, msgUrl, jsonPayload, batch.Config.TimeoutMs);
                            if (!res.IsSuccess && res.StatusCode == HttpStatusCode.Unauthorized)
                            {
                                lock (SlAuthLock)
                                {
                                    if (AcquireSessionWithRetry(batch.Config, ref cookie, out _, -1, "NotifyReauth"))
                                    {
                                        TenantNotifyCookies[batch.TenantPoolKey] = cookie;
                                        res = PostToServiceLayer(cookie, msgUrl, jsonPayload, batch.Config.TimeoutMs);
                                    }
                                    else
                                    {
                                        TenantNotifyCookies[batch.TenantPoolKey] = string.Empty;
                                    }
                                }
                            }
                            if (res.IsSuccess) sent++; else failed++;
                        }
                        catch
                        {
                            failed++;
                        }
                    }
                }
                swNot.Stop();
                TenXLogger.Info("APInvoiceSync", batch.ExecId, batch.TenantId, batch.CompanyDb, "NotifyPerf",
                    $"Env={batch.EnvName}|Count={batch.Items.Count}|Sent={sent}|Failed={failed}|Ms={swNot.ElapsedMilliseconds}");
            }
        }

        public static void FlushNotificationsAndLogout(int timeoutMs = 10000)
        {
            try
            {
                using (var sig = new ManualResetEventSlim(false))
                {
                    if (NotificationQueue.TryAdd(new NotificationBatch { FlushSignal = sig }, Math.Min(500, timeoutMs)))
                    {
                        sig.Wait(timeoutMs);
                    }
                }
            }
            catch { }
            LogoutAllSessions(timeoutMs);
            TenXLogger.Flush(Math.Min(5000, timeoutMs));
        }

        public static int LogoutAllSessions(int timeoutMs = 10000)
        {
            int loggedOut = 0;
            foreach (var kv in TenantSessionPools)
            {
                string baseUrl = CachedSlConfigs.TryGetValue(kv.Key, out var cfg) ? cfg.BaseUrl : string.Empty;
                if (string.IsNullOrWhiteSpace(baseUrl))
                {
                    int sep = kv.Key.IndexOf('|');
                    if (sep >= 0 && sep + 1 < kv.Key.Length)
                        baseUrl = kv.Key.Substring(sep + 1);
                }
                while (kv.Value.TryDequeue(out string cookie))
                {
                    if (!string.IsNullOrWhiteSpace(cookie) && !string.IsNullOrWhiteSpace(baseUrl))
                    {
                        if (LogoutServiceLayerSession(baseUrl, cookie, Math.Min(30000, timeoutMs)))
                            loggedOut++;
                    }
                }
            }
            foreach (var kv in TenantNotifyCookies.ToArray())
            {
                if (TenantNotifyCookies.TryRemove(kv.Key, out string nCookie) && !string.IsNullOrWhiteSpace(nCookie))
                {
                    string baseUrl = CachedSlConfigs.TryGetValue(kv.Key, out var cfg) ? cfg.BaseUrl : string.Empty;
                    if (!string.IsNullOrWhiteSpace(baseUrl) && LogoutServiceLayerSession(baseUrl, nCookie, Math.Min(30000, timeoutMs)))
                        loggedOut++;
                }
            }
            if (loggedOut > 0)
            {
                PostingLogger.LogEvent("-", "SL_LOGOUT", "OK", 0, $"sessions={loggedOut}");
            }
            return loggedOut;
        }

        private static bool LogoutServiceLayerSession(string baseUrl, string sessionValue, int timeoutMs)
        {
            if (LogoutTransportOverride != null)
            {
                return LogoutTransportOverride(baseUrl, sessionValue, timeoutMs);
            }
            try
            {
                string logoutUrl = NormalizeServiceLayerBaseUrl(baseUrl) + "Logout";
                if (!Uri.TryCreate(logoutUrl, UriKind.Absolute, out Uri reqUri)) return false;
                var container = new CookieContainer();
                string[] cookieParts = (sessionValue ?? string.Empty).Split('|');
                if (cookieParts.Length > 0 && !string.IsNullOrWhiteSpace(cookieParts[0]))
                    container.Add(reqUri, new Cookie("B1SESSION", cookieParts[0]));
                if (cookieParts.Length > 1 && !string.IsNullOrWhiteSpace(cookieParts[1]))
                    container.Add(reqUri, new Cookie("ROUTEID", cookieParts[1]));

                var req = (HttpWebRequest)WebRequest.Create(reqUri);
                req.CookieContainer = container;
                req.Method = "POST";
                req.ContentLength = 0;
                req.Proxy = null;
                req.Timeout = Math.Max(1000, Math.Min(30000, timeoutMs));
                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    return ((int)resp.StatusCode >= 200 && (int)resp.StatusCode < 300);
                }
            }
            catch
            {
                return false;
            }
        }

        private static string NormalizeServiceLayerBaseUrl(string rawUrl)
        {
            if (string.IsNullOrWhiteSpace(rawUrl)) return string.Empty;
            string url = rawUrl.Trim().TrimEnd('/');
            if (url.IndexOf("/b1s/", StringComparison.OrdinalIgnoreCase) < 0) url += "/b1s/v1";
            return url + "/";
        }

        public static void InvalidateCachedConfigs()
        {
            CachedSlConfigs.Clear();
            VerifiedSchemaColumns.Clear();
            lock (TenantCacheLock)
            {
                _cachedEligibleTenants = null;
                _cachedEligibleEnv = null;
                _cachedTenantsFileTime = DateTime.MinValue;
            }
        }

        private static int GetHanaCommandTimeoutSeconds()
        {
            try
            {
                var central = CentralConfigProvider.GetActiveConfig();
                if (central?.Performance != null && central.Performance.HanaCommandTimeoutSeconds >= 10)
                    return central.Performance.HanaCommandTimeoutSeconds;
            }
            catch { }
            int secs = 60;
            int.TryParse(ConfigurationManager.AppSettings["HanaCommandTimeoutSeconds"], out secs);
            return secs < 10 ? 60 : secs;
        }

        internal static int GetServiceLayerTimeoutMs()
        {
            try
            {
                var central = CentralConfigProvider.GetActiveConfig();
                if (central?.ApProcessing != null && central.ApProcessing.ServiceLayerTimeoutMs >= 5000)
                    return central.ApProcessing.ServiceLayerTimeoutMs;
            }
            catch { }
            int ms = 240000;
            int.TryParse(ConfigurationManager.AppSettings["ServiceLayerTimeoutMs"], out ms);
            return ms < 10000 ? 240000 : ms;
        }

        private static string GetLiveProcessIdsCsv()
        {
            try
            {
                var cur = Process.GetCurrentProcess();
                var pids = new List<string>();
                foreach (var p in Process.GetProcessesByName(cur.ProcessName))
                {
                    try { if (!p.HasExited) pids.Add(p.Id.ToString(CultureInfo.InvariantCulture)); }
                    catch { }
                    finally { p.Dispose(); }
                }
                if (pids.Count == 0) pids.Add(cur.Id.ToString(CultureInfo.InvariantCulture));
                return string.Join(",", pids);
            }
            catch
            {
                return Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture);
            }
        }

        private static void AddParam(IDbCommand cmd, string kind, object val)
        {
            object dbVal = val ?? DBNull.Value;
            if (cmd is HanaCommand hCmd)
            {
                HanaDbType dbType = HanaDbType.NVarChar;
                if (kind == "Integer") dbType = HanaDbType.Integer;
                else if (kind == "BigInt") dbType = HanaDbType.BigInt;
                else if (kind == "NClob") dbType = HanaDbType.NClob;
                hCmd.Parameters.Add(new HanaParameter(string.Empty, dbType) { Value = dbVal });
            }
            else
            {
                var p = cmd.CreateParameter();
                p.Value = dbVal;
                cmd.Parameters.Add(p);
            }
        }

        private static bool ResolveBoolSetting(bool? savedValue, string webConfigKey, bool defaultValue)
        {
            if (savedValue.HasValue) return savedValue.Value;
            string raw = ConfigurationManager.AppSettings[webConfigKey];
            if (!string.IsNullOrWhiteSpace(raw))
                return string.Equals(raw.Trim(), "true", StringComparison.OrdinalIgnoreCase);
            return defaultValue;
        }

        private static int ResolveIntSetting(int? savedValue, string webConfigKey, int defaultValue, int min, int max)
        {
            int val = defaultValue;
            if (savedValue.HasValue)
            {
                val = savedValue.Value;
            }
            else if (int.TryParse(ConfigurationManager.AppSettings[webConfigKey], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            {
                val = parsed;
            }
            if (val < min) val = min;
            if (val > max) val = max;
            return val;
        }

        private static string Str(DataRow row, string colName)
        {
            if (row == null || !row.Table.Columns.Contains(colName))
                throw new InvalidOperationException("Missing expected column: " + colName);
            object val = row[colName];
            return (val == null || val == DBNull.Value) ? string.Empty : Convert.ToString(val, CultureInfo.InvariantCulture).Trim();
        }

        private static int Int(DataRow row, string colName)
        {
            if (row == null || !row.Table.Columns.Contains(colName))
                throw new InvalidOperationException("Missing expected column: " + colName);
            object val = row[colName];
            if (val == null || val == DBNull.Value) return 0;
            return int.TryParse(Convert.ToString(val, CultureInfo.InvariantCulture).Trim(), NumberStyles.Integer | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out int parsed) ? parsed : 0;
        }

        private static string GetStr(IDataRecord rdr, string colName)
        {
            if (rdr == null) return string.Empty;
            object val = rdr[colName];
            return (val == null || val == DBNull.Value) ? string.Empty : Convert.ToString(val, CultureInfo.InvariantCulture).Trim();
        }

        private static int GetInt(IDataRecord rdr, string colName)
        {
            if (rdr == null) return 0;
            object val = rdr[colName];
            if (val == null || val == DBNull.Value) return 0;
            return int.TryParse(Convert.ToString(val, CultureInfo.InvariantCulture).Trim(), NumberStyles.Integer | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out int parsed) ? parsed : 0;
        }

        internal static string ExtractPostedDocEntry(string responseBody, string locationHeader)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(responseBody))
                {
                    var token = JToken.Parse(responseBody);
                    if (token is JObject jObj && jObj["DocEntry"] != null) return jObj["DocEntry"].ToString();
                }
            }
            catch { }
            if (!string.IsNullOrWhiteSpace(locationHeader))
            {
                Match m = Regex.Match(locationHeader, @"\(([^)]+)\)");
                if (m.Success) return m.Groups[1].Value;
            }
            return string.Empty;
        }

        internal static string ExtractPostedDocNum(string responseBody)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(responseBody))
                {
                    var token = JToken.Parse(responseBody);
                    if (token is JObject jObj && jObj["DocNum"] != null) return jObj["DocNum"].ToString();
                }
            }
            catch { }
            return string.Empty;
        }

        internal static string ExtractServiceLayerErrorCode(string responseBody, string fallbackCode)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(responseBody))
                {
                    var token = JToken.Parse(responseBody);
                    if (token is JObject jObj && jObj["error"]?["code"] != null) return jObj["error"]["code"].ToString();
                }
            }
            catch { }
            return fallbackCode ?? string.Empty;
        }

        internal static string ExtractServiceLayerErrorMessage(string responseBody)
        {
            if (string.IsNullOrWhiteSpace(responseBody)) return "Unknown Service Layer error";
            try
            {
                var token = JToken.Parse(responseBody);
                if (token is JObject jObj && jObj["error"]?["message"] != null)
                {
                    string extracted = jObj["error"]["message"]["value"] != null
                        ? jObj["error"]["message"]["value"].ToString()
                        : jObj["error"]["message"].ToString();
                    if (!string.IsNullOrWhiteSpace(extracted)) return extracted;
                }
            }
            catch { }

            string trimmed = responseBody.Trim();
            if (trimmed.IndexOf("<html", StringComparison.OrdinalIgnoreCase) >= 0 ||
                trimmed.IndexOf("<!doctype", StringComparison.OrdinalIgnoreCase) >= 0 ||
                trimmed.StartsWith("<", StringComparison.Ordinal))
            {
                string stripped = Regex.Replace(trimmed, "<[^>]+>", " ");
                stripped = Regex.Replace(stripped, @"\s+", " ").Trim();
                return string.IsNullOrWhiteSpace(stripped) ? "Service Layer returned an HTML error response." : (stripped.Length > 300 ? stripped.Substring(0, 300) : stripped);
            }
            return trimmed.Length > 1000 ? trimmed.Substring(0, 1000) : trimmed;
        }

        internal struct SlConfig
        {
            public string BaseUrl;
            public string CompanyDb;
            public string UserName;
            public string Password;
            public int TimeoutMs;
        }

        internal struct SlPostResponse
        {
            public bool IsSuccess;
            public HttpStatusCode StatusCode;
            public string StatusDescription;
            public string ResponseBody;
            public string ContentType;
            public string SafeHeadersSummary;
            public string LocationHeader;
            public string ExceptionType;
            public string ExceptionMessage;
            public string InnerException;
            public string StackTrace;
            public string WebExceptionStatusName;
            public bool ResponseBodyEmpty;
            public string ResponseReadError;
            public long SetupMs;
            public long WriteMs;
            public long WaitMs;
            public long ReadMs;
        }

        internal static (string FailureCategory, string FailureSource) ClassifyPostingFailure(SlPostResponse res, string sapErrCode)
        {
            int httpCode = (int)res.StatusCode;
            string body = res.ResponseBody ?? string.Empty;
            string bodyLow = body.ToLowerInvariant();
            string exType = res.ExceptionType ?? string.Empty;
            string exMsgLow = (res.ExceptionMessage ?? string.Empty).ToLowerInvariant();

            if (!string.IsNullOrWhiteSpace(exType) &&
                exType.IndexOf("WebException", StringComparison.OrdinalIgnoreCase) < 0)
            {
                return ("APPLICATION_ERROR", "APPLICATION");
            }
            if (httpCode == 0 || httpCode == 408)
            {
                if (httpCode == 408 || string.Equals(res.WebExceptionStatusName, "Timeout", StringComparison.OrdinalIgnoreCase) || exMsgLow.Contains("timed out"))
                    return ("TIMEOUT", "SERVICE_LAYER_OR_NETWORK_TIMEOUT");
                return ("CONNECTION_NETWORK", "NETWORK_OR_SL_HOST");
            }
            if (httpCode == 401 || IsSessionExpired301(res) || sapErrCode == "299" || sapErrCode == "301" || sapErrCode == "100000027")
            {
                return ("AUTHENTICATION_SESSION", "SERVICE_LAYER_AUTH");
            }
            if (httpCode == 403)
            {
                return ("AUTHORIZATION_FORBIDDEN", "SAP_AUTHORIZATION");
            }
            if (httpCode == 429)
            {
                return ("SERVICE_LAYER_THROTTLING", "SAP_SERVICE_LAYER_THROTTLING");
            }
            if (bodyLow.Contains("libodbchdb") || bodyLow.Contains("sap dbtech") || bodyLow.Contains("sqlcode") ||
                bodyLow.Contains("general error;") || bodyLow.Contains("invalid column") || bodyLow.Contains("cannot insert null") ||
                bodyLow.Contains("unique constraint") || bodyLow.Contains("lock wait timeout") || bodyLow.Contains("deadlock"))
            {
                return ("HANA_DATABASE_ERROR", "HANA_DATABASE");
            }
            if (httpCode == 400 && (bodyLow.Contains("invalid json") || bodyLow.Contains("malformed") || bodyLow.Contains("does not exist on type") || bodyLow.Contains("property")))
            {
                return ("INVALID_DOCUMENT_PAYLOAD", "DOCUMENT_PAYLOAD");
            }
            if (httpCode == 400 || httpCode == 404 || httpCode == 409 || httpCode == 422)
            {
                return ("SAP_BUSINESS_VALIDATION", "SAP_BUSINESS_LOGIC");
            }
            if (httpCode >= 500)
            {
                if (!string.IsNullOrWhiteSpace(sapErrCode) && sapErrCode != httpCode.ToString(CultureInfo.InvariantCulture) && sapErrCode.StartsWith("-", StringComparison.Ordinal))
                    return ("SAP_BUSINESS_VALIDATION", "SAP_BUSINESS_LOGIC");
                if (!string.IsNullOrWhiteSpace(body))
                    return ("SERVICE_LAYER_HTTP_500", "SAP_SERVICE_LAYER");
                return ("SERVICE_LAYER_HTTP_500", "SOURCE_UNCONFIRMED");
            }
            return ("SERVICE_LAYER_HTTP_500", "SOURCE_UNCONFIRMED");
        }

        internal static string FormatSafeResponseHeaders(WebHeaderCollection headers)
        {
            if (headers == null || headers.Count == 0) return string.Empty;
            var list = new List<string>();
            foreach (string key in headers.AllKeys)
            {
                if (string.IsNullOrWhiteSpace(key)) continue;
                if (key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("Cookie", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase))
                    continue;
                list.Add($"{key}={headers[key]}");
            }
            return string.Join("; ", list);
        }

        internal static JObject BuildSanitizedRequestDiagnostic(string payloadJson, out string vendorRef, out string docDate, out int payloadBytes, out string payloadHash)
        {
            string raw = payloadJson ?? string.Empty;
            byte[] bytes = Utf8NoBom.GetBytes(raw);
            payloadBytes = bytes.Length;
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                payloadHash = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", string.Empty).ToLowerInvariant();
            }
            vendorRef = string.Empty;
            docDate = string.Empty;
            var diag = new JObject
            {
                ["ObjectType"] = "PurchaseInvoices (18)",
                ["PayloadBytes"] = payloadBytes,
                ["PayloadSha256"] = payloadHash
            };
            try
            {
                var root = JObject.Parse(raw);
                vendorRef = Convert.ToString(root["NumAtCard"] ?? string.Empty, CultureInfo.InvariantCulture);
                docDate = Convert.ToString(root["DocDate"] ?? string.Empty, CultureInfo.InvariantCulture);
                diag["CardCode"] = root["CardCode"] ?? string.Empty;
                diag["NumAtCard"] = vendorRef;
                diag["DocDate"] = docDate;
                diag["DocDueDate"] = root["DocDueDate"] ?? string.Empty;
                diag["TaxDate"] = root["TaxDate"] ?? string.Empty;
                diag["BPL_IDAssignedToInvoice"] = root["BPL_IDAssignedToInvoice"] ?? string.Empty;
                diag["Series"] = root["Series"] ?? string.Empty;
                diag["DocCurrency"] = root["DocCurrency"] ?? string.Empty;

                var linesArr = root["DocumentLines"] as JArray;
                diag["LinesCount"] = linesArr?.Count ?? 0;
                if (linesArr != null)
                {
                    var lineSamples = new JArray();
                    foreach (var l in linesArr.Take(10))
                    {
                        lineSamples.Add(new JObject
                        {
                            ["ItemCode"] = l["ItemCode"] ?? string.Empty,
                            ["Quantity"] = l["Quantity"] ?? 0,
                            ["Price"] = l["Price"] ?? l["UnitPrice"] ?? 0,
                            ["TaxCode"] = l["TaxCode"] ?? string.Empty,
                            ["BaseEntry"] = l["BaseEntry"] ?? string.Empty,
                            ["BaseLine"] = l["BaseLine"] ?? string.Empty,
                            ["CostingCode"] = l["CostingCode"] ?? string.Empty
                        });
                    }
                    diag["LineSamples"] = lineSamples;
                }
            }
            catch
            {
                diag["PayloadParseNote"] = "Payload JSON could not be parsed for field summary.";
            }
            return diag;
        }

        private static string EmitBackgroundApPostingErrorLog(
            string execId, string envName, string tenantId, string companyDb,
            PreparedDocItem dItem, int workerId, bool sessionReused,
            SlPostResponse hRes, string sapErrCode, string sapErrMsg, string outcomeStr, long durationMs, bool requiresManualReconcile)
        {
            string corrId = $"{execId}-{dItem.HdrDocEntry}-{dItem.LineId}-{dItem.AttemptNo}";
            int httpCode = (int)hRes.StatusCode;
            var (category, source) = ClassifyPostingFailure(hRes, sapErrCode);
            int payloadBytes = string.IsNullOrEmpty(dItem.PayloadJson) ? 0 : Utf8NoBom.GetByteCount(dItem.PayloadJson);
            string rawBody = hRes.ResponseBody ?? string.Empty;
            bool isBodyEmpty = hRes.ResponseBodyEmpty || string.IsNullOrEmpty(rawBody);

            string bodyPreview = rawBody.Replace("\r", " ").Replace("\n", " ");
            if (bodyPreview.Length > 4000) bodyPreview = bodyPreview.Substring(0, 4000) + "...";
            string singleMsg = (sapErrMsg ?? string.Empty).Replace("\r", " ").Replace("\n", " ");
            string singleExMsg = (hRes.ExceptionMessage ?? string.Empty).Replace("\r", " ").Replace("\n", " ");
            string singleInner = (hRes.InnerException ?? string.Empty).Replace("\r", " ").Replace("\n", " ");
            string singleStack = (hRes.StackTrace ?? string.Empty).Replace("\r", " ").Replace("\n", " ");
            if (singleStack.Length > 1000) singleStack = singleStack.Substring(0, 1000);

            TenXLogger.Warn("APInvoiceSync", execId, tenantId, companyDb, "BACKGROUND_AP_POSTING_ERROR",
                $"[BACKGROUND_AP_POSTING_ERROR] CorrelationId={corrId}|Timestamp={DateTime.UtcNow:O}|Environment={envName}|CompanyDatabase={companyDb}|HeaderDocEntry={dItem.HdrDocEntry}|LineId={dItem.LineId}|DocumentType=PurchaseInvoices(18)|VendorCode={dItem.CardCode}|WorkerId={workerId}|Attempt={dItem.AttemptNo}|HttpMethod=POST|Endpoint=PurchaseInvoices|HttpStatus={httpCode}|HttpStatusDescription={hRes.StatusDescription}|SapErrorCode={sapErrCode}|SapErrorMessage={singleMsg}|ResponseBodyEmpty={isBodyEmpty}|CompleteResponseBody={bodyPreview}|ResponseContentType={hRes.ContentType}|SafeHeaders={hRes.SafeHeadersSummary}|RequestDuration={durationMs}ms|SessionReused={sessionReused}|ExceptionType={hRes.ExceptionType}|ExceptionMessage={singleExMsg}|InnerException={singleInner}|StackTrace={singleStack}|FailureCategory={category}|FailureSource={source}|PayloadBytes={payloadBytes}");

            string exDetail = !string.IsNullOrWhiteSpace(hRes.ExceptionType)
                ? $" exType={hRes.ExceptionType} webStatus={hRes.WebExceptionStatusName}"
                : string.Empty;
            PostingLogger.LogError(tenantId, "POST", $"{dItem.HdrDocEntry}:{dItem.LineId}", category,
                string.IsNullOrWhiteSpace(sapErrCode) ? httpCode.ToString(CultureInfo.InvariantCulture) : sapErrCode,
                $"{source}: {singleMsg}{exDetail} (CorrId={corrId})");
            return string.Empty;
        }

        private sealed class ClaimedHeaderInfo
        {
            public int DocEntry;
            public string DocNum;
            public string ReqId;
            public string ReqNo;
            public string UsrCd;
            public string NotRec;
            public string NotSts;
            public bool NeedStartNotification;
        }

        private static void LogDbOp(
            string execId, string tenantId, string companyDb, string opName,
            DateTime startUtc, DateTime endUtc, long durationMs, bool success, int rows, string errorMsg, string extra = null)
        {
            string safeErr = string.IsNullOrWhiteSpace(errorMsg) ? string.Empty : "|Err=" + errorMsg.Replace("\r", " ").Replace("\n", " ");
            string extraPart = string.IsNullOrWhiteSpace(extra) ? string.Empty : "|" + extra;
            string msg = $"Op={opName}|StartUtc={startUtc:O}|EndUtc={endUtc:O}|DurationMs={durationMs}|Success={success}|Rows={rows}{extraPart}{safeErr}";
            if (success)
            {
                if (durationMs >= 1000)
                {
                    TenXLogger.Info("APInvoiceSync", execId, tenantId, companyDb, "DB_OP", msg);
                }
            }
            else
                TenXLogger.Warn("APInvoiceSync", execId, tenantId, companyDb, "DB_OP", msg);
        }

        private static void LogAuthEvent(
            string execId, string tenantId, string companyDb, string eventType, string authMode,
            int sessionIdx, int attemptNo, string baseUrl, DateTime startUtc, DateTime endUtc,
            long durationMs, int httpStatus, bool success, string errorMsg)
        {
            string safeErr = string.IsNullOrWhiteSpace(errorMsg) ? string.Empty : "|Err=" + errorMsg.Replace("\r", " ").Replace("\n", " ");
            string msg = $"Event={eventType}|Mode={authMode}|SessionIdx={sessionIdx}|Attempt={attemptNo}|Endpoint={SafeEndpointHost(baseUrl)}|StartUtc={startUtc:O}|EndUtc={endUtc:O}|DurationMs={durationMs}|HttpStatus={httpStatus}|Success={success}{safeErr}";
            if (success)
                TenXLogger.Info("APInvoiceSync", execId, tenantId, companyDb, "AUTH_EVENT", msg);
            else
                TenXLogger.Warn("APInvoiceSync", execId, tenantId, companyDb, "AUTH_EVENT", msg);
        }

        private static string SafeEndpointHost(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return "-";
            if (Uri.TryCreate(url, UriKind.Absolute, out Uri u))
            {
                return u.GetLeftPart(UriPartial.Authority) + u.AbsolutePath;
            }
            return url;
        }

        internal static bool ClassifyPrePostOrDispatchFailure(SlPostResponse hRes, out string errCode, out string errMsg)
        {
            if (string.Equals(hRes.WebExceptionStatusName, "PreDispatchException", StringComparison.OrdinalIgnoreCase))
            {
                errCode = "PRE_DISPATCH_ERR";
                errMsg = $"Worker exception before Service Layer dispatch: {hRes.ExceptionMessage}";
                return true;
            }
            if (string.Equals(hRes.WebExceptionStatusName, "PrePostLookupError", StringComparison.OrdinalIgnoreCase))
            {
                errCode = "PRE_POST_LOOKUP_ERR";
                errMsg = !string.IsNullOrWhiteSpace(hRes.ExceptionMessage)
                    ? hRes.ExceptionMessage
                    : "Pre-POST SAP lookup failed; nothing sent to Service Layer.";
                return true;
            }
            errCode = string.Empty;
            errMsg = string.Empty;
            return false;
        }

        internal sealed class PreparedDocItem
        {
            public int HdrDocEntry;
            public int LineId;
            public int SrcDocEntry;
            public string SrcDocNum;
            public string CardCode;
            public string Branch;
            public string Series;
            public int AttemptNo;
            public string ReqId;
            public string UsrCd;
            public string HdrNotRec;
            public string NotRec;
            public string NotSts;
            public string PayloadJson;
            public int ItemLineCount;
            public DateTime ClaimedUtc;
            public DateTime PostStartUtc;
            public DateTime PostEndUtc;
            public string LastRawErrCode;
            public string LastRawErrMsg;
        }

        private sealed class CompletedDocResult
        {
            public PreparedDocItem Item;
            public SlPostResponse HttpRes;
            public string PostStartStr;
            public string PostEndStr;
            public long PostDurationMs;
            public int WorkerId;
            public bool SessionReused;
            public long AuthWaitMs;
        }

        internal sealed class NotificationItem
        {
            public readonly string Recipient;
            public readonly string Subject;
            public readonly string Body;
            public readonly string ReqId;
            public readonly string GrpoNum;
            public readonly string ApInvEntry;
            public readonly string StatusText;

            public NotificationItem(string recipient, string subject, string body, string reqId, string grpoNum, string apInvEntry, string statusText)
            {
                Recipient = recipient;
                Subject = subject;
                Body = body;
                ReqId = reqId;
                GrpoNum = grpoNum;
                ApInvEntry = apInvEntry;
                StatusText = statusText;
            }
        }
    }
}
