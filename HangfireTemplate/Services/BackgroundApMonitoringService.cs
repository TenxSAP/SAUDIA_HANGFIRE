using System;
using System.Collections.Generic;
using System.Configuration;
using System.Data;
using System.Data.SqlClient;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using HangfireTemplate.Config;

namespace HangfireTemplate.Services
{
    /// <summary>
    /// Provides read-only structured log parsing, execution/worker correlation,
    /// DB/Auth telemetry aggregation, pending document root-cause classification,
    /// allowlisted Log Explorer access, and formula-injection-safe CSV export.
    /// Never invents missing metrics or mutates posting statuses.
    /// </summary>
    public static class BackgroundApMonitoringService
    {
        private static readonly Regex TenXLineRegex = new Regex(
            @"^(?<ts>\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2}:\d{2}(?:\.\d{3})?)\s*\|\s*(?<lvl>[^|]+)\|\s*(?<area>[^|]+)\|\s*(?<runId>[^|]+)\|\s*(?<docRef>[^|]+)\|\s*(?<txId>[^|]+)\|\s*(?<step>[^|]+)\|\s*(?<msg>.*)$",
            RegexOptions.Compiled);

        private static readonly Regex BracketLineRegex = new Regex(
            @"^\[(?<ts>\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2}:\d{2}(?:\.\d{3})?)\]\s*\[(?<lvl>[^\]]+)\]\s*(?<rest>.*)$",
            RegexOptions.Compiled);

        private static readonly Regex TagDbRegex = new Regex(@"^\[DATABASE:\s*([^\]]+)\]\s*", RegexOptions.Compiled);
        private static readonly Regex TagTenantRegex = new Regex(@"^\[TENANT:\s*([^\]]+)\]\s*", RegexOptions.Compiled);

        public sealed class ParsedLogEntry
        {
            public string Timestamp { get; set; }
            public DateTime? ParsedTimestamp { get; set; }
            public string Level { get; set; }
            public string Area { get; set; }
            public string RunId { get; set; }
            public string DocRef { get; set; }
            public string TxId { get; set; }
            public string Step { get; set; }
            public string Database { get; set; }
            public string Tenant { get; set; }
            public string Message { get; set; }
            public string RawLine { get; set; }
            public string FileName { get; set; }
            public long LineNumber { get; set; }
            public Dictionary<string, string> Fields { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        public sealed class LogFolderRoot
        {
            public string Key { get; set; }
            public string Label { get; set; }
            public string FullPath { get; set; }
        }

        public static List<LogFolderRoot> GetPermittedLogRoots()
        {
            var roots = new List<LogFolderRoot>();
            string tenXRoot = TenXLogger.GetEffectiveLogRoot();
            AddRootIfValid(roots, "10XLOGS", "Central TenXLogs", tenXRoot);

            string appData = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "App_Data");
            AddRootIfValid(roots, "APPDATA", "App_Data Logs", appData);

            AddRootIfValid(roots, "CLOGS", "Legacy C:\\Logs", @"C:\Logs");
            return roots;
        }

        private static void AddRootIfValid(List<LogFolderRoot> roots, string key, string label, string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (Directory.Exists(full) && !roots.Any(r => string.Equals(r.FullPath, full, StringComparison.OrdinalIgnoreCase)))
                {
                    roots.Add(new LogFolderRoot { Key = key, Label = label, FullPath = full });
                }
            }
            catch { }
        }

