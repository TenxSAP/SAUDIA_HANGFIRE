-- ============================================================================
-- Reviewed Cleanup Script: Drop Obsolete Hangfire Template Demo Tables
-- Target Server: Microsoft SQL Server (DBEntities / HangfireTest)
-- Note: Do NOT drop [HangFire].* storage tables or application sync tables.
--       Run manually only after verifying no external reporting uses Customers/Orders.
-- ============================================================================

IF OBJECT_ID(N'[dbo].[Orders]', N'U') IS NOT NULL
BEGIN
    DROP TABLE [dbo].[Orders];
    PRINT 'Dropped obsolete template table [dbo].[Orders].';
END

IF OBJECT_ID(N'[dbo].[Customers]', N'U') IS NOT NULL
BEGIN
    DROP TABLE [dbo].[Customers];
    PRINT 'Dropped obsolete template table [dbo].[Customers].';
END
GO
