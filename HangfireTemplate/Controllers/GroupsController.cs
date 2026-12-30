using System;
using System.Collections.Generic;
using System.Linq;
using System.Web.Mvc;
using HangfireTemplate.Filters;
using HangfireTemplate.Models;
using HangfireTemplate.Services;
using Newtonsoft.Json.Linq;

namespace HangfireTemplate.Controllers
{
    [AdminAccessGuard]
    public class GroupsController : Controller
    {
        [HttpGet]
        public ActionResult Index()
        {
            ViewBag.Title = "Group Management";
            return View();
        }

        [HttpGet]
        public ActionResult Group(string id = "close-documents")
        {
            var grp = GroupProcessRegistry.GetGroup(id);
            if (grp == null) return RedirectToAction("Index");
            ViewBag.Title = grp.DisplayName;
            ViewBag.GroupKey = grp.GroupKey;
            return View();
        }

        [HttpGet]
        public ActionResult Process(string groupId = "close-documents", string processId = "close-po")
        {
            var proc = GroupProcessRegistry.GetProcess(groupId, processId);
            if (proc == null) return RedirectToAction("Index");
            ViewBag.Title = proc.DisplayName;
            ViewBag.GroupKey = proc.GroupKey;
            ViewBag.ProcessKey = proc.ProcessKey;
            return View();
        }

        [HttpGet]
        public ActionResult DashboardData()
        {
            var cfg = CentralConfigProvider.GetActiveConfig();
            return Json(new
            {
                ok = true,
                envKey = cfg?.EnvKey ?? "TEST",
                configVersion = cfg?.ConfigVersion ?? 1,
                businessTimeZoneId = cfg?.BusinessTimeZoneId ?? "Arab Standard Time",
                groups = GroupProcessRegistry.GetAllGroups()
            }, JsonRequestBehavior.AllowGet);
        }

        [HttpGet]
        public ActionResult GroupData(string id)
        {
            var grp = GroupProcessRegistry.GetGroup(id);
            if (grp == null) return Json(new { ok = false, message = "Group not found." }, JsonRequestBehavior.AllowGet);
            var cfg = CentralConfigProvider.GetActiveConfig();
            object groupSettings = null;
            switch (grp.GroupKey)
            {
                case "close-documents": groupSettings = cfg?.CloseDocs; break;
                case "price-update": groupSettings = cfg?.BulkPrice; break;
                case "mrp": groupSettings = cfg?.Mrp; break;
                case "ls-pos": groupSettings = cfg?.LsPos; break;
            }
            return Json(new
            {
                ok = true,
                group = grp,
                groupSettings,
                envKey = cfg?.EnvKey ?? "TEST",
                configVersion = cfg?.ConfigVersion ?? 1,
                businessTimeZoneId = cfg?.BusinessTimeZoneId ?? "Arab Standard Time"
            }, JsonRequestBehavior.AllowGet);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult SaveGroupConfig(string groupId, string payloadJson, string reason = "")
        {
            try
            {
                if (string.IsNullOrWhiteSpace(payloadJson))
                    return Json(new { ok = false, message = "Payload is required." });
                var jo = JObject.Parse(payloadJson);
                var cfg = CentralConfigProvider.GetActiveConfig();
                if (jo["BusinessTimeZoneId"] != null)
                {
                    string tz = Convert.ToString(jo["BusinessTimeZoneId"]).Trim();
                    try { TimeZoneInfo.FindSystemTimeZoneById(tz); }
                    catch { return Json(new { ok = false, message = $"Invalid Business Timezone ID: {tz}" }); }
                    cfg.BusinessTimeZoneId = tz;
                }
                switch ((groupId ?? "").Trim().ToLowerInvariant())
                {
                    case "close-documents": cfg.CloseDocs = jo.ToObject<CloseDocsSettings>() ?? cfg.CloseDocs; break;
                    case "price-update": cfg.BulkPrice = jo.ToObject<BulkPriceSettings>() ?? cfg.BulkPrice; break;
                    case "mrp": cfg.Mrp = jo.ToObject<MrpSettings>() ?? cfg.Mrp; break;
                    case "ls-pos": cfg.LsPos = jo.ToObject<LsPosSettings>() ?? cfg.LsPos; break;
                    default: return Json(new { ok = false, message = "Unknown group." });
                }
                string actor = User?.Identity?.Name ?? "WebOperator";
                var save = CentralConfigProvider.SaveEnvironmentConfig(cfg.EnvKey, cfg, actor, string.IsNullOrWhiteSpace(reason) ? $"Updated {groupId} settings" : reason);
                if (save.Ok) MigratedJobScheduler.RegisterAllJobs(save.Updated ?? cfg);
                return Json(new { ok = save.Ok, message = save.Message, configVersion = save.Updated?.ConfigVersion ?? cfg.ConfigVersion });
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, message = TenXLogger.Redact(ex.Message) });
            }
        }

