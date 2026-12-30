using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Web.Mvc;
using Hangfire;
using HangfireTemplate.Filters;
using HangfireTemplate.Models;
using HangfireTemplate.Services;
using Newtonsoft.Json;

namespace HangfireTemplate.Controllers
{
    [AdminAccessGuard]
    public class ConfigController : Controller
    {
        [HttpGet]
        public ActionResult Index()
        {
            return View();
        }

        [HttpGet]
        public ActionResult Databases()
        {
            try
            {
                var cfg = CentralConfigProvider.GetDatabaseConfigs();
                return Json(new
                {
                    ok = true,
                    activeEnvironment = cfg.ActiveEnvironment,
                    test = cfg.Test,
                    live = cfg.Live,
                    testHistory = CentralConfigProvider.GetDatabaseHistory("TEST", 30),
                    liveHistory = CentralConfigProvider.GetDatabaseHistory("LIVE", 30)
                }, JsonRequestBehavior.AllowGet);
            }
            catch (Exception ex)
            {
                Response.StatusCode = 500;
                return Json(new { ok = false, message = TenXLogger.Redact(ex.Message) }, JsonRequestBehavior.AllowGet);
            }
        }

        [HttpGet]
        public ActionResult Database(string envKey)
        {
            try
            {
                var dto = CentralConfigProvider.GetDatabaseConfig(envKey);
                return Json(new { ok = true, data = dto }, JsonRequestBehavior.AllowGet);
            }
            catch (ArgumentException ex)
            {
                Response.StatusCode = 400;
                return Json(new { ok = false, message = ex.Message }, JsonRequestBehavior.AllowGet);
            }
            catch (Exception ex)
            {
                Response.StatusCode = 500;
                return Json(new { ok = false, message = TenXLogger.Redact(ex.Message) }, JsonRequestBehavior.AllowGet);
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult SaveEnvironment(string envKey, string payloadJson, string reason = "")
        {
            try
            {
                var incoming = JsonConvert.DeserializeObject<EnvironmentConfigDto>(payloadJson ?? string.Empty);
                if (incoming != null && !string.IsNullOrWhiteSpace(payloadJson))
                {
                    var jo = Newtonsoft.Json.Linq.JObject.Parse(payloadJson);
                    var apObj = jo["ApProcessing"] as Newtonsoft.Json.Linq.JObject;
                    var existingState = CentralConfigProvider.GetMaskedStateForUi();
                    string normKey = CentralConfigProvider.NormalizeEnvKey(envKey);
                    var existingEnv = normKey == "LIVE" ? existingState?.Live : existingState?.Test;
                    if (existingEnv?.ApProcessing != null && incoming.ApProcessing != null)
                    {
                        if (apObj == null || apObj["PostingDryRun"] == null)
                            incoming.ApProcessing.PostingDryRun = existingEnv.ApProcessing.PostingDryRun;
                        if (apObj == null || apObj["PreWarmSessions"] == null)
                            incoming.ApProcessing.PreWarmSessions = existingEnv.ApProcessing.PreWarmSessions;
                        if (apObj == null || apObj["PostPreferNoContent"] == null)
                            incoming.ApProcessing.PostPreferNoContent = existingEnv.ApProcessing.PostPreferNoContent;
                        if (apObj == null || apObj["NotifyPerDocument"] == null)
                            incoming.ApProcessing.NotifyPerDocument = existingEnv.ApProcessing.NotifyPerDocument;
                    }
                }
                var res = CentralConfigProvider.SaveEnvironmentConfig(envKey, incoming, CurrentActor(), reason);
                if (!res.Ok) Response.StatusCode = 400;
                return Json(new { ok = res.Ok, message = res.Message, issues = res.Issues, updated = res.Updated });
            }
            catch (ArgumentException ex)
            {
                Response.StatusCode = 400;
                return Json(new { ok = false, message = ex.Message });
            }
            catch (Exception ex)
            {
                Response.StatusCode = 500;
                return Json(new { ok = false, message = TenXLogger.Redact(ex.Message) });
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult SaveDatabase(string envKey, string payloadJson, string reason = "")
        {
            try
            {
                var db = JsonConvert.DeserializeObject<DatabaseConnectionSettings>(payloadJson ?? string.Empty);
                var res = CentralConfigProvider.SaveDatabaseConfig(envKey, db, CurrentActor(), reason);
                if (!res.Ok)
                {
                    Response.StatusCode = 400;
                }
                return Json(new { ok = res.Ok, message = res.Message, issues = res.Issues, updated = res.Updated });
            }
            catch (ArgumentException ex)
            {
                Response.StatusCode = 400;
                return Json(new { ok = false, message = ex.Message });
            }
            catch (Exception ex)
            {
                Response.StatusCode = 500;
                return Json(new { ok = false, message = TenXLogger.Redact(ex.Message) });
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult EnableDatabase(string envKey, string reason = "")
        {
            try
            {
                var res = CentralConfigProvider.SetDatabaseEnabled(envKey, true, CurrentActor(), reason);
                return Json(new { ok = res.Ok, message = res.Message, updated = res.Updated });
            }
            catch (ArgumentException ex)
            {
                Response.StatusCode = 400;
                return Json(new { ok = false, message = ex.Message });
            }
            catch (Exception ex)
            {
                Response.StatusCode = 500;
                return Json(new { ok = false, message = TenXLogger.Redact(ex.Message) });
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult DisableDatabase(string envKey, string reason = "")
        {
            try
            {
                var res = CentralConfigProvider.SetDatabaseEnabled(envKey, false, CurrentActor(), reason);
                return Json(new { ok = res.Ok, message = res.Message, updated = res.Updated });
            }
            catch (ArgumentException ex)
            {
                Response.StatusCode = 400;
                return Json(new { ok = false, message = ex.Message });
            }
            catch (Exception ex)
            {
                Response.StatusCode = 500;
                return Json(new { ok = false, message = TenXLogger.Redact(ex.Message) });
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult TestDatabaseConnection(string envKey, string payloadJson = null)
        {
            try
            {
                string key = CentralConfigProvider.NormalizeEnvKey(envKey);
                EnvironmentConfigDto formDto = null;
                if (!string.IsNullOrWhiteSpace(payloadJson))
                {
                    formDto = JsonConvert.DeserializeObject<EnvironmentConfigDto>(payloadJson);
                }
                var storedDto = ApplyTenantOverridesForTest(key, CentralConfigProvider.GetUnmaskedEnvForInternalUse(key));
                var report = ConfigConnectionTester.RunEightStepTest(key, formDto, storedDto, CurrentActor());
                return Json(new
                {
                    ok = report.Ok,
                    envKey = report.EnvKey,
                    message = report.Summary,
                    durationMs = report.TotalDurationMs,
                    steps = report.Steps,
                    updated = CentralConfigProvider.GetDatabaseConfig(key)
                });
            }
            catch (ArgumentException ex)
            {
                Response.StatusCode = 400;
                return Json(new { ok = false, message = ex.Message });
            }
            catch (Exception ex)
            {
                Response.StatusCode = 500;
                return Json(new { ok = false, message = TenXLogger.Redact(ex.Message) });
            }
        }

        private static EnvironmentConfigDto ApplyTenantOverridesForTest(string envKey, EnvironmentConfigDto storedDto)
        {
            if (storedDto?.Database == null) return storedDto;
            try
            {
                var tc = Config.TenantRegistry.LoadAllTenants()?.FirstOrDefault(t => string.Equals(t.Id, envKey, StringComparison.OrdinalIgnoreCase));
                if (tc != null)
                {
                    if (!string.IsNullOrWhiteSpace(tc.HanaConnection))
                        storedDto.Database.HanaConnectionString = tc.HanaConnection;
                    if (!string.IsNullOrWhiteSpace(tc.ServiceLayerUrl))
                        storedDto.Database.ServiceLayerUrl = tc.ServiceLayerUrl;
                    if (!string.IsNullOrWhiteSpace(tc.CompanyDb))
                        storedDto.Database.ServiceLayerCompanyDb = tc.CompanyDb;
                    if (!string.IsNullOrWhiteSpace(tc.SapUser))
                        storedDto.Database.ServiceLayerUser = tc.SapUser;
                    if (!string.IsNullOrWhiteSpace(tc.SapPassword))
                        storedDto.Database.SapPasswordEncrypted = CentralConfigProvider.EncryptSecret(tc.SapPassword);
                }
            }
            catch { }
            return storedDto;
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult TestHanaConnection(string envKey, string payloadJson = null)
        {
            return RunSingleConnectionTest(envKey, payloadJson, isHana: true);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult TestSqlConnection(string envKey, string payloadJson = null)
        {
            return RunSingleConnectionTest(envKey, payloadJson, isHana: false);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult TestServiceLayerConnection(string envKey, string payloadJson = null)
        {
            try
            {
                string key = CentralConfigProvider.NormalizeEnvKey(envKey);
                EnvironmentConfigDto formDto = null;
                if (!string.IsNullOrWhiteSpace(payloadJson))
                    formDto = JsonConvert.DeserializeObject<EnvironmentConfigDto>(payloadJson);
                var storedDto = ApplyTenantOverridesForTest(key, CentralConfigProvider.GetUnmaskedEnvForInternalUse(key));
                var report = ConfigConnectionTester.RunServiceLayerTest(key, formDto, storedDto, CurrentActor());
                return Json(new
                {
                    ok = report.Ok,
                    envKey = report.EnvKey,
                    message = report.Summary,
                    durationMs = report.TotalDurationMs,
                    steps = report.Steps,
                    updated = CentralConfigProvider.GetDatabaseConfig(key)
                });
            }
            catch (ArgumentException ex)
            {
                Response.StatusCode = 400;
                return Json(new { ok = false, message = ex.Message });
            }
            catch (Exception ex)
            {
                Response.StatusCode = 500;
                return Json(new { ok = false, message = TenXLogger.Redact(ex.Message) });
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult ClearSavedTenantValues(string envKey)
        {
            try
            {
                var res = CentralConfigProvider.ClearSavedTenantValues(envKey, CurrentActor());
                if (!res.Ok)
                {
                    Response.StatusCode = 400;
                    return Json(new { ok = false, message = res.Message });
                }
                return Json(new { ok = true, message = res.Message, updated = res.Updated });
            }
            catch (ArgumentException ex)
            {
                Response.StatusCode = 400;
                return Json(new { ok = false, message = ex.Message });
            }
            catch (Exception ex)
            {
                Response.StatusCode = 500;
                return Json(new { ok = false, message = TenXLogger.Redact(ex.Message) });
            }
        }

        private ActionResult RunSingleConnectionTest(string envKey, string payloadJson, bool isHana)
        {
            try
            {
                string key = CentralConfigProvider.NormalizeEnvKey(envKey);
                EnvironmentConfigDto formDto = null;
                if (!string.IsNullOrWhiteSpace(payloadJson))
                    formDto = JsonConvert.DeserializeObject<EnvironmentConfigDto>(payloadJson);
                var storedDto = ApplyTenantOverridesForTest(key, CentralConfigProvider.GetUnmaskedEnvForInternalUse(key));
                var report = isHana
                    ? ConfigConnectionTester.RunHanaTest(key, formDto, storedDto, CurrentActor())
                    : ConfigConnectionTester.RunSqlTest(key, formDto, storedDto, CurrentActor());
                return Json(new
                {
                    ok = report.Ok,
                    envKey = report.EnvKey,
                    message = report.Summary,
                    durationMs = report.TotalDurationMs,
                    steps = report.Steps,
                    updated = CentralConfigProvider.GetDatabaseConfig(key)
                });
            }
            catch (ArgumentException ex)
            {
                Response.StatusCode = 400;
                return Json(new { ok = false, message = ex.Message });
            }
            catch (Exception ex)
            {
                Response.StatusCode = 500;
                return Json(new { ok = false, message = TenXLogger.Redact(ex.Message) });
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult UseDbEntitiesForEnv(string envKey)
        {
            try
            {
                var res = CentralConfigProvider.UseWebConfigDbEntitiesForEnvironment(envKey, CurrentActor());
                if (!res.Ok)
                {
                    Response.StatusCode = 400;
                    return Json(new { ok = false, message = res.Message });
                }
                return Json(new { ok = true, message = res.Message, updated = res.Updated });
            }
            catch (ArgumentException ex)
            {
                Response.StatusCode = 400;
                return Json(new { ok = false, message = ex.Message });
            }
            catch (Exception ex)
            {
                Response.StatusCode = 500;
                return Json(new { ok = false, message = TenXLogger.Redact(ex.Message) });
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult TestAllConnections()
        {
            try
            {
                var results = ConfigConnectionTester.RunAllConnectionsCheck(CurrentActor());
                return Json(new { ok = true, results });
            }
            catch (Exception ex)
            {
                Response.StatusCode = 500;
                return Json(new { ok = false, message = TenXLogger.Redact(ex.Message) });
            }
        }

        [HttpGet]
        public ActionResult DatabaseStatus()
        {
            try
            {
                var cfg = CentralConfigProvider.GetDatabaseConfigs();
                return Json(new
                {
                    ok = true,
                    activeEnvironment = cfg.ActiveEnvironment,
                    test = new
                    {
                        enabled = cfg.Test.Database.Enabled,
                        server = cfg.Test.Database.SqlServerHost,
                        database = cfg.Test.Database.SqlServerDatabase,
                        lastSuccessUtc = cfg.Test.Database.LastSuccessUtc,
                        lastFailureUtc = cfg.Test.Database.LastFailureUtc,
                        lastTestResult = cfg.Test.Database.LastTestResult,
                        configVersion = cfg.Test.ConfigVersion,
                        appliedVersion = cfg.Test.AppliedVersion,
                        restartRequired = cfg.Test.RestartRequired
                    },
                    live = new
                    {
                        enabled = cfg.Live.Database.Enabled,
                        server = cfg.Live.Database.SqlServerHost,
                        database = cfg.Live.Database.SqlServerDatabase,
                        lastSuccessUtc = cfg.Live.Database.LastSuccessUtc,
                        lastFailureUtc = cfg.Live.Database.LastFailureUtc,
                        lastTestResult = cfg.Live.Database.LastTestResult,
                        configVersion = cfg.Live.ConfigVersion,
                        appliedVersion = cfg.Live.AppliedVersion,
                        restartRequired = cfg.Live.RestartRequired
                    }
                }, JsonRequestBehavior.AllowGet);
            }
            catch (Exception ex)
            {
                Response.StatusCode = 500;
                return Json(new { ok = false, message = TenXLogger.Redact(ex.Message) }, JsonRequestBehavior.AllowGet);
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult ReloadTenants()
        {
            try
            {
                System.Configuration.ConfigurationManager.RefreshSection("tenants");
                Config.TenantRegistry.ResetForTesting();
                var loaded = Config.TenantRegistry.LoadAllTenants();
                BackgroundApPostingService.InvalidateCachedConfigs();
                var overview = CentralConfigProvider.GetMergedTenantOverview();
                return Json(new
                {
                    ok = true,
                    count = loaded?.Count ?? 0,
                    message = $"Reloaded {loaded?.Count ?? 0} tenant(s) from tenants.config.",
                    tenants = overview
                });
            }
            catch (Exception ex)
            {
                Response.StatusCode = 500;
                return Json(new { ok = false, message = TenXLogger.Redact(ex.Message) });
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult SwitchEnvironment(string envKey, string reason = "")
        {
            try
            {
                string key = CentralConfigProvider.NormalizeEnvKey(envKey);
                var target = CentralConfigProvider.GetDatabaseConfig(key);
                if (!target.Database.Enabled)
                {
                    Response.StatusCode = 400;
                    return Json(new { ok = false, message = $"Cannot activate '{key}': {key} DB is currently disabled. Enable it first." });
                }

                var res = CentralConfigProvider.SwitchActiveEnvironment(key, CurrentActor(), reason);
                return Json(new { ok = res.Ok, message = res.Message, activeEnvironment = res.State?.ActiveEnvironment });
            }
            catch (ArgumentException ex)
            {
                Response.StatusCode = 400;
                return Json(new { ok = false, message = ex.Message });
            }
            catch (Exception ex)
            {
                Response.StatusCode = 500;
                return Json(new { ok = false, message = TenXLogger.Redact(ex.Message) });
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult RetryHangfireJob(string jobId)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(jobId))
                {
                    Response.StatusCode = 400;
                    return Json(new { ok = false, message = "Job ID is required." });
                }
                bool ok = BackgroundJob.Requeue(jobId.Trim());
                return Json(new { ok, message = ok ? $"Job #{jobId} re-queued." : $"Could not re-queue Job #{jobId}." });
            }
            catch (Exception ex)
            {
                Response.StatusCode = 500;
                return Json(new { ok = false, message = TenXLogger.Redact(ex.Message) });
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult DeleteHangfireJob(string jobId)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(jobId))
                {
                    Response.StatusCode = 400;
                    return Json(new { ok = false, message = "Job ID is required." });
                }
                bool ok = BackgroundJob.Delete(jobId.Trim());
                return Json(new { ok, message = ok ? $"Job #{jobId} deleted." : $"Could not delete Job #{jobId}." });
            }
            catch (Exception ex)
            {
                Response.StatusCode = 500;
                return Json(new { ok = false, message = TenXLogger.Redact(ex.Message) });
            }
        }

        /// <summary>
        /// Kept for Home dashboard runtime status cards.
        /// </summary>
        [HttpGet]
        public ActionResult State()
        {
            try
            {
                var state = CentralConfigProvider.GetMaskedStateForUi();
                if (state?.Test?.Database != null)
                    state.Test.Database.LastTestResult = CentralConfigProvider.GetSessionLastTestResult("TEST");
                if (state?.Live?.Database != null)
                    state.Live.Database.LastTestResult = CentralConfigProvider.GetSessionLastTestResult("LIVE");
                var testUnmasked = CentralConfigProvider.GetUnmaskedEnvForInternalUse("TEST");
                var liveUnmasked = CentralConfigProvider.GetUnmaskedEnvForInternalUse("LIVE");
                var testDiags = CentralConfigProvider.GetEnvironmentDiagnostics(testUnmasked, out string testSchema, out bool testMismatch);
                var liveDiags = CentralConfigProvider.GetEnvironmentDiagnostics(liveUnmasked, out string liveSchema, out bool liveMismatch);
                var runtime = BuildHangfireRuntimeSnapshot();
                return Json(new
                {
                    ok = true,
                    state,
                    runtime,
                    storeReadFailed = CentralConfigProvider.LastStoreReadFailed,
                    storeReadError = CentralConfigProvider.LastStoreReadError ?? string.Empty,
                    webConfigOk = Startup.LastWebConfigCheckOk,
                    webConfigMessage = Startup.LastWebConfigCheckMessage ?? string.Empty,
                    runtimeCheckOk = Startup.LastRuntimeCheckOk,
                    runtimeCheckMessage = Startup.LastRuntimeCheckMessage ?? string.Empty,
                    is64BitProcess = Environment.Is64BitProcess,
                    loadMeta = CentralConfigProvider.GetLoadMetadataSnapshot(),
                    tenants = CentralConfigProvider.GetMergedTenantOverview(),
                    tenantOverrides = new
                    {
                        TEST = BuildTenantOverrideUi("TEST", testUnmasked),
                        LIVE = BuildTenantOverrideUi("LIVE", liveUnmasked)
                    },
                    diagnostics = new
                    {
                        TEST = new { messages = testDiags, schemaFromConn = testSchema, hasSchemaMismatch = testMismatch },
                        LIVE = new { messages = liveDiags, schemaFromConn = liveSchema, hasSchemaMismatch = liveMismatch }
                    }
                }, JsonRequestBehavior.AllowGet);
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, storeReadFailed = true, storeReadError = TenXLogger.Redact(ex.Message), message = TenXLogger.Redact(ex.Message) }, JsonRequestBehavior.AllowGet);
            }
        }

        private static object BuildTenantOverrideUi(string envKey, EnvironmentConfigDto storedUnmasked)
        {
            Config.TenantContext tc = null;
            try
            {
                tc = Config.TenantRegistry.LoadAllTenants()?.FirstOrDefault(t => t != null && string.Equals(t.Id, envKey, StringComparison.OrdinalIgnoreCase));
            }
            catch { }

            bool hasTenantEntry = tc != null && tc.Enabled;
            bool storedSapDecryptFailed = false;
            bool tenantSuppliesPassword = hasTenantEntry && !string.IsNullOrWhiteSpace(tc.SapPassword);
            if (!tenantSuppliesPassword && !string.IsNullOrWhiteSpace(storedUnmasked?.Database?.SapPasswordEncrypted))
            {
                CentralConfigProvider.TryDecryptSecret(storedUnmasked.Database.SapPasswordEncrypted, out _, out storedSapDecryptFailed);
            }

            bool savedDiffers = false;
            if (hasTenantEntry && storedUnmasked?.Database != null)
            {
                var db = storedUnmasked.Database;
                savedDiffers = (!string.IsNullOrWhiteSpace(db.HanaConnectionString) && !string.Equals(db.HanaConnectionString.Trim(), (tc.HanaConnection ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrWhiteSpace(db.ServiceLayerUrl) && !string.Equals(db.ServiceLayerUrl.Trim(), (tc.ServiceLayerUrl ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrWhiteSpace(db.ServiceLayerCompanyDb) && !string.Equals(db.ServiceLayerCompanyDb.Trim(), (tc.CompanyDb ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrWhiteSpace(db.ServiceLayerUser) && !string.Equals(db.ServiceLayerUser.Trim(), (tc.SapUser ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase));
            }

            bool hasSlPasswordOverride = false;
            if (!string.IsNullOrWhiteSpace(storedUnmasked?.Database?.SapPasswordEncrypted))
            {
                hasSlPasswordOverride = CentralConfigProvider.TryDecryptSecret(storedUnmasked.Database.SapPasswordEncrypted, out string decPwd, out bool decFail)
                    && !decFail && !string.IsNullOrWhiteSpace(decPwd);
            }

            return new
            {
                hasTenantEntry,
                hanaConnectionMasked = hasTenantEntry ? CentralConfigProvider.MaskHanaConnectionString(tc.HanaConnection ?? string.Empty) : string.Empty,
                serviceLayerUrl = hasTenantEntry ? (tc.ServiceLayerUrl ?? string.Empty) : string.Empty,
                companyDb = hasTenantEntry ? (tc.CompanyDb ?? string.Empty) : string.Empty,
                sapUser = hasTenantEntry ? (tc.SapUser ?? string.Empty) : string.Empty,
                hasTenantSapPassword = hasTenantEntry && !string.IsNullOrWhiteSpace(tc.SapPassword),
                hasSlPasswordOverride,
                savedDiffersFromTenant = savedDiffers,
                storedSapDecryptFailed
            };
        }

        private string CurrentActor()
        {
            return User?.Identity != null && User.Identity.IsAuthenticated ? User.Identity.Name : "WebOperator";
        }

        private static object BuildHangfireRuntimeSnapshot()
        {
            try
            {
                var monitor = JobStorage.Current?.GetMonitoringApi();
                if (monitor == null)
                {
                    return new
                    {
                        available = false,
                        serverStatus = "Not initialized",
                        activeServerCount = 0,
                        actualWorkerSlots = 0,
                        queues = new object[0],
                        stats = new { enqueued = 0L, processing = 0L, succeeded = 0L, failed = 0L, scheduled = 0L }
                    };
                }

                var servers = monitor.Servers() ?? new List<Hangfire.Storage.Monitoring.ServerDto>();
                var stats = monitor.GetStatistics();
                var queues = monitor.Queues() ?? new List<Hangfire.Storage.Monitoring.QueueWithTopEnqueuedJobsDto>();
                long failedLast24h = 0;
                var failedList = new List<object>();
                var runningList = new List<object>();
                var pendingList = new List<object>();
                try
                {
                    DateTime cutoff = DateTime.UtcNow.AddHours(-24);
                    var failedJobs = monitor.FailedJobs(0, 200);
                    if (failedJobs != null)
                    {
                        foreach (var fj in failedJobs)
                        {
                            bool is24 = fj.Value != null && fj.Value.FailedAt.HasValue && fj.Value.FailedAt.Value >= cutoff;
                            if (is24) failedLast24h++;
                            failedList.Add(new
                            {
                                id = fj.Key,
                                jobName = fj.Value?.Job != null ? $"{fj.Value.Job.Type?.Name}.{fj.Value.Job.Method?.Name}" : "-",
                                reason = fj.Value?.Reason ?? fj.Value?.ExceptionMessage ?? "-",
                                failedAtUtc = fj.Value?.FailedAt?.ToString("O", CultureInfo.InvariantCulture) ?? "",
                                isLast24h = is24
                            });
                        }
                    }
                    var procJobs = monitor.ProcessingJobs(0, 100);
                    if (procJobs != null)
                    {
                        foreach (var pj in procJobs)
                        {
                            runningList.Add(new
                            {
                                id = pj.Key,
                                jobName = pj.Value?.Job != null ? $"{pj.Value.Job.Type?.Name}.{pj.Value.Job.Method?.Name}" : "-",
                                serverId = pj.Value?.ServerId ?? "-",
                                startedAtUtc = pj.Value?.StartedAt?.ToString("O", CultureInfo.InvariantCulture) ?? ""
                            });
                        }
                    }
                    foreach (var q in queues)
                    {
                        var enq = monitor.EnqueuedJobs(q.Name, 0, 50);
                        if (enq != null)
                        {
                            foreach (var ej in enq)
                            {
                                pendingList.Add(new
                                {
                                    id = ej.Key,
                                    queue = q.Name,
                                    jobName = ej.Value?.Job != null ? $"{ej.Value.Job.Type?.Name}.{ej.Value.Job.Method?.Name}" : "-",
                                    enqueuedAtUtc = ej.Value?.EnqueuedAt?.ToString("O", CultureInfo.InvariantCulture) ?? ""
                                });
                            }
                        }
                    }
                }
                catch { }

                return new
                {
                    available = true,
                    serverStatus = servers.Count > 0 ? "Running" : "Stopped / No Active Server",
                    activeServerCount = servers.Count,
                    actualWorkerSlots = servers.Sum(s => s.WorkersCount),
                    servers = servers.Select(s => new
                    {
                        name = s.Name,
                        workersCount = s.WorkersCount,
                        queues = s.Queues,
                        startedAtUtc = s.StartedAt.ToString("O", CultureInfo.InvariantCulture),
                        heartbeatUtc = s.Heartbeat?.ToString("O", CultureInfo.InvariantCulture)
                    }).ToList(),
                    queues = queues.Select(q => new { name = q.Name, length = q.Length, fetched = q.Fetched }).ToList(),
                    runningJobs = runningList,
                    pendingJobs = pendingList,
                    failedJobs = failedList,
                    stats = new
                    {
                        enqueued = stats?.Enqueued ?? 0L,
                        processing = stats?.Processing ?? 0L,
                        succeeded = stats?.Succeeded ?? 0L,
                        failed = stats?.Failed ?? 0L,
                        failedLast24h,
                        scheduled = stats?.Scheduled ?? 0L
                    }
                };
            }
            catch (Exception ex)
            {
                return new
                {
                    available = false,
                    serverStatus = "Unavailable: " + ex.Message,
                    activeServerCount = 0,
                    actualWorkerSlots = 0,
                    queues = new object[0],
                    stats = new { enqueued = 0L, processing = 0L, succeeded = 0L, failed = 0L, scheduled = 0L }
                };
            }
        }

        [HttpGet]
        public ActionResult GetEmailSettings()
        {
            try
            {
                var cfg = EmailNotificationService.LoadConfig();
                var sapUsers = new List<Dictionary<string, object>>();
                string sapUsersCompany = string.Empty;
                try
                {
                    var active = CentralConfigProvider.GetActiveEnvironmentKey();
                    var tc = Config.TenantRegistry.LoadAllTenants()?.FirstOrDefault(t => t != null && t.Enabled && string.Equals(t.Id, active, StringComparison.OrdinalIgnoreCase))
                          ?? Config.TenantRegistry.LoadTenants()?.FirstOrDefault(t => t != null && t.Enabled);
                    if (tc != null && !string.IsNullOrWhiteSpace(tc.HanaConnection))
                    {
                        sapUsersCompany = !string.IsNullOrWhiteSpace(tc.CompanyDb) ? tc.CompanyDb : tc.Id;
                        using (var conn = HanaConnectionFactory.CreateConnection(tc.HanaConnection))
                        {
                            conn.Open();
                            sapUsers = EmailNotificationService.ListSapUsersWithEmails(conn);
                        }
                    }
                }
                catch { }

                return Json(new
                {
                    ok = true,
                    sapUsersCompany,
                    config = new
                    {
                        enabled = cfg.Enabled,
                        gmailAddress = cfg.GmailAddress,
                        hasAppPassword = !string.IsNullOrWhiteSpace(cfg.EncryptedAppPassword),
                        senderName = cfg.SenderName,
                        testMode = cfg.TestMode,
                        adminRecipientsCsv = cfg.AdminRecipientsCsv,
                        ccRecipientsCsv = cfg.CcRecipientsCsv,
                        notifyRequestFinished = cfg.NotifyRequestFinished,
                        notifyPostingErrors = cfg.NotifyPostingErrors,
                        notifyServiceState = cfg.NotifyServiceState,
                        notifySapUnavailable = cfg.NotifySapUnavailable,
                        notifyUncertainLines = cfg.NotifyUncertainLines,
                        errorGroupingMinutes = cfg.ErrorGroupingMinutes,
                        notRunningWaitMinutes = cfg.NotRunningWaitMinutes,
                        autoWorkersEnabled = cfg.AutoWorkersEnabled,
                        autoWorkersPendingThreshold = cfg.AutoWorkersPendingThreshold,
                        autoWorkersAvgLinesThreshold = cfg.AutoWorkersAvgLinesThreshold
                    },
                    sapUsers,
                    history = EmailNotificationService.LoadHistory()
                }, JsonRequestBehavior.AllowGet);
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, message = TenXLogger.Redact(ex.Message) }, JsonRequestBehavior.AllowGet);
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult SaveEmailSettings(string payloadJson)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(payloadJson))
                    return Json(new { ok = false, message = "Payload is required." });

                var jo = Newtonsoft.Json.Linq.JObject.Parse(payloadJson);
                var existing = EmailNotificationService.LoadConfig();
                string newPwd = Convert.ToString(jo["appPassword"] ?? "");

                var updated = new Models.EmailSettingsConfig
                {
                    Enabled = jo["enabled"]?.ToObject<bool>() ?? false,
                    GmailAddress = Convert.ToString(jo["gmailAddress"] ?? "").Trim(),
                    EncryptedAppPassword = existing.EncryptedAppPassword,
                    SenderName = Convert.ToString(jo["senderName"] ?? "AP Control Center").Trim(),
                    TestMode = jo["testMode"]?.ToObject<bool>() ?? true,
                    AdminRecipientsCsv = Convert.ToString(jo["adminRecipientsCsv"] ?? "").Trim(),
                    CcRecipientsCsv = Convert.ToString(jo["ccRecipientsCsv"] ?? "").Trim(),
                    NotifyRequestFinished = jo["notifyRequestFinished"]?.ToObject<bool>() ?? true,
                    NotifyPostingErrors = jo["notifyPostingErrors"]?.ToObject<bool>() ?? true,
                    NotifyServiceState = jo["notifyServiceState"]?.ToObject<bool>() ?? true,
                    NotifySapUnavailable = jo["notifySapUnavailable"]?.ToObject<bool>() ?? true,
                    NotifyUncertainLines = jo["notifyUncertainLines"]?.ToObject<bool>() ?? true,
                    ErrorGroupingMinutes = Math.Max(1, Math.Min(120, jo["errorGroupingMinutes"]?.ToObject<int>() ?? 10)),
                    NotRunningWaitMinutes = Math.Max(1, Math.Min(120, jo["notRunningWaitMinutes"]?.ToObject<int>() ?? 15)),
                    AutoWorkersEnabled = jo["autoWorkersEnabled"]?.ToObject<bool>() ?? true,
                    AutoWorkersPendingThreshold = Math.Max(1, Math.Min(5000, jo["autoWorkersPendingThreshold"]?.ToObject<int>() ?? 50)),
                    AutoWorkersAvgLinesThreshold = Math.Max(1, Math.Min(500, jo["autoWorkersAvgLinesThreshold"]?.ToObject<int>() ?? 5))
                };

                if (updated.Enabled && (string.IsNullOrWhiteSpace(updated.GmailAddress) || !updated.GmailAddress.Contains("@")))
                    return Json(new { ok = false, message = "A valid Gmail address is required when email is enabled." });
                if (updated.Enabled && string.IsNullOrWhiteSpace(newPwd) && string.IsNullOrWhiteSpace(updated.EncryptedAppPassword))
                    return Json(new { ok = false, message = "Gmail app password is required when email is enabled." });

                EmailNotificationService.SaveConfig(updated, string.IsNullOrWhiteSpace(newPwd) ? null : newPwd);
                return Json(new { ok = true, message = "Saved" });
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, message = TenXLogger.Redact(ex.Message) });
            }
        }

        [HttpGet]
        public ActionResult PreviewDummyEmail(string templateType = "finished", string subjectOverride = null, string introOverride = null)
        {
            var prev = EmailNotificationService.BuildDummyEmailPreview(templateType, subjectOverride, introOverride);
            return Json(new
            {
                ok = true,
                subject = prev.Subject,
                effectiveSubject = prev.EffectiveSubject,
                introText = prev.IntroText,
                defaultSubject = prev.DefaultSubject,
                defaultIntroText = prev.DefaultIntroText,
                htmlBody = prev.HtmlBody,
                plainBody = prev.PlainBody
            }, JsonRequestBehavior.AllowGet);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult SaveEmailTemplateOverride(string templateType, string subject, string introText)
        {
            EmailNotificationService.SaveTemplateOverride(templateType, subject, introText);
            return Json(new { ok = true, message = "Template saved." });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult ResetEmailTemplateOverride(string templateType)
        {
            EmailNotificationService.ResetTemplateOverride(templateType);
            var def = EmailNotificationService.GetDefaultTemplateText(templateType);
            return Json(new { ok = true, message = "Template reset to default.", subject = def.Subject, introText = def.IntroText });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult SendTestEmail(string toAddress, string templateType = "completed")
        {
            var res = EmailNotificationService.SendTestEmail(toAddress, templateType);
            return Json(new { ok = res.Ok, message = res.Message });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult CheckEmailConnection()
        {
            var res = EmailNotificationService.CheckSmtpConnection();
            return Json(new { ok = res.Ok, message = res.Message });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult ResendEmailHistory(string id)
        {
            bool ok = EmailNotificationService.ResendHistoryEntry(id, out string msg);
            return Json(new { ok, message = msg });
        }

        [HttpGet]
        public ActionResult GetModuleConfigs()
        {
            var cfg = CentralConfigProvider.GetActiveConfig();
            return Json(new
            {
                ok = true,
                envKey = cfg.EnvKey,
                configVersion = cfg.ConfigVersion,
                businessTimeZoneId = cfg.BusinessTimeZoneId ?? "Arab Standard Time",
                attendance = cfg.Attendance ?? new Models.AttendanceSettings(),
                closeDocs = cfg.CloseDocs ?? new Models.CloseDocsSettings(),
                bulkPrice = cfg.BulkPrice ?? new Models.BulkPriceSettings(),
                mrp = cfg.Mrp ?? new Models.MrpSettings(),
                lsPos = cfg.LsPos ?? new Models.LsPosSettings()
            }, JsonRequestBehavior.AllowGet);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult SaveModuleConfigs(string payloadJson, string reason = "")
        {
            try
            {
                if (string.IsNullOrWhiteSpace(payloadJson))
                    return Json(new { ok = false, message = "Payload is required." });

                var jo = Newtonsoft.Json.Linq.JObject.Parse(payloadJson);
                var current = CentralConfigProvider.GetActiveConfig();
                string tzId = Convert.ToString(jo["businessTimeZoneId"] ?? current.BusinessTimeZoneId ?? "Arab Standard Time").Trim();
                try { TimeZoneInfo.FindSystemTimeZoneById(tzId); }
                catch { return Json(new { ok = false, message = $"Invalid Business Timezone ID: {tzId}" }); }

                current.BusinessTimeZoneId = tzId;
                if (jo["attendance"] != null) current.Attendance = jo["attendance"].ToObject<Models.AttendanceSettings>();
                if (jo["closeDocs"] != null) current.CloseDocs = jo["closeDocs"].ToObject<Models.CloseDocsSettings>();
                if (jo["bulkPrice"] != null) current.BulkPrice = jo["bulkPrice"].ToObject<Models.BulkPriceSettings>();
                if (jo["mrp"] != null) current.Mrp = jo["mrp"].ToObject<Models.MrpSettings>();
                if (jo["lsPos"] != null) current.LsPos = jo["lsPos"].ToObject<Models.LsPosSettings>();

                if (!IsValidHHmm(current.CloseDocs.PoTimeHHmm) || !IsValidHHmm(current.CloseDocs.PrTimeHHmm) || !IsValidHHmm(current.CloseDocs.StrTimeHHmm)
                    || !IsValidHHmm(current.Mrp.Run1TimeHHmm) || !IsValidHHmm(current.Mrp.Run2TimeHHmm))
                {
                    return Json(new { ok = false, message = "All scheduled times must use HH:mm (24-hour) format." });
                }

                current.BulkPrice.MaxWorkers = Math.Max(1, Math.Min(12, current.BulkPrice.MaxWorkers));
                current.BulkPrice.BatchSize = Math.Max(1, Math.Min(100, current.BulkPrice.BatchSize));
                current.BulkPrice.TimeoutSeconds = Math.Max(10, Math.Min(600, current.BulkPrice.TimeoutSeconds));
                current.BulkPrice.RetryCount = Math.Max(0, Math.Min(3, current.BulkPrice.RetryCount));
                current.LsPos.MaxWorkers = Math.Max(1, Math.Min(8, current.LsPos.MaxWorkers));
                current.LsPos.BatchSize = Math.Max(1, Math.Min(500, current.LsPos.BatchSize));
                current.LsPos.ServiceLayerTimeoutSeconds = Math.Max(15, Math.Min(600, current.LsPos.ServiceLayerTimeoutSeconds));
                current.LsPos.RetryCount = Math.Max(0, Math.Min(3, current.LsPos.RetryCount));
                current.Mrp.LinesPerDocument = Math.Max(1, Math.Min(100, current.Mrp.LinesPerDocument));

                string user = User?.Identity?.Name ?? "WebOperator";
                var res = CentralConfigProvider.SaveEnvironmentConfig(current.EnvKey, current, user, string.IsNullOrWhiteSpace(reason) ? "Migrated module settings update" : reason);
                if (res.Ok)
                {
                    MigratedJobScheduler.RegisterAllJobs(res.Updated ?? current);
                }
                return Json(new { ok = res.Ok, message = res.Message, configVersion = res.Updated?.ConfigVersion ?? current.ConfigVersion });
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, message = TenXLogger.Redact(ex.Message) });
            }
        }

        private static bool IsValidHHmm(string val) =>
            !string.IsNullOrWhiteSpace(val) && DateTime.TryParseExact(val.Trim(), new[] { "HH:mm", "H:mm" },
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _);
    }
}
