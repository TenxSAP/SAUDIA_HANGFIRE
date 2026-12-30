<#
.SYNOPSIS
    Safely publishes HangfireTemplate (Release) to a staging temp folder, validates Web.config,
    backs up the target IIS folder, and copies only application binaries and static/view assets.
    NEVER overwrites or deletes Web.config, tenants.config, or App_Data on the server.
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$TargetPath = "C:\inetpub\wwwroot\HANGFIRE",
    [string]$BackupRoot = "C:\Backups\HANGFIRE",
    [string]$MsBuildPath = "C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe",
    [string]$ProjectPath = "",
    [switch]$IncludeConfig
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($ProjectPath)) {
    $repoRoot = Split-Path -Parent $PSScriptRoot
    $ProjectPath = Join-Path $repoRoot "HangfireTemplate\HangfireTemplate.csproj"
}

if (-not (Test-Path -LiteralPath $ProjectPath)) {
    throw "Project file not found: $ProjectPath"
}
if (-not (Test-Path -LiteralPath $MsBuildPath)) {
    throw "MSBuild.exe not found: $MsBuildPath"
}

$stamp = Get-Date -Format "yyyyMMdd_HHmmss"
$stageDir = Join-Path $env:TEMP ("HangfirePublishStage_" + $stamp)
[void][System.IO.Directory]::CreateDirectory($stageDir)

try {
    Write-Host "[1/4] Building Release and publishing to temp staging folder: $stageDir" -ForegroundColor Cyan
    & $MsBuildPath $ProjectPath `
        /t:Build `
        /p:Configuration=Release `
        /p:DeployOnBuild=true `
        /p:PublishProfile=FolderProfile `
        /p:WebPublishMethod=FileSystem `
        /p:PublishUrl="$stageDir\" `
        /p:DeleteExistingFiles=false `
        /v:m /nologo
    if ($LASTEXITCODE -ne 0) {
        throw "MSBuild publish to staging folder failed with exit code $LASTEXITCODE."
    }

    $projDir = Split-Path -Parent $ProjectPath
    $sourceRoot = if (Test-Path -LiteralPath (Join-Path $stageDir "bin")) {
        $stageDir
    } else {
        Join-Path $projDir "obj\Release\Package\PackageTmp"
    }

    Write-Host "[2/4] Verifying staged/transformed Web.config XML & initializationPage..." -ForegroundColor Cyan
    $cfgCandidates = @(
        (Join-Path $sourceRoot "Web.config"),
        (Join-Path $projDir "obj\Release\TransformWebConfig\transformed\Web.config"),
        (Join-Path $projDir "Web.config")
    )
    $checkedAny = $false
    foreach ($cfg in $cfgCandidates) {
        if (Test-Path -LiteralPath $cfg) {
            $checkedAny = $true
            [xml]$xml = Get-Content -LiteralPath $cfg -Raw
            $adds = @($xml.SelectNodes('//system.webServer/applicationInitialization/add'))
            if ($adds.Count -gt 1) {
                throw "Duplicate <add initializationPage> entries ($($adds.Count)) found in $cfg"
            }
            $seen = @{}
            foreach ($a in $adds) {
                $k = [string]$a.GetAttribute('initializationPage')
                if ($seen.ContainsKey($k)) {
                    throw "Duplicate initializationPage key '$k' found in $cfg"
                }
                $seen[$k] = $true
            }
            Write-Host "  OK: $cfg (initializationPage entries=$($adds.Count))" -ForegroundColor Green
        }
    }
    if (-not $checkedAny) {
        throw "No Web.config found to validate."
    }

    Write-Host "[3/4] Backing up target folder: $TargetPath" -ForegroundColor Cyan
    if (Test-Path -LiteralPath $TargetPath) {
        $backupDir = Join-Path $BackupRoot ("HANGFIRE_" + $stamp)
        if ($PSCmdlet.ShouldProcess($backupDir, "Backup $TargetPath")) {
            New-Item -ItemType Directory -Path $backupDir -Force | Out-Null
            Copy-Item -Path (Join-Path $TargetPath "*") -Destination $backupDir -Recurse -Force
            Write-Host "  Backup created: $backupDir" -ForegroundColor Green
        }
    } else {
        Write-Host "  Target folder does not exist yet; skipping backup." -ForegroundColor Yellow
    }

    Write-Host "[4/4] Copying application files (bin, Views, Content, Scripts) to $TargetPath" -ForegroundColor Cyan
    if ($IncludeConfig) {
        Write-Host "  -IncludeConfig specified: Web.config and tenants.config WILL also be copied (after backup)." -ForegroundColor Yellow
    } else {
        Write-Host "  Protected (never touched): Web.config, tenants.config, App_Data\" -ForegroundColor Yellow
    }

    if (-not (Test-Path -LiteralPath $TargetPath)) {
        if ($PSCmdlet.ShouldProcess($TargetPath, "Create target directory")) {
            New-Item -ItemType Directory -Path $TargetPath -Force | Out-Null
        }
    }

    $copiedFiles = 0
    $allowedDirs = @("bin", "Views", "Content", "Scripts")
    foreach ($dirName in $allowedDirs) {
        $srcSub = Join-Path $sourceRoot $dirName
        if (-not (Test-Path -LiteralPath $srcSub)) { continue }
        $dstSub = Join-Path $TargetPath $dirName
        $files = Get-ChildItem -LiteralPath $srcSub -Recurse -File
        foreach ($f in $files) {
            $rel = $f.FullName.Substring($srcSub.Length).TrimStart('\', '/')
            # Extra safety guard: never copy web.config, tenants.config, or App_Data
            if ($rel -match '(?i)^tenants\.config$' -or $rel -match '(?i)^web\.config$' -or $rel -match '(?i)^App_Data[\\/]') {
                continue
            }
            $dstFile = Join-Path $dstSub $rel
            if ($PSCmdlet.ShouldProcess($dstFile, "Copy $dirName\$rel")) {
                $dstParent = Split-Path -Parent $dstFile
                if (-not (Test-Path -LiteralPath $dstParent)) {
                    New-Item -ItemType Directory -Path $dstParent -Force | Out-Null
                }
                Copy-Item -LiteralPath $f.FullName -Destination $dstFile -Force
            }
            $copiedFiles++
        }
    }

    $allowedRootFiles = @("Global.asax", "favicon.ico")
    if ($IncludeConfig) {
        $allowedRootFiles += @("Web.config", "tenants.config")
    }
    foreach ($rf in $allowedRootFiles) {
        $srcFile = Join-Path $sourceRoot $rf
        if (Test-Path -LiteralPath $srcFile) {
            $dstFile = Join-Path $TargetPath $rf
            if ($PSCmdlet.ShouldProcess($dstFile, "Copy $rf")) {
                Copy-Item -LiteralPath $srcFile -Destination $dstFile -Force
            }
            $copiedFiles++
        }
    }

    if ($IncludeConfig) {
        Write-Host "Summary: $copiedFiles file(s) queued/copied (including Web.config and tenants.config; App_Data NOT modified)." -ForegroundColor Green
    } else {
        Write-Host "Summary: $copiedFiles file(s) queued/copied. Server Web.config, tenants.config, and App_Data were NOT modified." -ForegroundColor Green
    }
}
finally {
    if (Test-Path -LiteralPath $stageDir) {
        Remove-Item -LiteralPath $stageDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
