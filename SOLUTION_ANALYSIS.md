# Solution Analysis: HangfireTemplate

**Solution Path:** `C:\MANOHAR\SAUDIA\HangfireTemplate -full\HangfireTemplate -MOBH\HangfireTemplate.slnx`  
**Analysis Mode:** Read-only static inspection + Debug/Release MSBuild + Console test suite execution (no source code modified).  
**Secrets Policy:** All passwords, tokens, and connection strings are redacted as `***`.

---

## 1. Overview

### Purpose
`HangfireTemplate` is an ASP.NET MVC 5 + OWIN web application and background processing host for SAP Business One (HANA) integration. Its primary active workload is **Background AP Invoice Posting** (`BackgroundApPostingService`), which claims queued Goods Receipt PO (GRPO) records from SAP HANA (`@TNX_BGPOST` / `@TNX_BGPOST1`) and posts A/P Invoices (`PurchaseInvoices`) to SAP Business One Service Layer in parallel, with timeout/5xx reconciliation (`UncertainSweeperTimer`). It also contains legacy/Taxilla inbound AP/AR XML-to-UDO sync components (`APINVOICE_SYNC.cs`, `APInvoiceSyncJob.cs`, `ARInvoiceSyncJob.cs`, `ARInvoiceSyncManager.cs`), a central SQL-backed configuration UI (`ConfigController`), a monitoring dashboard (`HomeController`, `BackgroundApController`), and a CLI diagnostic runner (`HangfireTemplate.Diagnostics`).

### Projects & .NET Version
All projects target **.NET Framework 4.7.2** (`<TargetFrameworkVersion>v4.7.2</TargetFrameworkVersion>`).

| Project | Type | Path | Referenced By |
|---|---|---|---|
| `HangfireTemplate` | ASP.NET MVC 5 / OWIN Web App (Library) | `HangfireTemplate\HangfireTemplate.csproj` | `HangfireTemplate.Tests`, `HangfireTemplate.Diagnostics` |
| `HangfireTemplate.Diagnostics` | Console Exe (`OutputType=Exe`) | `HangfireTemplate.Diagnostics\HangfireTemplate.Diagnostics.csproj` | `HangfireTemplate.Tests` |
| `HangfireTemplate.Tests` | Custom Console Test Runner (`OutputType=Exe`) | `HangfireTemplate.Tests\HangfireTemplate.Tests.csproj` | — |
| `SqlConnTest` *(unreferenced in `.slnx`)* | Standalone Console Exe | `SqlConnTest\SqlConnTest.csproj` | — |

### NuGet Packages & Key References (`HangfireTemplate\packages.config`)
- **Hangfire:** `Hangfire` 1.8.24, `Hangfire.Core` 1.8.24, `Hangfire.SqlServer` 1.8.24
- **ASP.NET / OWIN:** `Microsoft.AspNet.Mvc` 5.2.9, `Microsoft.AspNet.Razor` 3.2.9, `Microsoft.AspNet.WebPages` 3.2.9, `Microsoft.AspNet.Web.Optimization` 1.1.3, `Microsoft.Owin` 3.0.0, `Microsoft.Owin.Host.SystemWeb` 3.0.0, `Owin` 1.0
- **Data / Serialization:** `EntityFramework` 6.5.2, `Newtonsoft.Json` 13.0.3
- **SAP:** `Sap.Data.Hana.v4.5` (2.25.31.0, `lib\Sap.Data.Hana.v4.5.dll`), COM Reference `SAPbobsCOM` 10.0 (`EmbedInteropTypes=True`)
- **Frontend / Build:** `Bootstrap` 5.2.3, `jQuery` 3.7.0, `jQuery.Validation` 1.19.5, `Microsoft.CodeDom.Providers.DotNetCompilerPlatform` 2.0.1

---

## 2. Architecture and Flow

