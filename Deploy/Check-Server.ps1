<#
.SYNOPSIS
    Read-only health and configuration verification script to run on the IIS server.
    Checks Web.config XML, duplicates of DBEntities/HanaConnection/initializationPage across
    site web.config, parent C:\inetpub\wwwroot\web.config, and applicationHost.config,
    stray files under C:\inetpub\wwwroot, nested HANGFIRE\HANGFIRE, DBEntities host/database
    (no secrets), tenants.config hash, deployed DLL build time, and TCP to HANA/SL.
#>
param(
    [string]$SitePath = "C:\inetpub\wwwroot\HANGFIRE",
    [string]$ParentWebConfig = "C:\inetpub\wwwroot\web.config",
    [string]$AppHostConfig = "$env:windir\System32\inetsrv\config\applicationHost.config",
    [string]$SiteName = "Default Web Site",
    [string]$AppPoolName = ""
)

$ErrorActionPreference = 'Continue'

function Report-Item {
    param([string]$Name, [bool]$Pass, [string]$Detail)
    $tag = if ($Pass) { "PASS" } else { "FAIL" }
    $color = if ($Pass) { "Green" } else { "Red" }
    Write-Host ("[{0}] {1}: {2}" -f $tag, $Name, $Detail) -ForegroundColor $color
}

Write-Host "=== Hangfire Server Check ($SitePath) ===" -ForegroundColor Cyan

# 1. Check Web.config XML, initializationPage, DBEntities, HanaConnection across site/parent/applicationHost
$configs = @(
    @{ Label = "Site Web.config"; Path = (Join-Path $SitePath "Web.config"); Required = $true },
    @{ Label = "Parent Web.config"; Path = $ParentWebConfig; Required = $false },
    @{ Label = "applicationHost.config"; Path = $AppHostConfig; Required = $false }
)
$initHits = @()
$dbHits = @()
$hanaHits = @()

foreach ($c in $configs) {
    if (-not (Test-Path -LiteralPath $c.Path)) {
        if ($c.Required) {
            Report-Item $c.Label $false "Missing at $($c.Path)"
        } else {
            Report-Item $c.Label $true "Not present (OK)"
        }
        continue
    }
    try {
        [xml]$xml = Get-Content -LiteralPath $c.Path -Raw
        $adds = @($xml.SelectNodes('//system.webServer/applicationInitialization/add'))
        $rems = @($xml.SelectNodes('//system.webServer/applicationInitialization/remove'))
        $csAdds = @($xml.SelectNodes('//connectionStrings/add'))
        $csRems = @($xml.SelectNodes('//connectionStrings/remove'))
        $dbCount = @($csAdds | Where-Object { $_.GetAttribute('name') -eq 'DBEntities' }).Count
        $hanaCount = @($csAdds | Where-Object { $_.GetAttribute('name') -eq 'HanaConnection' }).Count
        if ($adds.Count -gt 0) { $initHits += "$($c.Label):add=$($adds.Count),rem=$($rems.Count)" }
        if ($dbCount -gt 0) { $dbHits += "$($c.Label):add=$dbCount,rem=$(@($csRems | Where-Object { $_.GetAttribute('name') -eq 'DBEntities' }).Count)" }
        if ($hanaCount -gt 0) { $hanaHits += "$($c.Label):add=$hanaCount,rem=$(@($csRems | Where-Object { $_.GetAttribute('name') -eq 'HanaConnection' }).Count)" }
        $ok = ($adds.Count -le 1 -and $dbCount -le 1 -and $hanaCount -le 1)
        Report-Item "$($c.Label) XML" $ok "Valid XML; initPage=$($adds.Count) (rem=$($rems.Count)), DBEntities=$dbCount, HanaConnection=$hanaCount"
    } catch {
        Report-Item "$($c.Label) XML" $false "Invalid XML or unreadable: $($_.Exception.Message)"
    }
}

Report-Item "Cross-file initializationPage" ($initHits.Count -le 1 -or ($initHits -join '; ') -match 'rem=1') ($initHits -join ' | ')
Report-Item "Cross-file DBEntities" ($dbHits.Count -le 1 -or ($dbHits -join '; ') -match 'rem=1') ($dbHits -join ' | ')
Report-Item "Cross-file HanaConnection" ($hanaHits.Count -le 1 -or ($hanaHits -join '; ') -match 'rem=1') ($hanaHits -join ' | ')

# 2. Nested HANGFIRE\HANGFIRE & stray files under C:\inetpub\wwwroot
$nestedDir = Join-Path $SitePath "HANGFIRE"
Report-Item "Nested HANGFIRE\HANGFIRE" (-not (Test-Path -LiteralPath $nestedDir)) $(if (Test-Path -LiteralPath $nestedDir) { "FOUND nested folder: $nestedDir" } else { "None" })

if (Test-Path -LiteralPath $SitePath) {
    $nestedWebs = @(Get-ChildItem -LiteralPath $SitePath -Recurse -Filter "Web.config" | Where-Object {
        $_.FullName -ne (Join-Path $SitePath "Web.config") -and $_.FullName -notmatch '[\\/]Views[\\/]Web\.config$'
    })
    Report-Item "Nested Web.config in Site" ($nestedWebs.Count -eq 0) $(if ($nestedWebs.Count -eq 0) { "None (only root + Views\Web.config)" } else { ($nestedWebs.FullName -join ', ') })
}

