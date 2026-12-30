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
    public static class MrpRunService
    {
        public sealed class MrpStrRoute
        {
            public string ItemGroupCode { get; set; } = string.Empty;
            public string BranchId { get; set; } = string.Empty;
            public string FromWhs { get; set; } = string.Empty;
            public string ToWhs { get; set; } = string.Empty;
        }

        public sealed class MrpStrLineItem
        {
            public string ItemCode { get; set; } = string.Empty;
            public string ItemName { get; set; } = string.Empty;
            public string BarCode { get; set; } = string.Empty;
            public double RawReqQty { get; set; }
            public double UomConversion { get; set; } = 1.0;
            public string BuyUnitMsr { get; set; } = string.Empty;
            public string InvntryUom { get; set; } = string.Empty;
            public int IUoMEntry { get; set; }
            public double FromOnHand { get; set; }
            public double ToOnHand { get; set; }
            public string Pic { get; set; } = string.Empty;
        }

        // Test hooks
        internal static Func<TenantContext, List<MrpStrRoute>> QueryRoutesOverride;
        internal static Func<TenantContext, MrpStrRoute, int, List<MrpStrLineItem>> QueryLinesOverride;

        [Hangfire.Queue("scheduled")]
        [Hangfire.DisableConcurrentExecution(timeoutInSeconds: 1800)]
        public static string RunMrp1(bool manualTrigger = false) => ExecuteMrpRun("MRP_RUN_1", "mrp-run-1", manualTrigger);

        [Hangfire.Queue("scheduled")]
        [Hangfire.DisableConcurrentExecution(timeoutInSeconds: 1800)]
        public static string RunMrp2(bool manualTrigger = false) => ExecuteMrpRun("MRP_RUN_2", "mrp-run-2", manualTrigger);

        internal static double ComputeRoundedTransferQty(double rawReqQty, double uomConversion)
        {
            double conv = uomConversion <= 0 ? 1.0 : uomConversion;
            return Math.Round(rawReqQty / conv, 0, MidpointRounding.AwayFromZero);
        }

        public static string ExecuteMrpRun(string runSlot, string jobId, bool manualTrigger = false)
        {
            var envCfg = CentralConfigProvider.GetActiveConfig();
            var mrp = envCfg?.Mrp ?? new MrpSettings();
            bool slotCfgEn = runSlot == "MRP_RUN_1" ? mrp.Run1Enabled : mrp.Run2Enabled;
            if (!manualTrigger && !ModuleExecutionTracker.IsEffectiveProcessActive("mrp", jobId, "MRP", mrp.GroupEnabled, slotCfgEn))
                return $"{jobId}: inactive/paused";

            string bizDate = CloseDocsService.GetBusinessDateYmd(envCfg?.BusinessTimeZoneId);
            var tenants = ModuleExecutionTracker.GetEnabledTenants();
            if (tenants.Count == 0) return $"{runSlot}: no enabled tenants";

            int docsCreated = 0, errors = 0;
            int linesPerDoc = Math.Max(1, Math.Min(100, mrp.LinesPerDocument <= 0 ? 25 : mrp.LinesPerDocument));

            foreach (var tenant in tenants)
            {
                if (!manualTrigger && ModuleExecutionTracker.HasCompletedDailyOccurrence(jobId, tenant.Id, bizDate))
                    continue;

                string execId = $"{runSlot}-{tenant.Id}-{DateTime.UtcNow:yyyyMMddHHmmss}";
                if (!ModuleExecutionTracker.TryAcquireLock("MRP", tenant.Id, execId, TimeSpan.FromMinutes(45)))
                    continue;

                DateTime jobStart = DateTime.UtcNow;
                ModuleExecutionTracker.MarkJobStarted(jobId, $"MRP ({runSlot})", tenant.Id, execId, 1);
                string cookie = string.Empty;
                try
                {
                    using (TenXLogger.BeginTenantScope(tenant.Id, tenant.CompanyDb))
                    {
                        var routes = QueryRoutesOverride != null
                            ? QueryRoutesOverride(tenant)
                            : QueryEligibleStrRoutes(tenant, mrp);

                        var whsFilter = ParseCsvFilter(mrp.WarehouseFilterCsv);
                        var grpFilter = ParseCsvFilter(mrp.ItemGroupFilterCsv);
                        if (whsFilter.Count > 0)
                            routes = routes.Where(r => whsFilter.Contains(r.ToWhs) || whsFilter.Contains(r.FromWhs)).ToList();
                        if (grpFilter.Count > 0)
                            routes = routes.Where(r => grpFilter.Contains(r.ItemGroupCode)).ToList();

                        TenXLogger.Info("MRP", execId, tenant.Id, tenant.CompanyDb, $"{runSlot}_START",
                            $"Trigger={(manualTrigger ? "manual" : "scheduled")} CfgVer={envCfg?.ConfigVersion ?? 0} Routes={routes.Count}");

                        // In-memory route deduplication matching original postedSTRKeys
                        var postedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        int tenantDocs = 0, tenantErrors = 0;

                        foreach (var route in routes)
                        {
                            string key = $"{route.ItemGroupCode}_{route.BranchId}_{route.FromWhs}_{route.ToWhs}";
                            if (!postedKeys.Add(key) || string.IsNullOrWhiteSpace(route.FromWhs))
                                continue;

                            var items = QueryLinesOverride != null
                                ? QueryLinesOverride(tenant, route, mrp.InTransitLookbackDays)
                                : QueryRouteLinesWithoutDuplicates(tenant, route, mrp.InTransitLookbackDays);

                            var validLines = new List<Dictionary<string, object>>();
                            foreach (var it in items)
                            {
                                double qty = ComputeRoundedTransferQty(it.RawReqQty, it.UomConversion);
                                if (qty <= 0) continue;
                                validLines.Add(new Dictionary<string, object>
                                {
                                    ["U_MEITMCD"] = it.ItemCode,
                                    ["U_MEITMNM"] = it.ItemName,
                                    ["U_MEBARCD"] = it.BarCode,
                                    ["U_MEUOMCD"] = it.BuyUnitMsr,
                                    ["U_MEUOMNM"] = it.InvntryUom,
                                    ["U_MEUOM"] = it.IUoMEntry,
                                    ["U_MEFWHSCD"] = route.FromWhs,
                                    ["U_METWHSCD"] = route.ToWhs,
                                    ["U_MEFWHSQTY"] = it.FromOnHand,
                                    ["U_METWHSQTY"] = it.ToOnHand,
                                    ["U_MEREQQTY"] = qty,
                                    ["U_MEPIC"] = it.Pic
                                });
                            }

                            for (int offset = 0; offset < validLines.Count; offset += linesPerDoc)
                            {
                                var chunk = validLines.Skip(offset).Take(linesPerDoc).ToList();
                                DateTime docStart = DateTime.UtcNow;
                                var payload = new Dictionary<string, object>
                                {
                                    ["Series"] = int.TryParse(mrp.DefaultSeries, out int ser) ? ser : 433,
                                    ["U_MESTS"] = "Open",
                                    ["U_TYPE"] = "ST",
                                    ["U_MEDOCDT"] = bizDate,
                                    ["U_MEREMPID"] = mrp.DefaultEmpId,
                                    ["U_MEREQBY"] = mrp.DefaultReqBy,
                                    ["U_METBPID"] = route.BranchId,
                                    ["U_MEFWHCD"] = route.FromWhs,
                                    ["U_METWHCD"] = route.ToWhs,
                                    ["ME_STR_C0Collection"] = chunk
                                };

                                int slTimeoutSec = Math.Max(15, BackgroundApPostingService.GetServiceLayerTimeoutMs() / 1000);
                                var res = ModuleServiceLayerClient.Send("POST", tenant.ServiceLayerUrl, "ME_OSTR",
                                    JsonConvert.SerializeObject(payload), ref cookie, tenant.CompanyDb, tenant.SapUser, tenant.SapPassword, slTimeoutSec);

                                if (mrp.WriteSapMrpLog && QueryRoutesOverride == null)
                                {
                                    TryWriteSapMrpLog(tenant, ref cookie, route, chunk.Count, res.Ok ? "Success" : "Failed", res.Ok ? "Created" : res.ErrorMessage);
                                }

                                if (res.Ok) tenantDocs++; else tenantErrors++;
                                ModuleExecutionTracker.RecordExecution(new ModuleExecutionRecord
                                {
                                    EntryKind = "DOCUMENT",
                                    GroupKey = "mrp",
                                    ProcessKey = jobId,
                                    TriggerType = manualTrigger ? "manual" : "scheduled",
                                    ConfigVersion = envCfg?.ConfigVersion ?? 0,
                                    Module = "MRP",
                                    JobId = jobId,
                                    ExecutionId = execId,
                                    TenantId = tenant.Id,
                                    CompanyDb = tenant.CompanyDb,
                                    DocumentType = "STR_UDO",
                                    DocumentNumber = $"{route.FromWhs}->{route.ToWhs} ({chunk.Count} lines)",
                                    Status = res.Ok ? "OK" : (res.IsUncertain ? "UNCERTAIN" : "FAILED"),
                                    StartUtc = docStart,
                                    EndUtc = DateTime.UtcNow,
                                    SapResponse = res.Ok ? "Created ME_OSTR" : res.ErrorMessage,
                                    ErrorCategory = res.Ok ? string.Empty : res.Category.ToString(),
                                    ErrorDetails = res.Ok ? string.Empty : res.ErrorMessage,
                                    RetryEligible = !res.Ok && !res.IsUncertain && res.Category == ModuleErrorCategory.Connection
                                });
                            }
                        }

                        docsCreated += tenantDocs;
                        errors += tenantErrors;
                        if (tenantErrors == 0 && !manualTrigger)
                            ModuleExecutionTracker.MarkDailyOccurrenceCompleted(jobId, tenant.Id, bizDate);

                        ModuleExecutionTracker.RecordExecution(new ModuleExecutionRecord
                        {
                            EntryKind = "JOB",
                            GroupKey = "mrp",
                            ProcessKey = jobId,
                            TriggerType = manualTrigger ? "manual" : "scheduled",
                            ConfigVersion = envCfg?.ConfigVersion ?? 0,
                            Module = "MRP",
                            JobId = jobId,
                            ExecutionId = execId,
                            TenantId = tenant.Id,
                            CompanyDb = tenant.CompanyDb,
                            DocumentType = runSlot,
                            DocumentNumber = $"{tenantDocs} STR(s) / {tenantErrors} err",
                            Status = tenantErrors == 0 ? "OK" : "FAILED",
                            StartUtc = jobStart,
                            EndUtc = DateTime.UtcNow
                        });
                        ModuleExecutionTracker.MarkJobFinished(jobId, tenantErrors == 0, tenantErrors > 0 ? $"{tenantErrors} MRP error(s)" : null,
                            tenantDocs + tenantErrors, tenantDocs, tenantErrors, 0, 0, $"Created={tenantDocs}, Errors={tenantErrors}");
                        TenXLogger.Info("MRP", execId, tenant.Id, tenant.CompanyDb, $"{runSlot}_DONE", $"Docs={tenantDocs}, Errors={tenantErrors}");
                    }
                }
                catch (Exception ex)
                {
                    errors++;
                    ModuleExecutionTracker.MarkJobFinished("MRP", false, ex.Message);
                    TenXLogger.Error("MRP", execId, tenant.Id, tenant.CompanyDb, $"{runSlot}_ERROR", TenXLogger.Redact(ex.Message), ex);
                }
                finally
                {
                    ModuleServiceLayerClient.Logout(tenant.ServiceLayerUrl, cookie);
                    ModuleExecutionTracker.ReleaseLock("MRP", tenant.Id, execId);
                }
            }
            return $"{runSlot}: created={docsCreated}, errors={errors}";
        }

        private static HashSet<string> ParseCsvFilter(string csv)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(csv)) return set;
            foreach (var part in csv.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string t = part.Trim();
                if (!string.IsNullOrEmpty(t)) set.Add(t);
            }
            return set;
        }

        private static void TryWriteSapMrpLog(TenantContext tenant, ref string cookie, MrpStrRoute route, int lineCount, string status, string msg)
        {
            try
            {
                var logPayload = new Dictionary<string, object>
                {
                    ["U_Type"] = "STR",
                    ["U_Status"] = status,
                    ["U_Msg"] = (msg ?? string.Empty).Length > 200 ? msg.Substring(0, 200) : (msg ?? string.Empty),
                    ["U_Whs"] = route.ToWhs,
                    ["U_FWhs"] = route.FromWhs,
                    ["U_Qty"] = lineCount
                };
                ModuleServiceLayerClient.Send("POST", tenant.ServiceLayerUrl, "TNX_MRPLOG",
                    JsonConvert.SerializeObject(logPayload), ref cookie, tenant.CompanyDb, tenant.SapUser, tenant.SapPassword);
            }
            catch { }
        }

        private static List<MrpStrRoute> QueryEligibleStrRoutes(TenantContext tenant, MrpSettings mrp)
        {
            var list = new List<MrpStrRoute>();
            using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
            {
                conn.Open();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "CALL \"TNX_MRP_STRCheck\"()";
                    using (var rdr = cmd.ExecuteReader())
                    {
                        while (rdr.Read())
                        {
                            string fWhs = Convert.ToString(rdr["FWhs"])?.Trim() ?? string.Empty;
                            if (string.IsNullOrWhiteSpace(fWhs)) continue;
                            list.Add(new MrpStrRoute
                            {
                                ItemGroupCode = Convert.ToString(rdr["ItmsGrpCod"])?.Trim() ?? string.Empty,
                                BranchId = Convert.ToString(rdr["BPLId"])?.Trim() ?? string.Empty,
                                FromWhs = fWhs,
                                ToWhs = Convert.ToString(rdr["WhsCode"])?.Trim() ?? string.Empty
                            });
                        }
                    }
                }
            }
            return list;
        }

        private static List<MrpStrLineItem> QueryRouteLinesWithoutDuplicates(TenantContext tenant, MrpStrRoute route, int lookbackDays)
        {
            var list = new List<MrpStrLineItem>();
            int days = Math.Max(1, lookbackDays <= 0 ? 8 : lookbackDays);
            using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
            {
                conn.Open();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "CALL \"TNX_MRP_STRPosting\"(?, ?, ?)";
                    AddParam(cmd, route.ItemGroupCode);
                    AddParam(cmd, route.BranchId);
                    AddParam(cmd, route.ToWhs);
                    using (var rdr = cmd.ExecuteReader())
                    {
                        while (rdr.Read())
                        {
                            string itemCode = Convert.ToString(rdr["ItemCode"])?.Trim() ?? string.Empty;
                            if (string.IsNullOrWhiteSpace(itemCode)) continue;
                            if (HasOpenStrOrInTransit(conn, itemCode, route.FromWhs, route.ToWhs, route.BranchId, days))
                                continue;

                            list.Add(new MrpStrLineItem
                            {
                                ItemCode = itemCode,
                                ItemName = Convert.ToString(rdr["ItemName"])?.Trim() ?? string.Empty,
                                BarCode = rdr.GetOrdinal("CodeBars") >= 0 ? (Convert.ToString(rdr["CodeBars"])?.Trim() ?? string.Empty) : string.Empty,
                                RawReqQty = SafeDouble(rdr["ReqQty"]),
                                UomConversion = SafeDouble(rdr["NumInBuy"], 1.0),
                                BuyUnitMsr = Convert.ToString(rdr["BuyUnitMsr"])?.Trim() ?? string.Empty,
                                InvntryUom = Convert.ToString(rdr["InvntryUom"])?.Trim() ?? string.Empty,
                                IUoMEntry = SafeInt(rdr["IUoMEntry"]),
                                FromOnHand = SafeDouble(rdr["FOnHand"]),
                                ToOnHand = SafeDouble(rdr["TOnHand"]),
                                Pic = rdr.GetOrdinal("U_PIC") >= 0 ? (Convert.ToString(rdr["U_PIC"])?.Trim() ?? string.Empty) : string.Empty
                            });
                        }
                    }
                }
            }
            return list;
        }

        private static bool HasOpenStrOrInTransit(IDbConnection conn, string itemCode, string fromWhs, string toWhs, string branchId, int days)
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = $@"
SELECT (
    (SELECT COUNT(*) FROM ""@ME_STR_C0"" C0 INNER JOIN ""@ME_STR"" H0 ON C0.""DocEntry"" = H0.""DocEntry""
     WHERE H0.""U_MESTS"" = 'Open' AND C0.""U_MEITMCD"" = ? AND C0.""U_METWHSCD"" = ? AND C0.""U_MEFWHSCD"" = ? AND H0.""U_METBPID"" = ?)
    +
    (SELECT COUNT(*) FROM ""IGE1"" T1 INNER JOIN ""OIGE"" T0 ON T0.""DocEntry"" = T1.""DocEntry""
     WHERE T1.""ItemCode"" = ? AND T1.""WhsCode"" = ? AND IFNULL(T1.""U_METWHSCD"", '') = ? AND T0.""CreateDate"" > ADD_DAYS(CURRENT_DATE, -{days}) AND IFNULL(T0.""U_GR"", '') = '')
) FROM DUMMY";
                AddParam(cmd, itemCode);
                AddParam(cmd, toWhs);
                AddParam(cmd, fromWhs);
                AddParam(cmd, branchId);
                AddParam(cmd, itemCode);
                AddParam(cmd, fromWhs);
                AddParam(cmd, toWhs);
                object val = cmd.ExecuteScalar();
                return val != null && val != DBNull.Value && Convert.ToInt32(val, CultureInfo.InvariantCulture) > 0;
            }
        }

        private static void AddParam(IDbCommand cmd, object value)
        {
            var p = cmd.CreateParameter();
            p.Value = value ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }

        private static double SafeDouble(object v, double fallback = 0) =>
            v == null || v == DBNull.Value ? fallback : (double.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out double d) ? d : fallback);

        private static int SafeInt(object v, int fallback = 0) =>
            v == null || v == DBNull.Value ? fallback : (int.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out int i) ? i : fallback);
    }
}
