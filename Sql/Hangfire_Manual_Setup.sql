-- Hangfire_Manual_Setup.sql
-- Manual fallback script for HangfireTemplate SQL Server storage & sync-control tables.
-- Safe to run multiple times (idempotent). Contains no passwords or secrets.

/*
===============================================================================
DBA PERMISSIONS (Uncomment and replace <APP_DB_USER> with the SQL database user)
===============================================================================
-- Option A (Least privilege for Hangfire auto-schema + sync-control):
GRANT CREATE TABLE TO [<APP_DB_USER>];
GRANT ALTER ON SCHEMA::[Hangfire] TO [<APP_DB_USER>];
GRANT CONTROL ON SCHEMA::[Hangfire] TO [<APP_DB_USER>];

-- Option B (Standard role membership):
ALTER ROLE [db_owner] ADD MEMBER [<APP_DB_USER>];
===============================================================================
*/

IF SCHEMA_ID(N'Hangfire') IS NULL
BEGIN
    EXEC(N'CREATE SCHEMA [Hangfire]');
END;
GO

IF OBJECT_ID(N'[Hangfire].[TNX_SyncControl]', N'U') IS NULL
BEGIN
    CREATE TABLE [Hangfire].[TNX_SyncControl] (
        [Id] INT NOT NULL PRIMARY KEY,
        [IsPaused] BIT NOT NULL CONSTRAINT [DF_TNX_SyncControl_IsPaused] DEFAULT (0),
        [ChangedBy] NVARCHAR(100) NULL,
        [ChangedAtUtc] DATETIME2(7) NOT NULL CONSTRAINT [DF_TNX_SyncControl_ChangedAtUtc] DEFAULT (SYSUTCDATETIME()),
        [Note] NVARCHAR(254) NULL
    );

    INSERT INTO [Hangfire].[TNX_SyncControl] ([Id], [IsPaused], [ChangedBy], [ChangedAtUtc], [Note])
    VALUES (1, 0, N'System', SYSUTCDATETIME(), N'Initial state: running');
END;
GO

IF OBJECT_ID(N'[Hangfire].[TNX_TenantControl]', N'U') IS NULL
BEGIN
    CREATE TABLE [Hangfire].[TNX_TenantControl] (
        [TenantId] NVARCHAR(50) NOT NULL PRIMARY KEY,
        [IsPaused] BIT NOT NULL CONSTRAINT [DF_TNX_TenantControl_IsPaused] DEFAULT (0),
        [ChangedBy] NVARCHAR(100) NULL,
        [ChangedAtUtc] DATETIME2(7) NOT NULL CONSTRAINT [DF_TNX_TenantControl_ChangedAtUtc] DEFAULT (SYSUTCDATETIME()),
        [Note] NVARCHAR(254) NULL
    );
END;
GO

-- Verification query: list all Hangfire schema tables
SELECT s.name AS [SchemaName], t.name AS [TableName]
FROM sys.tables t
JOIN sys.schemas s ON s.schema_id = t.schema_id
WHERE s.name = N'Hangfire'
ORDER BY t.name;
GO