### Startup Flow
1. **IIS / ASP.NET Entry (`HangfireTemplate\Global.asax.cs:11-26`):** `MvcApplication.Application_Start()` registers areas, global filters (`FilterConfig`), routes (`RouteConfig`), and bundles (`BundleConfig`).
2. **OWIN Entry (`HangfireTemplate\Startup.cs:122-215`):** `Startup.Configuration(IAppBuilder app)` initializes:
   - `TenXLogger` and `ServiceStateManager` (`Startup.cs:148-156`)
   - `CentralConfigProvider` (loads active `TEST` or `LIVE` configuration from SQL `dbo.BgEnvironmentConfig` with fallback to `Web.config` / `tenants.config`)
   - `HangfireAppLifecycleManager` (`Startup.cs:165-170`)
   - SQL Server probe & resilience loop (`EnsureHangfireSqlStorageWithResilience`, `Startup.cs:370-520`), which calls `GlobalConfiguration.Configuration.UseSqlServerStorage("DBEntities", ...)` (`Startup.cs:471-484`)
   - Hangfire Dashboard (`/hangfire`, `Startup.cs:534`) and `BackgroundJobServer` (`Startup.cs:544-565`)
   - Recurring job registration (`RegisterRecurringJobs`, `Startup.cs:645-705`)
   - 1-hour Heartbeat `System.Threading.Timer` (`Startup.cs:710-765`)
   - Continuous Background AP Posting service (`BackgroundApPostingService.StartContinuousService()`, called from `Startup.cs` when enabled).

### Job Execution to Database / API Flow
1. **Background AP Posting (Primary Active Pipeline - `HangfireTemplate\Services\BackgroundApPostingService.cs`):**
   - Triggered both by the in-process continuous loop (`StartContinuousService`) and by Hangfire recurring job `background-ap-posting` (`RunActiveEnvironmentCycle()`, `Startup.cs:686-700`).
   - Resolves active environment (`TEST` / `LIVE`) and eligible tenants (`ResolvePostingTenantsForActiveEnvironment`).
   - Connects to SAP HANA via `OdbcConnection` (`HanaConnectionFactory.CreateConnection`), calls `CALL "SP_TNX_BGPOST_CLAIM_PREPARE"(...)` (`02_SP_TNX_BGPOST_CLAIM_PREPARE.sql`) to atomically claim pending `@TNX_BGPOST1` rows (`CAPTURED` / `QUEUED` / retryable `FAILED` -> `PROCESSING`).
   - Performs a pre-post duplicate check in SAP HANA (`OPCH` / `PCH1` for `BaseType = 20` and `BaseEntry = U_SRCDE`).
   - Acquires a pooled SAP Business One Service Layer session (`CookieContainer` via `/b1s/v1/Login`) and `POST`s `PurchaseInvoices` JSON (`U_SLJSN`) using parallel `Task` workers (up to `MaxParallelPostingWorkers`, default 16).
   - Calls `CALL "SP_TNX_BGPOST_SAVE_ONE"(...)` (`03_SP_TNX_BGPOST_SAVE_ONE.sql`) to persist `COMPLETED`, `FAILED`, or `UNCERTAIN_RECONCILE`, followed by `SP_TNX_BGPOST_HDR_REFRESH` (`01_SP_TNX_BGPOST_HDR_REFRESH.sql`).
   - A 2-minute `UncertainSweeperTimer` reconciles `UNCERTAIN_RECONCILE` and stale `PROCESSING` rows against SAP `OPCH`/`PCH1`.
2. **Legacy / Taxilla Inbound Sync (`APINVOICE_SYNC.cs`, `APInvoiceSyncJob.cs`, `ARInvoiceSyncJob.cs`, `ARInvoiceSyncManager.cs`):**
   - Authenticates to Taxilla OAuth (`GetTaxillaAuthToken`), fetches document lists/XML, maps UBL XML to SAP UDO JSON (`@TNX_INV_HDR` / `@TNX_AR_HDR`), checks HANA for duplicates, and POSTs to SAP Service Layer UDO endpoints.
   - **Note:** `Startup.cs:654-680` explicitly removes `sync-all-incoming-ap-documents` and `sync-all-ar-documents` from Hangfire recurring storage on startup, leaving `background-ap-posting` as the sole registered recurring job.

---

## 3. Hangfire Analysis

