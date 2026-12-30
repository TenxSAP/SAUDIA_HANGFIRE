using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using HangfireTemplate.Config;
using HangfireTemplate.Models;
using Newtonsoft.Json;

namespace HangfireTemplate.Services
{
    public static class CloseDocsService
    {
        public sealed class CloseCandidate
        {
            public int DocEntry { get; set; }
            public string DocNum { get; set; } = string.Empty;
            public string DocType { get; set; } = string.Empty; // PO | PR | STR
        }

        // Test hook: (tenant, docType) => list of open docs to close
        internal static Func<TenantContext, string, List<CloseCandidate>> QueryCandidatesOverride;

        [Hangfire.Queue("scheduled")]
        [Hangfire.DisableConcurrentExecution(timeoutInSeconds: 1800)]
        public static string RunScheduledPo(bool manualTrigger = false) => RunDocType("PO", "close-po-morning", manualTrigger);

        [Hangfire.Queue("scheduled")]
        [Hangfire.DisableConcurrentExecution(timeoutInSeconds: 1800)]
        public static string RunScheduledPr(bool manualTrigger = false) => RunDocType("PR", "close-pr-morning", manualTrigger);

        [Hangfire.Queue("scheduled")]
        [Hangfire.DisableConcurrentExecution(timeoutInSeconds: 1800)]
        public static string RunScheduledStr(bool manualTrigger = false) => RunDocType("STR", "close-str-morning", manualTrigger);

        [Hangfire.Queue("scheduled")]
        [Hangfire.DisableConcurrentExecution(timeoutInSeconds: 600)]
        public static string RunPoCloseAlerts(bool manualTrigger = false)
        {
            var envCfg = CentralConfigProvider.GetActiveConfig();
            var cd = envCfg?.CloseDocs ?? new CloseDocsSettings();
            if (!manualTrigger && !ModuleExecutionTracker.IsEffectiveProcessActive("close-documents", "po-close-alert", "PO_CLOSE_ALERT", cd.GroupEnabled, cd.EnablePoCloseAlert))
                return "po-close-alert: inactive";
            var tenants = ModuleExecutionTracker.GetEnabledTenants();
            foreach (var tenant in tenants)
            {
                string cookie = string.Empty;
                TryLogPoCloseAlerts(tenant, cd.PoAlertDaysOffset, ref cookie, "ALERT-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"));
            }
            return $"po-close-alert: checked {tenants.Count} tenant(s)";
        }

