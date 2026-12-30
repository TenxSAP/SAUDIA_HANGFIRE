using System;
using System.Collections.Generic;
using System.Configuration;
using System.Data.SqlClient;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Hosting;
using Hangfire;
using Hangfire.Dashboard;
using Hangfire.Logging;
using Hangfire.SqlServer;
using Hangfire.Storage;
using HangfireTemplate.Config;
using HangfireTemplate.Services;
using Microsoft.Owin;
using Owin;

[assembly: OwinStartup(typeof(HangfireTemplate.Startup))]

namespace HangfireTemplate
{
    public class Startup
    {
        public const string RecurringJobId = "background-ap-posting";
        public const string LegacyApSyncJobId = "sync-all-incoming-ap-documents";
        public const string ArRecurringJobId = "sync-all-ar-documents";
        public const string CronExpression = "*/10 * * * *";

        public const string DefaultApCronSchedule = "*/10 * * * *";
        public const string DefaultArCronSchedule = "5-59/10 * * * *";
        public const int DefaultCycleBudgetSeconds = 540;

        private static readonly object _serverStartLock = new object();
        private static bool _serverStarted = false;
        public static volatile bool IsStorageReady = false;
        private static int _storageLoopRunning = 0;
        private static Timer _heartbeatTimer;
        private static int _exceptionHooksRegistered;
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _unobservedLogThrottle =
            new System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        public static int GetEffectiveSyncIntervalMinutes()
        {
            return TenantRegistry.GetSyncIntervalMinutes();
        }

        public static string GetEffectiveApSchedule()
        {
            try
            {
                var c = CentralConfigProvider.GetActiveConfig();
                if (c?.Scheduling != null && !string.IsNullOrWhiteSpace(c.Scheduling.ApCron))
                    return c.Scheduling.ApCron.Trim();
            }
            catch { }
            string cfg = ConfigurationManager.AppSettings["APInvoiceSyncSchedule"];
            if (!string.IsNullOrWhiteSpace(cfg)) return cfg.Trim();
            int interval = GetEffectiveSyncIntervalMinutes();
            return $"*/{interval} * * * *";
        }

        public static string GetEffectiveArSchedule()
        {
            try
            {
                var c = CentralConfigProvider.GetActiveConfig();
                if (c?.Scheduling != null && !string.IsNullOrWhiteSpace(c.Scheduling.ArCron))
                    return c.Scheduling.ArCron.Trim();
            }
            catch { }
            string cfg = ConfigurationManager.AppSettings["ARInvoiceSyncSchedule"];
            if (!string.IsNullOrWhiteSpace(cfg)) return cfg.Trim();
            int interval = GetEffectiveSyncIntervalMinutes();
            int offset = Math.Max(1, interval / 2);
            return $"{offset}-59/{interval} * * * *";
        }

        public static int GetEffectiveCycleBudgetSeconds()
        {
            string cfg = ConfigurationManager.AppSettings["CycleBudgetSeconds"];
            if (int.TryParse(cfg, out int val) && val > 0)
            {
                return val;
            }
            return DefaultCycleBudgetSeconds;
        }

        public static bool GetLogDuplicateSkipDetail()
        {
            string cfg = ConfigurationManager.AppSettings["LogDuplicateSkipDetail"];
            if (bool.TryParse(cfg, out bool val))
            {
                return val;
            }
            return true;
        }

        internal static bool LastWebConfigCheckOk { get; private set; } = true;
        internal static string LastWebConfigCheckMessage { get; private set; } = "WEBCONFIG_CHECK ok";

