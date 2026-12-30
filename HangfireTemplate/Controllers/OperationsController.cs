using System;
using System.Collections.Generic;
using System.Linq;
using System.Web.Mvc;
using Hangfire;
using HangfireTemplate.Filters;
using HangfireTemplate.Models;
using HangfireTemplate.Services;

namespace HangfireTemplate.Controllers
{
    [AdminAccessGuard]
    public class OperationsController : Controller
    {
        [HttpGet]
        public ActionResult Index()
        {
            ViewBag.Title = "Service & Job Operations";
            return View();
        }

        [HttpGet]
        public ActionResult Status()
        {
            var cfg = CentralConfigProvider.GetActiveConfig();
            var tracked = ModuleExecutionTracker.GetAllStatuses().ToDictionary(x => x.ModuleKey, StringComparer.OrdinalIgnoreCase);
            var bgApStatus = BackgroundApPostingService.GetContinuousServiceStatus();
            bool bgApRunning = bgApStatus != null && bgApStatus.TryGetValue("isRunning", out object ro) && ro is bool rb && rb;
            int bgApWorkers = bgApStatus != null && bgApStatus.TryGetValue("activeWorkers", out object wo) ? Convert.ToInt32(wo) : 0;
            int bgApCfgWorkers = bgApStatus != null && bgApStatus.TryGetValue("configuredWorkers", out object cwo) ? Convert.ToInt32(cwo) : 16;

            var list = new List<object>
            {
                new {
                    moduleKey = "BG_AP",
                    displayName = "Background AP Invoice Posting",
                    mode = "Continuous",
                    schedule = "Continuous (5s idle poll)",
                    enabled = cfg?.ApProcessing?.Enabled ?? true,
                    running = bgApRunning,
                    paused = ServiceStateManager.IsStopped(),
                    lastStartUtc = (DateTime?)null,
                    lastSuccessUtc = (DateTime?)null,
                    lastError = BackgroundApPostingService.LastAttemptError ?? string.Empty,
                    tenantId = "Active Env",
                    activeWorkers = bgApWorkers,
                    configuredWorkers = bgApCfgWorkers
                },
                BuildRow("CLOSE_PO", "Close PO (Morning)", "Scheduled", cfg?.CloseDocs?.PoTimeHHmm ?? "05:30", cfg?.CloseDocs?.PoEnabled ?? true, 1, tracked),
                BuildRow("CLOSE_PR", "Close PR (Morning)", "Scheduled", cfg?.CloseDocs?.PrTimeHHmm ?? "05:35", cfg?.CloseDocs?.PrEnabled ?? true, 1, tracked),
                BuildRow("CLOSE_STR", "Close STR (Morning)", "Scheduled", cfg?.CloseDocs?.StrTimeHHmm ?? "05:40", cfg?.CloseDocs?.StrEnabled ?? true, 1, tracked),
                BuildRow("BULK_PRICE", "Bulk Price Update", "Continuous", $"Every {cfg?.BulkPrice?.PollIntervalSeconds ?? 30}s", cfg?.BulkPrice?.Enabled ?? true, cfg?.BulkPrice?.MaxWorkers ?? 8, tracked),
                BuildRow("MRP", "MRP Service (Run 1 & Run 2)", "Scheduled", $"{cfg?.Mrp?.Run1TimeHHmm ?? "06:00"} & {cfg?.Mrp?.Run2TimeHHmm ?? "07:00"}", (cfg?.Mrp?.Run1Enabled ?? true) || (cfg?.Mrp?.Run2Enabled ?? true), 1, tracked),
                BuildRow("LS_POS_INV", "LS POS A/R Invoice", "Continuous", $"Every {cfg?.LsPos?.PollIntervalSeconds ?? 30}s", (cfg?.LsPos?.Enabled ?? true) && (cfg?.LsPos?.InvoicesEnabled ?? true), cfg?.LsPos?.MaxWorkers ?? 4, tracked),
                BuildRow("LS_POS_CRN", "LS POS A/R Credit Note", "Continuous", $"Every {cfg?.LsPos?.PollIntervalSeconds ?? 30}s", (cfg?.LsPos?.Enabled ?? true) && (cfg?.LsPos?.CreditNotesEnabled ?? true), cfg?.LsPos?.MaxWorkers ?? 4, tracked)
            };

            return Json(new
            {
                ok = true,
                businessTimeZoneId = cfg?.BusinessTimeZoneId ?? "Arab Standard Time",
                modules = list
            }, JsonRequestBehavior.AllowGet);
        }

