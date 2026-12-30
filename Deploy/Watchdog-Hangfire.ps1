<#
.SYNOPSIS
    Health watchdog script for Hangfire IIS Application Pool.

.DESCRIPTION
    Probes the /Home/Heartbeat endpoint. If unhealthy (HTTP 503 or unreachable),
    recycles the application pool to restore background sync operations.
    Enforces a strict throttle cap (maximum 3 recycles per hour) to prevent thrashing.
    Logs actions to Windows Application Event Log and C:\10XLogs\Watchdog.log.

.PARAMETER AppUrl
    The health endpoint URL (Default: "http://localhost/Home/Heartbeat").

.PARAMETER AppPoolName
    The IIS Application Pool to recycle on failure (Default: "HangfireAppPool").

.PARAMETER MaxRecyclesPerHour
    Maximum allowed recycles in any rolling 60-minute window (Default: 3).

.PARAMETER LogFile
    Log file path for watchdog actions (Default: "C:\10XLogs\Watchdog.log").

.EXAMPLE
    .\Watchdog-Hangfire.ps1 -WhatIf
#>

[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$AppUrl = "http://localhost/Home/Heartbeat",
    [string]$HealthUrl = "http://localhost/Home/Health",
    [string]$AppPoolName = "HangfireAppPool",
    [int]$MaxRecyclesPerHour = 3,
    [string]$LogFile = "C:\10XLogs\Watchdog.log",
    [string]$GmailUser = "",
    [string]$AdminEmailsCsv = "",
    [string]$EncryptedPasswordFile = "C:\10XLogs\WatchdogSmtp.key"
)

$ErrorActionPreference = "Continue"

function Write-WatchdogLog {
    param([string]$Level, [string]$Message)
    $ts = (Get-Date).ToString("yyyy-MM-dd HH:mm:ss")
    $line = "[$ts] [$Level] $Message"
    Write-Host $line

    try {
        $logDir = [System.IO.Path]::GetDirectoryName($LogFile)
        if (-not (Test-Path $logDir)) {
            New-Item -ItemType Directory -Path $logDir -Force | Out-Null
        }
        Add-Content -Path $LogFile -Value $line -Force
    } catch { }

    # Also log WARNING/ERROR to Windows Event Log
    if ($Level -in @("WARN", "ERROR")) {
        try {
            if (-not [System.Diagnostics.EventLog]::SourceExists("HangfireWatchdog")) {
                # Requires admin elevation on first registration
                [System.Diagnostics.EventLog]::CreateEventSource("HangfireWatchdog", "Application")
            }
            $entryType = if ($Level -eq "ERROR") { [System.Diagnostics.EventLogEntryType]::Error } else { [System.Diagnostics.EventLogEntryType]::Warning }
            [System.Diagnostics.EventLog]::WriteEntry("HangfireWatchdog", $Message, $entryType, 1001)
        } catch { }
    }
}

$stateFile = [System.IO.Path]::Combine([System.IO.Path]::GetDirectoryName($LogFile), "WatchdogState.json")

function Get-RecentRecycles {
    if (-not (Test-Path $stateFile)) { return @() }
    try {
        $json = Get-Content -Path $stateFile -Raw | ConvertFrom-Json
        $cutoff = (Get-Date).ToUniversalTime().AddHours(-1)
        $valid = @($json.Recycles | Where-Object { [DateTime]$_ -gt $cutoff })
        return $valid
    } catch {
        return @()
    }
}

function Record-Recycle {
    $recent = Get-RecentRecycles
    $recent += (Get-Date).ToUniversalTime().ToString("o")
    $payload = [PSCustomObject]@{ Recycles = $recent }
    try {
        $payload | ConvertTo-Json | Set-Content -Path $stateFile -Force
    } catch { }
}

Write-WatchdogLog "INFO" "Probing heartbeat endpoint: $AppUrl"

$responseCode = 0
$responseBody = ""
$isHealthy = $false

try {
    $request = [System.Net.HttpWebRequest]::Create($AppUrl)
    $request.Timeout = 10000 # 10 second timeout
    $request.Method = "GET"

    using ($resp = [System.Net.HttpWebResponse]$request.GetResponse()) {
        $responseCode = [int]$resp.StatusCode
        using ($sr = New-Object System.IO.StreamReader($resp.GetResponseStream())) {
            $responseBody = $sr.ReadToEnd()
        }
        if ($responseCode -eq 200) {
            $isHealthy = $true
        }
    }
} catch [System.Net.WebException] {
    if ($_.Exception.Response) {
        $responseCode = [int]$_.Exception.Response.StatusCode
        using ($sr = New-Object System.IO.StreamReader($_.Exception.Response.GetResponseStream())) {
            $responseBody = $sr.ReadToEnd()
        }
    } else {
        $responseBody = $_.Exception.Message
    }
} catch {
    $responseBody = $_.Exception.Message
}

if ($isHealthy) {
    Write-WatchdogLog "INFO" "Heartbeat OK (HTTP 200). System is operating normally."
}

# Check /Home/Health for serviceState=Stopped with waiting > 0 or unreachable, and send 1 alert per outage / 1 on recovery
$alertStateFile = [System.IO.Path]::Combine([System.IO.Path]::GetDirectoryName($LogFile), "WatchdogAlertState.json")
$outageActive = $false
if (Test-Path $alertStateFile) {
    try { $outageActive = [bool](Get-Content $alertStateFile -Raw | ConvertFrom-Json).OutageActive } catch { }
}