### Jobs, Schedules, Queues & Retry Settings
| Job ID | Target Method | Schedule / Cron | Queue | Retry Setting | Status |
|---|---|---|---|---|---|
| `background-ap-posting` | `BackgroundApPostingService.RunActiveEnvironmentCycle()` (`Startup.cs:686-700`) | `Sync:ApSyncCron` (`*/5 * * * *`, `Web.config:60`) or fallback `APInvoiceSyncSchedule` (`*/10 * * * *`, `Web.config:45`) | `"default"` (`Startup.cs:548`) | **None on target method** (see bug below) | **Active** |
| `sync-all-incoming-ap-documents` | `APInvoiceSyncJob.Execute()` (`APInvoiceSyncJob.cs`) | Removed at startup (`Startup.cs:654-666`) | — | `[DisableConcurrentExecution(0)]`, `[AutomaticRetry(Attempts = 0)]` (`APInvoiceSyncJob.cs:20-21`) | **Removed on startup** |
| `sync-all-ar-documents` | `ARInvoiceSyncJob.Execute()` (`ARInvoiceSyncJob.cs`) | Removed at startup (`Startup.cs:668-680`) | — | `[DisableConcurrentExecution(0)]`, `[AutomaticRetry(Attempts = 0)]` (`ARInvoiceSyncJob.cs:20-21`) | **Removed on startup** |

### Misplaced Hangfire Attributes (Critical Bug)
`[DisableConcurrentExecution]` and `[AutomaticRetry(Attempts = 0)]` are placed on `GetContinuousServiceStatus()` instead of `RunActiveEnvironmentCycle()`:
- **File:** `HangfireTemplate\Services\BackgroundApPostingService.cs:288-290`
```csharp
[Hangfire.DisableConcurrentExecution(timeoutInSeconds: 0)]
[Hangfire.AutomaticRetry(Attempts = 0)]
public static Dictionary<string, object> GetContinuousServiceStatus()
```
- **Target Method (`BackgroundApPostingService.cs:585`):** `public static string RunActiveEnvironmentCycle()` has **no** `[DisableConcurrentExecution]` or `[AutomaticRetry(Attempts = 0)]` attributes. If a Hangfire job fails with an unhandled exception, Hangfire defaults to **10 automatic retries**, and Hangfire itself will not enforce distributed mutex locking across multiple IIS servers.

### Duplicate / Overlapping Runs
- **In-Process:** `BackgroundApPostingService` uses `_cycleGate` (`SemaphoreSlim(1, 1)`) so the continuous loop and Hangfire job do not overlap within the same AppDomain.
- **Multi-Server:** Live SQL Server diagnostics (`HangfireTemplate.Tests.exe` Step 8 output) showed **two active Hangfire servers** (`sapserver` and `citynas-server1`) connected to the same `db64574` database, plus `RecurringJobs=4` in the database (2 of which may be stale/from older deployments). Without `[DisableConcurrentExecution]` on `RunActiveEnvironmentCycle()`, both servers can trigger `background-ap-posting` concurrently (mitigated at row level by `SP_TNX_BGPOST_CLAIM_PREPARE` HANA locking, but still wastes connections/cycles).

### Dashboard Security
- **File:** `HangfireTemplate\Startup.cs:534`
```csharp
app.UseHangfireDashboard("/hangfire");
```
- No `DashboardOptions` or custom `IDashboardAuthorizationFilter` is passed. Hangfire defaults to `LocalRequestsOnlyAuthorizationFilter`:
  - **Local requests** on the server have unauthenticated full access to trigger/delete/retry any job.
  - **Remote requests** are blocked (`401`/`403`), even for authenticated administrators.

---

## 4. Build and Test Execution

- **Debug Build (`MSBuild.exe HangfireTemplate.slnx /t:Build /p:Configuration=Debug /v:minimal /nologo`):**
  - **Result:** Succeeded (Exit code `0`), **0 errors**, **0 warnings** printed.
  - **Outputs:** `HangfireTemplate.dll`, `HangfireTemplate.Diagnostics.exe`, `HangfireTemplate.Tests.exe`.
- **Release Rebuild (`MSBuild.exe HangfireTemplate.slnx /t:Rebuild /p:Configuration=Release /v:minimal /nologo`):**
  - **Result:** Succeeded (Exit code `0`), **0 errors**, **0 warnings** printed.
