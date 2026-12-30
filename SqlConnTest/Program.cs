using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Xml.Linq;

namespace SqlConnTest
{
    internal sealed class ConnSource
    {
        public string Source;
        public string RawConnStr;
        public bool HostOnly;
        public string Host;
        public string Database;
        public string User;
        public bool Skipped;
        public string SkipReason;
    }

    internal sealed class StepOut
    {
        public int Step;
        public string Name;
        public string Status; // PASS | FAIL | SKIPPED
        public long Ms;
        public string Details;
    }

    internal sealed class StabilityStats
    {
        public int Runs;
        public int DnsPass;
        public int TcpPass;
        public int LoginPass;
        public List<long> LoginMs = new List<long>();
        public List<long> TcpMs = new List<long>();
    }

    internal sealed class ConnReport
    {
        public ConnSource Target;
        public List<StepOut> Steps = new List<StepOut>();
        public StabilityStats Stability = new StabilityStats();
        public string Verdict = "SKIPPED";
        public string NextAction = "";
    }

    internal static class Program
    {
        private static readonly string MobhRoot = @"C:\MANOHAR\SAUDIA\HangfireTemplate -full\HangfireTemplate -MOBH\HangfireTemplate";
        private static readonly string RefWebConfig = @"C:\MANOHAR\HANGFIRE\Web.config";
        private static readonly string OutputPath = @"C:\10XLogs\SqlConnTest_Latest.txt";
        private static readonly string[] CoreHangfireTables =
        {
            "Job", "JobParameter", "State", "Server", "Set", "Hash", "List", "Counter", "AggregatedCounter", "JobQueue", "Schema"
        };

        private static int Main(string[] args)
        {
            var sbOut = new StringBuilder();
            void Log(string line = "")
            {
                Console.WriteLine(line);
                sbOut.AppendLine(line);
            }

            Log($"=== SQL CONNECTION & DATA HEALTH TEST ({DateTime.Now:yyyy-MM-dd HH:mm:ss}) ===");
            Log();

            var allCollected = new List<ConnSource>();
            var skippedEntries = new List<ConnSource>();

            // 1. MOBH repo Web.config
            string mobhWebCfg = Path.Combine(MobhRoot, "Web.config");
            CollectFromWebConfig("MOBH Repo Web.config", mobhWebCfg, allCollected, out string mobhSrv, out string mobhDb);

            // 2. Deployed IIS Web.config (inspect IIS appcmd/applicationHost if accessible; never edit)
            string iisPath = TryFindIisMobhWebConfig();
            string iisSrv = "", iisDb = "";
            if (!string.IsNullOrWhiteSpace(iisPath) && File.Exists(iisPath))
                CollectFromWebConfig($"Deployed IIS Web.config ({iisPath})", iisPath, allCollected, out iisSrv, out iisDb);

            // 3. Reference Web.config
            string refSrv = "", refDb = "";
            if (File.Exists(RefWebConfig))
                CollectFromWebConfig("Reference (C:\\MANOHAR\\HANGFIRE\\Web.config)", RefWebConfig, allCollected, out refSrv, out refDb);

            // 4. tenants.config
            string tenantsPath = Path.Combine(MobhRoot, "tenants.config");
            CollectFromTenantsConfig(tenantsPath, allCollected, skippedEntries);

            // 5. App_Data\central_config.json (host only -> DNS + TCP only)
            string centralJson = Path.Combine(MobhRoot, "App_Data", "central_config.json");
            CollectFromCentralJson(centralJson, allCollected);

            // 6. Environment variables DB89393_CONN and DB64574_CONN
            foreach (var envName in new[] { "DB89393_CONN", "DB64574_CONN" })
            {
                string val = Environment.GetEnvironmentVariable(envName);
                if (!string.IsNullOrWhiteSpace(val))
                {
                    ParseSqlMeta(val, out string s, out string d, out string u);
                    allCollected.Add(new ConnSource { Source = $"Env:{envName}", RawConnStr = val, Host = s, Database = d, User = u });
                }
                else
                {
                    skippedEntries.Add(new ConnSource { Source = $"Env:{envName}", Skipped = true, SkipReason = "Environment variable not set" });
                }
            }

            // 7. Explicit host comparisons (DNS + TCP only)
            allCollected.Add(new ConnSource { Source = "HostCheck:db64574", HostOnly = true, Host = "db64574.public.databaseasp.net", Database = "(host only)", User = "-" });
            allCollected.Add(new ConnSource { Source = "HostCheck:db89393", HostOnly = true, Host = "db89393.public.databaseasp.net", Database = "(host only)", User = "-" });

            // Dedupe by Server+Database+User (keep host-only separate from full strings)
            var deduped = new List<ConnSource>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in allCollected)
            {
                string key = $"{item.HostOnly}|{item.Host}|{item.Database}|{item.User}";
                if (seen.Add(key))
                    deduped.Add(item);
                else
                    skippedEntries.Add(new ConnSource { Source = item.Source, Host = item.Host, Database = item.Database, User = item.User, Skipped = true, SkipReason = "Duplicate of earlier Server+Database+User" });
            }