$healthOk = $false
$healthReason = ""
try {
    $hReq = [System.Net.HttpWebRequest]::Create($HealthUrl)
    $hReq.Timeout = 10000
    using ($hResp = [System.Net.HttpWebResponse]$hReq.GetResponse()) {
        using ($hsr = New-Object System.IO.StreamReader($hResp.GetResponseStream())) {
            $hBody = $hsr.ReadToEnd()
        }
        if ([int]$hResp.StatusCode -eq 200) {
            if ($hBody -match 'serviceState=Stopped' -and $hBody -match 'waiting=([1-9]\d*)') {
                $healthReason = "Service is Stopped with $($Matches[1]) waiting document(s)."
            } else {
                $healthOk = $true
            }
        } else {
            $healthReason = "Health URL returned HTTP $([int]$hResp.StatusCode)."
        }
    }
} catch {
    $healthReason = "Application unreachable at ${HealthUrl}: $($_.Exception.Message)"
}

function Send-WatchdogMail {
    param([string]$Subject, [string]$Body)
    if ([string]::IsNullOrWhiteSpace($GmailUser) -or [string]::IsNullOrWhiteSpace($AdminEmailsCsv) -or -not (Test-Path $EncryptedPasswordFile)) { return }
    try {
        Add-Type -AssemblyName System.Security -ErrorAction SilentlyContinue
        $entropy = [System.Text.Encoding]::UTF8.GetBytes("HangfireTemplate-Smtp-LocalMachine-v1")
        $encBytes = [Convert]::FromBase64String((Get-Content $EncryptedPasswordFile -Raw).Trim())
        $plainBytes = [System.Security.Cryptography.ProtectedData]::Unprotect($encBytes, $entropy, [System.Security.Cryptography.DataProtectionScope]::LocalMachine)
        $pwd = [System.Text.Encoding]::UTF8.GetString($plainBytes)
        $msg = New-Object System.Net.Mail.MailMessage
        $msg.From = New-Object System.Net.Mail.MailAddress($GmailUser, "Hangfire Watchdog")
        foreach ($a in ($AdminEmailsCsv -split '[,;]')) { if ($a.Trim()) { $msg.To.Add($a.Trim()) } }
        $msg.Subject = $Subject
        $msg.Body = $Body
        $smtp = New-Object System.Net.Mail.SmtpClient("smtp.gmail.com", 587)
        $smtp.EnableSsl = $true
        $smtp.Credentials = New-Object System.Net.NetworkCredential($GmailUser, $pwd)
        $smtp.Send($msg)
        Write-WatchdogLog "INFO" "Watchdog alert email sent: $Subject"
    } catch {
        Write-WatchdogLog "WARN" "Watchdog failed sending email: $($_.Exception.Message)"
    }
}

if (-not $healthOk -and -not $outageActive) {
    Send-WatchdogMail "[ALERT] Hangfire AP Posting Down / Stopped" $healthReason
    @{ OutageActive = $true; ChangedUtc = (Get-Date).ToUniversalTime().ToString("o") } | ConvertTo-Json | Set-Content -Path $alertStateFile -Force
} elseif ($healthOk -and $outageActive) {
    Send-WatchdogMail "[RECOVERED] Hangfire AP Posting Healthy" "Application at $HealthUrl is healthy again."
    @{ OutageActive = $false; ChangedUtc = (Get-Date).ToUniversalTime().ToString("o") } | ConvertTo-Json | Set-Content -Path $alertStateFile -Force
}

if ($isHealthy) { return }

# Unhealthy detected
Write-WatchdogLog "WARN" "Heartbeat FAILED (HTTP $responseCode). Response: $responseBody"

$recentRecycles = Get-RecentRecycles
if ($recentRecycles.Count -ge $MaxRecyclesPerHour) {
    Write-WatchdogLog "ERROR" "Watchdog throttle triggered: AppPool '$AppPoolName' already recycled $($recentRecycles.Count) times in the past hour (max allowed: $MaxRecyclesPerHour). Suppressing recycle to prevent thrashing. Manual investigation required."
    return
}

if ($PSCmdlet.ShouldProcess("AppPool '$AppPoolName'", "Start or recycle due to failing heartbeat (HTTP $responseCode)")) {
    Import-Module WebAdministration -ErrorAction SilentlyContinue
    try {
        $poolState = (Get-WebAppPoolState -Name $AppPoolName -ErrorAction SilentlyContinue).Value
        if ($poolState -eq "Stopped") {
            Start-WebAppPool -Name $AppPoolName
            Write-WatchdogLog "WARN" "AppPool '$AppPoolName' was Stopped; started it."
        } else {
            Restart-WebAppPool -Name $AppPoolName
            Write-WatchdogLog "WARN" "Successfully recycled AppPool '$AppPoolName' (previous state: $poolState)."
        }

        Record-Recycle
        Write-WatchdogLog "WARN" "Recovery action completed for '$AppPoolName' due to unhealthy heartbeat (HTTP $responseCode). Total recoveries in past hour: $($recentRecycles.Count + 1)/$MaxRecyclesPerHour"

        # Warm up application endpoint so Hangfire BackgroundJobServer initializes immediately even if preloadEnabled=false
        Start-Sleep -Seconds 3
        $warmupUrl = $AppUrl -replace '/Home/Heartbeat$', '/Home/Health'
        try {
            $warmReq = [System.Net.HttpWebRequest]::Create($warmupUrl)
            $warmReq.Timeout = 15000
            $warmReq.Method = "GET"
            using ($warmResp = [System.Net.HttpWebResponse]$warmReq.GetResponse()) {
                Write-WatchdogLog "INFO" "Warm-up ping to $warmupUrl succeeded (HTTP $([int]$warmResp.StatusCode))."
            }
        } catch {
            Write-WatchdogLog "WARN" "Warm-up ping to $warmupUrl failed: $($_.Exception.Message)"
        }
    } catch {
        Write-WatchdogLog "ERROR" "Failed to start/recycle AppPool '$AppPoolName': $($_.Exception.Message)"
    }
}