- **Test Execution (`HangfireTemplate.Tests\bin\Release\HangfireTemplate.Tests.exe`):**
  - **Result:** `Executed 169 tests, 169 passed, 0 failed.` (Duration: 1m23s, Exit code `0`).
  - Note: Step 8 of `SqlDiagnostics_10StepSuite_And_Normalization` connected to the configured remote SQL Server (`db64574`) and reported `Jobs=[Failed=6916, NULL=1, Succeeded=7737]`, `Servers=2`, `RecurringJobs=4`.
  - Live SAP HANA and SAP Service Layer posting were **Not verified** (no HANA/SL connectivity from this workstation).

---

## 5. Bugs

### 5.1 Misplaced Hangfire Attributes
- **Location:** `HangfireTemplate\Services\BackgroundApPostingService.cs:288-290` vs `:585`
- **Detail:** `[DisableConcurrentExecution]` and `[AutomaticRetry(Attempts = 0)]` are on `GetContinuousServiceStatus()` instead of `RunActiveEnvironmentCycle()`.

### 5.2 `SP_TNX_BGPOST_HDR_REFRESH` Parameter Mismatch & Swallowed Exception
- **Location:** `HangfireTemplate\Services\BackgroundApPostingService.cs:2816-2822` vs `HangfireTemplate\Database\Procedures\01_SP_TNX_BGPOST_HDR_REFRESH.sql:6-11`
- **Code (`01_SP_TNX_BGPOST_HDR_REFRESH.sql:6-11`):**
```sql
CREATE PROCEDURE "SP_TNX_BGPOST_HDR_REFRESH" (
    IN iHdrDocEntry     INTEGER,
    IN iServiceInstance NVARCHAR(64),
    IN iNow             TIMESTAMP
)
```
- **Code (`BackgroundApPostingService.cs:2816-2822`):**
```csharp
cmd.CommandText = "CALL \"SP_TNX_BGPOST_HDR_REFRESH\"(?, ?)";
cmd.Parameters.AddWithValue("@p1", docEntry);
cmd.Parameters.AddWithValue("@p2", serviceInstance ?? string.Empty);
cmd.ExecuteNonQuery();
...
catch { }
```
- **Impact:** Passes 2 parameters to a 3-parameter HANA stored procedure. Every call fails at runtime and is silently swallowed by `catch { }`, leaving `@TNX_BGPOST` header status/counts unrefreshed on that code path.

### 5.3 Home Dashboard KPI Property Name Mismatch
- **Location:** `HangfireTemplate\Views\Home\Index.cshtml:162-167` vs `HangfireTemplate\Controllers\BackgroundApController.cs:65-70, 89-93`
- **Code (`Index.cshtml:162-167`):** Reads `s.postedLines`, `s.openHeaders`, `s.failedLines`.
- **Code (`BackgroundApController.cs:65-70, 89-93`):** Returns `totalHeaders`, `totalDocs`, `pendingDocs`, `processingDocs`, `successDocs`, `failedDocs`, `readyDocs`, `retryableDocs`, `skippedOrSavedDocs`, `avgPostMs`, `totalPostMs`.
- **Impact:** Home dashboard KPI tiles render `0` / `undefined` because the JSON property names do not match.

### 5.4 `PostingStatsService` Status Mismatch & Unpopulated Fields
- **Location:** `HangfireTemplate\Services\PostingStatsService.cs:265, 274, 358, 395, 451-454` vs `HangfireTemplate\Database\Procedures\03_SP_TNX_BGPOST_SAVE_ONE.sql:111`
- **Detail:** `PostingStatsService` queries `WHERE "U_DOCSTS" = 'POSTED'`, whereas `03_SP_TNX_BGPOST_SAVE_ONE.sql:111` writes `"U_DOCSTS" = 'COMPLETED'`. Additionally, `posted24h`, `posted7d`, `stuckCount`, and `oldestPendingMin` remain `0` because the queries do not populate them.

### 5.5 Hangfire Schema Name Case Mismatch
- **Location:** `HangfireTemplate\Startup.cs:475` vs `HangfireTemplate\Services\PostingStatsService.cs` & `BackgroundApMonitoringService.cs`
- **Detail:** `Startup.cs:475` configures `SchemaName = "Hangfire"` (lowercase `f`), while monitoring queries reference `[HangFire]` (uppercase `F`). Fails on case-sensitive SQL Server collations (`CS`).

