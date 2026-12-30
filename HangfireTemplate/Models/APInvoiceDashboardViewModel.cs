using System;
using System.Collections.Generic;

namespace HangfireTemplate.Models
{
    public class APInvoiceDashboardViewModel
    {
        public string APSyncLogFilePath { get; set; }
        public string APSyncLogFileContent { get; set; }
        public bool IsStopped { get; set; }
        public string ChangedBy { get; set; }
        public DateTime? ChangedAtUtc { get; set; }
        public bool IsLocalRequest { get; set; }
        public bool TenantLimitExceeded { get; set; }
        public int ConfiguredEnabledTenantCount { get; set; }
        public int MaxTenants { get; set; }
        public List<TenantStatusRowViewModel> Tenants { get; set; } = new List<TenantStatusRowViewModel>();
    }
}