        public static bool TryResolvePermittedFile(string requestedPath, out string fullPath, out LogFolderRoot matchedRoot)
        {
            fullPath = null;
            matchedRoot = null;
            if (string.IsNullOrWhiteSpace(requestedPath)) return false;

            try
            {
                string candidate = Path.GetFullPath(requestedPath.Trim());
                if (!File.Exists(candidate)) return false;

                foreach (var root in GetPermittedLogRoots())
                {
                    string prefix = root.FullPath + Path.DirectorySeparatorChar;
                    if (candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        fullPath = candidate;
                        matchedRoot = root;
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        public static List<Dictionary<string, object>> ListPermittedLogFiles()
        {
            var results = new List<Dictionary<string, object>>();
            var allowedExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".log", ".txt", ".json" };

            foreach (var root in GetPermittedLogRoots())
            {
                try
                {
                    foreach (string file in Directory.EnumerateFiles(root.FullPath, "*.*", SearchOption.AllDirectories))
                    {
                        string ext = Path.GetExtension(file);
                        if (!allowedExts.Contains(ext)) continue;

                        var fi = new FileInfo(file);
                        string rel = file.Substring(root.FullPath.Length).TrimStart(Path.DirectorySeparatorChar);
                        string fmt = ext.Equals(".json", StringComparison.OrdinalIgnoreCase)
                            ? "JSON-State"
                            : (rel.IndexOf("TaxillaSync", StringComparison.OrdinalIgnoreCase) >= 0
                                || rel.IndexOf("Hangfire", StringComparison.OrdinalIgnoreCase) >= 0
                                || rel.IndexOf("Errors", StringComparison.OrdinalIgnoreCase) >= 0
                                ? "TenXLogger-Pipe"
                                : (fi.Name.StartsWith("10XComplianceOS", StringComparison.OrdinalIgnoreCase) ? "Addon-Bracket" : "Text-Log"));

                        results.Add(new Dictionary<string, object>
                        {
                            ["path"] = fi.FullName,
                            ["relativePath"] = rel,
                            ["name"] = fi.Name,
                            ["rootKey"] = root.Key,
                            ["rootLabel"] = root.Label,
                            ["sizeBytes"] = fi.Length,
                            ["lastModifiedUtc"] = fi.LastWriteTimeUtc.ToString("O", CultureInfo.InvariantCulture),
                            ["format"] = fmt
                        });
                    }
                }
                catch { }
            }

            return results
                .OrderByDescending(x => Convert.ToString(x["lastModifiedUtc"], CultureInfo.InvariantCulture))
                .ToList();
        }

        public static ParsedLogEntry ParseLogLine(string rawLine, string fileName = "", long lineNumber = 0)
        {
            if (rawLine == null) return null;
            var entry = new ParsedLogEntry
            {
                RawLine = rawLine,
                FileName = fileName,
                LineNumber = lineNumber
            };

            Match m = TenXLineRegex.Match(rawLine);
            if (m.Success)
            {
                entry.Timestamp = m.Groups["ts"].Value.Trim();
                if (DateTime.TryParseExact(entry.Timestamp, new[] { "yyyy-MM-dd HH:mm:ss.fff", "yyyy-MM-dd HH:mm:ss" },
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out DateTime parsed))
                {
                    entry.ParsedTimestamp = parsed;
                }
                entry.Level = m.Groups["lvl"].Value.Trim();
                entry.Area = m.Groups["area"].Value.Trim();
                entry.RunId = m.Groups["runId"].Value.Trim();
                entry.DocRef = m.Groups["docRef"].Value.Trim();
                entry.TxId = m.Groups["txId"].Value.Trim();
                entry.Step = m.Groups["step"].Value.Trim();

                string msg = m.Groups["msg"].Value.Trim();
                Match mDb = TagDbRegex.Match(msg);
                if (mDb.Success)
                {
                    entry.Database = mDb.Groups[1].Value.Trim();
                    msg = msg.Substring(mDb.Length).Trim();
                }
                Match mTen = TagTenantRegex.Match(msg);
                if (mTen.Success)
                {
                    entry.Tenant = mTen.Groups[1].Value.Trim();
                    msg = msg.Substring(mTen.Length).Trim();
                }
                entry.Message = msg;
                ParseKeyValueFields(msg, entry.Fields);
                return entry;
            }

            Match bm = BracketLineRegex.Match(rawLine);
            if (bm.Success)
            {
                entry.Timestamp = bm.Groups["ts"].Value.Trim();
                if (DateTime.TryParseExact(entry.Timestamp, new[] { "yyyy-MM-dd HH:mm:ss.fff", "yyyy-MM-dd HH:mm:ss" },
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out DateTime parsed))
                {
                    entry.ParsedTimestamp = parsed;
                }
                entry.Level = bm.Groups["lvl"].Value.Trim();
                entry.Area = "Addon";
                entry.RunId = "-";
                entry.DocRef = "-";
                entry.TxId = "-";
                entry.Step = "ADDON_LOG";
                entry.Message = bm.Groups["rest"].Value.Trim();
                return entry;
            }

            entry.Level = "RAW";
            entry.Area = "-";
            entry.RunId = "-";
            entry.DocRef = "-";
            entry.TxId = "-";
            entry.Step = "-";
            entry.Message = rawLine;
            return entry;
        }

        private static void ParseKeyValueFields(string msg, Dictionary<string, string> fields)
        {
            if (string.IsNullOrWhiteSpace(msg)) return;
            // TenXLogger replaces '|' with '/' inside messages, while pipe-delimited internal messages also use '/' after SanitizeField.
            // Split by '/' only when tokens contain '=' or parse key=value segments carefully.
            string[] parts = msg.Split(new[] { '/', '|' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string rawPart in parts)
            {
                string part = rawPart.Trim();
                int eq = part.IndexOf('=');
                if (eq > 0 && eq < 40)
                {
                    string key = part.Substring(0, eq).Trim();
                    if (Regex.IsMatch(key, @"^[A-Za-z0-9_]+$"))
                    {
                        string val = part.Substring(eq + 1).Trim();
                        fields[key] = val;
                    }
                }
            }
        }

        public static List<ParsedLogEntry> ReadLogEntries(string filePath, int maxTailLines = 2000)
        {
            var result = new List<ParsedLogEntry>();
            if (!TryResolvePermittedFile(filePath, out string fullPath, out _)) return result;

            var lines = new List<string>();
            using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                long maxReadBytes = 4L * 1024L * 1024L;
                if (fs.Length > maxReadBytes)
                {
                    fs.Seek(-maxReadBytes, SeekOrigin.End);
                }
                using (var sr = new StreamReader(fs, Encoding.UTF8))
                {
                    if (fs.Length > maxReadBytes) sr.ReadLine(); // discard partial first line
                    string line;
                    while ((line = sr.ReadLine()) != null)
                    {
                        lines.Add(line);
                    }
                }
            }

            int startIdx = Math.Max(0, lines.Count - maxTailLines);
            string fileName = Path.GetFileName(fullPath);
            for (int i = startIdx; i < lines.Count; i++)
            {
                var parsed = ParseLogLine(lines[i], fileName, i + 1);
                if (parsed != null) result.Add(parsed);
            }
            return result;
        }

        public static List<ParsedLogEntry> ReadRecentBackgroundApEvents(int maxFilesPerArea = 5, int maxLinesPerFile = 4000)
        {
            var entries = new List<ParsedLogEntry>();
            string root = TenXLogger.GetEffectiveLogRoot();
            foreach (string area in new[] { "TaxillaSync", "Hangfire", "Errors" })
            {
                string dir = Path.Combine(root, area);
                if (!Directory.Exists(dir)) continue;

                var files = new DirectoryInfo(dir)
                    .GetFiles("*.log")
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .Take(maxFilesPerArea);

                foreach (var fi in files)
                {
                    entries.AddRange(ReadLogEntries(fi.FullName, maxLinesPerFile));
                }
            }
            return entries;
        }

        public static Dictionary<string, object> BuildExecutionTelemetry(string tenantFilter = null)
        {
            var allEntries = ReadRecentBackgroundApEvents();
            var bgSteps = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "JOB_EXEC_START", "JOB_EXEC_END", "CLAIM_PREPARE", "CLAIMED_HEADER", "HEADER_SKIP",
                "EARLY_CHILD", "PAYLOAD_INVALID", "LOGIN_PERF", "CLAIM_RELEASED", "WORKER_START",
                "WORKER_END", "WORKER_PERF", "DOC_PERF", "POST_FAILURE", "POST_SUMMARY",
                "AUTH_EVENT", "DB_OP", "SL_AUTH_ERROR", "SL_AUTH_EXCEPTION", "BGPOST_ERROR", "BGPOST_AUDIT"
            };

            var relevant = allEntries
                .Where(e => bgSteps.Contains(e.Step) || string.Equals(e.Area, "APInvoiceSync", StringComparison.OrdinalIgnoreCase))
                .Where(e => string.IsNullOrWhiteSpace(tenantFilter)
                    || string.Equals(e.Tenant, tenantFilter, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(e.DocRef, tenantFilter, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(GetField(e, "Tenant"), tenantFilter, StringComparison.OrdinalIgnoreCase))
                .ToList();

            // Group by RunId (excluding "-" for correlated executions; group "-" by date+tenant bucket if legacy)
            var execMap = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            var authEvents = new List<Dictionary<string, object>>();
            var dbOpsAgg = new Dictionary<string, DbAgg>(StringComparer.OrdinalIgnoreCase);

            foreach (var e in relevant)
            {
                string runKey = !string.IsNullOrWhiteSpace(e.RunId) && e.RunId != "-"
                    ? e.RunId
                    : $"LEGACY-{(e.Timestamp != null && e.Timestamp.Length >= 13 ? e.Timestamp.Substring(0, 13) : "UNKNOWN")}-{(string.IsNullOrWhiteSpace(e.DocRef) ? "-" : e.DocRef)}";

                if (!execMap.TryGetValue(runKey, out var exec))
                {
                    exec = new Dictionary<string, object>
                    {
                        ["execId"] = runKey,
                        ["isLegacy"] = (e.RunId == "-" || string.IsNullOrWhiteSpace(e.RunId)),
                        ["tenant"] = !string.IsNullOrWhiteSpace(e.Tenant) ? e.Tenant : e.DocRef,
                        ["companyDb"] = !string.IsNullOrWhiteSpace(e.Database) ? e.Database : e.TxId,
                        ["startUtc"] = GetField(e, "StartUtc"),
                        ["endUtc"] = GetField(e, "EndUtc"),
                        ["firstLogTs"] = e.Timestamp,
                        ["lastLogTs"] = e.Timestamp,
                        ["durationMs"] = (long?)null,
                        ["status"] = "RECORDED",
                        ["serviceInstance"] = GetField(e, "ServiceInstance"),
                        ["claimedHeaders"] = 0,
                        ["readyDocs"] = 0,
                        ["earlyDocs"] = 0,
                        ["invalidPayloadDocs"] = 0,
                        ["processed"] = 0,
                        ["ok"] = 0,
                        ["failed"] = 0,
                        ["unposted"] = 0,
                        ["workersConfigured"] = 0,
                        ["dbCalls"] = 0,
                        ["dbMs"] = 0L,
                        ["loginMs"] = 0L,
                        ["postAndSaveMs"] = 0L,
                        ["notifyMs"] = 0L,
                        ["maxOverlap"] = 0,
                        ["workers"] = new List<Dictionary<string, object>>(),
                        ["docs"] = new List<Dictionary<string, object>>(),
                        ["authEvents"] = new List<Dictionary<string, object>>(),
                        ["dbOps"] = new List<Dictionary<string, object>>()
                    };
                    execMap[runKey] = exec;
                }
                exec["lastLogTs"] = e.Timestamp;

                if (e.Step == "JOB_EXEC_START")
                {
                    exec["startUtc"] = GetField(e, "StartUtc");
                    exec["serviceInstance"] = GetField(e, "ServiceInstance");
                    exec["status"] = "RUNNING";
                }
                else if (e.Step == "JOB_EXEC_END")
                {
                    exec["endUtc"] = GetField(e, "EndUtc");
                    exec["durationMs"] = GetLongOrNull(e, "DurationMs");
                    exec["status"] = GetField(e, "Status", "COMPLETED");
                    exec["claimedHeaders"] = GetInt(e, "ClaimedHeaders");
                    exec["readyDocs"] = GetInt(e, "ReadyDocs");
                    exec["earlyDocs"] = GetInt(e, "EarlyDocs");
                    exec["invalidPayloadDocs"] = GetInt(e, "InvalidPayloadDocs");
                    exec["processed"] = GetInt(e, "Processed");
                    exec["ok"] = GetInt(e, "Ok");
                    exec["failed"] = GetInt(e, "Failed");
                    exec["unposted"] = GetInt(e, "Unposted");
                    exec["workersConfigured"] = GetInt(e, "Workers");
                    exec["dbCalls"] = GetInt(e, "DbCalls");
                    exec["dbMs"] = GetLong(e, "DbMs");
                    exec["loginMs"] = GetLong(e, "LoginMs");
                    exec["postAndSaveMs"] = GetLong(e, "PostAndSaveMs");
                    exec["notifyMs"] = GetLong(e, "NotifyMs");
                    exec["maxOverlap"] = GetInt(e, "MaxOverlap");
                }
                else if (e.Step == "CLAIM_PREPARE")
                {
                    exec["claimedHeaders"] = GetInt(e, "ClaimedHeaders");
                    exec["readyDocs"] = GetInt(e, "ReadyDocs");
                }
                else if (e.Step == "LOGIN_PERF")
                {
                    exec["loginMs"] = GetLong(e, "Ms");
                    exec["workersConfigured"] = GetInt(e, "Workers");
                }
                else if (e.Step == "POST_SUMMARY")
                {
                    exec["postAndSaveMs"] = GetLong(e, "PostAndSaveMs");
                    exec["workersConfigured"] = GetInt(e, "Workers");
                    exec["processed"] = GetInt(e, "Processed");
                    exec["ok"] = GetInt(e, "Ok");
                    exec["failed"] = GetInt(e, "Failed");
                    exec["maxOverlap"] = GetInt(e, "MaxOverlap");
                    if (exec["durationMs"] == null) exec["durationMs"] = GetLongOrNull(e, "TotalMs");
                    if (Convert.ToString(exec["status"], CultureInfo.InvariantCulture) == "RECORDED")
                    {
                        exec["status"] = GetInt(e, "Failed") > 0 ? "PARTIAL" : "COMPLETED";
                    }
                }
                else if (e.Step == "WORKER_END")
                {
                    ((List<Dictionary<string, object>>)exec["workers"]).Add(new Dictionary<string, object>
                    {
                        ["workerId"] = GetField(e, "Worker"),
                        ["startUtc"] = GetField(e, "StartUtc"),
                        ["endUtc"] = GetField(e, "EndUtc"),
                        ["durationMs"] = GetLong(e, "DurationMs"),
                        ["processed"] = GetInt(e, "Processed"),
                        ["ok"] = GetInt(e, "Ok"),
                        ["failed"] = GetInt(e, "Failed"),
                        ["avgPostMs"] = GetLong(e, "AvgPostMs"),
                        ["maxDocMs"] = GetLong(e, "MaxDocMs"),
                        ["maxDoc"] = GetField(e, "MaxDoc")
                    });
                }
                else if (e.Step == "DOC_PERF")
                {
                    ((List<Dictionary<string, object>>)exec["docs"]).Add(new Dictionary<string, object>
                    {
                        ["timestamp"] = e.Timestamp,
                        ["workerId"] = GetField(e, "Worker"),
                        ["hdrDocEntry"] = GetInt(e, "HdrDocEntry"),
                        ["lineId"] = GetInt(e, "LineId"),
                        ["grpoDocEntry"] = GetInt(e, "GRPO"),
                        ["outcome"] = GetField(e, "Outcome"),
                        ["sessionReused"] = GetField(e, "SessionReused", "Not recorded"),
                        ["authWaitMs"] = GetLongOrNull(e, "AuthWaitMs"),
                        ["postStartUtc"] = GetField(e, "PostStartUtc"),
                        ["postEndUtc"] = GetField(e, "PostEndUtc"),
                        ["postMs"] = GetLong(e, "PostMs"),
                        ["setupMs"] = GetLong(e, "SetupMs"),
                        ["writeMs"] = GetLong(e, "WriteMs"),
                        ["waitMs"] = GetLong(e, "WaitMs"),
                        ["readMs"] = GetLong(e, "ReadMs"),
                        ["saveMs"] = GetLong(e, "SaveMs"),
                        ["totalDocMs"] = GetLongOrNull(e, "TotalDocMs")
                    });
                }
                else if (e.Step == "AUTH_EVENT")
                {
                    var authRow = new Dictionary<string, object>
                    {
                        ["timestamp"] = e.Timestamp,
                        ["execId"] = e.RunId,
                        ["tenant"] = !string.IsNullOrWhiteSpace(e.Tenant) ? e.Tenant : e.DocRef,
                        ["companyDb"] = !string.IsNullOrWhiteSpace(e.Database) ? e.Database : e.TxId,
                        ["eventType"] = GetField(e, "Event"),
                        ["mode"] = GetField(e, "Mode"),
                        ["sessionIdx"] = GetField(e, "SessionIdx"),
                        ["attempt"] = GetField(e, "Attempt"),
                        ["endpoint"] = GetField(e, "Endpoint"),
                        ["durationMs"] = GetLong(e, "DurationMs"),
                        ["httpStatus"] = GetInt(e, "HttpStatus"),
                        ["success"] = string.Equals(GetField(e, "Success"), "True", StringComparison.OrdinalIgnoreCase),
                        ["error"] = GetField(e, "Err")
                    };
                    ((List<Dictionary<string, object>>)exec["authEvents"]).Add(authRow);
                    authEvents.Add(authRow);
                }
                else if (e.Step == "DB_OP")
                {
                    string opName = GetField(e, "Op", "UNKNOWN");
                    long dur = GetLong(e, "DurationMs");
                    bool ok = string.Equals(GetField(e, "Success"), "True", StringComparison.OrdinalIgnoreCase);
                    int rows = GetInt(e, "Rows");

                    ((List<Dictionary<string, object>>)exec["dbOps"]).Add(new Dictionary<string, object>
                    {
                        ["timestamp"] = e.Timestamp,
                        ["op"] = opName,
                        ["durationMs"] = dur,
                        ["success"] = ok,
                        ["rows"] = rows,
                        ["error"] = GetField(e, "Err")
                    });

                    if (!dbOpsAgg.TryGetValue(opName, out var agg))
                    {
                        agg = new DbAgg { OpName = opName, MinMs = long.MaxValue };
                        dbOpsAgg[opName] = agg;
                    }
                    agg.Calls++;
                    agg.TotalMs += dur;
                    agg.TotalRows += rows;
                    if (!ok) agg.Failures++;
                    if (dur < agg.MinMs) agg.MinMs = dur;
                    if (dur > agg.MaxMs) agg.MaxMs = dur;
                }
            }

            var executions = execMap.Values
                .OrderByDescending(x => Convert.ToString(x["firstLogTs"], CultureInfo.InvariantCulture))
                .Take(50)
                .ToList();

            var dbMetrics = dbOpsAgg.Values
                .Select(a => new Dictionary<string, object>
                {
                    ["opName"] = a.OpName,
                    ["calls"] = a.Calls,
                    ["failures"] = a.Failures,
                    ["totalMs"] = a.TotalMs,
                    ["avgMs"] = a.Calls > 0 ? Math.Round(a.TotalMs / (double)a.Calls, 1) : 0.0,
                    ["minMs"] = a.MinMs == long.MaxValue ? 0L : a.MinMs,
                    ["maxMs"] = a.MaxMs,
                    ["totalRows"] = a.TotalRows
                })
                .OrderByDescending(x => Convert.ToInt64(x["totalMs"], CultureInfo.InvariantCulture))
                .ToList();

            var hangfireSql = TryReadHangfireSqlSummary();

            return new Dictionary<string, object>
            {
                ["executions"] = executions,
                ["authEvents"] = authEvents.OrderByDescending(x => Convert.ToString(x["timestamp"], CultureInfo.InvariantCulture)).Take(100).ToList(),
                ["dbMetrics"] = dbMetrics,
                ["hangfireSql"] = hangfireSql
            };
        }

        public static Dictionary<string, object> TryReadHangfireSqlSummary()
        {
            var res = new Dictionary<string, object>
            {
                ["available"] = false,
                ["status"] = "Not queried",
                ["recentJobs"] = new List<Dictionary<string, object>>(),
                ["stateCounts"] = new Dictionary<string, int>()
            };
            try
            {
                var cs = ConfigurationManager.ConnectionStrings["DBEntities"]?.ConnectionString;
                if (string.IsNullOrWhiteSpace(cs))
                {
                    res["status"] = "DBEntities connection string not configured";
                    return res;
                }
                using (var conn = new SqlConnection(cs))
                {
                    conn.Open();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandTimeout = 5;
                        cmd.CommandText =
                            "SELECT TOP 25 j.Id, j.StateName, j.CreatedAt, j.ExpireAt, s.Reason " +
                            "FROM [HangFire].[Job] j WITH (NOLOCK) " +
                            "LEFT JOIN [HangFire].[State] s WITH (NOLOCK) ON s.Id = j.StateId " +
                            "ORDER BY j.Id DESC";
                        var jobs = new List<Dictionary<string, object>>();
                        using (var rdr = cmd.ExecuteReader())
                        {
                            while (rdr.Read())
                            {
                                jobs.Add(new Dictionary<string, object>
                                {
                                    ["id"] = rdr["Id"],
                                    ["stateName"] = Convert.ToString(rdr["StateName"], CultureInfo.InvariantCulture),
                                    ["createdAt"] = rdr["CreatedAt"] == DBNull.Value ? "" : Convert.ToDateTime(rdr["CreatedAt"], CultureInfo.InvariantCulture).ToString("O", CultureInfo.InvariantCulture),
                                    ["reason"] = rdr["Reason"] == DBNull.Value ? "" : Convert.ToString(rdr["Reason"], CultureInfo.InvariantCulture)
                                });
                            }
                        }
                        res["recentJobs"] = jobs;
                    }
                    using (var cmdCnt = conn.CreateCommand())
                    {
                        cmdCnt.CommandTimeout = 5;
                        cmdCnt.CommandText = "SELECT COALESCE(StateName, 'Unknown') AS StateName, COUNT(*) AS Cnt FROM [HangFire].[Job] WITH (NOLOCK) GROUP BY StateName";
                        var counts = new Dictionary<string, int>();
                        using (var rdr = cmdCnt.ExecuteReader())
                        {
                            while (rdr.Read())
                            {
                                counts[Convert.ToString(rdr["StateName"], CultureInfo.InvariantCulture)] = Convert.ToInt32(rdr["Cnt"], CultureInfo.InvariantCulture);
                            }
                        }
                        res["stateCounts"] = counts;
                    }
                    res["available"] = true;
                    res["status"] = "Connected";
                }
            }
            catch (Exception ex)
            {
                res["status"] = "Unavailable: " + ex.Message;
            }
            return res;
        }

        public static string ClassifyPendingReason(
            string hdrStatus, string hdrPrcSts, string docSts, string curStg,
            string svcInst, string resDocEntry, string errCode, int attemptCount,
            bool hasPayload, string postStartTs)
        {
            if (!string.IsNullOrWhiteSpace(resDocEntry)) return "COMPLETED";
            if (string.Equals(docSts, "UNCERTAIN_5XX", StringComparison.OrdinalIgnoreCase))
                return "UNCERTAIN_NEEDS_RECON";
            if (string.Equals(errCode, "PAYLOAD_INVALID", StringComparison.OrdinalIgnoreCase)
                || (attemptCount > 0 && !hasPayload && string.Equals(docSts, "FAILED", StringComparison.OrdinalIgnoreCase)))
                return "PAYLOAD_MISSING";
            if (string.Equals(docSts, "FAILED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(curStg, "QUEUED_FOR_RETRY", StringComparison.OrdinalIgnoreCase))
                return "RETRY_REQUIRED";
            if (string.Equals(docSts, "SKIPPED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(docSts, "BLOCKED", StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(curStg) && curStg.IndexOf("DUPLICATE", StringComparison.OrdinalIgnoreCase) >= 0))
                return "VALIDATION_BLOCKED";
            if (string.Equals(docSts, "SAVED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(hdrPrcSts, "SAVED_NOT_POSTED", StringComparison.OrdinalIgnoreCase))
                return "SAVED_NOT_QUEUED";
            if (string.Equals(docSts, "PROCESSING", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(postStartTs)) return "CLAIMED_NOT_STARTED";
                return "WORKER_INTERRUPTED";
            }
            if (string.Equals(docSts, "CAPTURED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(docSts, "QUEUED", StringComparison.OrdinalIgnoreCase))
            {
                return "NEVER_CLAIMED";
            }
            return "OTHER_PENDING";
        }

        public static string EscapeCsvField(object value)
        {
            string s = value == null ? string.Empty : Convert.ToString(value, CultureInfo.InvariantCulture);
            if (s.Length > 0)
            {
                char first = s[0];
                if (first == '=' || first == '+' || first == '-' || first == '@' || first == '\t' || first == '\r')
                {
                    s = "'" + s;
                }
            }
            if (s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0)
            {
                return "\"" + s.Replace("\"", "\"\"") + "\"";
            }
            return s;
        }

        public static string BuildCsv(IEnumerable<string> headers, IEnumerable<IEnumerable<object>> rows)
        {
            var sb = new StringBuilder();
            sb.AppendLine(string.Join(",", headers.Select(EscapeCsvField)));
            foreach (var row in rows)
            {
                sb.AppendLine(string.Join(",", row.Select(EscapeCsvField)));
            }
            return sb.ToString();
        }

        private static string GetField(ParsedLogEntry e, string key, string fallback = "")
        {
            return e.Fields.TryGetValue(key, out string v) ? v : fallback;
        }

        private static int GetInt(ParsedLogEntry e, string key)
        {
            return e.Fields.TryGetValue(key, out string v) && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : 0;
        }

        private static long GetLong(ParsedLogEntry e, string key)
        {
            return e.Fields.TryGetValue(key, out string v) && long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) ? n : 0L;
        }

        private static long? GetLongOrNull(ParsedLogEntry e, string key)
        {
            return e.Fields.TryGetValue(key, out string v) && long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) ? n : (long?)null;
        }

        private sealed class DbAgg
        {
            public string OpName;
            public int Calls;
            public int Failures;
            public long TotalMs;
            public long MinMs;
            public long MaxMs;
            public int TotalRows;
        }
    }
}
