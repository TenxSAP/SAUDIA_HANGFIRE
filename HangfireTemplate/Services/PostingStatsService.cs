using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Configuration;
using System.Data;
using System.Data.SqlClient;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using HangfireTemplate.Config;
using Newtonsoft.Json.Linq;

namespace HangfireTemplate.Services
{
    /// <summary>
    /// Single authoritative read-only statistics, reconciliation, and posting-health layer.
    ///
    /// Status mapping (matching Service1.vb and SP_TNX_BGPOST_CLAIM_PREPARE / SAVE_ONE / HDR_REFRESH):
    ///   Header (@TNX_BGPOST.U_STATUS / U_PRCSTS):
    ///     Open, Posting, Posted, Partially Posted, Failed, Closed, Cancelled
    ///   Line (@TNX_BGPOST1.U_DOCSTS / U_CURSTG / U_RESDE):
    ///     - Pending:    U_DOCSTS IN ('CAPTURED', 'QUEUED') AND COALESCE(U_CURSTG, '') &lt;&gt; 'QUEUED_FOR_RETRY' AND COALESCE(U_RESDE, '') = ''
    ///     - Processing: U_DOCSTS = 'PROCESSING'
    ///     - Posted:     U_DOCSTS IN ('COMPLETED', 'POSTED') OR COALESCE(U_RESDE, '') &lt;&gt; ''
    ///     - Failed:     U_DOCSTS IN ('FAILED', 'ERROR')
    ///     - Released:   U_DOCSTS IN ('CAPTURED', 'QUEUED') AND COALESCE(U_CURSTG, '') = 'QUEUED_FOR_RETRY'
    /// </summary>
    public static class PostingStatsService
    {
        private static readonly object CacheLock = new object();
        private static DateTime _cachedAtUtc = DateTime.MinValue;
        private static Dictionary<string, object> _cachedDashboardData;

        internal static Func<TenantContext, (bool Ok, string Error, Dictionary<string, object> Data)> HanaStatsOverrideForTesting;
        internal static Func<(bool Ok, string Error, Dictionary<string, object> Data)> HangfireStatsOverrideForTesting;
        internal static Func<TenantContext, string, (bool Ok, List<(int DocEntry, int DocNum, string CardCode, string DocDate)> Rows, string Error)> SlVerifyOverrideForTesting;

        public static void InvalidateCache()
        {
            lock (CacheLock)
            {
                _cachedAtUtc = DateTime.MinValue;
                _cachedDashboardData = null;
            }
        }

        public static List<Dictionary<string, string>> GetStatusMappingDocumentation()
        {
            return new List<Dictionary<string, string>>
            {
                new Dictionary<string, string> { { "Bucket", "Pending" }, { "Table", "@TNX_BGPOST1" }, { "Condition", "U_DOCSTS IN ('CAPTURED','QUEUED') AND U_CURSTG <> 'QUEUED_FOR_RETRY' AND U_RESDE = ''" } },
                new Dictionary<string, string> { { "Bucket", "Processing" }, { "Table", "@TNX_BGPOST1" }, { "Condition", "U_DOCSTS = 'PROCESSING'" } },
                new Dictionary<string, string> { { "Bucket", "Posted" }, { "Table", "@TNX_BGPOST1" }, { "Condition", "U_DOCSTS IN ('COMPLETED','POSTED') OR U_RESDE <> ''" } },
                new Dictionary<string, string> { { "Bucket", "Failed" }, { "Table", "@TNX_BGPOST1" }, { "Condition", "U_DOCSTS IN ('FAILED','ERROR')" } },
                new Dictionary<string, string> { { "Bucket", "Released" }, { "Table", "@TNX_BGPOST1" }, { "Condition", "U_DOCSTS IN ('CAPTURED','QUEUED') AND U_CURSTG = 'QUEUED_FOR_RETRY'" } },
                new Dictionary<string, string> { { "Bucket", "Header" }, { "Table", "@TNX_BGPOST" }, { "Condition", "U_STATUS (Open / Posting / Posted / Partially Posted / Failed / Closed)" } }
            };
        }