### 5.6 Empty `catch { }` Blocks & Sync-Over-Async
- **Locations:**
  - `BackgroundApPostingService.cs:2822` (`catch { }`)
  - `ConfigConnectionTester.cs:895, 981, 1182, 1595, 1823` (`catch { }`)
  - `APINVOICE_SYNC.cs:906, 940, 1496, 1504, 1519, 1560, 1570, 4247, 4256` (`.GetAwaiter().GetResult()` inside synchronous/ASP.NET contexts, risking thread-pool starvation).

---

## 6. Database and Integrations

- **SQL Server (`DBEntities`):** Used for Hangfire job storage (`[Hangfire].*`), `dbo.BgEnvironmentConfig`, `dbo.BgConfigHistory`, `dbo.BgExecutionLog`, `dbo.TNX_SyncControl`, and `dbo.TNX_TenantControl`. Queries use `SqlCommand` with parameters; `ConfigConnectionTester.cs:2012` interpolates `TOP {Math.Max(1, Math.Min(20, maxDocs))}` (safe integer clamp).
- **SAP HANA (`OdbcConnection`):** Uses parameterized `OdbcCommand` (`?` placeholders) for `SP_TNX_BGPOST_CLAIM_PREPARE`, `SP_TNX_BGPOST_SAVE_ONE`, and `SP_TNX_BGPOST_HDR_REFRESH` (except the 2-vs-3 parameter bug in `5.2`).
- **SAP Business One Service Layer (`HttpWebRequest`):**
  - Session pooling via `CookieContainer` with configurable `ServiceLayerTimeoutMs` and `LoginStaggerMs`.
  - Uncertain 5xx / timeout handling marks rows `UNCERTAIN_RECONCILE` and defers to `UncertainSweeperTimer` + `OPCH`/`PCH1` check to prevent duplicate A/P Invoices.
- **Taxilla API (`APINVOICE_SYNC.cs`):** OAuth2 `client_credentials` token cached in `ConcurrentDictionary`, with 401 refresh-and-retry (`ExecuteGetWithAuthRetry`, `APINVOICE_SYNC.cs:1477-1523`).

---

## 7. Security

### 7.1 Hardcoded Secrets in Configuration Files
- `HangfireTemplate\Web.config:35` (`TaxillaSapPassword = ***`)
- `HangfireTemplate\Web.config:79` (`HanaConnection` with `PWD=***`)
- `HangfireTemplate\Web.config:81` (`DBEntities` with `Password=***`)
- `HangfireTemplate\tenants.config:9, 12` (`hanaConnection` `PWD=***`, `sapPassword="***"`)
- `HangfireTemplate.Diagnostics\App.config:16` (`TaxillaSapPassword = ***`)

### 7.2 Global TLS Certificate Validation Bypass & Weak Protocols
- **Location:** `HangfireTemplate\Services\BackgroundApPostingService.cs:130-133`
```csharp
ServicePointManager.SecurityProtocol =
    SecurityProtocolType.Ssl3 | SecurityProtocolType.Tls | SecurityProtocolType.Tls11 | SecurityProtocolType.Tls12;
ServicePointManager.ServerCertificateValidationCallback =
    (object sender, X509Certificate certificate, X509Chain chain, System.Net.Security.SslPolicyErrors sslPolicyErrors) => true;
```
- **Also:** `HangfireTemplate\Services\APINVOICE_SYNC.cs:3600-3616` and `Web.config:56` (`TaxillaAllowAnyServerCertificate="true"`), `HangfireTemplate.Diagnostics\App.config:30` (`TaxillaAllowAnyServerCertificate="true"`).
- **Impact:** Globally disables HTTPS certificate validation for the entire AppDomain (including Taxilla OAuth and any external HTTPS calls) and enables deprecated `Ssl3`/`Tls`/`Tls11`.

