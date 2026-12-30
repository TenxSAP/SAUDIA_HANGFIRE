using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Hangfire;
using HangfireTemplate.Config;
using HangfireTemplate.Models;

namespace HangfireTemplate.Services
{
    public sealed class ProcessSummaryDto
    {
        public string ProcessKey { get; set; } = string.Empty;
        public string GroupKey { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string Mode { get; set; } = "Scheduled"; // Scheduled | Continuous | Event | Disabled
        public string HangfireJobId { get; set; } = string.Empty;
        public string QueueName { get; set; } = "default";
        public string LegacyModuleKey { get; set; } = string.Empty;
        public bool NeverExecuted { get; set; } = true;
        public string LogArea { get; set; } = string.Empty;
        public bool Enabled { get; set; }
        public bool Stopped { get; set; }
        public bool Paused { get; set; }
        public bool Running { get; set; }
        public string StatusText { get; set; } = "Ready";
        public string ScheduleText { get; set; } = "-";
        public int PollIntervalSeconds { get; set; }
        public int BatchSize { get; set; }
        public int ConfiguredWorkers { get; set; } = 1;
        public int ActiveWorkers { get; set; }
        public DateTime? LastStartUtc { get; set; }
        public DateTime? LastSuccessUtc { get; set; }
        public DateTime? LastFailureUtc { get; set; }
        public DateTime? NextScheduledUtc { get; set; }
        public long LastDurationMs { get; set; }
        public string LastResult { get; set; } = string.Empty;
        public string LastError { get; set; } = string.Empty;
        public string CurrentExecutionId { get; set; } = "-";
        public int TotalProcessed { get; set; }
        public int SuccessCount { get; set; }
        public int FailedCount { get; set; }
        public int PendingCount { get; set; }
        public int UncertainCount { get; set; }
        public bool CanRunNow { get; set; } = true;
    }

    public sealed class GroupSummaryDto
    {
        public string GroupKey { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string Environment { get; set; } = "TEST";
        public string TenantSummary { get; set; } = "-";
        public bool Enabled { get; set; }
        public bool Stopped { get; set; }
        public bool Paused { get; set; }
        public bool Running { get; set; }
        public string StatusText { get; set; } = "Ready";
        public int TotalChildren { get; set; }
        public int EnabledChildren { get; set; }
        public int RunningChildren { get; set; }
        public int FailedChildren { get; set; }
        public DateTime? LastExecutionUtc { get; set; }
        public DateTime? NextExecutionUtc { get; set; }
        public long TotalDurationMs { get; set; }
        public int TotalProcessed { get; set; }
        public int SuccessCount { get; set; }
        public int FailedCount { get; set; }
        public int PendingCount { get; set; }
        public int UncertainCount { get; set; }
        public string LastError { get; set; } = string.Empty;
        public bool IsSourceMissing { get; set; }
        public bool IsReferenceAp { get; set; }
        public string QueueName { get; set; } = "default";
        public bool PollerActive { get; set; }
        public DateTime? LastPollUtc { get; set; }
        public List<ProcessSummaryDto> Children { get; set; } = new List<ProcessSummaryDto>();
    }

    public static class GroupProcessRegistry
    {
        // Test hook to avoid Hangfire SQL dependency when unit testing RunNow/Enqueue
        internal static Action<string, Action> EnqueueActionOverride;

        private static void EnqueueOrRun(string jobName, System.Linq.Expressions.Expression<Action> expr, Action directFallback)
        {
            if (EnqueueActionOverride != null)
            {
                EnqueueActionOverride(jobName, directFallback);
                return;
            }
            BackgroundJob.Enqueue(expr);
        }

        public static List<GroupSummaryDto> GetAllGroups()
        {
            var cfg = CentralConfigProvider.GetActiveConfig();
            var tracked = ModuleExecutionTracker.GetAllStatuses().ToDictionary(x => x.ModuleKey, StringComparer.OrdinalIgnoreCase);
            var tenants = ModuleExecutionTracker.GetEnabledTenants();
            string tenantText = tenants.Count > 0
                ? string.Join(", ", tenants.Select(t => $"{t.Id} ({t.CompanyDb})"))
                : "None enabled";
            string envKey = cfg?.EnvKey ?? "TEST";

            return new List<GroupSummaryDto>
            {
                BuildCloseDocumentsGroup(cfg, tracked, envKey, tenantText),
                BuildPriceUpdateGroup(cfg, tracked, envKey, tenantText),
                BuildMrpGroup(cfg, tracked, envKey, tenantText),
                BuildLsPosGroup(cfg, tracked, envKey, tenantText),
                BuildBackgroundApGroup(cfg, envKey, tenantText)
            };
        }

        public static GroupSummaryDto GetGroup(string groupKey) =>
            GetAllGroups().FirstOrDefault(g => string.Equals(g.GroupKey, groupKey, StringComparison.OrdinalIgnoreCase));

        public static ProcessSummaryDto GetProcess(string groupKey, string processKey) =>
            GetGroup(groupKey)?.Children.FirstOrDefault(c => string.Equals(c.ProcessKey, processKey, StringComparison.OrdinalIgnoreCase));

        private static GroupSummaryDto BuildCloseDocumentsGroup(EnvironmentConfigDto cfg, Dictionary<string, ModuleStatusSnapshot> map, string env, string tenants)
        {
            var cd = cfg?.CloseDocs ?? new CloseDocsSettings();
            var children = new List<ProcessSummaryDto>
            {
                MapChild("close-po", "close-documents", "Close Purchase Orders", "Closes open OPOR documents past BP/Company U_POCDT days.", "Scheduled", "close-po-morning", "CLOSE_PO", "CloseDocs", cd.GroupEnabled, cd.PoEnabled, cd.PoTimeHHmm, 0, cd.MaxBatchPerRun, 1, map),
                MapChild("close-pr", "close-documents", "Close Purchase Requests", "Closes open OPRQ documents past OADM.U_PRCDT days.", "Scheduled", "close-pr-morning", "CLOSE_PR", "CloseDocs", cd.GroupEnabled, cd.PrEnabled, cd.PrTimeHHmm, 0, cd.MaxBatchPerRun, 1, map),
                MapChild("close-str", "close-documents", "Close Stock Transfer Requests", "Updates @ME_STR U_MESTS to Close past OADM.U_STRCDT days.", "Scheduled", "close-str-morning", "CLOSE_STR", "CloseDocs", cd.GroupEnabled, cd.StrEnabled, cd.StrTimeHHmm, 0, cd.MaxBatchPerRun, 1, map),
                MapChild("po-close-alert", "close-documents", "PO Close Alerts", "Checks OPOR approaching/past OADM.U_POCDT + offset.", "Event", "po-close-alert", "PO_CLOSE_ALERT", "CloseDocs", cd.GroupEnabled, cd.EnablePoCloseAlert, $"Offset {cd.PoAlertDaysOffset}d", 0, 50, 1, map)
            };
            return AggregateGroup("close-documents", "PO / PR / STR Management", "Morning document closing for Purchase Orders, Purchase Requests, Stock Transfer Requests, and PO Close Alerts.", env, tenants, cd.GroupEnabled, children);
        }

