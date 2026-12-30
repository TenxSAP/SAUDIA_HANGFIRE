using System;
using System.Collections.Generic;

namespace HangfireTemplate.Models
{
    public sealed class EmailSettingsConfig
    {
        public bool Enabled { get; set; } = false;
        public string GmailAddress { get; set; } = string.Empty;
        public string EncryptedAppPassword { get; set; } = string.Empty;
        public string SenderName { get; set; } = "AP Control Center";
        public bool TestMode { get; set; } = true;
        public string AdminRecipientsCsv { get; set; } = string.Empty;
        public string CcRecipientsCsv { get; set; } = string.Empty;

        public bool NotifyRequestFinished { get; set; } = true;
        public bool NotifyPostingErrors { get; set; } = true;
        public bool NotifyServiceState { get; set; } = true;
        public bool NotifySapUnavailable { get; set; } = true;
        public bool NotifyUncertainLines { get; set; } = true;
        public int ErrorGroupingMinutes { get; set; } = 10;
        public int NotRunningWaitMinutes { get; set; } = 15;

        // Automatic Workers settings
        public bool AutoWorkersEnabled { get; set; } = true;
        public int AutoWorkersPendingThreshold { get; set; } = 50;
        public int AutoWorkersAvgLinesThreshold { get; set; } = 5;

        // Per-template Subject & Intro overrides (keyed by canonical template type)
        public Dictionary<string, EmailTemplateOverride> TemplateOverrides { get; set; } = new Dictionary<string, EmailTemplateOverride>(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class EmailTemplateOverride
    {
        public string Subject { get; set; } = string.Empty;
        public string IntroText { get; set; } = string.Empty;
    }

    public sealed class EmailHistoryEntry
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N").Substring(0, 12);
        public string TimestampUtc { get; set; } = DateTime.UtcNow.ToString("O");
        public string Recipients { get; set; } = string.Empty;
        public string Cc { get; set; } = string.Empty;
        public string Subject { get; set; } = string.Empty;
        public string Mode { get; set; } = "Test"; // Test | Real
        public string Status { get; set; } = "Sent"; // Sent | Failed | Skipped (Test Mode)
        public string Error { get; set; } = string.Empty;
        public string TemplateType { get; set; } = string.Empty;
        public string HtmlBody { get; set; } = string.Empty;
        public string PlainBody { get; set; } = string.Empty;
    }

    public sealed class EmailFailedLineInfo
    {
        public int LineId { get; set; }
        public int SrcDocEntry { get; set; }
        public string ErrCode { get; set; } = string.Empty;
        public string ErrMsg { get; set; } = string.Empty;
        public bool IsUncertain { get; set; }
    }
}