### 7.3 `AdminAccessGuard` Empty IP Bypass
- **Location:** `HangfireTemplate\Filters\AdminAccessGuard.cs:64`
```csharp
if (string.IsNullOrWhiteSpace(remoteIp)) return true;
```
- **Impact:** If `UserHostAddress` is null/empty (e.g., stripped by a proxy or custom host), IP-based admin protection is bypassed.

### 7.4 Unprotected Controller Actions
- **Location:** `HangfireTemplate\Controllers\HomeController.cs:557-558`
```csharp
[HttpPost]
public ActionResult TriggerAPSyncNow()
```
- Missing both `[ValidateAntiForgeryToken]` and `[AdminAccessGuard]`, allowing unauthenticated CSRF or remote POSTs to trigger a sync cycle.
- **Also:** `HomeController.cs:609` (`TenantCheck`) and `SqlTest` lack `[AdminAccessGuard]`.

### 7.5 Predictable AES Key Derivation
- **Location:** `HangfireTemplate\Services\CentralConfigProvider.cs:2329-2335`
```csharp
sha.ComputeHash(Encoding.UTF8.GetBytes("10X-HangfireTemplate-" + Environment.MachineName))
```
- **Impact:** Anyone who knows the server's `MachineName` can decrypt secrets stored in `dbo.BgEnvironmentConfig` (`SqlConnectionStringEncrypted`, `SapPasswordEncrypted`, `ClientSecretEncrypted`).

### 7.6 Debug Compilation Enabled & Sensitive Data in Logs
- `HangfireTemplate\Web.config:87`: `<compilation debug="true" targetFramework="4.7.2" />` (and `Web.Release.config` does **not** remove `debug="true"`).
- `HangfireTemplate\Services\APINVOICE_SYNC.cs:4246-4247`: Logs full `respHeaders` and `respBody` on Taxilla auth failure without redaction.

---

## 8. Configuration and Logging

- **Conflicting Cron Settings:** `Web.config:60` sets `Sync:ApSyncCron="*/5 * * * *"` while `Web.config:45` sets `APInvoiceSyncSchedule="*/10 * * * *"`.
- **Environment Transforms:** `Web.config` ships with `<compilation debug="true">` and `TaxillaAllowAnyServerCertificate="true"`; `Web.Release.config` does not transform `TaxillaAllowAnyServerCertificate` or custom app settings.
- **Logging Bottleneck:** `TenXLogger.WriteItemToDiskAndDb` (`HangfireTemplate\Services\TenXLogger.cs:472`) executes `CentralConfigProvider.TryPersistDbLog` **synchronously** inside `lock (_writeLock)` on the single background logger thread, opening a new `SqlConnection` per log entry (`DatabaseLoggingEnabled = true` by default). Under high posting throughput or SQL latency, the logger queue backs up or drops logs.

---

## 9. Performance

- **Synchronous SQL Logging per Entry (`TenXLogger.cs:472`):** Opening a SQL connection per log line inside `_writeLock` limits logging throughput to SQL round-trip latency (~150–200ms remote = ~5–6 logs/sec max before queue saturation).
- **Dashboard Polling:** `Views/Home/Index.cshtml`, `Views/BackgroundAp/Index.cshtml`, and `Views/Config/Index.cshtml` issue multiple concurrent `apiGet` calls (`Summary`, `Telemetry`, `PostingLog`, `PostingProcessCheck`) that run HANA and SQL queries on each poll.
- **Parallel SL Posting:** `BackgroundApPostingService` supports up to 16 parallel workers (`MaxParallelPostingWorkers`) with `CookieContainer` session pooling; benchmark in `HangfireTemplate.Tests.exe` showed `7933.9 docs/min` at 16 simulated workers (120ms delay) vs `3975.2 docs/min` at 8 workers.

---

## 10. Deployment