        public static Dictionary<string, object> GetDashboardData(bool bypassCache = false)
        {
            lock (CacheLock)
            {
                if (!bypassCache && _cachedDashboardData != null && (DateTime.UtcNow - _cachedAtUtc) < TimeSpan.FromSeconds(10))
                {
                    return _cachedDashboardData;
                }
            }

            var nowLocal = DateTime.Now;
            string tzOffset = TimeZoneInfo.Local.BaseUtcOffset >= TimeSpan.Zero
                ? "+" + TimeZoneInfo.Local.BaseUtcOffset.ToString(@"hh\:mm")
                : "-" + TimeZoneInfo.Local.BaseUtcOffset.ToString(@"hh\:mm");
            string asOf = nowLocal.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " (" + tzOffset + ")";

            var hangfire = ReadHangfireStorageStats();
            var tenantStats = new List<Dictionary<string, object>>();

            IReadOnlyList<TenantContext> allTenants = null;
            try { allTenants = TenantRegistry.LoadAllTenants(); } catch { }

            if (allTenants != null)
            {
                foreach (var t in allTenants)
                {
                    if (t == null) continue;
                    if (!t.Enabled)
                    {
                        tenantStats.Add(new Dictionary<string, object>
                        {
                            { "TenantId", t.Id },
                            { "Enabled", false },
                            { "Status", "disabled" },
                            { "Source", "tenants.config" },
                            { "AsOf", asOf }
                        });
                        continue;
                    }
                    tenantStats.Add(ReadTenantHanaStats(t, asOf));
                }
            }

            var result = new Dictionary<string, object>
            {
                { "AsOf", asOf },
                { "AsOfUtc", DateTime.UtcNow.ToString("O") },
                { "CacheSeconds", 10 },
                { "Hangfire", hangfire },
                { "Tenants", tenantStats },
                { "StatusMapping", GetStatusMappingDocumentation() }
            };

            lock (CacheLock)
            {
                _cachedAtUtc = DateTime.UtcNow;
                _cachedDashboardData = result;
            }
            return result;
        }

        public static Dictionary<string, object> ReconcileDashboard()
        {
            var pageData = GetDashboardData(bypassCache: false);
            var dbData = GetDashboardData(bypassCache: true);

            var comparisons = new List<Dictionary<string, object>>();
            var pageTenants = pageData["Tenants"] as List<Dictionary<string, object>> ?? new List<Dictionary<string, object>>();
            var dbTenants = dbData["Tenants"] as List<Dictionary<string, object>> ?? new List<Dictionary<string, object>>();

            bool allMatch = true;
            foreach (var dt in dbTenants)
            {
                string tid = Convert.ToString(dt["TenantId"]);
                if (!Convert.ToBoolean(dt["Enabled"])) continue;
                var pt = pageTenants.FirstOrDefault(x => string.Equals(Convert.ToString(x["TenantId"]), tid, StringComparison.OrdinalIgnoreCase));

                string[] keys = { "HeaderTotal", "LineTotal", "Pending", "Processing", "Posted", "Failed", "Released" };
                foreach (var k in keys)
                {
                    object pv = pt != null && pt.ContainsKey(k) ? pt[k] : null;
                    object dv = dt.ContainsKey(k) ? dt[k] : null;
                    bool m = Equals(Convert.ToString(pv), Convert.ToString(dv));
                    if (!m) allMatch = false;
                    comparisons.Add(new Dictionary<string, object>
                    {
                        { "TenantId", tid },
                        { "Metric", k },
                        { "PageValue", pv },
                        { "DbValue", dv },
                        { "Match", m }
                    });
                }
            }

            return new Dictionary<string, object>
            {
                { "CheckedAt", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) },
                { "AllMatch", allMatch },
                { "Items", comparisons }
            };
        }

