using System;
using System.Collections.Generic;
using System.Configuration;
using System.Data.SqlClient;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;
using Hangfire;
using Hangfire.SqlServer;
using Newtonsoft.Json;

namespace HangfireTemplate.Services
{
    public sealed class SqlStepResult
    {
        public int Step { get; set; }
        public string Name { get; set; }
        public string Status { get; set; } // PASS | FAIL | SKIPPED
        public long ElapsedMs { get; set; }
        public string Details { get; set; }
    }

    public sealed class SqlDatabaseTestReport
    {
        public string Source { get; set; }
        public string Server { get; set; }
        public string Database { get; set; }
        public string User { get; set; }
        public string Verdict { get; set; }
        public string NextAction { get; set; }
        public List<SqlStepResult> Steps { get; set; } = new List<SqlStepResult>();
    }

    public sealed class HostReachabilityCheck
    {
        public string Host { get; set; }
        public string DnsStatus { get; set; }
        public string ResolvedIps { get; set; }
        public long DnsMs { get; set; }
        public string TcpStatus { get; set; }
        public long TcpMs { get; set; }
        public string TcpDetails { get; set; }
    }

    public sealed class FullSqlDiagnosticsReport
    {
        public DateTime GeneratedUtc { get; set; }
        public string RepoServer { get; set; }
        public string RepoDatabase { get; set; }
        public string DeployedWebConfigPath { get; set; }
        public string DeployedServer { get; set; }
        public string DeployedDatabase { get; set; }
        public bool DeployedDiffersFromRepo { get; set; }
        public List<SqlDatabaseTestReport> Databases { get; set; } = new List<SqlDatabaseTestReport>();
        public List<HostReachabilityCheck> HostComparisons { get; set; } = new List<HostReachabilityCheck>();
    }

    public static class SqlDiagnosticsService
    {
        private static readonly string[] CoreHangfireTables = new[]
        {
            "Job", "JobParameter", "State", "Server", "Set", "Hash", "List", "Counter", "AggregatedCounter", "JobQueue", "Schema"
        };

        private static int _unsafeSqlLogged = 0;