- **IIS AlwaysRunning (`Deploy\Set-IISAlwaysRunning.ps1`, `Deploy\README-IIS.md`):** Configures `startMode=AlwaysRunning`, `preloadEnabled=true`, and `applicationInitialization` warmup.
- **Overlapped Rotation Risk (`Deploy\Set-IISAlwaysRunning.ps1:144`):** Sets `recycling.disallowOverlappedRotation = $false`. During an IIS AppPool recycle, two worker processes (`w3wp.exe`) run simultaneously, meaning two instances of `BackgroundApPostingService` and `Hangfire.BackgroundJobServer` can run concurrently on the same machine until the old process drains.
- **Multi-Server Contention:** Live `db64574` inspection showed **2 servers** (`sapserver` and `citynas-server1`) running against the same SQL database.
- **Watchdog Task (`Deploy\Watchdog-Hangfire.ps1`, `Deploy\Install-Watchdog-Task.ps1`):** Runs every 5 minutes as `NT AUTHORITY\SYSTEM` to probe IIS health and restart/wake the site.
- **64-bit ODBC Dependency:** `HDBODBC` (64-bit) vs `HDBODBC32` (32-bit); `ConfigConnectionTester.cs:800` explicitly rejects `HDBODBC32` in 64-bit processes, requiring IIS AppPool `enable32BitAppOnWin64 = false` and 64-bit SAP HANA Client installed.

---

## Skipped Files

The following files/folders were skipped (non-source assets, generated/docs, binaries, or large test/log payloads):
- `HangfireTemplate\Content\*` (CSS/static assets)
- `HangfireTemplate\Scripts\bootstrap*`, `HangfireTemplate\Scripts\jquery*`, `HangfireTemplate\Scripts\modernizr*` (third-party JS libraries)
- `HangfireTemplate\lib\Sap.Data.Hana.v4.5.dll` (binary)
- `HangfireTemplate\Logs\*`, `Logs\*` (runtime log files)
- `docs\*`, `TechnicalDocumentation\*`, `Deploy\*.md` (documentation files)
- `HangfireTemplate.Tests\Program.cs` lines 360–9258 (remaining test bodies beyond lines 1–359; verified dynamically by running `HangfireTemplate.Tests.exe`: 169/169 passed)
- `HangfireTemplate\Services\APINVOICE_SYNC.cs` non-core XML mapping blocks (lines 1100–1389, 1840–1982, 2345–3390)

---

## Issues Table