            // Run 10-step test + 5-run stability for each deduped target
            var reports = new List<ConnReport>();
            foreach (var tgt in deduped)
            {
                var rep = RunSingleTarget(tgt);
                RunStability(tgt, rep);
                reports.Add(rep);
            }

            // 4a) Summary Table
            Log("SUMMARY TABLE");
            Log(new string('-', 140));
            Log($"{"Source",-42} | {"Server",-31} | {"DB",-10} | {"User",-10} | {"DNS",-4} | {"TCP",-4} | {"Login",-7} | {"Perm",-7} | {"Schema",-7} | {"Data",-7} | {"Write",-7} | {"Verdict",-15}");
            Log(new string('-', 140));
            foreach (var r in reports)
            {
                string St(int n) => r.Steps.FirstOrDefault(x => x.Step == n)?.Status ?? "SKIPPED";
                Log($"{Trunc(r.Target.Source, 42),-42} | {Trunc(r.Target.Host, 31),-31} | {Trunc(r.Target.Database, 10),-10} | {Trunc(r.Target.User, 10),-10} | {St(2),-4} | {St(3),-4} | {St(4),-7} | {St(6),-7} | {St(7),-7} | {St(8),-7} | {St(9),-7} | {r.Verdict,-15}");
            }
            Log(new string('-', 140));
            Log();

            // 4b) Details + 5-run stability
            Log("DETAILS PER CONNECTION");
            foreach (var r in reports)
            {
                Log($"--- {r.Target.Source} (Server={r.Target.Host}, DB={r.Target.Database}, User={r.Target.User}) ---");
                foreach (var s in r.Steps)
                    Log($"  Step {s.Step,2} [{s.Status,-7}] {s.Name,-18} ({s.Ms}ms): {s.Details}");

                var st = r.Stability;
                string tcpStats = FormatStats(st.TcpMs);
                string loginStats = FormatStats(st.LoginMs);
                Log($"  Stability (5 runs, 10s apart): DNS={st.DnsPass}/{st.Runs}, TCP={st.TcpPass}/{st.Runs} [{tcpStats}], Login={st.LoginPass}/{st.Runs} [{loginStats}]");
                Log();
            }

            if (skippedEntries.Count > 0)
            {
                Log("SKIPPED / DEDUPED ENTRIES");
                foreach (var sk in skippedEntries)
                    Log($"  - {sk.Source}: {sk.SkipReason}");
                Log();
            }

            // 4c) Mismatches
            Log("CONFIG MISMATCHES (REPO vs DEPLOYED IIS vs REFERENCE)");
            Log($"  MOBH Repo Web.config : Server={mobhSrv}, Database={mobhDb}");
            Log($"  Deployed IIS Web.cfg : {(string.IsNullOrEmpty(iisPath) ? "Not discovered (IIS config requires admin elevation or matches C:\\MANOHAR\\HANGFIRE)" : $"Path={iisPath}, Server={iisSrv}, Database={iisDb}")}");
            Log($"  Reference Web.config : Server={refSrv}, Database={refDb}");
            bool refDiff = !string.Equals(mobhSrv, refSrv, StringComparison.OrdinalIgnoreCase) || !string.Equals(mobhDb, refDb, StringComparison.OrdinalIgnoreCase);
            Log($"  Repo vs Reference    : {(refDiff ? "MISMATCH" : "MATCH")}");
            Log();

