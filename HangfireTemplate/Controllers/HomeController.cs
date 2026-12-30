using System;
using System.IO;
using System.Linq;
using System.Web.Hosting;
using System.Web.Mvc;
using Hangfire;
using Hangfire.Storage;
using HangfireTemplate.Filters;
using HangfireTemplate.Models;

namespace HangfireTemplate.Controllers
{
    public class HomeController : Controller
    {
        // GET: / (AP Invoice Synchronization & Hangfire Dashboard)
        public ActionResult Index()
        {
            var model = new APInvoiceDashboardViewModel();

            // Read the AP Invoice sync log file from App_Data/APInvoiceSyncLogs.txt
            string appDataPath = HostingEnvironment.MapPath("~/App_Data") 
                ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "App_Data");
            string apLogFilePath = Path.Combine(appDataPath, "APInvoiceSyncLogs.txt");
            model.APSyncLogFilePath = apLogFilePath;

            if (FileExists(apLogFilePath))
            {
                model.APSyncLogFileContent = ReadFileWithRetry(apLogFilePath);
            }
            else
            {
                model.APSyncLogFileContent = "AP Invoice sync log file has not been created yet. It will be generated when the Hangfire job runs.";
            }

            // Read persistent operator desired state
            var state = Services.ServiceStateManager.GetState();
            model.IsStopped = string.Equals(state.DesiredState, "stopped", StringComparison.OrdinalIgnoreCase);
            model.ChangedBy = state.ChangedBy;
            model.ChangedAtUtc = state.ChangedAtUtc;
            model.IsLocalRequest = Request.IsLocal;
            model.TenantLimitExceeded = Config.TenantRegistry.TenantLimitExceeded;
            model.ConfiguredEnabledTenantCount = Config.TenantRegistry.ConfiguredEnabledTenantCount;
            model.MaxTenants = Config.TenantRegistry.MaxTenants;