        private static GroupSummaryDto BuildPriceUpdateGroup(EnvironmentConfigDto cfg, Dictionary<string, ModuleStatusSnapshot> map, string env, string tenants)
        {
            var bp = cfg?.BulkPrice ?? new BulkPriceSettings();
            var children = new List<ProcessSummaryDto>
            {
                MapChild("price-update", "price-update", "Price Update", "Single Hangfire process invoking Main Item Price, Ministry Price, and Vendor Special Price sequentially (@SBO_PL / @SBO_PL_C0).", "Continuous", "bulk-price-update", "BULK_PRICE", "BulkPrice", bp.GroupEnabled && bp.Enabled, bp.Enabled, $"Every {bp.PollIntervalSeconds}s", bp.PollIntervalSeconds, bp.BatchSize, bp.MaxWorkers, map)
            };
            return AggregateGroup("price-update", "Price Update Management", "Continuous item price list, ministry price list, and vendor special price updates (@SBO_PL / @SBO_PL_C0).", env, tenants, bp.GroupEnabled && bp.Enabled, children);
        }

        private static GroupSummaryDto BuildMrpGroup(EnvironmentConfigDto cfg, Dictionary<string, ModuleStatusSnapshot> map, string env, string tenants)
        {
            var mrp = cfg?.Mrp ?? new MrpSettings();
            var children = new List<ProcessSummaryDto>
            {
                MapChild("mrp-run-1", "mrp", "MRP Run 1 (06:00)", "Executes TNX_MRP_STRCheck & TNX_MRP_STRPosting -> ME_OSTR (25 lines/doc).", "Scheduled", "mrp-run-1", "MRP", "MRP", mrp.GroupEnabled, mrp.Run1Enabled, mrp.Run1TimeHHmm, 0, mrp.LinesPerDocument, 1, map),
                MapChild("mrp-run-2", "mrp", "MRP Run 2 (07:00)", "Second morning MRP replenishment run -> ME_OSTR (25 lines/doc).", "Scheduled", "mrp-run-2", "MRP", "MRP", mrp.GroupEnabled, mrp.Run2Enabled, mrp.Run2TimeHHmm, 0, mrp.LinesPerDocument, 1, map)
            };
            return AggregateGroup("mrp", "MRP Management", "Scheduled 06:00 AM and 07:00 AM Stock Transfer Request replenishment runs.", env, tenants, mrp.GroupEnabled, children);
        }

        private static GroupSummaryDto BuildLsPosGroup(EnvironmentConfigDto cfg, Dictionary<string, ModuleStatusSnapshot> map, string env, string tenants)
        {
            var ls = cfg?.LsPos ?? new LsPosSettings();
            var children = new List<ProcessSummaryDto>
            {
                MapChild("ls-pos-invoice", "ls-pos", "LS POS A/R Invoice Posting", "Continuous @10X_OLST/@10X_LST1 -> SAP Invoices with U_LSENTRY duplicate & timeout reconciliation.", "Continuous", "ls-pos-ar-invoice", "LS_POS_INV", "LsPos", ls.GroupEnabled && ls.Enabled, ls.InvoicesEnabled, $"Every {ls.InvoicePollIntervalSeconds}s", ls.InvoicePollIntervalSeconds, ls.BatchSize, ls.MaxWorkers, map),
                MapChild("ls-pos-credit-note", "ls-pos", "LS POS A/R Credit Note Posting", "Continuous @10X_OLCN/@10X_LCN1 -> SAP CreditNotes with U_LSENTRY duplicate & timeout reconciliation.", "Continuous", "ls-pos-ar-credit-note", "LS_POS_CRN", "LsPos", ls.GroupEnabled && ls.Enabled, ls.CreditNotesEnabled, $"Every {ls.CreditNotePollIntervalSeconds}s", ls.CreditNotePollIntervalSeconds, ls.BatchSize, ls.MaxWorkers, map)
            };
            return AggregateGroup("ls-pos", "LS POS Management", "Continuous LS POS to SAP Business One A/R Invoice and Credit Note posting.", env, tenants, ls.GroupEnabled && ls.Enabled, children);
        }

        private static GroupSummaryDto BuildAttendanceGroup(EnvironmentConfigDto cfg, string env, string tenants)
        {
            var att = cfg?.Attendance ?? new AttendanceSettings();
            return new GroupSummaryDto
            {
                GroupKey = "attendance",
                DisplayName = "Attendance Import",
                Description = "SOURCE MISSING — Original Attendance Import source code/SQL was not present in MRPService_v21\\AttendanceImport. Kept disabled.",
                Environment = env,
                TenantSummary = tenants,
                Enabled = false,
                Stopped = true,
                Paused = true,
                StatusText = "SOURCE MISSING — DISABLED",
                IsSourceMissing = true,
                LastError = "Original Attendance Import source logic and SQL procedures were not present in the source directory.",
                Children = new List<ProcessSummaryDto>
                {
                    new ProcessSummaryDto
                    {
                        ProcessKey = "attendance-import",
                        GroupKey = "attendance",
                        DisplayName = "Attendance Import (Blocked)",
                        Description = "Source code missing; execution disabled until real source is supplied.",
                        Mode = "Disabled",
                        HangfireJobId = "attendance-import",
                        LegacyModuleKey = "ATTENDANCE",
                        LogArea = "Attendance",
                        Enabled = false,
                        Stopped = true,
                        Paused = true,
                        StatusText = "SOURCE MISSING — DISABLED",
                        ScheduleText = att.CronExpression ?? "0 */4 * * *",
                        CanRunNow = false
                    }
                },
                TotalChildren = 1,
                EnabledChildren = 0
            };
        }

        private static GroupSummaryDto BuildBackgroundApGroup(EnvironmentConfigDto cfg, string env, string tenants)
        {
            var apSt = BackgroundApPostingService.GetContinuousServiceStatus();
            bool stopped = ServiceStateManager.IsStopped();
            bool running = apSt != null && apSt.TryGetValue("isRunning", out object r) && r is bool rb && rb;
            int activeW = apSt != null && apSt.TryGetValue("activeWorkers", out object aw) ? Convert.ToInt32(aw) : 0;
            int cfgW = apSt != null && apSt.TryGetValue("configuredWorkers", out object cw) ? Convert.ToInt32(cw) : 16;
            bool enabled = cfg?.ApProcessing?.Enabled ?? true;

            var child = new ProcessSummaryDto
            {
                ProcessKey = "background-ap-posting",
                GroupKey = "background-ap",
                DisplayName = "Background AP Invoice Posting",
                Description = "Reference 16-worker Service Layer AP Invoice posting & uncertain sweeper.",
                Mode = "Continuous",
                HangfireJobId = Startup.RecurringJobId,
                LegacyModuleKey = "BG_AP",
                LogArea = "APInvoiceSync",
                Enabled = enabled,
                Stopped = stopped,
                Paused = stopped,
                Running = running,
                StatusText = stopped ? "Stopped" : (running ? "Running" : "Ready"),
                ScheduleText = "Continuous (5s idle poll)",
                PollIntervalSeconds = 5,
                BatchSize = 16,
                ConfiguredWorkers = cfgW,
                ActiveWorkers = activeW,
                LastError = BackgroundApPostingService.LastAttemptError ?? string.Empty
            };

            return new GroupSummaryDto
            {
                GroupKey = "background-ap",
                DisplayName = "Background AP Posting",
                Description = "Existing reference Background AP Invoice Posting module (preserved untouched).",
                Environment = env,
                TenantSummary = tenants,
                Enabled = enabled,
                Stopped = stopped,
                Paused = stopped,
                Running = running,
                StatusText = child.StatusText,
                TotalChildren = 1,
                EnabledChildren = enabled ? 1 : 0,
                RunningChildren = running ? 1 : 0,
                LastError = child.LastError,
                IsReferenceAp = true,
                Children = new List<ProcessSummaryDto> { child }
            };
        }