            // 4d) Next actions
            Log("NEXT ACTIONS FOR FAILING / NON-OK CONNECTIONS");
            foreach (var r in reports.Where(x => x.Verdict != "OK" && x.Verdict != "HOST_OK"))
                Log($"  - {r.Target.Source} [{r.Verdict}]: {r.NextAction}");

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(OutputPath));
                File.WriteAllText(OutputPath, sbOut.ToString(), Encoding.UTF8);
                Console.WriteLine($"Report saved to {OutputPath}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed saving report: {ex.Message}");
            }
            return 0;
        }

        private static ConnReport RunSingleTarget(ConnSource tgt)
        {
            var rep = new ConnReport { Target = tgt };
            string hostOnlyName = ExtractHostName(tgt.Host, out int port);

            // Step 1: Config
            if (tgt.HostOnly)
            {
                rep.Steps.Add(new StepOut { Step = 1, Name = "Config", Status = "PASS", Ms = 0, Details = $"Host-only check: Source={tgt.Source}, Host={tgt.Host}" });
            }
            else
            {
                try
                {
                    var csb = new SqlConnectionStringBuilder(tgt.RawConnStr);
                    tgt.Host = csb.DataSource ?? string.Empty;
                    tgt.Database = csb.InitialCatalog ?? string.Empty;
                    tgt.User = csb.IntegratedSecurity ? "IntegratedSecurity" : (csb.UserID ?? string.Empty);
                    hostOnlyName = ExtractHostName(tgt.Host, out port);
                    rep.Steps.Add(new StepOut
                    {
                        Step = 1,
                        Name = "Config",
                        Status = "PASS",
                        Ms = 0,
                        Details = $"Source={tgt.Source}, Server={tgt.Host}, Database={tgt.Database}, User={tgt.User}, Encrypt={csb.Encrypt}, TrustServerCertificate={csb.TrustServerCertificate}, MultipleActiveResultSets={csb.MultipleActiveResultSets}"
                    });
                }
                catch (Exception ex)
                {
                    rep.Steps.Add(new StepOut { Step = 1, Name = "Config", Status = "FAIL", Ms = 0, Details = Redact(ex.Message) });
                }
            }

            // Step 2: DNS
            var dnsRes = ProbeDns(hostOnlyName);
            rep.Steps.Add(new StepOut { Step = 2, Name = "DNS", Status = dnsRes.Ok ? "PASS" : "FAIL", Ms = dnsRes.Ms, Details = dnsRes.Msg });

            // Step 3: TCP 1433 (diagnostic only)
            StepOut step3;
            if (!dnsRes.Ok)
            {
                step3 = new StepOut { Step = 3, Name = "TCP", Status = "SKIPPED", Ms = 0, Details = "Skipped because Step 2 (DNS) failed." };
            }
            else
            {
                var tcpRes = ProbeTcp(hostOnlyName, port);
                step3 = new StepOut { Step = 3, Name = "TCP", Status = tcpRes.Ok ? "PASS" : "FAIL", Ms = tcpRes.Ms, Details = tcpRes.Msg };
            }
            rep.Steps.Add(step3);

            if (tgt.HostOnly)
            {
                for (int i = 4; i <= 9; i++)
                    rep.Steps.Add(new StepOut { Step = i, Name = StepName(i), Status = "SKIPPED", Ms = 0, Details = "Host-only target (no SQL credentials)." });
                rep.Verdict = (dnsRes.Ok && step3.Status == "PASS") ? "HOST_OK" : (dnsRes.Ok ? "NETWORK_BLOCKED" : "DNS_FAIL");
                rep.NextAction = rep.Verdict == "HOST_OK" ? "Host DNS and TCP 1433 reachable." : $"Fix DNS/TCP 1433 reachability to {hostOnlyName}.";
                rep.Steps.Add(new StepOut { Step = 10, Name = "Verdict", Status = rep.Verdict == "HOST_OK" ? "PASS" : "FAIL", Ms = 0, Details = $"{rep.Verdict}: {rep.NextAction}" });
                return rep;
            }

            // Step 4: Login with exact string wrapped in 20s watchdog
            var loginRes = ProbeLoginWithWatchdog(tgt.RawConnStr, 20000);
            rep.Steps.Add(new StepOut { Step = 4, Name = "Login", Status = loginRes.Ok ? "PASS" : "FAIL", Ms = loginRes.Ms, Details = loginRes.Msg });

            if (!loginRes.Ok)
            {
                for (int i = 5; i <= 9; i++)
                    rep.Steps.Add(new StepOut { Step = i, Name = StepName(i), Status = "SKIPPED", Ms = 0, Details = "Skipped because Step 4 (Login) failed." });
            }
            else
            {
                using (var conn = new SqlConnection(tgt.RawConnStr))
                {
                    conn.Open();
                    // Step 5: Server Info
                    var sw5 = Stopwatch.StartNew();
                    try
                    {
                        using (var cmd = new SqlCommand("SELECT @@VERSION, DB_NAME(), SUSER_SNAME(), SYSDATETIME()", conn))
                        using (var r = cmd.ExecuteReader())
                        {
                            r.Read();
                            string ver = Convert.ToString(r[0]).Split('\r', '\n')[0].Trim();
                            rep.Steps.Add(new StepOut { Step = 5, Name = "Server Info", Status = "PASS", Ms = sw5.ElapsedMilliseconds, Details = $"DB={r[1]}, Login={r[2]}, SysTime={r[3]:O}, Version={ver}" });
                        }
                    }
                    catch (Exception ex5) { rep.Steps.Add(new StepOut { Step = 5, Name = "Server Info", Status = "FAIL", Ms = sw5.ElapsedMilliseconds, Details = Redact(ex5.Message) }); }

                    // Step 6: Permissions
                    var sw6 = Stopwatch.StartNew();
                    try
                    {
                        using (var cmd = new SqlCommand(
                            "SELECT ISNULL(IS_MEMBER('db_owner'), 0), ISNULL(HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','CREATE TABLE'),0), ISNULL(HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','ALTER'),0), ISNULL(HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','CREATE SCHEMA'),0)", conn))
                        using (var r = cmd.ExecuteReader())
                        {
                            r.Read();
                            bool owner = Convert.ToInt32(r[0]) == 1;
                            bool crTbl = Convert.ToInt32(r[1]) == 1;
                            bool alt = Convert.ToInt32(r[2]) == 1;
                            bool crSch = Convert.ToInt32(r[3]) == 1;
                            bool ok = owner || (crTbl && (alt || crSch));
                            rep.Steps.Add(new StepOut { Step = 6, Name = "Permissions", Status = ok ? "PASS" : "FAIL", Ms = sw6.ElapsedMilliseconds, Details = $"db_owner={owner}, CREATE_TABLE={crTbl}, ALTER={alt}, CREATE_SCHEMA={crSch}" });
                        }
                    }
                    catch (Exception ex6) { rep.Steps.Add(new StepOut { Step = 6, Name = "Permissions", Status = "FAIL", Ms = sw6.ElapsedMilliseconds, Details = Redact(ex6.Message) }); }

                    // Step 7: Schema & tables
                    var sw7 = Stopwatch.StartNew();
                    var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    try
                    {
                        bool schExists;
                        using (var c = new SqlCommand("SELECT CASE WHEN SCHEMA_ID(N'Hangfire') IS NOT NULL THEN 1 ELSE 0 END", conn))
                            schExists = Convert.ToInt32(c.ExecuteScalar()) == 1;
                        var rows = new List<string>();
                        if (schExists)
                        {
                            using (var c = new SqlCommand(
                                "SELECT t.name, SUM(p.rows) FROM sys.tables t JOIN sys.schemas s ON s.schema_id=t.schema_id JOIN sys.partitions p ON p.object_id=t.object_id AND p.index_id IN (0,1) WHERE s.name=N'Hangfire' GROUP BY t.name ORDER BY t.name", conn))
                            using (var r = c.ExecuteReader())
                            {
                                while (r.Read())
                                {
                                    string tn = Convert.ToString(r[0]);
                                    found.Add(tn);
                                    rows.Add($"{tn}={r[1]}");
                                }
                            }
                        }
                        var missing = CoreHangfireTables.Concat(new[] { "TNX_SyncControl", "TNX_TenantControl" }).Where(x => !found.Contains(x)).ToList();
                        rep.Steps.Add(new StepOut { Step = 7, Name = "Schema", Status = (schExists && missing.Count == 0) ? "PASS" : "FAIL", Ms = sw7.ElapsedMilliseconds, Details = $"SchemaExists={schExists}, Tables=[{string.Join(", ", rows)}], Missing=[{string.Join(", ", missing)}]" });
                    }
                    catch (Exception ex7) { rep.Steps.Add(new StepOut { Step = 7, Name = "Schema", Status = "FAIL", Ms = sw7.ElapsedMilliseconds, Details = Redact(ex7.Message) }); }

                    // Step 8: Data health
                    var sw8 = Stopwatch.StartNew();
                    try
                    {
                        var info = new List<string>();
                        if (found.Contains("Job"))
                        {
                            using (var c = new SqlCommand("SELECT ISNULL(StateName,'NULL'), COUNT(*) FROM [Hangfire].[Job] GROUP BY StateName", conn))
                            using (var r = c.ExecuteReader())
                            {
                                var js = new List<string>();
                                while (r.Read()) js.Add($"{r[0]}={r[1]}");
                                info.Add("Jobs=[" + string.Join(", ", js) + "]");
                            }
                            using (var c = new SqlCommand("SELECT TOP 5 LEFT(ISNULL(Reason,''), 80), COUNT(*) FROM [Hangfire].[State] WHERE Name=N'Failed' GROUP BY LEFT(ISNULL(Reason,''), 80) ORDER BY COUNT(*) DESC", conn))
                            using (var r = c.ExecuteReader())
                            {
                                var fe = new List<string>();
                                while (r.Read()) fe.Add($"{r[0]}({r[1]})");
                                if (fe.Count > 0) info.Add("TopFailed=[" + string.Join("; ", fe) + "]");
                            }
                        }
                        if (found.Contains("Server"))
                        {
                            using (var c = new SqlCommand("SELECT Id, LastHeartbeat FROM [Hangfire].[Server]", conn))
                            using (var r = c.ExecuteReader())
                            {
                                var srvs = new List<string>();
                                while (r.Read()) srvs.Add($"{r[0]}@{r[1]:O}");
                                info.Add("Servers=[" + string.Join(", ", srvs) + "]");
                            }
                        }
                        if (found.Contains("Set"))
                        {
                            using (var c = new SqlCommand("SELECT COUNT(*) FROM [Hangfire].[Set] WHERE [Key]=N'recurring-jobs'", conn))
                                info.Add($"RecurringJobs={c.ExecuteScalar()}");
                        }
                        if (found.Contains("TNX_SyncControl"))
                        {
                            using (var c = new SqlCommand("SELECT Id, IsPaused FROM [Hangfire].[TNX_SyncControl]", conn))
                            using (var r = c.ExecuteReader())
                            {
                                var sc = new List<string>();
                                while (r.Read()) sc.Add($"Id={r[0]}:Paused={r[1]}");
                                info.Add("SyncControl=[" + string.Join(", ", sc) + "]");
                            }
                        }
                        if (found.Contains("TNX_TenantControl"))
                        {
                            using (var c = new SqlCommand("SELECT TenantId, IsPaused FROM [Hangfire].[TNX_TenantControl]", conn))
                            using (var r = c.ExecuteReader())
                            {
                                var tc = new List<string>();
                                while (r.Read()) tc.Add($"{r[0]}:Paused={r[1]}");
                                info.Add("TenantControl=[" + string.Join(", ", tc) + "]");
                            }
                        }
                        info.Add("@TNX_INVF/@TNX_INV_HDR/@TNX_INV_DTL=HANA tables (N/A in SQL Server)");
                        rep.Steps.Add(new StepOut { Step = 8, Name = "Data Health", Status = "PASS", Ms = sw8.ElapsedMilliseconds, Details = string.Join(" | ", info) });
                    }
                    catch (Exception ex8) { rep.Steps.Add(new StepOut { Step = 8, Name = "Data Health", Status = "FAIL", Ms = sw8.ElapsedMilliseconds, Details = Redact(ex8.Message) }); }

                    // Step 9: Write test (temp table in rolled-back transaction)
                    var sw9 = Stopwatch.StartNew();
                    try
                    {
                        using (var tx = conn.BeginTransaction())
                        using (var c = new SqlCommand("CREATE TABLE #SqlConnTestTmp (Id INT); INSERT INTO #SqlConnTestTmp VALUES (1); DROP TABLE #SqlConnTestTmp;", conn, tx))
                        {
                            c.ExecuteNonQuery();
                            tx.Rollback();
                        }
                        rep.Steps.Add(new StepOut { Step = 9, Name = "Write Test", Status = "PASS", Ms = sw9.ElapsedMilliseconds, Details = "Temp table create/insert/drop rolled back." });
                    }
                    catch (Exception ex9) { rep.Steps.Add(new StepOut { Step = 9, Name = "Write Test", Status = "FAIL", Ms = sw9.ElapsedMilliseconds, Details = Redact(ex9.Message) }); }
                }
            }

            // Step 10: Verdict
            string S(int n) => rep.Steps.FirstOrDefault(x => x.Step == n)?.Status ?? "SKIPPED";
            if (S(2) == "FAIL") { rep.Verdict = "DNS_FAIL"; rep.NextAction = $"Check DNS for {hostOnlyName}."; }
            else if (S(4) == "FAIL" && S(3) == "FAIL") { rep.Verdict = "NETWORK_BLOCKED"; rep.NextAction = $"Open TCP 1433 to {hostOnlyName} or check MonsterASP IP allowlist."; }
            else if (S(4) == "FAIL") { rep.Verdict = "LOGIN_FAILED"; rep.NextAction = $"Check SQL login/password/DB for {tgt.Database}."; }
            else if (S(6) == "FAIL") { rep.Verdict = "NO_PERMISSION"; rep.NextAction = $"Grant CREATE TABLE / db_owner to {tgt.User}."; }
            else if (S(7) == "FAIL") { rep.Verdict = "SCHEMA_MISSING"; rep.NextAction = "Run Hangfire auto-schema or Sql\\Hangfire_Manual_Setup.sql."; }
            else if (S(8) == "FAIL" || S(9) == "FAIL") { rep.Verdict = "DATA_PROBLEM"; rep.NextAction = "Inspect Step 8/9 details."; }
            else { rep.Verdict = "OK"; rep.NextAction = "Healthy."; }

            rep.Steps.Add(new StepOut { Step = 10, Name = "Verdict", Status = rep.Verdict == "OK" ? "PASS" : "FAIL", Ms = 0, Details = $"{rep.Verdict}: {rep.NextAction}" });
            return rep;
        }

        private static void RunStability(ConnSource tgt, ConnReport rep)
        {
            ExtractHostName(tgt.Host, out int port);
            string h = ExtractHostName(tgt.Host, out _);
            for (int i = 1; i <= 5; i++)
            {
                rep.Stability.Runs++;
                var d = ProbeDns(h);
                if (d.Ok) rep.Stability.DnsPass++;
                if (d.Ok)
                {
                    var t = ProbeTcp(h, port);
                    if (t.Ok) { rep.Stability.TcpPass++; rep.Stability.TcpMs.Add(t.Ms); }
                }
                if (!tgt.HostOnly)
                {
                    var l = ProbeLoginWithWatchdog(tgt.RawConnStr, 20000);
                    if (l.Ok) { rep.Stability.LoginPass++; rep.Stability.LoginMs.Add(l.Ms); }
                }
                if (i < 5) Thread.Sleep(10000);
            }
        }

        private static (bool Ok, long Ms, string Msg) ProbeDns(string host)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                if (IPAddress.TryParse(host, out _)) return (true, 0, host);
                var task = Dns.GetHostAddressesAsync(host);
                task.ContinueWith(t => { var _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                if (task.Wait(3000) && task.Result != null && task.Result.Length > 0)
                    return (true, sw.ElapsedMilliseconds, string.Join(", ", task.Result.Select(a => a.ToString())));
                return (false, sw.ElapsedMilliseconds, "DNS timed out or returned no addresses.");
            }
            catch (Exception ex) { return (false, sw.ElapsedMilliseconds, ex.GetBaseException().Message); }
        }

        private static (bool Ok, long Ms, string Msg) ProbeTcp(string host, int port)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                using (var tcp = new TcpClient())
                {
                    var ar = tcp.BeginConnect(host, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(5000)) return (false, sw.ElapsedMilliseconds, $"TCP {host}:{port} timed out (5000 ms).");
                    tcp.EndConnect(ar);
                    return (true, sw.ElapsedMilliseconds, $"TCP {host}:{port} connected.");
                }
            }
            catch (Exception ex) { return (false, sw.ElapsedMilliseconds, ex.GetBaseException().Message); }
        }

        private static (bool Ok, long Ms, string Msg) ProbeLoginWithWatchdog(string rawConnStr, int watchdogMs)
        {
            var sw = Stopwatch.StartNew();
            using (var cts = new CancellationTokenSource(watchdogMs))
            {
                var task = Task.Run(() =>
                {
                    using (var conn = new SqlConnection(rawConnStr))
                    {
                        conn.Open();
                    }
                }, cts.Token);
                task.ContinueWith(t => { var _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);

                try
                {
                    if (!task.Wait(watchdogMs))
                        return (false, sw.ElapsedMilliseconds, $"Watchdog timeout after {watchdogMs} ms.");
                    return (true, sw.ElapsedMilliseconds, "SqlConnection.Open() succeeded.");
                }
                catch (AggregateException ae)
                {
                    var inner = ae.Flatten().InnerExceptions.FirstOrDefault();
                    if (inner is SqlException se)
                        return (false, sw.ElapsedMilliseconds, $"SQL Error {se.Number} (Class={se.Class}, State={se.State}): {Redact(se.Message)}");
                    return (false, sw.ElapsedMilliseconds, Redact(inner?.Message ?? ae.Message));
                }
            }
        }

        private static void CollectFromWebConfig(string label, string path, List<ConnSource> list, out string srv, out string db)
        {
            srv = ""; db = "";
            if (!File.Exists(path)) return;
            var doc = XDocument.Load(path);
            foreach (var add in doc.Descendants("connectionStrings").Descendants("add"))
            {
                string name = (string)add.Attribute("name") ?? "";
                string cs = (string)add.Attribute("connectionString") ?? "";
                if (string.IsNullOrWhiteSpace(cs) || cs.IndexOf("DRIVER=", StringComparison.OrdinalIgnoreCase) >= 0 || cs.IndexOf("SERVERNODE=", StringComparison.OrdinalIgnoreCase) >= 0)
                    continue;
                ParseSqlMeta(cs, out string s, out string d, out string u);
                if (string.Equals(name, "DBEntities", StringComparison.OrdinalIgnoreCase)) { srv = s; db = d; }
                list.Add(new ConnSource { Source = $"{label} [{name}]", RawConnStr = cs, Host = s, Database = d, User = u });
            }
        }

        private static void CollectFromTenantsConfig(string path, List<ConnSource> list, List<ConnSource> skipped)
        {
            if (!File.Exists(path)) return;
            var doc = XDocument.Load(path);
            foreach (var t in doc.Descendants("tenant"))
            {
                string id = (string)t.Attribute("id") ?? "-";
                string en = (string)t.Attribute("enabled") ?? "true";
                string sqlCs = (string)t.Attribute("sqlConnectionString") ?? "";
                if (string.Equals(en, "false", StringComparison.OrdinalIgnoreCase))
                    skipped.Add(new ConnSource { Source = $"tenants.config [{id}]", Skipped = true, SkipReason = "enabled=\"false\"" });
                else if (string.IsNullOrWhiteSpace(sqlCs))
                    skipped.Add(new ConnSource { Source = $"tenants.config [{id}]", Skipped = true, SkipReason = "No SQL connectionString attribute (HANA only)" });
                else if (sqlCs.IndexOf("CHANGE_ME", StringComparison.OrdinalIgnoreCase) >= 0)
                    skipped.Add(new ConnSource { Source = $"tenants.config [{id}]", Skipped = true, SkipReason = "Contains CHANGE_ME placeholder" });
                else
                {
                    ParseSqlMeta(sqlCs, out string s, out string d, out string u);
                    list.Add(new ConnSource { Source = $"tenants.config [{id}]", RawConnStr = sqlCs, Host = s, Database = d, User = u });
                }
            }
        }

        private static void CollectFromCentralJson(string path, List<ConnSource> list)
        {
            if (!File.Exists(path)) return;
            try
            {
                var ser = new JavaScriptSerializer();
                var root = ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(path));
                foreach (var env in new[] { "Test", "Live" })
                {
                    if (root != null && root.TryGetValue(env, out object envObj) && envObj is Dictionary<string, object> envDict &&
                        envDict.TryGetValue("Database", out object dbObj) && dbObj is Dictionary<string, object> dbDict)
                    {
                        string h = dbDict.TryGetValue("SqlServerHost", out object hv) ? Convert.ToString(hv) : "";
                        string d = dbDict.TryGetValue("SqlServerDatabase", out object dv) ? Convert.ToString(dv) : "";
                        if (!string.IsNullOrWhiteSpace(h))
                            list.Add(new ConnSource { Source = $"central_config.json ({env} host only)", HostOnly = true, Host = h, Database = d, User = "-" });
                    }
                }
            }
            catch { }
        }

        private static string TryFindIisMobhWebConfig()
        {
            string candidate = @"C:\inetpub\wwwroot\HangfireTemplate\Web.config";
            return File.Exists(candidate) ? candidate : null;
        }

        private static void ParseSqlMeta(string cs, out string srv, out string db, out string usr)
        {
            srv = ""; db = ""; usr = "";
            try
            {
                var sb = new SqlConnectionStringBuilder(cs);
                srv = sb.DataSource ?? "";
                db = sb.InitialCatalog ?? "";
                usr = sb.IntegratedSecurity ? "Integrated" : (sb.UserID ?? "");
            }
            catch { }
        }

        private static string ExtractHostName(string ds, out int port)
        {
            port = 1433;
            string h = (ds ?? "").Trim();
            if (h.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)) h = h.Substring(4).Trim();
            int c = h.LastIndexOf(',');
            if (c > 0 && int.TryParse(h.Substring(c + 1).Trim(), out int p) && p > 0) { h = h.Substring(0, c).Trim(); port = p; }
            int s = h.IndexOf('\\');
            if (s > 0) h = h.Substring(0, s).Trim();
            return h;
        }

        private static string StepName(int i) => i switch { 5 => "Server Info", 6 => "Permissions", 7 => "Schema", 8 => "Data Health", 9 => "Write Test", _ => "" };
        private static string Trunc(string s, int max) => string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s.Substring(0, max - 2) + "..");
        private static string Redact(string s) => string.IsNullOrEmpty(s) ? "" : Regex.Replace(s, @"(?i)(Password|PWD)\s*=\s*[^;""]*", "$1=***");
        private static string FormatStats(List<long> ms) => ms.Count == 0 ? "n/a" : $"min={ms.Min()}ms avg={ms.Average():F0}ms max={ms.Max()}ms";
    }
}