        private static string RunDocType(string docType, string jobId, bool manualTrigger)
        {
            string moduleKey = "CLOSE_" + docType;
            string procKey = "close-" + docType.ToLowerInvariant();
            var envCfg = CentralConfigProvider.GetActiveConfig();
            var cd = envCfg?.CloseDocs ?? new CloseDocsSettings();
            bool procCfgEn = docType == "PO" ? cd.PoEnabled : (docType == "PR" ? cd.PrEnabled : cd.StrEnabled);

            if (!manualTrigger && !ModuleExecutionTracker.IsEffectiveProcessActive("close-documents", procKey, moduleKey, cd.GroupEnabled, procCfgEn))
                return $"{procKey}: inactive/paused";

            string bizDate = GetBusinessDateYmd(envCfg?.BusinessTimeZoneId);
            var tenants = ModuleExecutionTracker.GetEnabledTenants();
            if (tenants.Count == 0) return $"{moduleKey}: no enabled tenants";

            int totalClosed = 0, totalErrors = 0;
            foreach (var tenant in tenants)
            {
                if (!manualTrigger && ModuleExecutionTracker.HasCompletedDailyOccurrence(jobId, tenant.Id, bizDate))
                    continue;

                string execId = $"{moduleKey}-{tenant.Id}-{DateTime.UtcNow:yyyyMMddHHmmss}";
                if (!ModuleExecutionTracker.TryAcquireLock(moduleKey, tenant.Id, execId, TimeSpan.FromMinutes(30)))
                    continue;

                DateTime jobStart = DateTime.UtcNow;
                ModuleExecutionTracker.MarkJobStarted(procKey, $"Close {docType}", tenant.Id, execId, 1);
                string cookie = string.Empty;
                try
                {
                    using (TenXLogger.BeginTenantScope(tenant.Id, tenant.CompanyDb))
                    {
                        var items = QueryCandidatesOverride != null
                            ? QueryCandidatesOverride(tenant, docType)
                            : QueryOpenCandidates(tenant, docType, cd.MaxBatchPerRun);

                        TenXLogger.Info("CloseDocs", execId, tenant.Id, tenant.CompanyDb, $"{moduleKey}_START",
                            $"Trigger={(manualTrigger ? "manual" : "scheduled")} CfgVer={envCfg?.ConfigVersion ?? 0} DocType={docType} Candidates={items.Count}");

                        int closed = 0, failed = 0;
                        int slTimeoutSec = Math.Max(15, BackgroundApPostingService.GetServiceLayerTimeoutMs() / 1000);
                        foreach (var item in items)
                        {
                            DateTime docStart = DateTime.UtcNow;
                            SlHttpResult res;
                            if (docType == "PO")
                                res = ModuleServiceLayerClient.Send("POST", tenant.ServiceLayerUrl, $"PurchaseOrders({item.DocEntry})/Close", "{}", ref cookie, tenant.CompanyDb, tenant.SapUser, tenant.SapPassword, slTimeoutSec);
                            else if (docType == "PR")
                                res = ModuleServiceLayerClient.Send("POST", tenant.ServiceLayerUrl, $"PurchaseRequests({item.DocEntry})/Close", "{}", ref cookie, tenant.CompanyDb, tenant.SapUser, tenant.SapPassword, slTimeoutSec);
                            else
                                res = ModuleServiceLayerClient.Send("PATCH", tenant.ServiceLayerUrl, $"ME_OSTR({item.DocEntry})", JsonConvert.SerializeObject(new { U_MESTS = "Close" }), ref cookie, tenant.CompanyDb, tenant.SapUser, tenant.SapPassword, slTimeoutSec);

                            if (res.Ok)
                            {
                                closed++;
                                TenXLogger.Info("CloseDocs", execId, item.DocNum ?? item.DocEntry.ToString(CultureInfo.InvariantCulture), item.DocEntry.ToString(CultureInfo.InvariantCulture),
                                    "DOC_CLOSE_OK", $"DocType={docType} DocEntry={item.DocEntry} Status=Closed");
                            }
                            else
                            {
                                failed++;
                                TenXLogger.Error("CloseDocs", execId, item.DocNum ?? item.DocEntry.ToString(CultureInfo.InvariantCulture), item.DocEntry.ToString(CultureInfo.InvariantCulture),
                                    "DOC_CLOSE_FAIL", $"DocType={docType} DocEntry={item.DocEntry} Error={TenXLogger.Redact(res.ErrorMessage)}");
                            }
                            ModuleExecutionTracker.RecordExecution(new ModuleExecutionRecord
                            {
                                EntryKind = "DOCUMENT",
                                GroupKey = "close-documents",
                                ProcessKey = procKey,
                                TriggerType = manualTrigger ? "manual" : "scheduled",
                                ConfigVersion = envCfg?.ConfigVersion ?? 0,
                                Module = moduleKey,
                                JobId = jobId,
                                ExecutionId = execId,
                                TenantId = tenant.Id,
                                CompanyDb = tenant.CompanyDb,
                                DocumentType = docType,
                                DocumentNumber = string.IsNullOrWhiteSpace(item.DocNum) ? item.DocEntry.ToString(CultureInfo.InvariantCulture) : item.DocNum,
                                Status = res.Ok ? "OK" : "FAILED",
                                StartUtc = docStart,
                                EndUtc = DateTime.UtcNow,
                                SapDocEntry = item.DocEntry.ToString(CultureInfo.InvariantCulture),
                                SapResponse = res.Ok ? "Closed" : res.ErrorMessage,
                                ErrorCategory = res.Ok ? string.Empty : res.Category.ToString(),
                                ErrorDetails = res.Ok ? string.Empty : res.ErrorMessage,
                                RetryEligible = !res.Ok && res.Category == ModuleErrorCategory.Connection
                            });
                        }

                        totalClosed += closed;
                        totalErrors += failed;
                        if (docType == "PO" && cd.EnablePoCloseAlert && QueryCandidatesOverride == null)
                        {
                            TryLogPoCloseAlerts(tenant, cd.PoAlertDaysOffset, ref cookie, execId);
                        }
                        if (failed == 0 && !manualTrigger)
                            ModuleExecutionTracker.MarkDailyOccurrenceCompleted(jobId, tenant.Id, bizDate);

                        ModuleExecutionTracker.RecordExecution(new ModuleExecutionRecord
                        {
                            EntryKind = "JOB",
                            GroupKey = "close-documents",
                            ProcessKey = procKey,
                            TriggerType = manualTrigger ? "manual" : "scheduled",
                            ConfigVersion = envCfg?.ConfigVersion ?? 0,
                            Module = moduleKey,
                            JobId = jobId,
                            ExecutionId = execId,
                            TenantId = tenant.Id,
                            CompanyDb = tenant.CompanyDb,
                            DocumentType = docType,
                            DocumentNumber = $"{closed} closed / {failed} failed",
                            Status = failed == 0 ? "OK" : "FAILED",
                            StartUtc = jobStart,
                            EndUtc = DateTime.UtcNow
                        });
                        ModuleExecutionTracker.MarkJobFinished(procKey, failed == 0, failed > 0 ? $"{failed} close failure(s)" : null,
                            closed + failed, closed, failed, 0, 0, $"Closed={closed}, Failed={failed}");
                        TenXLogger.Info("CloseDocs", execId, tenant.Id, tenant.CompanyDb, $"{moduleKey}_DONE", $"Closed={closed}, Failed={failed}");
                    }
                }
                catch (Exception ex)
                {
                    totalErrors++;
                    ModuleExecutionTracker.MarkJobFinished(moduleKey, false, ex.Message);
                    ModuleExecutionTracker.RecordExecution(new ModuleExecutionRecord
                    {
                        EntryKind = "JOB",
                        Module = moduleKey,
                        JobId = jobId,
                        ExecutionId = execId,
                        TenantId = tenant.Id,
                        CompanyDb = tenant.CompanyDb,
                        DocumentType = docType,
                        Status = "FAILED",
                        StartUtc = jobStart,
                        EndUtc = DateTime.UtcNow,
                        ErrorCategory = ModuleErrorCategory.Database.ToString(),
                        ErrorDetails = TenXLogger.Redact(ex.Message)
                    });
                    TenXLogger.Error("CloseDocs", execId, tenant.Id, tenant.CompanyDb, $"{moduleKey}_ERROR", TenXLogger.Redact(ex.Message), ex);
                }
                finally
                {
                    ModuleServiceLayerClient.Logout(tenant.ServiceLayerUrl, cookie);
                    ModuleExecutionTracker.ReleaseLock(moduleKey, tenant.Id, execId);
                }
            }
            return $"{moduleKey}: closed={totalClosed}, errors={totalErrors}";
        }

