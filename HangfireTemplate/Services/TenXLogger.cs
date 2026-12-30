using System;
using System.Collections.Generic;
using System.Configuration;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Collections.Concurrent;

namespace HangfireTemplate.Services
{
    internal static class TenXLogger
    {
        private const string DefaultLogRoot = @"C:\10XLogs";
        private const int DefaultMaxFileMb = 20;
        private const int DefaultRetentionDays = 30;
        private const string EventLogSource = "10XCompliance";

        private static readonly object _writeLock = new object();
        private static readonly AsyncLocal<string> _databaseContext = new AsyncLocal<string>();
        private static readonly AsyncLocal<string> _tenantContext = new AsyncLocal<string>();
        private static readonly string[] AreaFolders = { "Hangfire", "TaxillaSync", "Errors" };
        private static readonly Dictionary<string, string> MigratedProcessAreaMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["CloseDocs"] = "CloseDocs",
            ["BulkPrice"] = "BulkPrice",
            ["MRP"] = "MRP",
            ["LsPos"] = "LsPos"
        };
        private static readonly BlockingCollection<LogQueueItem> _logQueue = new BlockingCollection<LogQueueItem>(8192);
        private static readonly Thread _logWorkerThread;

        private sealed class LogQueueItem
        {
            public DateTime Now;
            public string Level;
            public string Area;
            public string AreaFolder;
            public string RunId;
            public string Step;
            public string Line;
            public string FullMessage;
            public string TenantId;
            public string DatabaseTag;
            public bool IsErrorOrWarn;
            public ManualResetEventSlim FlushSignal;
        }

        static TenXLogger()
        {
            _logWorkerThread = new Thread(ProcessLogQueue)
            {
                IsBackground = true,
                Name = "TenXLogger-BgWriter"
            };
            _logWorkerThread.Start();
        }

        private static void ProcessLogQueue()
        {
            var batch = new List<LogQueueItem>(64);
            foreach (var first in _logQueue.GetConsumingEnumerable())
            {
                if (first.FlushSignal != null)
                {
                    first.FlushSignal.Set();
                    continue;
                }
                batch.Clear();
                batch.Add(first);
                ManualResetEventSlim flushSig = null;
                while (batch.Count < 64 && _logQueue.TryTake(out var next))
                {
                    if (next.FlushSignal != null)
                    {
                        flushSig = next.FlushSignal;
                        break;
                    }
                    batch.Add(next);
                }
                WriteBatchToDiskAndDb(batch);
                if (flushSig != null) flushSig.Set();
            }
        }

        internal static void Flush(int timeoutMs = 5000)
        {
            try
            {
                using (var sig = new ManualResetEventSlim(false))
                {
                    if (_logQueue.TryAdd(new LogQueueItem { FlushSignal = sig }, Math.Min(500, timeoutMs)))
                    {
                        sig.Wait(timeoutMs);
                    }
                }
            }
            catch { }
        }

        private static string _databaseTag = "UNKNOWN";

        internal static string DatabaseTag
        {
            get => _databaseTag;
            set => _databaseTag = string.IsNullOrWhiteSpace(value) ? "UNKNOWN" : SanitizeDatabaseTag(value);
        }

        internal static string SanitizeDatabaseTag(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "UNKNOWN";
            char[] invalidChars = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(name.Length);
            foreach (char ch in name.Trim())
            {
                if (char.IsWhiteSpace(ch) || ch == '/' || ch == '\\' || invalidChars.Contains(ch))
                {
                    sb.Append('_');
                }
                else
                {
                    sb.Append(ch);
                }
            }
            string sanitized = sb.ToString().Trim('_', '.');
            return string.IsNullOrWhiteSpace(sanitized) ? "UNKNOWN" : sanitized;
        }

        private sealed class DatabaseScopeDisposable : IDisposable
        {
            private readonly string _previous;
            private bool _disposed;

            public DatabaseScopeDisposable(string previous)
            {
                _previous = previous;
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                _databaseContext.Value = _previous;
            }
        }

        private sealed class TenantScopeDisposable : IDisposable
        {
            private readonly string _prevTenant;
            private readonly string _prevDb;
            private bool _disposed;

            public TenantScopeDisposable(string prevTenant, string prevDb)
            {
                _prevTenant = prevTenant;
                _prevDb = prevDb;
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                _tenantContext.Value = _prevTenant;
                _databaseContext.Value = _prevDb;
            }
        }

        internal static string CurrentTenantId => string.IsNullOrWhiteSpace(_tenantContext.Value) ? null : _tenantContext.Value;

        internal static string CurrentDatabase => string.IsNullOrWhiteSpace(_databaseContext.Value) ? null : _databaseContext.Value;

