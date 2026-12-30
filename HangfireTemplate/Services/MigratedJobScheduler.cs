using System;
using System.Globalization;
using System.Threading;
using Hangfire;
using HangfireTemplate.Models;

namespace HangfireTemplate.Services
{
    public static class MigratedJobScheduler
    {
        // Test hook: (jobId, cron, tzId, enabled)
        internal static Action<string, string, string, bool> RegisterJobOverride;
        private static int _pollersStarted = 0;

        public static bool PollerActive { get; private set; }
        public static DateTime? LastPollUtc { get; private set; }

        public static void StartContinuousPollers()
        {
            if (Interlocked.CompareExchange(ref _pollersStarted, 1, 0) != 0) return;
            PollerActive = true;
            var t = new Thread(() =>
            {
                DateTime lastBp = DateTime.MinValue;
                DateTime lastLsInv = DateTime.MinValue;
                DateTime lastLsCrn = DateTime.MinValue;
                while (!HangfireAppLifecycleManager.ShutdownToken.IsCancellationRequested)
                {
                    LastPollUtc = DateTime.UtcNow;
                    try
                    {
                        var cfg = CentralConfigProvider.GetActiveConfig();
                        var now = DateTime.UtcNow;
                        var bp = cfg?.BulkPrice ?? new BulkPriceSettings();
                        var ls = cfg?.LsPos ?? new LsPosSettings();

                        int bpSec = Math.Max(10, Math.Min(300, bp.PollIntervalSeconds));
                        int invSec = Math.Max(10, Math.Min(300, ls.InvoicePollIntervalSeconds > 0 ? ls.InvoicePollIntervalSeconds : ls.PollIntervalSeconds));
                        int crnSec = Math.Max(10, Math.Min(300, ls.CreditNotePollIntervalSeconds > 0 ? ls.CreditNotePollIntervalSeconds : ls.PollIntervalSeconds));

                        if (bp.GroupEnabled && bp.Enabled && !ModuleExecutionTracker.IsGroupStopped("price-update") && !ModuleExecutionTracker.IsGroupPaused("price-update") && !ModuleExecutionTracker.IsModulePaused("BULK_PRICE") && (now - lastBp).TotalSeconds >= bpSec)
                        {
                            lastBp = now;
                            BackgroundJob.Enqueue(() => BulkPriceUpdateService.RunCycle(false));
                        }
                        if (ModuleExecutionTracker.IsEffectiveProcessActive("ls-pos", "ls-pos-invoice", "LS_POS_INV", ls.GroupEnabled && ls.Enabled, ls.InvoicesEnabled) && (now - lastLsInv).TotalSeconds >= invSec)
                        {
                            lastLsInv = now;
                            BackgroundJob.Enqueue(() => LsPosSyncService.RunInvoices(false));
                        }
                        if (ModuleExecutionTracker.IsEffectiveProcessActive("ls-pos", "ls-pos-credit-note", "LS_POS_CRN", ls.GroupEnabled && ls.Enabled, ls.CreditNotesEnabled) && (now - lastLsCrn).TotalSeconds >= crnSec)
                        {
                            lastLsCrn = now;
                            BackgroundJob.Enqueue(() => LsPosSyncService.RunCreditNotes(false));
                        }
                    }
                    catch (Exception ex)
                    {
                        TenXLogger.Warn("Hangfire", "-", "-", "-", "CONTINUOUS_POLLER_ERR", ex.Message);
                    }
                    HangfireAppLifecycleManager.ShutdownToken.WaitHandle.WaitOne(5000);
                }
                PollerActive = false;
            })
            {
                IsBackground = true,
                Name = "MigratedContinuousPoller"
            };
            t.Start();
        }

        public static TimeZoneInfo ResolveBusinessTimeZone(string timeZoneId)
        {
            if (!string.IsNullOrWhiteSpace(timeZoneId))
            {
                try { return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId.Trim()); }
                catch { }
            }
            return TimeZoneInfo.Local;
        }

        public static string TimeHHmmToDailyCron(string hhmm, string fallbackHHmm)
        {
            string val = !string.IsNullOrWhiteSpace(hhmm) ? hhmm.Trim() : fallbackHHmm;
            if (DateTime.TryParseExact(val, new[] { "HH:mm", "H:mm" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime dt))
                return $"{dt.Minute} {dt.Hour} * * *";
            if (DateTime.TryParseExact(fallbackHHmm, new[] { "HH:mm", "H:mm" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime fb))
                return $"{fb.Minute} {fb.Hour} * * *";
            return "0 6 * * *";
        }

        public static void RegisterAllJobs(EnvironmentConfigDto cfg)
        {
            if (cfg == null) return;
            var tz = ResolveBusinessTimeZone(cfg.BusinessTimeZoneId);

            var cd = cfg.CloseDocs ?? new CloseDocsSettings();
            SyncJob("close-po-morning", cd.GroupEnabled && cd.PoEnabled, TimeHHmmToDailyCron(cd.PoTimeHHmm, "05:30"), tz,
                () => CloseDocsService.RunScheduledPo(false));
            SyncJob("close-pr-morning", cd.GroupEnabled && cd.PrEnabled, TimeHHmmToDailyCron(cd.PrTimeHHmm, "05:35"), tz,
                () => CloseDocsService.RunScheduledPr(false));
            SyncJob("close-str-morning", cd.GroupEnabled && cd.StrEnabled, TimeHHmmToDailyCron(cd.StrTimeHHmm, "05:40"), tz,
                () => CloseDocsService.RunScheduledStr(false));

            var bp = cfg.BulkPrice ?? new BulkPriceSettings();
            SyncJob("bulk-price-update", bp.GroupEnabled && bp.Enabled, Cron.Minutely(), tz,
                () => BulkPriceUpdateService.RunCycle(false));

            var mrp = cfg.Mrp ?? new MrpSettings();
            SyncJob("mrp-run-1", mrp.GroupEnabled && mrp.Run1Enabled, TimeHHmmToDailyCron(mrp.Run1TimeHHmm, "06:00"), tz,
                () => MrpRunService.RunMrp1(false));
            SyncJob("mrp-run-2", mrp.GroupEnabled && mrp.Run2Enabled, TimeHHmmToDailyCron(mrp.Run2TimeHHmm, "07:00"), tz,
                () => MrpRunService.RunMrp2(false));

            var ls = cfg.LsPos ?? new LsPosSettings();
            SyncJob("ls-pos-ar-invoice", ls.GroupEnabled && ls.Enabled && ls.InvoicesEnabled, Cron.Minutely(), tz,
                () => LsPosSyncService.RunInvoices(false));
            SyncJob("ls-pos-ar-credit-note", ls.GroupEnabled && ls.Enabled && ls.CreditNotesEnabled, Cron.Minutely(), tz,
                () => LsPosSyncService.RunCreditNotes(false));
        }

        private static void SyncJob(string jobId, bool enabled, string cron, TimeZoneInfo tz, System.Linq.Expressions.Expression<Action> methodCall)
        {
            if (RegisterJobOverride != null)
            {
                RegisterJobOverride(jobId, cron, tz.Id, enabled);
                return;
            }
            try
            {
                if (enabled)
                {
                    RecurringJob.AddOrUpdate(jobId, methodCall, cron, new RecurringJobOptions { TimeZone = tz });
                }
                else
                {
                    RecurringJob.RemoveIfExists(jobId);
                }
            }
            catch (Exception ex)
            {
                TenXLogger.Error("Hangfire", "-", "-", "-", "MIGRATED_JOB_REG_FAIL", $"Job={jobId}: {ex.Message}", ex);
            }
        }
    }
}
