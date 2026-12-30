using System;
using System.Collections.Generic;

namespace HangfireTemplate.Models
{
    public sealed class EnvironmentConfigDto
    {
        public string EnvKey { get; set; } // Strictly "TEST" or "LIVE"
        public bool IsActive { get; set; }
        public int ConfigVersion { get; set; }
        public int AppliedVersion { get; set; }
        public bool RestartRequired { get; set; }
        public string RestartReason { get; set; }
        public string UpdatedBy { get; set; }
        public DateTime? UpdatedAtUtc { get; set; }

        public DatabaseConnectionSettings Database { get; set; } = new DatabaseConnectionSettings();
        public List<TenantMappingSettings> Tenants { get; set; } = new List<TenantMappingSettings>();
        public HangfireServerSettings HangfireServer { get; set; } = new HangfireServerSettings();
        public WorkerSettings Workers { get; set; } = new WorkerSettings();
        public List<QueueSettings> Queues { get; set; } = new List<QueueSettings>();
        public ApProcessingSettings ApProcessing { get; set; } = new ApProcessingSettings();
        public TaxillaProcessingSettings TaxillaProcessing { get; set; } = new TaxillaProcessingSettings();
        public AuthSettings Authentication { get; set; } = new AuthSettings();
        public ScheduleSettings Scheduling { get; set; } = new ScheduleSettings();
        public RetryRecoverySettings RetryRecovery { get; set; } = new RetryRecoverySettings();
        public LoggingSettings Logging { get; set; } = new LoggingSettings();
        public PerformanceSettings Performance { get; set; } = new PerformanceSettings();
        public NotificationSettings Notifications { get; set; } = new NotificationSettings();
        public SecuritySettings Security { get; set; } = new SecuritySettings();
        public LegacyServiceSettings LegacyService { get; set; } = new LegacyServiceSettings();

        // Migrated Windows Service workloads
        public string BusinessTimeZoneId { get; set; } = "Arab Standard Time";
        public AttendanceSettings Attendance { get; set; } = new AttendanceSettings();
        public CloseDocsSettings CloseDocs { get; set; } = new CloseDocsSettings();
        public BulkPriceSettings BulkPrice { get; set; } = new BulkPriceSettings();
        public MrpSettings Mrp { get; set; } = new MrpSettings();
        public LsPosSettings LsPos { get; set; } = new LsPosSettings();
    }

    public sealed class DatabaseConnectionSettings
    {
        public string ProviderType { get; set; } = "HANA_ODBC_AND_SQLSERVER";
        public string SqlServerHost { get; set; }
        public int SqlServerPort { get; set; } = 1433;
        public string SqlServerDatabase { get; set; }
        public string SqlServerUser { get; set; }
        public string SqlServerPasswordMasked { get; set; }
        public string SqlServerPasswordEncrypted { get; set; }
        public string SqlConnectionStringEncrypted { get; set; }
        public string SqlConnectionStringMasked { get; set; }
        public bool Encrypt { get; set; } = true;
        public bool TrustServerCertificate { get; set; } = true;
        public bool Pooling { get; set; } = true;
        public int MinPoolSize { get; set; } = 1;
        public int MaxPoolSize { get; set; } = 100;
        public int ConnectionTimeoutSeconds { get; set; } = 30;
        public int CommandTimeoutSeconds { get; set; } = 120;
        public bool Enabled { get; set; } = true;
        public DateTime? LastSuccessUtc { get; set; }
        public DateTime? LastFailureUtc { get; set; }
        public string LastTestResult { get; set; }
        public string LastHanaTestResult { get; set; }
        public string LastSqlTestResult { get; set; }

        // HANA & SAP Service Layer connection per environment (TEST / LIVE)
        public string HanaConnectionString { get; set; }
        public string HanaConnectionMasked { get; set; }
        public string LegacyOdbcCs { get; set; }
        public string LegacyOdbcCsMasked { get; set; }
        public string ServiceLayerUrl { get; set; }
        public string ServiceLayerCompanyDb { get; set; }
        public string ServiceLayerUser { get; set; }
        public string SapPasswordMasked { get; set; }
        public string SapPasswordEncrypted { get; set; }
    }