        internal static IDisposable BeginTenantScope(string tenantId, string databaseName)
        {
            string prevTenant = _tenantContext.Value;
            string prevDb = _databaseContext.Value;
            _tenantContext.Value = string.IsNullOrWhiteSpace(tenantId) ? "-" : tenantId.Trim();
            _databaseContext.Value = string.IsNullOrWhiteSpace(databaseName) ? "UNKNOWN" : databaseName.Trim();
            return new TenantScopeDisposable(prevTenant, prevDb);
        }

        internal static IDisposable BeginDatabaseScope(string databaseName)
        {
            string previous = _databaseContext.Value;
            _databaseContext.Value = string.IsNullOrWhiteSpace(databaseName) ? "UNKNOWN" : databaseName.Trim();
            return new DatabaseScopeDisposable(previous);
        }

        private static string _overrideLogRoot;
        private static long? _overrideMaxFileBytes;
        private static int? _overrideRetentionDays;
        private static bool _fallbackActive;
        private static bool _fallbackWarningLogged;
        private static DateTime _lastRetentionCheckDate = DateTime.MinValue;

        private static readonly Regex BearerTokenRegex = new Regex(@"(Bearer\s+)[A-Za-z0-9\-._~+/]+=*", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex BasicTokenRegex = new Regex(@"(Basic\s+)[A-Za-z0-9+/=]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex SecretKeyValueRegex = new Regex(@"(""?(?:Password|SapPassword|ClientSecret|AccessToken|access_token|Authorization|B1SESSION|ROUTEID)""?\s*[:=]\s*""?)([^"",\s\}&;]+)(""?)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ConnStrPwdRegex = new Regex(@"(;\s*(?:Password|PWD)\s*=\s*)([^;]+)(;?)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ConnStrPwdStartRegex = new Regex(@"(\b(?:Password|PWD)\s*=\s*)([^;]+)(;?)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        internal sealed class TimedStepScope : IDisposable
        {
            private readonly string _area;
            private readonly string _runId;
            private readonly string _docRef;
            private readonly string _txId;
            private readonly string _step;
            private readonly string _startMessage;
            private readonly Stopwatch _sw;
            private bool _disposed;

            public TimedStepScope(string area, string runId, string docRef, string txId, string step, string message)
            {
                _area = area;
                _runId = runId;
                _docRef = docRef;
                _txId = txId;
                _step = step;
                _startMessage = message;
                _sw = Stopwatch.StartNew();
                Step(_area, _runId, _docRef, _txId, _step, $"{_startMessage} [START]");
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                _sw.Stop();
                Step(_area, _runId, _docRef, _txId, _step, $"{_startMessage} [END elapsedMs={_sw.ElapsedMilliseconds}]");
            }
        }

        internal static void ConfigureForTests(string logRoot, long? maxFileBytes = null, int? retentionDays = null)
        {
            Flush(2000);
            lock (_writeLock)
            {
                _overrideLogRoot = logRoot;
                _overrideMaxFileBytes = maxFileBytes;
                _overrideRetentionDays = retentionDays;
                _fallbackActive = false;
                _fallbackWarningLogged = false;
                _lastRetentionCheckDate = DateTime.MinValue;
            }
        }

        internal static void ResetTestConfiguration()
        {
            ConfigureForTests(null, null, null);
        }

        internal static string GetConfiguredLogRoot()
        {
            if (!string.IsNullOrWhiteSpace(_overrideLogRoot))
            {
                return _overrideLogRoot.Trim();
            }

            try
            {
                var central = CentralConfigProvider.GetLoadedConfigIfAvailable();
                if (!string.IsNullOrWhiteSpace(central?.Logging?.LogRoot))
                    return central.Logging.LogRoot.Trim();
            }
            catch { }

            string cfg = ConfigurationManager.AppSettings["TenXLogRoot"] ?? ConfigurationManager.AppSettings["LogFile"];
            return string.IsNullOrWhiteSpace(cfg) ? DefaultLogRoot : cfg.Trim();
        }

        internal static string GetFallbackLogRoot()
        {
            return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Logs", "10XLogs");
        }

        internal static string GetEffectiveLogRoot()
        {
            return _fallbackActive ? GetFallbackLogRoot() : GetConfiguredLogRoot();
        }

        internal static long GetMaxFileBytes()
        {
            if (_overrideMaxFileBytes.HasValue && _overrideMaxFileBytes.Value > 0)
            {
                return _overrideMaxFileBytes.Value;
            }

            int parsed;
            string raw = ConfigurationManager.AppSettings["TenXLogMaxFileMB"];
            int mb = int.TryParse(raw, out parsed) && parsed > 0 ? parsed : DefaultMaxFileMb;
            return mb * 1024L * 1024L;
        }

        internal static int GetRetentionDays()
        {
            if (_overrideRetentionDays.HasValue && _overrideRetentionDays.Value > 0)
            {
                return _overrideRetentionDays.Value;
            }

            int parsed;
            string raw = ConfigurationManager.AppSettings["TenXLogRetentionDays"];
            return int.TryParse(raw, out parsed) && parsed > 0 ? parsed : DefaultRetentionDays;
        }

        internal static void Info(string area, string runId, string docRef, string txId, string step, string message)
        {
            Write("INFO", area, runId, docRef, txId, step, message, null);
        }

        internal static void Warn(string area, string runId, string docRef, string txId, string step, string message)
        {
            Write("WARNING", area, runId, docRef, txId, step, message, null);
        }

        internal static void Error(string area, string runId, string docRef, string txId, string step, string message, Exception ex = null)
        {
            Write("ERROR", area, runId, docRef, txId, step, message, ex);
        }

        internal static void Fatal(string area, string runId, string docRef, string txId, string step, string message, Exception ex = null)
        {
            Write("FATAL", area, runId, docRef, txId, step, message, ex);
        }

        internal static void Step(string area, string runId, string stepName, string message)
        {
            Step(area, runId, "-", "-", stepName, message);
        }

        internal static void Step(string area, string runId, string docRef, string txId, string stepName, string message)
        {
            Write("INFO", area, runId, docRef, txId, stepName, message, null);
        }

        internal static TimedStepScope BeginStep(string area, string runId, string docRef, string txId, string stepName, string message)
        {
            return new TimedStepScope(area, runId, docRef, txId, stepName, message);
        }

        internal static string Redact(string input)
        {
            if (string.IsNullOrEmpty(input)) return string.Empty;

            string redacted = BearerTokenRegex.Replace(input, "$1***REDACTED***");
            redacted = BasicTokenRegex.Replace(redacted, "$1***REDACTED***");
            redacted = SecretKeyValueRegex.Replace(redacted, "$1***REDACTED***$3");
            redacted = ConnStrPwdRegex.Replace(redacted, "$1***REDACTED***$3");
            redacted = ConnStrPwdStartRegex.Replace(redacted, "$1***REDACTED***$3");

            // Ensure raw U_XML payload content is never written to central logs
            if (redacted.IndexOf("<StandardBusinessDocument", StringComparison.OrdinalIgnoreCase) >= 0
                || redacted.IndexOf("<Invoice", StringComparison.OrdinalIgnoreCase) >= 0
                || redacted.IndexOf("<CreditNote", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                redacted = $"<xml-redacted; length={redacted.Length}>";
            }

            return redacted;
        }

        internal static string FormatLine(
            DateTime timestamp,
            string level,
            string area,
            string runId,
            string docRef,
            string txId,
            string step,
            string message)
        {
            string cleanMsg = SanitizeField(Redact(message));
            string db = CurrentDatabase ?? DatabaseTag;
            string tenant = CurrentTenantId;
            if (!string.IsNullOrEmpty(tenant) && tenant != "-")
            {
                cleanMsg = $"[TENANT: {SanitizeField(tenant)}] {cleanMsg}";
            }
            if (!string.IsNullOrEmpty(db))
            {
                cleanMsg = $"[DATABASE: {SanitizeField(db)}] {cleanMsg}";
            }
            return string.Join(" | ",
                timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
                SanitizeField(string.IsNullOrWhiteSpace(level) ? "INFO" : level),
                SanitizeField(string.IsNullOrWhiteSpace(area) ? "TaxillaSync" : area),
                SanitizeField(string.IsNullOrWhiteSpace(runId) ? "-" : runId),
                SanitizeField(string.IsNullOrWhiteSpace(docRef) ? "-" : docRef),
                SanitizeField(string.IsNullOrWhiteSpace(txId) ? "-" : txId),
                SanitizeField(string.IsNullOrWhiteSpace(step) ? "-" : step),
                cleanMsg);
        }

        private static string SanitizeField(string value)
        {
            if (string.IsNullOrEmpty(value)) return "-";
            return value
                .Replace("\r\n", " \\n ")
                .Replace("\n", " \\n ")
                .Replace("\r", " \\n ")
                .Replace("|", "/");
        }

        private static void Write(
            string level,
            string area,
            string runId,
            string docRef,
            string txId,
            string step,
            string message,
            Exception ex)
        {
            try
            {
                DateTime now = DateTime.Now;
                string fullMessage = message ?? string.Empty;
                if (ex != null)
                {
                    fullMessage = string.IsNullOrEmpty(fullMessage)
                        ? ex.ToString()
                        : $"{fullMessage} | Exception: {ex}";
                }

                string line = FormatLine(now, level, area, runId, docRef, txId, step, fullMessage);
                string areaFolder = string.Equals(area, "Hangfire", StringComparison.OrdinalIgnoreCase)
                    ? "Hangfire"
                    : (!string.IsNullOrWhiteSpace(area) && MigratedProcessAreaMap.TryGetValue(area.Trim(), out var mappedArea)
                        ? mappedArea
                        : "TaxillaSync");
                bool isErrorOrWarn = string.Equals(level, "WARNING", StringComparison.OrdinalIgnoreCase)
                                  || string.Equals(level, "ERROR", StringComparison.OrdinalIgnoreCase)
                                  || string.Equals(level, "FATAL", StringComparison.OrdinalIgnoreCase);

                var item = new LogQueueItem
                {
                    Now = now,
                    Level = level,
                    Area = area,
                    AreaFolder = areaFolder,
                    RunId = runId,
                    Step = step,
                    Line = line,
                    FullMessage = fullMessage,
                    TenantId = CurrentTenantId,
                    DatabaseTag = CurrentDatabase ?? DatabaseTag,
                    IsErrorOrWarn = isErrorOrWarn
                };

                if (_overrideLogRoot == null && _logQueue.TryAdd(item))
                {
                    return;
                }
                WriteItemToDiskAndDb(item);
            }
            catch
            {
                // Logger must never throw into callers
            }
        }

        private static void WriteBatchToDiskAndDb(List<LogQueueItem> batch)
        {
            if (batch == null || batch.Count == 0) return;
            var dbBatch = new List<(string Level, string Area, string RunId, string TenantId, string CompanyDb, string Step, string Message)>(batch.Count);
            foreach (var item in batch)
            {
                WriteItemToDiskOnly(item);
                if (!string.Equals(item.Area, "CentralConfig", StringComparison.OrdinalIgnoreCase))
                {
                    dbBatch.Add((item.Level, item.Area, item.RunId, item.TenantId, item.DatabaseTag, item.Step, item.FullMessage));
                }
            }
            if (dbBatch.Count > 0)
            {
                CentralConfigProvider.TryPersistDbLogBatch(dbBatch);
            }
        }

        private static void WriteItemToDiskAndDb(LogQueueItem item)
        {
            WriteItemToDiskOnly(item);
            if (!string.Equals(item.Area, "CentralConfig", StringComparison.OrdinalIgnoreCase))
            {
                CentralConfigProvider.TryPersistDbLog(item.Level, item.Area, item.RunId, item.TenantId, item.DatabaseTag, item.Step, item.FullMessage);
            }
        }

        private static void WriteItemToDiskOnly(LogQueueItem item)
        {
            try
            {
                DateTime now = item.Now;
                string areaFolder = item.AreaFolder;
                string line = item.Line;
                bool isErrorOrWarn = item.IsErrorOrWarn;

                lock (_writeLock)
                {
                    string root = GetEffectiveLogRoot();
                    string prevDb = _databaseContext.Value;
                    _databaseContext.Value = item.DatabaseTag;
                    try
                    {
                        EnsureFoldersExist(root);
                        RunDailyRetentionIfNeeded(root, now.Date);
                        if (MigratedProcessAreaMap.ContainsKey(areaFolder))
                        {
                            AppendLineToDateWiseProcessFile(root, areaFolder, now, line, isErrorFile: false);
                            if (isErrorOrWarn)
                            {
                                AppendLineToDateWiseProcessFile(root, areaFolder, now, line, isErrorFile: true);
                            }
                        }
                        else
                        {
                            AppendLineToArea(root, areaFolder, now, line);
                            if (isErrorOrWarn)
                            {
                                AppendLineToArea(root, "Errors", now, line);
                            }
                        }
                    }
                    catch (Exception primaryEx)
                    {
                        if (!_fallbackActive)
                        {
                            _fallbackActive = true;
                            string fallbackRoot = GetFallbackLogRoot();
                            try
                            {
                                EnsureFoldersExist(fallbackRoot);
                                if (!_fallbackWarningLogged)
                                {
                                    _fallbackWarningLogged = true;
                                    string warnMsg = $"Primary log root '{root}' is not writable ({primaryEx.Message}). Falling back to '{fallbackRoot}'.";
                                    string warnLine = FormatLine(now, "WARNING", areaFolder, item.RunId, "-", "-", "LOG_FALLBACK", warnMsg);
                                    AppendLineToArea(fallbackRoot, areaFolder, now, warnLine);
                                    AppendLineToArea(fallbackRoot, "Errors", now, warnLine);
                                    TryWriteEventLog(warnMsg, EventLogEntryType.Warning);
                                }
                                if (MigratedProcessAreaMap.ContainsKey(areaFolder))
                                {
                                    AppendLineToDateWiseProcessFile(fallbackRoot, areaFolder, now, line, isErrorFile: false);
                                    if (isErrorOrWarn)
                                    {
                                        AppendLineToDateWiseProcessFile(fallbackRoot, areaFolder, now, line, isErrorFile: true);
                                    }
                                }
                                else
                                {
                                    AppendLineToArea(fallbackRoot, areaFolder, now, line);
                                    if (isErrorOrWarn)
                                    {
                                        AppendLineToArea(fallbackRoot, "Errors", now, line);
                                    }
                                }
                            }
                            catch (Exception fallbackEx)
                            {
                                TryWriteEventLog($"TenXLogger failed on both '{root}' ({primaryEx.Message}) and '{fallbackRoot}' ({fallbackEx.Message}).", EventLogEntryType.Error);
                            }
                        }
                        else
                        {
                            TryWriteEventLog($"TenXLogger failed writing to '{root}': {primaryEx.Message}", EventLogEntryType.Error);
                        }
                    }
                    finally
                    {
                        _databaseContext.Value = prevDb;
                    }
                }
            }
            catch
            {
                // Logger must never throw into callers
            }
        }

        private static void EnsureFoldersExist(string root)
        {
            if (!Directory.Exists(root))
            {
                Directory.CreateDirectory(root);
            }
            foreach (string folder in AreaFolders)
            {
                string path = Path.Combine(root, folder);
                if (!Directory.Exists(path))
                {
                    Directory.CreateDirectory(path);
                }
            }
        }

        private static void AppendLineToDateWiseProcessFile(string root, string areaFolder, DateTime timestamp, string line, bool isErrorFile)
        {
            string dir = Path.Combine(root, areaFolder, timestamp.ToString("yyyy", CultureInfo.InvariantCulture), timestamp.ToString("MM", CultureInfo.InvariantCulture));
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string basePrefix = isErrorFile
                ? $"{timestamp:yyyy-MM-dd}-error"
                : $"{timestamp:yyyy-MM-dd}";
            string targetFile = ResolveWritableRollFile(dir, basePrefix, GetMaxFileBytes());
            WriteLineWithMutex(targetFile, line);
        }

        private static void AppendLineToArea(string root, string areaFolder, DateTime timestamp, string line)
        {
            string dir = Path.Combine(root, areaFolder);
            string tag = DatabaseTag;
            string basePrefix = $"{tag}_{areaFolder}_{timestamp:yyyyMMdd}";
            string targetFile = ResolveWritableRollFile(dir, basePrefix, GetMaxFileBytes());
            WriteLineWithMutex(targetFile, line);
        }

        private static void WriteLineWithMutex(string targetFile, string line)
        {
            string fullTarget = Path.GetFullPath(targetFile);
            string mutexName = BuildFileMutexName(fullTarget);
            Mutex fileMutex = null;
            bool acquired = false;
            try
            {
                fileMutex = new Mutex(false, mutexName);
                try
                {
                    acquired = fileMutex.WaitOne(5000);
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                }

                using (var fs = new FileStream(targetFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                using (var writer = new StreamWriter(fs, Encoding.UTF8))
                {
                    writer.WriteLine(line);
                    writer.Flush();
                    fs.Flush();
                }
            }
            finally
            {
                if (acquired && fileMutex != null)
                {
                    try { fileMutex.ReleaseMutex(); } catch { }
                }
                fileMutex?.Dispose();
            }
        }

        internal static string BuildFileMutexName(string fullPath)
        {
            string normalized = (fullPath ?? string.Empty).Trim().ToLowerInvariant();
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(normalized));
                string hex = BitConverter.ToString(hash).Replace("-", string.Empty).Substring(0, 32);
                return @"Global\TenXLog_" + hex;
            }
        }

        private static string ResolveWritableRollFile(string dir, string basePrefix, long maxBytes)
        {
            string basePath = Path.Combine(dir, basePrefix + ".log");
            if (!File.Exists(basePath) || new FileInfo(basePath).Length < maxBytes)
            {
                return basePath;
            }

            for (int i = 1; i <= 999; i++)
            {
                string rolledPath = Path.Combine(dir, $"{basePrefix}_{i:D3}.log");
                if (!File.Exists(rolledPath) || new FileInfo(rolledPath).Length < maxBytes)
                {
                    return rolledPath;
                }
            }

            return Path.Combine(dir, $"{basePrefix}_999.log");
        }

        private static void RunDailyRetentionIfNeeded(string root, DateTime today)
        {
            if (_lastRetentionCheckDate == today) return;
            _lastRetentionCheckDate = today;

            int retentionDays = GetRetentionDays();
            DateTime cutoffUtc = DateTime.UtcNow.AddDays(-retentionDays);

            foreach (string folder in AreaFolders.Concat(MigratedProcessAreaMap.Values))
            {
                string dir = Path.Combine(root, folder);
                if (!Directory.Exists(dir)) continue;

                SearchOption opt = MigratedProcessAreaMap.ContainsKey(folder)
                    ? SearchOption.AllDirectories
                    : SearchOption.TopDirectoryOnly;

                foreach (string file in Directory.GetFiles(dir, "*.log", opt))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(file) < cutoffUtc)
                        {
                            File.Delete(file);
                        }
                    }
                    catch
                    {
                        // Ignore single-file deletion errors during retention sweep
                    }
                }
            }
        }