        internal static (bool Ok, int Count, string Message) CheckWebConfigInitializationPage(string webConfigPath = null)
        {
            string path = webConfigPath;
            if (string.IsNullOrWhiteSpace(path))
            {
                path = HostingEnvironment.MapPath("~/Web.config")
                    ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Web.config");
            }
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                LastWebConfigCheckOk = true;
                LastWebConfigCheckMessage = "WEBCONFIG_CHECK ok";
                return (true, 0, LastWebConfigCheckMessage);
            }
            try
            {
                var doc = System.Xml.Linq.XDocument.Load(path);
                var adds = doc.Root?
                    .Element("system.webServer")?
                    .Element("applicationInitialization")?
                    .Elements("add")
                    .ToList() ?? new List<System.Xml.Linq.XElement>();
                int count = adds.Count;
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                bool hasDupKey = false;
                foreach (var el in adds)
                {
                    string val = ((string)el.Attribute("initializationPage") ?? string.Empty).Trim();
                    if (!seen.Add(val))
                    {
                        hasDupKey = true;
                    }
                }
                if (count > 1 || hasDupKey)
                {
                    string msg = $"WEBCONFIG_CHECK duplicate initializationPage entries={count}";
                    LastWebConfigCheckOk = false;
                    LastWebConfigCheckMessage = msg;
                    TenXLogger.Error("Hangfire", "-", "-", "-", "WEBCONFIG_CHECK", msg);
                    return (false, count, msg);
                }

                var csAdds = doc.Root?
                    .Element("connectionStrings")?
                    .Elements("add")
                    .ToList() ?? new List<System.Xml.Linq.XElement>();
                var csSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var cs in csAdds)
                {
                    string name = ((string)cs.Attribute("name") ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(name) && !csSeen.Add(name))
                    {
                        string msg = $"WEBCONFIG_CHECK duplicate connectionString name={name}";
                        LastWebConfigCheckOk = false;
                        LastWebConfigCheckMessage = msg;
                        TenXLogger.Error("Hangfire", "-", "-", "-", "WEBCONFIG_CHECK", msg);
                        return (false, csAdds.Count, msg);
                    }
                }
                LastWebConfigCheckOk = true;
                LastWebConfigCheckMessage = "WEBCONFIG_CHECK ok";
                TenXLogger.Info("Hangfire", "-", "-", "-", "WEBCONFIG_CHECK", LastWebConfigCheckMessage);
                return (true, count, LastWebConfigCheckMessage);
            }
            catch (Exception ex)
            {
                string msg = $"WEBCONFIG_CHECK malformed_xml: {ex.Message}";
                LastWebConfigCheckOk = false;
                LastWebConfigCheckMessage = msg;
                TenXLogger.Error("Hangfire", "-", "-", "-", "WEBCONFIG_CHECK", msg, ex);
                return (false, -1, msg);
            }
        }

        internal static bool LastRuntimeCheckOk { get; private set; } = true;
        internal static string LastRuntimeCheckMessage { get; private set; } = "RUNTIME_CHECK ok";

        private static bool ProbeDirWritable(string dirPath, out string err)
        {
            err = string.Empty;
            try
            {
                if (string.IsNullOrWhiteSpace(dirPath)) { err = "empty"; return false; }
                Directory.CreateDirectory(dirPath);
                string probe = Path.Combine(dirPath, ".rw_probe_" + Guid.NewGuid().ToString("N") + ".tmp");
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
                return true;
            }
            catch (Exception ex)
            {
                err = ex.Message;
                return false;
            }
        }

        internal static (bool Ok, string Message) RunStartupRuntimeCheck()
        {
            try
            {
                string logRoot = TenXLogger.GetEffectiveLogRoot();
                string appData = HostingEnvironment.MapPath("~/App_Data")
                    ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "App_Data");
                bool logWritable = ProbeDirWritable(logRoot, out string logErr);
                bool appDataWritable = ProbeDirWritable(appData, out string appDataErr);
                string bitness = Environment.Is64BitProcess ? "64-bit" : "32-bit";
                string identity = string.Empty;
                try { identity = System.Security.Principal.WindowsIdentity.GetCurrent()?.Name ?? "unknown"; } catch { identity = "unknown"; }

                bool hasHdb64 = false;
                bool hasHdb32 = false;
                try
                {
                    using (var k64 = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\ODBC\ODBCINST.INI\ODBC Drivers"))
                    {
                        hasHdb64 = k64?.GetValue("HDBODBC") != null;
                    }
                    using (var k32 = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\ODBC\ODBCINST.INI\ODBC Drivers"))
                    {
                        hasHdb32 = k32?.GetValue("HDBODBC32") != null;
                    }
                }
                catch { }

                string[] probeAssemblies = { "Sap.Data.Hana.v4.5", "Hangfire.Core", "Hangfire.SqlServer", "Newtonsoft.Json", "EntityFramework", "System.Web.Mvc" };
                var missingAsm = new List<string>();
                foreach (var a in probeAssemblies)
                {
                    try { Assembly.Load(a); }
                    catch { missingAsm.Add(a); }
                }

                string customErrorsMode = "unknown";
                try
                {
                    var ce = ConfigurationManager.GetSection("system.web/customErrors") as System.Web.Configuration.CustomErrorsSection;
                    if (ce != null) customErrorsMode = ce.Mode.ToString();
                }
                catch { }

                bool ok = logWritable && appDataWritable && missingAsm.Count == 0 && (!Environment.Is64BitProcess || hasHdb64);
                string msg = $"RUNTIME_CHECK bitness={bitness} identity={identity} logWritable={logWritable} appDataWritable={appDataWritable} HDBODBC={hasHdb64} HDBODBC32={hasHdb32} customErrors={customErrorsMode} missingAssemblies={(missingAsm.Count == 0 ? "none" : string.Join(",", missingAsm))}";
                if (!logWritable) msg += $" logErr={logErr}";
                if (!appDataWritable) msg += $" appDataErr={appDataErr}";

                LastRuntimeCheckOk = ok;
                LastRuntimeCheckMessage = msg;
                if (ok) TenXLogger.Info("Hangfire", "-", "-", "-", "RUNTIME_CHECK", msg);
                else TenXLogger.Error("Hangfire", "-", "-", "-", "RUNTIME_CHECK", msg);
                return (ok, msg);
            }
            catch (Exception ex)
            {
                string msg = $"RUNTIME_CHECK error={ex.Message}";
                LastRuntimeCheckOk = false;
                LastRuntimeCheckMessage = msg;
                TenXLogger.Error("Hangfire", "-", "-", "-", "RUNTIME_CHECK", msg, ex);
                return (false, msg);
            }
        }

        public void Configuration(IAppBuilder app)
        {
            // 1. Get SQL Server Connection String from Web.config EXACTLY as written, validate safety, and derive DatabaseTag BEFORE any logging
            string rawConnectionString = ConfigurationManager.ConnectionStrings["DBEntities"]?.ConnectionString ?? string.Empty;
            string connectionString = SqlDiagnosticsService.NormalizeSqlConnectionString(rawConnectionString);
            string dbTag = "UNKNOWN";
            try
            {
                var scsb = new SqlConnectionStringBuilder(connectionString);
                dbTag = !string.IsNullOrWhiteSpace(scsb.InitialCatalog) ? scsb.InitialCatalog : "UNKNOWN";
            }
            catch
            {
                dbTag = "UNKNOWN";
            }
            TenXLogger.DatabaseTag = dbTag;
            CheckWebConfigInitializationPage();
            RunStartupRuntimeCheck();

            // 0. Route Hangfire internal logs and job lifecycle events to C:\10XLogs\Hangfire
            LogProvider.SetCurrentLogProvider(new TenXHangfireLogProvider());
            GlobalJobFilters.Filters.Add(new TenXHangfireJobFilter());
            RegisterGlobalExceptionLogging();

            // Re-read tenants.config on app start (restartOnExternalChanges="false")
            try
            {
                ConfigurationManager.RefreshSection("tenants");
                TenantRegistry.ResetForTesting();
                TenantRegistry.LoadAllTenants();
            }
            catch { }

            // Step 2 & 6: Log Effective Schedule Configurations
            string apSched = GetEffectiveApSchedule();
            int budgetSec = GetEffectiveCycleBudgetSeconds();
            bool logDupDetail = GetLogDuplicateSkipDetail();
            TenXLogger.Info("Hangfire", "-", "-", "-", "SCHEDULE_CONFIG",
                $"Effective schedule: AP='{apSched}', Budget={budgetSec}s, LogDuplicateSkipDetail={logDupDetail}");

            // Step 6: Startup Resilience: Probe SQL Server connection before initializing Hangfire storage
            if (TestSqlConnection(connectionString, out Exception sqlEx))
            {
                IsStorageReady = true;
                InitializeHangfireServer(app, connectionString, dbTag, registerDashboard: true);
                Task.Run(() =>
                {
                    try { SqlDiagnosticsService.RunAllDatabasesSuiteAndLog(attemptAutoSchemaRepair: true); }
                    catch { }
                });
            }
            else
            {
                IsStorageReady = false;
                string errMsg = sqlEx?.Message ?? "Connection probe failed";
                TenXLogger.Warn("Hangfire", "-", "-", "-", "STORAGE_WAIT",
                    $"SQL Server storage not ready ({errMsg}); launching background resilience retry loop...");
                if (Interlocked.CompareExchange(ref _storageLoopRunning, 1, 0) == 0)
                {
                    Task.Run(() => StartStorageResilienceLoop(app, connectionString, dbTag));
                }
            }

            // 6. Log OWIN shutdown when app pool recycles or stops
            object tokenObj;
            if (app.Properties != null && app.Properties.TryGetValue("host.OnAppDisposing", out tokenObj) && tokenObj is CancellationToken ct)
            {
                ct.Register(() =>
                {
                    string reason = "OWIN host.OnAppDisposing";
                    try { reason += $" ({HostingEnvironment.ShutdownReason})"; } catch { }
                    _heartbeatTimer?.Dispose();
                    TenXLogger.Warn("Hangfire", "-", "-", "-", "SHUTDOWN_REQUESTED", $"Application stopping: {reason} | dbTag={dbTag}");
                });
            }
        }

        private static void RegisterGlobalExceptionLogging()
        {
            if (Interlocked.Exchange(ref _exceptionHooksRegistered, 1) != 0) return;

            AppDomain.CurrentDomain.UnhandledException += (sender, args) =>
            {
                try
                {
                    var ex = args?.ExceptionObject as Exception;
                    string msg = ex != null ? ex.Message : (args?.ExceptionObject?.ToString() ?? "Unknown unhandled exception");
                    TenXLogger.Fatal("Hangfire", "-", "-", "-", "APP_UNHANDLED_EXCEPTION",
                        $"AppDomain unhandled exception (isTerminating={args?.IsTerminating}): {msg}", ex);
                }
                catch { }
            };

            TaskScheduler.UnobservedTaskException += (sender, args) =>
            {
                try
                {
                    args?.SetObserved();
                    string msg = args?.Exception?.GetBaseException()?.Message ?? args?.Exception?.Message ?? "Unknown";
                    DateTime now = DateTime.UtcNow;
                    if (!_unobservedLogThrottle.TryGetValue(msg, out var nextAllowed) || now >= nextAllowed)
                    {
                        _unobservedLogThrottle[msg] = now.AddMinutes(10);
                        TenXLogger.Warn("Hangfire", "-", "-", "-", "UNOBSERVED_TASK_EXCEPTION",
                            $"Unobserved task exception (observed): {TenXLogger.Redact(msg)}");
                    }
                }
                catch { }
            };
        }

        private static bool TestSqlConnection(string connStr, out Exception error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(connStr)) return false;
            try
            {
                using (var conn = new SqlConnection(connStr))
                {
                    conn.Open();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = "SELECT 1";
                        cmd.CommandTimeout = 5;
                        cmd.ExecuteScalar();
                    }
                }
                return true;
            }
            catch (ArgumentException argEx)
            {
                error = new ArgumentException($"Invalid SQL connection string keyword (use 'User Id' instead of 'UserId'): {TenXLogger.Redact(argEx.Message)}", argEx);
                return false;
            }
            catch (Exception ex)
            {
                error = ex;
                return false;
            }
        }

        private static async Task StartStorageResilienceLoop(IAppBuilder app, string connectionString, string dbTag)
        {
            int[] backoffSeconds = new int[] { 5, 10, 30, 60 };
            int attempt = 0;

            try
            {
                while (true)
                {
                    attempt++;
                    int delaySec = backoffSeconds[Math.Min(attempt - 1, backoffSeconds.Length - 1)];
                    await Task.Delay(TimeSpan.FromSeconds(delaySec)).ConfigureAwait(false);

                    if (TestSqlConnection(connectionString, out Exception probeEx))
                    {
                        IsStorageReady = true;
                        TenXLogger.Info("Hangfire", "-", "-", "-", "STORAGE_READY",
                            $"SQL Server storage connected successfully after {attempt} attempts. Starting Hangfire server...");
                        InitializeHangfireServer(app, connectionString, dbTag, registerDashboard: false);
                        try { SqlDiagnosticsService.RunAllDatabasesSuiteAndLog(attemptAutoSchemaRepair: true); } catch { }
                        break;
                    }
                    else
                    {
                        string errMsg = probeEx?.Message ?? "Unreachable";
                        TenXLogger.Warn("Hangfire", "-", "-", "-", "STORAGE_WAIT",
                            $"SQL Server storage not ready (attempt {attempt}, error: {errMsg}); retrying in {delaySec}s...");
                    }
                }
            }
            finally
            {
                Interlocked.Exchange(ref _storageLoopRunning, 0);
            }
        }

        public static async Task<bool> RunStorageResilienceRetryLoopAsync(
            Func<bool> connectionProbe,
            Action onConnected,
            Action<string, int> onWait,
            CancellationToken token,
            int maxAttempts = 5)
        {
            int[] backoff = new int[] { 5, 10, 30, 60 };
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                if (token.IsCancellationRequested) return false;
                if (connectionProbe())
                {
                    onConnected?.Invoke();
                    return true;
                }
                int delay = backoff[Math.Min(attempt - 1, backoff.Length - 1)];
                onWait?.Invoke($"Attempt {attempt} failed", delay);
                await Task.Delay(10, token).ConfigureAwait(false); // short delay in test mode
            }
            return false;
        }

        private static void InitializeHangfireServer(IAppBuilder app, string connectionString, string dbTag, bool registerDashboard = true)
        {
            try
            {
                // 2. Configure Hangfire to store jobs in SQL Server with explicit schema creation & polling options
                var sqlOptions = new SqlServerStorageOptions
                {
                    PrepareSchemaIfNecessary = true,
                    SchemaName = "Hangfire",
                    QueuePollInterval = TimeSpan.FromSeconds(15),
                    CommandBatchMaxTimeout = TimeSpan.FromMinutes(5),
                    SlidingInvisibilityTimeout = TimeSpan.FromMinutes(5)
                };
                GlobalConfiguration.Configuration
                    .UseSqlServerStorage(connectionString, sqlOptions);
                SyncControlService.EnsureSchema(connectionString);
                SyncControlService.VerifyHangfireSchema(connectionString);

                // Measure Hangfire storage latency in background without blocking startup
                if (!string.IsNullOrWhiteSpace(connectionString))
                {
                    Task.Run(() =>
                    {
                        try
                        {
                            var latencies = new List<long>();
                            using (var conn = new SqlConnection(connectionString))
                            {
                                conn.Open();
                                for (int i = 0; i < 3; i++)
                                {
                                    var sw = Stopwatch.StartNew();
                                    using (var cmd = conn.CreateCommand())
                                    {
                                        cmd.CommandText = "SELECT 1";
                                        cmd.ExecuteScalar();
                                    }
                                    sw.Stop();
                                    latencies.Add(sw.ElapsedMilliseconds);
                                }
                            }

                            if (latencies.Count > 0)
                            {
                                long min = latencies.Min();
                                long max = latencies.Max();
                                double avg = latencies.Average();
                                TenXLogger.Info("Hangfire", "-", "-", "-", "STORAGE_LATENCY",
                                    $"min={min}ms, avg={avg:F1}ms, max={max}ms (sampled 3 roundtrips to Hangfire storage)");

                                if (avg > 300.0)
                                {
                                    TenXLogger.Warn("Hangfire", "-", "-", "-", "STORAGE_LATENCY_WARN",
                                        $"High Hangfire storage latency detected (avg={avg:F1}ms > 300ms). For optimal performance, a local SQL Server is recommended for Hangfire job storage.");
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            TenXLogger.Warn("Hangfire", "-", "-", "-", "STORAGE_LATENCY_FAIL", $"Failed sampling storage latency: {ex.Message}");
                        }
                    });
                }

                // 3. Enable Hangfire Dashboard at http://localhost:PORT/hangfire (protected by Forms Auth)
                if (registerDashboard && app != null)
                {
                    app.UseHangfireDashboard("/hangfire", new DashboardOptions
                    {
                        Authorization = new[] { new HangfireFormsDashboardAuthorizationFilter() }
                    });
                }

                // 4. Start exactly ONE Background Job Processing Server per app instance with stable ServerName
                string machineName = Environment.MachineName;
                string serverName = $"{machineName}:{dbTag}";

                int workerCount = 4;
                try
                {
                    var central = CentralConfigProvider.GetActiveConfig();
                    if (central?.Workers != null && central.Workers.ConfiguredWorkerCount >= 1)
                        workerCount = Math.Max(1, Math.Min(20, central.Workers.ConfiguredWorkerCount));
                }
                catch { }
                string workerCfg = ConfigurationManager.AppSettings["HangfireWorkerCount"];
                if (!string.IsNullOrWhiteSpace(workerCfg) && int.TryParse(workerCfg, out int parsedWorkers) && workerCount == 4)
                {
                    workerCount = Math.Max(1, Math.Min(20, parsedWorkers));
                }

                string queueCfg = ConfigurationManager.AppSettings["HangfireQueueName"];
                var baseQueues = string.IsNullOrWhiteSpace(queueCfg)
                    ? new[] { "default" }
                    : queueCfg.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(q => q.Trim()).Where(q => q.Length > 0).DefaultIfEmpty("default");
                string[] queuesArr = baseQueues
                    .Concat(new[] { "scheduled", "continuous" })
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                var serverOptions = new BackgroundJobServerOptions
                {
                    ServerName = serverName,
                    WorkerCount = workerCount,
                    Queues = queuesArr,
                    ServerTimeout = TimeSpan.FromMinutes(2),
                    HeartbeatInterval = TimeSpan.FromSeconds(15),
                    ShutdownTimeout = TimeSpan.FromSeconds(15)
                };

                lock (_serverStartLock)
                {
                    if (!_serverStarted)
                    {
                        var bgServer = new BackgroundJobServer(serverOptions);
                        HangfireAppLifecycleManager.Register(bgServer);
                        _serverStarted = true;
                    }
                }

                LogStartupConfigAudit();

                // Sync control table already ensured above before starting recurring jobs
                var serviceState = ServiceStateManager.GetState();
                bool isOperatorStopped = string.Equals(serviceState.DesiredState, "stopped", StringComparison.OrdinalIgnoreCase);
                bool isPaused = (!string.IsNullOrWhiteSpace(connectionString) && SyncControlService.IsPaused(connectionString)) || isOperatorStopped;

                string apSchedule = GetEffectiveApSchedule();
                string arSchedule = GetEffectiveArSchedule();
                bool apSyncEnabled = !string.Equals((ConfigurationManager.AppSettings["Sync:ApSyncEnabled"] ?? "true").Trim(), "false", StringComparison.OrdinalIgnoreCase);

                // Always remove obsolete sync-all-incoming-ap-documents and sync-all-ar-documents recurring entries
                try
                {
                    RecurringJob.RemoveIfExists(LegacyApSyncJobId);
                    RecurringJob.RemoveIfExists(ArRecurringJobId);
                }
                catch (Exception ex)
                {
                    TenXLogger.Warn("Hangfire", "-", "-", "-", "RECURRING_REMOVE_FAIL", $"Could not remove legacy recurring jobs: {ex.Message}");
                }

                // 5. RECURRING JOB: Background AP Posting (only if NOT paused / stopped)
                if (!isOperatorStopped && apSyncEnabled)
                {
                    BackgroundApPostingService.AutoResumeIfNotStopped();
                }
                if (!isPaused && apSyncEnabled)
                {
                    try
                    {
                        RecurringJob.AddOrUpdate<BackgroundApPostingService>(
                            RecurringJobId,
                            svc => svc.RunActiveEnvironmentCycle(),
                            apSchedule
                        );
                        TenXLogger.Info("Hangfire", "-", "-", "-", "RECURRING_REG", $"Registered recurring job '{RecurringJobId}' ({apSchedule}).");
                    }
                    catch (Exception ex)
                    {
                        TenXLogger.Error("Hangfire", "-", "-", "-", "RECURRING_REG_FAIL", $"Failed registering recurring job '{RecurringJobId}': {ex.Message}", ex);
                    }

                    try
                    {
                        MigratedJobScheduler.RegisterAllJobs(CentralConfigProvider.GetActiveConfig());
                        MigratedJobScheduler.StartContinuousPollers();
                    }
                    catch (Exception ex)
                    {
                        TenXLogger.Error("Hangfire", "-", "-", "-", "MIGRATED_JOBS_REG_FAIL", ex.Message, ex);
                    }

                    IReadOnlyList<TenantContext> loadedTenants = null;
                    try
                    {
                        loadedTenants = CentralConfigProvider.GetActiveEnvironmentAsTenantList();
                    }
                    catch (Exception ex)
                    {
                        TenXLogger.Error("Hangfire", "-", "-", "-", "TENANTS_LOAD_FAIL", $"Failed loading active environment at startup: {ex.Message}", ex);
                    }

                    int tenantsEnabled = loadedTenants != null ? loadedTenants.Count(t => t.Enabled && t.IsReady) : 0;
                    int intervalMinutes = GetEffectiveSyncIntervalMinutes();
                    TenXLogger.Info("Hangfire", "-", "-", "-", "SERVICE_STARTED",
                        $"SERVICE_STARTED desiredState=running tenantsEnabled={tenantsEnabled} interval={intervalMinutes}");

                    if (loadedTenants != null && loadedTenants.Count > 0)
                    {
                        var statusLines = new StringBuilder();
                        string timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                        statusLines.AppendLine($"[{timestamp}] [TENANT_ROSTER] Active Environment ({loadedTenants.Count}):");
                        foreach (var t in loadedTenants)
                        {
                            if (t.Enabled && t.HasPlaceholderCredentials)
                            {
                                TenXLogger.Error("TenantRegistry", t.Id, "-", "-", "TENANT_CONFIG_ERROR",
                                    $"Environment '{t.Id}' is enabled but contains placeholder credentials ('CHANGE_ME').");
                                statusLines.AppendLine($"  - [{t.Id}] (DB: {t.CompanyDb}) NOT CONFIGURED");
                            }
                            else
                            {
                                string statusMsg = $"Environment ID: {t.Id} | DB: {t.CompanyDb} | Source: {t.HanaConnectionSource} | Enabled: {t.Enabled}";
                                TenXLogger.Info("Hangfire", t.Id, "-", "-", "TENANT_STATUS", statusMsg);
                                statusLines.AppendLine($"  - [{t.Id}] (DB: {t.CompanyDb}) Enabled={t.Enabled}");
                            }
                        }

                        try
                        {
                            string appDataPath = HostingEnvironment.MapPath("~/App_Data")
                                ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "App_Data");
                            if (!Directory.Exists(appDataPath)) Directory.CreateDirectory(appDataPath);
                            string dashboardLog = Path.Combine(appDataPath, "APInvoiceSyncLogs.txt");
                            File.AppendAllText(dashboardLog, statusLines.ToString());
                        }
                        catch { }

                        try
                        {
                            HanaConnectionFactory.LogStartupBitnessAndDriverChecks(loadedTenants);
                            HanaConnectionFactory.RunStartupTenantSelfTest(loadedTenants);
                        }
                        catch { }
                    }
                }
                else
                {
                    try
                    {
                        RecurringJob.RemoveIfExists(RecurringJobId);
                        if (isOperatorStopped)
                        {
                            TenXLogger.Warn("Hangfire", "-", "-", "-", "SERVICE_START_SKIPPED", "SERVICE_START_SKIPPED reason=operator_stopped");
                        }
                        else
                        {
                            TenXLogger.Warn("Hangfire", "-", "-", "-", "RECURRING_REG", $"SYNC PAUSED - not registering recurring job '{RecurringJobId}'.");
                        }
                    }
                    catch (Exception ex)
                    {
                        TenXLogger.Warn("Hangfire", "-", "-", "-", "RECURRING_REMOVE_FAIL", $"Could not remove recurring job while paused: {ex.Message}");
                    }
                }

                Assembly asm = typeof(Startup).Assembly;
                string appVersion = asm.GetName().Version?.ToString() ?? "unknown";
                string buildDateUtc = "unknown";
                try
                {
                    if (!string.IsNullOrEmpty(asm.Location) && File.Exists(asm.Location))
                    {
                        buildDateUtc = File.GetLastWriteTimeUtc(asm.Location).ToString("yyyy-MM-dd HH:mm:ss");
                    }
                }
                catch { }

                string queues = serverOptions.Queues != null ? string.Join(",", serverOptions.Queues) : "default";
                string siteInfo = $"site={HostingEnvironment.SiteName ?? "-"}, appVPath={HostingEnvironment.ApplicationVirtualPath ?? "-"}";

                TenXLogger.Info(
                    "Hangfire",
                    "-",
                    "-",
                    "-",
                    "STARTUP",
                    $"Hangfire server started | serverName={serverName} | dbTag={dbTag} | {siteInfo} | workers={serverOptions.WorkerCount} | queues={queues} | recurringJob={RecurringJobId} ({apSchedule}, paused={isPaused}) | logRoot={TenXLogger.GetEffectiveLogRoot()} | retentionDays={TenXLogger.GetRetentionDays()} | version={appVersion} | buildUtc={buildDateUtc}");

                var startupBlockerCfg = CentralConfigProvider.GetActiveConfig();
                bool startupPostOn = startupBlockerCfg?.ApProcessing?.PostingEnabled ?? false;
                bool startupDryRun = startupBlockerCfg?.ApProcessing?.PostingDryRun ?? false;
                string startupBlocker = isPaused ? "Paused" : (!startupPostOn ? "Posting:Enabled=false" : "None");
                TenXLogger.Info("Hangfire", "-", "-", "-", "POSTING_BLOCKER", $"POSTING_BLOCKER reason={startupBlocker}");

                try
                {
                    PostingLogger.LogPathOnceAtStartup();
                    PostingLogger.UpdateFlags(startupPostOn, isPaused);
                    PostingLogger.LogEvent("-", "HANGFIRE_CONNECTED", "OK", 0, $"serverName={serverName} dbTag={dbTag} workers={serverOptions.WorkerCount}");
                    PostingLogger.LogEvent("-", "RECURRING_REG", (!isPaused && apSyncEnabled) ? "OK" : "SKIP", 0,
                        $"job={RecurringJobId} schedule={apSchedule} paused={isPaused} apSyncEnabled={apSyncEnabled}");
                    PostingLogger.LogEvent("-", "CONFIG_FLAGS", startupPostOn ? "OK" : "SKIP", 0,
                        $"Posting:Enabled={startupPostOn} Posting:DryRun={startupDryRun}");

                    var fi = TenantRegistry.GetTenantsFileInfo();
                    var allTenants = TenantRegistry.LoadAllTenants();
                    var enabledIds = allTenants != null
                        ? allTenants.Where(t => t != null && t.Enabled).Select(t => t.Id).ToList()
                        : new List<string>();
                    PostingLogger.LogEvent("-", "TENANTS_FILE", enabledIds.Count > 0 ? "OK" : "FAIL", 0,
                        $"path={fi.Path} time={fi.LastWrite} hash={fi.Hash12} enabled={string.Join(",", enabledIds)}");

                    if (startupBlocker == "None" && enabledIds.Count == 0)
                    {
                        startupBlocker = "TENANT_CONFIG_INCOMPLETE";
                    }
                    string blockerStatus = startupBlocker == "None" ? "OK" : (startupBlocker == "Posting:Enabled=false" ? "INFO" : "FAIL");
                    PostingLogger.LogEvent("-", "FIRST_BLOCKER", blockerStatus, 0, $"reason={startupBlocker}");
                }
                catch { }

                string buildInfoMsg = $"BUILD_INFO version={appVersion} built={buildDateUtc} apPartyMode={TaxillaSyncManager.APPartyMode}";
                TenXLogger.Info("Hangfire", "-", "-", "-", "BUILD_INFO", buildInfoMsg);
                TenXLogger.Info("Hangfire", "-", "-", "-", "AP_PARTY_MODE", $"AP_PARTY_MODE apPartyMode={TaxillaSyncManager.APPartyMode}");

                LogStorageRecoveryStats();
                CentralConfigProvider.MarkStartupApplied();

                // Start periodic 1-hour heartbeat logging
                StartHeartbeatTimer();

                // Non-blocking startup self-check (ConfigTestAll + ApPipelineCheck, read-only) — only when storage is ready
                if (IsStorageReady)
                {
                    Task.Run(() =>
                    {
                        try
                        {
                            var cfgRep = ConfigConnectionTester.RunConfigTestAll("Startup");
                            TenXLogger.Info("StartupCheck", "-", "-", "-", "CONFIG_TEST_ALL",
                                $"ok={cfgRep.Ok}|items={cfgRep.Items?.Count ?? 0}|passed={cfgRep.Items?.Count(i => i.Status == "PASS") ?? 0}|skipped={cfgRep.Items?.Count(i => i.Status == "SKIPPED") ?? 0}");
                            var apRep = ConfigConnectionTester.RunApPipelineCheck();
                            TenXLogger.Info("StartupCheck", "-", "-", "-", "AP_PIPELINE_CHECK",
                                $"env={apRep.EnvKey}|totalMs={apRep.TotalElapsedMs}|stages={apRep.Stages?.Count ?? 0}");
                        }
                        catch (Exception ex)
                        {
                            TenXLogger.Warn("StartupCheck", "-", "-", "-", "STARTUP_CHECK_WARN", TenXLogger.Redact(ex.Message));
                        }
                    }).ContinueWith(t => { var _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                }
            }
            catch (SqlException sqlEx)
            {
                if (sqlEx.Number == 262 || sqlEx.Number == 229 || sqlEx.Number == 2760 || sqlEx.Number == 15151)
                {
                    TenXLogger.Error("Hangfire", "-", "-", "-", "SERVER_START_FAIL",
                        $"SQL error {sqlEx.Number}: DB user lacks CREATE TABLE / CREATE SCHEMA permission. Grant db_owner or create the schema manually. Details: {sqlEx.Message}", sqlEx);
                }
                else
                {
                    TenXLogger.Error("Hangfire", "-", "-", "-", "SERVER_START_FAIL",
                        $"Failed starting Hangfire server (SQL error {sqlEx.Number}): {sqlEx.Message}", sqlEx);
                }
            }
            catch (Exception ex)
            {
                TenXLogger.Error("Hangfire", "-", "-", "-", "SERVER_START_FAIL", $"Failed starting Hangfire server: {ex.Message}", ex);
            }
        }

        private static void LogStartupConfigAudit()
        {
            string[] keys =
            {
                "Posting:Enabled", "Posting:DryRun", "Sync:ApSyncEnabled", "Sync:ApSyncCron",
                "APInvoiceSyncSchedule", "ARInvoiceSyncSchedule", "HangfireWorkerCount", "HangfireQueueName",
                "MaxParallelPostingWorkers", "ServiceLayerTimeoutMs", "StalePostingRecoveryMinutes",
                "LoginStaggerMs", "PreWarmSessions", "PostPreferNoContent", "NotifyPerDocument",
                "HanaCommandTimeoutSeconds", "TenXLogRoot", "LogFile",
                "TaxillaBaseUrl", "TaxillaTokenUrl", "TaxillaPostUrl", "TaxillaClientId", "TaxillaClientSecret"
            };
            var parts = new List<string>();
            foreach (string k in keys)
            {
                string v = ConfigurationManager.AppSettings[k];
                bool found = !string.IsNullOrWhiteSpace(v);
                parts.Add($"{k}={(found ? "FOUND" : "MISSING")}");
            }
            bool hasDb = !string.IsNullOrWhiteSpace(ConfigurationManager.ConnectionStrings["DBEntities"]?.ConnectionString);
            parts.Add($"ConnectionStrings:DBEntities={(hasDb ? "FOUND" : "MISSING")}");
            TenXLogger.Info("Hangfire", "-", "-", "-", "CONFIG_AUDIT", string.Join(" | ", parts));
        }

        private static void LogStorageRecoveryStats()
        {
            try
            {
                var monitor = JobStorage.Current?.GetMonitoringApi();
                if (monitor == null) return;

                var stats = monitor.GetStatistics();
                int recurringCount = 0;
                try
                {
                    using (var conn = JobStorage.Current.GetConnection())
                    {
                        recurringCount = conn.GetRecurringJobs()?.Count ?? 0;
                    }
                }
                catch { }

                TenXLogger.Info("Hangfire", "-", "-", "-", "STORAGE_RECOVERY",
                    $"Hangfire storage recovery check | recurringJobs={recurringCount} | enqueued={stats.Enqueued} | processing={stats.Processing} | scheduled={stats.Scheduled} | failed={stats.Failed} | servers={stats.Servers}");
                TenXLogger.Info("Hangfire", "-", "-", "-", "RECURRING_SCHEDULER_STARTED",
                    $"Recurring scheduler active with {recurringCount} registered recurring job(s).");
            }
            catch (Exception ex)
            {
                TenXLogger.Warn("Hangfire", "-", "-", "-", "STORAGE_RECOVERY_WARN",
                    $"Could not read Hangfire storage recovery stats at startup: {ex.Message}");
            }
        }

        private static void StartHeartbeatTimer()
        {
            _heartbeatTimer?.Dispose();
            _heartbeatTimer = new Timer(_ =>
            {
                try
                {
                    var proc = Process.GetCurrentProcess();
                    double wsMb = proc.WorkingSet64 / (1024.0 * 1024.0);
                    int threads = proc.Threads.Count;
                    TimeSpan uptime = DateTime.UtcNow - HeartbeatTracker.StartedUtc;

                    double freeDiskPct = 0;
                    try
                    {
                        string driveRoot = Path.GetPathRoot(TenXLogger.GetEffectiveLogRoot());
                        if (!string.IsNullOrEmpty(driveRoot))
                        {
                            var di = new DriveInfo(driveRoot);
                            if (di.IsReady)
                            {
                                freeDiskPct = (di.AvailableFreeSpace * 100.0) / di.TotalSize;
                            }
                        }
                    }
                    catch { }

                    string lastAp = HeartbeatTracker.LastApCycleEndUtc.HasValue
                        ? $"{HeartbeatTracker.LastApCycleResult} ({HeartbeatTracker.LastApDurationMs}ms at {HeartbeatTracker.LastApCycleEndUtc.Value:yyyy-MM-dd HH:mm:ss})"
                        : "Never";
                    string lastAr = HeartbeatTracker.LastArCycleEndUtc.HasValue
                        ? $"{HeartbeatTracker.LastArCycleResult} ({HeartbeatTracker.LastArDurationMs}ms at {HeartbeatTracker.LastArCycleEndUtc.Value:yyyy-MM-dd HH:mm:ss})"
                        : "Never";

                    TenXLogger.Info("Hangfire", "-", "-", "-", "HEARTBEAT",
                        $"uptime={uptime.TotalHours:F1}h, workingSetMb={wsMb:F1}, threads={threads}, freeDiskPct={freeDiskPct:F1}%, lastAp={lastAp}, lastAr={lastAr}");
                }
                catch (Exception ex)
                {
                    TenXLogger.Warn("Hangfire", "-", "-", "-", "HEARTBEAT_FAIL", $"Failed logging periodic heartbeat: {ex.Message}");
                }
            }, null, TimeSpan.FromHours(1), TimeSpan.FromHours(1));
        }
    }

    public sealed class HangfireFormsDashboardAuthorizationFilter : IDashboardAuthorizationFilter
    {
        public bool Authorize(DashboardContext context)
        {
            var http = System.Web.HttpContext.Current;
            return http?.User?.Identity != null && http.User.Identity.IsAuthenticated;
        }
    }
}