    public sealed class TenantMappingSettings
    {
        public string TenantId { get; set; }
        public string TenantName { get; set; }
        public string CompanyDb { get; set; }
        public string CompanyName { get; set; }
        public string HanaServer { get; set; }
        public int HanaPort { get; set; } = 30015;
        public string HanaDriver { get; set; } = "HDBODBC32";
        public string HanaUser { get; set; }
        public string HanaPasswordMasked { get; set; }
        public string HanaPasswordEncrypted { get; set; }
        public bool Enabled { get; set; }
        public bool ApInvoiceSyncEnabled { get; set; } = true;
        public bool TaxillaSyncEnabled { get; set; }
        public bool ArSyncEnabled { get; set; }
        public int BatchSize { get; set; } = 50;
        public int LookbackDays { get; set; } = 30;
        public int TimeoutMinutes { get; set; } = 4;
        public string UdoEndpoint { get; set; } = "TNX_INV_UDO";
        public string ChildCollection { get; set; } = "TNX_INV_DTLCollection";
        public string ServiceLayerUrl { get; set; }
        public string SapUser { get; set; }
        public string SapPasswordMasked { get; set; }
        public string SapPasswordEncrypted { get; set; }
        public DateTime? LastSuccessUtc { get; set; }
        public DateTime? LastFailureUtc { get; set; }
        public string ConnectionStatus { get; set; }
    }

    public sealed class HangfireServerSettings
    {
        public bool ServerEnabled { get; set; } = true;
        public int ShutdownTimeoutSeconds { get; set; } = 15;
        public int HeartbeatIntervalSeconds { get; set; } = 60;
        public int ServerCheckIntervalSeconds { get; set; } = 30;
        public int JobExpirationHours { get; set; } = 24;
    }

    public sealed class WorkerSettings
    {
        public int ConfiguredWorkerCount { get; set; } = 4;
        public string QueueAssignment { get; set; } = "default";
    }

    public sealed class QueueSettings
    {
        public string QueueName { get; set; } = "default";
        public string AssignedProcess { get; set; }
        public int Priority { get; set; } = 1;
        public bool Enabled { get; set; } = true;
    }

    public sealed class ApProcessingSettings
    {
        public bool Enabled { get; set; } = true;
        public bool PostingEnabled { get; set; } = false;
        public bool PostingDryRun { get; set; } = false;
        public bool NotifyPerDocument { get; set; } = false;
        public bool PreWarmSessions { get; set; } = true;
        public bool UseHanaJsonProcFast { get; set; } = true;
        public int TriggerTimeMs { get; set; } = 30000;
        public string Queue { get; set; } = "default";
        public int BatchSize { get; set; } = 50;
        public int MaxParallelPostingWorkers { get; set; } = 16;
        public int LoginStaggerMs { get; set; } = 400;
        public int StalePostingRecoveryMinutes { get; set; } = 30;
        public int ServiceLayerTimeoutMs { get; set; } = 240000;
        public bool PostPreferNoContent { get; set; } = false;
        public bool DetailedLogging { get; set; } = true;
    }

    public sealed class TaxillaProcessingSettings
    {
        public bool Enabled { get; set; } = false;
        public string Queue { get; set; } = "default";
        public int BatchSize { get; set; } = 50;
        public int LookbackDays { get; set; } = 30;
        public string AuthType { get; set; } = "OAuth2_ClientCredentials";
        public string BaseUrl { get; set; }
        public string TokenUrl { get; set; }
        public string PostUrl { get; set; }
        public string ClientId { get; set; }
        public string ClientSecretMasked { get; set; }
        public string ClientSecretEncrypted { get; set; }
        public int HttpTimeoutSeconds { get; set; } = 100;
        public int ReadWriteTimeoutSeconds { get; set; } = 300;
        public bool AllowAnyServerCertificate { get; set; } = true;
        public bool DetailedLogging { get; set; } = true;
    }