| ID | Severity | File:Line | Problem | Impact | Suggested fix |
|---|---|---|---|---|---|
| ISS-01 | Critical | `HangfireTemplate\Web.config:35,79,81`, `tenants.config:9,12`, `HangfireTemplate.Diagnostics\App.config:16` | Plaintext passwords and connection strings (`***`) committed in config files | Credential exposure to anyone with repo/file access | Move secrets to DPAPI/KeyVault/environment variables or IIS encrypted config sections; rotate exposed credentials |
| ISS-02 | Critical | `HangfireTemplate\Services\BackgroundApPostingService.cs:130-133`, `APINVOICE_SYNC.cs:3600-3616` | Global `ServerCertificateValidationCallback => true` and weak `Ssl3 \| Tls \| Tls11` enabled | Exposes all outbound HTTPS traffic (Service Layer, Taxilla OAuth) to MITM and downgrade attacks | Remove `Ssl3`/`Tls`/`Tls11` (use `Tls12`+); validate certificates or pin specific internal SAP SL thumbprint |
| ISS-03 | High | `HangfireTemplate\Services\BackgroundApPostingService.cs:288-290` | `[DisableConcurrentExecution]` and `[AutomaticRetry(Attempts = 0)]` placed on `GetContinuousServiceStatus()` instead of `RunActiveEnvironmentCycle()` (`:585`) | Hangfire allows concurrent runs across servers and defaults to 10 retries on failure | Move both attributes onto `RunActiveEnvironmentCycle()` |
| ISS-04 | High | `HangfireTemplate\Services\BackgroundApPostingService.cs:2816-2822` | Calls `SP_TNX_BGPOST_HDR_REFRESH` with 2 params instead of 3 (`01_SP_TNX_BGPOST_HDR_REFRESH.sql:6-11`) and swallows exception in `catch { }` | Header refresh silently fails on that path, leaving `@TNX_BGPOST` status/counts stale | Pass all 3 parameters `(iHdrDocEntry, iServiceInstance, iNow)` and log errors |
| ISS-05 | High | `HangfireTemplate\Filters\AdminAccessGuard.cs:64` | `if (string.IsNullOrWhiteSpace(remoteIp)) return true;` | Empty/missing client IP bypasses admin IP allowlist | Fail closed (`return false`) when `remoteIp` is null or whitespace |
| ISS-06 | High | `HangfireTemplate\Controllers\HomeController.cs:557-558` | `TriggerAPSyncNow` `[HttpPost]` lacks `[ValidateAntiForgeryToken]` and `[AdminAccessGuard]` (also `TenantCheck` `:609`, `SqlTest`) | Unauthenticated remote users or CSRF can trigger sync jobs and run DB diagnostics | Add `[AdminAccessGuard]` and `[ValidateAntiForgeryToken]` to mutating/diagnostic endpoints |
| ISS-07 | High | `HangfireTemplate\Services\CentralConfigProvider.cs:2329-2335` | AES encryption key derived deterministically from `"10X-HangfireTemplate-" + Environment.MachineName` | Predictable key allows offline decryption of `BgEnvironmentConfig` secrets | Use Windows DPAPI (`ProtectedData.Protect` with `DataProtectionScope.LocalMachine` + entropy) or a managed machine key |
| ISS-08 | High | `HangfireTemplate\Startup.cs:534` | `UseHangfireDashboard("/hangfire")` uses default `LocalRequestsOnlyAuthorizationFilter` | Local users have unauthenticated job-control access; remote admins cannot access dashboard | Configure `DashboardOptions` with an authenticated `IDashboardAuthorizationFilter` |
| ISS-09 | Medium | `HangfireTemplate\Views\Home\Index.cshtml:162-167` | Reads `s.postedLines`, `s.openHeaders`, `s.failedLines` instead of `BackgroundApController.Summary` properties (`totalDocs`, `pendingDocs`, `failedDocs`, `successDocs`) | Home dashboard KPI tiles stay `0` / undefined | Align JS property names with `BackgroundApController.Summary` DTO |
| ISS-10 | Medium | `HangfireTemplate\Services\PostingStatsService.cs:265,274,358,395` | Queries `U_DOCSTS = 'POSTED'` while `03_SP_TNX_BGPOST_SAVE_ONE.sql:111` writes `'COMPLETED'`; `posted24h`/`posted7d`/`stuckCount`/`oldestPendingMin` stay `0` | Posting statistics report inaccurate zero counts | Query `'COMPLETED'` and implement the 24h/7d/stuck aggregations |
| ISS-11 | Medium | `HangfireTemplate\Startup.cs:475` vs `PostingStatsService.cs` | Hangfire schema configured as `"Hangfire"`, queried as `[HangFire]` | Monitoring queries fail on case-sensitive SQL Server collations | Standardize schema casing to `"Hangfire"` across all SQL queries |
| ISS-12 | Medium | `HangfireTemplate\Services\TenXLogger.cs:472` | Synchronous `TryPersistDbLog` opens a `SqlConnection` per log entry inside `lock (_writeLock)` | Severe throughput bottleneck under load or remote SQL latency | Batch DB log inserts asynchronously outside `_writeLock` |
| ISS-13 | Medium | `Deploy\Set-IISAlwaysRunning.ps1:144` | `recycling.disallowOverlappedRotation = $false` | Two `w3wp.exe` instances run concurrently during IIS AppPool recycles | Set `disallowOverlappedRotation = $true` to prevent duplicate workers during recycles |
| ISS-14 | Medium | `HangfireTemplate\Services\APINVOICE_SYNC.cs:906,940,1496,1560,4247` | `.GetAwaiter().GetResult()` sync-over-async calls and unredacted auth error body/header logging | Thread-pool starvation risk; potential token/header leakage in logs | Use `async`/`await` or synchronous file I/O; redact HTTP headers/bodies before logging |
| ISS-15 | Low | `HangfireTemplate\Web.config:45,60,87` | Conflicting cron keys (`Sync:ApSyncCron` vs `APInvoiceSyncSchedule`) and `<compilation debug="true">` | Confusion over active schedule; suboptimal JIT/memory in production | Consolidate to a single cron key and ensure `debug="false"` in production `Web.config` |
| ISS-16 | Low | `SqlConnTest\SqlConnTest.csproj` | Unreferenced diagnostic project in repo root outside `HangfireTemplate.slnx` | Dead/untracked code in repository | Either add to `.slnx` or archive/remove |