        public static Dictionary<string, object> GetPostingHealth()
        {
            var checks = new List<Dictionary<string, object>>();
            IReadOnlyList<TenantContext> allTenants = null;
            try { allTenants = TenantRegistry.LoadAllTenants(); } catch { }

            var enabled = allTenants?.Where(t => t != null && t.Enabled).ToList() ?? new List<TenantContext>();
            if (enabled.Count == 0)
            {
                checks.Add(new Dictionary<string, object>
                {
                    { "Check", "EnabledTenants" },
                    { "Status", "WARN" },
                    { "Detail", "No enabled tenants in tenants.config." },
                    { "NextAction", "Enable at least one tenant in tenants.config." }
                });
            }

            foreach (var t in enabled)
            {
                var hStats = ReadTenantHanaStats(t, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                bool hOk = hStats.ContainsKey("Available") && Convert.ToBoolean(hStats["Available"]);
                if (!hOk)
                {
                    checks.Add(new Dictionary<string, object>
                    {
                        { "Tenant", t.Id },
                        { "Check", "HANA_Queue_And_Counts" },
                        { "Status", "FAIL" },
                        { "Detail", Convert.ToString(hStats.ContainsKey("Error") ? hStats["Error"] : "unavailable") },
                        { "NextAction", "Verify HANA connectivity and schema on IIS server." }
                    });
                    continue;
                }

                int stuck = Convert.ToInt32(hStats["StuckCount"]);
                int pending = Convert.ToInt32(hStats["Pending"]);
                int failed = Convert.ToInt32(hStats["Failed"]);
                bool reconciles = Convert.ToBoolean(hStats["Reconciles"]);

                checks.Add(new Dictionary<string, object>
                {
                    { "Tenant", t.Id },
                    { "Check", "Queue_And_Reconciliation" },
                    { "Status", (!reconciles || stuck > 0) ? "WARN" : "PASS" },
                    { "Detail", $"Pending={pending}, Processing={hStats["Processing"]}, Posted={hStats["Posted"]}, Failed={failed}, Released={hStats["Released"]}, Stuck={stuck}, Reconciles={reconciles}" },
                    { "NextAction", stuck > 0 ? "Release stuck claims or wait for StalePostingRecoveryMinutes." : "None" }
                });

                var mismatch = VerifyDocEntryAndMismatches(t);
                checks.Add(mismatch);
            }

            // Log cross-check
            var logTail = PostingLogger.ReadTail(100, "all", null);
            string lastErr = logTail?.StatusStrip?.LastError ?? string.Empty;
            string lastRun = logTail?.StatusStrip?.LastRunResult ?? "-";
            bool hasErr = !string.IsNullOrWhiteSpace(lastErr) && !string.Equals(lastErr, "None", StringComparison.OrdinalIgnoreCase);
            checks.Add(new Dictionary<string, object>
            {
                { "Check", "PostingLogs" },
                { "Status", hasErr ? "WARN" : "PASS" },
                { "Detail", $"LogFile={logTail?.MainLogPath}, LastRun={lastRun}, LastError={(string.IsNullOrWhiteSpace(lastErr) ? "None" : lastErr)}" },
                { "NextAction", hasErr ? "Inspect PostingErrors log for details." : "None" }
            });

            return new Dictionary<string, object>
            {
                { "CheckedAt", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) },
                { "Checks", checks }
            };
        }