        [HttpGet]
        public ActionResult ProcessData(string groupId, string processId)
        {
            var proc = GroupProcessRegistry.GetProcess(groupId, processId);
            if (proc == null) return Json(new { ok = false, message = "Process not found." }, JsonRequestBehavior.AllowGet);
            var cfg = CentralConfigProvider.GetActiveConfig();
            var settings = ExtractProcessSettings(cfg, proc.ProcessKey);
            var audit = CentralConfigProvider.GetDatabaseHistory(cfg?.EnvKey, 30);
            var methodRuns = ModuleExecutionTracker.QueryHistory(module: proc.ProcessKey, maxRows: 50)
                .Where(x => x.EntryKind == "METHOD")
                .ToList();
            return Json(new
            {
                ok = true,
                process = proc,
                envKey = cfg?.EnvKey ?? "TEST",
                configVersion = cfg?.ConfigVersion ?? 1,
                businessTimeZoneId = cfg?.BusinessTimeZoneId ?? "Arab Standard Time",
                settings,
                methodRuns,
                audit
            }, JsonRequestBehavior.AllowGet);
        }

        [HttpGet]
        public ActionResult ExecutionHistory(string groupId = null, string processId = null, string status = null,
            string triggerType = null, string tenant = null, string company = null, string jobId = null,
            string executionId = null, string fromDate = null, string toDate = null, int page = 1, int pageSize = 25)
        {
            string modFilter = !string.IsNullOrWhiteSpace(processId) ? processId : groupId;
            DateTime? f = DateTime.TryParse(fromDate, out DateTime fd) ? fd.Date : (DateTime?)null;
            DateTime? t = DateTime.TryParse(toDate, out DateTime td) ? td.Date.AddDays(1).AddSeconds(-1) : (DateTime?)null;
            var all = ModuleExecutionTracker.QueryHistory(modFilter, tenant, company, jobId, null, null, status, f, t, 500, executionId, null)
                .Where(x => string.IsNullOrWhiteSpace(triggerType) || string.Equals(x.TriggerType, triggerType, StringComparison.OrdinalIgnoreCase))
                .ToList();
            int p = Math.Max(1, page);
            int ps = Math.Max(1, Math.Min(100, pageSize));
            var rows = all.Skip((p - 1) * ps).Take(ps).ToList();
            return Json(new { ok = true, total = all.Count, page = p, pageSize = ps, rows }, JsonRequestBehavior.AllowGet);
        }

        [HttpGet]
        public ActionResult RecordHistory(string groupId = null, string processId = null, string status = null, string docNumber = null, int page = 1, int pageSize = 25)
        {
            string modFilter = !string.IsNullOrWhiteSpace(processId) ? processId : groupId;
            var all = ModuleExecutionTracker.QueryHistory(modFilter, null, null, null, null, docNumber, status, null, null, 500)
                .Where(x => x.EntryKind != "JOB")
                .ToList();
            int p = Math.Max(1, page);
            int ps = Math.Max(1, Math.Min(100, pageSize));
            var rows = all.Skip((p - 1) * ps).Take(ps).ToList();
            return Json(new { ok = true, total = all.Count, page = p, pageSize = ps, rows }, JsonRequestBehavior.AllowGet);
        }

