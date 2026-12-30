using System;
using System.Linq;
using HangfireTemplate.Config;
using HangfireTemplate.Models;

namespace HangfireTemplate.Services
{
    /// <summary>
    /// Attendance Import Hangfire module.
    /// Note from source audit: MRPService_v21\AttendanceImport\SBO_AttendanceImport contained the MRP Service
    /// repurposed from an AttendanceImport template (no active attendance import code was present in the source folder).
    /// This service provides the Hangfire job, lock, config, and audit surface ready for the attendance source when supplied.
    /// </summary>
    public static class AttendanceSyncService
    {
        [Hangfire.Queue("scheduled")]
        [Hangfire.DisableConcurrentExecution(timeoutInSeconds: 1800)]
        public static string RunScheduledImport(bool manualTrigger = false)
        {
            if (!manualTrigger && ModuleExecutionTracker.IsModulePaused("ATTENDANCE"))
                return "ATTENDANCE: paused";

            var cfg = CentralConfigProvider.GetActiveConfig();
            var att = cfg?.Attendance ?? new AttendanceSettings();
            if (!manualTrigger && !att.Enabled)
                return "ATTENDANCE: disabled";

            var tenants = TenantRegistry.LoadTenants()?.Where(t => t != null && t.Enabled).ToList();
            string tenantId = tenants != null && tenants.Count > 0 ? tenants[0].Id : "-";
            string companyDb = tenants != null && tenants.Count > 0 ? tenants[0].CompanyDb : "-";
            string execId = $"ATT-{DateTime.UtcNow:yyyyMMddHHmmss}";

            DateTime start = DateTime.UtcNow;
            ModuleExecutionTracker.MarkJobStarted("ATTENDANCE", "Attendance Import", tenantId, execId, 1);

            const string blockerMsg = "Attendance Import source logic was not present in MRPService_v21\\AttendanceImport (project contained MRP Service). Configure/supply source attendance logic before enabling.";
            ModuleExecutionTracker.RecordExecution(new ModuleExecutionRecord
            {
                EntryKind = "JOB",
                Module = "ATTENDANCE",
                JobId = "attendance-import",
                ExecutionId = execId,
                TenantId = tenantId,
                CompanyDb = companyDb,
                DocumentType = "ATTENDANCE",
                DocumentNumber = "-",
                Status = "SKIPPED",
                StartUtc = start,
                EndUtc = DateTime.UtcNow,
                ErrorCategory = ModuleErrorCategory.Configuration.ToString(),
                ErrorDetails = blockerMsg
            });
            ModuleExecutionTracker.MarkJobFinished("ATTENDANCE", false, blockerMsg);
            TenXLogger.Warn("Attendance", execId, tenantId, companyDb, "ATTENDANCE_SOURCE_MISSING", blockerMsg);
            return blockerMsg;
        }
    }
}