    public sealed class AuthSettings
    {
        public int TokenValidityMinutes { get; set; } = 25;
        public DateTime? LastApAuthSuccessUtc { get; set; }
        public DateTime? LastApAuthFailUtc { get; set; }
        public DateTime? LastTaxillaAuthSuccessUtc { get; set; }
        public DateTime? LastTaxillaAuthFailUtc { get; set; }
        public string LastAuthTestResult { get; set; }
    }

    public sealed class ScheduleSettings
    {
        public bool ApScheduleEnabled { get; set; } = true;
        public string ApCron { get; set; } = "*/10 * * * *";
        public bool TaxillaScheduleEnabled { get; set; } = false;
        public string TaxillaCron { get; set; } = "*/15 * * * *";
        public bool ArScheduleEnabled { get; set; } = false;
        public string ArCron { get; set; } = "5-59/10 * * * *";
        public string TimeZoneId { get; set; } = "UTC";
    }

    public sealed class RetryRecoverySettings
    {
        public bool AutoRetryEnabled { get; set; } = true;
        public int MaxAttempts { get; set; } = 3;
        public int RetryDelaySeconds { get; set; } = 30;
        public string RetryStrategy { get; set; } = "ExponentialBackoff_NoBlind5xxRetry";
        public bool PreventDuplicatePosting { get; set; } = true;
        public bool ReconcileUncertain5xx { get; set; } = true;
    }

    public sealed class LoggingSettings
    {
        public string LogRoot { get; set; } = @"C:\10XLogs";
        public string LogLevel { get; set; } = "INFO";
        public int MaxFileSizeMB { get; set; } = 20;
        public int RetentionDays { get; set; } = 30;
        public bool DatabaseLoggingEnabled { get; set; } = true;
        public bool LogDuplicateSkipDetail { get; set; } = true;
        public bool MaskSecrets { get; set; } = true;
    }

    public sealed class PerformanceSettings
    {
        public bool TenantLoopEnabled { get; set; } = true;
        public int TenantParallelism { get; set; } = 1;
        public int TenantTimeoutSeconds { get; set; } = 240;
        public int CycleBudgetSeconds { get; set; } = 540;
        public bool TenantStopOnFirstError { get; set; } = false;
        public int HanaCommandTimeoutSeconds { get; set; } = 120;
        public int DashboardRefreshSeconds { get; set; } = 15;
        public int LogPageSize { get; set; } = 200;
    }

    public sealed class NotificationSettings
    {
        public bool SapServiceLayerNotificationsEnabled { get; set; } = true;
        public string DefaultRecipient { get; set; } = "manager";
    }

    public sealed class SecuritySettings
    {
        public bool RequireConfirmationForLive { get; set; } = true;
        public bool MaskAllSecretsInUiAndApi { get; set; } = true;
        public bool AllowReadOnlyViewers { get; set; } = true;
    }

    public sealed class LegacyServiceSettings
    {
        public string Server { get; set; }
        public string ServerType { get; set; } = "9";
        public string DBUserName { get; set; }
        public string DBPasswordMasked { get; set; }
        public string DBPasswordEncrypted { get; set; }
        public string CompanyDB { get; set; }
        public string CompanyUserName { get; set; }
        public string CompanyPasswordMasked { get; set; }
        public string CompanyPasswordEncrypted { get; set; }
    }

    public sealed class ConfigChangeHistoryEntry
    {
        public long HistoryId { get; set; }
        public string Environment { get; set; }
        public string Process { get; set; }
        public string SettingName { get; set; }
        public string OldValueMasked { get; set; }
        public string NewValueMasked { get; set; }
        public string ChangedBy { get; set; }
        public DateTime ChangedAtUtc { get; set; }
        public string ChangeReason { get; set; }
        public int ConfigVersion { get; set; }
        public string ApplicationStatus { get; set; }
        public DateTime? AppliedAtUtc { get; set; }
        public bool RestartRequired { get; set; }
        public string ErrorDetails { get; set; }
    }

