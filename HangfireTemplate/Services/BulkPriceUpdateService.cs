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
    public static class BulkPriceUpdateService
    {
        public sealed class BulkPriceBatch
        {
            public int HdrDocEntry { get; set; }
            public List<BulkPriceLine> Lines { get; set; } = new List<BulkPriceLine>();
        }

        public sealed class BulkPriceLine
        {
            public int LineId { get; set; }
            public string ItemCode { get; set; } = string.Empty;
            public string PriceList { get; set; } = string.Empty;
            public double NewPrice { get; set; }
            public int? UomEntry { get; set; }
            public string MinistryPriceList { get; set; } = string.Empty;
            public double MinistryPrice { get; set; }
            public string VendorCode { get; set; } = string.Empty;
            public double VendorPrice { get; set; }
            public string Currency { get; set; } = "SAR";
        }

        private sealed class MethodStats
        {
            public int Processed;
            public int Success;
            public int Failed;
            public int Skipped;
            public string LastError = string.Empty;
            public string LastResponse = string.Empty;
        }

        // Test hooks
        internal static Func<TenantContext, List<BulkPriceBatch>> QueryBatchesOverride;
        internal static Action<TenantContext, int, int, bool, string> WritebackLineOverride;
        internal static Action<TenantContext, int, bool, string> WritebackHeaderOverride;

        [Hangfire.Queue("continuous")]
        [Hangfire.DisableConcurrentExecution(timeoutInSeconds: 600)]
        public static string RunCycle(bool manualTrigger = false)
        {
            var envCfg = CentralConfigProvider.GetActiveConfig();
            var bp = envCfg?.BulkPrice ?? new BulkPriceSettings();
            if (!manualTrigger && !ModuleExecutionTracker.IsEffectiveProcessActive("price-update", "price-update", "BULK_PRICE", bp.GroupEnabled, bp.Enabled))
                return "price-update: inactive/paused";

            var tenants = ModuleExecutionTracker.GetEnabledTenants();
            if (tenants.Count == 0) return "price-update: no enabled tenants";

            int updated = 0, failed = 0;
            foreach (var tenant in tenants)
            {
                string execId = $"BULKPRICE-{tenant.Id}-{DateTime.UtcNow:yyyyMMddHHmmss}";
                if (!ModuleExecutionTracker.TryAcquireLock("BULK_PRICE", tenant.Id, execId, TimeSpan.FromMinutes(30)))
                    continue;

                DateTime jobStart = DateTime.UtcNow;
                int workers = Math.Max(1, Math.Min(12, bp.MaxWorkers));
                ModuleExecutionTracker.MarkJobStarted("price-update", "Price Update", tenant.Id, execId, workers);
                string cookie = string.Empty;
                int cfgVer = envCfg?.ConfigVersion ?? 0;
                string trig = manualTrigger ? "manual" : "continuous";

                try
                {
                    using (TenXLogger.BeginTenantScope(tenant.Id, tenant.CompanyDb))
                    {
                        var batches = QueryBatchesOverride != null
                            ? QueryBatchesOverride(tenant)
                            : QueryPendingBatches(tenant, bp.BatchSize);

                        TenXLogger.Info("BulkPrice", execId, tenant.Id, tenant.CompanyDb, "BULK_PRICE_START",
                            $"Trigger={trig} CfgVer={cfgVer} Batches={batches.Count}");

                        var mainStats = new MethodStats();
                        var minStats = new MethodStats();
                        var specStats = new MethodStats();
                        DateTime mainStart = DateTime.UtcNow, mainEnd = mainStart;
                        DateTime minStart = mainStart, minEnd = mainStart;
                        DateTime specStart = mainStart, specEnd = mainStart;

                        foreach (var batch in batches)
                        {
                            var lineErrors = new Dictionary<int, string>();
                            var lineSuccess = new HashSet<int>();

                            // Step 1: Original Main Item Price method (PatchItemPricesMergedAsync - Standard)
                            mainStart = DateTime.UtcNow;
                            TenXLogger.Info("BulkPrice", execId, tenant.Id, tenant.CompanyDb, "MainItemPrice_START", $"DocEntry={batch.HdrDocEntry}");
                            try
                            {
                                if (bp.EnableMainPrices)
                                    ExecuteMainItemPriceMethod(tenant, bp, batch, ref cookie, lineSuccess, lineErrors, mainStats, execId, cfgVer, trig);
                                else
                                    mainStats.Skipped += batch.Lines.Count(l => !string.IsNullOrWhiteSpace(l.PriceList) && l.NewPrice > 0);
                            }
                            catch (Exception exMain)
                            {
                                mainStats.LastError = TenXLogger.Redact(exMain.Message);
                                TenXLogger.Error("BulkPrice", execId, tenant.Id, tenant.CompanyDb, "MainItemPrice_ERROR", mainStats.LastError, exMain);
                                foreach (var ln in batch.Lines)
                                {
                                    mainStats.Failed++;
                                    lineErrors[ln.LineId] = "Main Price: " + mainStats.LastError;
                                }
                            }
                            mainEnd = DateTime.UtcNow;
                            TenXLogger.Info("BulkPrice", execId, tenant.Id, tenant.CompanyDb, "MainItemPrice_DONE",
                                $"DocEntry={batch.HdrDocEntry} Ok={mainStats.Success} Fail={mainStats.Failed} Skip={mainStats.Skipped} ms={(long)(mainEnd - mainStart).TotalMilliseconds}");

                            // Step 2: Original Ministry Price method (BuildMinistryPriceQuery / PatchItemPricesMergedAsync - Ministry)
                            minStart = DateTime.UtcNow;
                            TenXLogger.Info("BulkPrice", execId, tenant.Id, tenant.CompanyDb, "MinistryPrice_START", $"DocEntry={batch.HdrDocEntry}");
                            try
                            {
                                if (bp.EnableMinistryPrices)
                                    ExecuteMinistryPriceMethod(tenant, bp, batch, ref cookie, lineSuccess, lineErrors, minStats, execId, cfgVer, trig);
                                else
                                    minStats.Skipped += batch.Lines.Count(l => !string.IsNullOrWhiteSpace(l.MinistryPriceList) && l.MinistryPrice > 0);
                            }
                            catch (Exception exMin)
                            {
                                minStats.LastError = TenXLogger.Redact(exMin.Message);
                                TenXLogger.Error("BulkPrice", execId, tenant.Id, tenant.CompanyDb, "MinistryPrice_ERROR", minStats.LastError, exMin);
                                foreach (var ln in batch.Lines)
                                {
                                    minStats.Failed++;
                                    lineErrors[ln.LineId] = "Ministry Price: " + minStats.LastError;
                                }
                            }
                            minEnd = DateTime.UtcNow;
                            TenXLogger.Info("BulkPrice", execId, tenant.Id, tenant.CompanyDb, "MinistryPrice_DONE",
                                $"DocEntry={batch.HdrDocEntry} Ok={minStats.Success} Fail={minStats.Failed} Skip={minStats.Skipped} ms={(long)(minEnd - minStart).TotalMilliseconds}");

                            // Step 3: Original Vendor Special Price method (UpdateSpecialPricesBP_ServiceLayerAsync)
                            specStart = DateTime.UtcNow;
                            TenXLogger.Info("BulkPrice", execId, tenant.Id, tenant.CompanyDb, "VendorSpecialPrice_START", $"DocEntry={batch.HdrDocEntry}");
                            try
                            {
                                if (bp.EnableSpecialPrices)
                                    ExecuteVendorSpecialPriceMethod(tenant, bp, batch, ref cookie, lineSuccess, lineErrors, specStats, execId, cfgVer, trig);
                                else
                                    specStats.Skipped += batch.Lines.Count(l => !string.IsNullOrWhiteSpace(l.VendorCode) && l.VendorPrice > 0);
                            }
                            catch (Exception exSpec)
                            {
                                specStats.LastError = TenXLogger.Redact(exSpec.Message);
                                TenXLogger.Error("BulkPrice", execId, tenant.Id, tenant.CompanyDb, "VendorSpecialPrice_ERROR", specStats.LastError, exSpec);
                                foreach (var ln in batch.Lines)
                                {
                                    specStats.Failed++;
                                    lineErrors[ln.LineId] = "Vendor Special Price: " + specStats.LastError;
                                }
                            }
                            specEnd = DateTime.UtcNow;
                            TenXLogger.Info("BulkPrice", execId, tenant.Id, tenant.CompanyDb, "VendorSpecialPrice_DONE",
                                $"DocEntry={batch.HdrDocEntry} Ok={specStats.Success} Fail={specStats.Failed} Skip={specStats.Skipped} ms={(long)(specEnd - specStart).TotalMilliseconds}");

                            // Step 4: Original @SBO_PL_C0 & @SBO_PL writeback
                            foreach (var line in batch.Lines)
                            {
                                bool hasErr = lineErrors.TryGetValue(line.LineId, out string errText);
                                bool hasOk = !hasErr && lineSuccess.Contains(line.LineId);
                                if (!hasErr && !hasOk) continue;

                                if (hasOk) updated++; else failed++;
                                string remark = hasOk ? "Price Updated Successfully" : (errText.Length > 250 ? errText.Substring(0, 250) : errText);

                                if (WritebackLineOverride != null)
                                    WritebackLineOverride(tenant, batch.HdrDocEntry, line.LineId, hasOk, remark);
                                else
                                    WritebackLineStatus(tenant, batch.HdrDocEntry, line.LineId, hasOk, remark);
                            }

                            bool hdrClosed = lineErrors.Count == 0 && (lineSuccess.Count > 0 || batch.Lines.Count > 0);
                            string hdrStatus = hdrClosed ? "Price update completed successfully." : $"Completed with {lineErrors.Count} error(s).";
                            if (WritebackHeaderOverride != null)
                                WritebackHeaderOverride(tenant, batch.HdrDocEntry, hdrClosed, hdrStatus);
                            else
                                WritebackHeaderStatus(tenant, batch.HdrDocEntry, hdrClosed, hdrStatus);
                        }

                        // Record method-level child execution records under the same parent ExecutionId
                        RecordMethodRun("MainItemPrice (PatchItemPricesMergedAsync)", bp.EnableMainPrices, mainStart, mainEnd, mainStats, execId, tenant, cfgVer, trig);
                        RecordMethodRun("MinistryPrice (BuildMinistryPriceQuery / PatchItemPricesMergedAsync)", bp.EnableMinistryPrices, minStart, minEnd, minStats, execId, tenant, cfgVer, trig);
                        RecordMethodRun("VendorSpecialPrice (UpdateSpecialPricesBP_ServiceLayerAsync)", bp.EnableSpecialPrices, specStart, specEnd, specStats, execId, tenant, cfgVer, trig);

                        ModuleExecutionTracker.RecordExecution(new ModuleExecutionRecord
                        {
                            EntryKind = "JOB",
                            GroupKey = "price-update",
                            ProcessKey = "price-update",
                            TriggerType = trig,
                            ConfigVersion = cfgVer,
                            Module = "BULK_PRICE",
                            JobId = "bulk-price-update",
                            ExecutionId = execId,
                            TenantId = tenant.Id,
                            CompanyDb = tenant.CompanyDb,
                            DocumentType = "SBO_PL",
                            DocumentNumber = $"{updated} ok / {failed} err",
                            Status = failed == 0 ? "OK" : "FAILED",
                            StartUtc = jobStart,
                            EndUtc = DateTime.UtcNow,
                            ProcessedCount = updated + failed,
                            SuccessCount = updated,
                            FailedCount = failed
                        });
                        ModuleExecutionTracker.MarkJobFinished("price-update", failed == 0, failed > 0 ? $"{failed} price update error(s)" : null,
                            updated + failed, updated, failed, 0, 0, $"Updated={updated}, Failed={failed}");
                        TenXLogger.Info("BulkPrice", execId, tenant.Id, tenant.CompanyDb, "BULK_PRICE_DONE", $"Updated={updated}, Failed={failed}");
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    ModuleExecutionTracker.MarkJobFinished("price-update", false, ex.Message);
                    TenXLogger.Error("BulkPrice", execId, tenant.Id, tenant.CompanyDb, "BULK_PRICE_ERROR", TenXLogger.Redact(ex.Message), ex);
                }
                finally
                {
                    ModuleServiceLayerClient.Logout(tenant.ServiceLayerUrl, cookie);
                    ModuleExecutionTracker.ReleaseLock("BULK_PRICE", tenant.Id, execId);
                }
            }
            return $"price-update: updated={updated}, failed={failed}";
        }

        private static void ExecuteMainItemPriceMethod(TenantContext tenant, BulkPriceSettings bp, BulkPriceBatch batch,
            ref string cookie, HashSet<int> lineSuccess, Dictionary<int, string> lineErrors, MethodStats stats,
            string execId, int cfgVer, string trig)
        {
            foreach (var line in batch.Lines)
            {
                if (string.IsNullOrWhiteSpace(line.PriceList) || line.NewPrice <= 0) continue;
                stats.Processed++;
                DateTime docStart = DateTime.UtcNow;
                if (!int.TryParse(line.PriceList, out int plNum))
                {
                    stats.Failed++;
                    string msg = $"Invalid Main PriceList '{line.PriceList}'";
                    stats.LastError = msg;
                    lineErrors[line.LineId] = msg;
                    continue;
                }

                var payload = new Dictionary<string, object>
                {
                    ["U_UPDT"] = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["U_PSYNC"] = "N",
                    ["ItemPrices"] = new[] { new Dictionary<string, object> { ["PriceList"] = plNum, ["Price"] = line.NewPrice, ["Currency"] = line.Currency } }
                };
                string path = $"Items('{Uri.EscapeDataString(line.ItemCode)}')";
                SlHttpResult res = SendWithConnectionRetry("PATCH", tenant, path, JsonConvert.SerializeObject(payload), ref cookie, bp.TimeoutSeconds, bp.RetryCount);
                if (res.Ok)
                {
                    stats.Success++;
                    stats.LastResponse = "Items PATCH 204/200";
                    lineSuccess.Add(line.LineId);
                }
                else
                {
                    stats.Failed++;
                    stats.LastError = res.ErrorMessage;
                    lineErrors[line.LineId] = res.ErrorMessage;
                }
                RecordDocResult(batch, line, "MainItemPrice", res, docStart, execId, tenant, cfgVer, trig);
            }
        }

        private static void ExecuteMinistryPriceMethod(TenantContext tenant, BulkPriceSettings bp, BulkPriceBatch batch,
            ref string cookie, HashSet<int> lineSuccess, Dictionary<int, string> lineErrors, MethodStats stats,
            string execId, int cfgVer, string trig)
        {
            foreach (var line in batch.Lines)
            {
                if (string.IsNullOrWhiteSpace(line.MinistryPriceList) || line.MinistryPrice <= 0) continue;
                stats.Processed++;
                DateTime docStart = DateTime.UtcNow;
                if (!int.TryParse(line.MinistryPriceList, out int mplNum))
                {
                    stats.Failed++;
                    string msg = $"Invalid Ministry PriceList '{line.MinistryPriceList}'";
                    stats.LastError = msg;
                    lineErrors[line.LineId] = msg;
                    continue;
                }

                var payload = new Dictionary<string, object>
                {
                    ["U_UPDT"] = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["U_PSYNC"] = "N",
                    ["ItemPrices"] = new[] { new Dictionary<string, object> { ["PriceList"] = mplNum, ["Price"] = line.MinistryPrice, ["Currency"] = line.Currency } }
                };
                string path = $"Items('{Uri.EscapeDataString(line.ItemCode)}')";
                SlHttpResult res = SendWithConnectionRetry("PATCH", tenant, path, JsonConvert.SerializeObject(payload), ref cookie, bp.TimeoutSeconds, bp.RetryCount);
                if (res.Ok)
                {
                    stats.Success++;
                    stats.LastResponse = "Ministry Items PATCH 204/200";
                    lineSuccess.Add(line.LineId);
                }
                else
                {
                    stats.Failed++;
                    stats.LastError = res.ErrorMessage;
                    lineErrors[line.LineId] = res.ErrorMessage;
                }
                RecordDocResult(batch, line, "MinistryPrice", res, docStart, execId, tenant, cfgVer, trig);
            }
        }

        private static void ExecuteVendorSpecialPriceMethod(TenantContext tenant, BulkPriceSettings bp, BulkPriceBatch batch,
            ref string cookie, HashSet<int> lineSuccess, Dictionary<int, string> lineErrors, MethodStats stats,
            string execId, int cfgVer, string trig)
        {
            foreach (var line in batch.Lines)
            {
                if (string.IsNullOrWhiteSpace(line.VendorCode) || line.VendorPrice <= 0) continue;
                stats.Processed++;
                DateTime docStart = DateTime.UtcNow;
                var spPayload = new Dictionary<string, object>
                {
                    ["ItemCode"] = line.ItemCode,
                    ["CardCode"] = line.VendorCode,
                    ["Price"] = line.VendorPrice,
                    ["Currency"] = line.Currency,
                    ["AutoUpdate"] = "tNO"
                };
                var spHeaders = new Dictionary<string, string> { ["B1S-ReplaceCollectionsOnPatch"] = "true" };
                string spKey = $"SpecialPrices(ItemCode='{Uri.EscapeDataString(line.ItemCode)}',CardCode='{Uri.EscapeDataString(line.VendorCode)}')";
                string json = JsonConvert.SerializeObject(spPayload);
                var res = ModuleServiceLayerClient.Send("PATCH", tenant.ServiceLayerUrl, spKey, json, ref cookie, tenant.CompanyDb, tenant.SapUser, tenant.SapPassword, bp.TimeoutSeconds, spHeaders);
                if (!res.Ok && res.HttpCode == 404)
                {
                    res = ModuleServiceLayerClient.Send("POST", tenant.ServiceLayerUrl, "SpecialPrices", json, ref cookie, tenant.CompanyDb, tenant.SapUser, tenant.SapPassword, bp.TimeoutSeconds);
                }
                else if (!res.Ok && !res.IsUncertain && res.HttpCode >= 400)
                {
                    ModuleServiceLayerClient.Send("DELETE", tenant.ServiceLayerUrl, spKey, null, ref cookie, tenant.CompanyDb, tenant.SapUser, tenant.SapPassword, bp.TimeoutSeconds);
                    res = ModuleServiceLayerClient.Send("POST", tenant.ServiceLayerUrl, "SpecialPrices", json, ref cookie, tenant.CompanyDb, tenant.SapUser, tenant.SapPassword, bp.TimeoutSeconds);
                }

                if (res.Ok)
                {
                    stats.Success++;
                    stats.LastResponse = "SpecialPrices OK";
                    lineSuccess.Add(line.LineId);
                }
                else
                {
                    stats.Failed++;
                    stats.LastError = res.ErrorMessage;
                    lineErrors[line.LineId] = res.ErrorMessage;
                }
                RecordDocResult(batch, line, "VendorSpecialPrice", res, docStart, execId, tenant, cfgVer, trig);
            }
        }

        private static SlHttpResult SendWithConnectionRetry(string method, TenantContext tenant, string path, string json, ref string cookie, int timeoutSec, int retryCount)
        {
            SlHttpResult res = null;
            int maxAttempts = 1 + Math.Max(0, Math.Min(3, retryCount));
            for (int att = 1; att <= maxAttempts; att++)
            {
                res = ModuleServiceLayerClient.Send(method, tenant.ServiceLayerUrl, path, json, ref cookie, tenant.CompanyDb, tenant.SapUser, tenant.SapPassword, timeoutSec);
                if (res.Ok || res.IsUncertain || res.Category != ModuleErrorCategory.Connection) break;
            }
            return res;
        }

        private static void RecordMethodRun(string methodName, bool enabled, DateTime startUtc, DateTime endUtc, MethodStats stats,
            string execId, TenantContext tenant, int cfgVer, string trig)
        {
            string status = !enabled ? "SKIPPED" : (stats.Failed > 0 ? "FAILED" : "COMPLETED");
            ModuleExecutionTracker.RecordExecution(new ModuleExecutionRecord
            {
                EntryKind = "METHOD",
                GroupKey = "price-update",
                ProcessKey = "price-update",
                ParentExecutionId = execId,
                ExecutionId = execId,
                MethodName = methodName,
                TriggerType = trig,
                ConfigVersion = cfgVer,
                Module = "BULK_PRICE",
                JobId = "bulk-price-update",
                TenantId = tenant.Id,
                CompanyDb = tenant.CompanyDb,
                DocumentType = "METHOD",
                DocumentNumber = methodName,
                Status = status,
                StartUtc = startUtc,
                EndUtc = endUtc,
                ProcessedCount = stats.Processed,
                SuccessCount = stats.Success,
                FailedCount = stats.Failed,
                SkippedCount = stats.Skipped,
                SapResponse = stats.LastResponse,
                ErrorDetails = stats.LastError
            });
        }

        private static void RecordDocResult(BulkPriceBatch batch, BulkPriceLine line, string methodTag, SlHttpResult res, DateTime docStart,
            string execId, TenantContext tenant, int cfgVer, string trig)
        {
            ModuleExecutionTracker.RecordExecution(new ModuleExecutionRecord
            {
                EntryKind = "DOCUMENT",
                GroupKey = "price-update",
                ProcessKey = "price-update",
                ParentExecutionId = execId,
                MethodName = methodTag,
                TriggerType = trig,
                ConfigVersion = cfgVer,
                Module = "BULK_PRICE",
                JobId = "bulk-price-update",
                ExecutionId = execId,
                TenantId = tenant.Id,
                CompanyDb = tenant.CompanyDb,
                DocumentType = "SBO_PL",
                DocumentNumber = $"{batch.HdrDocEntry}:{line.LineId} ({line.ItemCode})",
                Status = res.Ok ? "OK" : "FAILED",
                StartUtc = docStart,
                EndUtc = DateTime.UtcNow,
                SapResponse = res.Ok ? "Updated" : res.ErrorMessage,
                ErrorCategory = res.Ok ? string.Empty : res.Category.ToString(),
                ErrorDetails = res.Ok ? string.Empty : res.ErrorMessage,
                RetryEligible = !res.Ok && res.Category == ModuleErrorCategory.Connection
            });
        }

        private static List<BulkPriceBatch> QueryPendingBatches(TenantContext tenant, int batchSize)
        {
            var dict = new Dictionary<int, BulkPriceBatch>();
            int limit = Math.Max(1, Math.Min(2000, batchSize <= 0 ? 15 : batchSize * 20));
            using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
            {
                conn.Open();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = $@"
SELECT H.""DocEntry"", L.""LineId"", L.""U_ICode"",
       IFNULL(L.""U_PLIST"", '') AS ""U_PLIST"", IFNULL(L.""U_NPrice"", 0) AS ""U_NPrice"",
       IFNULL(L.""U_MPricelt"", '') AS ""U_MPricelt"", IFNULL(L.""U_MNprice"", 0) AS ""U_MNprice"",
       IFNULL(L.""U_VCode"", '') AS ""U_VCode"", IFNULL(L.""U_VPrice"", 0) AS ""U_VPrice""
FROM ""@SBO_PL"" H
INNER JOIN ""@SBO_PL_C0"" L ON H.""DocEntry"" = L.""DocEntry""
WHERE IFNULL(H.""U_BPS"", 'No') = 'Yes'
  AND IFNULL(H.""U_DocSts"", '') <> 'Closed'
  AND IFNULL(L.""U_Status"", 'No') <> 'Yes'
  AND IFNULL(L.""U_ICode"", '') <> ''
ORDER BY H.""DocEntry"", L.""LineId""
LIMIT {limit}";
                    using (var rdr = cmd.ExecuteReader())
                    {
                        while (rdr.Read())
                        {
                            int de = Convert.ToInt32(rdr["DocEntry"], CultureInfo.InvariantCulture);
                            if (!dict.TryGetValue(de, out var b))
                            {
                                b = new BulkPriceBatch { HdrDocEntry = de };
                                dict[de] = b;
                            }
                            b.Lines.Add(new BulkPriceLine
                            {
                                LineId = Convert.ToInt32(rdr["LineId"], CultureInfo.InvariantCulture),
                                ItemCode = Convert.ToString(rdr["U_ICode"])?.Trim() ?? string.Empty,
                                PriceList = Convert.ToString(rdr["U_PLIST"])?.Trim() ?? string.Empty,
                                NewPrice = SafeDouble(rdr["U_NPrice"]),
                                MinistryPriceList = Convert.ToString(rdr["U_MPricelt"])?.Trim() ?? string.Empty,
                                MinistryPrice = SafeDouble(rdr["U_MNprice"]),
                                VendorCode = Convert.ToString(rdr["U_VCode"])?.Trim() ?? string.Empty,
                                VendorPrice = SafeDouble(rdr["U_VPrice"])
                            });
                        }
                    }
                }
            }
            return dict.Values.ToList();
        }

        private static void WritebackLineStatus(TenantContext tenant, int docEntry, int lineId, bool ok, string remark)
        {
            using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
            {
                conn.Open();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "UPDATE \"@SBO_PL_C0\" SET \"U_Status\" = ?, \"U_Remarks\" = ? WHERE \"DocEntry\" = ? AND \"LineId\" = ?";
                    AddParam(cmd, ok ? "Yes" : "No");
                    AddParam(cmd, remark ?? string.Empty);
                    AddParam(cmd, docEntry);
                    AddParam(cmd, lineId);
                    cmd.ExecuteNonQuery();
                }
            }
        }

        private static void WritebackHeaderStatus(TenantContext tenant, int docEntry, bool closed, string msg)
        {
            using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
            {
                conn.Open();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = closed
                        ? "UPDATE \"@SBO_PL\" SET \"U_DocSts\" = 'Closed', \"U_BPS\" = 'No', \"U_Serstat\" = ? WHERE \"DocEntry\" = ?"
                        : "UPDATE \"@SBO_PL\" SET \"U_BPS\" = 'No', \"U_Serstat\" = ? WHERE \"DocEntry\" = ?";
                    AddParam(cmd, msg ?? string.Empty);
                    AddParam(cmd, docEntry);
                    cmd.ExecuteNonQuery();
                }
            }
        }

        private static void AddParam(IDbCommand cmd, object value)
        {
            var p = cmd.CreateParameter();
            p.Value = value ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }

        private static double SafeDouble(object v) =>
            v == null || v == DBNull.Value ? 0 : (double.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out double d) ? d : 0);
    }
}