        private static ProcessSummaryDto MapChild(string procKey, string groupKey, string name, string desc, string mode, string jobId,
            string legacyKey, string logArea, bool groupEnabled, bool childEnabled, string schedule, int pollSec, int batchSize, int cfgWorkers,
            Dictionary<string, ModuleStatusSnapshot> map)
        {
            map.TryGetValue(procKey, out var snap);
            if (snap == null) map.TryGetValue(legacyKey, out snap);

            bool groupStopped = ModuleExecutionTracker.IsGroupStopped(groupKey);
            bool groupPaused = ModuleExecutionTracker.IsGroupPaused(groupKey);
            bool procStopped = ModuleExecutionTracker.IsProcessStopped(procKey);
            bool procPaused = ModuleExecutionTracker.IsModulePaused(procKey) || ModuleExecutionTracker.IsModulePaused(legacyKey);
            bool effEnabled = groupEnabled && childEnabled;
            bool running = snap?.Running ?? false;

            string status = !effEnabled ? "DISABLED"
                : (groupStopped || procStopped ? "STOPPED"
                : (groupPaused || procPaused ? "PAUSED"
                : (running ? "PROCESSING"
                : ((snap?.FailedCount ?? 0) > 0 && snap?.LastFailureUtc > (snap?.LastSuccessUtc ?? DateTime.MinValue) ? "FAILED"
                : ((snap?.UncertainCount ?? 0) > 0 ? "UNCERTAIN"
                : (mode == "Continuous" && MigratedJobScheduler.PollerActive ? "POLLING"
                : (mode == "Scheduled" ? "SCHEDULED" : "READY")))))));

            var procHist = ModuleExecutionTracker.QueryHistory(module: procKey, maxRows: 200);
            int procDocOk = procHist.Count(x => x.EntryKind != "JOB" && (x.Status == "OK" || x.Status == "DUPLICATE" || x.Status == "RECOVERED"));
            int procDocFail = procHist.Count(x => x.EntryKind != "JOB" && x.Status == "FAILED");
            int procDocUnc = procHist.Count(x => x.EntryKind != "JOB" && x.Status == "UNCERTAIN");

            return new ProcessSummaryDto
            {
                ProcessKey = procKey,
                GroupKey = groupKey,
                DisplayName = name,
                Description = desc,
                Mode = mode,
                HangfireJobId = jobId,
                QueueName = mode == "Continuous" ? "continuous" : "scheduled",
                LegacyModuleKey = legacyKey,
                NeverExecuted = snap?.LastStartUtc == null && (procDocOk + procDocFail + procDocUnc) == 0,
                LogArea = logArea,
                Enabled = childEnabled,
                Stopped = procStopped,
                Paused = procPaused,
                Running = running,
                StatusText = status,
                ScheduleText = schedule,
                PollIntervalSeconds = pollSec,
                BatchSize = batchSize,
                ConfiguredWorkers = cfgWorkers,
                ActiveWorkers = snap?.ActiveWorkers ?? 0,
                LastStartUtc = snap?.LastStartUtc,
                LastSuccessUtc = snap?.LastSuccessUtc,
                LastFailureUtc = snap?.LastFailureUtc,
                NextScheduledUtc = snap?.NextScheduledUtc,
                LastDurationMs = snap?.LastDurationMs ?? 0,
                LastResult = snap?.LastResult ?? string.Empty,
                LastError = snap?.LastError ?? string.Empty,
                CurrentExecutionId = snap?.CurrentExecutionId ?? "-",
                TotalProcessed = snap != null && snap.TotalProcessed > 0 ? snap.TotalProcessed : (procDocOk + procDocFail + procDocUnc),
                SuccessCount = snap != null && snap.SuccessCount > 0 ? snap.SuccessCount : procDocOk,
                FailedCount = snap != null && snap.FailedCount > 0 ? snap.FailedCount : procDocFail,
                PendingCount = snap?.PendingCount ?? 0,
                UncertainCount = snap != null && snap.UncertainCount > 0 ? snap.UncertainCount : procDocUnc,
                CanRunNow = effEnabled && !groupStopped && !procStopped
            };
        }

        private static GroupSummaryDto AggregateGroup(string key, string name, string desc, string env, string tenants, bool enabled, List<ProcessSummaryDto> children)
        {
            bool stopped = ModuleExecutionTracker.IsGroupStopped(key);
            bool paused = ModuleExecutionTracker.IsGroupPaused(key);
            bool running = children.Any(c => c.Running);
            int failedChildren = children.Count(c => c.StatusText == "FAILED");
            string status = !enabled ? "DISABLED" : (stopped ? "STOPPED" : (paused ? "PAUSED" : (running ? "PROCESSING" : (failedChildren > 0 ? "FAILED" : (children.Any(c => c.Mode == "Continuous") && MigratedJobScheduler.PollerActive ? "POLLING" : (children.Any(c => c.Mode == "Scheduled") ? "SCHEDULED" : "READY"))))));
            string qName = children.Any(c => c.Mode == "Continuous") ? "continuous" : "scheduled";

            return new GroupSummaryDto
            {
                GroupKey = key,
                DisplayName = name,
                Description = desc,
                Environment = env,
                TenantSummary = tenants,
                Enabled = enabled,
                Stopped = stopped,
                Paused = paused,
                Running = running,
                StatusText = status,
                TotalChildren = children.Count,
                EnabledChildren = children.Count(c => c.Enabled),
                RunningChildren = children.Count(c => c.Running),
                FailedChildren = failedChildren,
                LastExecutionUtc = children.Select(c => c.LastStartUtc).Where(d => d.HasValue).OrderByDescending(d => d).FirstOrDefault(),
                NextExecutionUtc = children.Select(c => c.NextScheduledUtc).Where(d => d.HasValue).OrderBy(d => d).FirstOrDefault(),
                TotalDurationMs = children.Sum(c => c.LastDurationMs),
                TotalProcessed = children.Sum(c => c.TotalProcessed),
                SuccessCount = children.Sum(c => c.SuccessCount),
                FailedCount = children.Sum(c => c.FailedCount),
                PendingCount = children.Sum(c => c.PendingCount),
                UncertainCount = children.Sum(c => c.UncertainCount),
                LastError = children.Select(c => c.LastError).FirstOrDefault(e => !string.IsNullOrWhiteSpace(e)) ?? string.Empty,
                QueueName = qName,
                PollerActive = qName == "continuous" && MigratedJobScheduler.PollerActive,
                LastPollUtc = qName == "continuous" ? MigratedJobScheduler.LastPollUtc : null,
                Children = children
            };
        }

