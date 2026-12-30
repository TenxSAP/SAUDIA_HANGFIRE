using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Hosting;
using System.Web.Mvc;
using Hangfire;
using HangfireTemplate.Config;
using HangfireTemplate.Filters;
using HangfireTemplate.Services;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Sap.Data.Hana;
using HanaConnectionFactory = HangfireTemplate.Services.HanaConnectionFactory;

namespace HangfireTemplate.Controllers
{
    [AdminAccessGuard]
    public class BackgroundApController : Controller
    {
        private const string HdrTable = "@TNX_BGPOST";
        private const string DtlTable = "@TNX_BGPOST1";
        private const string UdoCode = "TNX_BGPOST";
        internal const int ScopedLargeJsonMaxLength = 16 * 1024 * 1024;
        internal const int MaxTimelineHistoryChars = 65536;

        [HttpGet]
        public ActionResult Index()
        {
            var tenants = TenantRegistry.LoadTenants()?.Where(t => t != null && t.Enabled).ToList()
                ?? new List<TenantContext>();
            ViewBag.Tenants = tenants;
            ViewBag.DefaultTenantId = tenants.FirstOrDefault()?.Id ?? string.Empty;
            return View();
        }

        [HttpGet]
        public ActionResult Summary(string tenantId)
        {
            try
            {
                if (!TryGetTenant(tenantId, out var tenant, out string err))
                    return Json(new { ok = false, message = err }, JsonRequestBehavior.AllowGet);

                using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                {
                    conn.Open();
                    var summary = QueryBackgroundApSummary(conn);
                    return Json(new { ok = true, summary }, JsonRequestBehavior.AllowGet);
                }
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, message = ex.Message }, JsonRequestBehavior.AllowGet);
            }
        }

        [HttpGet]
        public ActionResult DashboardCharts(string tenantId = "")
        {
            try
            {
                if (!TryGetTenant(tenantId, out var tenant, out string err))
                    return Json(new { ok = false, message = err }, JsonRequestBehavior.AllowGet);

                using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                {
                    conn.Open();
                    var payload = BuildDashboardChartsPayload(conn);
                    return CreateLargeJsonResult(payload, JsonRequestBehavior.AllowGet);
                }
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, message = ex.Message }, JsonRequestBehavior.AllowGet);
            }
        }

        internal static Dictionary<string, object> BuildDashboardChartsPayload(IDbConnection conn, string logFilePath = null)
        {
            var summary = QueryBackgroundApSummary(conn);
            int posted = summary.TryGetValue("successDocs", out object vPost) ? Convert.ToInt32(vPost, CultureInfo.InvariantCulture) : 0;
            int confirmedFailed = summary.TryGetValue("confirmedFailedDocs", out object vCf) ? Convert.ToInt32(vCf, CultureInfo.InvariantCulture) : 0;
            int uncertainHeld = summary.TryGetValue("uncertainDocs", out object vUnc) ? Convert.ToInt32(vUnc, CultureInfo.InvariantCulture) : 0;
            int processing = summary.TryGetValue("processingDocs", out object vPrc) ? Convert.ToInt32(vPrc, CultureInfo.InvariantCulture) : 0;
            int queued = summary.TryGetValue("pendingDocs", out object vPnd) ? Convert.ToInt32(vPnd, CultureInfo.InvariantCulture) : 0;

            int totalSlice = Math.Max(0, posted) + Math.Max(0, confirmedFailed) + Math.Max(0, uncertainHeld) + Math.Max(0, processing) + Math.Max(0, queued);
            Func<string, int, string, Dictionary<string, object>> makeSlice = (label, count, color) => new Dictionary<string, object>
            {
                ["label"] = label,
                ["count"] = count,
                ["pct"] = totalSlice > 0 ? Math.Round((count * 100.0) / totalSlice, 1) : 0.0,
                ["color"] = color
            };

            var statusBreakdown = new List<Dictionary<string, object>>
            {
                makeSlice("Posted", posted, "#16a34a"),
                makeSlice("Confirmed Failed", confirmedFailed, "#dc2626"),
                makeSlice("Uncertain-Held", uncertainHeld, "#d97706"),
                makeSlice("Processing", processing, "#2563eb"),
                makeSlice("Queued", queued, "#64748b")
            };

            string targetLog = string.IsNullOrWhiteSpace(logFilePath) ? PostingLogger.GetMainLogPath() : logFilePath;
            var lines = ReadLogTailForCharts(targetLog, 2 * 1024 * 1024);

            var runList = new List<Dictionary<string, object>>();
            var workersOverTime = new List<Dictionary<string, object>>();
            var reconcileByDay = new Dictionary<string, int[]>(StringComparer.Ordinal);
            var timeline = new List<Dictionary<string, object>>();

            double pendingDocsPerMin = 0;
            long pendingAvgDocMs = 0;
            long pendingTotalMs = 0;
            int pendingTimeouts = 0;

            foreach (string line in lines)
            {
                if (string.IsNullOrWhiteSpace(line) || line.IndexOf("POSTING_EVENT", StringComparison.Ordinal) < 0)
                    continue;

                if (!TryParsePostingEventLine(line, out string ts, out string stage, out string status, out long ms, out string detail))
                    continue;

                string day = ts.Length >= 10 ? ts.Substring(0, 10) : DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

                if (string.Equals(stage, "POST", StringComparison.OrdinalIgnoreCase)
                    && detail.IndexOf("type=TIMEOUT", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    pendingTimeouts++;
                }
                else if (string.Equals(stage, "RUN_TIMING", StringComparison.OrdinalIgnoreCase))
                {
                    pendingDocsPerMin = ParseDetailDouble(detail, "docsPerMin");
                    pendingAvgDocMs = ParseDetailLong(detail, "avgDocMs");
                    pendingTotalMs = ParseDetailLong(detail, "totalMs");
                    if (pendingTotalMs <= 0) pendingTotalMs = ms;
                }
                else if (string.Equals(stage, "RUN_END", StringComparison.OrdinalIgnoreCase))
                {
                    int workers = (int)ParseDetailLong(detail, "workers");
                    int picked = (int)ParseDetailLong(detail, "picked");
                    int rPosted = (int)ParseDetailLong(detail, "posted");
                    int rFailed = (int)ParseDetailLong(detail, "failed");
                    string rStatus = ParseDetailToken(detail, "status");
                    long totalMs = pendingTotalMs > 0 ? pendingTotalMs : ms;
                    double docsPerMin = pendingDocsPerMin > 0
                        ? pendingDocsPerMin
                        : (totalMs > 0 ? Math.Round((rPosted * 60000.0) / totalMs, 2) : 0.0);

                    runList.Add(new Dictionary<string, object>
                    {
                        ["timestamp"] = ts,
                        ["workers"] = workers,
                        ["picked"] = picked,
                        ["posted"] = rPosted,
                        ["failed"] = rFailed,
                        ["status"] = string.IsNullOrEmpty(rStatus) ? status : rStatus,
                        ["totalMs"] = totalMs,
                        ["totalSec"] = Math.Round(totalMs / 1000.0, 2),
                        ["avgDocMs"] = pendingAvgDocMs,
                        ["docsPerMin"] = docsPerMin,
                        ["timeouts"] = pendingTimeouts
                    });

                    if (workers > 0)
                    {
                        workersOverTime.Add(new Dictionary<string, object>
                        {
                            ["timestamp"] = ts,
                            ["workers"] = workers,
                            ["stage"] = "RUN_END"
                        });
                    }

                    timeline.Add(new Dictionary<string, object>
                    {
                        ["timestamp"] = ts,
                        ["stage"] = "RUN_END",
                        ["status"] = status,
                        ["detail"] = $"workers={workers} posted={rPosted} failed={rFailed}"
                    });

                    pendingDocsPerMin = 0;
                    pendingAvgDocMs = 0;
                    pendingTotalMs = 0;
                    pendingTimeouts = 0;
                }
                else if (string.Equals(stage, "SERVICE_START", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(stage, "SERVICE_STOP", StringComparison.OrdinalIgnoreCase)
                         || (string.Equals(stage, "RUN_SKIP", StringComparison.OrdinalIgnoreCase) && detail.IndexOf("reason=paused", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    if (string.Equals(stage, "SERVICE_START", StringComparison.OrdinalIgnoreCase))
                    {
                        int workers = (int)ParseDetailLong(detail, "workers");
                        if (workers > 0)
                        {
                            workersOverTime.Add(new Dictionary<string, object>
                            {
                                ["timestamp"] = ts,
                                ["workers"] = workers,
                                ["stage"] = "SERVICE_START"
                            });
                        }
                    }

                    timeline.Add(new Dictionary<string, object>
                    {
                        ["timestamp"] = ts,
                        ["stage"] = stage,
                        ["status"] = status,
                        ["detail"] = detail
                    });
                }
                else if (string.Equals(stage, "UNCERTAIN_RECOVERED", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(stage, "RECONCILE_LINKED", StringComparison.OrdinalIgnoreCase))
                {
                    if (!reconcileByDay.TryGetValue(day, out var arr)) { arr = new int[2]; reconcileByDay[day] = arr; }
                    arr[0]++;
                }
                else if (string.Equals(stage, "UNCERTAIN_AMBIGUOUS", StringComparison.OrdinalIgnoreCase))
                {
                    if (!reconcileByDay.TryGetValue(day, out var arr)) { arr = new int[2]; reconcileByDay[day] = arr; }
                    arr[1]++;
                }
            }

            var workersThroughput = runList
                .Where(r => Convert.ToInt32(r["workers"], CultureInfo.InvariantCulture) > 0)
                .GroupBy(r => Convert.ToInt32(r["workers"], CultureInfo.InvariantCulture))
                .OrderBy(g => g.Key)
                .Select(g =>
                {
                    int runs = g.Count();
                    int docs = g.Sum(x => Convert.ToInt32(x["picked"], CultureInfo.InvariantCulture));
                    int timeouts = g.Sum(x => Convert.ToInt32(x["timeouts"], CultureInfo.InvariantCulture));
                    double avgDpm = Math.Round(g.Average(x => Convert.ToDouble(x["docsPerMin"], CultureInfo.InvariantCulture)), 2);
                    bool notEnough = runs < 3 || docs < 20;
                    return new Dictionary<string, object>
                    {
                        ["workers"] = g.Key,
                        ["runs"] = runs,
                        ["docs"] = docs,
                        ["avgDocsPerMin"] = avgDpm,
                        ["timeouts"] = timeouts,
                        ["notEnoughData"] = notEnough,
                        ["label"] = notEnough ? $"{g.Key}W (not enough data)" : $"{g.Key}W"
                    };
                })
                .ToList();

            var timePerRun = runList.Skip(Math.Max(0, runList.Count - 20)).ToList();
            var workersSeries = workersOverTime.Skip(Math.Max(0, workersOverTime.Count - 30)).ToList();
            var timelineTail = timeline.Skip(Math.Max(0, timeline.Count - 40)).ToList();
            var reconciliationPerDay = reconcileByDay
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => new Dictionary<string, object>
                {
                    ["date"] = kv.Key,
                    ["recovered"] = kv.Value[0],
                    ["stillHeld"] = kv.Value[1]
                })
                .ToList();

            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["statusBreakdown"] = statusBreakdown,
                ["totalStatusDocs"] = totalSlice,
                ["workersThroughput"] = workersThroughput,
                ["timePerRun"] = timePerRun,
                ["workersOverTime"] = workersSeries,
                ["reconciliationPerDay"] = reconciliationPerDay,
                ["currentUncertainHeld"] = uncertainHeld,
                ["timeline"] = timelineTail,
                ["logFileUsed"] = string.IsNullOrEmpty(targetLog) ? "-" : Path.GetFileName(targetLog),
                ["dataSourceNote"] = "Status breakdown uses QueryBackgroundApSummary; run/timing/timeline charts parse Posting_*.log tail (no separate 200-run config table exists)."
            };
        }

        private static List<string> ReadLogTailForCharts(string path, int maxBytes)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path))
                return result;

            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (fs.Length > maxBytes)
                        fs.Seek(-maxBytes, SeekOrigin.End);
                    using (var sr = new StreamReader(fs, Encoding.UTF8))
                    {
                        if (fs.Position > 0) sr.ReadLine();
                        string line;
                        while ((line = sr.ReadLine()) != null)
                            result.Add(line);
                    }
                }
            }
            catch { }
            return result;
        }

        private static bool TryParsePostingEventLine(string line, out string ts, out string stage, out string status, out long ms, out string detail)
        {
            ts = ""; stage = ""; status = ""; ms = 0; detail = "";
            if (line.Length < 25 || line[0] != '[') return false;
            int closeBracket = line.IndexOf(']');
            if (closeBracket <= 1) return false;
            ts = line.Substring(1, closeBracket - 1);
            stage = ParseDetailToken(line, "stage");
            status = ParseDetailToken(line, "status");
            ms = ParseDetailLong(line, "ms");
            int detailIdx = line.IndexOf("detail=", StringComparison.Ordinal);
            detail = detailIdx >= 0 ? line.Substring(detailIdx + 7) : string.Empty;
            return !string.IsNullOrEmpty(stage);
        }

        private static string ParseDetailToken(string text, string key)
        {
            string prefix = key + "=";
            int idx = text.IndexOf(prefix, StringComparison.Ordinal);
            if (idx < 0) return string.Empty;
            int start = idx + prefix.Length;
            int end = text.IndexOf(' ', start);
            return end < 0 ? text.Substring(start).Trim() : text.Substring(start, end - start).Trim();
        }

        private static long ParseDetailLong(string text, string key)
        {
            string tok = ParseDetailToken(text, key);
            return long.TryParse(tok, NumberStyles.Any, CultureInfo.InvariantCulture, out long v) ? v : 0L;
        }

        private static double ParseDetailDouble(string text, string key)
        {
            string tok = ParseDetailToken(text, key);
            return double.TryParse(tok, NumberStyles.Any, CultureInfo.InvariantCulture, out double v) ? v : 0.0;
        }

        [HttpGet]
        public ActionResult Headers(string tenantId, string search = "", string status = "", string fromDate = "", string toDate = "", int page = 1, int pageSize = 20)
        {
            try
            {
                if (!TryGetTenant(tenantId, out var tenant, out string err))
                    return Json(new { ok = false, message = err }, JsonRequestBehavior.AllowGet);

                if (page < 1) page = 1;
                if (pageSize < 1 || pageSize > 100) pageSize = 20;
                int offset = (page - 1) * pageSize;

                var whereParts = new List<string>();
                var paramValues = new List<Tuple<string, object>>();

                if (!string.IsNullOrWhiteSpace(search))
                {
                    whereParts.Add("(UPPER(COALESCE(\"U_REQNO\", '')) LIKE ? OR UPPER(COALESCE(\"U_REQID\", '')) LIKE ? OR UPPER(COALESCE(\"U_USRCD\", '')) LIKE ? OR TO_NVARCHAR(\"DocNum\") LIKE ?)");
                    string pat = "%" + search.Trim().ToUpperInvariant() + "%";
                    for (int k = 0; k < 4; k++) paramValues.Add(Tuple.Create("NVarChar", (object)pat));
                }
                if (!string.IsNullOrWhiteSpace(status))
                {
                    whereParts.Add("UPPER(COALESCE(\"U_STATUS\", '')) = ?");
                    paramValues.Add(Tuple.Create("NVarChar", (object)status.Trim().ToUpperInvariant()));
                }
                if (DateTime.TryParse(fromDate, out DateTime dtFrom))
                {
                    whereParts.Add("\"CreateDate\" >= ?");
                    paramValues.Add(Tuple.Create("NVarChar", (object)dtFrom.ToString("yyyyMMdd", CultureInfo.InvariantCulture)));
                }
                if (DateTime.TryParse(toDate, out DateTime dtTo))
                {
                    whereParts.Add("\"CreateDate\" <= ?");
                    paramValues.Add(Tuple.Create("NVarChar", (object)dtTo.ToString("yyyyMMdd", CultureInfo.InvariantCulture)));
                }

                string whereSql = whereParts.Count > 0 ? "WHERE " + string.Join(" AND ", whereParts) : string.Empty;

                using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                {
                    conn.Open();
                    int totalCount = 0;
                    using (var cmdCnt = conn.CreateCommand())
                    {
                        cmdCnt.CommandText = $"SELECT COUNT(*) FROM \"{HdrTable}\" {whereSql}";
                        foreach (var pv in paramValues) AddParam(cmdCnt, pv.Item1, pv.Item2);
                        totalCount = Convert.ToInt32(cmdCnt.ExecuteScalar(), CultureInfo.InvariantCulture);
                    }

                    var rows = new List<Dictionary<string, object>>();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = BuildHeadersSelectSql(whereSql, pageSize, offset);
                        foreach (var pv in paramValues) AddParam(cmd, pv.Item1, pv.Item2);
                        using (var rdr = cmd.ExecuteReader())
                        {
                            while (rdr.Read())
                            {
                                string reqTs = GetStr(rdr, "U_REQTS");
                                string svcInst = GetStr(rdr, "U_SVCINST");
                                int okCount = GetInt(rdr, "U_SUCDOC");
                                int failCount = GetInt(rdr, "U_FAILDOC");
                                rows.Add(new Dictionary<string, object>
                                {
                                    ["docEntry"] = GetInt(rdr, "DocEntry"),
                                    ["docNum"] = GetInt(rdr, "DocNum"),
                                    ["reqId"] = GetStr(rdr, "U_REQID"),
                                    ["reqNo"] = GetStr(rdr, "U_REQNO"),
                                    ["status"] = GetStr(rdr, "U_STATUS"),
                                    ["prcStatus"] = GetStr(rdr, "U_PRCSTS"),
                                    ["series"] = GetStr(rdr, "U_SERIES"),
                                    ["branch"] = GetStr(rdr, "U_BRANCH"),
                                    ["branchName"] = GetStr(rdr, "BranchName"),
                                    ["userCode"] = GetStr(rdr, "U_USRCD"),
                                    ["createdTs"] = reqTs,
                                    ["docDate"] = reqTs,
                                    ["postStartTs"] = GetStr(rdr, "U_PSTTS"),
                                    ["postEndTs"] = GetStr(rdr, "U_PEDTS"),
                                    ["serviceInstance"] = svcInst,
                                    ["svcInst"] = svcInst,
                                    ["totalDocs"] = GetInt(rdr, "U_TOTDOC"),
                                    ["successDocs"] = okCount,
                                    ["okCount"] = okCount,
                                    ["failedDocs"] = failCount,
                                    ["failCount"] = failCount,
                                    ["pendingDocs"] = GetInt(rdr, "U_PNDDOC"),
                                    ["processingDocs"] = GetInt(rdr, "U_PRCDOC"),
                                    ["progress"] = GetStr(rdr, "U_OVRRES")
                                });
                            }
                        }
                    }
                    return Json(new { ok = true, totalCount, page, pageSize, rows }, JsonRequestBehavior.AllowGet);
                }
            }
            catch (Exception ex)
            {
                TenXLogger.Error("APInvoiceSync", "-", tenantId ?? "-", "-", "BGAP_HEADERS_ERROR", ex.Message, ex);
                return Json(new { ok = false, message = "Unable to load posting requests. Please check the database query and server logs." }, JsonRequestBehavior.AllowGet);
            }
        }

        [HttpGet]
        public ActionResult Details(string tenantId, int docEntry)
        {
            try
            {
                if (!TryGetTenant(tenantId, out var tenant, out string err))
                    return Json(new { ok = false, message = err }, JsonRequestBehavior.AllowGet);

                using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                {
                    conn.Open();
                    Dictionary<string, object> header = null;
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = BuildDetailsHeaderSelectSql();
                        AddParam(cmd, "Integer", docEntry);
                        using (var rdr = cmd.ExecuteReader())
                        {
                            if (rdr.Read())
                            {
                                header = new Dictionary<string, object>
                                {
                                    ["docEntry"] = GetInt(rdr, "DocEntry"),
                                    ["docNum"] = GetInt(rdr, "DocNum"),
                                    ["reqId"] = GetStr(rdr, "U_REQID"),
                                    ["reqNo"] = GetStr(rdr, "U_REQNO"),
                                    ["status"] = GetStr(rdr, "U_STATUS"),
                                    ["prcStatus"] = GetStr(rdr, "U_PRCSTS"),
                                    ["series"] = GetStr(rdr, "U_SERIES"),
                                    ["branch"] = GetStr(rdr, "U_BRANCH"),
                                    ["branchName"] = GetStr(rdr, "BranchName"),
                                    ["userCode"] = GetStr(rdr, "U_USRCD"),
                                    ["userName"] = GetStr(rdr, "U_USRNM"),
                                    ["createdTs"] = GetStr(rdr, "U_REQTS"),
                                    ["postStartTs"] = GetStr(rdr, "U_PSTTS"),
                                    ["postEndTs"] = GetStr(rdr, "U_PEDTS"),
                                    ["progress"] = GetStr(rdr, "U_OVRRES"),
                                    ["errorSummary"] = GetStr(rdr, "U_ERRSUM"),
                                    ["serviceInstance"] = GetStr(rdr, "U_SVCINST")
                                };
                            }
                        }
                    }

                    if (header == null)
                        return Json(new { ok = false, message = $"Header DocEntry {docEntry} not found." }, JsonRequestBehavior.AllowGet);

                    var lines = new List<Dictionary<string, object>>();
                    using (var cmdL = conn.CreateCommand())
                    {
                        cmdL.CommandText =
                            $"SELECT \"LineId\", COALESCE(\"U_CHK\", 'N') AS \"U_CHK\", COALESCE(\"U_SRCDE\", 0) AS \"U_SRCDE\", COALESCE(\"U_SRCDN\", '') AS \"U_SRCDN\", " +
                            $"COALESCE(\"U_CARDCD\", '') AS \"U_CARDCD\", COALESCE(\"U_CARDNM\", '') AS \"U_CARDNM\", " +
                            $"COALESCE(TO_NVARCHAR(\"U_DOCDT\", 'YYYY-MM-DD'), '') AS \"DocDate\", " +
                            $"COALESCE(TO_NVARCHAR(\"U_DUEDT\", 'YYYY-MM-DD'), '') AS \"DueDate\", " +
                            $"COALESCE(TO_NVARCHAR(\"U_TAXDT\", 'YYYY-MM-DD'), '') AS \"TaxDate\", " +
                            $"COALESCE(\"U_SERIES\", '') AS \"U_SERIES\", COALESCE(\"U_BRANCH\", '') AS \"U_BRANCH\", " +
                            $"COALESCE(\"U_DOCSTS\", '') AS \"U_DOCSTS\", COALESCE(\"U_CURSTG\", '') AS \"U_CURSTG\", COALESCE(\"U_RESSTS\", '') AS \"U_RESSTS\", " +
                            $"COALESCE(\"U_ATTEMP\", 0) AS \"U_ATTEMP\", COALESCE(\"U_FAILCT\", 0) AS \"U_FAILCT\", COALESCE(\"U_ERRCD\", '') AS \"U_ERRCD\", COALESCE(\"U_ERRMSG\", '') AS \"U_ERRMSG\", " +
                            $"COALESCE(\"U_RESDE\", '') AS \"U_RESDE\", COALESCE(\"U_RESDN\", '') AS \"U_RESDN\", " +
                            $"COALESCE(\"U_PSTTS\", '') AS \"U_PSTTS\", COALESCE(\"U_CMPTS\", '') AS \"U_CMPTS\", COALESCE(\"U_DURMS\", 0) AS \"U_DURMS\" " +
                            $"FROM \"{DtlTable}\" WHERE \"DocEntry\" = ? ORDER BY \"LineId\" ASC";
                        AddParam(cmdL, "Integer", docEntry);
                        using (var rdrL = cmdL.ExecuteReader())
                        {
                            while (rdrL.Read())
                            {
                                int attempt = GetInt(rdrL, "U_ATTEMP");
                                lines.Add(new Dictionary<string, object>
                                {
                                    ["lineId"] = GetInt(rdrL, "LineId"),
                                    ["checked"] = GetStr(rdrL, "U_CHK") == "Y",
                                    ["srcDocEntry"] = GetInt(rdrL, "U_SRCDE"),
                                    ["srcDocNum"] = GetStr(rdrL, "U_SRCDN"),
                                    ["cardCode"] = GetStr(rdrL, "U_CARDCD"),
                                    ["cardName"] = GetStr(rdrL, "U_CARDNM"),
                                    ["docDate"] = GetStr(rdrL, "DocDate"),
                                    ["dueDate"] = GetStr(rdrL, "DueDate"),
                                    ["taxDate"] = GetStr(rdrL, "TaxDate"),
                                    ["series"] = GetStr(rdrL, "U_SERIES"),
                                    ["branch"] = GetStr(rdrL, "U_BRANCH"),
                                    ["docStatus"] = GetStr(rdrL, "U_DOCSTS"),
                                    ["stage"] = GetStr(rdrL, "U_CURSTG"),
                                    ["resultStatus"] = GetStr(rdrL, "U_RESSTS"),
                                    ["attemptNo"] = attempt,
                                    ["attemptCount"] = attempt,
                                    ["failCount"] = GetInt(rdrL, "U_FAILCT"),
                                    ["errCode"] = GetStr(rdrL, "U_ERRCD"),
                                    ["errMsg"] = GetStr(rdrL, "U_ERRMSG"),
                                    ["resDocEntry"] = GetStr(rdrL, "U_RESDE"),
                                    ["resDocNum"] = GetStr(rdrL, "U_RESDN"),
                                    ["startTs"] = GetStr(rdrL, "U_PSTTS"),
                                    ["endTs"] = GetStr(rdrL, "U_CMPTS"),
                                    ["durMs"] = GetLong(rdrL, "U_DURMS")
                                });
                            }
                        }
                    }

                    var seriesList = LoadApSeries(conn);
                    var branchList = LoadBranches(conn);
                    return CreateLargeJsonResult(new { ok = true, header, lines, seriesList, branchList }, JsonRequestBehavior.AllowGet);
                }
            }
            catch (Exception ex)
            {
                TenXLogger.Error("APInvoiceSync", "-", tenantId ?? "-", "-", "BGAP_DETAILS_ERROR", $"DocEntry={docEntry}", ex);
                return Json(new { ok = false, message = "Unable to load request details. Please check the database query and server logs." }, JsonRequestBehavior.AllowGet);
            }
        }

        [HttpGet]
        public ActionResult Lookups(string tenantId)
        {
            try
            {
                if (!TryGetTenant(tenantId, out var tenant, out string err))
                    return Json(new { ok = false, message = err }, JsonRequestBehavior.AllowGet);

                using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                {
                    conn.Open();
                    return Json(new { ok = true, seriesList = LoadApSeries(conn), branchList = LoadBranches(conn) }, JsonRequestBehavior.AllowGet);
                }
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, message = ex.Message }, JsonRequestBehavior.AllowGet);
            }
        }

        [HttpGet]
        public ActionResult EligibleGrpos(string tenantId, string fromDate = "", string toDate = "", string branch = "", string cardCode = "")
        {
            try
            {
                if (!TryGetTenant(tenantId, out var tenant, out string err))
                    return Json(new { ok = false, message = err }, JsonRequestBehavior.AllowGet);

                var where = new List<string> { "T0.\"DocStatus\" = 'O'", "T0.\"CANCELED\" = 'N'", "T0.\"DocType\" = 'I'" };
                var p = new List<Tuple<string, object>>();

                if (DateTime.TryParse(fromDate, out DateTime fDt))
                {
                    where.Add("T0.\"DocDate\" >= ?");
                    p.Add(Tuple.Create("NVarChar", (object)fDt.ToString("yyyyMMdd", CultureInfo.InvariantCulture)));
                }
                if (DateTime.TryParse(toDate, out DateTime tDt))
                {
                    where.Add("T0.\"DocDate\" <= ?");
                    p.Add(Tuple.Create("NVarChar", (object)tDt.ToString("yyyyMMdd", CultureInfo.InvariantCulture)));
                }
                if (int.TryParse(branch, out int bplId) && bplId > 0)
                {
                    where.Add("T0.\"BPLId\" = ?");
                    p.Add(Tuple.Create("Integer", (object)bplId));
                }
                if (!string.IsNullOrWhiteSpace(cardCode))
                {
                    where.Add("UPPER(T0.\"CardCode\") LIKE ?");
                    p.Add(Tuple.Create("NVarChar", (object)("%" + cardCode.Trim().ToUpperInvariant() + "%")));
                }

                using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                {
                    conn.Open();
                    var rows = new List<Dictionary<string, object>>();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText =
                            $"SELECT TOP 100 T0.\"DocEntry\", T0.\"DocNum\", COALESCE(TO_NVARCHAR(T0.\"DocDate\", 'YYYY-MM-DD'), '') AS \"DocDate\", " +
                            $"COALESCE(T0.\"CardCode\", '') AS \"CardCode\", COALESCE(T0.\"CardName\", '') AS \"CardName\", " +
                            $"COALESCE(T0.\"BPLId\", 0) AS \"BPLId\", COALESCE(T0.\"DocTotal\", 0) AS \"DocTotal\", COALESCE(T0.\"DocCur\", '') AS \"DocCur\" " +
                            $"FROM \"OPDN\" T0 WHERE {string.Join(" AND ", where)} ORDER BY T0.\"DocEntry\" DESC";
                        foreach (var pv in p) AddParam(cmd, pv.Item1, pv.Item2);
                        using (var rdr = cmd.ExecuteReader())
                        {
                            while (rdr.Read())
                            {
                                rows.Add(new Dictionary<string, object>
                                {
                                    ["docEntry"] = GetInt(rdr, "DocEntry"),
                                    ["docNum"] = GetInt(rdr, "DocNum"),
                                    ["docDate"] = GetStr(rdr, "DocDate"),
                                    ["cardCode"] = GetStr(rdr, "CardCode"),
                                    ["cardName"] = GetStr(rdr, "CardName"),
                                    ["bplId"] = GetInt(rdr, "BPLId"),
                                    ["docTotal"] = GetDouble(rdr, "DocTotal"),
                                    ["docCur"] = GetStr(rdr, "DocCur")
                                });
                            }
                        }
                    }
                    return CreateLargeJsonResult(new { ok = true, rows }, JsonRequestBehavior.AllowGet);
                }
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, message = ex.Message }, JsonRequestBehavior.AllowGet);
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult CreateHeader(string tenantId, string series, string branch, string branchName, string grpoEntriesCsv, bool queueForPosting = true)
        {
            try
            {
                if (!TryGetTenant(tenantId, out var tenant, out string err))
                    return Json(new { ok = false, message = err });

                var grpoIds = (grpoEntriesCsv ?? string.Empty).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => int.TryParse(s.Trim(), out int id) ? id : 0)
                    .Where(id => id > 0)
                    .Distinct()
                    .ToList();
                if (grpoIds.Count == 0)
                    return Json(new { ok = false, message = "Select at least one eligible GRPO document." });

                string userCode = string.IsNullOrWhiteSpace(tenant.SapUser) ? "manager" : tenant.SapUser.Trim();
                string reqId = Guid.NewGuid().ToString("N");
                var now = DateTime.Now;
                string reqDate = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                string reqTime = now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                string reqTs = now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
                short sapTime = (short)(now.Hour * 100 + now.Minute);

                using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                {
                    conn.Open();
                    using (var tx = conn.BeginTransaction())
                    {
                        int newDocEntry = 0;
                        int udoSeries = -1;
                        using (var cmdOnnm = conn.CreateCommand())
                        {
                            cmdOnnm.Transaction = tx;
                            cmdOnnm.CommandText = $"SELECT COALESCE(\"AutoKey\", 0) AS \"AutoKey\", COALESCE(\"DfltSeries\", -1) AS \"DfltSeries\" FROM \"ONNM\" WHERE \"ObjectCode\" = '{UdoCode}'";
                            using (var rdr = cmdOnnm.ExecuteReader())
                            {
                                if (rdr.Read())
                                {
                                    newDocEntry = GetInt(rdr, "AutoKey");
                                    udoSeries = GetInt(rdr, "DfltSeries");
                                }
                            }
                        }
                        if (newDocEntry <= 0)
                            return Json(new { ok = false, message = $"ONNM AutoKey missing for UDO {UdoCode}." });

                        int newDocNum = newDocEntry;
                        using (var cmdNnm1 = conn.CreateCommand())
                        {
                            cmdNnm1.Transaction = tx;
                            cmdNnm1.CommandText = $"SELECT COALESCE(\"NextNumber\", 0) AS \"NextNumber\" FROM \"NNM1\" WHERE \"ObjectCode\" = '{UdoCode}' AND \"Series\" = ?";
                            AddParam(cmdNnm1, "Integer", udoSeries);
                            object nextObj = cmdNnm1.ExecuteScalar();
                            if (nextObj != null && nextObj != DBNull.Value && Convert.ToInt32(nextObj, CultureInfo.InvariantCulture) > 0)
                                newDocNum = Convert.ToInt32(nextObj, CultureInfo.InvariantCulture);
                        }

                        string reqNo = "BGAP-" + newDocNum.ToString("D6", CultureInfo.InvariantCulture);
                        string hdrStatus = queueForPosting ? "Posting" : "Open";
                        string hdrPrcStatus = queueForPosting ? "QUEUED_FOR_SERVICE" : "SAVED_NOT_POSTED";

                        // Step 3g duplicate guard: reject any GRPO already active in @TNX_BGPOST1
                        string inPlace = string.Join(",", grpoIds.Select(_ => "?"));
                        using (var cmdDup = conn.CreateCommand())
                        {
                            cmdDup.Transaction = tx;
                            cmdDup.CommandText =
                                $"SELECT TOP 1 C.\"DocEntry\", C.\"U_SRCDE\" FROM \"{DtlTable}\" C " +
                                $"INNER JOIN \"{HdrTable}\" H ON H.\"DocEntry\" = C.\"DocEntry\" " +
                                $"WHERE C.\"U_SRCDE\" IN ({inPlace}) AND C.\"U_DOCSTS\" IN ('CAPTURED','QUEUED','PROCESSING') " +
                                $"AND COALESCE(C.\"U_RESDE\", '') = '' AND COALESCE(H.\"U_STATUS\", '') NOT IN ('Closed','Posted')";
                            foreach (int gid in grpoIds) AddParam(cmdDup, "Integer", gid);
                            using (var rdrDup = cmdDup.ExecuteReader())
                            {
                                if (rdrDup.Read())
                                {
                                    int dupHdr = GetInt(rdrDup, "DocEntry");
                                    int dupGrpo = GetInt(rdrDup, "U_SRCDE");
                                    return Json(new { ok = false, message = $"GRPO {dupGrpo} is already active in Request #{dupHdr}." });
                                }
                            }
                        }

                        // Step 3j DB clock: read HANA CURRENT_TIMESTAMP for U_REQTS / U_UPDTS
                        using (var cmdTs = conn.CreateCommand())
                        {
                            cmdTs.Transaction = tx;
                            cmdTs.CommandText = "SELECT TO_NVARCHAR(CURRENT_TIMESTAMP, 'YYYY-MM-DD HH24:MI:SS.FF3') FROM DUMMY";
                            object dbTsObj = cmdTs.ExecuteScalar();
                            if (dbTsObj != null && dbTsObj != DBNull.Value) reqTs = Convert.ToString(dbTsObj, CultureInfo.InvariantCulture);
                        }

                        bool hasHdrBrnm = HasTableColumn(conn, HdrTable, "U_BRNM");
                        bool hasDtlBrnm = HasTableColumn(conn, DtlTable, "U_BRNM");

                        using (var cmdHdr = conn.CreateCommand())
                        {
                            cmdHdr.Transaction = tx;
                            cmdHdr.CommandText = hasHdrBrnm
                                ? $"INSERT INTO \"{HdrTable}\" (\"DocEntry\", \"DocNum\", \"Series\", \"Handwrtten\", \"Canceled\", \"Object\", \"CreateDate\", \"CreateTime\", \"UpdateDate\", \"UpdateTime\", " +
                                  $"\"U_BRANCH\", \"U_BRNM\", \"U_SERIES\", \"U_REQID\", \"U_REQNO\", \"U_USRCD\", \"U_REQDT\", \"U_REQTM\", \"U_REQTS\", \"U_UPDDT\", \"U_UPDTM\", \"U_UPDTS\", " +
                                  $"\"U_STATUS\", \"U_PRCSTS\", \"U_SVCINST\", \"U_TOTDOC\", \"U_PNDDOC\", \"U_PRCDOC\", \"U_SUCDOC\", \"U_FAILDOC\", \"U_NOTREC\", \"U_NOTSTS\", \"U_OVRRES\") " +
                                  $"VALUES (?, ?, ?, 'N', 'N', '{UdoCode}', ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, '', ?, ?, 0, 0, 0, ?, 'PENDING', ?)"
                                : $"INSERT INTO \"{HdrTable}\" (\"DocEntry\", \"DocNum\", \"Series\", \"Handwrtten\", \"Canceled\", \"Object\", \"CreateDate\", \"CreateTime\", \"UpdateDate\", \"UpdateTime\", " +
                                  $"\"U_BRANCH\", \"U_SERIES\", \"U_REQID\", \"U_REQNO\", \"U_USRCD\", \"U_REQDT\", \"U_REQTM\", \"U_REQTS\", \"U_UPDDT\", \"U_UPDTM\", \"U_UPDTS\", " +
                                  $"\"U_STATUS\", \"U_PRCSTS\", \"U_SVCINST\", \"U_TOTDOC\", \"U_PNDDOC\", \"U_PRCDOC\", \"U_SUCDOC\", \"U_FAILDOC\", \"U_NOTREC\", \"U_NOTSTS\", \"U_OVRRES\") " +
                                  $"VALUES (?, ?, ?, 'N', 'N', '{UdoCode}', ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, '', ?, ?, 0, 0, 0, ?, 'PENDING', ?)";
                            AddParam(cmdHdr, "Integer", newDocEntry);
                            AddParam(cmdHdr, "Integer", newDocNum);
                            AddParam(cmdHdr, "Integer", udoSeries);
                            AddParam(cmdHdr, "NVarChar", reqDate);
                            AddParam(cmdHdr, "Integer", sapTime);
                            AddParam(cmdHdr, "NVarChar", reqDate);
                            AddParam(cmdHdr, "Integer", sapTime);
                            AddParam(cmdHdr, "NVarChar", branch ?? string.Empty);
                            if (hasHdrBrnm) AddParam(cmdHdr, "NVarChar", branchName ?? string.Empty);
                            AddParam(cmdHdr, "NVarChar", series ?? string.Empty);
                            AddParam(cmdHdr, "NVarChar", reqId);
                            AddParam(cmdHdr, "NVarChar", reqNo);
                            AddParam(cmdHdr, "NVarChar", userCode);
                            AddParam(cmdHdr, "NVarChar", reqDate);
                            AddParam(cmdHdr, "NVarChar", reqTime);
                            AddParam(cmdHdr, "NVarChar", reqTs);
                            AddParam(cmdHdr, "NVarChar", reqDate);
                            AddParam(cmdHdr, "NVarChar", reqTime);
                            AddParam(cmdHdr, "NVarChar", reqTs);
                            AddParam(cmdHdr, "NVarChar", hdrStatus);
                            AddParam(cmdHdr, "NVarChar", hdrPrcStatus);
                            AddParam(cmdHdr, "Integer", grpoIds.Count);
                            AddParam(cmdHdr, "Integer", grpoIds.Count);
                            AddParam(cmdHdr, "NVarChar", userCode);
                            AddParam(cmdHdr, "NVarChar", $"0 / {grpoIds.Count} Completed");
                            cmdHdr.ExecuteNonQuery();
                        }

                        int lineId = 1;
                        foreach (int grpoId in grpoIds)
                        {
                            using (var cmdIns = conn.CreateCommand())
                            {
                                cmdIns.Transaction = tx;
                                cmdIns.CommandText = hasDtlBrnm
                                    ? $"INSERT INTO \"{DtlTable}\" (\"DocEntry\", \"LineId\", \"VisOrder\", \"Object\", \"U_CHK\", \"U_REQID\", \"U_SRCOBJ\", \"U_SRCDE\", \"U_SRCDN\", " +
                                      $"\"U_DOCDT\", \"U_DUEDT\", \"U_TAXDT\", \"U_CARDCD\", \"U_CARDNM\", \"U_BRANCH\", \"U_BRNM\", \"U_SERIES\", \"U_DOCSTS\", \"U_CURSTG\", \"U_ATTEMP\", \"U_UPDDT\", \"U_UPDTM\", \"U_UPDTS\", \"U_RESSTS\", \"U_NOTPND\", \"U_NOTSTS\") " +
                                      $"SELECT ?, ?, ?, '{UdoCode}', 'Y', ?, '20', T0.\"DocEntry\", TO_NVARCHAR(T0.\"DocNum\"), T0.\"DocDate\", T0.\"DocDueDate\", T0.\"TaxDate\", T0.\"CardCode\", T0.\"CardName\", ?, ?, ?, ?, ?, 0, ?, ?, ?, 'Pending', ?, 'PENDING' " +
                                      $"FROM \"OPDN\" T0 WHERE T0.\"DocEntry\" = ?"
                                    : $"INSERT INTO \"{DtlTable}\" (\"DocEntry\", \"LineId\", \"VisOrder\", \"Object\", \"U_CHK\", \"U_REQID\", \"U_SRCOBJ\", \"U_SRCDE\", \"U_SRCDN\", " +
                                      $"\"U_DOCDT\", \"U_DUEDT\", \"U_TAXDT\", \"U_CARDCD\", \"U_CARDNM\", \"U_BRANCH\", \"U_SERIES\", \"U_DOCSTS\", \"U_CURSTG\", \"U_ATTEMP\", \"U_UPDDT\", \"U_UPDTM\", \"U_UPDTS\", \"U_RESSTS\", \"U_NOTPND\", \"U_NOTSTS\") " +
                                      $"SELECT ?, ?, ?, '{UdoCode}', 'Y', ?, '20', T0.\"DocEntry\", TO_NVARCHAR(T0.\"DocNum\"), T0.\"DocDate\", T0.\"DocDueDate\", T0.\"TaxDate\", T0.\"CardCode\", T0.\"CardName\", ?, ?, ?, ?, 0, ?, ?, ?, 'Pending', ?, 'PENDING' " +
                                      $"FROM \"OPDN\" T0 WHERE T0.\"DocEntry\" = ?";
                                AddParam(cmdIns, "Integer", newDocEntry);
                                AddParam(cmdIns, "Integer", lineId);
                                AddParam(cmdIns, "Integer", lineId - 1);
                                AddParam(cmdIns, "NVarChar", reqId);
                                AddParam(cmdIns, "NVarChar", branch ?? string.Empty);
                                if (hasDtlBrnm) AddParam(cmdIns, "NVarChar", branchName ?? string.Empty);
                                AddParam(cmdIns, "NVarChar", series ?? string.Empty);
                                AddParam(cmdIns, "NVarChar", queueForPosting ? "QUEUED" : "SAVED");
                                AddParam(cmdIns, "NVarChar", queueForPosting ? "POSTING_QUEUED" : "REQUEST_SAVED");
                                AddParam(cmdIns, "NVarChar", reqDate);
                                AddParam(cmdIns, "NVarChar", reqTime);
                                AddParam(cmdIns, "NVarChar", reqTs);
                                AddParam(cmdIns, "NVarChar", queueForPosting ? "Y" : "N");
                                AddParam(cmdIns, "Integer", grpoId);
                                cmdIns.ExecuteNonQuery();
                            }
                            lineId++;
                        }

                        using (var cmdUpdOnnm = conn.CreateCommand())
                        {
                            cmdUpdOnnm.Transaction = tx;
                            cmdUpdOnnm.CommandText = $"UPDATE \"ONNM\" SET \"AutoKey\" = ? WHERE \"ObjectCode\" = '{UdoCode}'";
                            AddParam(cmdUpdOnnm, "Integer", newDocEntry + 1);
                            cmdUpdOnnm.ExecuteNonQuery();
                        }
                        using (var cmdUpdNnm1 = conn.CreateCommand())
                        {
                            cmdUpdNnm1.Transaction = tx;
                            cmdUpdNnm1.CommandText = $"UPDATE \"NNM1\" SET \"NextNumber\" = ? WHERE \"ObjectCode\" = '{UdoCode}' AND \"Series\" = ?";
                            AddParam(cmdUpdNnm1, "Integer", newDocNum + 1);
                            AddParam(cmdUpdNnm1, "Integer", udoSeries);
                            cmdUpdNnm1.ExecuteNonQuery();
                        }

                        tx.Commit();
                        Audit(tenant, "CREATE_HEADER", $"DocEntry={newDocEntry}|DocNum={newDocNum}|Docs={grpoIds.Count}|Queued={queueForPosting}");
                        if (queueForPosting)
                        {
                            RecurringJob.TriggerJob(Startup.RecurringJobId);
                        }
                        return Json(new { ok = true, docEntry = newDocEntry, docNum = newDocNum, message = $"Created request {reqNo} ({grpoIds.Count} docs)." });
                    }
                }
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, message = ex.Message });
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult UpdateHeaderConfig(string tenantId, int docEntry, string series, string branch, string branchName)
        {
            try
            {
                if (!TryGetTenant(tenantId, out var tenant, out string err))
                    return Json(new { ok = false, message = err });

                string updTs = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
                using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                {
                    conn.Open();
                    bool hasHdrBrnm = HasTableColumn(conn, HdrTable, "U_BRNM");
                    bool hasDtlBrnm = HasTableColumn(conn, DtlTable, "U_BRNM");
                    using (var tx = conn.BeginTransaction())
                    {
                        using (var cmdH = conn.CreateCommand())
                        {
                            cmdH.Transaction = tx;
                            cmdH.CommandText = hasHdrBrnm
                                ? $"UPDATE \"{HdrTable}\" SET \"U_SERIES\" = ?, \"U_BRANCH\" = ?, \"U_BRNM\" = ?, \"U_UPDTS\" = ? " +
                                  $"WHERE \"DocEntry\" = ? AND COALESCE(\"U_STATUS\", '') NOT IN ('Posted', 'Closed')"
                                : $"UPDATE \"{HdrTable}\" SET \"U_SERIES\" = ?, \"U_BRANCH\" = ?, \"U_UPDTS\" = ? " +
                                  $"WHERE \"DocEntry\" = ? AND COALESCE(\"U_STATUS\", '') NOT IN ('Posted', 'Closed')";
                            AddParam(cmdH, "NVarChar", series ?? string.Empty);
                            AddParam(cmdH, "NVarChar", branch ?? string.Empty);
                            if (hasHdrBrnm) AddParam(cmdH, "NVarChar", branchName ?? string.Empty);
                            AddParam(cmdH, "NVarChar", updTs);
                            AddParam(cmdH, "Integer", docEntry);
                            cmdH.ExecuteNonQuery();
                        }
                        using (var cmdD = conn.CreateCommand())
                        {
                            cmdD.Transaction = tx;
                            cmdD.CommandText = hasDtlBrnm
                                ? $"UPDATE \"{DtlTable}\" SET \"U_SERIES\" = ?, \"U_BRANCH\" = ?, \"U_BRNM\" = ?, \"U_SLJSN\" = '', \"U_UPDTS\" = ? " +
                                  $"WHERE \"DocEntry\" = ? AND COALESCE(\"U_DOCSTS\", '') <> 'COMPLETED'"
                                : $"UPDATE \"{DtlTable}\" SET \"U_SERIES\" = ?, \"U_BRANCH\" = ?, \"U_SLJSN\" = '', \"U_UPDTS\" = ? " +
                                  $"WHERE \"DocEntry\" = ? AND COALESCE(\"U_DOCSTS\", '') <> 'COMPLETED'";
                            AddParam(cmdD, "NVarChar", series ?? string.Empty);
                            AddParam(cmdD, "NVarChar", branch ?? string.Empty);
                            if (hasDtlBrnm) AddParam(cmdD, "NVarChar", branchName ?? string.Empty);
                            AddParam(cmdD, "NVarChar", updTs);
                            AddParam(cmdD, "Integer", docEntry);
                            cmdD.ExecuteNonQuery();
                        }
                        tx.Commit();
                    }
                }
                Audit(tenant, "UPDATE_HEADER_CONFIG", $"DocEntry={docEntry}|Series={series}|Branch={branch}");
                return Json(new { ok = true, message = $"Header {docEntry} configuration updated and stale JSON cleared." });
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, message = ex.Message });
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult PostHeader(string tenantId, int docEntry)
        {
            return QueueLinesInternal(tenantId, docEntry, null, includeFailed: true, actionName: "POST_HEADER");
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult RetryFailed(string tenantId, int docEntry, string lineIdsCsv = "")
        {
            List<int> lineIds = null;
            if (!string.IsNullOrWhiteSpace(lineIdsCsv))
            {
                lineIds = lineIdsCsv.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => int.TryParse(s.Trim(), out int id) ? id : 0)
                    .Where(id => id > 0)
                    .Distinct()
                    .ToList();
            }
            return QueueLinesInternal(tenantId, docEntry, lineIds, includeFailed: true, actionName: lineIds == null ? "RETRY_ALL_FAILED" : "RETRY_SELECTED");
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult ReleaseClaim(string tenantId, int docEntry)
        {
            try
            {
                if (!TryGetTenant(tenantId, out var tenant, out string err))
                    return Json(new { ok = false, message = err });

                int releasedLines = 0;
                using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                {
                    conn.Open();
                    using (var cmdD = conn.CreateCommand())
                    {
                        cmdD.CommandText =
                            $"UPDATE \"{DtlTable}\" SET \"U_DOCSTS\" = 'QUEUED', \"U_CURSTG\" = 'CLAIM_RELEASED', \"U_SVCINST\" = '', " +
                            $"\"U_UPDTS\" = TO_NVARCHAR(CURRENT_TIMESTAMP, 'YYYY-MM-DD HH24:MI:SS.FF3') " +
                            $"WHERE \"DocEntry\" = ? AND \"U_DOCSTS\" = 'PROCESSING' AND COALESCE(\"U_RESDE\", '') = ''";
                        AddParam(cmdD, "Integer", docEntry);
                        releasedLines = cmdD.ExecuteNonQuery();
                    }
                    using (var cmdH = conn.CreateCommand())
                    {
                        cmdH.CommandText =
                            $"UPDATE \"{HdrTable}\" SET \"U_STATUS\" = 'Open', \"U_PRCSTS\" = 'QUEUED_FOR_SERVICE', \"U_SVCINST\" = '', " +
                            $"\"U_UPDTS\" = TO_NVARCHAR(CURRENT_TIMESTAMP, 'YYYY-MM-DD HH24:MI:SS.FF3') " +
                            $"WHERE \"DocEntry\" = ? AND \"U_STATUS\" = 'Posting'";
                        AddParam(cmdH, "Integer", docEntry);
                        cmdH.ExecuteNonQuery();
                    }
                }
                Audit(tenant, "RELEASE_CLAIM", $"DocEntry={docEntry}|ReleasedLines={releasedLines}");
                return Json(new { ok = true, message = $"Released stuck claim on Header #{docEntry} ({releasedLines} line(s) re-queued)." });
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, message = ex.Message });
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult CancelHeader(string tenantId, int docEntry)
        {
            try
            {
                if (!TryGetTenant(tenantId, out var tenant, out string err))
                    return Json(new { ok = false, message = err });

                using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                {
                    conn.Open();
                    using (var cmdD = conn.CreateCommand())
                    {
                        cmdD.CommandText =
                            $"UPDATE \"{DtlTable}\" SET \"U_DOCSTS\" = 'SAVED', \"U_CURSTG\" = 'CANCELLED_BY_USER', \"U_SVCINST\" = '' " +
                            $"WHERE \"DocEntry\" = ? AND \"U_DOCSTS\" IN ('CAPTURED','QUEUED') AND COALESCE(\"U_RESDE\", '') = ''";
                        AddParam(cmdD, "Integer", docEntry);
                        cmdD.ExecuteNonQuery();
                    }
                    using (var cmdH = conn.CreateCommand())
                    {
                        cmdH.CommandText =
                            $"UPDATE \"{HdrTable}\" SET \"U_STATUS\" = 'Open', \"U_PRCSTS\" = 'SAVED_NOT_POSTED', \"U_SVCINST\" = '' " +
                            $"WHERE \"DocEntry\" = ? AND COALESCE(\"U_STATUS\", '') NOT IN ('Posted', 'Closed')";
                        AddParam(cmdH, "Integer", docEntry);
                        cmdH.ExecuteNonQuery();
                    }
                }
                Audit(tenant, "CANCEL_HEADER", $"DocEntry={docEntry}");
                return Json(new { ok = true, message = $"Header {docEntry} queue cancelled and returned to Open / SAVED_NOT_POSTED." });
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, message = ex.Message });
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult CloseHeader(string tenantId, int docEntry)
        {
            try
            {
                if (!TryGetTenant(tenantId, out var tenant, out string err))
                    return Json(new { ok = false, message = err });

                using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                {
                    conn.Open();
                    using (var cmdH = conn.CreateCommand())
                    {
                        cmdH.CommandText =
                            $"UPDATE \"{HdrTable}\" SET \"U_STATUS\" = 'Closed', \"U_PRCSTS\" = 'CLOSED', \"U_SVCINST\" = '' " +
                            $"WHERE \"DocEntry\" = ? AND COALESCE(\"U_PRCDOC\", 0) = 0";
                        AddParam(cmdH, "Integer", docEntry);
                        int affected = cmdH.ExecuteNonQuery();
                        if (affected == 0)
                            return Json(new { ok = false, message = "Cannot close header while documents are actively processing." });
                    }
                }
                Audit(tenant, "CLOSE_HEADER", $"DocEntry={docEntry}");
                return Json(new { ok = true, message = $"Header {docEntry} closed." });
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, message = ex.Message });
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult RemoveLines(string tenantId, int docEntry, string lineIdsCsv)
        {
            try
            {
                if (!TryGetTenant(tenantId, out var tenant, out string err))
                    return Json(new { ok = false, message = err });

                var ids = (lineIdsCsv ?? string.Empty).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => int.TryParse(s.Trim(), out int id) ? id : 0)
                    .Where(id => id > 0)
                    .Distinct()
                    .ToList();
                if (ids.Count == 0)
                    return Json(new { ok = false, message = "No lines selected." });

                string placeholders = string.Join(",", ids.Select(_ => "?"));
                using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                {
                    conn.Open();
                    int removed = 0;
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText =
                            $"DELETE FROM \"{DtlTable}\" WHERE \"DocEntry\" = ? AND \"LineId\" IN ({placeholders}) " +
                            $"AND \"U_DOCSTS\" IN ('SAVED','DRAFT','FAILED') AND COALESCE(\"U_RESDE\", '') = ''";
                        AddParam(cmd, "Integer", docEntry);
                        foreach (int id in ids) AddParam(cmd, "Integer", id);
                        removed = cmd.ExecuteNonQuery();
                    }
                    Audit(tenant, "REMOVE_LINES", $"DocEntry={docEntry}|Requested={ids.Count}|Removed={removed}");
                    return Json(new { ok = true, message = $"Removed {removed} unposted line(s) from Header {docEntry}." });
                }
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, message = ex.Message });
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult TriggerJobNow()
        {
            try
            {
                BackgroundApPostingService.WakeContinuousLoop();
                RecurringJob.TriggerJob(Startup.RecurringJobId);
                return Json(new { ok = true, message = $"Hangfire job '{Startup.RecurringJobId}' triggered." });
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, message = ex.Message });
            }
        }

        [HttpGet]
        public ActionResult ServiceStatus()
        {
            try
            {
                var st = BackgroundApPostingService.GetContinuousServiceStatus();
                return Json(new { ok = true, status = st }, JsonRequestBehavior.AllowGet);
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, message = ex.Message }, JsonRequestBehavior.AllowGet);
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult StartService()
        {
            try
            {
                string user = User?.Identity != null && User.Identity.IsAuthenticated ? User.Identity.Name : "WebOperator";
                var st = BackgroundApPostingService.StartContinuousService(user, "Started from Background AP UI", persistState: true);
                return Json(new { ok = true, status = st, message = "Continuous AP Posting service started (16 workers)." });
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, message = ex.Message });
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult StopService()
        {
            try
            {
                string user = User?.Identity != null && User.Identity.IsAuthenticated ? User.Identity.Name : "WebOperator";
                var st = BackgroundApPostingService.StopContinuousService(user, "Stopped from Background AP UI", persistState: true, waitMs: 0);
                return Json(new { ok = true, status = st, message = "Stopping... waiting for in-flight posts to finish." });
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, message = ex.Message });
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult RestartService()
        {
            try
            {
                string user = User?.Identity != null && User.Identity.IsAuthenticated ? User.Identity.Name : "WebOperator";
                var st = BackgroundApPostingService.RestartContinuousServiceAsync(user, "Restarted from Background AP UI");
                return Json(new { ok = true, status = st, message = "Stopping and draining in-flight posts before restart..." });
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, message = ex.Message });
            }
        }

        [HttpGet]
        public ActionResult HomeLiveSnapshot(string tenantId = "")
        {
            try
            {
                if (!TryGetTenant(tenantId, out var tenant, out string err))
                    return Json(new { ok = false, message = err }, JsonRequestBehavior.AllowGet);

                using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                {
                    conn.Open();
                    var payload = BuildHomeLiveSnapshotPayload(conn);
                    return CreateLargeJsonResult(payload, JsonRequestBehavior.AllowGet);
                }
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, message = ex.Message }, JsonRequestBehavior.AllowGet);
            }
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Tuple<DateTime, Dictionary<string, object>>> _homeOverviewV2Cache
            = new System.Collections.Concurrent.ConcurrentDictionary<string, Tuple<DateTime, Dictionary<string, object>>>(StringComparer.OrdinalIgnoreCase);

        [HttpGet]
        public ActionResult HomeOverviewV2(string tenantId = "")
        {
            try
            {
                if (!TryGetTenant(tenantId, out var tenant, out string err))
                    return Json(new { ok = false, message = err }, JsonRequestBehavior.AllowGet);

                string cacheKey = $"{tenant.Id}|{tenant.CompanyDb}";
                if (_homeOverviewV2Cache.TryGetValue(cacheKey, out var cached)
                    && (DateTime.UtcNow - cached.Item1).TotalSeconds < 10.0)
                {
                    return CreateLargeJsonResult(cached.Item2, JsonRequestBehavior.AllowGet);
                }

                using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                {
                    conn.Open();
                    var payload = BuildHomeOverviewV2Payload(conn, cacheKey);
                    return CreateLargeJsonResult(payload, JsonRequestBehavior.AllowGet);
                }
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, message = ex.Message }, JsonRequestBehavior.AllowGet);
            }
        }

        [HttpGet]
        public ActionResult TopSuppliers(string tenantId = "")
        {
            try
            {
                if (!TryGetTenant(tenantId, out var tenant, out string err))
                    return Json(new { ok = false, message = err }, JsonRequestBehavior.AllowGet);

                using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                {
                    conn.Open();
                    var rows = QueryTopSuppliersQ7(conn, out string q7Err);
                    return CreateLargeJsonResult(new { ok = string.IsNullOrEmpty(q7Err), rows, error = q7Err ?? string.Empty }, JsonRequestBehavior.AllowGet);
                }
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, rows = new object[0], error = ex.Message }, JsonRequestBehavior.AllowGet);
            }
        }

        [HttpGet]
        public ActionResult AccuracyCheck(string tenantId = "")
        {
            try
            {
                if (!TryGetTenant(tenantId, out var tenant, out string err))
                    return Json(new { ok = false, message = err }, JsonRequestBehavior.AllowGet);

                using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                {
                    conn.Open();
                    var checks = RunAccuracyChecksC1ToC4(conn);
                    return CreateLargeJsonResult(new { ok = true, checkedAtUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture), checks }, JsonRequestBehavior.AllowGet);
                }
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, message = ex.Message }, JsonRequestBehavior.AllowGet);
            }
        }

        internal static void ClearHomeOverviewV2CacheForTest() => _homeOverviewV2Cache.Clear();

        internal static Dictionary<string, object> BuildHomeOverviewV2Payload(IDbConnection conn, string cacheKey = null, bool bypassCache = false)
        {
            if (!bypassCache && !string.IsNullOrEmpty(cacheKey)
                && _homeOverviewV2Cache.TryGetValue(cacheKey, out var cached)
                && (DateTime.UtcNow - cached.Item1).TotalSeconds < 10.0)
            {
                return cached.Item2;
            }

            // Q1: Status donut (all requests)
            var q1Status = new List<Dictionary<string, object>>();
            string q1Err = string.Empty;
            int totalDocs = 0, postedDocs = 0, failedDocs = 0, waitingDocs = 0;
            try
            {
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText =
                        $"SELECT CASE \"U_DOCSTS\" WHEN 'COMPLETED' THEN 'Posted' WHEN 'FAILED' THEN 'Failed' WHEN 'PROCESSING' THEN 'Processing' ELSE 'Waiting' END AS \"Status\", COUNT(*) AS \"Docs\" " +
                        $"FROM \"{DtlTable}\" " +
                        $"GROUP BY CASE \"U_DOCSTS\" WHEN 'COMPLETED' THEN 'Posted' WHEN 'FAILED' THEN 'Failed' WHEN 'PROCESSING' THEN 'Processing' ELSE 'Waiting' END";
                    using (var rdr = cmd.ExecuteReader())
                    {
                        while (rdr.Read())
                        {
                            string st = GetStr(rdr, "Status");
                            int cnt = GetInt(rdr, "Docs");
                            totalDocs += cnt;
                            if (string.Equals(st, "Posted", StringComparison.OrdinalIgnoreCase)) postedDocs += cnt;
                            else if (string.Equals(st, "Failed", StringComparison.OrdinalIgnoreCase)) failedDocs += cnt;
                            else waitingDocs += cnt;
                            q1Status.Add(new Dictionary<string, object> { ["status"] = st, ["docs"] = cnt });
                        }
                    }
                }
            }
            catch (Exception ex) { q1Err = ex.Message; }

            // Q2: Bars per request (latest 10)
            var q2Requests = new List<Dictionary<string, object>>();
            string q2Err = string.Empty;
            try
            {
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText =
                        $"SELECT H.\"DocEntry\", COALESCE(H.\"U_REQNO\", '') AS \"U_REQNO\", COUNT(*) AS \"Total\", " +
                        $"SUM(CASE WHEN L.\"U_DOCSTS\" = 'COMPLETED' THEN 1 ELSE 0 END) AS \"Posted\", " +
                        $"SUM(CASE WHEN L.\"U_DOCSTS\" = 'FAILED' THEN 1 ELSE 0 END) AS \"Failed\" " +
                        $"FROM \"{HdrTable}\" H INNER JOIN \"{DtlTable}\" L ON L.\"DocEntry\" = H.\"DocEntry\" " +
                        $"GROUP BY H.\"DocEntry\", H.\"U_REQNO\" ORDER BY H.\"DocEntry\" DESC LIMIT 10";
                    using (var rdr = cmd.ExecuteReader())
                    {
                        while (rdr.Read())
                        {
                            q2Requests.Add(new Dictionary<string, object>
                            {
                                ["docEntry"] = GetInt(rdr, "DocEntry"),
                                ["reqNo"] = GetStr(rdr, "U_REQNO"),
                                ["total"] = GetInt(rdr, "Total"),
                                ["posted"] = GetInt(rdr, "Posted"),
                                ["failed"] = GetInt(rdr, "Failed")
                            });
                        }
                    }
                }
            }
            catch (Exception ex) { q2Err = ex.Message; }

            // Q3: Failure reasons donut
            var q3Failures = new List<Dictionary<string, object>>();
            string q3Err = string.Empty;
            try
            {
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText =
                        $"SELECT COALESCE(NULLIF(\"U_ERRCD\", ''), 'NO_CODE') AS \"ErrorCode\", COUNT(*) AS \"Docs\" " +
                        $"FROM \"{DtlTable}\" WHERE \"U_DOCSTS\" = 'FAILED' " +
                        $"GROUP BY COALESCE(NULLIF(\"U_ERRCD\", ''), 'NO_CODE') ORDER BY 2 DESC";
                    using (var rdr = cmd.ExecuteReader())
                    {
                        while (rdr.Read())
                        {
                            q3Failures.Add(new Dictionary<string, object> { ["errorCode"] = GetStr(rdr, "ErrorCode"), ["docs"] = GetInt(rdr, "Docs") });
                        }
                    }
                }
            }
            catch (Exception ex) { q3Err = ex.Message; }

            // Q4: Posted per day (last 14 days)
            var q4PerDay = new List<Dictionary<string, object>>();
            string q4Err = string.Empty;
            try
            {
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText =
                        $"SELECT LEFT(\"U_CMPTS\", 10) AS \"Day\", COUNT(*) AS \"Posted\" " +
                        $"FROM \"{DtlTable}\" WHERE \"U_DOCSTS\" = 'COMPLETED' AND COALESCE(\"U_CMPTS\", '') <> '' " +
                        $"GROUP BY LEFT(\"U_CMPTS\", 10) ORDER BY 1 DESC LIMIT 14";
                    using (var rdr = cmd.ExecuteReader())
                    {
                        while (rdr.Read())
                        {
                            q4PerDay.Add(new Dictionary<string, object> { ["day"] = GetStr(rdr, "Day"), ["posted"] = GetInt(rdr, "Posted") });
                        }
                    }
                }
                q4PerDay.Reverse();
            }
            catch (Exception ex) { q4Err = ex.Message; }

            // Q5: Posted per hour (today)
            var q5PerHour = new List<Dictionary<string, object>>();
            string q5Err = string.Empty;
            try
            {
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText =
                        $"SELECT SUBSTRING(\"U_CMPTS\", 12, 2) AS \"Hour\", COUNT(*) AS \"Posted\" " +
                        $"FROM \"{DtlTable}\" WHERE \"U_DOCSTS\" = 'COMPLETED' AND LEFT(\"U_CMPTS\", 10) = TO_NVARCHAR(CURRENT_DATE, 'YYYY-MM-DD') " +
                        $"GROUP BY SUBSTRING(\"U_CMPTS\", 12, 2) ORDER BY 1";
                    using (var rdr = cmd.ExecuteReader())
                    {
                        while (rdr.Read())
                        {
                            q5PerHour.Add(new Dictionary<string, object> { ["hour"] = GetStr(rdr, "Hour"), ["posted"] = GetInt(rdr, "Posted") });
                        }
                    }
                }
            }
            catch (Exception ex) { q5Err = ex.Message; }

            // Q6: Posting time groups
            var q6Buckets = new List<Dictionary<string, object>>();
            string q6Err = string.Empty;
            try
            {
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText =
                        $"SELECT \"Bucket\", COUNT(*) AS \"Docs\" FROM (" +
                        $"SELECT CASE WHEN \"U_DURMS\" < 30000 THEN '1. under 30 s' WHEN \"U_DURMS\" < 60000 THEN '2. 30-60 s' " +
                        $"WHEN \"U_DURMS\" < 120000 THEN '3. 60-120 s' ELSE '4. over 120 s' END AS \"Bucket\" " +
                        $"FROM \"{DtlTable}\" WHERE \"U_DOCSTS\" = 'COMPLETED' AND \"U_DURMS\" > 0) T " +
                        $"GROUP BY \"Bucket\" ORDER BY \"Bucket\"";
                    using (var rdr = cmd.ExecuteReader())
                    {
                        while (rdr.Read())
                        {
                            q6Buckets.Add(new Dictionary<string, object> { ["bucket"] = GetStr(rdr, "Bucket"), ["docs"] = GetInt(rdr, "Docs") });
                        }
                    }
                }
            }
            catch (Exception ex) { q6Err = ex.Message; }

            var payload = new Dictionary<string, object>
            {
                ["ok"] = true,
                ["service"] = BackgroundApPostingService.GetContinuousServiceStatus(),
                ["totals"] = new Dictionary<string, object>
                {
                    ["total"] = totalDocs,
                    ["posted"] = postedDocs,
                    ["failed"] = failedDocs,
                    ["waiting"] = waitingDocs
                },
                ["q1Status"] = q1Status,
                ["q1Error"] = q1Err,
                ["q2Requests"] = q2Requests,
                ["q2Error"] = q2Err,
                ["q3Failures"] = q3Failures,
                ["q3Error"] = q3Err,
                ["q4PerDay"] = q4PerDay,
                ["q4Error"] = q4Err,
                ["q5PerHour"] = q5PerHour,
                ["q5Error"] = q5Err,
                ["q6Buckets"] = q6Buckets,
                ["q6Error"] = q6Err
            };

            if (!string.IsNullOrEmpty(cacheKey))
                _homeOverviewV2Cache[cacheKey] = Tuple.Create(DateTime.UtcNow, payload);

            return payload;
        }

        internal static List<Dictionary<string, object>> QueryTopSuppliersQ7(IDbConnection conn, out string error)
        {
            error = string.Empty;
            var rows = new List<Dictionary<string, object>>();
            try
            {
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText =
                        $"SELECT P.\"CardCode\", P.\"CardName\", COUNT(*) AS \"Docs\", SUM(P.\"DocTotal\") AS \"Value\" " +
                        $"FROM \"{DtlTable}\" L INNER JOIN \"OPDN\" P ON P.\"DocEntry\" = L.\"U_SRCDE\" " +
                        $"WHERE L.\"U_DOCSTS\" = 'COMPLETED' " +
                        $"GROUP BY P.\"CardCode\", P.\"CardName\" ORDER BY \"Value\" DESC LIMIT 5";
                    using (var rdr = cmd.ExecuteReader())
                    {
                        while (rdr.Read())
                        {
                            rows.Add(new Dictionary<string, object>
                            {
                                ["cardCode"] = GetStr(rdr, "CardCode"),
                                ["cardName"] = GetStr(rdr, "CardName"),
                                ["docs"] = GetInt(rdr, "Docs"),
                                ["value"] = Math.Round(GetDouble(rdr, "Value"), 2)
                            });
                        }
                    }
                }
            }
            catch (Exception ex) { error = ex.Message; }
            return rows;
        }

        internal static List<Dictionary<string, object>> RunAccuracyChecksC1ToC4(IDbConnection conn)
        {
            var checks = new List<Dictionary<string, object>>();
            var defs = new[]
            {
                ("C1", "Not marked posted, but active AP invoice exists for GRPO",
                    $"SELECT DISTINCT L.\"DocEntry\", L.\"LineId\", L.\"U_DOCSTS\", L.\"U_SRCDE\", A.\"DocEntry\" AS \"ApDocEntry\", A.\"DocNum\" " +
                    $"FROM \"{DtlTable}\" L INNER JOIN \"PCH1\" I ON I.\"BaseType\" = 20 AND I.\"BaseEntry\" = L.\"U_SRCDE\" " +
                    $"INNER JOIN \"OPCH\" A ON A.\"DocEntry\" = I.\"DocEntry\" AND A.\"CANCELED\" = 'N' " +
                    $"WHERE L.\"U_DOCSTS\" <> 'COMPLETED' LIMIT 50"),
                ("C2", "Marked posted, but AP invoice is missing or cancelled",
                    $"SELECT L.\"DocEntry\", L.\"LineId\", L.\"U_SRCDE\", L.\"U_RESDE\" " +
                    $"FROM \"{DtlTable}\" L LEFT JOIN \"OPCH\" A ON TO_NVARCHAR(A.\"DocEntry\") = L.\"U_RESDE\" " +
                    $"WHERE L.\"U_DOCSTS\" = 'COMPLETED' AND (A.\"DocEntry\" IS NULL OR A.\"CANCELED\" <> 'N') LIMIT 50"),
                ("C3", "One GRPO with more than one active AP invoice",
                    $"SELECT I.\"BaseEntry\" AS \"GrpoEntry\", COUNT(DISTINCT A.\"DocEntry\") AS \"Invoices\" " +
                    $"FROM \"PCH1\" I INNER JOIN \"OPCH\" A ON A.\"DocEntry\" = I.\"DocEntry\" AND A.\"CANCELED\" = 'N' " +
                    $"WHERE I.\"BaseType\" = 20 AND I.\"BaseEntry\" IN (SELECT \"U_SRCDE\" FROM \"{DtlTable}\") " +
                    $"GROUP BY I.\"BaseEntry\" HAVING COUNT(DISTINCT A.\"DocEntry\") > 1 LIMIT 50"),
                ("C4", "Header totals that differ from lines",
                    $"SELECT H.\"DocEntry\", H.\"U_SUCDOC\", H.\"U_FAILDOC\", " +
                    $"SUM(CASE WHEN L.\"U_DOCSTS\" = 'COMPLETED' THEN 1 ELSE 0 END) AS \"LinePosted\", " +
                    $"SUM(CASE WHEN L.\"U_DOCSTS\" = 'FAILED' THEN 1 ELSE 0 END) AS \"LineFailed\" " +
                    $"FROM \"{HdrTable}\" H INNER JOIN \"{DtlTable}\" L ON L.\"DocEntry\" = H.\"DocEntry\" " +
                    $"GROUP BY H.\"DocEntry\", H.\"U_SUCDOC\", H.\"U_FAILDOC\" " +
                    $"HAVING H.\"U_SUCDOC\" <> SUM(CASE WHEN L.\"U_DOCSTS\" = 'COMPLETED' THEN 1 ELSE 0 END) " +
                    $"OR H.\"U_FAILDOC\" <> SUM(CASE WHEN L.\"U_DOCSTS\" = 'FAILED' THEN 1 ELSE 0 END) LIMIT 50")
            };

            foreach (var d in defs)
            {
                var foundRows = new List<Dictionary<string, object>>();
                string errMsg = string.Empty;
                try
                {
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = d.Item3;
                        using (var rdr = cmd.ExecuteReader())
                        {
                            while (rdr.Read())
                            {
                                var row = new Dictionary<string, object>();
                                for (int i = 0; i < rdr.FieldCount; i++)
                                {
                                    object val = rdr.IsDBNull(i) ? "" : rdr.GetValue(i);
                                    row[rdr.GetName(i)] = val;
                                }
                                foundRows.Add(row);
                            }
                        }
                    }
                }
                catch (Exception ex) { errMsg = ex.Message; }

                checks.Add(new Dictionary<string, object>
                {
                    ["id"] = d.Item1,
                    ["title"] = d.Item2,
                    ["rowCount"] = foundRows.Count,
                    ["rows"] = foundRows,
                    ["error"] = errMsg
                });
            }
            return checks;
        }

        [HttpGet]
        public ActionResult RequestDetail(int docEntry = 0, string tenantId = "")
        {
            ViewBag.DocEntry = docEntry;
            ViewBag.TenantId = tenantId ?? string.Empty;
            return View();
        }

        [HttpGet]
        public ActionResult RequestDetailData(int docEntry, string search = "", string status = "", int page = 1, int pageSize = 50, string tenantId = "")
        {
            try
            {
                if (docEntry <= 0)
                    return Json(new { ok = false, message = "Valid DocEntry is required." }, JsonRequestBehavior.AllowGet);
                if (!TryGetTenant(tenantId, out var tenant, out string err))
                    return Json(new { ok = false, message = err }, JsonRequestBehavior.AllowGet);

                if (page < 1) page = 1;
                if (pageSize < 10 || pageSize > 200) pageSize = 50;
                int offset = (page - 1) * pageSize;

                using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                {
                    conn.Open();
                    Dictionary<string, object> header = null;
                    using (var cmdH = conn.CreateCommand())
                    {
                        cmdH.CommandText = $"SELECT \"DocEntry\", \"DocNum\", COALESCE(\"U_REQNO\", '') AS \"U_REQNO\", COALESCE(\"U_STATUS\", '') AS \"U_STATUS\", COALESCE(\"U_REQTS\", '') AS \"U_REQTS\" FROM \"{HdrTable}\" WHERE \"DocEntry\" = ?";
                        AddParam(cmdH, "Integer", docEntry);
                        using (var rdr = cmdH.ExecuteReader())
                        {
                            if (rdr.Read())
                            {
                                header = new Dictionary<string, object>
                                {
                                    ["docEntry"] = GetInt(rdr, "DocEntry"),
                                    ["docNum"] = GetInt(rdr, "DocNum"),
                                    ["reqNo"] = GetStr(rdr, "U_REQNO"),
                                    ["status"] = GetStr(rdr, "U_STATUS"),
                                    ["createdTs"] = GetStr(rdr, "U_REQTS")
                                };
                            }
                        }
                    }

                    if (header == null)
                        return Json(new { ok = false, message = $"Request DocEntry {docEntry} not found." }, JsonRequestBehavior.AllowGet);

                    int tot = 0, posted = 0, failed = 0, waiting = 0;
                    using (var cmdAgg = conn.CreateCommand())
                    {
                        cmdAgg.CommandText =
                            $"SELECT " +
                            $"COUNT(*) AS \"Tot\", " +
                            $"COALESCE(SUM(CASE WHEN \"U_DOCSTS\" = 'COMPLETED' THEN 1 ELSE 0 END), 0) AS \"Posted\", " +
                            $"COALESCE(SUM(CASE WHEN \"U_DOCSTS\" = 'FAILED' THEN 1 ELSE 0 END), 0) AS \"Failed\", " +
                            $"COALESCE(SUM(CASE WHEN \"U_DOCSTS\" IN ('CAPTURED','QUEUED','PROCESSING') THEN 1 ELSE 0 END), 0) AS \"Waiting\" " +
                            $"FROM \"{DtlTable}\" WHERE \"DocEntry\" = ?";
                        AddParam(cmdAgg, "Integer", docEntry);
                        using (var rdr = cmdAgg.ExecuteReader())
                        {
                            if (rdr.Read())
                            {
                                tot = GetInt(rdr, "Tot");
                                posted = GetInt(rdr, "Posted");
                                failed = GetInt(rdr, "Failed");
                                waiting = GetInt(rdr, "Waiting");
                            }
                        }
                    }

                    var chartPoints = new List<Dictionary<string, object>>();
                    using (var cmdChart = conn.CreateCommand())
                    {
                        cmdChart.CommandText = $"SELECT \"LineId\", COALESCE(\"U_DURMS\", 0) AS \"U_DURMS\", COALESCE(\"U_DOCSTS\", '') AS \"U_DOCSTS\" FROM \"{DtlTable}\" WHERE \"DocEntry\" = ? ORDER BY \"LineId\" ASC";
                        AddParam(cmdChart, "Integer", docEntry);
                        using (var rdr = cmdChart.ExecuteReader())
                        {
                            while (rdr.Read())
                            {
                                chartPoints.Add(new Dictionary<string, object>
                                {
                                    ["lineId"] = GetInt(rdr, "LineId"),
                                    ["sec"] = Math.Round(GetLong(rdr, "U_DURMS") / 1000.0, 2),
                                    ["status"] = GetStr(rdr, "U_DOCSTS")
                                });
                            }
                        }
                    }

                    var whereParts = new List<string> { "D.\"DocEntry\" = ?" };
                    var paramList = new List<Tuple<string, object>> { Tuple.Create("Integer", (object)docEntry) };

                    if (!string.IsNullOrWhiteSpace(status))
                    {
                        string st = status.Trim().ToUpperInvariant();
                        if (st == "WAITING")
                            whereParts.Add("D.\"U_DOCSTS\" IN ('CAPTURED','QUEUED','PROCESSING')");
                        else
                        {
                            whereParts.Add("UPPER(COALESCE(D.\"U_DOCSTS\", '')) = ?");
                            paramList.Add(Tuple.Create("NVarChar", (object)st));
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(search))
                    {
                        string pat = "%" + search.Trim() + "%";
                        whereParts.Add("(TO_NVARCHAR(COALESCE(D.\"U_SRCDE\", 0)) LIKE ? OR COALESCE(D.\"U_SRCDN\", '') LIKE ? OR COALESCE(D.\"U_RESDE\", '') LIKE ? OR COALESCE(D.\"U_RESDN\", '') LIKE ?)");
                        for (int k = 0; k < 4; k++) paramList.Add(Tuple.Create("NVarChar", (object)pat));
                    }

                    string whereSql = string.Join(" AND ", whereParts);
                    int totalCount = 0;
                    using (var cmdCnt = conn.CreateCommand())
                    {
                        cmdCnt.CommandText = $"SELECT COUNT(*) FROM \"{DtlTable}\" D WHERE {whereSql}";
                        foreach (var pv in paramList) AddParam(cmdCnt, pv.Item1, pv.Item2);
                        totalCount = Convert.ToInt32(cmdCnt.ExecuteScalar(), CultureInfo.InvariantCulture);
                    }

                    var rows = new List<Dictionary<string, object>>();
                    using (var cmdRows = conn.CreateCommand())
                    {
                        cmdRows.CommandText =
                            $"SELECT D.\"LineId\", COALESCE(D.\"U_SRCDE\", 0) AS \"U_SRCDE\", COALESCE(D.\"U_RESDE\", '') AS \"U_RESDE\", COALESCE(D.\"U_RESDN\", '') AS \"U_RESDN\", " +
                            $"(SELECT COUNT(*) FROM \"PDN1\" P WHERE P.\"DocEntry\" = D.\"U_SRCDE\") AS \"GrpoLineCount\", " +
                            $"COALESCE(D.\"U_DURMS\", 0) AS \"U_DURMS\", COALESCE(D.\"U_CMPTS\", '') AS \"U_CMPTS\", " +
                            $"COALESCE(D.\"U_DOCSTS\", '') AS \"U_DOCSTS\", COALESCE(D.\"U_ERRMSG\", '') AS \"U_ERRMSG\" " +
                            $"FROM \"{DtlTable}\" D WHERE {whereSql} ORDER BY D.\"LineId\" ASC LIMIT {pageSize} OFFSET {offset}";
                        foreach (var pv in paramList) AddParam(cmdRows, pv.Item1, pv.Item2);
                        using (var rdr = cmdRows.ExecuteReader())
                        {
                            while (rdr.Read())
                            {
                                rows.Add(new Dictionary<string, object>
                                {
                                    ["lineId"] = GetInt(rdr, "LineId"),
                                    ["srcDocEntry"] = GetInt(rdr, "U_SRCDE"),
                                    ["apDocEntry"] = GetStr(rdr, "U_RESDE"),
                                    ["apDocNum"] = GetStr(rdr, "U_RESDN"),
                                    ["grpoLineCount"] = GetInt(rdr, "GrpoLineCount"),
                                    ["sec"] = Math.Round(GetLong(rdr, "U_DURMS") / 1000.0, 2),
                                    ["postedAt"] = GetStr(rdr, "U_CMPTS"),
                                    ["status"] = GetStr(rdr, "U_DOCSTS"),
                                    ["errMsg"] = GetStr(rdr, "U_ERRMSG")
                                });
                            }
                        }
                    }

                    return CreateLargeJsonResult(new
                    {
                        ok = true,
                        header,
                        totals = new { total = tot, posted, failed, waiting },
                        chartPoints,
                        totalCount,
                        page,
                        pageSize,
                        rows
                    }, JsonRequestBehavior.AllowGet);
                }
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, message = ex.Message }, JsonRequestBehavior.AllowGet);
            }
        }

        [HttpGet]
        public ActionResult Logs(string tenantId = "", int lines = 200)
        {
            try
            {
                if (lines < 20 || lines > 2000) lines = 200;
                string appDataPath = HostingEnvironment.MapPath("~/App_Data") ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "App_Data");
                string apLogPath = Path.Combine(appDataPath, "APInvoiceSyncLogs.txt");
                string content = System.IO.File.Exists(apLogPath)
                    ? string.Join(Environment.NewLine, System.IO.File.ReadAllLines(apLogPath).Reverse().Take(lines).Reverse())
                    : "No APInvoiceSyncLogs.txt entries yet.";
                return Json(new { ok = true, content }, JsonRequestBehavior.AllowGet);
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, message = ex.Message }, JsonRequestBehavior.AllowGet);
            }
        }

        private ActionResult QueueLinesInternal(string tenantId, int docEntry, List<int> lineIds, bool includeFailed, string actionName)
        {
            try
            {
                if (!TryGetTenant(tenantId, out var tenant, out string err))
                    return Json(new { ok = false, message = err });

                string updTs = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
                using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                {
                    conn.Open();
                    int queued = 0;
                    using (var cmd = conn.CreateCommand())
                    {
                        string lineFilter = (lineIds != null && lineIds.Count > 0)
                            ? $"AND \"LineId\" IN ({string.Join(",", lineIds.Select(_ => "?"))}) "
                            : string.Empty;
                        string curOwner = BackgroundApPostingService.BuildHangfireOwnerId();
                        string statusFilter = includeFailed
                            ? $"(\"U_DOCSTS\" IN ('SAVED','DRAFT','FAILED','QUEUED','CAPTURED') OR (\"U_DOCSTS\" = 'PROCESSING' AND UPPER(COALESCE(\"U_SVCINST\", '')) <> UPPER(?)))"
                            : $"(\"U_DOCSTS\" IN ('SAVED','DRAFT','QUEUED','CAPTURED') OR (\"U_DOCSTS\" = 'PROCESSING' AND UPPER(COALESCE(\"U_SVCINST\", '')) <> UPPER(?)))";
                        cmd.CommandText =
                            $"UPDATE \"{DtlTable}\" SET \"U_CHK\" = 'Y', \"U_DOCSTS\" = 'QUEUED', \"U_CURSTG\" = 'RETRY_QUEUED', " +
                            $"\"U_RESSTS\" = 'Pending', \"U_FINRES\" = 'PENDING', \"U_SVCINST\" = '', \"U_SLJSN\" = '', \"U_UPDTS\" = ? " +
                            $"WHERE \"DocEntry\" = ? AND COALESCE(\"U_RESDE\", '') = '' " +
                            $"AND COALESCE(\"U_CURSTG\", '') <> 'UNCERTAIN_RECONCILE' AND COALESCE(\"U_ERRCD\", '') <> 'UNCERTAIN_5XX' " +
                            $"AND {statusFilter} {lineFilter}";
                        AddParam(cmd, "NVarChar", updTs);
                        AddParam(cmd, "Integer", docEntry);
                        AddParam(cmd, "NVarChar", curOwner);
                        if (lineIds != null)
                        {
                            foreach (int lid in lineIds) AddParam(cmd, "Integer", lid);
                        }
                        queued = cmd.ExecuteNonQuery();
                    }
                    if (queued > 0)
                    {
                        using (var cmdH = conn.CreateCommand())
                        {
                            cmdH.CommandText =
                                $"UPDATE \"{HdrTable}\" SET \"U_STATUS\" = 'Posting', \"U_PRCSTS\" = 'QUEUED_FOR_SERVICE', \"U_SVCINST\" = '', \"U_UPDTS\" = ? " +
                                $"WHERE \"DocEntry\" = ? AND COALESCE(\"U_STATUS\", '') <> 'Closed'";
                            AddParam(cmdH, "NVarChar", updTs);
                            AddParam(cmdH, "Integer", docEntry);
                            cmdH.ExecuteNonQuery();
                        }
                        BackgroundApPostingService.WakeContinuousLoop();
                        RecurringJob.TriggerJob(Startup.RecurringJobId);
                    }
                    Audit(tenant, actionName, $"DocEntry={docEntry}|Queued={queued}");
                    return Json(new { ok = true, queued, message = queued > 0 ? $"Queued {queued} document(s) and triggered Hangfire job." : "No eligible unposted documents found." });
                }
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, message = ex.Message });
            }
        }

        [HttpGet]
        public ActionResult Telemetry(string tenantId = "")
        {
            try
            {
                var data = BackgroundApMonitoringService.BuildExecutionTelemetry(tenantId);
                return Json(new { ok = true, data }, JsonRequestBehavior.AllowGet);
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, message = ex.Message }, JsonRequestBehavior.AllowGet);
            }
        }

        [HttpGet]
        public ActionResult PendingDocs(string tenantId = "")
        {
            try
            {
                if (!TryGetTenant(tenantId, out var tenant, out string err))
                    return Json(new { ok = false, message = err }, JsonRequestBehavior.AllowGet);

                var rows = new List<Dictionary<string, object>>();
                var categoryCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

                using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                {
                    conn.Open();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText =
                            $"SELECT C.\"DocEntry\", H.\"DocNum\", C.\"LineId\", COALESCE(C.\"U_SRCDE\", 0) AS \"U_SRCDE\", " +
                            $"COALESCE(C.\"U_SRCDN\", '') AS \"U_SRCDN\", COALESCE(C.\"U_CARDCD\", '') AS \"U_CARDCD\", COALESCE(C.\"U_CARDNM\", '') AS \"U_CARDNM\", " +
                            $"COALESCE(H.\"U_STATUS\", '') AS \"H_STATUS\", COALESCE(H.\"U_PRCSTS\", '') AS \"H_PRCSTS\", " +
                            $"COALESCE(C.\"U_DOCSTS\", '') AS \"U_DOCSTS\", COALESCE(C.\"U_CURSTG\", '') AS \"U_CURSTG\", " +
                            $"COALESCE(C.\"U_SVCINST\", '') AS \"U_SVCINST\", COALESCE(C.\"U_RESDE\", '') AS \"U_RESDE\", " +
                            $"COALESCE(C.\"U_ERRCD\", '') AS \"U_ERRCD\", COALESCE(C.\"U_ERRMSG\", '') AS \"U_ERRMSG\", " +
                            $"COALESCE(C.\"U_ATTEMP\", 0) AS \"U_ATTEMP\", COALESCE(C.\"U_FAILCT\", 0) AS \"U_FAILCT\", " +
                            $"COALESCE(C.\"U_UPDTS\", '') AS \"U_UPDTS\", COALESCE(C.\"U_PSTTS\", '') AS \"U_PSTTS\", " +
                            $"CASE WHEN LENGTH(COALESCE(C.\"U_SLJSN\", TO_NCLOB(''))) > 2 THEN 1 ELSE 0 END AS \"HasPayload\" " +
                            $"FROM \"{DtlTable}\" C " +
                            $"INNER JOIN \"{HdrTable}\" H ON H.\"DocEntry\" = C.\"DocEntry\" " +
                            $"WHERE COALESCE(C.\"U_RESDE\", '') = '' OR COALESCE(C.\"U_DOCSTS\", '') <> 'COMPLETED' " +
                            $"ORDER BY C.\"DocEntry\" DESC, C.\"LineId\" ASC";

                        using (var rdr = cmd.ExecuteReader())
                        {
                            while (rdr.Read())
                            {
                                string hSts = GetStr(rdr, "H_STATUS");
                                string hPrc = GetStr(rdr, "H_PRCSTS");
                                string dSts = GetStr(rdr, "U_DOCSTS");
                                string curStg = GetStr(rdr, "U_CURSTG");
                                string svcInst = GetStr(rdr, "U_SVCINST");
                                string resDe = GetStr(rdr, "U_RESDE");
                                string errCd = GetStr(rdr, "U_ERRCD");
                                int att = GetInt(rdr, "U_ATTEMP");
                                bool hasPayload = GetInt(rdr, "HasPayload") == 1;
                                string pstTs = GetStr(rdr, "U_PSTTS");

                                string reasonCat = BackgroundApMonitoringService.ClassifyPendingReason(
                                    hSts, hPrc, dSts, curStg, svcInst, resDe, errCd, att, hasPayload, pstTs);

                                if (!categoryCounts.ContainsKey(reasonCat)) categoryCounts[reasonCat] = 0;
                                categoryCounts[reasonCat]++;

                                rows.Add(new Dictionary<string, object>
                                {
                                    ["docEntry"] = GetInt(rdr, "DocEntry"),
                                    ["docNum"] = GetInt(rdr, "DocNum"),
                                    ["lineId"] = GetInt(rdr, "LineId"),
                                    ["srcDocEntry"] = GetInt(rdr, "U_SRCDE"),
                                    ["srcDocNum"] = GetStr(rdr, "U_SRCDN"),
                                    ["cardCode"] = GetStr(rdr, "U_CARDCD"),
                                    ["cardName"] = GetStr(rdr, "U_CARDNM"),
                                    ["hdrStatus"] = hSts,
                                    ["hdrPrcSts"] = hPrc,
                                    ["docSts"] = dSts,
                                    ["curStg"] = curStg,
                                    ["svcInst"] = svcInst,
                                    ["attemptCount"] = att,
                                    ["failCount"] = GetInt(rdr, "U_FAILCT"),
                                    ["errCode"] = errCd,
                                    ["errMsg"] = GetStr(rdr, "U_ERRMSG"),
                                    ["updTs"] = GetStr(rdr, "U_UPDTS"),
                                    ["postStartTs"] = pstTs,
                                    ["hasPayload"] = hasPayload,
                                    ["reasonCategory"] = reasonCat
                                });
                            }
                        }
                    }
                }

                return CreateLargeJsonResult(new { ok = true, totalPending = rows.Count, categories = categoryCounts, rows }, JsonRequestBehavior.AllowGet);
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, message = ex.Message }, JsonRequestBehavior.AllowGet);
            }
        }

        [HttpGet]
        public ActionResult DocumentTimeline(string tenantId, int docEntry, int lineId)
        {
            try
            {
                if (!TryGetTenant(tenantId, out var tenant, out string err))
                    return Json(new { ok = false, message = err }, JsonRequestBehavior.AllowGet);

                Dictionary<string, object> dbRow = null;
                using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                {
                    conn.Open();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText =
                            $"SELECT C.\"DocEntry\", C.\"LineId\", COALESCE(C.\"U_SRCDE\", 0) AS \"U_SRCDE\", COALESCE(C.\"U_SRCDN\", '') AS \"U_SRCDN\", " +
                            $"COALESCE(C.\"U_CARDCD\", '') AS \"U_CARDCD\", COALESCE(C.\"U_CARDNM\", '') AS \"U_CARDNM\", " +
                            $"COALESCE(C.\"U_DOCSTS\", '') AS \"U_DOCSTS\", COALESCE(C.\"U_CURSTG\", '') AS \"U_CURSTG\", " +
                            $"COALESCE(C.\"U_SVCINST\", '') AS \"U_SVCINST\", COALESCE(C.\"U_RESDE\", '') AS \"U_RESDE\", COALESCE(C.\"U_RESDN\", '') AS \"U_RESDN\", " +
                            $"COALESCE(C.\"U_ERRCD\", '') AS \"U_ERRCD\", COALESCE(C.\"U_ERRMSG\", '') AS \"U_ERRMSG\", " +
                            $"COALESCE(C.\"U_ATTEMP\", 0) AS \"U_ATTEMP\", COALESCE(C.\"U_FAILCT\", 0) AS \"U_FAILCT\", " +
                            $"COALESCE(C.\"U_PSTTS\", '') AS \"U_PSTTS\", COALESCE(C.\"U_CMPTS\", '') AS \"U_CMPTS\", " +
                            $"COALESCE(C.\"U_UPDTS\", '') AS \"U_UPDTS\", COALESCE(C.\"U_DURMS\", 0) AS \"U_DURMS\", " +
                            $"COALESCE(C.\"U_STGHST\", '[]') AS \"U_STGHST\", COALESCE(C.\"U_ERRHST\", '[]') AS \"U_ERRHST\" " +
                            $"FROM \"{DtlTable}\" C WHERE C.\"DocEntry\" = ? AND C.\"LineId\" = ?";
                        AddParam(cmd, "Integer", docEntry);
                        AddParam(cmd, "Integer", lineId);
                        using (var rdr = cmd.ExecuteReader())
                        {
                            if (rdr.Read())
                            {
                                dbRow = new Dictionary<string, object>
                                {
                                    ["docEntry"] = GetInt(rdr, "DocEntry"),
                                    ["lineId"] = GetInt(rdr, "LineId"),
                                    ["srcDocEntry"] = GetInt(rdr, "U_SRCDE"),
                                    ["srcDocNum"] = GetStr(rdr, "U_SRCDN"),
                                    ["cardCode"] = GetStr(rdr, "U_CARDCD"),
                                    ["cardName"] = GetStr(rdr, "U_CARDNM"),
                                    ["docSts"] = GetStr(rdr, "U_DOCSTS"),
                                    ["curStg"] = GetStr(rdr, "U_CURSTG"),
                                    ["svcInst"] = GetStr(rdr, "U_SVCINST"),
                                    ["resDocEntry"] = GetStr(rdr, "U_RESDE"),
                                    ["resDocNum"] = GetStr(rdr, "U_RESDN"),
                                    ["errCode"] = GetStr(rdr, "U_ERRCD"),
                                    ["errMsg"] = GetStr(rdr, "U_ERRMSG"),
                                    ["attemptCount"] = GetInt(rdr, "U_ATTEMP"),
                                    ["failCount"] = GetInt(rdr, "U_FAILCT"),
                                    ["postStartTs"] = GetStr(rdr, "U_PSTTS"),
                                    ["completedTs"] = GetStr(rdr, "U_CMPTS"),
                                    ["updatedTs"] = GetStr(rdr, "U_UPDTS"),
                                    ["durationMs"] = GetLong(rdr, "U_DURMS"),
                                    ["stageHistoryJson"] = BoundHistoryJsonForResponse(GetStr(rdr, "U_STGHST"), MaxTimelineHistoryChars, out bool stgTruncated),
                                    ["stageHistoryTruncated"] = stgTruncated,
                                    ["errorHistoryJson"] = BoundHistoryJsonForResponse(GetStr(rdr, "U_ERRHST"), MaxTimelineHistoryChars, out bool errTruncated),
                                    ["errorHistoryTruncated"] = errTruncated,
                                    ["historyMaxChars"] = MaxTimelineHistoryChars
                                };
                            }
                        }
                    }
                }

                var matchedLogs = BackgroundApMonitoringService.ReadRecentBackgroundApEvents()
                    .Where(e => e.Fields.TryGetValue("HdrDocEntry", out string de) && de == docEntry.ToString(CultureInfo.InvariantCulture)
                             && e.Fields.TryGetValue("LineId", out string lid) && lid == lineId.ToString(CultureInfo.InvariantCulture))
                    .Select(e => new Dictionary<string, object>
                    {
                        ["timestamp"] = e.Timestamp,
                        ["execId"] = e.RunId,
                        ["step"] = e.Step,
                        ["level"] = e.Level,
                        ["fields"] = e.Fields,
                        ["message"] = e.Message
                    })
                    .ToList();

                return CreateLargeJsonResult(new { ok = true, dbRow, logEvents = matchedLogs }, JsonRequestBehavior.AllowGet);
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, message = ex.Message }, JsonRequestBehavior.AllowGet);
            }
        }

        [HttpGet]
        public ActionResult LogFiles()
        {
            try
            {
                var roots = BackgroundApMonitoringService.GetPermittedLogRoots();
                var files = BackgroundApMonitoringService.ListPermittedLogFiles();
                return Json(new { ok = true, roots, files }, JsonRequestBehavior.AllowGet);
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, message = ex.Message }, JsonRequestBehavior.AllowGet);
            }
        }

        [HttpGet]
        public ActionResult SearchLogs(string filePath = "", string level = "", string step = "", string query = "", string runId = "", int page = 1, int pageSize = 200)
        {
            try
            {
                if (page < 1) page = 1;
                if (pageSize < 10) pageSize = 10;
                if (pageSize > 500) pageSize = 500;

                if (string.IsNullOrWhiteSpace(filePath))
                {
                    var latest = BackgroundApMonitoringService.ListPermittedLogFiles().FirstOrDefault();
                    if (latest == null) return Json(new { ok = true, filePath = "", total = 0, entries = new object[0] }, JsonRequestBehavior.AllowGet);
                    filePath = Convert.ToString(latest["path"], CultureInfo.InvariantCulture);
                }

                if (!BackgroundApMonitoringService.TryResolvePermittedFile(filePath, out string fullPath, out _))
                {
                    return Json(new { ok = false, message = "Access denied: file is outside permitted log folders or does not exist." }, JsonRequestBehavior.AllowGet);
                }

                var entries = BackgroundApMonitoringService.ReadLogEntries(fullPath, 4000);
                IEnumerable<BackgroundApMonitoringService.ParsedLogEntry> filtered = entries;

                if (!string.IsNullOrWhiteSpace(level))
                    filtered = filtered.Where(e => string.Equals(e.Level, level.Trim(), StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(step))
                    filtered = filtered.Where(e => !string.IsNullOrEmpty(e.Step) && e.Step.IndexOf(step.Trim(), StringComparison.OrdinalIgnoreCase) >= 0);
                if (!string.IsNullOrWhiteSpace(runId))
                    filtered = filtered.Where(e => !string.IsNullOrEmpty(e.RunId) && e.RunId.IndexOf(runId.Trim(), StringComparison.OrdinalIgnoreCase) >= 0);
                if (!string.IsNullOrWhiteSpace(query))
                {
                    string q = query.Trim();
                    filtered = filtered.Where(e => !string.IsNullOrEmpty(e.RawLine) && e.RawLine.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0);
                }

                var list = filtered.Reverse().ToList();
                int total = list.Count;
                var paged = list.Skip((page - 1) * pageSize).Take(pageSize).Select(e => new Dictionary<string, object>
                {
                    ["lineNumber"] = e.LineNumber,
                    ["timestamp"] = e.Timestamp,
                    ["level"] = e.Level,
                    ["area"] = e.Area,
                    ["runId"] = e.RunId,
                    ["step"] = e.Step,
                    ["database"] = e.Database,
                    ["tenant"] = e.Tenant,
                    ["message"] = e.Message,
                    ["rawLine"] = e.RawLine,
                    ["fields"] = e.Fields
                }).ToList();

                return Json(new { ok = true, filePath = fullPath, total, page, pageSize, entries = paged }, JsonRequestBehavior.AllowGet);
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, message = ex.Message }, JsonRequestBehavior.AllowGet);
            }
        }

        [HttpGet]
        public ActionResult DownloadLog(string filePath)
        {
            if (!BackgroundApMonitoringService.TryResolvePermittedFile(filePath, out string fullPath, out _))
            {
                return new HttpStatusCodeResult(403, "Forbidden: File path is not in a permitted log directory.");
            }
            var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return File(fs, "text/plain", Path.GetFileName(fullPath));
        }

        [HttpGet]
        public ActionResult DbTables(string tenantId = "", string tableKey = "BGPOST1", int page = 1, int pageSize = 50, string filter = "")
        {
            try
            {
                if (page < 1) page = 1;
                if (pageSize < 10) pageSize = 10;
                if (pageSize > 200) pageSize = 200;

                if (string.Equals(tableKey, "HANGFIRE_JOB", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(tableKey, "HANGFIRE_STATE", StringComparison.OrdinalIgnoreCase))
                {
                    var hf = BackgroundApMonitoringService.TryReadHangfireSqlSummary();
                    return Json(new { ok = true, tableKey, source = "SQL Server DBEntities", data = hf }, JsonRequestBehavior.AllowGet);
                }

                if (!TryGetTenant(tenantId, out var tenant, out string err))
                    return Json(new { ok = false, message = err }, JsonRequestBehavior.AllowGet);

                var rows = new List<Dictionary<string, object>>();
                int offset = (page - 1) * pageSize;
                int total = 0;

                using (var conn = HanaConnectionFactory.CreateConnection(tenant.HanaConnection))
                {
                    conn.Open();
                    string f = (filter ?? string.Empty).Trim();
                    bool hasFilter = !string.IsNullOrWhiteSpace(f);
                    string likeVal = $"%{f}%";

                    if (string.Equals(tableKey, "BGPOST", StringComparison.OrdinalIgnoreCase))
                    {
                        using (var cmdCnt = conn.CreateCommand())
                        {
                            cmdCnt.CommandText = hasFilter
                                ? $"SELECT COUNT(*) FROM \"{HdrTable}\" WHERE CAST(\"DocEntry\" AS NVARCHAR(20)) LIKE ? OR COALESCE(\"U_REQNO\", '') LIKE ? OR COALESCE(\"U_STATUS\", '') LIKE ?"
                                : $"SELECT COUNT(*) FROM \"{HdrTable}\"";
                            if (hasFilter) { AddParam(cmdCnt, "NVarChar", likeVal); AddParam(cmdCnt, "NVarChar", likeVal); AddParam(cmdCnt, "NVarChar", likeVal); }
                            total = Convert.ToInt32(cmdCnt.ExecuteScalar(), CultureInfo.InvariantCulture);
                        }
                        using (var cmd = conn.CreateCommand())
                        {
                            cmd.CommandText =
                                $"SELECT \"DocEntry\", \"DocNum\", COALESCE(\"U_REQNO\", '') AS \"U_REQNO\", COALESCE(\"U_STATUS\", '') AS \"U_STATUS\", " +
                                $"COALESCE(\"U_PRCSTS\", '') AS \"U_PRCSTS\", COALESCE(\"U_SVCINST\", '') AS \"U_SVCINST\", " +
                                $"COALESCE(\"U_TOTDOC\", 0) AS \"U_TOTDOC\", COALESCE(\"U_OKCNT\", 0) AS \"U_OKCNT\", COALESCE(\"U_FAILCNT\", 0) AS \"U_FAILCNT\", " +
                                $"COALESCE(\"U_UPDTS\", '') AS \"U_UPDTS\" " +
                                $"FROM \"{HdrTable}\" " +
                                (hasFilter ? $"WHERE CAST(\"DocEntry\" AS NVARCHAR(20)) LIKE ? OR COALESCE(\"U_REQNO\", '') LIKE ? OR COALESCE(\"U_STATUS\", '') LIKE ? " : "") +
                                $"ORDER BY \"DocEntry\" DESC LIMIT {pageSize} OFFSET {offset}";
                            if (hasFilter) { AddParam(cmd, "NVarChar", likeVal); AddParam(cmd, "NVarChar", likeVal); AddParam(cmd, "NVarChar", likeVal); }
                            using (var rdr = cmd.ExecuteReader())
                            {
                                while (rdr.Read())
                                {
                                    rows.Add(new Dictionary<string, object>
                                    {
                                        ["DocEntry"] = GetInt(rdr, "DocEntry"),
                                        ["DocNum"] = GetInt(rdr, "DocNum"),
                                        ["U_REQNO"] = GetStr(rdr, "U_REQNO"),
                                        ["U_STATUS"] = GetStr(rdr, "U_STATUS"),
                                        ["U_PRCSTS"] = GetStr(rdr, "U_PRCSTS"),
                                        ["U_SVCINST"] = GetStr(rdr, "U_SVCINST"),
                                        ["U_TOTDOC"] = GetInt(rdr, "U_TOTDOC"),
                                        ["U_OKCNT"] = GetInt(rdr, "U_OKCNT"),
                                        ["U_FAILCNT"] = GetInt(rdr, "U_FAILCNT"),
                                        ["U_UPDTS"] = GetStr(rdr, "U_UPDTS")
                                    });
                                }
                            }
                        }
                    }
                    else
                    {
                        using (var cmdCnt = conn.CreateCommand())
                        {
                            cmdCnt.CommandText = hasFilter
                                ? $"SELECT COUNT(*) FROM \"{DtlTable}\" WHERE CAST(\"DocEntry\" AS NVARCHAR(20)) LIKE ? OR COALESCE(\"U_SRCDN\", '') LIKE ? OR COALESCE(\"U_DOCSTS\", '') LIKE ? OR COALESCE(\"U_CARDCD\", '') LIKE ?"
                                : $"SELECT COUNT(*) FROM \"{DtlTable}\"";
                            if (hasFilter) { AddParam(cmdCnt, "NVarChar", likeVal); AddParam(cmdCnt, "NVarChar", likeVal); AddParam(cmdCnt, "NVarChar", likeVal); AddParam(cmdCnt, "NVarChar", likeVal); }
                            total = Convert.ToInt32(cmdCnt.ExecuteScalar(), CultureInfo.InvariantCulture);
                        }
                        using (var cmd = conn.CreateCommand())
                        {
                            cmd.CommandText =
                                $"SELECT \"DocEntry\", \"LineId\", COALESCE(\"U_SRCDE\", 0) AS \"U_SRCDE\", COALESCE(\"U_SRCDN\", '') AS \"U_SRCDN\", " +
                                $"COALESCE(\"U_CARDCD\", '') AS \"U_CARDCD\", COALESCE(\"U_DOCSTS\", '') AS \"U_DOCSTS\", COALESCE(\"U_CURSTG\", '') AS \"U_CURSTG\", " +
                                $"COALESCE(\"U_RESDE\", '') AS \"U_RESDE\", COALESCE(\"U_ATTEMP\", 0) AS \"U_ATTEMP\", COALESCE(\"U_DURMS\", 0) AS \"U_DURMS\", " +
                                $"COALESCE(\"U_ERRCD\", '') AS \"U_ERRCD\", COALESCE(\"U_UPDTS\", '') AS \"U_UPDTS\" " +
                                $"FROM \"{DtlTable}\" " +
                                (hasFilter ? $"WHERE CAST(\"DocEntry\" AS NVARCHAR(20)) LIKE ? OR COALESCE(\"U_SRCDN\", '') LIKE ? OR COALESCE(\"U_DOCSTS\", '') LIKE ? OR COALESCE(\"U_CARDCD\", '') LIKE ? " : "") +
                                $"ORDER BY \"DocEntry\" DESC, \"LineId\" ASC LIMIT {pageSize} OFFSET {offset}";
                            if (hasFilter) { AddParam(cmd, "NVarChar", likeVal); AddParam(cmd, "NVarChar", likeVal); AddParam(cmd, "NVarChar", likeVal); AddParam(cmd, "NVarChar", likeVal); }
                            using (var rdr = cmd.ExecuteReader())
                            {
                                while (rdr.Read())
                                {
                                    rows.Add(new Dictionary<string, object>
                                    {
                                        ["DocEntry"] = GetInt(rdr, "DocEntry"),
                                        ["LineId"] = GetInt(rdr, "LineId"),
                                        ["U_SRCDE"] = GetInt(rdr, "U_SRCDE"),
                                        ["U_SRCDN"] = GetStr(rdr, "U_SRCDN"),
                                        ["U_CARDCD"] = GetStr(rdr, "U_CARDCD"),
                                        ["U_DOCSTS"] = GetStr(rdr, "U_DOCSTS"),
                                        ["U_CURSTG"] = GetStr(rdr, "U_CURSTG"),
                                        ["U_RESDE"] = GetStr(rdr, "U_RESDE"),
                                        ["U_ATTEMP"] = GetInt(rdr, "U_ATTEMP"),
                                        ["U_DURMS"] = GetLong(rdr, "U_DURMS"),
                                        ["U_ERRCD"] = GetStr(rdr, "U_ERRCD"),
                                        ["U_UPDTS"] = GetStr(rdr, "U_UPDTS")
                                    });
                                }
                            }
                        }
                    }
                }

                return Json(new { ok = true, tableKey, total, page, pageSize, rows }, JsonRequestBehavior.AllowGet);
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, message = ex.Message }, JsonRequestBehavior.AllowGet);
            }
        }

        [HttpGet]
        public ActionResult ExportCsv(string kind = "executions", string tenantId = "")
        {
            try
            {
                var telemetry = BackgroundApMonitoringService.BuildExecutionTelemetry(tenantId);
                string csv;
                string fileName = $"bgpost_{kind}_{DateTime.UtcNow:yyyyMMdd_HHmmss}.csv";

                if (string.Equals(kind, "auth", StringComparison.OrdinalIgnoreCase))
                {
                    var list = (List<Dictionary<string, object>>)telemetry["authEvents"];
                    csv = BackgroundApMonitoringService.BuildCsv(
                        new[] { "Timestamp", "ExecId", "Tenant", "CompanyDb", "EventType", "Mode", "SessionIdx", "Attempt", "Endpoint", "DurationMs", "HttpStatus", "Success", "Error" },
                        list.Select(r => new object[] { r["timestamp"], r["execId"], r["tenant"], r["companyDb"], r["eventType"], r["mode"], r["sessionIdx"], r["attempt"], r["endpoint"], r["durationMs"], r["httpStatus"], r["success"], r["error"] }));
                }
                else if (string.Equals(kind, "dbmetrics", StringComparison.OrdinalIgnoreCase))
                {
                    var list = (List<Dictionary<string, object>>)telemetry["dbMetrics"];
                    csv = BackgroundApMonitoringService.BuildCsv(
                        new[] { "Operation", "Calls", "Failures", "TotalMs", "AvgMs", "MinMs", "MaxMs", "TotalRows" },
                        list.Select(r => new object[] { r["opName"], r["calls"], r["failures"], r["totalMs"], r["avgMs"], r["minMs"], r["maxMs"], r["totalRows"] }));
                }
                else
                {
                    var list = (List<Dictionary<string, object>>)telemetry["executions"];
                    csv = BackgroundApMonitoringService.BuildCsv(
                        new[] { "ExecId", "Tenant", "CompanyDb", "Status", "StartUtc", "EndUtc", "DurationMs", "ClaimedHeaders", "ReadyDocs", "Processed", "Ok", "Failed", "Workers", "DbCalls", "DbMs", "LoginMs", "PostAndSaveMs" },
                        list.Select(r => new object[] { r["execId"], r["tenant"], r["companyDb"], r["status"], r["startUtc"], r["endUtc"], r["durationMs"], r["claimedHeaders"], r["readyDocs"], r["processed"], r["ok"], r["failed"], r["workersConfigured"], r["dbCalls"], r["dbMs"], r["loginMs"], r["postAndSaveMs"] }));
                }

                return File(Encoding.UTF8.GetBytes(csv), "text/csv", fileName);
            }
            catch (Exception ex)
            {
                return new HttpStatusCodeResult(500, ex.Message);
            }
        }

        private static List<Dictionary<string, object>> LoadApSeries(IDbConnection conn)
        {
            var list = new List<Dictionary<string, object>>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT \"Series\", \"SeriesName\", COALESCE(\"BPLId\", 0) AS \"BPLId\" FROM \"NNM1\" WHERE \"ObjectCode\" = '18' AND COALESCE(\"Locked\", 'N') = 'N' ORDER BY \"SeriesName\"";
                using (var rdr = cmd.ExecuteReader())
                {
                    while (rdr.Read())
                    {
                        list.Add(new Dictionary<string, object>
                        {
                            ["series"] = GetInt(rdr, "Series"),
                            ["name"] = GetStr(rdr, "SeriesName"),
                            ["bplId"] = GetInt(rdr, "BPLId")
                        });
                    }
                }
            }
            return list;
        }

        private static List<Dictionary<string, object>> LoadBranches(IDbConnection conn)
        {
            var list = new List<Dictionary<string, object>>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT \"BPLId\", \"BPLName\" FROM \"OBPL\" WHERE COALESCE(\"Disabled\", 'N') = 'N' ORDER BY \"BPLName\"";
                using (var rdr = cmd.ExecuteReader())
                {
                    while (rdr.Read())
                    {
                        list.Add(new Dictionary<string, object>
                        {
                            ["bplId"] = GetInt(rdr, "BPLId"),
                            ["name"] = GetStr(rdr, "BPLName")
                        });
                    }
                }
            }
            return list;
        }

        private static bool TryGetTenant(string tenantId, out TenantContext tenant, out string err)
        {
            tenant = null;
            err = string.Empty;
            var activeList = CentralConfigProvider.GetActiveEnvironmentAsTenantList();
            var tenants = (activeList != null && activeList.Count > 0) ? activeList : TenantRegistry.LoadTenants();
            if (tenants == null || tenants.Count == 0)
            {
                err = "Active environment (TEST/LIVE) is disabled or not configured.";
                return false;
            }
            tenant = string.IsNullOrWhiteSpace(tenantId)
                ? tenants.FirstOrDefault(t => t != null && t.Enabled)
                : tenants.FirstOrDefault(t => t != null && t.Enabled && string.Equals(t.Id, tenantId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (tenant == null)
            {
                err = $"Tenant '{tenantId}' not found or disabled.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(tenant.HanaConnection))
            {
                err = $"Tenant '{tenant.Id}' has no HanaConnection.";
                return false;
            }
            return true;
        }

        private void Audit(TenantContext tenant, string action, string detail)
        {
            string user = User?.Identity != null && User.Identity.IsAuthenticated ? User.Identity.Name : "WebOperator";
            TenXLogger.Info("APInvoiceSync", "-", tenant.Id, tenant.CompanyDb, "BGPOST_AUDIT", $"User={user}|Action={action}|{detail}");
        }

        private static void AddParam(IDbCommand cmd, string kind, object val)
        {
            object dbVal = val ?? DBNull.Value;
            if (cmd is HanaCommand hCmd)
            {
                HanaDbType dbType = kind == "Integer" ? HanaDbType.Integer : (kind == "NClob" ? HanaDbType.NClob : HanaDbType.NVarChar);
                hCmd.Parameters.Add(new HanaParameter(string.Empty, dbType) { Value = dbVal });
            }
            else
            {
                var p = cmd.CreateParameter();
                p.Value = dbVal;
                cmd.Parameters.Add(p);
            }
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _columnExistsCache =
            new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        internal static string BuildHeadersSelectSql(string whereSql, int pageSize, int offset)
        {
            return
                $"SELECT H.\"DocEntry\", H.\"DocNum\", COALESCE(H.\"U_REQID\", '') AS \"U_REQID\", COALESCE(H.\"U_REQNO\", '') AS \"U_REQNO\", " +
                $"COALESCE(H.\"U_STATUS\", '') AS \"U_STATUS\", COALESCE(H.\"U_PRCSTS\", '') AS \"U_PRCSTS\", " +
                $"COALESCE(H.\"U_SERIES\", '') AS \"U_SERIES\", COALESCE(H.\"U_BRANCH\", '') AS \"U_BRANCH\", COALESCE(B.\"BPLName\", '') AS \"BranchName\", " +
                $"COALESCE(H.\"U_USRCD\", '') AS \"U_USRCD\", COALESCE(H.\"U_REQTS\", '') AS \"U_REQTS\", " +
                $"COALESCE(H.\"U_PSTTS\", '') AS \"U_PSTTS\", COALESCE(H.\"U_PEDTS\", '') AS \"U_PEDTS\", COALESCE(H.\"U_SVCINST\", '') AS \"U_SVCINST\", " +
                $"COALESCE(L.\"LineTot\", COALESCE(H.\"U_TOTDOC\", 0)) AS \"U_TOTDOC\", " +
                $"COALESCE(L.\"LineSuc\", 0) AS \"U_SUCDOC\", " +
                $"COALESCE(L.\"LineFail\", 0) AS \"U_FAILDOC\", " +
                $"COALESCE(L.\"LinePnd\", 0) AS \"U_PNDDOC\", " +
                $"COALESCE(L.\"LinePrc\", 0) AS \"U_PRCDOC\", " +
                $"COALESCE(H.\"U_OVRRES\", '') AS \"U_OVRRES\" " +
                $"FROM (SELECT \"DocEntry\", \"DocNum\", \"U_REQID\", \"U_REQNO\", \"U_STATUS\", \"U_PRCSTS\", \"U_SERIES\", \"U_BRANCH\", \"U_USRCD\", \"U_REQTS\", \"U_PSTTS\", \"U_PEDTS\", \"U_SVCINST\", \"U_TOTDOC\", \"U_OVRRES\" FROM \"{HdrTable}\" {whereSql} ORDER BY \"DocEntry\" DESC LIMIT {pageSize} OFFSET {offset}) H " +
                $"LEFT JOIN (SELECT \"DocEntry\", COUNT(*) AS \"LineTot\", " +
                $"COALESCE(SUM(CASE WHEN \"U_DOCSTS\" = 'COMPLETED' THEN 1 ELSE 0 END), 0) AS \"LineSuc\", " +
                $"COALESCE(SUM(CASE WHEN \"U_DOCSTS\" = 'FAILED' THEN 1 ELSE 0 END), 0) AS \"LineFail\", " +
                $"COALESCE(SUM(CASE WHEN \"U_DOCSTS\" IN ('CAPTURED','QUEUED') THEN 1 ELSE 0 END), 0) AS \"LinePnd\", " +
                $"COALESCE(SUM(CASE WHEN \"U_DOCSTS\" = 'PROCESSING' THEN 1 ELSE 0 END), 0) AS \"LinePrc\" " +
                $"FROM \"{DtlTable}\" GROUP BY \"DocEntry\") L ON L.\"DocEntry\" = H.\"DocEntry\" " +
                $"LEFT JOIN \"OBPL\" B ON TO_NVARCHAR(B.\"BPLId\") = COALESCE(H.\"U_BRANCH\", '') " +
                $"ORDER BY H.\"DocEntry\" DESC";
        }

        internal static string BuildDetailsHeaderSelectSql()
        {
            return
                $"SELECT H.\"DocEntry\", H.\"DocNum\", COALESCE(H.\"U_REQID\", '') AS \"U_REQID\", COALESCE(H.\"U_REQNO\", '') AS \"U_REQNO\", " +
                $"COALESCE(H.\"U_STATUS\", '') AS \"U_STATUS\", COALESCE(H.\"U_PRCSTS\", '') AS \"U_PRCSTS\", " +
                $"COALESCE(H.\"U_SERIES\", '') AS \"U_SERIES\", COALESCE(H.\"U_BRANCH\", '') AS \"U_BRANCH\", COALESCE(B.\"BPLName\", '') AS \"BranchName\", " +
                $"COALESCE(H.\"U_USRCD\", '') AS \"U_USRCD\", COALESCE(H.\"U_USRNM\", '') AS \"U_USRNM\", " +
                $"COALESCE(H.\"U_REQTS\", '') AS \"U_REQTS\", COALESCE(H.\"U_PSTTS\", '') AS \"U_PSTTS\", COALESCE(H.\"U_PEDTS\", '') AS \"U_PEDTS\", " +
                $"COALESCE(H.\"U_OVRRES\", '') AS \"U_OVRRES\", COALESCE(H.\"U_ERRSUM\", '') AS \"U_ERRSUM\", COALESCE(H.\"U_SVCINST\", '') AS \"U_SVCINST\" " +
                $"FROM \"{HdrTable}\" H " +
                $"LEFT JOIN \"OBPL\" B ON TO_NVARCHAR(B.\"BPLId\") = COALESCE(H.\"U_BRANCH\", '') " +
                $"WHERE H.\"DocEntry\" = ?";
        }

        private static bool HasTableColumn(IDbConnection conn, string tableName, string columnName)
        {
            string key = $"{tableName}|{columnName}";
            if (_columnExistsCache.TryGetValue(key, out bool cached)) return cached;
            try
            {
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT COUNT(*) FROM \"SYS\".\"TABLE_COLUMNS\" WHERE \"SCHEMA_NAME\" = CURRENT_SCHEMA AND \"TABLE_NAME\" = ? AND \"COLUMN_NAME\" = ?";
                    AddParam(cmd, "NVarChar", tableName);
                    AddParam(cmd, "NVarChar", columnName);
                    bool exists = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
                    _columnExistsCache[key] = exists;
                    return exists;
                }
            }
            catch
            {
                return false;
            }
        }

        private static string GetStr(IDataRecord r, string col) =>
            r[col] == null || r[col] == DBNull.Value ? string.Empty : Convert.ToString(r[col], CultureInfo.InvariantCulture).Trim();

        private static int GetInt(IDataRecord r, string col) =>
            r[col] == null || r[col] == DBNull.Value ? 0 : (int.TryParse(Convert.ToString(r[col], CultureInfo.InvariantCulture).Trim(), out int v) ? v : 0);

        private static long GetLong(IDataRecord r, string col) =>
            r[col] == null || r[col] == DBNull.Value ? 0L : (long.TryParse(Convert.ToString(r[col], CultureInfo.InvariantCulture).Trim(), out long v) ? v : 0L);

        internal static Dictionary<string, object> QueryBackgroundApSummary(IDbConnection conn)
        {
            var summary = new Dictionary<string, object>();
            int failedDocs = 0;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText =
                    $"SELECT " +
                    $"COUNT(*) AS \"TotalHeaders\", " +
                    $"COALESCE(SUM(CASE WHEN UPPER(COALESCE(\"U_STATUS\", '')) IN ('OPEN','POSTING') THEN 1 ELSE 0 END), 0) AS \"ActiveHeaders\" " +
                    $"FROM \"{HdrTable}\"";
                using (var rdr = cmd.ExecuteReader())
                {
                    if (rdr.Read())
                    {
                        summary["totalHeaders"] = GetInt(rdr, "TotalHeaders");
                        summary["activeHeaders"] = GetInt(rdr, "ActiveHeaders");
                    }
                }
            }

            using (var cmd2 = conn.CreateCommand())
            {
                cmd2.CommandText =
                    $"SELECT " +
                    $"COUNT(*) AS \"TotalDocs\", " +
                    $"COALESCE(SUM(CASE WHEN \"U_DOCSTS\" IN ('CAPTURED','QUEUED') THEN 1 ELSE 0 END), 0) AS \"PendingDocs\", " +
                    $"COALESCE(SUM(CASE WHEN \"U_DOCSTS\" = 'PROCESSING' THEN 1 ELSE 0 END), 0) AS \"ProcessingDocs\", " +
                    $"COALESCE(SUM(CASE WHEN \"U_DOCSTS\" = 'COMPLETED' THEN 1 ELSE 0 END), 0) AS \"SuccessDocs\", " +
                    $"COALESCE(SUM(CASE WHEN \"U_DOCSTS\" = 'FAILED' THEN 1 ELSE 0 END), 0) AS \"FailedDocs\", " +
                    $"COALESCE(SUM(CASE WHEN \"U_DOCSTS\" IN ('CAPTURED','QUEUED') THEN 1 ELSE 0 END), 0) AS \"ReadyDocs\", " +
                    $"COALESCE(SUM(CASE WHEN \"U_DOCSTS\" = 'FAILED' AND COALESCE(\"U_RESDE\", '') = '' THEN 1 ELSE 0 END), 0) AS \"RetryableDocs\", " +
                    $"COALESCE(SUM(CASE WHEN (\"U_DOCSTS\" = 'UNCERTAIN' OR (\"U_DOCSTS\" = 'FAILED' AND (\"U_CURSTG\" = 'UNCERTAIN_RECONCILE' OR \"U_ERRCD\" = 'UNCERTAIN_5XX'))) AND COALESCE(\"U_RESDE\", '') = '' THEN 1 ELSE 0 END), 0) AS \"UncertainDocs\", " +
                    $"COALESCE(SUM(CASE WHEN \"U_DOCSTS\" IN ('SAVED','DRAFT') THEN 1 ELSE 0 END), 0) AS \"SavedDocs\", " +
                    $"COALESCE(AVG(CASE WHEN COALESCE(\"U_DURMS\", 0) > 0 THEN \"U_DURMS\" ELSE NULL END), 0) AS \"AvgDurMs\", " +
                    $"COALESCE(SUM(COALESCE(\"U_DURMS\", 0)), 0) AS \"TotalDurMs\" " +
                    $"FROM \"{DtlTable}\"";
                using (var rdr2 = cmd2.ExecuteReader())
                {
                    if (rdr2.Read())
                    {
                        int uncertainDocs = GetInt(rdr2, "UncertainDocs");
                        failedDocs = GetInt(rdr2, "FailedDocs");
                        summary["totalDocs"] = GetInt(rdr2, "TotalDocs");
                        summary["pendingDocs"] = GetInt(rdr2, "PendingDocs");
                        summary["processingDocs"] = GetInt(rdr2, "ProcessingDocs");
                        summary["successDocs"] = GetInt(rdr2, "SuccessDocs");
                        summary["failedDocs"] = failedDocs;
                        summary["readyDocs"] = GetInt(rdr2, "ReadyDocs");
                        summary["retryableDocs"] = GetInt(rdr2, "RetryableDocs");
                        summary["uncertainDocs"] = uncertainDocs;
                        summary["confirmedFailedDocs"] = Math.Max(0, failedDocs - uncertainDocs);
                        summary["skippedOrSavedDocs"] = GetInt(rdr2, "SavedDocs");
                        summary["avgPostMs"] = Math.Round(GetDouble(rdr2, "AvgDurMs"), 0);
                        summary["totalPostMs"] = GetLong(rdr2, "TotalDurMs");
                    }
                }
            }
            return summary;
        }

        internal static double ComputeMedianGapSeconds(IReadOnlyList<DateTime> completedTimestamps)
        {
            if (completedTimestamps == null || completedTimestamps.Count < 5)
                return -1;

            var sorted = completedTimestamps.OrderBy(t => t).ToList();
            var gaps = new List<double>();
            for (int i = 1; i < sorted.Count; i++)
            {
                double sec = (sorted[i] - sorted[i - 1]).TotalSeconds;
                if (sec >= 0 && sec <= 3600) gaps.Add(sec);
            }
            if (gaps.Count == 0) return -1;
            gaps.Sort();
            int mid = gaps.Count / 2;
            return gaps.Count % 2 == 1 ? gaps[mid] : (gaps[mid - 1] + gaps[mid]) / 2.0;
        }

        internal static Dictionary<string, object> BuildHomeLiveSnapshotPayload(IDbConnection conn, string logFilePath = null)
        {
            var summary = QueryBackgroundApSummary(conn);
            int totalDocs = summary.TryGetValue("totalDocs", out object vTot) ? Convert.ToInt32(vTot, CultureInfo.InvariantCulture) : 0;
            int postedDocs = summary.TryGetValue("successDocs", out object vSuc) ? Convert.ToInt32(vSuc, CultureInfo.InvariantCulture) : 0;
            int failedDocs = summary.TryGetValue("failedDocs", out object vFail) ? Convert.ToInt32(vFail, CultureInfo.InvariantCulture) : 0;
            int uncertainDocs = summary.TryGetValue("uncertainDocs", out object vUnc) ? Convert.ToInt32(vUnc, CultureInfo.InvariantCulture) : 0;
            int waitingDocs = (summary.TryGetValue("pendingDocs", out object vPnd) ? Convert.ToInt32(vPnd, CultureInfo.InvariantCulture) : 0)
                            + (summary.TryGetValue("processingDocs", out object vPrc) ? Convert.ToInt32(vPrc, CultureInfo.InvariantCulture) : 0);

            var requests = new List<Dictionary<string, object>>();
            using (var cmdReq = conn.CreateCommand())
            {
                cmdReq.CommandText =
                    $"SELECT H.\"DocEntry\", H.\"DocNum\", COALESCE(H.\"U_REQNO\", '') AS \"U_REQNO\", COALESCE(H.\"U_STATUS\", '') AS \"U_STATUS\", " +
                    $"COUNT(D.\"LineId\") AS \"Tot\", " +
                    $"COALESCE(SUM(CASE WHEN D.\"U_DOCSTS\" = 'COMPLETED' THEN 1 ELSE 0 END), 0) AS \"Posted\", " +
                    $"COALESCE(SUM(CASE WHEN D.\"U_DOCSTS\" = 'FAILED' THEN 1 ELSE 0 END), 0) AS \"Failed\", " +
                    $"COALESCE(SUM(CASE WHEN D.\"U_DOCSTS\" IN ('CAPTURED','QUEUED','PROCESSING') THEN 1 ELSE 0 END), 0) AS \"Waiting\" " +
                    $"FROM \"{HdrTable}\" H LEFT JOIN \"{DtlTable}\" D ON D.\"DocEntry\" = H.\"DocEntry\" " +
                    $"GROUP BY H.\"DocEntry\", H.\"DocNum\", H.\"U_REQNO\", H.\"U_STATUS\" " +
                    $"ORDER BY H.\"DocEntry\" DESC LIMIT 20";
                using (var rdr = cmdReq.ExecuteReader())
                {
                    while (rdr.Read())
                    {
                        requests.Add(new Dictionary<string, object>
                        {
                            ["docEntry"] = GetInt(rdr, "DocEntry"),
                            ["docNum"] = GetInt(rdr, "DocNum"),
                            ["reqNo"] = GetStr(rdr, "U_REQNO"),
                            ["status"] = GetStr(rdr, "U_STATUS"),
                            ["total"] = GetInt(rdr, "Tot"),
                            ["posted"] = GetInt(rdr, "Posted"),
                            ["failed"] = GetInt(rdr, "Failed"),
                            ["waiting"] = GetInt(rdr, "Waiting")
                        });
                    }
                }
            }

            var currentReq = requests.FirstOrDefault(r => string.Equals(Convert.ToString(r["status"]), "Posting", StringComparison.OrdinalIgnoreCase))
                          ?? requests.FirstOrDefault();

            var latestInvoices = new List<Dictionary<string, object>>();
            var completedTimes = new List<DateTime>();
            var invSeries = new List<Dictionary<string, object>>();
            if (currentReq != null)
            {
                int curDe = Convert.ToInt32(currentReq["docEntry"], CultureInfo.InvariantCulture);
                using (var cmdCur = conn.CreateCommand())
                {
                    cmdCur.CommandText =
                        $"SELECT D.\"LineId\", COALESCE(D.\"U_RESDN\", '') AS \"U_RESDN\", COALESCE(D.\"U_DURMS\", 0) AS \"U_DURMS\", COALESCE(D.\"U_CMPTS\", '') AS \"U_CMPTS\", " +
                        $"(SELECT COUNT(*) FROM \"PDN1\" P WHERE P.\"DocEntry\" = D.\"U_SRCDE\") AS \"GrpoLines\" " +
                        $"FROM \"{DtlTable}\" D WHERE D.\"DocEntry\" = ? AND D.\"U_DOCSTS\" = 'COMPLETED' ORDER BY COALESCE(D.\"U_CMPTS\", '') ASC, D.\"LineId\" ASC LIMIT 60";
                    AddParam(cmdCur, "Integer", curDe);
                    using (var rdr = cmdCur.ExecuteReader())
                    {
                        int idx = 0;
                        while (rdr.Read())
                        {
                            idx++;
                            string cmpTs = GetStr(rdr, "U_CMPTS");
                            if (DateTime.TryParse(cmpTs, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out DateTime dt))
                                completedTimes.Add(dt);
                            double sec = Math.Round(GetLong(rdr, "U_DURMS") / 1000.0, 2);
                            invSeries.Add(new Dictionary<string, object>
                            {
                                ["idx"] = idx,
                                ["lineId"] = GetInt(rdr, "LineId"),
                                ["apDocNum"] = GetStr(rdr, "U_RESDN"),
                                ["grpoLines"] = GetInt(rdr, "GrpoLines"),
                                ["sec"] = sec,
                                ["t"] = cmpTs.Length >= 19 ? cmpTs.Substring(11, 8) : cmpTs
                            });
                        }
                    }
                }
            }

            using (var cmdLatest = conn.CreateCommand())
            {
                cmdLatest.CommandText =
                    $"SELECT D.\"DocEntry\", D.\"LineId\", COALESCE(D.\"U_RESDN\", '') AS \"U_RESDN\", COALESCE(D.\"U_DURMS\", 0) AS \"U_DURMS\", COALESCE(D.\"U_CMPTS\", '') AS \"U_CMPTS\", " +
                    $"(SELECT COUNT(*) FROM \"PDN1\" P WHERE P.\"DocEntry\" = D.\"U_SRCDE\") AS \"GrpoLines\" " +
                    $"FROM \"{DtlTable}\" D WHERE D.\"U_DOCSTS\" = 'COMPLETED' ORDER BY COALESCE(D.\"U_CMPTS\", '') DESC, D.\"DocEntry\" DESC, D.\"LineId\" DESC LIMIT 10";
                using (var rdr = cmdLatest.ExecuteReader())
                {
                    while (rdr.Read())
                    {
                        string cmpTs = GetStr(rdr, "U_CMPTS");
                        latestInvoices.Add(new Dictionary<string, object>
                        {
                            ["docEntry"] = GetInt(rdr, "DocEntry"),
                            ["lineId"] = GetInt(rdr, "LineId"),
                            ["apDocNum"] = GetStr(rdr, "U_RESDN"),
                            ["grpoLines"] = GetInt(rdr, "GrpoLines"),
                            ["sec"] = Math.Round(GetLong(rdr, "U_DURMS") / 1000.0, 2),
                            ["t"] = cmpTs.Length >= 19 ? cmpTs.Substring(11, 8) : cmpTs
                        });
                    }
                }
            }

            double medianGapSec = ComputeMedianGapSeconds(completedTimes);
            int curWaiting = currentReq != null ? Convert.ToInt32(currentReq["waiting"], CultureInfo.InvariantCulture) : 0;
            string etaText = completedTimes.Count < 5 || medianGapSec < 0
                ? "calculating"
                : (curWaiting == 0 ? "completed" : $"about {Math.Max(1, (int)Math.Ceiling((curWaiting * medianGapSec) / 60.0))} min left");

            var chartsPayload = BuildDashboardChartsPayload(conn, logFilePath);
            var needsAttention = requests.Where(r => Convert.ToInt32(r["failed"], CultureInfo.InvariantCulture) > 0).ToList();

            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["service"] = BackgroundApPostingService.GetContinuousServiceStatus(),
                ["totals"] = new Dictionary<string, object>
                {
                    ["total"] = totalDocs,
                    ["posted"] = postedDocs,
                    ["failed"] = failedDocs,
                    ["uncertain"] = uncertainDocs,
                    ["waiting"] = waitingDocs
                },
                ["requests"] = requests,
                ["currentRequest"] = currentReq,
                ["medianGapSec"] = medianGapSec >= 0 ? Math.Round(medianGapSec, 1) : -1,
                ["completedSampleCount"] = completedTimes.Count,
                ["etaText"] = etaText,
                ["invoiceSeries"] = invSeries,
                ["runs"] = chartsPayload["timePerRun"],
                ["needsAttention"] = needsAttention,
                ["latestInvoices"] = latestInvoices
            };
        }

        internal static JsonResult CreateLargeJsonResult(object data, JsonRequestBehavior behavior = JsonRequestBehavior.DenyGet, int maxJsonLength = ScopedLargeJsonMaxLength)
        {
            return new JsonResult
            {
                Data = data,
                JsonRequestBehavior = behavior,
                MaxJsonLength = maxJsonLength
            };
        }

        internal static string SerializeJsonForTest(object data, int? maxJsonLength = null)
        {
            var serializer = new System.Web.Script.Serialization.JavaScriptSerializer();
            if (maxJsonLength.HasValue)
                serializer.MaxJsonLength = maxJsonLength.Value;
            return serializer.Serialize(data);
        }

        internal static string BoundHistoryJsonForResponse(string rawJson, int maxChars = MaxTimelineHistoryChars)
        {
            return BoundHistoryJsonForResponse(rawJson, maxChars, out _);
        }

        internal static string BoundHistoryJsonForResponse(string rawJson, int maxChars, out bool wasTruncated)
        {
            wasTruncated = false;
            string trimmed = (rawJson ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(trimmed))
                return "[]";
            if (maxChars <= 2 || trimmed.Length <= maxChars)
                return trimmed;

            wasTruncated = true;
            if (trimmed.StartsWith("[", StringComparison.Ordinal) && trimmed.EndsWith("]", StringComparison.Ordinal))
            {
                int searchFrom = Math.Max(1, trimmed.Length - maxChars + 1);
                int objBoundary = trimmed.IndexOf("},{", searchFrom, StringComparison.Ordinal);
                if (objBoundary >= 1 && objBoundary + 2 < trimmed.Length)
                    return "[" + trimmed.Substring(objBoundary + 2);
            }

            return trimmed.Substring(trimmed.Length - maxChars);
        }

        private static double GetDouble(IDataRecord r, string col) =>
            r[col] == null || r[col] == DBNull.Value ? 0.0 : (double.TryParse(Convert.ToString(r[col], CultureInfo.InvariantCulture).Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out double v) ? v : 0.0);
    }
}