        private static object BuildRow(string key, string name, string mode, string schedule, bool enabled, int cfgWorkers, Dictionary<string, ModuleStatusSnapshot> map)
        {
            map.TryGetValue(key, out var snap);
            return new
            {
                moduleKey = key,
                displayName = name,
                mode,
                schedule,
                enabled,
                running = snap?.Running ?? false,
                paused = snap?.Paused ?? ModuleExecutionTracker.IsModulePaused(key),
                lastStartUtc = snap?.LastStartUtc,
                lastSuccessUtc = snap?.LastSuccessUtc,
                lastFailureUtc = snap?.LastFailureUtc,
                lastDurationMs = snap?.LastDurationMs ?? 0,
                lastResult = snap?.LastResult ?? string.Empty,
                totalProcessed = snap?.TotalProcessed ?? 0,
                successCount = snap?.SuccessCount ?? 0,
                failedCount = snap?.FailedCount ?? 0,
                pendingCount = snap?.PendingCount ?? 0,
                uncertainCount = snap?.UncertainCount ?? 0,
                lastError = snap?.LastError ?? string.Empty,
                tenantId = snap?.TenantId ?? "-",
                activeWorkers = snap?.ActiveWorkers ?? 0,
                configuredWorkers = cfgWorkers
            };
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult PauseModule(string moduleKey)
        {
            if (string.Equals(moduleKey, "BG_AP", StringComparison.OrdinalIgnoreCase))
            {
                BackgroundApPostingService.StopContinuousService(User?.Identity?.Name ?? "WebOperator", "Operator Pause from Operations", persistState: true);
            }
            else
            {
                ModuleExecutionTracker.SetModulePaused(moduleKey, true);
            }
            return Json(new { ok = true, message = $"{moduleKey} paused." });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult ResumeModule(string moduleKey)
        {
            if (string.Equals(moduleKey, "BG_AP", StringComparison.OrdinalIgnoreCase))
            {
                BackgroundApPostingService.StartContinuousService(User?.Identity?.Name ?? "WebOperator", persistState: true);
            }
            else
            {
                ModuleExecutionTracker.SetModulePaused(moduleKey, false);
            }
            return Json(new { ok = true, message = $"{moduleKey} resumed." });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult RunNow(string moduleKey)
        {
            string msg;
            switch ((moduleKey ?? string.Empty).Trim().ToUpperInvariant())
            {
                case "BG_AP":
                    BackgroundJob.Enqueue<BackgroundApPostingService>(s => s.RunActiveEnvironmentCycle());
                    msg = "Enqueued Background AP cycle.";
                    break;
                case "ATTENDANCE":
                    BackgroundJob.Enqueue(() => AttendanceSyncService.RunScheduledImport(true));
                    msg = "Enqueued Attendance Import.";
                    break;
                case "CLOSE_PO":
                    BackgroundJob.Enqueue(() => CloseDocsService.RunScheduledPo(true));
                    msg = "Enqueued Close PO.";
                    break;
                case "CLOSE_PR":
                    BackgroundJob.Enqueue(() => CloseDocsService.RunScheduledPr(true));
                    msg = "Enqueued Close PR.";
                    break;
                case "CLOSE_STR":
                    BackgroundJob.Enqueue(() => CloseDocsService.RunScheduledStr(true));
                    msg = "Enqueued Close STR.";
                    break;
                case "BULK_PRICE":
                    BackgroundJob.Enqueue(() => BulkPriceUpdateService.RunCycle(true));
                    msg = "Enqueued Bulk Price Update.";
                    break;
                case "MRP":
                    BackgroundJob.Enqueue(() => MrpRunService.RunMrp1(true));
                    msg = "Enqueued MRP Run.";
                    break;
                case "LS_POS_INV":
                    BackgroundJob.Enqueue(() => LsPosSyncService.RunInvoices(true));
                    msg = "Enqueued LS POS A/R Invoice.";
                    break;
                case "LS_POS_CRN":
                    BackgroundJob.Enqueue(() => LsPosSyncService.RunCreditNotes(true));
                    msg = "Enqueued LS POS A/R Credit Note.";
                    break;
                default:
                    return Json(new { ok = false, message = "Unknown module key." });
            }
            return Json(new { ok = true, message = msg });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult ReconcileUncertain(string moduleKey)
        {
            string k = (moduleKey ?? string.Empty).Trim().ToUpperInvariant();
            if (k == "LS_POS_INV")
            {
                int rec = LsPosSyncService.ReconcileUncertain("INV");
                return Json(new { ok = true, message = $"Reconciled {rec} uncertain LS POS invoice(s)." });
            }
            if (k == "LS_POS_CRN")
            {
                int rec = LsPosSyncService.ReconcileUncertain("CRN");
                return Json(new { ok = true, message = $"Reconciled {rec} uncertain LS POS credit note(s)." });
            }
            return Json(new { ok = false, message = "Reconcile is supported for LS_POS_INV and LS_POS_CRN." });
        }

        [HttpGet]
        public ActionResult History(string module = null, string tenant = null, string company = null, string job = null, string docType = null, string docNumber = null, string status = null, string fromDate = null, string toDate = null, string executionId = null, string errorContains = null)
        {
            DateTime? f = DateTime.TryParse(fromDate, out DateTime fd) ? fd.Date : (DateTime?)null;
            DateTime? t = DateTime.TryParse(toDate, out DateTime td) ? td.Date.AddDays(1).AddSeconds(-1) : (DateTime?)null;
            var rows = ModuleExecutionTracker.QueryHistory(module, tenant, company, job, docType, docNumber, status, f, t, 200, executionId, errorContains);
            return Json(new { ok = true, rows }, JsonRequestBehavior.AllowGet);
        }
    }
}