        // ==================== GROUP & CHILD ACTIONS ====================

        public static (bool Ok, string Message) ExecuteGroupAction(string groupKey, string action, string actor, string reason = "")
        {
            string gk = (groupKey ?? string.Empty).Trim().ToLowerInvariant();
            string act = (action ?? string.Empty).Trim().ToLowerInvariant();
            if (gk == "attendance")
                return (false, "Attendance Import source is missing and cannot be started or enabled.");

            if (gk == "background-ap")
            {
                if (act == "stop" || act == "pause")
                {
                    BackgroundApPostingService.StopContinuousService(actor, string.IsNullOrWhiteSpace(reason) ? "Group Stop" : reason, persistState: true);
                    return (true, "Background AP Posting stopped.");
                }
                if (act == "start" || act == "resume" || act == "restart")
                {
                    BackgroundApPostingService.StartContinuousService(actor, persistState: true);
                    return (true, "Background AP Posting started.");
                }
                if (act == "runnow")
                {
                    EnqueueOrRun("background-ap-posting", () => new BackgroundApPostingService().RunActiveEnvironmentCycle(), () => new BackgroundApPostingService().RunActiveEnvironmentCycle());
                    return (true, "Background AP Posting cycle enqueued.");
                }
                return (false, "Use Background AP / Config screens to enable or disable AP Posting.");
            }

            var cfg = CentralConfigProvider.GetActiveConfig();
            if (act == "enable" || act == "disable")
            {
                bool en = act == "enable";
                SetGroupConfigEnabled(cfg, gk, en);
                var save = CentralConfigProvider.SaveEnvironmentConfig(cfg.EnvKey, cfg, actor, string.IsNullOrWhiteSpace(reason) ? $"Group {gk} {act}d" : reason);
                if (save.Ok) MigratedJobScheduler.RegisterAllJobs(save.Updated ?? cfg);
                return (save.Ok, save.Ok ? $"Group {gk} {(en ? "enabled" : "disabled")}." : save.Message);
            }
            if (act == "stop")
            {
                ModuleExecutionTracker.SetGroupStopped(gk, true);
                return (true, $"Group {gk} stopped.");
            }
            if (act == "pause")
            {
                ModuleExecutionTracker.SetGroupPaused(gk, true);
                return (true, $"Group {gk} paused.");
            }
            if (act == "start" || act == "resume")
            {
                ModuleExecutionTracker.SetGroupStopped(gk, false);
                ModuleExecutionTracker.SetGroupPaused(gk, false);
                MigratedJobScheduler.RegisterAllJobs(cfg);
                return (true, $"Group {gk} {act}ed (disabled children remain disabled).");
            }
            if (act == "restart")
            {
                ModuleExecutionTracker.SetGroupStopped(gk, false);
                ModuleExecutionTracker.SetGroupPaused(gk, false);
                MigratedJobScheduler.RegisterAllJobs(cfg);
                return (true, $"Group {gk} restarted.");
            }
            if (act == "runnow")
            {
                var grp = GetGroup(gk);
                if (grp == null) return (false, "Group not found.");
                if (!grp.Enabled) return (false, $"Group {gk} is disabled.");
                int count = 0;
                foreach (var child in grp.Children.Where(c => c.Enabled && !c.Stopped))
                {
                    var r = ExecuteProcessAction(gk, child.ProcessKey, "runnow", actor, reason);
                    if (r.Ok) count++;
                }
                return (count > 0, count > 0 ? $"Enqueued {count} enabled child process(es) in {gk}." : $"No enabled/active child processes to run in {gk}.");
            }
            return (false, "Unknown group action.");
        }

        public static (bool Ok, string Message) ExecuteProcessAction(string groupKey, string processKey, string action, string actor, string reason = "")
        {
            string gk = (groupKey ?? string.Empty).Trim().ToLowerInvariant();
            string pk = (processKey ?? string.Empty).Trim().ToLowerInvariant();
            string act = (action ?? string.Empty).Trim().ToLowerInvariant();

            if (gk == "attendance" || pk == "attendance-import")
                return (false, "Attendance Import source is missing and cannot be started or enabled.");
            if (gk == "background-ap")
                return ExecuteGroupAction("background-ap", act, actor, reason);

            var cfg = CentralConfigProvider.GetActiveConfig();
            if (act == "enable" || act == "disable")
            {
                bool en = act == "enable";
                SetProcessConfigEnabled(cfg, pk, en);
                var save = CentralConfigProvider.SaveEnvironmentConfig(cfg.EnvKey, cfg, actor, string.IsNullOrWhiteSpace(reason) ? $"Process {pk} {act}d" : reason);
                if (save.Ok) MigratedJobScheduler.RegisterAllJobs(save.Updated ?? cfg);
                return (save.Ok, save.Ok ? $"Process {pk} {(en ? "enabled" : "disabled")}." : save.Message);
            }
            if (act == "stop")
            {
                ModuleExecutionTracker.SetProcessStopped(pk, true);
                return (true, $"Process {pk} stopped.");
            }
            if (act == "pause")
            {
                ModuleExecutionTracker.SetModulePaused(pk, true);
                return (true, $"Process {pk} paused.");
            }
            if (act == "start" || act == "resume" || act == "restart")
            {
                if (ModuleExecutionTracker.IsGroupStopped(gk) || !IsGroupConfigEnabled(cfg, gk))
                    return (false, $"Cannot {act} {pk} while parent group {gk} is stopped or disabled.");
                ModuleExecutionTracker.SetProcessStopped(pk, false);
                ModuleExecutionTracker.SetModulePaused(pk, false);
                MigratedJobScheduler.RegisterAllJobs(cfg);
                return (true, $"Process {pk} {act}ed.");
            }
            if (act == "runnow")
            {
                if (!IsGroupConfigEnabled(cfg, gk) || ModuleExecutionTracker.IsGroupStopped(gk))
                    return (false, $"Cannot run {pk}: parent group {gk} is disabled or stopped.");
                if (!IsProcessConfigEnabled(cfg, pk))
                    return (false, $"Cannot run {pk}: process is disabled.");
                if (ModuleExecutionTracker.IsProcessStopped(pk))
                    return (false, $"Cannot run {pk}: process is stopped.");

                switch (pk)
                {
                    case "close-po": EnqueueOrRun(pk, () => CloseDocsService.RunScheduledPo(true), () => CloseDocsService.RunScheduledPo(true)); break;
                    case "close-pr": EnqueueOrRun(pk, () => CloseDocsService.RunScheduledPr(true), () => CloseDocsService.RunScheduledPr(true)); break;
                    case "close-str": EnqueueOrRun(pk, () => CloseDocsService.RunScheduledStr(true), () => CloseDocsService.RunScheduledStr(true)); break;
                    case "po-close-alert": EnqueueOrRun(pk, () => CloseDocsService.RunPoCloseAlerts(true), () => CloseDocsService.RunPoCloseAlerts(true)); break;
                    case "price-update":
                        EnqueueOrRun("price-update", () => BulkPriceUpdateService.RunCycle(true), () => BulkPriceUpdateService.RunCycle(true)); break;
                    case "mrp-run-1": EnqueueOrRun(pk, () => MrpRunService.RunMrp1(true), () => MrpRunService.RunMrp1(true)); break;
                    case "mrp-run-2": EnqueueOrRun(pk, () => MrpRunService.RunMrp2(true), () => MrpRunService.RunMrp2(true)); break;
                    case "ls-pos-invoice": EnqueueOrRun(pk, () => LsPosSyncService.RunInvoices(true), () => LsPosSyncService.RunInvoices(true)); break;
                    case "ls-pos-credit-note": EnqueueOrRun(pk, () => LsPosSyncService.RunCreditNotes(true), () => LsPosSyncService.RunCreditNotes(true)); break;
                    default: return (false, $"Unknown process key: {pk}");
                }
                return (true, $"Enqueued {pk} for immediate execution.");
            }
            return (false, "Unknown process action.");
        }