            try
            {
                string connStr = System.Configuration.ConfigurationManager.ConnectionStrings["DBEntities"]?.ConnectionString;
                var loadedTenants = Config.TenantRegistry.LoadAllTenants();
                var tenantStates = !string.IsNullOrWhiteSpace(connStr)
                    ? Services.SyncControlService.GetAllTenantStates(connStr)
                    : new System.Collections.Generic.Dictionary<string, Services.TenantControlStatus>();

                if (loadedTenants != null)
                {
                    foreach (var t in loadedTenants)
                    {
                        bool tPaused = tenantStates.TryGetValue(t.Id, out var tState) && tState.IsPaused;
                        var lastRun = Services.TenantRunHistoryTracker.GetLastRun(t.Id);

                        model.Tenants.Add(new TenantStatusRowViewModel
                        {
                            TenantId = t.Id,
                            CompanyDb = t.CompanyDb,
                            Enabled = t.Enabled,
                            ArSyncEnabled = t.ArSyncEnabled,
                            IsPaused = tPaused,
                            IsReady = t.IsReady,
                            NotReadyReason = t.NotReadyReason,
                            LastRunTime = lastRun != null ? lastRun.TimestampUtc.ToString("yyyy-MM-dd HH:mm:ss") + " UTC" : "Never",
                            LastRunStatus = lastRun?.Status ?? "N/A",
                            LastRunDurationMs = lastRun?.DurationMs ?? 0,
                            DocsProcessed = lastRun?.DocsProcessed ?? 0,
                            Message = lastRun?.Message ?? string.Empty
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                Services.TenXLogger.Warn("HomeController", "-", "-", "-", "TENANTS_VIEW_LOAD_FAIL", $"Failed loading tenants for Index view: {ex.Message}");
            }

            return View(model);
        }

        private static readonly object _healthCacheLock = new object();
        private static DateTime _healthWaitingCachedUtc = DateTime.MinValue;
        private static int _healthWaitingCachedCount = 0;

        // GET: /Home/Health (Lightweight warm-up and monitoring endpoint: 60s cached waiting count, no company/user details, no secrets)
        [HttpGet]
        [AllowAnonymous]
        public ActionResult Health()
        {
            TimeSpan uptime = DateTime.UtcNow - Services.HeartbeatTracker.StartedUtc;
            var svcStatus = Services.BackgroundApPostingService.GetContinuousServiceStatus();
            string svcState = Convert.ToString(svcStatus?["state"] ?? "Stopped");
            int waiting = GetCachedHealthWaitingCount();
            return Content($"OK | serviceState={svcState} | waiting={waiting} | uptime={uptime.TotalMinutes:F1}m | timeUtc={DateTime.UtcNow:O}", "text/plain");
        }

        private static int GetCachedHealthWaitingCount()
        {
            lock (_healthCacheLock)
            {
                if ((DateTime.UtcNow - _healthWaitingCachedUtc).TotalSeconds < 60.0)
                    return _healthWaitingCachedCount;
            }
            int count = 0;
            try
            {
                string active = Services.CentralConfigProvider.GetActiveEnvironmentKey();
                var tc = Config.TenantRegistry.LoadAllTenants()?.FirstOrDefault(t => t != null && t.Enabled && string.Equals(t.Id, active, StringComparison.OrdinalIgnoreCase))
                      ?? Config.TenantRegistry.LoadTenants()?.FirstOrDefault(t => t != null && t.Enabled);
                if (tc != null && !string.IsNullOrWhiteSpace(tc.HanaConnection))
                {
                    using (var conn = Services.HanaConnectionFactory.CreateConnection(tc.HanaConnection))
                    {
                        conn.Open();
                        using (var cmd = conn.CreateCommand())
                        {
                            cmd.CommandText = "SELECT COUNT(*) FROM \"@TNX_BGPOST1\" WHERE \"U_DOCSTS\" IN ('CAPTURED','QUEUED','PROCESSING')";
                            object val = cmd.ExecuteScalar();
                            if (val != null && val != DBNull.Value)
                                count = Convert.ToInt32(val, System.Globalization.CultureInfo.InvariantCulture);
                        }
                    }
                }
            }
            catch { }
            lock (_healthCacheLock)
            {
                _healthWaitingCachedCount = count;
                _healthWaitingCachedUtc = DateTime.UtcNow;
                return _healthWaitingCachedCount;
            }
        }

        // GET: /Home/SchemaHealth (Safe read-only SQL Server schema & permission diagnostics; never returns passwords)
        [HttpGet]
        public ActionResult SchemaHealth()
        {
            string rawCs = System.Configuration.ConfigurationManager.ConnectionStrings["DBEntities"]?.ConnectionString ?? string.Empty;
            string server = string.Empty, database = string.Empty, user = string.Empty;
            try
            {
                var sb = new System.Data.SqlClient.SqlConnectionStringBuilder(rawCs);
                server = sb.DataSource ?? string.Empty;
                database = sb.InitialCatalog ?? string.Empty;
                user = sb.IntegratedSecurity ? "IntegratedSecurity" : (sb.UserID ?? string.Empty);
            }
            catch { }

            bool connected = false;
            bool isDbOwner = false;
            bool canCreateTable = false;
            bool canAlter = false;
            bool hangfireSchemaExists = false;
            var hangfireTables = new System.Collections.Generic.List<string>();
            string error = null;

            try
            {
                if (string.IsNullOrWhiteSpace(rawCs))
                {
                    error = "DBEntities connection string is not configured.";
                }
                else
                {
                    var probeSb = new System.Data.SqlClient.SqlConnectionStringBuilder(rawCs) { ConnectTimeout = 5 };
                    using (var conn = new System.Data.SqlClient.SqlConnection(probeSb.ConnectionString))
                    {
                        conn.Open();
                        connected = true;
                        using (var cmd = new System.Data.SqlClient.SqlCommand(
                            "SELECT ISNULL(IS_MEMBER('db_owner'), 0), " +
                            "ISNULL(HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'CREATE TABLE'), 0), " +
                            "ISNULL(HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'ALTER'), 0), " +
                            "CASE WHEN SCHEMA_ID('Hangfire') IS NOT NULL THEN 1 ELSE 0 END", conn))
                        {
                            cmd.CommandTimeout = 4;
                            using (var rdr = cmd.ExecuteReader())
                            {
                                if (rdr.Read())
                                {
                                    isDbOwner = Convert.ToInt32(rdr[0]) == 1;
                                    canCreateTable = Convert.ToInt32(rdr[1]) == 1;
                                    canAlter = Convert.ToInt32(rdr[2]) == 1;
                                    hangfireSchemaExists = Convert.ToInt32(rdr[3]) == 1;
                                }
                            }
                        }

                        using (var cmdTbl = new System.Data.SqlClient.SqlCommand(
                            "SELECT t.name FROM sys.tables t INNER JOIN sys.schemas s ON s.schema_id = t.schema_id WHERE s.name = N'Hangfire' ORDER BY t.name", conn))
                        {
                            cmdTbl.CommandTimeout = 4;
                            using (var rdrTbl = cmdTbl.ExecuteReader())
                            {
                                while (rdrTbl.Read())
                                    hangfireTables.Add(Convert.ToString(rdrTbl[0]));
                            }
                        }
                    }
                }
            }
            catch (System.Data.SqlClient.SqlException sqlEx)
            {
                error = $"SQL error {sqlEx.Number}: {Services.TenXLogger.Redact(sqlEx.Message)}";
            }
            catch (Exception ex)
            {
                error = Services.TenXLogger.Redact(ex.Message);
            }

            return Json(new
            {
                server,
                database,
                user,
                connected,
                isDbOwner,
                canCreateTable,
                canAlter,
                hangfireSchemaExists,
                hangfireTables,
                error
            }, JsonRequestBehavior.AllowGet);
        }

        // GET: /Home/SqlTest (Full 10-step SQL diagnostics across all configured databases; read-only, no passwords)
        [HttpGet]
        [AdminAccessGuard]
        public ActionResult SqlTest()
        {
            var report = Services.SqlDiagnosticsService.RunAllDatabasesSuiteAndLog(attemptAutoSchemaRepair: false);
            return Json(report, JsonRequestBehavior.AllowGet);
        }

        // GET: /Home/ConfigLoadCheck (Read-only per-environment and per-tenant source, status, store version, and mirror host/db summary; no passwords)
        [HttpGet]
        [AdminAccessGuard]
        public ActionResult ConfigLoadCheck()
        {
            var loadMeta = Services.CentralConfigProvider.GetLoadMetadataSnapshot();
            var tenants = Services.CentralConfigProvider.GetMergedTenantOverview();
            var envList = new System.Collections.Generic.List<object>();
            foreach (var key in new[] { "TEST", "LIVE" })
            {
                loadMeta.TryGetValue(key, out var m);
                envList.Add(new
                {
                    envKey = key,
                    source = m?.Source ?? "Unknown",
                    storeVersion = m?.Version ?? 0,
                    updatedAtUtc = m?.UpdatedAtUtc,
                    updatedBy = m?.UpdatedBy ?? string.Empty,
                    sourcesDisagree = m?.SourcesDisagree ?? false,
                    disagreeReason = m?.DisagreeReason ?? string.Empty,
                    mirrorSummary = new
                    {
                        host = m?.MirrorHost ?? string.Empty,
                        database = m?.MirrorDatabase ?? string.Empty,
                        version = m?.MirrorVersion ?? 0
                    },
                    fields = m?.Fields ?? new System.Collections.Generic.List<Services.FieldLoadInfo>()
                });
            }

            return Json(new
            {
                ok = true,
                storeReadFailed = Services.CentralConfigProvider.LastStoreReadFailed,
                storeReadError = Services.CentralConfigProvider.LastStoreReadError ?? string.Empty,
                environments = envList,
                tenants
            }, JsonRequestBehavior.AllowGet);
        }

        // GET: /Home/ConfigTestAll (Read-only independent connection checks + config source map; no secrets)
        [HttpGet]
        [AdminAccessGuard]
        public ActionResult ConfigTestAll()
        {
            var report = Services.ConfigConnectionTester.RunConfigTestAll("Endpoint");
            return Json(report, JsonRequestBehavior.AllowGet);
        }

        // GET: /Home/ApPipelineCheck (Read-only AP stages A to F audit; no secrets, no real SAP posts)
        [HttpGet]
        [AdminAccessGuard]
        public ActionResult ApPipelineCheck()
        {
            var report = Services.ConfigConnectionTester.RunApPipelineCheck();
            return Json(report, JsonRequestBehavior.AllowGet);
        }

        // GET: /Home/PostingProcessCheck (Read-only active-env posting diagnostics, schema columns, pending counts, first blocker)
        [HttpGet]
        [AdminAccessGuard]
        public ActionResult PostingProcessCheck()
        {
            var report = Services.ConfigConnectionTester.RunPostingProcessCheck();
            return Json(report, JsonRequestBehavior.AllowGet);
        }

        // GET: /Home/PostingDryRun (Read-only validation of up to 5 pending documents + SL Login/Logout; never POSTs)
        [HttpGet]
        [AdminAccessGuard]
        public ActionResult PostingDryRun()
        {
            var report = Services.ConfigConnectionTester.RunPostingDryRun(5);
            return Json(report, JsonRequestBehavior.AllowGet);
        }

        // GET: /Home/PostingLog?lines=200&level=all|error&tenant=TEST (Read-only tail of dedicated posting logs, redacted)
        [HttpGet]
        [AdminAccessGuard]
        public ActionResult PostingLog(int lines = 200, string level = "all", string tenant = null)
        {
            var result = Services.PostingLogger.ReadTail(lines, level, tenant);
            return Json(result, JsonRequestBehavior.AllowGet);
        }

        // GET: /Home/DashboardData?refresh=false (Read-only single data layer for dashboard & monitor)
        [HttpGet]
        [AdminAccessGuard]
        public ActionResult DashboardData(bool refresh = false)
        {
            var data = Services.PostingStatsService.GetDashboardData(refresh);
            return Json(data, JsonRequestBehavior.AllowGet);
        }

        // GET: /Home/DashboardReconcile (Compares cached dashboard metrics against direct DB SELECT)
        [HttpGet]
        [AdminAccessGuard]
        public ActionResult DashboardReconcile()
        {
            var report = Services.PostingStatsService.ReconcileDashboard();
            return Json(report, JsonRequestBehavior.AllowGet);
        }

        // GET: /Home/PostingHealth (Read-only queue, DocEntry/DocNum write-back, duplicate, and log checks)
        [HttpGet]
        [AdminAccessGuard]
        public ActionResult PostingHealth()
        {
            var health = Services.PostingStatsService.GetPostingHealth();
            return Json(health, JsonRequestBehavior.AllowGet);
        }

        // GET: /Home/WhoAmI (Deployment & environment identity, zero secrets)
        [HttpGet]
        [AdminAccessGuard]
        public ActionResult WhoAmI()
        {
            var asm = typeof(HomeController).Assembly;
            string buildUtc = "unknown";
            try
            {
                if (!string.IsNullOrEmpty(asm.Location) && System.IO.File.Exists(asm.Location))
                    buildUtc = System.IO.File.GetLastWriteTimeUtc(asm.Location).ToString("yyyy-MM-dd HH:mm:ssZ");
            }
            catch { }

            string dbCs = System.Configuration.ConfigurationManager.ConnectionStrings["DBEntities"]?.ConnectionString ?? string.Empty;
            string dbHost = System.Text.RegularExpressions.Regex.Match(dbCs, @"(?i)(?:Server|Data Source)\s*=\s*([^;]+)").Groups[1].Value;
            string dbName = System.Text.RegularExpressions.Regex.Match(dbCs, @"(?i)(?:Database|Initial Catalog)\s*=\s*([^;]+)").Groups[1].Value;
            var fi = Config.TenantRegistry.GetTenantsFileInfo();
            var cfg = Services.CentralConfigProvider.GetActiveConfig();
            bool postingEnabled = cfg?.ApProcessing?.PostingEnabled ?? false;
            bool postingDryRun = cfg?.ApProcessing?.PostingDryRun ?? false;
            bool isPaused = (!string.IsNullOrWhiteSpace(dbCs) && Services.SyncControlService.IsPaused(dbCs)) || Services.ServiceStateManager.IsStopped();

            return Json(new
            {
                MachineName = Environment.MachineName,
                SitePath = HostingEnvironment.MapPath("~/") ?? AppDomain.CurrentDomain.BaseDirectory,
                Is64BitProcess = Environment.Is64BitProcess,
                BuildUtc = buildUtc,
                DbEntitiesHost = dbHost,
                DbEntitiesDatabase = dbName,
                TenantsFilePath = fi.Path,
                TenantsFileTime = fi.LastWrite,
                TenantsFileHash = fi.Hash12,
                PostingEnabled = postingEnabled,
                PostingDryRun = postingDryRun,
                Paused = isPaused
            }, JsonRequestBehavior.AllowGet);
        }

        // GET: /Home/Heartbeat (Evaluates operational health: uptime > 15m, 2.5x threshold, paused flag check)
        [HttpGet]
        [AllowAnonymous]
        public ActionResult Heartbeat()
        {
            string connStr = System.Configuration.ConfigurationManager.ConnectionStrings["DBEntities"]?.ConnectionString;
            bool isPaused = !string.IsNullOrWhiteSpace(connStr) && Services.SyncControlService.IsPaused(connStr);
            int tenantCount = 0;
            try
            {
                var list = Config.TenantRegistry.LoadTenants();
                tenantCount = list != null ? list.Count : 0;
            }
            catch { }

            var ctx = new Services.HeartbeatContext
            {
                UtcNow = DateTime.UtcNow,
                StartedUtc = Services.HeartbeatTracker.StartedUtc,
                IsPaused = isPaused,
                TenantsLoaded = tenantCount,
                LastApCycleEndUtc = Services.HeartbeatTracker.LastApCycleEndUtc,
                LastApCycleResult = Services.HeartbeatTracker.LastApCycleResult,
                LastArCycleEndUtc = Services.HeartbeatTracker.LastArCycleEndUtc,
                LastArCycleResult = Services.HeartbeatTracker.LastArCycleResult,
                EffectiveApSchedule = Startup.GetEffectiveApSchedule(),
                EffectiveArSchedule = Startup.GetEffectiveArSchedule()
            };

            var result = Services.HeartbeatEvaluator.Evaluate(ctx);
            Response.StatusCode = result.StatusCode;
            return Json(result, JsonRequestBehavior.AllowGet);
        }

        // POST: /Home/StopService (Graceful Stop: operator stops all tenant syncs until Start is pressed)
        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult StopService()
        {
            if (!Request.IsLocal && (!User.Identity.IsAuthenticated))
            {
                return new HttpStatusCodeResult(403, "Access restricted to local administrators or authenticated users.");
            }

            string user = User.Identity?.Name;
            if (string.IsNullOrWhiteSpace(user))
            {
                user = Request.IsLocal ? "LocalAdmin" : (Request.UserHostAddress ?? "UnknownUser");
            }

            Services.ServiceStateManager.SetState("stopped", user, "Stopped from dashboard");
            try
            {
                RecurringJob.RemoveIfExists(Startup.RecurringJobId);
                RecurringJob.RemoveIfExists(Startup.ArRecurringJobId);
            }
            catch (Exception ex)
            {
                Services.TenXLogger.Warn("HomeController", "-", "-", "-", "RECURRING_JOB_REMOVE_FAIL", $"Failed removing recurring job: {ex.Message}");
            }

            string connStr = System.Configuration.ConfigurationManager.ConnectionStrings["DBEntities"]?.ConnectionString;
            if (!string.IsNullOrWhiteSpace(connStr))
            {
                Services.SyncControlService.SetState(connStr, pause: true, user: user, note: "Stopped from dashboard");
            }

            Services.TenXLogger.Warn("Hangfire", "-", "-", "-", "SERVICE_STOPPED_BY_OPERATOR", $"SERVICE_STOPPED_BY_OPERATOR user={user}");
            TempData["SuccessMessage"] = "Sync service has been STOPPED by operator. Running tenant batch will finish, then no new cycles will run.";
            return RedirectToAction("Index");
        }

        // GET: /Home/StopService (Reject GET - Security requirement)
        [HttpGet]
        public ActionResult StopService(string dummy = null)
        {
            return new HttpStatusCodeResult(405, "GET method not allowed on service control endpoints. Use POST.");
        }

        // POST: /Home/StartService (Resume sync service: registers recurring jobs and sets desiredState=running)
        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult StartService()
        {
            if (!Request.IsLocal && (!User.Identity.IsAuthenticated))
            {
                return new HttpStatusCodeResult(403, "Access restricted to local administrators or authenticated users.");
            }

            string user = User.Identity?.Name;
            if (string.IsNullOrWhiteSpace(user))
            {
                user = Request.IsLocal ? "LocalAdmin" : (Request.UserHostAddress ?? "UnknownUser");
            }

            Services.ServiceStateManager.SetState("running", user, "Started from dashboard");

            string connStr = System.Configuration.ConfigurationManager.ConnectionStrings["DBEntities"]?.ConnectionString;
            if (!string.IsNullOrWhiteSpace(connStr))
            {
                Services.SyncControlService.SetState(connStr, pause: false, user: user, note: "Started from dashboard");
            }

            try
            {
                RecurringJob.RemoveIfExists(Startup.LegacyApSyncJobId);
                RecurringJob.RemoveIfExists(Startup.ArRecurringJobId);
                string apSchedule = Startup.GetEffectiveApSchedule();
                RecurringJob.AddOrUpdate<Services.BackgroundApPostingService>(
                    Startup.RecurringJobId,
                    svc => svc.RunActiveEnvironmentCycle(),
                    apSchedule
                );
            }
            catch (Exception ex)
            {
                Services.TenXLogger.Warn("HomeController", "-", "-", "-", "RECURRING_JOB_ADD_FAIL", $"Failed registering recurring job: {ex.Message}");
            }

            Services.TenXLogger.Info("Hangfire", "-", "-", "-", "SERVICE_STARTED_BY_OPERATOR", $"SERVICE_STARTED_BY_OPERATOR user={user}");
            TempData["SuccessMessage"] = "Sync service has been STARTED by operator. Recurring jobs re-registered.";
            return RedirectToAction("Index");
        }

        // GET: /Home/StartService (Reject GET - Security requirement)
        [HttpGet]
        public ActionResult StartService(string dummy = null)
        {
            return new HttpStatusCodeResult(405, "GET method not allowed on service control endpoints. Use POST.");
        }

        // POST: /Home/ToggleTenantSyncState (Pauses or Resumes an individual tenant)
        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult ToggleTenantSyncState(string tenantId, bool pause)
        {
            if (!Request.IsLocal && (!User.Identity.IsAuthenticated))
            {
                return new HttpStatusCodeResult(403, "Access restricted to local administrators or authenticated users.");
            }

            string user = User.Identity?.Name;
            if (string.IsNullOrWhiteSpace(user))
            {
                user = Request.IsLocal ? "LocalAdmin" : (Request.UserHostAddress ?? "UnknownUser");
            }

            string connStr = System.Configuration.ConfigurationManager.ConnectionStrings["DBEntities"]?.ConnectionString;
            bool success = Services.SyncControlService.SetTenantState(connStr, tenantId, pause, user, pause ? "Paused per-tenant from dashboard" : "Resumed per-tenant from dashboard");

            if (success)
            {
                TempData["SuccessMessage"] = $"Tenant '{tenantId}' sync state set to {(pause ? "PAUSED" : "RUNNING")}.";
            }
            else
            {
                TempData["ErrorMessage"] = $"Failed to update sync state for tenant '{tenantId}'.";
            }

            return RedirectToAction("SyncControl");
        }

        // POST: /Home/ToggleSyncState (Pauses or Resumes AP Invoice sync with confirmation and anti-forgery token)
        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult ToggleSyncState(bool pause)
        {
            // Restrict remote access if not authenticated or not local
            if (!Request.IsLocal && (!User.Identity.IsAuthenticated))
            {
                return new HttpStatusCodeResult(403, "Access restricted to local administrators or authenticated users.");
            }

            string user = User.Identity?.Name;
            if (string.IsNullOrWhiteSpace(user))
            {
                user = Request.IsLocal ? "LocalAdmin" : (Request.UserHostAddress ?? "UnknownUser");
            }

            string connStr = System.Configuration.ConfigurationManager.ConnectionStrings["DBEntities"]?.ConnectionString;
            bool success = Services.SyncControlService.SetState(connStr, pause, user, pause ? "Paused from dashboard" : "Resumed from dashboard");

            if (success)
            {
                if (pause)
                {
                    RecurringJob.RemoveIfExists(Startup.RecurringJobId);
                    TempData["SuccessMessage"] = $"AP Invoice sync has been PAUSED for database '{Services.TenXLogger.DatabaseTag}'. Recurring job removed.";
                }
                else
                {
                    RecurringJob.RemoveIfExists(Startup.LegacyApSyncJobId);
                    RecurringJob.RemoveIfExists(Startup.ArRecurringJobId);
                    RecurringJob.AddOrUpdate<Services.BackgroundApPostingService>(
                        Startup.RecurringJobId,
                        svc => svc.RunActiveEnvironmentCycle(),
                        Startup.GetEffectiveApSchedule()
                    );

                    TempData["SuccessMessage"] = $"Background AP Posting has been RESUMED for database '{Services.TenXLogger.DatabaseTag}'.";
                }
            }
            else
            {
                TempData["ErrorMessage"] = "Failed to update sync control state in database.";
            }

            return RedirectToAction("SyncControl");
        }

        // POST: /Home/TriggerAPSyncNow (Allows instant manual execution of the AP Invoice sync Hangfire job)
        [HttpPost]
        [ValidateAntiForgeryToken]
        [AdminAccessGuard]
        public ActionResult TriggerAPSyncNow()
        {
            try
            {
                string connStr = System.Configuration.ConfigurationManager.ConnectionStrings["DBEntities"]?.ConnectionString;
                if (!string.IsNullOrWhiteSpace(connStr) && Services.SyncControlService.IsPaused(connStr))
                {
                    TempData["ErrorMessage"] = $"Cannot trigger AP Invoice sync: the sync is currently PAUSED for database '{Services.TenXLogger.DatabaseTag}'. Resume it first.";
                    return RedirectToAction("Index");
                }

                // Triggers the AP Invoice incoming sync recurring job on-demand
                RecurringJob.TriggerJob(Startup.RecurringJobId);
                TempData["SuccessMessage"] = $"Hangfire job '{Startup.RecurringJobId}' triggered immediately! The AP Invoice log will update shortly.";
            }
            catch (Exception ex)
            {
                TempData["ErrorMessage"] = "Error triggering AP Invoice sync job: " + ex.Message;
            }

            return RedirectToAction("Index");
        }

        // POST: /Home/ClearAPSyncLogs (Clears AP Invoice sync log file)
        [HttpPost]
        [ValidateAntiForgeryToken]
        [AdminAccessGuard]
        public ActionResult ClearAPSyncLogs()
        {
            try
            {
                string appDataPath = HostingEnvironment.MapPath("~/App_Data") 
                    ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "App_Data");
                string logFilePath = Path.Combine(appDataPath, "APInvoiceSyncLogs.txt");

                if (FileExists(logFilePath))
                {
                    System.IO.File.WriteAllText(logFilePath, string.Empty);
                }

                TempData["SuccessMessage"] = "AP Invoice sync log file cleared successfully.";
            }
            catch (Exception ex)
            {
                TempData["ErrorMessage"] = "Error clearing AP sync log file: " + ex.Message;
            }

            return RedirectToAction("Index");
        }

        // GET: /Home/TenantCheck (Lightweight diagnostic endpoint to test tenant connectivity and configuration)
        [HttpGet]
        [AdminAccessGuard]
        public ActionResult TenantCheck(string tenant = null, Func<Config.TenantsSection> sectionProvider = null)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("================================================================================");
            sb.AppendLine("           SAP HANA MULTI-TENANT DIAGNOSTIC & CONNECTIVITY CHECK                ");
            sb.AppendLine("================================================================================");
            sb.AppendLine($"Timestamp (UTC) : {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC");
            sb.AppendLine($"Process Bitness : {(Environment.Is64BitProcess ? "64-bit" : "32-bit")}");
            sb.AppendLine($"AppPool Identity: {System.Security.Principal.WindowsIdentity.GetCurrent()?.Name ?? Environment.UserName}");
            sb.AppendLine($"Machine Name    : {Environment.MachineName}");
            sb.AppendLine();

            var drivers64 = Services.HanaConnectionFactory.GetInstalledOdbcDrivers(true);
            var drivers32 = Services.HanaConnectionFactory.GetInstalledOdbcDrivers(false);
            sb.AppendLine("Installed ODBC Drivers (64-bit): " + (drivers64.Count > 0 ? string.Join(", ", drivers64) : "None found"));
            sb.AppendLine("Installed ODBC Drivers (32-bit): " + (drivers32.Count > 0 ? string.Join(", ", drivers32) : "None found"));
            sb.AppendLine();

            var allTenants = Config.TenantRegistry.LoadAllTenants(sectionProvider: sectionProvider);
            var targets = allTenants.AsEnumerable();
            if (!string.IsNullOrWhiteSpace(tenant))
            {
                targets = targets.Where(t => string.Equals(t.Id, tenant.Trim(), StringComparison.OrdinalIgnoreCase));
            }

            var targetList = targets.ToList();
            if (targetList.Count == 0)
            {
                sb.AppendLine($"[WARN] No tenant found matching filter: '{(tenant ?? "ALL")}'");
                return Content(sb.ToString(), "text/plain");
            }

            foreach (var t in targetList)
            {
                sb.AppendLine("--------------------------------------------------------------------------------");
                sb.AppendLine($"TENANT ID: {t.Id} (Enabled: {t.Enabled}, CompanyDb: {t.CompanyDb})");
                sb.AppendLine($"HANA Source: {t.HanaConnectionSource}");
                sb.AppendLine($"Connection : {Services.HanaConnectionFactory.Mask(t.HanaConnection)}");

                if (!t.Enabled)
                {
                    sb.AppendLine("STATUS: [SKIPPED] Tenant is disabled in tenants.config.");
                    sb.AppendLine();
                    continue;
                }

                // Check configuration validity
                if (!t.IsReady)
                {
                    sb.AppendLine($"CONFIG CHECK: [FAIL] notReadyReason = {t.NotReadyReason}");
                    string parsedSchema = Services.HanaConnectionFactory.ParseSchema(t.HanaConnection);
                    if (!string.Equals(parsedSchema, t.CompanyDb, StringComparison.OrdinalIgnoreCase))
                    {
                        sb.AppendLine($"  -> SCHEMA MISMATCH: Connection string CS='{parsedSchema}' != companyDb='{t.CompanyDb}'. They MUST match!");
                    }
                }
                else
                {
                    sb.AppendLine("CONFIG CHECK: [PASS] Configuration is valid.");
                }

                // TCP connectivity test
                Services.HanaConnectionFactory.ParseServerHost(t.HanaConnection, out string host, out int port);
                string tcpResult = Services.HanaConnectionFactory.TestTcpConnection(host, port, 2000);
                sb.AppendLine($"TCP SOCKET  : Host '{host}:{port}' -> {tcpResult}");

                // Driver check
                bool isOdbc = Services.HanaConnectionFactory.IsOdbc(t.HanaConnection);
                if (isOdbc)
                {
                    string cfgDriver = Services.HanaConnectionFactory.ParseDriverName(t.HanaConnection);
                    var installed = Services.HanaConnectionFactory.GetInstalledOdbcDrivers(Environment.Is64BitProcess);
                    string effDriver = Services.HanaConnectionFactory.ResolveEffectiveDriver(cfgDriver, Environment.Is64BitProcess, installed);
                    bool match = installed.Any(d => string.Equals(d, effDriver, StringComparison.OrdinalIgnoreCase));
                    sb.AppendLine($"ODBC DRIVER : Configured='{cfgDriver}', Effective='{effDriver}' (Installed in {(Environment.Is64BitProcess ? "64" : "32")}-bit: {match})");
                    if (!match)
                    {
                        sb.AppendLine($"  -> DRIVER ERROR: Neither '{cfgDriver}' nor '{effDriver}' is registered in {(Environment.Is64BitProcess ? "64-bit" : "32-bit")} ODBC Drivers registry!");
                        if (Environment.Is64BitProcess)
                        {
                            sb.AppendLine("  -> RESOLUTION: Enable 32-bit applications on the IIS Application Pool, or install 64-bit SAP HANA Client (HDBODBC).");
                        }
                    }
                }

                // HANA Open test
                try
                {
                    using (var conn = Services.HanaConnectionFactory.CreateConnection(t.HanaConnection))
                    {
                        conn.Open();
                        string actualSchema = null;
                        using (var cmd = conn.CreateCommand())
                        {
                            cmd.CommandText = "SELECT CURRENT_SCHEMA FROM DUMMY";
                            actualSchema = cmd.ExecuteScalar()?.ToString()?.Trim();
                        }
                        sb.AppendLine($"HANA CONNECT: [PASS] Connected successfully! CURRENT_SCHEMA = '{actualSchema}'");
                        if (!string.Equals(actualSchema, t.CompanyDb, StringComparison.OrdinalIgnoreCase))
                        {
                            sb.AppendLine($"  -> WARNING: Connected CURRENT_SCHEMA ('{actualSchema}') != configured companyDb ('{t.CompanyDb}')!");
                        }
                    }
                }
                catch (Exception ex)
                {
                    sb.AppendLine($"HANA CONNECT: [FAIL] {ex.GetType().FullName}: {ex.Message}");
                    if (ex is System.Data.Odbc.OdbcException odbcEx && odbcEx.Errors != null)
                    {
                        foreach (System.Data.Odbc.OdbcError err in odbcEx.Errors)
                        {
                            sb.AppendLine($"  -> ODBC Error: SQLSTATE={err.SQLState}, NativeError={err.NativeError}, Message={err.Message}");
                        }
                    }
                    if (ex.InnerException != null)
                    {
                        sb.AppendLine($"  -> Inner: {ex.InnerException.GetType().FullName}: {ex.InnerException.Message}");
                    }
                }

                sb.AppendLine();
            }

            sb.AppendLine("================================================================================");
            sb.AppendLine("END OF DIAGNOSTIC REPORT");
            sb.AppendLine("================================================================================");

            return Content(sb.ToString(), "text/plain");
        }

        private bool FileExists(string path)
        {
            return System.IO.File.Exists(path);
        }

        private string ReadFileWithRetry(string path)
        {
            return Services.TenXLogger.ReadLogFileTail(path, 2 * 1024 * 1024);
        }
    }
}