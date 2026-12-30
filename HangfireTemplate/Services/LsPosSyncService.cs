using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using HangfireTemplate.Config;
using HangfireTemplate.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace HangfireTemplate.Services
{
    public static class LsPosSyncService
    {
        public sealed class LsStagingDocument
        {
            public int StagingDocEntry { get; set; }
            public string CardCode { get; set; } = string.Empty;
            public string CardName { get; set; } = string.Empty;
            public string DocDateYmd { get; set; } = string.Empty;
            public string ReceiptNo { get; set; } = string.Empty;
            public int BranchId { get; set; }
            public int RoundingConsider { get; set; } = 1;
            public double RoundingDiffAmount { get; set; }
            public List<LsStagingLine> Lines { get; set; } = new List<LsStagingLine>();
        }

        public sealed class LsStagingLine
        {
            public int LineId { get; set; }
            public string ItemCode { get; set; } = string.Empty;
            public double Quantity { get; set; }
            public double UnitPrice { get; set; }
            public double DiscountPercent { get; set; }
            public string TaxCode { get; set; } = "X0";
            public int UoMEntry { get; set; }
            public double LineTotal { get; set; }
        }

        // Test hooks
        internal static Func<TenantContext, string, List<LsStagingDocument>> QueryPendingDocsOverride;
        internal static Func<TenantContext, string, int, (int DocEntry, string DocNum)?> FindExistingSapDocOverride;
        internal static Action<TenantContext, string, int, int, string> WritebackSuccessOverride;
        internal static Action<TenantContext, string, int, string> WritebackErrorOverride;

        [Hangfire.Queue("continuous")]
        [Hangfire.DisableConcurrentExecution(timeoutInSeconds: 600)]
        public static string RunInvoices(bool manualTrigger = false) => RunDocumentType("INV", "ls-pos-ar-invoice", manualTrigger);

        [Hangfire.Queue("continuous")]
        [Hangfire.DisableConcurrentExecution(timeoutInSeconds: 600)]
        public static string RunCreditNotes(bool manualTrigger = false) => RunDocumentType("CRN", "ls-pos-ar-credit-note", manualTrigger);

        internal static Dictionary<string, object> BuildSalesPayload(LsStagingDocument doc, string defaultTaxCode)
        {
            var payload = new Dictionary<string, object>
            {
                ["CardCode"] = doc.CardCode,
                ["CardName"] = doc.CardName,
                ["DocDate"] = doc.DocDateYmd,
                ["TaxDate"] = doc.DocDateYmd,
                ["DocDueDate"] = doc.DocDateYmd,
                ["JournalMemo"] = doc.ReceiptNo
            };
            if (doc.BranchId > 0)
                payload["BPL_IDAssignedToInvoice"] = doc.BranchId;
            if (doc.RoundingConsider == 0)
            {
                payload["Rounding"] = "tYES";
                payload["RoundingDiffAmount"] = doc.RoundingDiffAmount;
            }

            var lines = new List<Dictionary<string, object>>();
            foreach (var ln in doc.Lines)
            {
                lines.Add(new Dictionary<string, object>
                {
                    ["ItemCode"] = ln.ItemCode,
                    ["Quantity"] = ln.Quantity,
                    ["UnitPrice"] = ln.UnitPrice,
                    ["DiscountPercent"] = ln.DiscountPercent,
                    ["TaxCode"] = string.IsNullOrWhiteSpace(ln.TaxCode) ? (string.IsNullOrWhiteSpace(defaultTaxCode) ? "X0" : defaultTaxCode) : ln.TaxCode,
                    ["UoMEntry"] = ln.UoMEntry,
                    ["LineTotal"] = ln.LineTotal,
                    ["U_LSLINE"] = ln.LineId.ToString(CultureInfo.InvariantCulture),
                    ["U_LSENTRY"] = doc.StagingDocEntry.ToString(CultureInfo.InvariantCulture)
                });
            }
            payload["DocumentLines"] = lines;
            return payload;
        }

        private static string RunDocumentType(string kind, string jobId, bool manualTrigger)
        {
            string moduleKey = kind == "INV" ? "LS_POS_INV" : "LS_POS_CRN";
            string procKey = kind == "INV" ? "ls-pos-invoice" : "ls-pos-credit-note";
            var envCfg = CentralConfigProvider.GetActiveConfig();
            var ls = envCfg?.LsPos ?? new LsPosSettings();
            bool childEn = kind == "INV" ? ls.InvoicesEnabled : ls.CreditNotesEnabled;
            if (!manualTrigger && !ModuleExecutionTracker.IsEffectiveProcessActive("ls-pos", procKey, moduleKey, ls.GroupEnabled && ls.Enabled, childEn))
                return $"{procKey}: inactive/paused";

            string slEndpoint = kind == "INV" ? "Invoices" : "CreditNotes";
            string docTable = kind == "INV" ? "OINV" : "ORIN";
            string lineTable = kind == "INV" ? "INV1" : "RIN1";
            string stgHdr = kind == "INV" ? "@10X_OLST" : "@10X_OLCN";
            string stgLine = kind == "INV" ? "@10X_LST1" : "@10X_LCN1";

            var tenants = ModuleExecutionTracker.GetEnabledTenants();
            if (tenants.Count == 0) return $"{moduleKey}: no enabled tenants";

            int posted = 0, uncertain = 0, duplicates = 0, failed = 0;
            foreach (var tenant in tenants)
            {
                string execId = $"{moduleKey}-{tenant.Id}-{DateTime.UtcNow:yyyyMMddHHmmss}";
                if (!ModuleExecutionTracker.TryAcquireLock(moduleKey, tenant.Id, execId, TimeSpan.FromMinutes(20)))
                    continue;

                DateTime jobStart = DateTime.UtcNow;
                ModuleExecutionTracker.MarkJobStarted(procKey, kind == "INV" ? "LS POS A/R Invoice" : "LS POS A/R Credit Note", tenant.Id, execId, Math.Max(1, ls.MaxWorkers));
                string cookie = string.Empty;
                try
                {
                    using (TenXLogger.BeginTenantScope(tenant.Id, tenant.CompanyDb))
                    {
                        var docs = QueryPendingDocsOverride != null
                            ? QueryPendingDocsOverride(tenant, kind)
                            : QueryPendingStagingDocs(tenant, kind, ls.BatchSize);

                        TenXLogger.Info("LsPos", execId, tenant.Id, tenant.CompanyDb, $"{moduleKey}_START",
                            $"Trigger={(manualTrigger ? "manual" : "continuous")} CfgVer={envCfg?.ConfigVersion ?? 0} Kind={kind} Pending={docs.Count}");

                        foreach (var doc in docs)
                        {
                            DateTime docStart = DateTime.UtcNow;

                            // 1. Pre-POST duplicate check by U_LSENTRY
                            if (ls.PrePostDuplicateCheck)
                            {
                                var existing = FindExistingSapDocOverride != null
                                    ? FindExistingSapDocOverride(tenant, kind, doc.StagingDocEntry)
                                    : FindExistingSapDocByLsEntry(tenant, docTable, lineTable, doc.StagingDocEntry);

                                if (existing.HasValue && existing.Value.DocEntry > 0)
                                {
                                    duplicates++;
                                    WritebackSuccess(tenant, stgHdr, stgLine, doc.StagingDocEntry, existing.Value.DocEntry, existing.Value.DocNum);
                                    TenXLogger.Info("LsPos", execId, doc.StagingDocEntry.ToString(CultureInfo.InvariantCulture), existing.Value.DocEntry.ToString(CultureInfo.InvariantCulture),
                                        "DUPLICATE_LINKED", $"Kind={kind} StagingEntry={doc.StagingDocEntry} SapDocEntry={existing.Value.DocEntry} SapDocNum={existing.Value.DocNum}");
                                    ModuleExecutionTracker.RecordExecution(new ModuleExecutionRecord
                                    {
                                        EntryKind = "DOCUMENT",
                                        GroupKey = "ls-pos",
                                        ProcessKey = procKey,
                                        TriggerType = manualTrigger ? "manual" : "continuous",
                                        ConfigVersion = envCfg?.ConfigVersion ?? 0,
                                        Module = moduleKey,
                                        JobId = jobId,
                                        ExecutionId = execId,
                                        TenantId = tenant.Id,
                                        CompanyDb = tenant.CompanyDb,
                                        DocumentType = kind,
                                        DocumentNumber = doc.StagingDocEntry.ToString(CultureInfo.InvariantCulture),
                                        Status = "DUPLICATE",
                                        StartUtc = docStart,
                                        EndUtc = DateTime.UtcNow,
                                        SapDocEntry = existing.Value.DocEntry.ToString(CultureInfo.InvariantCulture),
                                        SapDocNum = existing.Value.DocNum,
                                        ErrorCategory = ModuleErrorCategory.Duplicate.ToString(),
                                        RecoveryStatus = "Linked existing SAP document"
                                    });
                                    continue;
                                }
                            }

                            // 2. Service Layer POST (retry ONLY on pure connection error, NEVER on Timeout/IsUncertain)
                            var payload = BuildSalesPayload(doc, ls.DefaultTaxCode);
                            SlHttpResult res = null;
                            int maxAttempts = 1 + Math.Max(0, Math.Min(3, ls.RetryCount));
                            for (int att = 1; att <= maxAttempts; att++)
                            {
                                res = ModuleServiceLayerClient.Send("POST", tenant.ServiceLayerUrl, slEndpoint,
                                    JsonConvert.SerializeObject(payload), ref cookie, tenant.CompanyDb, tenant.SapUser, tenant.SapPassword, ls.ServiceLayerTimeoutSeconds);
                                if (res.Ok || res.IsUncertain || res.Category != ModuleErrorCategory.Connection) break;
                            }

                            if (res.Ok)
                            {
                                posted++;
                                var created = ExtractDocEntryAndNum(res.Body) ?? FindExistingSapDoc(tenant, kind, docTable, lineTable, doc.StagingDocEntry);
                                int sapDe = created?.DocEntry ?? 0;
                                string sapDn = created?.DocNum ?? string.Empty;
                                WritebackSuccess(tenant, stgHdr, stgLine, doc.StagingDocEntry, sapDe, sapDn);
                                ModuleExecutionTracker.RecordExecution(new ModuleExecutionRecord
                                {
                                    EntryKind = "DOCUMENT",
                                    GroupKey = "ls-pos",
                                    ProcessKey = procKey,
                                    TriggerType = manualTrigger ? "manual" : "continuous",
                                    ConfigVersion = envCfg?.ConfigVersion ?? 0,
                                    Module = moduleKey,
                                    JobId = jobId,
                                    ExecutionId = execId,
                                    TenantId = tenant.Id,
                                    CompanyDb = tenant.CompanyDb,
                                    DocumentType = kind,
                                    DocumentNumber = doc.StagingDocEntry.ToString(CultureInfo.InvariantCulture),
                                    Status = "OK",
                                    StartUtc = docStart,
                                    EndUtc = DateTime.UtcNow,
                                    SapDocEntry = sapDe.ToString(CultureInfo.InvariantCulture),
                                    SapDocNum = sapDn,
                                    SapResponse = "Created"
                                });
                            }
                            else if (res.IsUncertain)
                            {
                                // NEVER blind-retry on timeout/uncertain: reconcile first
                                var reconciled = ls.ReconcileOnTimeout
                                    ? FindExistingSapDoc(tenant, kind, docTable, lineTable, doc.StagingDocEntry)
                                    : null;

                                if (reconciled.HasValue && reconciled.Value.DocEntry > 0)
                                {
                                    posted++;
                                    WritebackSuccess(tenant, stgHdr, stgLine, doc.StagingDocEntry, reconciled.Value.DocEntry, reconciled.Value.DocNum);
                                    ModuleExecutionTracker.RecordExecution(new ModuleExecutionRecord
                                    {
                                        EntryKind = "RECOVERY",
                                        GroupKey = "ls-pos",
                                        ProcessKey = procKey,
                                        TriggerType = manualTrigger ? "manual" : "continuous",
                                        ConfigVersion = envCfg?.ConfigVersion ?? 0,
                                        Module = moduleKey,
                                        JobId = jobId,
                                        ExecutionId = execId,
                                        TenantId = tenant.Id,
                                        CompanyDb = tenant.CompanyDb,
                                        DocumentType = kind,
                                        DocumentNumber = doc.StagingDocEntry.ToString(CultureInfo.InvariantCulture),
                                        Status = "RECOVERED",
                                        StartUtc = docStart,
                                        EndUtc = DateTime.UtcNow,
                                        SapDocEntry = reconciled.Value.DocEntry.ToString(CultureInfo.InvariantCulture),
                                        SapDocNum = reconciled.Value.DocNum,
                                        ErrorCategory = ModuleErrorCategory.Timeout.ToString(),
                                        RecoveryStatus = "Reconciled after timeout without re-POST"
                                    });
                                }
                                else
                                {
                                    uncertain++;
                                    string errText = "UNCERTAIN_TIMEOUT (DO NOT REPOST WITHOUT RECONCILE): " + res.ErrorMessage;
                                    WritebackError(tenant, stgHdr, doc.StagingDocEntry, errText);
                                    ModuleExecutionTracker.RecordExecution(new ModuleExecutionRecord
                                    {
                                        EntryKind = "DOCUMENT",
                                        GroupKey = "ls-pos",
                                        ProcessKey = procKey,
                                        TriggerType = manualTrigger ? "manual" : "continuous",
                                        ConfigVersion = envCfg?.ConfigVersion ?? 0,
                                        Module = moduleKey,
                                        JobId = jobId,
                                        ExecutionId = execId,
                                        TenantId = tenant.Id,
                                        CompanyDb = tenant.CompanyDb,
                                        DocumentType = kind,
                                        DocumentNumber = doc.StagingDocEntry.ToString(CultureInfo.InvariantCulture),
                                        Status = "UNCERTAIN",
                                        StartUtc = docStart,
                                        EndUtc = DateTime.UtcNow,
                                        ErrorCategory = ModuleErrorCategory.Uncertain.ToString(),
                                        ErrorDetails = errText,
                                        RetryEligible = false,
                                        RecoveryStatus = "Held for reconciliation"
                                    });
                                }
                            }
                            else
                            {
                                failed++;
                                WritebackError(tenant, stgHdr, doc.StagingDocEntry, res.ErrorMessage);
                                ModuleExecutionTracker.RecordExecution(new ModuleExecutionRecord
                                {
                                    EntryKind = "DOCUMENT",
                                    GroupKey = "ls-pos",
                                    ProcessKey = procKey,
                                    TriggerType = manualTrigger ? "manual" : "continuous",
                                    ConfigVersion = envCfg?.ConfigVersion ?? 0,
                                    Module = moduleKey,
                                    JobId = jobId,
                                    ExecutionId = execId,
                                    TenantId = tenant.Id,
                                    CompanyDb = tenant.CompanyDb,
                                    DocumentType = kind,
                                    DocumentNumber = doc.StagingDocEntry.ToString(CultureInfo.InvariantCulture),
                                    Status = "FAILED",
                                    StartUtc = docStart,
                                    EndUtc = DateTime.UtcNow,
                                    ErrorCategory = res.Category.ToString(),
                                    ErrorDetails = res.ErrorMessage,
                                    RetryEligible = res.Category == ModuleErrorCategory.Connection
                                });
                            }
                        }

                        ModuleExecutionTracker.MarkJobFinished(procKey, failed == 0 && uncertain == 0,
                            (failed + uncertain) > 0 ? $"failed={failed}, uncertain={uncertain}" : null,
                            posted + duplicates + uncertain + failed, posted + duplicates, failed, uncertain, 0,
                            $"Posted={posted}, Dup={duplicates}, Uncertain={uncertain}, Failed={failed}");
                        TenXLogger.Info("LsPos", execId, tenant.Id, tenant.CompanyDb, $"{moduleKey}_DONE",
                            $"Posted={posted}, Duplicates={duplicates}, Uncertain={uncertain}, Failed={failed}");
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    ModuleExecutionTracker.MarkJobFinished(moduleKey, false, ex.Message);
                    TenXLogger.Error("LsPos", execId, tenant.Id, tenant.CompanyDb, $"{moduleKey}_ERROR", TenXLogger.Redact(ex.Message), ex);
                }
                finally
                {
                    ModuleServiceLayerClient.Logout(tenant.ServiceLayerUrl, cookie);
                    ModuleExecutionTracker.ReleaseLock(moduleKey, tenant.Id, execId);
                }
            }
            return $"{moduleKey}: posted={posted}, duplicates={duplicates}, uncertain={uncertain}, failed={failed}";
        }

        private static (int DocEntry, string DocNum)? FindExistingSapDoc(TenantContext tenant, string kind, string docTable, string lineTable, int lsEntry)
        {
            return FindExistingSapDocOverride != null
                ? FindExistingSapDocOverride(tenant, kind, lsEntry)
                : FindExistingSapDocByLsEntry(tenant, docTable, lineTable, lsEntry);
        }

        private static (int DocEntry, string DocNum)? ExtractDocEntryAndNum(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try
            {
                var jo = JObject.Parse(json);
                int de = jo["DocEntry"]?.ToObject<int>() ?? 0;
                string dn = jo["DocNum"]?.ToString() ?? string.Empty;
                if (de > 0) return (de, dn);
            }
            catch { }
            return null;
        }

        private static List<LsStagingDocument> QueryPendingStagingDocs(TenantContext tenant, string kind, int batchSize)
        {
            var docs = new List<LsStagingDocument>();
            string spDocNum = kind == "INV" ? "SBO_ARINVOICECREATION_DOCNUM" : "SBO_ARCREDITCREATION_DOCNUM";
            string spLines = kind == "INV" ? "SBO_ARINVOICECREATION" : "SBO_ARCREDITMEMOCREATION";
            int limit = Math.Max(1, Math.Min(500, batchSize <= 0 ? 50 : batchSize));

            using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
            {
                conn.Open();
                var docEntries = new List<int>();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = $"CALL \"{spDocNum}\"()";
                    using (var rdr = cmd.ExecuteReader())
                    {
                        while (rdr.Read() && docEntries.Count < limit)
                        {
                            docEntries.Add(Convert.ToInt32(rdr["DocEntry"], CultureInfo.InvariantCulture));
                        }
                    }
                }

                foreach (int de in docEntries)
                {
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = $"CALL \"{spLines}\"(?)";
                        var p = cmd.CreateParameter();
                        p.Value = de.ToString(CultureInfo.InvariantCulture);
                        cmd.Parameters.Add(p);

                        LsStagingDocument cur = null;
                        using (var rdr = cmd.ExecuteReader())
                        {
                            while (rdr.Read())
                            {
                                if (cur == null)
                                {
                                    cur = new LsStagingDocument
                                    {
                                        StagingDocEntry = de,
                                        CardCode = Convert.ToString(rdr["U_CCODE"])?.Trim() ?? string.Empty,
                                        CardName = Convert.ToString(rdr["U_CNAME"])?.Trim() ?? string.Empty,
                                        DocDateYmd = FormatDateYmd(rdr["U_PDATE"]),
                                        ReceiptNo = Convert.ToString(rdr["U_RCPT"])?.Trim() ?? string.Empty,
                                        BranchId = SafeInt(rdr["U_BRANCH"]),
                                        RoundingConsider = SafeInt(rdr["RondingConsider"], 1),
                                        RoundingDiffAmount = SafeDouble(rdr["U_ROUNDAMT"])
                                    };
                                }
                                cur.Lines.Add(new LsStagingLine
                                {
                                    LineId = SafeInt(rdr["LineId"]),
                                    ItemCode = Convert.ToString(rdr["U_ITEMCODE"])?.Trim() ?? string.Empty,
                                    Quantity = SafeDouble(rdr["U_QTY"]),
                                    UnitPrice = SafeDouble(rdr["U_UPRICE"]),
                                    DiscountPercent = SafeDouble(rdr["DiscountPercent"]),
                                    UoMEntry = SafeInt(rdr["UomEntry"]),
                                    LineTotal = SafeDouble(rdr["U_LNTOTAL"])
                                });
                            }
                        }
                        if (cur != null && cur.Lines.Count > 0) docs.Add(cur);
                    }
                }
            }
            return docs;
        }

        private static (int DocEntry, string DocNum)? FindExistingSapDocByLsEntry(TenantContext tenant, string docTable, string lineTable, int lsEntry)
        {
            using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
            {
                conn.Open();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = $@"
SELECT MAX(T0.""DocEntry"") AS ""DocEntry"", MAX(CAST(T0.""DocNum"" AS NVARCHAR(50))) AS ""DocNum""
FROM ""{docTable}"" T0
INNER JOIN ""{lineTable}"" T1 ON T0.""DocEntry"" = T1.""DocEntry""
WHERE T1.""U_LSENTRY"" = ? AND IFNULL(T0.""CANCELED"", 'N') = 'N'";
                    var p = cmd.CreateParameter();
                    p.Value = lsEntry.ToString(CultureInfo.InvariantCulture);
                    cmd.Parameters.Add(p);
                    using (var rdr = cmd.ExecuteReader())
                    {
                        if (rdr.Read() && rdr["DocEntry"] != DBNull.Value)
                        {
                            int de = Convert.ToInt32(rdr["DocEntry"], CultureInfo.InvariantCulture);
                            if (de > 0) return (de, Convert.ToString(rdr["DocNum"]) ?? string.Empty);
                        }
                    }
                }
            }
            return null;
        }

        private static void WritebackSuccess(TenantContext tenant, string stgHdr, string stgLine, int lsDocEntry, int sapDocEntry, string sapDocNum)
        {
            if (WritebackSuccessOverride != null)
            {
                WritebackSuccessOverride(tenant, stgHdr == "@10X_OLST" ? "INV" : "CRN", lsDocEntry, sapDocEntry, sapDocNum);
                return;
            }
            if (sapDocEntry <= 0) return;
            string lineTable = stgLine == "@10X_LST1" ? "INV1" : "RIN1";
            using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
            {
                conn.Open();
                int affected = 0;
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = $"UPDATE \"{stgLine}\" SET \"U_STATUS\" = ? WHERE \"DocEntry\" = ? AND \"LineId\" IN (SELECT \"U_LSLINE\" FROM \"{lineTable}\" WHERE \"DocEntry\" = ? AND IFNULL(\"U_LSLINE\", '') <> '')";
                    var p1 = cmd.CreateParameter(); p1.Value = sapDocEntry.ToString(CultureInfo.InvariantCulture); cmd.Parameters.Add(p1);
                    var p2 = cmd.CreateParameter(); p2.Value = lsDocEntry; cmd.Parameters.Add(p2);
                    var p3 = cmd.CreateParameter(); p3.Value = sapDocEntry; cmd.Parameters.Add(p3);
                    affected = cmd.ExecuteNonQuery();
                }
                if (affected == 0)
                {
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = $"UPDATE \"{stgLine}\" SET \"U_STATUS\" = ? WHERE \"DocEntry\" = ?";
                        var p1 = cmd.CreateParameter(); p1.Value = sapDocEntry.ToString(CultureInfo.InvariantCulture); cmd.Parameters.Add(p1);
                        var p2 = cmd.CreateParameter(); p2.Value = lsDocEntry; cmd.Parameters.Add(p2);
                        cmd.ExecuteNonQuery();
                    }
                }
            }
        }

        public static int ReconcileUncertain(string kind)
        {
            string moduleKey = kind == "CRN" ? "LS_POS_CRN" : "LS_POS_INV";
            string docTable = kind == "CRN" ? "ORIN" : "OINV";
            string lineTable = kind == "CRN" ? "RIN1" : "INV1";
            string stgHdr = kind == "CRN" ? "@10X_OLCN" : "@10X_OLST";
            string stgLine = kind == "CRN" ? "@10X_LCN1" : "@10X_LST1";
            int recovered = 0;
            var uncertain = ModuleExecutionTracker.QueryHistory(module: moduleKey, status: "UNCERTAIN", maxRows: 100);
            var tenants = ModuleExecutionTracker.GetEnabledTenants().ToDictionary(t => t.Id, StringComparer.OrdinalIgnoreCase);
            foreach (var rec in uncertain)
            {
                if (!int.TryParse(rec.DocumentNumber, out int lsDe) || !tenants.TryGetValue(rec.TenantId ?? string.Empty, out var tenant))
                    continue;
                var found = FindExistingSapDoc(tenant, kind, docTable, lineTable, lsDe);
                if (found.HasValue && found.Value.DocEntry > 0)
                {
                    WritebackSuccess(tenant, stgHdr, stgLine, lsDe, found.Value.DocEntry, found.Value.DocNum);
                    recovered++;
                    ModuleExecutionTracker.RecordExecution(new ModuleExecutionRecord
                    {
                        EntryKind = "RECOVERY",
                        Module = moduleKey,
                        JobId = rec.JobId,
                        ExecutionId = "RECON-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"),
                        TenantId = tenant.Id,
                        CompanyDb = tenant.CompanyDb,
                        DocumentType = kind,
                        DocumentNumber = rec.DocumentNumber,
                        Status = "RECOVERED",
                        StartUtc = DateTime.UtcNow,
                        EndUtc = DateTime.UtcNow,
                        SapDocEntry = found.Value.DocEntry.ToString(CultureInfo.InvariantCulture),
                        SapDocNum = found.Value.DocNum,
                        RecoveryStatus = "Recovered via manual/operator reconciliation"
                    });
                }
            }
            return recovered;
        }

        private static void WritebackError(TenantContext tenant, string stgHdr, int lsDocEntry, string error)
        {
            if (WritebackErrorOverride != null)
            {
                WritebackErrorOverride(tenant, stgHdr == "@10X_OLST" ? "INV" : "CRN", lsDocEntry, error);
                return;
            }
            string msg = (error ?? string.Empty);
            if (msg.Length > 253) msg = msg.Substring(0, 253);
            using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
            {
                conn.Open();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = $"UPDATE \"{stgHdr}\" SET \"U_SAPSTATUS\" = ? WHERE \"DocEntry\" = ?";
                    var p1 = cmd.CreateParameter(); p1.Value = msg; cmd.Parameters.Add(p1);
                    var p2 = cmd.CreateParameter(); p2.Value = lsDocEntry; cmd.Parameters.Add(p2);
                    cmd.ExecuteNonQuery();
                }
            }
        }

        private static string FormatDateYmd(object val)
        {
            if (val == null || val == DBNull.Value) return DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (val is DateTime dt) return dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            return DateTime.TryParse(Convert.ToString(val, CultureInfo.InvariantCulture), out DateTime parsed)
                ? parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        private static int SafeInt(object v, int fallback = 0) =>
            v == null || v == DBNull.Value ? fallback : (int.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out int i) ? i : fallback);

        private static double SafeDouble(object v, double fallback = 0) =>
            v == null || v == DBNull.Value ? fallback : (double.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out double d) ? d : fallback);
    }
}
