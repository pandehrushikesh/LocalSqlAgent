-- ============================================================================
-- LocalSqlAgent V2 Least-Privilege DML Login & User Template (DmlConfirm Mode)
-- Replace <CHANGE_ME_STRONG_PASSWORD> before running!
--
-- Pair this with ConnectionStrings:SqlServerWrite in appsettings.json while
-- keeping ConnectionStrings:SqlServer on sqlagent_reader (V1 read-only account).
-- ============================================================================

USE master;
GO

IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'sqlagent_writer')
BEGIN
    CREATE LOGIN sqlagent_writer
        WITH PASSWORD = N'<CHANGE_ME_STRONG_PASSWORD>',
             CHECK_POLICY = ON,
             DEFAULT_DATABASE = SqlAgentLab;
END
GO

USE SqlAgentLab;
GO

IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'sqlagent_writer')
BEGIN
    CREATE USER sqlagent_writer FOR LOGIN sqlagent_writer;
END
GO

ALTER ROLE db_datareader ADD MEMBER sqlagent_writer;
ALTER ROLE db_datawriter ADD MEMBER sqlagent_writer;
GO

-- Hard defense-in-depth: explicitly deny DDL, EXECUTE, and ownership changes
DENY ALTER, EXECUTE, CREATE TABLE ON SCHEMA::dbo TO sqlagent_writer;
GO

-- Optional: deny writes on audit/history tables while still allowing SELECT
-- DENY INSERT, UPDATE, DELETE ON dbo.OrderStatusHistory TO sqlagent_writer;
GO