        private static bool IsGroupConfigEnabled(EnvironmentConfigDto cfg, string gk)
        {
            switch (gk)
            {
                case "close-documents": return cfg?.CloseDocs?.GroupEnabled ?? true;
                case "price-update": return (cfg?.BulkPrice?.GroupEnabled ?? true) && (cfg?.BulkPrice?.Enabled ?? true);
                case "mrp": return cfg?.Mrp?.GroupEnabled ?? true;
                case "ls-pos": return (cfg?.LsPos?.GroupEnabled ?? true) && (cfg?.LsPos?.Enabled ?? true);
                default: return false;
            }
        }

        private static void SetGroupConfigEnabled(EnvironmentConfigDto cfg, string gk, bool en)
        {
            switch (gk)
            {
                case "close-documents": cfg.CloseDocs.GroupEnabled = en; break;
                case "price-update": cfg.BulkPrice.GroupEnabled = en; cfg.BulkPrice.Enabled = en; break;
                case "mrp": cfg.Mrp.GroupEnabled = en; break;
                case "ls-pos": cfg.LsPos.GroupEnabled = en; cfg.LsPos.Enabled = en; break;
            }
        }

        private static bool IsProcessConfigEnabled(EnvironmentConfigDto cfg, string pk)
        {
            switch (pk)
            {
                case "close-po": return cfg?.CloseDocs?.PoEnabled ?? true;
                case "close-pr": return cfg?.CloseDocs?.PrEnabled ?? true;
                case "close-str": return cfg?.CloseDocs?.StrEnabled ?? true;
                case "po-close-alert": return cfg?.CloseDocs?.EnablePoCloseAlert ?? true;
                case "price-update": return (cfg?.BulkPrice?.GroupEnabled ?? true) && (cfg?.BulkPrice?.Enabled ?? true);
                case "mrp-run-1": return cfg?.Mrp?.Run1Enabled ?? true;
                case "mrp-run-2": return cfg?.Mrp?.Run2Enabled ?? true;
                case "ls-pos-invoice": return cfg?.LsPos?.InvoicesEnabled ?? true;
                case "ls-pos-credit-note": return cfg?.LsPos?.CreditNotesEnabled ?? true;
                default: return false;
            }
        }

        private static void SetProcessConfigEnabled(EnvironmentConfigDto cfg, string pk, bool en)
        {
            switch (pk)
            {
                case "close-po": cfg.CloseDocs.PoEnabled = en; break;
                case "close-pr": cfg.CloseDocs.PrEnabled = en; break;
                case "close-str": cfg.CloseDocs.StrEnabled = en; break;
                case "po-close-alert": cfg.CloseDocs.EnablePoCloseAlert = en; break;
                case "price-update": cfg.BulkPrice.Enabled = en; break;
                case "mrp-run-1": cfg.Mrp.Run1Enabled = en; break;
                case "mrp-run-2": cfg.Mrp.Run2Enabled = en; break;
                case "ls-pos-invoice": cfg.LsPos.InvoicesEnabled = en; break;
                case "ls-pos-credit-note": cfg.LsPos.CreditNotesEnabled = en; break;
            }
        }

        public static List<string> ReadProcessLogs(string logArea, int maxLines = 100)
        {
            var res = SearchProcessLogs(new ProcessLogQuery { LogArea = logArea, Page = 1, PageSize = maxLines });
            return res.Entries.Select(e => e.RawLine).ToList();
        }

        public sealed class ProcessLogQuery
        {
            public string GroupKey { get; set; } = string.Empty;
            public string ProcessKey { get; set; } = string.Empty;
            public string LogArea { get; set; } = string.Empty;
            public string Level { get; set; } = string.Empty;
            public bool ErrorsOnly { get; set; }
            public string MethodOrStage { get; set; } = string.Empty;
            public string ExecutionId { get; set; } = string.Empty;
            public string JobId { get; set; } = string.Empty;
            public string TenantOrCompany { get; set; } = string.Empty;
            public string Environment { get; set; } = string.Empty;
            public string RecordId { get; set; } = string.Empty;
            public string Keyword { get; set; } = string.Empty;
            public DateTime? FromUtc { get; set; }
            public DateTime? ToUtc { get; set; }
            public bool SortAsc { get; set; }
            public int Page { get; set; } = 1;
            public int PageSize { get; set; } = 50;
        }

        public sealed class ProcessLogEntryDto
        {
            public long LineNumber { get; set; }
            public string Timestamp { get; set; } = string.Empty;
            public string Level { get; set; } = string.Empty;
            public string Process { get; set; } = string.Empty;
            public string Method { get; set; } = string.Empty;
            public string ExecutionId { get; set; } = string.Empty;
            public string HangfireJobId { get; set; } = string.Empty;
            public string Tenant { get; set; } = string.Empty;
            public string Company { get; set; } = string.Empty;
            public string Stage { get; set; } = string.Empty;
            public string RecordId { get; set; } = string.Empty;
            public string Message { get; set; } = string.Empty;
            public string RawLine { get; set; } = string.Empty;
            public string FileName { get; set; } = string.Empty;
        }

        public sealed class ProcessLogSearchResult
        {
            public bool Ok { get; set; }
            public string Error { get; set; } = string.Empty;
            public string Area { get; set; } = string.Empty;
            public string LogRoot { get; set; } = string.Empty;
            public int Total { get; set; }
            public int Page { get; set; }
            public int PageSize { get; set; }
            public string LatestTimestamp { get; set; } = string.Empty;
            public List<ProcessLogEntryDto> Entries { get; set; } = new List<ProcessLogEntryDto>();
        }