        [HttpGet]
        public ActionResult PostingLogs(string groupId = "", string processId = "", bool errorsOnly = false,
            string executionId = "", string status = "", string query = "", string fromDate = "", string toDate = "",
            int page = 1, int pageSize = 50)
        {
            var res = GroupProcessRegistry.GetPostingLogs(groupId, processId, errorsOnly, executionId, status, query, fromDate, toDate, page, pageSize);
            return Json(new
            {
                ok = res.Ok,
                error = res.Error,
                area = res.Area,
                logRoot = res.LogRoot,
                total = res.Total,
                errorCount = res.ErrorCount,
                page = res.Page,
                pageSize = res.PageSize,
                latestTimestamp = res.LatestTimestamp,
                lastCheckedUtc = res.LastCheckedUtc,
                entries = res.Entries
            }, JsonRequestBehavior.AllowGet);
        }

        [HttpGet]
        public ActionResult AvailableLogDates(string groupId = "", string processId = "")
        {
            var dates = GroupProcessRegistry.GetAvailableLogDates(groupId, processId);
            return Json(new
            {
                ok = true,
                area = GroupProcessRegistry.ResolveLogArea(groupId, processId),
                logRoot = TenXLogger.GetEffectiveLogRoot(),
                dates
            }, JsonRequestBehavior.AllowGet);
        }

        [HttpGet]
        public ActionResult ProcessLogs(string groupId = "", string processId = "", string level = "", bool errorsOnly = false,
            string method = "", string executionId = "", string jobId = "", string tenant = "", string environment = "", string recordId = "",
            string query = "", string fromDate = "", string toDate = "", string fromTime = "", string toTime = "",
            bool sortAsc = false, int page = 1, int pageSize = 50)
        {
            var q = BuildLogQuery(groupId, processId, level, errorsOnly, method, executionId, jobId, tenant, environment, recordId, query, fromDate, toDate, fromTime, toTime, sortAsc, page, pageSize);
            var res = GroupProcessRegistry.SearchProcessLogs(q);
            return Json(new
            {
                ok = res.Ok,
                error = res.Error,
                area = res.Area,
                logRoot = res.LogRoot,
                total = res.Total,
                page = res.Page,
                pageSize = res.PageSize,
                latestTimestamp = res.LatestTimestamp,
                lastRefreshUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss"),
                entries = res.Entries
            }, JsonRequestBehavior.AllowGet);
        }