        private static void TryWriteEventLog(string message, EventLogEntryType entryType)
        {
            try
            {
                if (!EventLog.SourceExists(EventLogSource))
                {
                    EventLog.CreateEventSource(EventLogSource, "Application");
                }
                EventLog.WriteEntry(EventLogSource, message, entryType);
            }
            catch
            {
                // EventLog may require elevation to create source; never throw from logger
            }
        }

        internal static string ReadLogFileTail(string path, int maxBytes = 2 * 1024 * 1024)
        {
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    bool truncated = false;
                    if (stream.Length > maxBytes)
                    {
                        stream.Seek(-maxBytes, SeekOrigin.End);
                        truncated = true;
                    }
                    using (var reader = new StreamReader(stream))
                    {
                        string content = reader.ReadToEnd();
                        return truncated ? "... [TRUNCATED - Showing last 2 MB of log] ...\r\n" + content : content;
                    }
                }
            }
            catch (Exception ex)
            {
                return "Error reading log file: " + ex.Message;
            }
        }
    }

    public sealed class PostingStatusStrip
    {
        public string HangfireConnected { get; set; } = "UNKNOWN";
        public string SqlStoreConnected { get; set; } = "UNKNOWN";
        public string HanaConnected { get; set; } = "UNKNOWN";
        public string ServiceLayerConnected { get; set; } = "UNKNOWN";
        public bool PostingEnabled { get; set; }
        public bool Paused { get; set; }
        public string LastRunUtc { get; set; } = string.Empty;
        public string LastRunResult { get; set; } = string.Empty;
        public string LastError { get; set; } = string.Empty;
    }

    public sealed class PostingLogQueryResult
    {
        public string MainLogPath { get; set; }
        public string ErrorLogPath { get; set; }
        public PostingStatusStrip StatusStrip { get; set; }
        public List<string> Lines { get; set; } = new List<string>();
    }

    public static class PostingLogger
    {
        private static readonly object LogLock = new object();
        private static string _overrideRoot;
        private static int _loggedPathOnce = 0;
        private static DateTime _lastRetentionDate = DateTime.MinValue;
        private static readonly HashSet<string> _seenErrorStacks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly PostingStatusStrip _strip = new PostingStatusStrip();
        private static readonly System.Collections.Concurrent.BlockingCollection<PostingWriteItem> _writeQueue =
            new System.Collections.Concurrent.BlockingCollection<PostingWriteItem>(8192);
        private static readonly System.Threading.Thread _writerThread;

        private sealed class PostingWriteItem
        {
            public bool IsError;
            public string Line;
            public System.Threading.ManualResetEventSlim FlushSignal;
        }

        static PostingLogger()
        {
            _writerThread = new System.Threading.Thread(ProcessWriteQueue)
            {
                IsBackground = true,
                Name = "TenX-PostingLogger"
            };
            _writerThread.Start();
            AppDomain.CurrentDomain.ProcessExit += (_, __) => Flush(2000);
        }

        private static void ProcessWriteQueue()
        {
            var mainLines = new List<string>(64);
            var errLines = new List<string>(32);
            foreach (var first in _writeQueue.GetConsumingEnumerable())
            {
                try
                {
                    if (first.FlushSignal != null)
                    {
                        first.FlushSignal.Set();
                        continue;
                    }
                    mainLines.Clear();
                    errLines.Clear();
                    if (!first.IsError) mainLines.Add(first.Line); else errLines.Add(first.Line);
                    System.Threading.ManualResetEventSlim flushSig = null;
                    while ((mainLines.Count + errLines.Count) < 64 && _writeQueue.TryTake(out var next))
                    {
                        if (next.FlushSignal != null)
                        {
                            flushSig = next.FlushSignal;
                            break;
                        }
                        if (!next.IsError) mainLines.Add(next.Line); else errLines.Add(next.Line);
                    }
                    lock (LogLock)
                    {
                        string dir = GetPostingDir();
                        if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                        if (mainLines.Count > 0)
                        {
                            SweepRetentionIfNeeded(dir);
                            File.AppendAllLines(GetMainLogPath(), mainLines, Encoding.UTF8);
                        }
                        if (errLines.Count > 0)
                        {
                            File.AppendAllLines(GetErrorLogPath(), errLines, Encoding.UTF8);
                        }
                    }
                    if (flushSig != null) flushSig.Set();
                }
                catch { }
            }
        }

        public static int GetQueueDepth() => _writeQueue.Count;

        public static bool Flush(int timeoutMs = 3000)
        {
            bool drained = false;
            try
            {
                using (var sig = new System.Threading.ManualResetEventSlim(false))
                {
                    if (_writeQueue.TryAdd(new PostingWriteItem { FlushSignal = sig }, Math.Min(500, timeoutMs)))
                    {
                        drained = sig.Wait(timeoutMs);
                    }
                }
                if (drained)
                {
                    // Ensure any concurrent synchronous fallback write under LogLock has also finished
                    lock (LogLock) { }
                }
            }
            catch { }
            return drained;
        }

        internal static void SetRootForTesting(string path)
        {
            Flush(1000);
            lock (LogLock)
            {
                _overrideRoot = path;
                _loggedPathOnce = 0;
                _seenErrorStacks.Clear();
            }
        }

        private static string GetPostingDir()
        {
            string root = !string.IsNullOrWhiteSpace(_overrideRoot) ? _overrideRoot : TenXLogger.GetEffectiveLogRoot();
            return Path.Combine(root, "Posting");
        }

        public static string GetMainLogPath(DateTime? now = null)
        {
            string dir = GetPostingDir();
            string stamp = (now ?? DateTime.Now).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            return ResolveRolled(dir, $"Posting_{stamp}");
        }

        public static string GetErrorLogPath(DateTime? now = null)
        {
            string dir = GetPostingDir();
            string stamp = (now ?? DateTime.Now).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            return ResolveRolled(dir, $"PostingErrors_{stamp}");
        }

        private static string ResolveRolled(string dir, string prefix)
        {
            string p0 = Path.Combine(dir, prefix + ".log");
            try
            {
                long maxBytes = 10L * 1024L * 1024L;
                if (!File.Exists(p0) || new FileInfo(p0).Length < maxBytes) return p0;
                for (int i = 1; i <= 99; i++)
                {
                    string pi = Path.Combine(dir, $"{prefix}_{i:000}.log");
                    if (!File.Exists(pi) || new FileInfo(pi).Length < maxBytes) return pi;
                }
            }
            catch { }
            return p0;
        }

        public static void LogPathOnceAtStartup()
        {
            if (System.Threading.Interlocked.Exchange(ref _loggedPathOnce, 1) != 0) return;
            string main = GetMainLogPath();
            string err = GetErrorLogPath();
            TenXLogger.Info("Posting", "-", "-", "-", "POSTING_LOG_PATH", $"POSTING_LOG_PATH main={main} errors={err}");
            LogEvent("-", "POSTING_LOG_PATH", "OK", 0, $"main={main} errors={err}");
        }

        public static void UpdateFlags(bool postingEnabled, bool paused)
        {
            lock (LogLock)
            {
                _strip.PostingEnabled = postingEnabled;
                _strip.Paused = paused;
            }
        }

        public static void LogEvent(string tenant, string stage, string status, long ms, string detail)
        {
            try
            {
                string safeTenant = string.IsNullOrWhiteSpace(tenant) ? "-" : tenant.Trim();
                string safeStage = string.IsNullOrWhiteSpace(stage) ? "-" : stage.Trim();
                string safeStatus = string.IsNullOrWhiteSpace(status) ? "OK" : status.Trim().ToUpperInvariant();
                string safeDetail = TenXLogger.Redact(detail ?? string.Empty).Replace("\r", " ").Replace("\n", " ");
                string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] POSTING_EVENT tenant={safeTenant} stage={safeStage} status={safeStatus} ms={ms} detail={safeDetail}";

                lock (LogLock)
                {
                    UpdateStripFromEvent(safeStage, safeStatus, safeDetail);
                }
                if (!_writeQueue.TryAdd(new PostingWriteItem { IsError = false, Line = line }))
                {
                    lock (LogLock)
                    {
                        string dir = GetPostingDir();
                        if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                        File.AppendAllText(GetMainLogPath(), line + Environment.NewLine, Encoding.UTF8);
                    }
                }
            }
            catch
            {
                // Never throw if logging fails
            }
        }

        public static void LogError(
            string tenant,
            string stage,
            string docId,
            string errorType,
            string errorCode,
            string message,
            Exception ex = null)
        {
            try
            {
                string safeTenant = string.IsNullOrWhiteSpace(tenant) ? "-" : tenant.Trim();
                string safeStage = string.IsNullOrWhiteSpace(stage) ? "-" : stage.Trim();
                string safeDoc = string.IsNullOrWhiteSpace(docId) ? "-" : docId.Trim();
                string safeType = string.IsNullOrWhiteSpace(errorType) ? "UNEXPECTED" : errorType.Trim().ToUpperInvariant();
                string safeCode = string.IsNullOrWhiteSpace(errorCode) ? "0" : errorCode.Trim();
                string shortMsg = TenXLogger.Redact(message ?? ex?.Message ?? string.Empty).Replace("\r", " ").Replace("\n", " ");
                if (shortMsg.Length > 300) shortMsg = shortMsg.Substring(0, 300);

                string exType = ex != null ? ex.GetType().Name : "None";
                string stackKey = $"{safeType}|{safeCode}|{exType}|{safeStage}";
                string trimmedStack = string.Empty;
                lock (LogLock)
                {
                    if (ex != null && !string.IsNullOrWhiteSpace(ex.StackTrace) && !_seenErrorStacks.Contains(stackKey))
                    {
                        _seenErrorStacks.Add(stackKey);
                        var frames = ex.StackTrace
                            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                            .Select(f => f.Trim())
                            .Take(5);
                        trimmedStack = string.Join(" <- ", frames);
                    }
                }

                LogEvent(safeTenant, safeStage, "FAIL", 0, $"doc={safeDoc} type={safeType} code={safeCode} {shortMsg}");

                string exSuffix = (ex == null && shortMsg.IndexOf("exType=", StringComparison.OrdinalIgnoreCase) >= 0)
                    ? string.Empty
                    : $" exType={exType}";
                string errLine = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] tenant={safeTenant} stage={safeStage} doc={safeDoc} type={safeType} code={safeCode} msg={shortMsg}{exSuffix}" +
                    (string.IsNullOrEmpty(trimmedStack) ? string.Empty : $" stack={trimmedStack}");

                lock (LogLock)
                {
                    _strip.LastError = $"{safeStage} ({safeType}/{safeCode}): {shortMsg}";
                }
                // Synchronous fallback only if async queue is full so error records are never dropped
                if (!_writeQueue.TryAdd(new PostingWriteItem { IsError = true, Line = errLine }, 250))
                {
                    lock (LogLock)
                    {
                        string dir = GetPostingDir();
                        if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                        File.AppendAllText(GetErrorLogPath(), errLine + Environment.NewLine, Encoding.UTF8);
                    }
                }
            }
            catch
            {
                // Never throw if logging fails
            }
        }

        private static void UpdateStripFromEvent(string stage, string status, string detail)
        {
            if (string.Equals(stage, "HANGFIRE_CONNECTED", StringComparison.OrdinalIgnoreCase))
                _strip.HangfireConnected = status;
            else if (string.Equals(stage, "SQL_STORE", StringComparison.OrdinalIgnoreCase))
                _strip.SqlStoreConnected = status;
            else if (string.Equals(stage, "HANA_CONNECT", StringComparison.OrdinalIgnoreCase))
                _strip.HanaConnected = status;
            else if (string.Equals(stage, "SL_LOGIN", StringComparison.OrdinalIgnoreCase))
                _strip.ServiceLayerConnected = status;
            else if (string.Equals(stage, "RUN_END", StringComparison.OrdinalIgnoreCase) || string.Equals(stage, "RUN_SKIP", StringComparison.OrdinalIgnoreCase))
            {
                _strip.LastRunUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                _strip.LastRunResult = $"{stage}: {status} ({detail})";
            }
        }

        private static void SweepRetentionIfNeeded(string dir)
        {
            DateTime today = DateTime.UtcNow.Date;
            if (_lastRetentionDate == today) return;
            _lastRetentionDate = today;
            try
            {
                DateTime cutoff = DateTime.UtcNow.AddDays(-TenXLogger.GetRetentionDays());
                foreach (var f in Directory.GetFiles(dir, "*.log", SearchOption.TopDirectoryOnly))
                {
                    try { if (File.GetLastWriteTimeUtc(f) < cutoff) File.Delete(f); } catch { }
                }
            }
            catch { }
        }

        public static PostingLogQueryResult ReadTail(int lines = 200, string level = "all", string tenant = null)
        {
            int take = Math.Max(1, Math.Min(1000, lines));
            bool errorsOnly = string.Equals(level, "error", StringComparison.OrdinalIgnoreCase);
            string mainPath = GetMainLogPath();
            string errPath = GetErrorLogPath();
            string target = errorsOnly ? errPath : mainPath;

            var outLines = new List<string>();
            try
            {
                if (File.Exists(target))
                {
                    var all = new List<string>();
                    using (var fs = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (var sr = new StreamReader(fs, Encoding.UTF8))
                    {
                        string ln;
                        while ((ln = sr.ReadLine()) != null)
                        {
                            if (!string.IsNullOrWhiteSpace(tenant) &&
                                ln.IndexOf($"tenant={tenant.Trim()}", StringComparison.OrdinalIgnoreCase) < 0)
                            {
                                continue;
                            }
                            all.Add(TenXLogger.Redact(ln));
                        }
                    }
                    int start = Math.Max(0, all.Count - take);
                    outLines = all.Skip(start).ToList();
                }
            }
            catch { }

            PostingStatusStrip stripCopy;
            lock (LogLock)
            {
                stripCopy = new PostingStatusStrip
                {
                    HangfireConnected = _strip.HangfireConnected,
                    SqlStoreConnected = _strip.SqlStoreConnected,
                    HanaConnected = _strip.HanaConnected,
                    ServiceLayerConnected = _strip.ServiceLayerConnected,
                    PostingEnabled = _strip.PostingEnabled,
                    Paused = _strip.Paused,
                    LastRunUtc = _strip.LastRunUtc,
                    LastRunResult = _strip.LastRunResult,
                    LastError = TenXLogger.Redact(_strip.LastError ?? string.Empty)
                };
            }

            return new PostingLogQueryResult
            {
                MainLogPath = mainPath,
                ErrorLogPath = errPath,
                StatusStrip = stripCopy,
                Lines = outLines
            };
        }
    }
}
