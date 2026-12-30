# HangfireTemplate Safe Deployment Guide

## 1. Publish to Folder (Visual Studio or MSBuild)
- `FolderProfile*.pubxml` (`DeleteExistingFiles=true`, `ExcludeApp_Data=false`) includes `Web.config` and `tenants.config` in the publish output.
- `Web.config` contains `<remove name="HanaConnection"/>`, `<remove name="DBEntities"/>`, and `<remove initializationPage="/Home/Health"/>` before each `<add .../>`, preventing IIS inheritance collisions (`500.19` / `0x800700b7` and `"The entry 'DBEntities' has already been added"`).
- Pre-publish target `PrePublishConfigSummary` prints a warning showing `DBEntities` host/database, `UserId` (no password), `Posting:Enabled`, and enabled tenants.
- Post-publish target `ValidatePublishedWebConfig` fails the publish if `Web.config` is malformed XML, has duplicate connection-string names or `initializationPage` entries, or has a nested `Web.config` outside `Views\Web.config`.

## 2. Copy Publish Folder to the Server (`C:\inetpub\wwwroot\HANGFIRE`)
Preview first (`-WhatIf`), then run:
```powershell
.\Deploy\Copy-PublishToServer.ps1 -Source "<publish folder>" -Target "C:\inetpub\wwwroot\HANGFIRE" -WhatIf
.\Deploy\Copy-PublishToServer.ps1 -Source "<publish folder>" -Target "C:\inetpub\wwwroot\HANGFIRE"
```
This validates the source folder, creates a timestamped backup under `C:\Backups\HANGFIRE\`, stops the AppPool, copies all contents (including `Web.config` and `tenants.config`) into `C:\inetpub\wwwroot\HANGFIRE`, and starts the AppPool.

*(Alternative: `.\Deploy\Publish-ToServer.ps1` builds Release and copies only `bin/`, `Views/`, `Content/`, `Scripts/`, `Global.asax`, `favicon.ico`; pass `-IncludeConfig` to also copy `Web.config` and `tenants.config`.)*

## 3. Check the Server
```powershell
.\Deploy\Check-Server.ps1 -SitePath "C:\inetpub\wwwroot\HANGFIRE"
```
Verifies XML validity, duplicates across site/parent/`applicationHost.config`, stray files under `C:\inetpub\wwwroot`, nested `HANGFIRE\HANGFIRE`, `DBEntities` host/database, `tenants.config` hash, deployed DLL build time, AppPool bitness/identity, and HANA/SL TCP connectivity.

## 4. Rollback
```powershell
.\Deploy\Rollback.ps1 -TargetPath "C:\inetpub\wwwroot\HANGFIRE" -WhatIf
.\Deploy\Rollback.ps1 -TargetPath "C:\inetpub\wwwroot\HANGFIRE"
```

## Troubleshooting HTTP Error 500.19 (`0x800700b7`) or Duplicate `DBEntities`
1. Run `.\Deploy\Check-Server.ps1 -SitePath "C:\inetpub\wwwroot\HANGFIRE"` to locate whether the duplicate comes from `C:\inetpub\wwwroot\web.config`, `applicationHost.config`, or a nested folder.
2. Ensure `C:\inetpub\wwwroot\HANGFIRE\Web.config` has `<remove name="HanaConnection"/>`, `<remove name="DBEntities"/>`, and `<remove initializationPage="/Home/Health"/>` before their `<add>` entries.
3. Recycle the IIS Application Pool.
