-- ============================================================================
-- LocalSqlAgent V1 Least-Privilege Read-Only Login & User Template
-- Replace <CHANGE_ME_STRONG_PASSWORD> before running!
--
-- TIP: For local dev on Windows, you can also use Integrated Security with a
-- dedicated Windows account, or a SQL login restricted to db_datareader.
-- ============================================================================

USE master;
GO

IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'sqlagent_reader')
BEGIN
    CREATE LOGIN sqlagent_reader
        WITH PASSWORD = N'<CHANGE_ME_STRONG_PASSWORD>',
             CHECK_POLICY = ON,
             DEFAULT_DATABASE = SqlAgentLab;
END
GO

USE SqlAgentLab;
GO

IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'sqlagent_reader')
BEGIN
    CREATE USER sqlagent_reader FOR LOGIN sqlagent_reader;
END
GO

ALTER ROLE db_datareader ADD MEMBER sqlagent_reader;
GO

-- Hard defense-in-depth: explicitly deny write & execute privileges
DENY INSERT, UPDATE, DELETE, ALTER, EXECUTE ON SCHEMA::dbo TO sqlagent_reader;
GO

-- Optional: uncomment to ALSO block sensitive columns at the SQL Server layer
-- (mirrors BlockedColumns in config/governance.json)
-- DENY SELECT ON dbo.Employees(Salary, TaxIdLast4, PersonalEmail) TO sqlagent_reader;
-- DENY SELECT ON dbo.Customers(Email, Phone) TO sqlagent_reader;
GO