        /// <summary>
        /// Validates that the SQL Server connection string is non-empty and does not target a blank/local server
        /// (".", "(local)", "localhost"). Returns the exact connection string as written in config without modifying
        /// DataSource (no tcp: or ,1433) or ConnectTimeout.
        /// </summary>
        public static bool ValidateSqlConnectionStringSafety(string rawConnectionString, out string errorMessage)
        {
            errorMessage = null;
            if (string.IsNullOrWhiteSpace(rawConnectionString))
            {
                errorMessage = "SQL connection string (DBEntities) is missing or empty.";
                return false;
            }
            try
            {
                var sb = new SqlConnectionStringBuilder(rawConnectionString);
                string ds = (sb.DataSource ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(ds) ||
                    ds == "." ||
                    string.Equals(ds, "(local)", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(ds, "localhost", StringComparison.OrdinalIgnoreCase))
                {
                    errorMessage = $"Refusing unsafe or local SQL Server DataSource '{ds}'. Configure an explicit server in Web.config DBEntities.";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                errorMessage = $"Invalid SQL connection string: {TenXLogger.Redact(ex.Message)}";
                return false;
            }
        }

        public static string NormalizeSqlConnectionString(string rawConnectionString)
        {
            if (!ValidateSqlConnectionStringSafety(rawConnectionString, out string err))
            {
                if (System.Threading.Interlocked.Exchange(ref _unsafeSqlLogged, 1) == 0)
                {
                    TenXLogger.Error("Hangfire", "-", "-", "-", "SQL_CONFIG_UNSAFE", err);
                }
                return string.Empty;
            }
            return rawConnectionString;
        }

        private static int _suiteInFlight = 0;
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _failedTcpHosts =
            new System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        public static FullSqlDiagnosticsReport RunAllDatabasesSuiteAndLog(bool attemptAutoSchemaRepair = true)
        {
            var report = new FullSqlDiagnosticsReport { GeneratedUtc = DateTime.UtcNow };
            if (System.Threading.Interlocked.CompareExchange(ref _suiteInFlight, 1, 0) != 0)
            {
                return report;
            }
            try
            {
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var targets = new List<(string Source, string ConnStr)>();

            // 1. Repo / Effective Web.config DBEntities
            string repoCs = ConfigurationManager.ConnectionStrings["DBEntities"]?.ConnectionString ?? string.Empty;
            ExtractServerAndDb(repoCs, out string repoSrv, out string repoDb);
            report.RepoServer = repoSrv;
            report.RepoDatabase = repoDb;
            AddTargetIfUnique(targets, seenKeys, "Web.config DBEntities", repoCs);

            // 2. Deployed IIS Web.config (read-only)
            string deployedPath = FindDeployedWebConfigPath();
            report.DeployedWebConfigPath = deployedPath ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(deployedPath) && File.Exists(deployedPath))
            {
                try
                {
                    var xdoc = XDocument.Load(deployedPath);
                    string depCs = xdoc.Descendants("connectionStrings")
                        .Descendants("add")
                        .Where(e => string.Equals((string)e.Attribute("name"), "DBEntities", StringComparison.OrdinalIgnoreCase))
                        .Select(e => (string)e.Attribute("connectionString"))
                        .FirstOrDefault() ?? string.Empty;
                    ExtractServerAndDb(depCs, out string depSrv, out string depDb);
                    report.DeployedServer = depSrv;
                    report.DeployedDatabase = depDb;
                    if (!string.Equals(repoSrv, depSrv, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(repoDb, depDb, StringComparison.OrdinalIgnoreCase))
                    {
                        report.DeployedDiffersFromRepo = true;
                        TenXLogger.Warn("Hangfire", "-", "-", "-", "SQLTEST",
                            $"SQLTEST WARNING: Deployed Web.config ({deployedPath}) DBEntities differs from repo Web.config! Repo=[Server={repoSrv}, Database={repoDb}] vs Deployed=[Server={depSrv}, Database={depDb}]");
                    }
                    AddTargetIfUnique(targets, seenKeys, $"Deployed Web.config ({deployedPath})", depCs);
                }
                catch (Exception exDep)
                {
                    TenXLogger.Warn("Hangfire", "-", "-", "-", "SQLTEST",
                        $"Could not inspect deployed Web.config '{deployedPath}': {exDep.Message}");
                }
            }

            // 3. App_Data/central_config.json
            try
            {
                foreach (var env in new[] { "TEST", "LIVE" })
                {
                    try
                    {
                        string centralCs = CentralConfigProvider.BuildSqlConnectionString(env);
                        AddTargetIfUnique(targets, seenKeys, $"central_config.json ({env})", centralCs);
                    }
                    catch { }
                }
            }
            catch { }

            // 4. Compare db64574 and db89393 hosts (Steps 2 & 3)
            foreach (var cmpHost in new[] { "db64574.public.databaseasp.net", "db89393.public.databaseasp.net" })
            {
                report.HostComparisons.Add(ProbeHostReachability(cmpHost, 1433));
            }

            // 5. Run 10-step test for each distinct SQL connection string
            foreach (var tgt in targets)
            {
                var dbRep = RunTenStepSqlTest(tgt.Source, tgt.ConnStr);
                report.Databases.Add(dbRep);
                LogDatabaseReportBlock(dbRep);

                // If login & permissions OK and schema missing on effective DBEntities, run schema init once
                if (attemptAutoSchemaRepair &&
                    tgt.Source.StartsWith("Web.config", StringComparison.OrdinalIgnoreCase) &&
                    dbRep.Verdict == "SCHEMA_MISSING")
                {
                    try
                    {
                        string exactCs = NormalizeSqlConnectionString(tgt.ConnStr);
                        if (!string.IsNullOrWhiteSpace(exactCs))
                        {
                            GlobalConfiguration.Configuration.UseSqlServerStorage(exactCs, new SqlServerStorageOptions
                            {
                                PrepareSchemaIfNecessary = true,
                                SchemaName = "Hangfire",
                                QueuePollInterval = TimeSpan.FromSeconds(15),
                                CommandBatchMaxTimeout = TimeSpan.FromMinutes(5),
                                SlidingInvisibilityTimeout = TimeSpan.FromMinutes(5)
                            });
                            SyncControlService.EnsureSchema(exactCs);
                            SyncControlService.VerifyHangfireSchema(exactCs);
                        }
                    }
                    catch (Exception exRep)
                    {
                        TenXLogger.Error("Hangfire", "-", "-", "-", "SQLTEST",
                            $"Auto schema repair failed: {TenXLogger.Redact(exRep.Message)}", exRep);
                    }
                }
            }

            WriteLatestReportFile(report);
            return report;
            }
            finally
            {
                System.Threading.Interlocked.Exchange(ref _suiteInFlight, 0);
            }
        }

        public static SqlDatabaseTestReport RunTenStepSqlTest(string sourceLabel, string rawConnectionString)
        {
            var rep = new SqlDatabaseTestReport { Source = sourceLabel };
            string exactCs = rawConnectionString ?? string.Empty;

            // Step 1: Config (exact string as written, with safety check against blank/local server)
            string host = string.Empty;
            int port = 1433;
            bool step1Ok = false;
            var sw1 = Stopwatch.StartNew();
            try
            {
                if (!ValidateSqlConnectionStringSafety(exactCs, out string safetyErr))
                {
                    TenXLogger.Error("Hangfire", "-", "-", "-", "SQL_CONFIG_UNSAFE", safetyErr);
                    rep.Steps.Add(new SqlStepResult { Step = 1, Name = "Config", Status = "FAIL", ElapsedMs = sw1.ElapsedMilliseconds, Details = safetyErr });
                }
                else
                {
                    var sb = new SqlConnectionStringBuilder(exactCs);
                    rep.Server = sb.DataSource ?? string.Empty;
                    rep.Database = sb.InitialCatalog ?? string.Empty;
                    rep.User = sb.IntegratedSecurity ? "IntegratedSecurity" : (sb.UserID ?? string.Empty);

                    ParseSqlHostPort(rep.Server, out host, out port);
                    step1Ok = !string.IsNullOrWhiteSpace(host) && !string.IsNullOrWhiteSpace(rep.Database);
                    rep.Steps.Add(new SqlStepResult
                    {
                        Step = 1,
                        Name = "Config",
                        Status = step1Ok ? "PASS" : "FAIL",
                        ElapsedMs = sw1.ElapsedMilliseconds,
                        Details = $"Source={sourceLabel}, Server={rep.Server}, Database={rep.Database}, User={rep.User}, Encrypt={sb.Encrypt}, TrustServerCertificate={sb.TrustServerCertificate}, ConnectTimeout={sb.ConnectTimeout}"
                    });
                }
            }
            catch (Exception ex)
            {
                rep.Steps.Add(new SqlStepResult { Step = 1, Name = "Config", Status = "FAIL", ElapsedMs = sw1.ElapsedMilliseconds, Details = TenXLogger.Redact(ex.Message) });
            }

            // Step 2: DNS
            bool step2Ok = false;
            var sw2 = Stopwatch.StartNew();
            if (!step1Ok)
            {
                rep.Steps.Add(new SqlStepResult { Step = 2, Name = "DNS", Status = "SKIPPED", ElapsedMs = 0, Details = "Skipped because Step 1 failed." });
            }
            else
            {
                var dnsProbe = ProbeHostReachability(host, port);
                step2Ok = dnsProbe.DnsStatus == "PASS";
                rep.Steps.Add(new SqlStepResult { Step = 2, Name = "DNS", Status = dnsProbe.DnsStatus, ElapsedMs = dnsProbe.DnsMs, Details = dnsProbe.ResolvedIps });

                // Step 3: TCP
                bool step3Ok = false;
                if (!step2Ok)
                {
                    rep.Steps.Add(new SqlStepResult { Step = 3, Name = "TCP", Status = "SKIPPED", ElapsedMs = 0, Details = "Skipped because Step 2 (DNS) failed." });
                }
                else
                {
                    step3Ok = dnsProbe.TcpStatus == "PASS";
                    if (!step3Ok && !string.IsNullOrWhiteSpace(host))
                        _failedTcpHosts[host] = DateTime.UtcNow.AddSeconds(60);
                    else if (step3Ok && !string.IsNullOrWhiteSpace(host))
                        _failedTcpHosts.TryRemove(host, out _);
                    rep.Steps.Add(new SqlStepResult { Step = 3, Name = "TCP", Status = dnsProbe.TcpStatus, ElapsedMs = dnsProbe.TcpMs, Details = dnsProbe.TcpDetails });
                }

                // Step 4: TLS and Login
                bool step4Ok = false;
                int loginErrNum = 0;
                SqlConnection conn = null;
                var sw4 = Stopwatch.StartNew();
                if (!step3Ok || (!string.IsNullOrWhiteSpace(host) && _failedTcpHosts.TryGetValue(host, out var skipUntil) && DateTime.UtcNow < skipUntil))
                {
                    rep.Steps.Add(new SqlStepResult { Step = 4, Name = "TLS and Login", Status = "SKIPPED", ElapsedMs = 0, Details = "Skipped because Step 3 (TCP) failed." });
                    step3Ok = false;
                }
                else
                {
                    try
                    {
                        conn = new SqlConnection(exactCs);
                        conn.Open();
                        sw4.Stop();
                        step4Ok = true;
                        rep.Steps.Add(new SqlStepResult { Step = 4, Name = "TLS and Login", Status = "PASS", ElapsedMs = sw4.ElapsedMilliseconds, Details = $"Opened SQL connection to {rep.Server} / {rep.Database}." });
                    }
                    catch (SqlException sqlEx)
                    {
                        sw4.Stop();
                        loginErrNum = sqlEx.Number;
                        rep.Steps.Add(new SqlStepResult { Step = 4, Name = "TLS and Login", Status = "FAIL", ElapsedMs = sw4.ElapsedMilliseconds, Details = $"SQL error {sqlEx.Number}: {TenXLogger.Redact(sqlEx.Message)}" });
                    }
                    catch (Exception ex)
                    {
                        sw4.Stop();
                        rep.Steps.Add(new SqlStepResult { Step = 4, Name = "TLS and Login", Status = "FAIL", ElapsedMs = sw4.ElapsedMilliseconds, Details = TenXLogger.Redact(ex.Message) });
                    }
                }

                try
                {
                    // Step 5: Server Info
                    if (!step4Ok)
                    {
                        rep.Steps.Add(new SqlStepResult { Step = 5, Name = "Server Info", Status = "SKIPPED", ElapsedMs = 0, Details = "Skipped because Step 4 (Login) failed." });
                        rep.Steps.Add(new SqlStepResult { Step = 6, Name = "Permissions", Status = "SKIPPED", ElapsedMs = 0, Details = "Skipped because Step 4 (Login) failed." });
                        rep.Steps.Add(new SqlStepResult { Step = 7, Name = "Schema and Tables", Status = "SKIPPED", ElapsedMs = 0, Details = "Skipped because Step 4 (Login) failed." });
                        rep.Steps.Add(new SqlStepResult { Step = 8, Name = "Data Health", Status = "SKIPPED", ElapsedMs = 0, Details = "Skipped because Step 4 (Login) failed." });
                        rep.Steps.Add(new SqlStepResult { Step = 9, Name = "Write Test", Status = "SKIPPED", ElapsedMs = 0, Details = "Skipped because Step 4 (Login) failed." });
                    }
                    else
                    {
                        // Step 5
                        var sw5 = Stopwatch.StartNew();
                        try
                        {
                            using (var cmd = new SqlCommand("SELECT @@VERSION, DB_NAME(), SUSER_SNAME(), SYSDATETIME()", conn))
                            using (var rdr = cmd.ExecuteReader())
                            {
                                rdr.Read();
                                string ver = Convert.ToString(rdr[0]).Split('\r', '\n')[0].Trim();
                                rep.Steps.Add(new SqlStepResult { Step = 5, Name = "Server Info", Status = "PASS", ElapsedMs = sw5.ElapsedMilliseconds, Details = $"DB={rdr[1]}, Login={rdr[2]}, SysTime={rdr[3]:O}, Version={ver}" });
                            }
                        }
                        catch (Exception ex5)
                        {
                            rep.Steps.Add(new SqlStepResult { Step = 5, Name = "Server Info", Status = "FAIL", ElapsedMs = sw5.ElapsedMilliseconds, Details = TenXLogger.Redact(ex5.Message) });
                        }

                        // Step 6: Permissions
                        bool permOk = false;
                        var sw6 = Stopwatch.StartNew();
                        try
                        {
                            using (var cmd = new SqlCommand(
                                "SELECT ISNULL(IS_MEMBER('db_owner'), 0), " +
                                "ISNULL(HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'CREATE TABLE'), 0), " +
                                "ISNULL(HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'ALTER'), 0), " +
                                "ISNULL(HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'CREATE SCHEMA'), 0)", conn))
                            using (var rdr = cmd.ExecuteReader())
                            {
                                rdr.Read();
                                bool isOwner = Convert.ToInt32(rdr[0]) == 1;
                                bool canCreateTbl = Convert.ToInt32(rdr[1]) == 1;
                                bool canAlter = Convert.ToInt32(rdr[2]) == 1;
                                bool canCreateSch = Convert.ToInt32(rdr[3]) == 1;
                                permOk = isOwner || (canCreateTbl && (canAlter || canCreateSch));
                                rep.Steps.Add(new SqlStepResult
                                {
                                    Step = 6,
                                    Name = "Permissions",
                                    Status = permOk ? "PASS" : "FAIL",
                                    ElapsedMs = sw6.ElapsedMilliseconds,
                                    Details = $"db_owner={isOwner}, CREATE_TABLE={canCreateTbl}, ALTER={canAlter}, CREATE_SCHEMA={canCreateSch}"
                                });
                            }
                        }
                        catch (Exception ex6)
                        {
                            rep.Steps.Add(new SqlStepResult { Step = 6, Name = "Permissions", Status = "FAIL", ElapsedMs = sw6.ElapsedMilliseconds, Details = TenXLogger.Redact(ex6.Message) });
                        }

                        // Step 7: Schema and Tables
                        bool schemaOk = false;
                        var sw7 = Stopwatch.StartNew();
                        var foundTables = new List<string>();
                        try
                        {
                            bool schemaExists = false;
                            using (var cmdS = new SqlCommand("SELECT CASE WHEN SCHEMA_ID(N'Hangfire') IS NOT NULL THEN 1 ELSE 0 END", conn))
                                schemaExists = Convert.ToInt32(cmdS.ExecuteScalar()) == 1;

                            var tblCounts = new List<string>();
                            if (schemaExists)
                            {
                                using (var cmdT = new SqlCommand(
                                    "SELECT t.name, SUM(p.rows) AS RowCnt FROM sys.tables t " +
                                    "INNER JOIN sys.schemas s ON s.schema_id = t.schema_id " +
                                    "INNER JOIN sys.partitions p ON p.object_id = t.object_id AND p.index_id IN (0, 1) " +
                                    "WHERE s.name = N'Hangfire' GROUP BY t.name ORDER BY t.name", conn))
                                using (var rdrT = cmdT.ExecuteReader())
                                {
                                    while (rdrT.Read())
                                    {
                                        string tName = Convert.ToString(rdrT[0]);
                                        long rCnt = Convert.ToInt64(rdrT[1]);
                                        foundTables.Add(tName);
                                        tblCounts.Add($"{tName}={rCnt}");
                                    }
                                }
                            }
                            var set = new HashSet<string>(foundTables, StringComparer.OrdinalIgnoreCase);
                            var missing = CoreHangfireTables.Concat(new[] { "TNX_SyncControl", "TNX_TenantControl" }).Where(x => !set.Contains(x)).ToList();
                            schemaOk = schemaExists && missing.Count == 0;
                            rep.Steps.Add(new SqlStepResult
                            {
                                Step = 7,
                                Name = "Schema and Tables",
                                Status = schemaOk ? "PASS" : "FAIL",
                                ElapsedMs = sw7.ElapsedMilliseconds,
                                Details = $"SchemaExists={schemaExists}, Found=[{string.Join(", ", tblCounts)}], Missing=[{string.Join(", ", missing)}]"
                            });
                        }
                        catch (Exception ex7)
                        {
                            rep.Steps.Add(new SqlStepResult { Step = 7, Name = "Schema and Tables", Status = "FAIL", ElapsedMs = sw7.ElapsedMilliseconds, Details = TenXLogger.Redact(ex7.Message) });
                        }

                        // Step 8: Data Health
                        bool dataOk = true;
                        var sw8 = Stopwatch.StartNew();
                        if (!schemaOk && foundTables.Count == 0)
                        {
                            rep.Steps.Add(new SqlStepResult { Step = 8, Name = "Data Health", Status = "SKIPPED", ElapsedMs = 0, Details = "Skipped because [Hangfire] tables do not exist yet." });
                        }
                        else
                        {
                            try
                            {
                                var parts = new List<string>();
                                var fSet = new HashSet<string>(foundTables, StringComparer.OrdinalIgnoreCase);
                                if (fSet.Contains("Job"))
                                {
                                    using (var cmdJ = new SqlCommand("SELECT ISNULL(StateName, 'NULL'), COUNT(*) FROM [Hangfire].[Job] GROUP BY StateName", conn))
                                    using (var rJ = cmdJ.ExecuteReader())
                                    {
                                        var jStates = new List<string>();
                                        while (rJ.Read()) jStates.Add($"{rJ[0]}={rJ[1]}");
                                        parts.Add("Jobs=[" + string.Join(", ", jStates) + "]");
                                    }
                                }
                                if (fSet.Contains("Server"))
                                {
                                    using (var cmdSrv = new SqlCommand("SELECT Id, LastHeartbeat FROM [Hangfire].[Server]", conn))
                                    using (var rSrv = cmdSrv.ExecuteReader())
                                    {
                                        var srvs = new List<string>();
                                        while (rSrv.Read()) srvs.Add($"{rSrv[0]}@{rSrv[1]:O}");
                                        parts.Add("Servers=[" + string.Join(", ", srvs) + "]");
                                    }
                                }
                                if (fSet.Contains("Set"))
                                {
                                    using (var cmdRec = new SqlCommand("SELECT COUNT(*) FROM [Hangfire].[Set] WHERE [Key] = N'recurring-jobs'", conn))
                                        parts.Add($"RecurringJobs={cmdRec.ExecuteScalar()}");
                                }
                                if (fSet.Contains("TNX_SyncControl"))
                                {
                                    using (var cmdSc = new SqlCommand("SELECT Id, IsPaused FROM [Hangfire].[TNX_SyncControl]", conn))
                                    using (var rSc = cmdSc.ExecuteReader())
                                    {
                                        var scs = new List<string>();
                                        while (rSc.Read()) scs.Add($"Id={rSc[0]}:Paused={rSc[1]}");
                                        parts.Add("SyncControl=[" + string.Join(", ", scs) + "]");
                                    }
                                }
                                if (fSet.Contains("TNX_TenantControl"))
                                {
                                    using (var cmdTc = new SqlCommand("SELECT TenantId, IsPaused FROM [Hangfire].[TNX_TenantControl]", conn))
                                    using (var rTc = cmdTc.ExecuteReader())
                                    {
                                        var tcs = new List<string>();
                                        while (rTc.Read()) tcs.Add($"{rTc[0]}:Paused={rTc[1]}");
                                        parts.Add("TenantControl=[" + string.Join(", ", tcs) + "]");
                                    }
                                }
                                parts.Add("@TNX_INVF=SAP HANA table (not in SQL Server)");
                                rep.Steps.Add(new SqlStepResult { Step = 8, Name = "Data Health", Status = dataOk ? "PASS" : "FAIL", ElapsedMs = sw8.ElapsedMilliseconds, Details = string.Join(" | ", parts) });
                            }
                            catch (Exception ex8)
                            {
                                rep.Steps.Add(new SqlStepResult { Step = 8, Name = "Data Health", Status = "FAIL", ElapsedMs = sw8.ElapsedMilliseconds, Details = TenXLogger.Redact(ex8.Message) });
                            }
                        }

                        // Step 9: Write Test (temp table in rolled-back transaction)
                        var sw9 = Stopwatch.StartNew();
                        try
                        {
                            using (var tx = conn.BeginTransaction())
                            using (var cmdW = new SqlCommand("CREATE TABLE #SqlDiagWriteTest (Id INT NOT NULL); INSERT INTO #SqlDiagWriteTest VALUES (1); DROP TABLE #SqlDiagWriteTest;", conn, tx))
                            {
                                cmdW.ExecuteNonQuery();
                                tx.Rollback();
                            }
                            rep.Steps.Add(new SqlStepResult { Step = 9, Name = "Write Test", Status = "PASS", ElapsedMs = sw9.ElapsedMilliseconds, Details = "Temp table create/insert/drop inside rolled-back transaction succeeded." });
                        }
                        catch (Exception ex9)
                        {
                            rep.Steps.Add(new SqlStepResult { Step = 9, Name = "Write Test", Status = "FAIL", ElapsedMs = sw9.ElapsedMilliseconds, Details = TenXLogger.Redact(ex9.Message) });
                        }
                    }
                }
                finally
                {
                    conn?.Dispose();
                }
            }

            // Step 10: Verdict
            ComputeVerdict(rep);
            rep.Steps.Add(new SqlStepResult { Step = 10, Name = "Verdict", Status = rep.Verdict == "OK" ? "PASS" : "FAIL", ElapsedMs = 0, Details = $"{rep.Verdict}: {rep.NextAction}" });
            return rep;
        }

        private static void ComputeVerdict(SqlDatabaseTestReport rep)
        {
            string StatusOf(int step) => rep.Steps.FirstOrDefault(s => s.Step == step)?.Status ?? "SKIPPED";
            if (StatusOf(2) == "FAIL")
            {
                rep.Verdict = "DNS_FAIL";
                rep.NextAction = $"Verify hostname '{rep.Server}' resolves in DNS.";
            }
            else if (StatusOf(3) == "FAIL")
            {
                rep.Verdict = "NETWORK_BLOCKED";
                rep.NextAction = $"Open outbound TCP port 1433 to '{rep.Server}' or check MonsterASP firewall/IP allowlist.";
            }
            else if (StatusOf(4) == "FAIL")
            {
                rep.Verdict = "LOGIN_FAILED";
                rep.NextAction = $"Check SQL username '{rep.User}', password, database '{rep.Database}', or MonsterASP account status.";
            }
            else if (StatusOf(6) == "FAIL")
            {
                rep.Verdict = "NO_PERMISSION";
                rep.NextAction = $"Grant CREATE TABLE / CREATE SCHEMA or db_owner to '{rep.User}' on '{rep.Database}', or run Sql\\Hangfire_Manual_Setup.sql.";
            }
            else if (StatusOf(7) == "FAIL")
            {
                rep.Verdict = "SCHEMA_MISSING";
                rep.NextAction = "Run Hangfire auto-schema initialization (UseSqlServerStorage + EnsureSchema) or Sql\\Hangfire_Manual_Setup.sql.";
            }
            else if (StatusOf(8) == "FAIL" || StatusOf(9) == "FAIL")
            {
                rep.Verdict = "DATA_PROBLEM";
                rep.NextAction = "Inspect Step 8/9 details for data or write-permission errors.";
            }
            else
            {
                rep.Verdict = "OK";
                rep.NextAction = "SQL Server connection, permissions, Hangfire schema, and data health are all healthy.";
            }
        }

        public static HostReachabilityCheck ProbeHostReachability(string host, int port)
        {
            var res = new HostReachabilityCheck { Host = host };
            var swDns = Stopwatch.StartNew();
            try
            {
                if (IPAddress.TryParse(host, out _))
                {
                    res.DnsStatus = "PASS";
                    res.ResolvedIps = host;
                }
                else
                {
                    var dnsTask = Dns.GetHostAddressesAsync(host);
                    dnsTask.ContinueWith(t => { var _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                    if (dnsTask.Wait(3000) && dnsTask.Result != null && dnsTask.Result.Length > 0)
                    {
                        res.DnsStatus = "PASS";
                        res.ResolvedIps = string.Join(", ", dnsTask.Result.Select(a => a.ToString()));
                    }
                    else
                    {
                        res.DnsStatus = "FAIL";
                        res.ResolvedIps = "DNS timed out or returned no addresses";
                    }
                }
            }
            catch (Exception exDns)
            {
                res.DnsStatus = "FAIL";
                res.ResolvedIps = exDns.GetBaseException().Message;
            }
            swDns.Stop();
            res.DnsMs = swDns.ElapsedMilliseconds;

            if (res.DnsStatus != "PASS")
            {
                res.TcpStatus = "SKIPPED";
                res.TcpDetails = "Skipped because DNS failed.";
                return res;
            }

            var swTcp = Stopwatch.StartNew();
            try
            {
                using (var tcp = new TcpClient())
                {
                    var ar = tcp.BeginConnect(host, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(5000))
                    {
                        res.TcpStatus = "FAIL";
                        res.TcpDetails = $"TCP {host}:{port} timed out (5000 ms).";
                    }
                    else
                    {
                        tcp.EndConnect(ar);
                        res.TcpStatus = "PASS";
                        res.TcpDetails = $"TCP {host}:{port} connected.";
                    }
                }
            }
            catch (Exception exTcp)
            {
                res.TcpStatus = "FAIL";
                res.TcpDetails = exTcp.GetBaseException().Message;
            }
            swTcp.Stop();
            res.TcpMs = swTcp.ElapsedMilliseconds;
            return res;
        }

        private static void AddTargetIfUnique(List<(string Source, string ConnStr)> list, HashSet<string> seen, string source, string cs)
        {
            if (string.IsNullOrWhiteSpace(cs)) return;
            ExtractServerAndDb(cs, out string srv, out string db);
            string key = $"{srv}|{db}";
            if (seen.Add(key)) list.Add((source, cs));
        }

        private static void ExtractServerAndDb(string cs, out string server, out string database)
        {
            server = string.Empty;
            database = string.Empty;
            if (string.IsNullOrWhiteSpace(cs)) return;
            try
            {
                var sb = new SqlConnectionStringBuilder(cs);
                server = sb.DataSource ?? string.Empty;
                database = sb.InitialCatalog ?? string.Empty;
            }
            catch { }
        }

        private static void ParseSqlHostPort(string rawDataSource, out string host, out int port)
        {
            port = 1433;
            host = (rawDataSource ?? string.Empty).Trim();
            if (host.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase))
                host = host.Substring(4).Trim();
            int commaIdx = host.LastIndexOf(',');
            if (commaIdx > 0 && int.TryParse(host.Substring(commaIdx + 1).Trim(), out int p) && p > 0)
            {
                host = host.Substring(0, commaIdx).Trim();
                port = p;
            }
            int slashIdx = host.IndexOf('\\');
            if (slashIdx > 0) host = host.Substring(0, slashIdx).Trim();
        }

        private static string FindDeployedWebConfigPath()
        {
            string baseDirCfg = Path.Combine(AppDomain.CurrentDomain.BaseDirectory ?? string.Empty, "Web.config");
            if (File.Exists(baseDirCfg)) return baseDirCfg;
            string iisDefault = @"C:\MANOHAR\HANGFIRE\Web.config";
            return File.Exists(iisDefault) ? iisDefault : null;
        }

        private static void LogDatabaseReportBlock(SqlDatabaseTestReport db)
        {
            var sb = new StringBuilder();
            sb.Append($"SQLTEST Source={db.Source} | Server={db.Server} | Database={db.Database} | Verdict={db.Verdict} | ");
            sb.Append(string.Join(" ; ", db.Steps.Select(s => $"{s.Step}.{s.Name}={s.Status}({s.ElapsedMs}ms)")));
            TenXLogger.Info("Hangfire", "-", "-", db.Database ?? "-", "SQLTEST", sb.ToString());
        }

        private static void WriteLatestReportFile(FullSqlDiagnosticsReport report)
        {
            try
            {
                string logRoot = TenXLogger.GetEffectiveLogRoot();
                if (!Directory.Exists(logRoot)) Directory.CreateDirectory(logRoot);
                string path = Path.Combine(logRoot, "SqlTest_Latest.txt");
                var sb = new StringBuilder();
                sb.AppendLine($"=== SQL DIAGNOSTICS REPORT ({report.GeneratedUtc:O}) ===");
                sb.AppendLine($"Repo DBEntities: Server={report.RepoServer}, Database={report.RepoDatabase}");
                if (!string.IsNullOrWhiteSpace(report.DeployedWebConfigPath))
                    sb.AppendLine($"Deployed Web.config ({report.DeployedWebConfigPath}): Server={report.DeployedServer}, Database={report.DeployedDatabase}, Differs={report.DeployedDiffersFromRepo}");
                sb.AppendLine();
                foreach (var h in report.HostComparisons)
                    sb.AppendLine($"Host Compare: {h.Host} | DNS={h.DnsStatus} ({h.DnsMs}ms: {h.ResolvedIps}) | TCP={h.TcpStatus} ({h.TcpMs}ms: {h.TcpDetails})");
                sb.AppendLine();
                foreach (var db in report.Databases)
                {
                    sb.AppendLine($"--- {db.Source} (Server={db.Server}, DB={db.Database}, User={db.User}) => Verdict={db.Verdict} ---");
                    foreach (var s in db.Steps)
                        sb.AppendLine($"  [{s.Status}] Step {s.Step} ({s.Name}, {s.ElapsedMs}ms): {s.Details}");
                    sb.AppendLine();
                }
                File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }
    }
}