        public static string ResolveLogArea(string groupKey, string processKey)
        {
            string k = (!string.IsNullOrWhiteSpace(processKey) ? processKey : groupKey ?? string.Empty).Trim().ToLowerInvariant();
            if (k.StartsWith("close") || k == "po-close-alert") return "CloseDocs";
            if (k.StartsWith("price") || k == "bulk-price") return "BulkPrice";
            if (k.StartsWith("mrp")) return "MRP";
            if (k.StartsWith("ls-pos")) return "LsPos";
            if (k.StartsWith("background-ap")) return "APInvoiceSync";
            return k;
        }

        public sealed class LogDateInfoDto
        {
            public string Year { get; set; } = string.Empty;
            public string Month { get; set; } = string.Empty;
            public string Date { get; set; } = string.Empty;
            public bool HasErrorLog { get; set; }
            public long SizeBytes { get; set; }
        }

        public static List<LogDateInfoDto> GetAvailableLogDates(string groupKey, string processKey)
        {
            string area = ResolveLogArea(groupKey, processKey);
            string areaDir = Path.Combine(TenXLogger.GetEffectiveLogRoot(), area);
            var map = new Dictionary<string, LogDateInfoDto>(StringComparer.OrdinalIgnoreCase);
            if (!Directory.Exists(areaDir)) return new List<LogDateInfoDto>();

            try
            {
                foreach (string file in Directory.EnumerateFiles(areaDir, "*.log", SearchOption.AllDirectories))
                {
                    string name = Path.GetFileNameWithoutExtension(file) ?? string.Empty;
                    if (name.Length < 10) continue;
                    string datePart = name.Substring(0, 10);
                    if (!DateTime.TryParseExact(datePart, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _))
                        continue;

                    bool isErr = name.IndexOf("-error", StringComparison.OrdinalIgnoreCase) >= 0;
                    long len = 0;
                    try { len = new FileInfo(file).Length; } catch { }
                    if (!map.TryGetValue(datePart, out var dto))
                    {
                        dto = new LogDateInfoDto
                        {
                            Year = datePart.Substring(0, 4),
                            Month = datePart.Substring(5, 2),
                            Date = datePart
                        };
                        map[datePart] = dto;
                    }
                    if (isErr) dto.HasErrorLog = true;
                    dto.SizeBytes += len;
                }
            }
            catch { }

            return map.Values.OrderByDescending(x => x.Date, StringComparer.Ordinal).ToList();
        }