        internal static Dictionary<string, object> VerifyDocEntryAndMismatches(TenantContext t)
        {
            if (SlVerifyOverrideForTesting != null)
            {
                var mockRes = SlVerifyOverrideForTesting(t, "VERIFY");
                return new Dictionary<string, object>
                {
                    { "Tenant", t.Id },
                    { "Check", "DocEntry_WriteBack_And_SAP_Verify" },
                    { "Status", mockRes.Ok ? "PASS" : "FAIL" },
                    { "Detail", mockRes.Ok ? $"Verified {mockRes.Rows.Count} posted document(s) in SAP." : mockRes.Error },
                    { "NextAction", mockRes.Ok ? "None" : "Reconcile posted rows missing in SAP or duplicate DocEntry." }
                };
            }

            try
            {
                var postedRows = new List<(int DocEntry, int LineId, int ApDocEntry, int ApDocNum)>();
                int missingDocEntryCount = 0;
                int dupDocEntryCount = 0;

                using (var conn = HanaConnectionFactory.CreateConnection(t.HanaConnection))
                {
                    conn.Open();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandTimeout = 30;
                        cmd.CommandText =
                            "SELECT COUNT(*) FROM \"@TNX_BGPOST1\" WHERE \"U_DOCSTS\" IN ('COMPLETED','POSTED') AND (COALESCE(\"U_RESDE\", '') = '' OR COALESCE(\"U_RESDN\", '') = '')";
                        missingDocEntryCount = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);

                        cmd.CommandText =
                            "SELECT COUNT(*) FROM (SELECT \"U_RESDE\" FROM \"@TNX_BGPOST1\" WHERE COALESCE(\"U_RESDE\", '') <> '' GROUP BY \"U_RESDE\" HAVING COUNT(*) > 1)";
                        dupDocEntryCount = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);

                        cmd.CommandText =
                            "SELECT TOP 20 \"DocEntry\", \"LineId\", CAST(\"U_RESDE\" AS INTEGER) AS \"ApDe\", CAST(COALESCE(\"U_RESDN\", '0') AS INTEGER) AS \"ApDn\" " +
                            "FROM \"@TNX_BGPOST1\" WHERE \"U_DOCSTS\" IN ('COMPLETED','POSTED') AND COALESCE(\"U_RESDE\", '') <> '' ORDER BY \"DocEntry\" DESC, \"LineId\" DESC";
                        using (var rdr = cmd.ExecuteReader())
                        {
                            while (rdr.Read())
                            {
                                postedRows.Add((
                                    Convert.ToInt32(rdr["DocEntry"], CultureInfo.InvariantCulture),
                                    Convert.ToInt32(rdr["LineId"], CultureInfo.InvariantCulture),
                                    Convert.ToInt32(rdr["ApDe"], CultureInfo.InvariantCulture),
                                    Convert.ToInt32(rdr["ApDn"], CultureInfo.InvariantCulture)));
                            }
                        }
                    }
                }

                string status = (missingDocEntryCount > 0 || dupDocEntryCount > 0) ? "FAIL" : "PASS";
                return new Dictionary<string, object>
                {
                    { "Tenant", t.Id },
                    { "Check", "DocEntry_WriteBack_And_Duplicates" },
                    { "Status", status },
                    { "Detail", $"RecentPosted={postedRows.Count}, PostedMissingDocEntryOrNum={missingDocEntryCount}, DuplicateApDocEntry={dupDocEntryCount}" },
                    { "NextAction", status == "PASS" ? "None" : "Investigate rows with missing U_RESDE/U_RESDN or duplicate AP DocEntry." }
                };
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object>
                {
                    { "Tenant", t.Id },
                    { "Check", "DocEntry_WriteBack_And_Duplicates" },
                    { "Status", "FAIL" },
                    { "Detail", "unavailable: " + TenXLogger.Redact(ex.Message) },
                    { "NextAction", "Check HANA connectivity from IIS server." }
                };
            }
        }

        private static Dictionary<string, object> ReadTenantHanaStats(TenantContext t, string asOf)
        {
            if (HanaStatsOverrideForTesting != null)
            {
                var ov = HanaStatsOverrideForTesting(t);
                if (!ov.Ok)
                {
                    return new Dictionary<string, object>
                    {
                        { "TenantId", t.Id },
                        { "Enabled", true },
                        { "Available", false },
                        { "Status", "unavailable: " + ov.Error },
                        { "Error", "unavailable: " + ov.Error },
                        { "Source", "HANA (" + t.CompanyDb + ")" },
                        { "AsOf", asOf }
                    };
                }
                ov.Data["TenantId"] = t.Id;
                ov.Data["Enabled"] = true;
                ov.Data["Available"] = true;
                ov.Data["Source"] = "HANA (" + t.CompanyDb + ")";
                ov.Data["AsOf"] = asOf;
                int p = ov.Data.ContainsKey("Pending") ? Convert.ToInt32(ov.Data["Pending"]) : 0;
                int pr = ov.Data.ContainsKey("Processing") ? Convert.ToInt32(ov.Data["Processing"]) : 0;
                int po = ov.Data.ContainsKey("Posted") ? Convert.ToInt32(ov.Data["Posted"]) : 0;
                int fa = ov.Data.ContainsKey("Failed") ? Convert.ToInt32(ov.Data["Failed"]) : 0;
                int re = ov.Data.ContainsKey("Released") ? Convert.ToInt32(ov.Data["Released"]) : 0;
                int tot = ov.Data.ContainsKey("LineTotal") ? Convert.ToInt32(ov.Data["LineTotal"]) : (p + pr + po + fa + re);
                ov.Data["Reconciles"] = (p + pr + po + fa + re == tot);
                ov.Data["ReconcileDiff"] = tot - (p + pr + po + fa + re);
                return ov.Data;
            }

            try
            {
                int cmdTimeout = 60;
                int.TryParse(ConfigurationManager.AppSettings["HanaCommandTimeoutSeconds"], out cmdTimeout);
                if (cmdTimeout < 10) cmdTimeout = 60;

                int staleMins = 30;
                int.TryParse(ConfigurationManager.AppSettings["StalePostingRecoveryMinutes"], out staleMins);
                if (staleMins < 5) staleMins = 30;

                int hdrTotal = 0, hdrOpen = 0, hdrPosting = 0, hdrPosted = 0, hdrPartial = 0, hdrFailed = 0;
                int lineTotal = 0, pending = 0, processing = 0, posted = 0, failed = 0, released = 0;
                int posted24h = 0, posted7d = 0, stuckCount = 0;
                int oldestPendingMin = 0;
                var topErrors = new List<Dictionary<string, object>>();

                using (var conn = HanaConnectionFactory.CreateConnection(t.HanaConnection))
                {
                    conn.Open();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandTimeout = cmdTimeout;
                        cmd.CommandText =
                            "SELECT " +
                            "COUNT(*) AS \"Total\", " +
                            "SUM(CASE WHEN \"U_STATUS\" = 'Open' THEN 1 ELSE 0 END) AS \"OpenCnt\", " +
                            "SUM(CASE WHEN \"U_STATUS\" = 'Posting' THEN 1 ELSE 0 END) AS \"PostingCnt\", " +
                            "SUM(CASE WHEN \"U_STATUS\" = 'Posted' THEN 1 ELSE 0 END) AS \"PostedCnt\", " +
                            "SUM(CASE WHEN \"U_STATUS\" = 'Partially Posted' THEN 1 ELSE 0 END) AS \"PartialCnt\", " +
                            "SUM(CASE WHEN \"U_STATUS\" = 'Failed' THEN 1 ELSE 0 END) AS \"FailedCnt\" " +
                            "FROM \"@TNX_BGPOST\"";
                        using (var r = cmd.ExecuteReader())
                        {
                            if (r.Read())
                            {
                                hdrTotal = SafeInt(r, "Total");
                                hdrOpen = SafeInt(r, "OpenCnt");
                                hdrPosting = SafeInt(r, "PostingCnt");
                                hdrPosted = SafeInt(r, "PostedCnt");
                                hdrPartial = SafeInt(r, "PartialCnt");
                                hdrFailed = SafeInt(r, "FailedCnt");
                            }
                        }

                        cmd.CommandText =
                            "SELECT " +
                            "COUNT(*) AS \"LineTotal\", " +
                            "SUM(CASE WHEN \"U_DOCSTS\" IN ('CAPTURED','QUEUED') AND COALESCE(\"U_CURSTG\",'') <> 'QUEUED_FOR_RETRY' AND COALESCE(\"U_RESDE\",'') = '' THEN 1 ELSE 0 END) AS \"Pending\", " +
                            "SUM(CASE WHEN \"U_DOCSTS\" = 'PROCESSING' THEN 1 ELSE 0 END) AS \"Processing\", " +
                            "SUM(CASE WHEN \"U_DOCSTS\" IN ('COMPLETED','POSTED') OR COALESCE(\"U_RESDE\",'') <> '' THEN 1 ELSE 0 END) AS \"Posted\", " +
                            "SUM(CASE WHEN \"U_DOCSTS\" IN ('FAILED','ERROR') AND COALESCE(\"U_RESDE\",'') = '' THEN 1 ELSE 0 END) AS \"Failed\", " +
                            "SUM(CASE WHEN \"U_DOCSTS\" IN ('CAPTURED','QUEUED') AND COALESCE(\"U_CURSTG\",'') = 'QUEUED_FOR_RETRY' AND COALESCE(\"U_RESDE\",'') = '' THEN 1 ELSE 0 END) AS \"Released\" " +
                            "FROM \"@TNX_BGPOST1\"";
                        using (var r = cmd.ExecuteReader())
                        {
                            if (r.Read())
                            {
                                lineTotal = SafeInt(r, "LineTotal");
                                pending = SafeInt(r, "Pending");
                                processing = SafeInt(r, "Processing");
                                posted = SafeInt(r, "Posted");
                                failed = SafeInt(r, "Failed");
                                released = SafeInt(r, "Released");
                            }
                        }

                        cmd.CommandText =
                            "SELECT TOP 5 LEFT(COALESCE(\"U_ERRMSG\", 'Unknown'), 120) AS \"Err\", COUNT(*) AS \"Cnt\" " +
                            "FROM \"@TNX_BGPOST1\" WHERE \"U_DOCSTS\" IN ('FAILED','ERROR') " +
                            "GROUP BY LEFT(COALESCE(\"U_ERRMSG\", 'Unknown'), 120) ORDER BY \"Cnt\" DESC";
                        using (var r = cmd.ExecuteReader())
                        {
                            while (r.Read())
                            {
                                topErrors.Add(new Dictionary<string, object>
                                {
                                    { "Message", TenXLogger.Redact(Convert.ToString(r["Err"])) },
                                    { "Count", SafeInt(r, "Cnt") }
                                });
                            }
                        }
                    }
                }

                int sum = pending + processing + posted + failed + released;
                return new Dictionary<string, object>
                {
                    { "TenantId", t.Id },
                    { "Enabled", true },
                    { "Available", true },
                    { "Status", "OK" },
                    { "Source", "HANA (" + t.CompanyDb + ")" },
                    { "AsOf", asOf },
                    { "HeaderTotal", hdrTotal },
                    { "HeaderOpen", hdrOpen },
                    { "HeaderPosting", hdrPosting },
                    { "HeaderPosted", hdrPosted },
                    { "HeaderPartial", hdrPartial },
                    { "HeaderFailed", hdrFailed },
                    { "LineTotal", lineTotal },
                    { "Pending", pending },
                    { "Processing", processing },
                    { "Posted", posted },
                    { "Failed", failed },
                    { "Released", released },
                    { "Posted24h", posted24h },
                    { "Posted7d", posted7d },
                    { "StuckCount", stuckCount },
                    { "OldestPendingMinutes", oldestPendingMin },
                    { "TopErrors", topErrors },
                    { "Reconciles", sum == lineTotal },
                    { "ReconcileDiff", lineTotal - sum }
                };
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object>
                {
                    { "TenantId", t.Id },
                    { "Enabled", true },
                    { "Available", false },
                    { "Status", "unavailable: " + TenXLogger.Redact(ex.Message) },
                    { "Error", "unavailable: " + TenXLogger.Redact(ex.Message) },
                    { "Source", "HANA (" + t.CompanyDb + ")" },
                    { "AsOf", asOf }
                };
            }
        }

        private static Dictionary<string, object> ReadHangfireStorageStats()
        {
            if (HangfireStatsOverrideForTesting != null)
            {
                var ov = HangfireStatsOverrideForTesting();
                return ov.Ok ? ov.Data : new Dictionary<string, object> { { "Available", false }, { "Error", "unavailable: " + ov.Error } };
            }

            try
            {
                string connStr = ConfigurationManager.ConnectionStrings["DBEntities"]?.ConnectionString ?? string.Empty;
                if (string.IsNullOrWhiteSpace(connStr))
                    return new Dictionary<string, object> { { "Available", false }, { "Error", "unavailable: DBEntities missing" } };

                var stateCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                bool isPaused = false;
                string pausedBy = string.Empty;
                string pausedAt = string.Empty;
                int serverCount = 0;

                using (var conn = new SqlConnection(connStr))
                {
                    conn.Open();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandTimeout = 10;
                        cmd.CommandText = "SELECT ISNULL(StateName,'NULL') AS st, COUNT(*) AS cnt FROM [HangFire].[Job] GROUP BY StateName";
                        using (var r = cmd.ExecuteReader())
                        {
                            while (r.Read())
                                stateCounts[Convert.ToString(r["st"])] = Convert.ToInt32(r["cnt"], CultureInfo.InvariantCulture);
                        }

                        cmd.CommandText = "SELECT COUNT(*) FROM [HangFire].[Server]";
                        serverCount = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);

                        cmd.CommandText = "SELECT TOP 1 IsPaused, ChangedBy, ChangedAtUtc FROM [HangFire].[TNX_SyncControl]";
                        using (var r = cmd.ExecuteReader())
                        {
                            if (r.Read())
                            {
                                isPaused = Convert.ToBoolean(r["IsPaused"]);
                                pausedBy = Convert.ToString(r["ChangedBy"]);
                                pausedAt = r["ChangedAtUtc"] is DBNull ? string.Empty : Convert.ToDateTime(r["ChangedAtUtc"]).ToString("yyyy-MM-dd HH:mm:ssZ", CultureInfo.InvariantCulture);
                            }
                        }
                    }
                }

                return new Dictionary<string, object>
                {
                    { "Available", true },
                    { "Servers", serverCount },
                    { "StateCounts", stateCounts },
                    { "IsPaused", isPaused },
                    { "PausedBy", pausedBy },
                    { "PausedAtUtc", pausedAt }
                };
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object>
                {
                    { "Available", false },
                    { "Error", "unavailable: " + TenXLogger.Redact(ex.Message) }
                };
            }
        }

        private static int SafeInt(IDataRecord r, string col)
        {
            try
            {
                object v = r[col];
                return (v == null || v is DBNull) ? 0 : Convert.ToInt32(v, CultureInfo.InvariantCulture);
            }
            catch { return 0; }
        }
    }
}