    public sealed class AttendanceSettings
    {
        public bool Enabled { get; set; } = false;
        public string CronExpression { get; set; } = "0 */4 * * *";
        public string ImportMethod { get; set; } = "HANA_STAGING";
        public string SourceConnectionMasked { get; set; } = string.Empty;
        public string SourceConnectionEncrypted { get; set; } = string.Empty;
        public int LookbackDays { get; set; } = 1;
        public int BatchSize { get; set; } = 100;
        public bool DuplicateCheckEnabled { get; set; } = true;
        public string EmployeeMappingField { get; set; } = "ExtEmpNo";
        public string BranchMappingMode { get; set; } = "OHEM";
        public string ErrorHandlingMode { get; set; } = "SkipAndLog";
    }

    public sealed class CloseDocsSettings
    {
        public bool GroupEnabled { get; set; } = true;
        public bool PoEnabled { get; set; } = true;
        public string PoTimeHHmm { get; set; } = "05:30";
        public bool PrEnabled { get; set; } = true;
        public string PrTimeHHmm { get; set; } = "05:35";
        public bool StrEnabled { get; set; } = true;
        public string StrTimeHHmm { get; set; } = "05:40";
        public bool EnablePoCloseAlert { get; set; } = true;
        public int PoAlertDaysOffset { get; set; } = -5;
        public int MaxBatchPerRun { get; set; } = 500;
        public bool PreferServiceLayer { get; set; } = true;
    }

    public sealed class BulkPriceSettings
    {
        public bool GroupEnabled { get; set; } = true;
        public bool Enabled { get; set; } = true;
        public int PollIntervalSeconds { get; set; } = 30;
        public int MainPollIntervalSeconds { get; set; } = 30;
        public int MinistryPollIntervalSeconds { get; set; } = 30;
        public int SpecialPollIntervalSeconds { get; set; } = 30;
        public int BatchSize { get; set; } = 15;
        public int MainBatchSize { get; set; } = 15;
        public int MinistryBatchSize { get; set; } = 15;
        public int SpecialBatchSize { get; set; } = 15;
        public int MaxWorkers { get; set; } = 8;
        public bool EnableMainPrices { get; set; } = true;
        public bool EnableMinistryPrices { get; set; } = true;
        public bool EnableSpecialPrices { get; set; } = true;
        public int TimeoutSeconds { get; set; } = 120;
        public int RetryCount { get; set; } = 2;
    }

    public sealed class MrpSettings
    {
        public bool GroupEnabled { get; set; } = true;
        public bool Run1Enabled { get; set; } = true;
        public string Run1TimeHHmm { get; set; } = "06:00";
        public bool Run2Enabled { get; set; } = true;
        public string Run2TimeHHmm { get; set; } = "07:00";
        public int LinesPerDocument { get; set; } = 25;
        public int InTransitLookbackDays { get; set; } = 8;
        public string DefaultSeries { get; set; } = "433";
        public string DefaultEmpId { get; set; } = "12878";
        public string DefaultReqBy { get; set; } = "MRP Service";
        public bool EnablePrDrafts { get; set; } = false;
        public bool WriteSapMrpLog { get; set; } = true;
        public string WarehouseFilterCsv { get; set; } = string.Empty;
        public string ItemGroupFilterCsv { get; set; } = string.Empty;
    }

    public sealed class LsPosSettings
    {
        public bool GroupEnabled { get; set; } = true;
        public bool Enabled { get; set; } = true;
        public bool InvoicesEnabled { get; set; } = true;
        public bool CreditNotesEnabled { get; set; } = true;
        public int PollIntervalSeconds { get; set; } = 30;
        public int InvoicePollIntervalSeconds { get; set; } = 30;
        public int CreditNotePollIntervalSeconds { get; set; } = 30;
        public int BatchSize { get; set; } = 50;
        public int MaxWorkers { get; set; } = 4;
        public int ServiceLayerTimeoutSeconds { get; set; } = 300;
        public string DefaultTaxCode { get; set; } = "X0";
        public bool ReconcileOnTimeout { get; set; } = true;
        public bool PrePostDuplicateCheck { get; set; } = true;
        public int RetryCount { get; set; } = 2;
    }
}