        [HttpGet]
        public ActionResult DownloadProcessLogs(string groupId = "", string processId = "", string level = "", bool errorsOnly = false,
            string method = "", string executionId = "", string jobId = "", string tenant = "", string environment = "", string recordId = "",
            string query = "", string fromDate = "", string toDate = "", string fromTime = "", string toTime = "", bool sortAsc = false)
        {
            var q = BuildLogQuery(groupId, processId, level, errorsOnly, method, executionId, jobId, tenant, environment, recordId, query, fromDate, toDate, fromTime, toTime, sortAsc, 1, 500);
            var res = GroupProcessRegistry.SearchProcessLogs(q);
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"# AP Control Center Process Logs | Area={res.Area} | ExportedUtc={DateTime.UtcNow:O} | Matches={res.Total}");
            foreach (var e in res.Entries)
            {
                sb.AppendLine(e.RawLine);
            }
            string fileTag = !string.IsNullOrWhiteSpace(processId) ? processId : (!string.IsNullOrWhiteSpace(groupId) ? groupId : "process");
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(sb.ToString());
            return File(bytes, "text/plain", $"{fileTag}_logs_{DateTime.UtcNow:yyyyMMdd_HHmmss}.log");
        }

        [HttpGet]
        public ActionResult ExecutionDetails(string groupId = "", string executionId = "")
        {
            if (string.IsNullOrWhiteSpace(executionId))
                return Json(new { ok = false, message = "Execution ID is required." }, JsonRequestBehavior.AllowGet);

            var allRecs = ModuleExecutionTracker.QueryHistory(module: groupId, executionId: executionId, maxRows: 500);
            var jobRec = allRecs.FirstOrDefault(x => x.EntryKind == "JOB") ?? allRecs.FirstOrDefault();
            var methods = allRecs.Where(x => x.EntryKind == "METHOD").ToList();
            var docs = allRecs.Where(x => x.EntryKind == "DOCUMENT" || x.EntryKind == "RECOVERY").ToList();
            var logs = GroupProcessRegistry.SearchProcessLogs(new GroupProcessRegistry.ProcessLogQuery
            {
                GroupKey = groupId,
                ProcessKey = jobRec?.ProcessKey ?? string.Empty,
                ExecutionId = executionId,
                Page = 1,
                PageSize = 200
            });

            return Json(new
            {
                ok = true,
                executionId,
                job = jobRec,
                methods,
                records = docs,
                logs = logs.Entries
            }, JsonRequestBehavior.AllowGet);
        }

        private static GroupProcessRegistry.ProcessLogQuery BuildLogQuery(string groupId, string processId, string level, bool errorsOnly,
            string method, string executionId, string jobId, string tenant, string environment, string recordId, string query,
            string fromDate, string toDate, string fromTime, string toTime, bool sortAsc, int page, int pageSize)
        {
            DateTime? f = DateTime.TryParse(fromDate, out DateTime fd) ? fd.Date : (DateTime?)null;
            DateTime? t = DateTime.TryParse(toDate, out DateTime td) ? td.Date.AddDays(1).AddSeconds(-1) : (DateTime?)null;
            if (f.HasValue && TimeSpan.TryParse(fromTime, out TimeSpan ft))
            {
                f = f.Value.Date.Add(ft);
            }
            if (t.HasValue && TimeSpan.TryParse(toTime, out TimeSpan tt))
            {
                t = t.Value.Date.Add(tt).AddSeconds(59);
            }
            return new GroupProcessRegistry.ProcessLogQuery
            {
                GroupKey = groupId ?? string.Empty,
                ProcessKey = processId ?? string.Empty,
                LogArea = GroupProcessRegistry.ResolveLogArea(groupId, processId),
                Level = level ?? string.Empty,
                ErrorsOnly = errorsOnly,
                MethodOrStage = method ?? string.Empty,
                ExecutionId = executionId ?? string.Empty,
                JobId = jobId ?? string.Empty,
                TenantOrCompany = tenant ?? string.Empty,
                Environment = environment ?? string.Empty,
                RecordId = recordId ?? string.Empty,
                Keyword = query ?? string.Empty,
                FromUtc = f,
                ToUtc = t,
                SortAsc = sortAsc,
                Page = page,
                PageSize = pageSize
            };
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult GroupAction(string groupId, string actionType, string reason = "")
        {
            string actor = User?.Identity?.Name ?? "WebOperator";
            var res = GroupProcessRegistry.ExecuteGroupAction(groupId, actionType, actor, reason);
            return Json(new { ok = res.Ok, message = res.Message });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult ProcessAction(string groupId, string processId, string actionType, string reason = "")
        {
            string actor = User?.Identity?.Name ?? "WebOperator";
            var res = GroupProcessRegistry.ExecuteProcessAction(groupId, processId, actionType, actor, reason);
            return Json(new { ok = res.Ok, message = res.Message });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult SaveProcessConfig(string groupId, string processId, string payloadJson, string reason = "")
        {
            try
            {
                if (string.IsNullOrWhiteSpace(payloadJson))
                    return Json(new { ok = false, message = "Payload is required." });

                var jo = JObject.Parse(payloadJson);
                var cfg = CentralConfigProvider.GetActiveConfig();
                if (jo["businessTimeZoneId"] != null)
                {
                    string tz = Convert.ToString(jo["businessTimeZoneId"]).Trim();
                    try { TimeZoneInfo.FindSystemTimeZoneById(tz); }
                    catch { return Json(new { ok = false, message = $"Invalid Business Timezone ID: {tz}" }); }
                    cfg.BusinessTimeZoneId = tz;
                }

                string err = ApplyProcessSettings(cfg, processId, jo);
                if (!string.IsNullOrEmpty(err))
                    return Json(new { ok = false, message = err });

                string actor = User?.Identity?.Name ?? "WebOperator";
                var save = CentralConfigProvider.SaveEnvironmentConfig(cfg.EnvKey, cfg, actor, string.IsNullOrWhiteSpace(reason) ? $"Updated {processId} config" : reason);
                if (save.Ok) MigratedJobScheduler.RegisterAllJobs(save.Updated ?? cfg);
                return Json(new { ok = save.Ok, message = save.Message, configVersion = save.Updated?.ConfigVersion ?? cfg.ConfigVersion });
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, message = TenXLogger.Redact(ex.Message) });
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult RetryRecord(string recordId)
        {
            var rec = ModuleExecutionTracker.GetRecordById(recordId);
            if (rec == null) return Json(new { ok = false, message = "Record not found." });
            if (string.Equals(rec.Status, "UNCERTAIN", StringComparison.OrdinalIgnoreCase))
                return Json(new { ok = false, message = "Uncertain SAP transaction cannot be blindly retried. Use Reconcile instead." });
            if (string.Equals(rec.Status, "OK", StringComparison.OrdinalIgnoreCase) || string.Equals(rec.Status, "RECOVERED", StringComparison.OrdinalIgnoreCase))
                return Json(new { ok = false, message = "Record is already completed in SAP." });

            var r = GroupProcessRegistry.ExecuteProcessAction(rec.GroupKey, rec.ProcessKey, "runnow", User?.Identity?.Name ?? "WebOperator", "Retry eligible record " + rec.DocumentNumber);
            return Json(new { ok = r.Ok, message = r.Ok ? $"Retry enqueued for {rec.ProcessKey} (Doc {rec.DocumentNumber})." : r.Message });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult ReconcileRecord(string recordId)
        {
            var rec = ModuleExecutionTracker.GetRecordById(recordId);
            if (rec == null) return Json(new { ok = false, message = "Record not found." });
            if (string.Equals(rec.ProcessKey, "ls-pos-invoice", StringComparison.OrdinalIgnoreCase))
            {
                int n = LsPosSyncService.ReconcileUncertain("INV");
                return Json(new { ok = true, message = $"Reconciled {n} uncertain LS POS invoice(s)." });
            }
            if (string.Equals(rec.ProcessKey, "ls-pos-credit-note", StringComparison.OrdinalIgnoreCase))
            {
                int n = LsPosSyncService.ReconcileUncertain("CRN");
                return Json(new { ok = true, message = $"Reconciled {n} uncertain LS POS credit note(s)." });
            }
            return Json(new { ok = false, message = "Reconciliation is supported for LS POS Invoice and Credit Note records." });
        }

        private static Dictionary<string, object> ExtractProcessSettings(EnvironmentConfigDto cfg, string processKey)
        {
            var d = new Dictionary<string, object>();
            var cd = cfg?.CloseDocs ?? new CloseDocsSettings();
            var bp = cfg?.BulkPrice ?? new BulkPriceSettings();
            var mrp = cfg?.Mrp ?? new MrpSettings();
            var ls = cfg?.LsPos ?? new LsPosSettings();

            switch (processKey)
            {
                case "close-po":
                    d["PoEnabled"] = cd.PoEnabled; d["PoTimeHHmm"] = cd.PoTimeHHmm; d["MaxBatchPerRun"] = cd.MaxBatchPerRun; d["PreferServiceLayer"] = cd.PreferServiceLayer; break;
                case "close-pr":
                    d["PrEnabled"] = cd.PrEnabled; d["PrTimeHHmm"] = cd.PrTimeHHmm; d["MaxBatchPerRun"] = cd.MaxBatchPerRun; d["PreferServiceLayer"] = cd.PreferServiceLayer; break;
                case "close-str":
                    d["StrEnabled"] = cd.StrEnabled; d["StrTimeHHmm"] = cd.StrTimeHHmm; d["MaxBatchPerRun"] = cd.MaxBatchPerRun; d["PreferServiceLayer"] = cd.PreferServiceLayer; break;
                case "po-close-alert":
                    d["EnablePoCloseAlert"] = cd.EnablePoCloseAlert; d["PoAlertDaysOffset"] = cd.PoAlertDaysOffset; break;
                case "price-update":
                    d["Enabled"] = bp.Enabled; d["EnableMainPrices"] = bp.EnableMainPrices; d["EnableMinistryPrices"] = bp.EnableMinistryPrices; d["EnableSpecialPrices"] = bp.EnableSpecialPrices; d["PollIntervalSeconds"] = bp.PollIntervalSeconds; d["BatchSize"] = bp.BatchSize; d["MaxWorkers"] = bp.MaxWorkers; d["TimeoutSeconds"] = bp.TimeoutSeconds; d["RetryCount"] = bp.RetryCount; break;
                case "mrp-run-1":
                    d["Run1Enabled"] = mrp.Run1Enabled; d["Run1TimeHHmm"] = mrp.Run1TimeHHmm; d["LinesPerDocument"] = mrp.LinesPerDocument; d["InTransitLookbackDays"] = mrp.InTransitLookbackDays; d["DefaultSeries"] = mrp.DefaultSeries; d["DefaultEmpId"] = mrp.DefaultEmpId; d["DefaultReqBy"] = mrp.DefaultReqBy; d["WriteSapMrpLog"] = mrp.WriteSapMrpLog; d["WarehouseFilterCsv"] = mrp.WarehouseFilterCsv; d["ItemGroupFilterCsv"] = mrp.ItemGroupFilterCsv; break;
                case "mrp-run-2":
                    d["Run2Enabled"] = mrp.Run2Enabled; d["Run2TimeHHmm"] = mrp.Run2TimeHHmm; d["LinesPerDocument"] = mrp.LinesPerDocument; d["InTransitLookbackDays"] = mrp.InTransitLookbackDays; d["DefaultSeries"] = mrp.DefaultSeries; d["DefaultEmpId"] = mrp.DefaultEmpId; d["DefaultReqBy"] = mrp.DefaultReqBy; d["WriteSapMrpLog"] = mrp.WriteSapMrpLog; d["WarehouseFilterCsv"] = mrp.WarehouseFilterCsv; d["ItemGroupFilterCsv"] = mrp.ItemGroupFilterCsv; break;
                case "ls-pos-invoice":
                    d["InvoicesEnabled"] = ls.InvoicesEnabled; d["InvoicePollIntervalSeconds"] = ls.InvoicePollIntervalSeconds; d["BatchSize"] = ls.BatchSize; d["MaxWorkers"] = ls.MaxWorkers; d["ServiceLayerTimeoutSeconds"] = ls.ServiceLayerTimeoutSeconds; d["DefaultTaxCode"] = ls.DefaultTaxCode; d["PrePostDuplicateCheck"] = ls.PrePostDuplicateCheck; d["ReconcileOnTimeout"] = ls.ReconcileOnTimeout; d["RetryCount"] = ls.RetryCount; break;
                case "ls-pos-credit-note":
                    d["CreditNotesEnabled"] = ls.CreditNotesEnabled; d["CreditNotePollIntervalSeconds"] = ls.CreditNotePollIntervalSeconds; d["BatchSize"] = ls.BatchSize; d["MaxWorkers"] = ls.MaxWorkers; d["ServiceLayerTimeoutSeconds"] = ls.ServiceLayerTimeoutSeconds; d["DefaultTaxCode"] = ls.DefaultTaxCode; d["PrePostDuplicateCheck"] = ls.PrePostDuplicateCheck; d["ReconcileOnTimeout"] = ls.ReconcileOnTimeout; d["RetryCount"] = ls.RetryCount; break;
            }
            return d;
        }

        private static string ApplyProcessSettings(EnvironmentConfigDto cfg, string processKey, JObject jo)
        {
            switch (processKey)
            {
                case "close-po":
                    if (jo["PoEnabled"] != null) cfg.CloseDocs.PoEnabled = jo["PoEnabled"].ToObject<bool>();
                    if (jo["PoTimeHHmm"] != null) cfg.CloseDocs.PoTimeHHmm = Convert.ToString(jo["PoTimeHHmm"]).Trim();
                    if (jo["MaxBatchPerRun"] != null) cfg.CloseDocs.MaxBatchPerRun = Math.Max(1, Math.Min(5000, jo["MaxBatchPerRun"].ToObject<int>()));
                    break;
                case "close-pr":
                    if (jo["PrEnabled"] != null) cfg.CloseDocs.PrEnabled = jo["PrEnabled"].ToObject<bool>();
                    if (jo["PrTimeHHmm"] != null) cfg.CloseDocs.PrTimeHHmm = Convert.ToString(jo["PrTimeHHmm"]).Trim();
                    if (jo["MaxBatchPerRun"] != null) cfg.CloseDocs.MaxBatchPerRun = Math.Max(1, Math.Min(5000, jo["MaxBatchPerRun"].ToObject<int>()));
                    break;
                case "close-str":
                    if (jo["StrEnabled"] != null) cfg.CloseDocs.StrEnabled = jo["StrEnabled"].ToObject<bool>();
                    if (jo["StrTimeHHmm"] != null) cfg.CloseDocs.StrTimeHHmm = Convert.ToString(jo["StrTimeHHmm"]).Trim();
                    if (jo["MaxBatchPerRun"] != null) cfg.CloseDocs.MaxBatchPerRun = Math.Max(1, Math.Min(5000, jo["MaxBatchPerRun"].ToObject<int>()));
                    break;
                case "po-close-alert":
                    if (jo["EnablePoCloseAlert"] != null) cfg.CloseDocs.EnablePoCloseAlert = jo["EnablePoCloseAlert"].ToObject<bool>();
                    if (jo["PoAlertDaysOffset"] != null) cfg.CloseDocs.PoAlertDaysOffset = jo["PoAlertDaysOffset"].ToObject<int>();
                    break;
                case "price-update":
                    if (jo["Enabled"] != null) cfg.BulkPrice.Enabled = jo["Enabled"].ToObject<bool>();
                    if (jo["EnableMainPrices"] != null) cfg.BulkPrice.EnableMainPrices = jo["EnableMainPrices"].ToObject<bool>();
                    if (jo["EnableMinistryPrices"] != null) cfg.BulkPrice.EnableMinistryPrices = jo["EnableMinistryPrices"].ToObject<bool>();
                    if (jo["EnableSpecialPrices"] != null) cfg.BulkPrice.EnableSpecialPrices = jo["EnableSpecialPrices"].ToObject<bool>();
                    if (jo["PollIntervalSeconds"] != null) cfg.BulkPrice.PollIntervalSeconds = Math.Max(10, Math.Min(300, jo["PollIntervalSeconds"].ToObject<int>()));
                    if (jo["BatchSize"] != null) cfg.BulkPrice.BatchSize = Math.Max(1, Math.Min(100, jo["BatchSize"].ToObject<int>()));
                    if (jo["MaxWorkers"] != null) cfg.BulkPrice.MaxWorkers = Math.Max(1, Math.Min(12, jo["MaxWorkers"].ToObject<int>()));
                    if (jo["TimeoutSeconds"] != null) cfg.BulkPrice.TimeoutSeconds = Math.Max(10, Math.Min(600, jo["TimeoutSeconds"].ToObject<int>()));
                    if (jo["RetryCount"] != null) cfg.BulkPrice.RetryCount = Math.Max(0, Math.Min(3, jo["RetryCount"].ToObject<int>()));
                    break;
                case "mrp-run-1":
                    if (jo["Run1Enabled"] != null) cfg.Mrp.Run1Enabled = jo["Run1Enabled"].ToObject<bool>();
                    if (jo["Run1TimeHHmm"] != null) cfg.Mrp.Run1TimeHHmm = Convert.ToString(jo["Run1TimeHHmm"]).Trim();
                    ApplyCommonMrp(cfg.Mrp, jo);
                    break;
                case "mrp-run-2":
                    if (jo["Run2Enabled"] != null) cfg.Mrp.Run2Enabled = jo["Run2Enabled"].ToObject<bool>();
                    if (jo["Run2TimeHHmm"] != null) cfg.Mrp.Run2TimeHHmm = Convert.ToString(jo["Run2TimeHHmm"]).Trim();
                    ApplyCommonMrp(cfg.Mrp, jo);
                    break;
                case "ls-pos-invoice":
                    if (jo["InvoicesEnabled"] != null) cfg.LsPos.InvoicesEnabled = jo["InvoicesEnabled"].ToObject<bool>();
                    if (jo["InvoicePollIntervalSeconds"] != null) cfg.LsPos.InvoicePollIntervalSeconds = Math.Max(10, Math.Min(300, jo["InvoicePollIntervalSeconds"].ToObject<int>()));
                    ApplyCommonLs(cfg.LsPos, jo);
                    break;
                case "ls-pos-credit-note":
                    if (jo["CreditNotesEnabled"] != null) cfg.LsPos.CreditNotesEnabled = jo["CreditNotesEnabled"].ToObject<bool>();
                    if (jo["CreditNotePollIntervalSeconds"] != null) cfg.LsPos.CreditNotePollIntervalSeconds = Math.Max(10, Math.Min(300, jo["CreditNotePollIntervalSeconds"].ToObject<int>()));
                    ApplyCommonLs(cfg.LsPos, jo);
                    break;
            }
            return string.Empty;
        }

        private static void ApplyCommonMrp(MrpSettings mrp, JObject jo)
        {
            if (jo["LinesPerDocument"] != null) mrp.LinesPerDocument = Math.Max(1, Math.Min(100, jo["LinesPerDocument"].ToObject<int>()));
            if (jo["InTransitLookbackDays"] != null) mrp.InTransitLookbackDays = Math.Max(1, Math.Min(60, jo["InTransitLookbackDays"].ToObject<int>()));
            if (jo["DefaultSeries"] != null) mrp.DefaultSeries = Convert.ToString(jo["DefaultSeries"]).Trim();
            if (jo["DefaultEmpId"] != null) mrp.DefaultEmpId = Convert.ToString(jo["DefaultEmpId"]).Trim();
            if (jo["DefaultReqBy"] != null) mrp.DefaultReqBy = Convert.ToString(jo["DefaultReqBy"]).Trim();
            if (jo["WriteSapMrpLog"] != null) mrp.WriteSapMrpLog = jo["WriteSapMrpLog"].ToObject<bool>();
            if (jo["WarehouseFilterCsv"] != null) mrp.WarehouseFilterCsv = Convert.ToString(jo["WarehouseFilterCsv"]).Trim();
            if (jo["ItemGroupFilterCsv"] != null) mrp.ItemGroupFilterCsv = Convert.ToString(jo["ItemGroupFilterCsv"]).Trim();
        }

        private static void ApplyCommonLs(LsPosSettings ls, JObject jo)
        {
            if (jo["BatchSize"] != null) ls.BatchSize = Math.Max(1, Math.Min(500, jo["BatchSize"].ToObject<int>()));
            if (jo["MaxWorkers"] != null) ls.MaxWorkers = Math.Max(1, Math.Min(8, jo["MaxWorkers"].ToObject<int>()));
            if (jo["ServiceLayerTimeoutSeconds"] != null) ls.ServiceLayerTimeoutSeconds = Math.Max(15, Math.Min(600, jo["ServiceLayerTimeoutSeconds"].ToObject<int>()));
            if (jo["DefaultTaxCode"] != null) ls.DefaultTaxCode = Convert.ToString(jo["DefaultTaxCode"]).Trim();
            if (jo["PrePostDuplicateCheck"] != null) ls.PrePostDuplicateCheck = jo["PrePostDuplicateCheck"].ToObject<bool>();
            if (jo["ReconcileOnTimeout"] != null) ls.ReconcileOnTimeout = jo["ReconcileOnTimeout"].ToObject<bool>();
            if (jo["RetryCount"] != null) ls.RetryCount = Math.Max(0, Math.Min(3, jo["RetryCount"].ToObject<int>()));
        }
    }
}