        private static List<(string Path, string Name)> ResolveTargetLogFiles(string logRoot, string area, ProcessLogQuery q)
        {
            string areaDir = Path.Combine(logRoot, area);
            if (Directory.Exists(areaDir) &&
                (string.Equals(area, "CloseDocs", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(area, "BulkPrice", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(area, "MRP", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(area, "LsPos", StringComparison.OrdinalIgnoreCase)))
            {
                DateTime? fromDate = q.FromUtc?.Date;
                DateTime? toDate = q.ToUtc?.Date;
                var candidates = new List<(string DateKey, string Path, string Name)>();
                foreach (string file in Directory.EnumerateFiles(areaDir, "*.log", SearchOption.AllDirectories))
                {
                    string name = Path.GetFileName(file);
                    string stem = Path.GetFileNameWithoutExtension(file) ?? string.Empty;
                    bool isErrFile = stem.IndexOf("-error", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (q.ErrorsOnly && !isErrFile) continue;
                    if (!q.ErrorsOnly && isErrFile) continue;

                    if (stem.Length >= 10 && DateTime.TryParseExact(stem.Substring(0, 10), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out DateTime fileDate))
                    {
                        if (fromDate.HasValue && fileDate.Date < fromDate.Value) continue;
                        if (toDate.HasValue && fileDate.Date > toDate.Value) continue;
                        candidates.Add((stem.Substring(0, 10), file, name));
                    }
                }

                var ordered = candidates.OrderByDescending(x => x.DateKey, StringComparer.Ordinal)
                    .ThenByDescending(x => x.Name, StringComparer.Ordinal);
                return (fromDate.HasValue || toDate.HasValue ? ordered : ordered.Take(10))
                    .Select(x => (x.Path, x.Name))
                    .ToList();
            }

            return BackgroundApMonitoringService.ListPermittedLogFiles()
                .Where(f => string.Equals(Path.GetExtension(Convert.ToString(f["name"])), ".log", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => Convert.ToString(f["lastModifiedUtc"]))
                .Take(10)
                .Select(f => (Convert.ToString(f["path"]), Convert.ToString(f["name"])))
                .ToList();
        }

        public static ProcessLogSearchResult SearchProcessLogs(ProcessLogQuery q)
        {
            var res = new ProcessLogSearchResult { Ok = true, Page = Math.Max(1, q?.Page ?? 1), PageSize = Math.Max(10, Math.Min(500, q?.PageSize ?? 50)) };
            if (q == null) return res;

            string area = !string.IsNullOrWhiteSpace(q.LogArea) ? q.LogArea : ResolveLogArea(q.GroupKey, q.ProcessKey);
            res.Area = area;
            res.LogRoot = TenXLogger.GetEffectiveLogRoot();

            try
            {
                var files = ResolveTargetLogFiles(res.LogRoot, area, q);

                var allMatched = new List<ProcessLogEntryDto>();
                var seenRaw = new HashSet<string>(StringComparer.Ordinal);
                foreach (var f in files)
                {
                    string fullPath = f.Path;
                    string fileName = f.Name;
                    var parsedList = BackgroundApMonitoringService.ReadLogEntries(fullPath, 4000);
                    foreach (var p in parsedList)
                    {
                        // Strict process-wise area isolation
                        if (!string.IsNullOrWhiteSpace(area))
                        {
                            bool areaMatch = string.Equals(p.Area, area, StringComparison.OrdinalIgnoreCase)
                                || (!string.IsNullOrEmpty(p.RawLine) && p.RawLine.IndexOf($"| {area} |", StringComparison.OrdinalIgnoreCase) >= 0);
                            if (!areaMatch) continue;
                        }

                        if (!string.IsNullOrWhiteSpace(q.Level) && !string.Equals(p.Level, q.Level.Trim(), StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (q.ErrorsOnly && !string.Equals(p.Level, "ERROR", StringComparison.OrdinalIgnoreCase) && !string.Equals(p.Level, "CRITICAL", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (!string.IsNullOrWhiteSpace(q.MethodOrStage) && (p.Step ?? string.Empty).IndexOf(q.MethodOrStage.Trim(), StringComparison.OrdinalIgnoreCase) < 0)
                            continue;
                        if (!string.IsNullOrWhiteSpace(q.ExecutionId) && (p.RunId ?? string.Empty).IndexOf(q.ExecutionId.Trim(), StringComparison.OrdinalIgnoreCase) < 0)
                            continue;
                        if (!string.IsNullOrWhiteSpace(q.TenantOrCompany))
                        {
                            string tc = q.TenantOrCompany.Trim();
                            bool hitTc = (p.Tenant ?? "").IndexOf(tc, StringComparison.OrdinalIgnoreCase) >= 0
                                || (p.Database ?? "").IndexOf(tc, StringComparison.OrdinalIgnoreCase) >= 0
                                || (p.DocRef ?? "").IndexOf(tc, StringComparison.OrdinalIgnoreCase) >= 0
                                || (p.TxId ?? "").IndexOf(tc, StringComparison.OrdinalIgnoreCase) >= 0;
                            if (!hitTc) continue;
                        }
                        if (!string.IsNullOrWhiteSpace(q.Environment) && (p.RawLine ?? string.Empty).IndexOf(q.Environment.Trim(), StringComparison.OrdinalIgnoreCase) < 0)
                            continue;
                        if (!string.IsNullOrWhiteSpace(q.RecordId) && (p.RawLine ?? string.Empty).IndexOf(q.RecordId.Trim(), StringComparison.OrdinalIgnoreCase) < 0)
                            continue;
                        if (!string.IsNullOrWhiteSpace(q.Keyword) && (p.RawLine ?? string.Empty).IndexOf(q.Keyword.Trim(), StringComparison.OrdinalIgnoreCase) < 0)
                            continue;
                        if (q.FromUtc.HasValue && p.ParsedTimestamp.HasValue && p.ParsedTimestamp.Value < q.FromUtc.Value)
                            continue;
                        if (q.ToUtc.HasValue && p.ParsedTimestamp.HasValue && p.ParsedTimestamp.Value > q.ToUtc.Value)
                            continue;

                        if (!string.IsNullOrEmpty(p.RawLine) && !seenRaw.Add(p.RawLine))
                            continue;

                        allMatched.Add(new ProcessLogEntryDto
                        {
                            LineNumber = p.LineNumber,
                            Timestamp = p.Timestamp ?? string.Empty,
                            Level = p.Level ?? string.Empty,
                            Process = !string.IsNullOrWhiteSpace(q.ProcessKey) ? q.ProcessKey : (p.Area ?? area),
                            Method = p.Step ?? string.Empty,
                            ExecutionId = p.RunId ?? string.Empty,
                            HangfireJobId = q.JobId ?? string.Empty,
                            Tenant = !string.IsNullOrWhiteSpace(p.Tenant) ? p.Tenant : (p.DocRef ?? "-"),
                            Company = !string.IsNullOrWhiteSpace(p.Database) ? p.Database : (p.TxId ?? "-"),
                            Stage = p.Step ?? string.Empty,
                            RecordId = p.DocRef ?? "-",
                            Message = TenXLogger.Redact(p.Message ?? p.RawLine ?? string.Empty),
                            RawLine = TenXLogger.Redact(p.RawLine ?? string.Empty),
                            FileName = fileName ?? string.Empty
                        });
                    }
                }

                var ordered = q.SortAsc
                    ? allMatched.OrderBy(x => x.Timestamp).ThenBy(x => x.LineNumber).ToList()
                    : allMatched.OrderByDescending(x => x.Timestamp).ThenByDescending(x => x.LineNumber).ToList();

                res.Total = ordered.Count;
                res.LatestTimestamp = ordered.FirstOrDefault()?.Timestamp ?? string.Empty;
                res.Entries = ordered.Skip((res.Page - 1) * res.PageSize).Take(res.PageSize).ToList();
            }
            catch (Exception ex)
            {
                res.Ok = false;
                res.Error = TenXLogger.Redact(ex.Message);
            }
            return res;
        }

        public sealed class PostingLogEntryDto
        {
            public string Timestamp { get; set; } = string.Empty;
            public string Process { get; set; } = string.Empty;
            public string PostingType { get; set; } = string.Empty;
            public string ExecutionId { get; set; } = string.Empty;
            public string JobId { get; set; } = string.Empty;
            public string Method { get; set; } = string.Empty;
            public string SourceId { get; set; } = string.Empty;
            public string DocumentNumber { get; set; } = string.Empty;
            public string SapObjectType { get; set; } = string.Empty;
            public string SapDocEntry { get; set; } = string.Empty;
            public string SapDocNum { get; set; } = string.Empty;
            public string Tenant { get; set; } = string.Empty;
            public string Company { get; set; } = string.Empty;
            public string Environment { get; set; } = string.Empty;
            public string Status { get; set; } = string.Empty;
            public int Attempt { get; set; }
            public string Response { get; set; } = string.Empty;
            public string Error { get; set; } = string.Empty;
            public string ExceptionDetail { get; set; } = string.Empty;
            public string RecoveryStatus { get; set; } = string.Empty;
            public long DurationMs { get; set; }
            public string SourceKind { get; set; } = string.Empty;
        }

        public sealed class PostingLogResult
        {
            public bool Ok { get; set; }
            public string Error { get; set; } = string.Empty;
            public string Area { get; set; } = string.Empty;
            public string LogRoot { get; set; } = string.Empty;
            public int Total { get; set; }
            public int ErrorCount { get; set; }
            public int Page { get; set; }
            public int PageSize { get; set; }
            public string LatestTimestamp { get; set; } = string.Empty;
            public string LastCheckedUtc { get; set; } = string.Empty;
            public List<PostingLogEntryDto> Entries { get; set; } = new List<PostingLogEntryDto>();
        }

        private static string ResolveSapObjectType(string docType, string area)
        {
            string dt = (docType ?? string.Empty).Trim().ToUpperInvariant();
            if (dt == "PO") return "22";
            if (dt == "PR") return "1470000113";
            if (dt == "STR") return "ME_OSTR";
            if (dt == "INV" || dt == "AR_INVOICE") return "13";
            if (dt == "CRN" || dt == "AR_CREDIT") return "14";
            if (string.Equals(area, "BulkPrice", StringComparison.OrdinalIgnoreCase)) return "4";
            if (string.Equals(area, "MRP", StringComparison.OrdinalIgnoreCase)) return "ME_MRP";
            return "-";
        }

        private static bool IsPostingErrorStatus(string status, string level = null)
        {
            string s = (status ?? string.Empty).Trim().ToUpperInvariant();
            if (s == "FAILED" || s == "ERROR" || s == "UNCERTAIN" || s == "RECONCILIATION_REQUIRED" || s == "RETRYING" || s == "CRITICAL")
                return true;
            string l = (level ?? string.Empty).Trim().ToUpperInvariant();
            return l == "ERROR" || l == "CRITICAL";
        }

        public static PostingLogResult GetPostingLogs(string groupKey, string processKey, bool errorsOnly = false,
            string executionId = "", string status = "", string query = "", string fromDate = "", string toDate = "",
            int page = 1, int pageSize = 50)
        {
            int p = Math.Max(1, page);
            int ps = Math.Max(10, Math.Min(200, pageSize));
            string area = ResolveLogArea(groupKey, processKey);
            var res = new PostingLogResult
            {
                Ok = true,
                Area = area,
                LogRoot = TenXLogger.GetEffectiveLogRoot(),
                Page = p,
                PageSize = ps,
                LastCheckedUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss")
            };

            try
            {
                DateTime? fromDt = DateTime.TryParse(fromDate, out DateTime fd) ? fd.Date : (DateTime?)null;
                DateTime? toDt = DateTime.TryParse(toDate, out DateTime td) ? td.Date.AddDays(1).AddSeconds(-1) : (DateTime?)null;

                string modFilter = !string.IsNullOrWhiteSpace(processKey) ? processKey : groupKey;
                var trackerRows = ModuleExecutionTracker.QueryHistory(
                    module: modFilter,
                    status: string.IsNullOrWhiteSpace(status) ? null : status,
                    fromUtc: fromDt,
                    toUtc: toDt,
                    maxRows: 500,
                    executionId: string.IsNullOrWhiteSpace(executionId) ? null : executionId)
                    .Where(x => x.EntryKind == "DOCUMENT" || x.EntryKind == "METHOD")
                    .ToList();

                var logSearch = SearchProcessLogs(new ProcessLogQuery
                {
                    GroupKey = groupKey ?? string.Empty,
                    ProcessKey = processKey ?? string.Empty,
                    LogArea = area,
                    ErrorsOnly = errorsOnly,
                    ExecutionId = executionId ?? string.Empty,
                    Keyword = query ?? string.Empty,
                    FromUtc = fromDt,
                    ToUtc = toDt,
                    Page = 1,
                    PageSize = 500
                });

                var logByExec = logSearch.Entries
                    .Where(l => !string.IsNullOrWhiteSpace(l.ExecutionId))
                    .GroupBy(l => l.ExecutionId, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

                var entries = new List<PostingLogEntryDto>();
                var representedExecs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var r in trackerRows)
                {
                    if (!string.IsNullOrWhiteSpace(r.ExecutionId)) representedExecs.Add(r.ExecutionId);
                    string recStatus = !string.IsNullOrWhiteSpace(r.Status) ? r.Status : "UNKNOWN";
                    if (errorsOnly && !IsPostingErrorStatus(recStatus) && string.IsNullOrWhiteSpace(r.ErrorDetails))
                        continue;

                    string exDetail = string.Empty;
                    if (!string.IsNullOrWhiteSpace(r.ExecutionId) && logByExec.TryGetValue(r.ExecutionId, out var linked))
                    {
                        var errLine = linked.FirstOrDefault(x =>
                            (!string.IsNullOrWhiteSpace(r.DocumentNumber) && (x.RawLine ?? "").IndexOf(r.DocumentNumber, StringComparison.OrdinalIgnoreCase) >= 0)
                            || IsPostingErrorStatus(null, x.Level));
                        if (errLine != null) exDetail = errLine.RawLine;
                    }

                    var dto = new PostingLogEntryDto
                    {
                        Timestamp = r.StartUtc.ToString("yyyy-MM-dd HH:mm:ss.fff"),
                        Process = !string.IsNullOrWhiteSpace(r.ProcessKey) ? r.ProcessKey : area,
                        PostingType = !string.IsNullOrWhiteSpace(r.DocumentType) ? r.DocumentType : (r.EntryKind == "METHOD" ? "METHOD" : r.Module),
                        ExecutionId = r.ExecutionId ?? string.Empty,
                        JobId = r.JobId ?? string.Empty,
                        Method = !string.IsNullOrWhiteSpace(r.MethodName) ? r.MethodName : r.Module,
                        SourceId = !string.IsNullOrWhiteSpace(r.DocumentNumber) ? r.DocumentNumber : r.SapDocEntry,
                        DocumentNumber = r.DocumentNumber ?? string.Empty,
                        SapObjectType = ResolveSapObjectType(r.DocumentType, area),
                        SapDocEntry = r.SapDocEntry ?? string.Empty,
                        SapDocNum = r.SapDocNum ?? string.Empty,
                        Tenant = r.TenantId ?? string.Empty,
                        Company = r.CompanyDb ?? string.Empty,
                        Environment = CentralConfigProvider.GetLoadedConfigIfAvailable()?.EnvKey ?? string.Empty,
                        Status = recStatus,
                        Attempt = r.AttemptCount > 0 ? r.AttemptCount : 1,
                        Response = TenXLogger.Redact(r.SapResponse ?? string.Empty),
                        Error = TenXLogger.Redact(r.ErrorDetails ?? string.Empty),
                        ExceptionDetail = exDetail,
                        RecoveryStatus = r.RecoveryStatus ?? string.Empty,
                        DurationMs = r.DurationMs,
                        SourceKind = r.EntryKind ?? "DOCUMENT"
                    };

                    if (!string.IsNullOrWhiteSpace(query))
                    {
                        string hay = $"{dto.ExecutionId} {dto.Method} {dto.DocumentNumber} {dto.SapDocEntry} {dto.SapDocNum} {dto.Tenant} {dto.Company} {dto.Response} {dto.Error}";
                        if (hay.IndexOf(query.Trim(), StringComparison.OrdinalIgnoreCase) < 0) continue;
                    }

                    entries.Add(dto);
                }

                // Include C:\10XLogs entries whose ExecutionId wasn't already covered by tracker rows
                foreach (var l in logSearch.Entries)
                {
                    if (!string.IsNullOrWhiteSpace(l.ExecutionId) && representedExecs.Contains(l.ExecutionId) && trackerRows.Any(t => string.Equals(t.ExecutionId, l.ExecutionId, StringComparison.OrdinalIgnoreCase)))
                        continue;

                    string derivedStatus = IsPostingErrorStatus(null, l.Level)
                        ? "FAILED"
                        : ((l.Method ?? "").IndexOf("DONE", StringComparison.OrdinalIgnoreCase) >= 0 || (l.Method ?? "").IndexOf("OK", StringComparison.OrdinalIgnoreCase) >= 0 ? "SUCCESS" : "PROCESSING");

                    if (!string.IsNullOrWhiteSpace(status) && !string.Equals(derivedStatus, status.Trim(), StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (errorsOnly && !IsPostingErrorStatus(derivedStatus, l.Level))
                        continue;

                    entries.Add(new PostingLogEntryDto
                    {
                        Timestamp = l.Timestamp,
                        Process = l.Process,
                        PostingType = l.Stage,
                        ExecutionId = l.ExecutionId,
                        JobId = l.HangfireJobId,
                        Method = l.Method,
                        SourceId = l.RecordId,
                        DocumentNumber = l.RecordId,
                        SapObjectType = ResolveSapObjectType(string.Empty, area),
                        Tenant = l.Tenant,
                        Company = l.Company,
                        Status = derivedStatus,
                        Attempt = 1,
                        Response = IsPostingErrorStatus(null, l.Level) ? string.Empty : l.Message,
                        Error = IsPostingErrorStatus(null, l.Level) ? l.Message : string.Empty,
                        ExceptionDetail = l.RawLine,
                        SourceKind = "FILE_LOG"
                    });
                }

                var ordered = entries.OrderByDescending(x => x.Timestamp, StringComparer.Ordinal).ToList();
                res.Total = ordered.Count;
                res.ErrorCount = ordered.Count(x => IsPostingErrorStatus(x.Status) || !string.IsNullOrWhiteSpace(x.Error));
                res.LatestTimestamp = ordered.FirstOrDefault()?.Timestamp ?? string.Empty;
                res.Entries = ordered.Skip((p - 1) * ps).Take(ps).ToList();
            }
            catch (Exception ex)
            {
                res.Ok = false;
                res.Error = TenXLogger.Redact(ex.Message);
            }

            return res;
        }
    }
}