$wwwroot = Split-Path -Parent $SitePath
if (Test-Path -LiteralPath $wwwroot) {
    $stray = @(Get-ChildItem -LiteralPath $wwwroot -File | Where-Object { $_.Name -match '(?i)web\.config|\.bak$|\.tmp$' })
    Report-Item "Stray files in $wwwroot" ($stray.Count -eq 0) $(if ($stray.Count -eq 0) { "None" } else { ($stray.Name -join ', ') })
}

# 3. Posting flags & DBEntities (no secrets)
$siteWebCfg = Join-Path $SitePath "Web.config"
if (Test-Path -LiteralPath $siteWebCfg) {
    try {
        [xml]$wxml = Get-Content -LiteralPath $siteWebCfg -Raw
        $pEnabled = ($wxml.configuration.appSettings.add | Where-Object { $_.key -eq 'Posting:Enabled' }).value
        $pDryRun = ($wxml.configuration.appSettings.add | Where-Object { $_.key -eq 'Posting:DryRun' }).value
        Report-Item "Posting Flags" $true "Posting:Enabled=$pEnabled, Posting:DryRun=$pDryRun"

        $dbCs = ($wxml.configuration.connectionStrings.add | Where-Object { $_.name -eq 'DBEntities' }).connectionString
        $srv = ([regex]::Match([string]$dbCs, '(?i)(?:Server|Data Source)\s*=\s*([^;]+)')).Groups[1].Value
        $db = ([regex]::Match([string]$dbCs, '(?i)(?:Database|Initial Catalog)\s*=\s*([^;]+)')).Groups[1].Value
        $uid = ([regex]::Match([string]$dbCs, '(?i)(?:User Id|UID|User)\s*=\s*([^;]+)')).Groups[1].Value
        Report-Item "DBEntities Config" (-not [string]::IsNullOrWhiteSpace($srv)) "Host=$srv, Database=$db, UserId=$uid"
    } catch {
        Report-Item "Web.config Parse" $false $_.Exception.Message
    }
}

# 4. tenants.config path & hash + HANA/SL Test-NetConnection
$tenantsPath = Join-Path $SitePath "tenants.config"
if (Test-Path -LiteralPath $tenantsPath) {
    $hash = (Get-FileHash -LiteralPath $tenantsPath -Algorithm SHA256).Hash.Substring(0, 12)
    Report-Item "tenants.config" $true "Path=$tenantsPath, Hash=$hash"
    try {
        [xml]$txml = Get-Content -LiteralPath $tenantsPath -Raw
        foreach ($t in $txml.tenants.tenant) {
            if ($t.enabled -ne 'true') { continue }
            $hc = [string]$t.hanaConnection
            $hSrv = ([regex]::Match($hc, '(?i)(?:SERVERNODE|Server)\s*=\s*([^;]+)')).Groups[1].Value
            if ($hSrv -match '^([^:]+):(\d+)$') {
                $hHost = $Matches[1]; $hPort = [int]$Matches[2]
                $res = Test-NetConnection -ComputerName $hHost -Port $hPort -WarningAction SilentlyContinue
                Report-Item "HANA TCP ($($t.id) $hHost`:$hPort)" ([bool]$res.TcpTestSucceeded) "TcpTestSucceeded=$($res.TcpTestSucceeded)"
            }
            $slUrl = [string]$t.serviceLayerUrl
            if ($slUrl) {
                $uri = [Uri]$slUrl
                $resSl = Test-NetConnection -ComputerName $uri.Host -Port $uri.Port -WarningAction SilentlyContinue
                Report-Item "SL TCP ($($t.id) $($uri.Host):$($uri.Port))" ([bool]$resSl.TcpTestSucceeded) "TcpTestSucceeded=$($resSl.TcpTestSucceeded)"
            }
        }
    } catch {
        Report-Item "tenants.config Parse" $false $_.Exception.Message
    }
} else {
    Report-Item "tenants.config" $false "Missing at $tenantsPath"
}

# 5. Deployed DLL version & build time
$dllPath = Join-Path $SitePath "bin\HangfireTemplate.dll"
if (Test-Path -LiteralPath $dllPath) {
    $fi = Get-Item -LiteralPath $dllPath
    $ver = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($dllPath).FileVersion
    Report-Item "Deployed DLL" $true "Ver=$ver, LastWrite=$($fi.LastWriteTime.ToString('yyyy-MM-dd HH:mm:ss'))"
} else {
    Report-Item "Deployed DLL" $false "Missing $dllPath"
}

# 6. AppPool identity & 32/64-bit
try {
    Import-Module WebAdministration -ErrorAction Stop
    $pool = $AppPoolName
    if ([string]::IsNullOrWhiteSpace($pool)) {
        $app = Get-WebApplication -Site $SiteName | Where-Object { $_.PhysicalPath -eq $SitePath } | Select-Object -First 1
        if ($app) { $pool = $app.ApplicationPool }
    }
    if ($pool) {
        $ap = Get-Item "IIS:\AppPools\$pool"
        $idType = $ap.processModel.identityType
        $idUser = if ($idType -eq 'SpecificUser') { $ap.processModel.userName } else { $idType }
        $bitness = if ($ap.enable32BitAppOnWin64) { "32-bit" } else { "64-bit" }
        Report-Item "AppPool ($pool)" (-not $ap.enable32BitAppOnWin64) "Identity=$idUser, Bitness=$bitness"
    } else {
        Report-Item "AppPool" $false "Could not resolve AppPool for $SitePath"
    }
} catch {
    Report-Item "AppPool" $false "WebAdministration unavailable or insufficient permissions: $($_.Exception.Message)"
}
