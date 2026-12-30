<#
.SYNOPSIS
    Restores the latest timestamped backup created by Publish-ToServer.ps1.
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$TargetPath = "C:\inetpub\wwwroot\HANGFIRE",
    [string]$BackupRoot = "C:\Backups\HANGFIRE"
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $BackupRoot)) {
    throw "Backup root folder not found: $BackupRoot"
}

$latest = Get-ChildItem -LiteralPath $BackupRoot -Directory | Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $latest) {
    throw "No backup folders found under $BackupRoot"
}

Write-Host "Latest backup: $($latest.FullName) (Created: $($latest.LastWriteTime))" -ForegroundColor Cyan
if ($PSCmdlet.ShouldProcess($TargetPath, "Restore from $($latest.FullName)")) {
    if (-not (Test-Path -LiteralPath $TargetPath)) {
        New-Item -ItemType Directory -Path $TargetPath -Force | Out-Null
    }
    Copy-Item -Path (Join-Path $latest.FullName "*") -Destination $TargetPath -Recurse -Force
    Write-Host "Rollback complete from $($latest.FullName) to $TargetPath." -ForegroundColor Green
}