        internal static List<CloseCandidate> QueryOpenCandidates(TenantContext tenant, string docType, int maxRows)
        {
            var list = new List<CloseCandidate>();
            int limit = Math.Max(1, Math.Min(5000, maxRows <= 0 ? 500 : maxRows));
            string sql;
            if (docType == "PO")
            {
                sql = $@"
SELECT ""DocEntry"", ""DocNum"" FROM (
    SELECT T0.""DocEntry"", CAST(T0.""DocNum"" AS NVARCHAR(50)) AS ""DocNum""
    FROM ""OPOR"" T0
    INNER JOIN ""OCRD"" T1 ON T0.""CardCode"" = T1.""CardCode""
    WHERE T0.""DocStatus"" = 'O'
      AND DAYS_BETWEEN(T0.""DocDate"", CURRENT_DATE) > IFNULL(T1.""U_POCDT"", 0)
      AND IFNULL(T1.""U_POCDT"", 0) > 0
    UNION ALL
    SELECT T0.""DocEntry"", CAST(T0.""DocNum"" AS NVARCHAR(50)) AS ""DocNum""
    FROM ""OPOR"" T0
    INNER JOIN ""OCRD"" T1 ON T0.""CardCode"" = T1.""CardCode""
    WHERE T0.""DocStatus"" = 'O'
      AND IFNULL(T1.""U_POCDT"", 0) = 0
      AND (SELECT IFNULL(T2.""U_POCDT"", 0) FROM ""OADM"" T2) > 0
      AND DAYS_BETWEEN(T0.""DocDate"", CURRENT_DATE) > (SELECT IFNULL(T2.""U_POCDT"", 0) FROM ""OADM"" T2)
) LIMIT {limit}";
            }
            else if (docType == "PR")
            {
                sql = $@"
SELECT T0.""DocEntry"", CAST(T0.""DocNum"" AS NVARCHAR(50)) AS ""DocNum""
FROM ""OPRQ"" T0
WHERE T0.""DocStatus"" = 'O'
  AND (SELECT IFNULL(T1.""U_PRCDT"", 0) FROM ""OADM"" T1) > 0
  AND DAYS_BETWEEN(T0.""DocDate"", CURRENT_DATE) > (SELECT IFNULL(T1.""U_PRCDT"", 0) FROM ""OADM"" T1)
LIMIT {limit}";
            }
            else
            {
                sql = $@"
SELECT T0.""DocEntry"", CAST(T0.""DocNum"" AS NVARCHAR(50)) AS ""DocNum""
FROM ""@ME_STR"" T0
WHERE T0.""U_MESTS"" = 'Open'
  AND T0.""U_MEDOCDT"" IS NOT NULL
  AND (SELECT IFNULL(T1.""U_STRCDT"", 0) FROM ""OADM"" T1) > 0
  AND DAYS_BETWEEN(T0.""U_MEDOCDT"", CURRENT_DATE) > (SELECT IFNULL(T1.""U_STRCDT"", 0) FROM ""OADM"" T1)
LIMIT {limit}";
            }

            using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
            {
                conn.Open();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = sql;
                    using (var rdr = cmd.ExecuteReader())
                    {
                        while (rdr.Read())
                        {
                            list.Add(new CloseCandidate
                            {
                                DocEntry = Convert.ToInt32(rdr["DocEntry"], CultureInfo.InvariantCulture),
                                DocNum = Convert.ToString(rdr["DocNum"], CultureInfo.InvariantCulture) ?? string.Empty,
                                DocType = docType
                            });
                        }
                    }
                }
            }
            return list;
        }

        private static void TryLogPoCloseAlerts(TenantContext tenant, int daysOffset, ref string cookie, string execId)
        {
            try
            {
                using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                {
                    conn.Open();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = $@"
SELECT T0.""DocEntry"", T0.""DocNum""
FROM ""OPOR"" T0
INNER JOIN ""OCRD"" T1 ON T0.""CardCode"" = T1.""CardCode""
WHERE T0.""DocStatus"" = 'O'
  AND IFNULL(T1.""U_POCDT"", 0) = 0
  AND (SELECT IFNULL(T2.""U_POCDT"", 0) FROM ""OADM"" T2) > 0
  AND DAYS_BETWEEN(T0.""DocDate"", ADD_DAYS(CURRENT_DATE, {daysOffset})) > (SELECT IFNULL(T2.""U_POCDT"", 0) FROM ""OADM"" T2)
LIMIT 50";
                        int count = 0;
                        using (var rdr = cmd.ExecuteReader())
                        {
                            while (rdr.Read()) count++;
                        }
                        if (count > 0)
                            TenXLogger.Warn("CloseDocs", execId, tenant.Id, tenant.CompanyDb, "PO_CLOSE_ALERT", $"POs approaching/past close threshold: {count}");
                    }
                }
            }
            catch { }
        }

        internal static string GetBusinessDateYmd(string timeZoneId)
        {
            try
            {
                var tz = string.IsNullOrWhiteSpace(timeZoneId) ? TimeZoneInfo.Local : TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
                return TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }
            catch
            {
                return DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }
        }
    }
}
