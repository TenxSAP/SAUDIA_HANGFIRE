<#
.SYNOPSIS
    Validates a published HangfireTemplate folder, backs up the target IIS folder, stops the AppPool,
    copies the CONTENTS of -Source into -Target (including Web.config and tenants.config),
    starts the AppPool, and prints a summary. Never writes outside -Target and -BackupRoot.
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [Parameter(Mandatory = $true)]
    [string]$Source,
    [string]$Target = "C:\inetpub\wwwroot\HANGFIRE",
    [string]$BackupRoot = "C:\Backups\HANGFIRE",
    [string]$SiteName = "Default Web Site",
    [string]$AppPoolName = ""
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $Source -PathType Container)) {
    throw "Source publish folder not found: $Source"
}

$srcWebCfg = Join-Path $Source "Web.config"
if (-not (Test-Path -LiteralPath $srcWebCfg -PathType Leaf)) {
    throw "Source Web.config not found at root: $srcWebCfg"
}

Write-Host "[1/5] Validating source publish folder: $Source" -ForegroundColor Cyan
[xml]$xml = Get-Content -LiteralPath $srcWebCfg -Raw

$initAdds = @($xml.SelectNodes('//system.webServer/applicationInitialization/add'))
if ($initAdds.Count -gt 1) {
    throw "Source Web.config has $($initAdds.Count) <add> entries under applicationInitialization."
}
$initSeen = @{}
foreach ($a in $initAdds) {
    $k = [string]$a.GetAttribute('initializationPage')
    if ($initSeen.ContainsKey($k)) { throw "Duplicate initializationPage '$k' in $srcWebCfg" }
    $initSeen[$k] = $true
}

$csAdds = @($xml.SelectNodes('//connectionStrings/add'))
$csSeen = @{}
foreach ($c in $csAdds) {
    $cn = [string]$c.GetAttribute('name')
    if ($csSeen.ContainsKey($cn)) { throw "Duplicate connectionString name '$cn' in $srcWebCfg" }
    $csSeen[$cn] = $true
}

$nestedWebs = @(Get-ChildItem -LiteralPath $Source -Recurse -Filter "Web.config" | Where-Object {
    $_.FullName -ne $srcWebCfg -and $_.FullName -notmatch '[\\/]Views[\\/]Web\.config$'
})
if ($nestedWebs.Count -gt 0) {
    throw "Nested Web.config found in source: $($nestedWebs[0].FullName)"
}
Write-Host "  Validation PASSED: XML valid, initEntries=$($initAdds.Count), connStrings=$($csAdds.Count), nestedWebConfigs=0" -ForegroundColor Green

Write-Host "[2/5] Backing up target folder: $Target" -ForegroundColor Cyan
$stamp = Get-Date -Format "yyyyMMdd_HHmmss"
if (Test-Path -LiteralPath $Target) {
    $backupDir = Join-Path $BackupRoot ("HANGFIRE_" + $stamp)
    if ($PSCmdlet.ShouldProcess($backupDir, "Backup $Target")) {
        [void][System.IO.Directory]::CreateDirectory($backupDir)
        Copy-Item -Path (Join-Path $Target "*") -Destination $backupDir -Recurse -Force
        Write-Host "  Backup created: $backupDir" -ForegroundColor Green
    }
} else {
    Write-Host "  Target does not exist yet; skipping backup." -ForegroundColor Yellow
}

Write-Host "[3/5] Stopping IIS AppPool (if present)..." -ForegroundColor Cyan
$resolvedPool = $AppPoolName
$poolStopped = $false
try {
    if (Get-Module -ListAvailable -Name WebAdministration) {
        Import-Module WebAdministration -ErrorAction Stop
        if ([string]::IsNullOrWhiteSpace($resolvedPool)) {
            $app = Get-WebApplication -Site $SiteName -ErrorAction SilentlyContinue | Where-Object { $_.PhysicalPath -eq $Target } | Select-Object -First 1
            if ($app) { $resolvedPool = $app.ApplicationPool }
        }
        if (-not [string]::IsNullOrWhiteSpace($resolvedPool) -and (Test-Path "IIS:\AppPools\$resolvedPool")) {
            if ($PSCmdlet.ShouldProcess($resolvedPool, "Stop IIS AppPool")) {
                if ((Get-WebAppPoolState -Name $resolvedPool).Value -ne 'Stopped') {
                    Stop-WebAppPool -Name $resolvedPool
                    Start-Sleep -Seconds 2
                }
                $poolStopped = $true
                Write-Host "  Stopped AppPool: $resolvedPool" -ForegroundColor Green
            }
        } else {
            Write-Host "  AppPool not resolved or not on IIS host; continuing." -ForegroundColor Yellow
        }
    }
} catch {
    Write-Warning "Could not stop AppPool: $($_.Exception.Message)"
}

Write-Host "[4/5] Copying CONTENTS of $Source into $Target (including Web.config & tenants.config)..." -ForegroundColor Cyan
if (-not (Test-Path -LiteralPath $Target)) {
    if ($PSCmdlet.ShouldProcess($Target, "Create target directory")) {
        [void][System.IO.Directory]::CreateDirectory($Target)
    }
}

$srcFiles = Get-ChildItem -LiteralPath $Source -Recurse -File
$copiedCount = 0
foreach ($f in $srcFiles) {
    $rel = $f.FullName.Substring($Source.TrimEnd('\', '/').Length).TrimStart('\', '/')
    $dstFile = Join-Path $Target $rel
    if ($PSCmdlet.ShouldProcess($dstFile, "Copy $rel")) {
        $dstParent = Split-Path -Parent $dstFile
        if (-not (Test-Path -LiteralPath $dstParent)) {
            [void][System.IO.Directory]::CreateDirectory($dstParent)
        }
        Copy-Item -LiteralPath $f.FullName -Destination $dstFile -Force
    }
    $copiedCount++
}

Write-Host "[5/5] Starting IIS AppPool (if stopped)..." -ForegroundColor Cyan
if ($poolStopped -and -not [string]::IsNullOrWhiteSpace($resolvedPool)) {
    if ($PSCmdlet.ShouldProcess($resolvedPool, "Start IIS AppPool")) {
        Start-WebAppPool -Name $resolvedPool
        Write-Host "  Started AppPool: $resolvedPool" -ForegroundColor Green
    }
}

Write-Host "Summary: $copiedCount file(s) copied/queued from '$Source' into '$Target' (including Web.config and tenants.config)." -ForegroundColor Green
