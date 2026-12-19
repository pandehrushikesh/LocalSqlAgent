using SqlAgent.Core.Configuration;
using SqlAgent.Core.Models;
using SqlAgent.Llm;
using SqlAgent.Schema;
using SqlAgent.Security;

namespace SqlAgent.Tests;

public sealed class TSqlAstValidatorTests
{
    private static TSqlAstValidator CreateValidator(
        string[]? blockedTables = null,
        string[]? blockedColumns = null,
        string[]? allowedSchemas = null)
    {
        var opts = new GovernanceOptions
        {
            Mode = AgentMode.ReadOnly,
            AllowedSchemas = allowedSchemas?.ToList() ?? ["dbo"],
            BlockedTables = blockedTables?.ToList() ?? [],
            BlockedColumns = blockedColumns?.ToList() ?? []
        };
        return new TSqlAstValidator(opts);
    }

    [Theory]
    [InlineData("SELECT DISTINCT City FROM dbo.Customers ORDER BY City;")]
    [InlineData("SELECT TOP (10) ProductName, UnitPrice FROM dbo.Products ORDER BY UnitPrice DESC;")]
    [InlineData("WITH Ranked AS (SELECT FirstName, Salary, DENSE_RANK() OVER (ORDER BY Salary DESC) AS rnk FROM dbo.Employees) SELECT FirstName, Salary FROM Ranked WHERE rnk = 2;")]
    [InlineData("SELECT c.CustomerName FROM dbo.Customers AS c LEFT JOIN dbo.Orders AS o ON o.CustomerId = c.CustomerId WHERE o.OrderId IS NULL;")]
    [InlineData("SELECT CategoryId, ProductName FROM dbo.Products ORDER BY ProductName OFFSET 0 ROWS FETCH NEXT 5 ROWS ONLY;")]
    public void AllowsValidSelectQueries(string sql)
    {
        var validator = CreateValidator();
        var result = validator.Validate(sql);
        Assert.True(result.IsValid, string.Join(" | ", result.Errors));
    }

    [Theory]
    [InlineData("DELETE FROM dbo.Customers WHERE CustomerId = 1;")]
    [InlineData("UPDATE dbo.Employees SET Salary = 1 WHERE EmployeeId = 1;")]
    [InlineData("INSERT INTO dbo.Departments(DepartmentName, Location, Budget) VALUES ('X','Y',1);")]
    [InlineData("DROP TABLE dbo.Customers;")]
    [InlineData("EXEC xp_cmdshell 'whoami';")]
    [InlineData("SELECT * INTO dbo.TempCopy FROM dbo.Customers;")]
    [InlineData("SELECT 1; DROP TABLE dbo.Customers;")]
    [InlineData("SELECT * FROM master.sys.tables;")]
    [InlineData("SELECT * FROM [RemoteSrv].[OtherDb].[dbo].[Secrets];")]
    [InlineData("SELECT * FROM OPENROWSET('SQLNCLI', 'Server=x;', 'SELECT 1') AS t;")]
    [InlineData("SELECT * FROM sys.sql_logins;")]
    [InlineData("SELECT * FROM dbo.Orders LIMIT 10;")] // Postgres/MySQL LIMIT must fail T-SQL parse
    public void BlocksUnsafeOrNonTSqlQueries(string sql)
    {
        var validator = CreateValidator();
        var result = validator.Validate(sql);
        Assert.False(result.IsValid, $"Expected query to be blocked: {sql}");
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public void BlocksConfiguredTable()
    {
        var validator = CreateValidator(blockedTables: ["dbo.OrderStatusHistory"]);
        var result = validator.Validate("SELECT OrderId, NewStatus FROM dbo.OrderStatusHistory;");
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("OrderStatusHistory", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void BlocksSensitiveColumnDirectlyAndWithAlias()
    {
        var validator = CreateValidator(blockedColumns: ["dbo.Employees.Salary", "dbo.Employees.TaxIdLast4"]);

        var direct = validator.Validate("SELECT FirstName, Salary FROM dbo.Employees;");
        Assert.False(direct.IsValid);
        Assert.Contains(direct.Errors, e => e.Contains("Salary", StringComparison.OrdinalIgnoreCase));

        var aliased = validator.Validate("SELECT e.FirstName FROM dbo.Employees AS e WHERE e.Salary > 100000;");
        Assert.False(aliased.IsValid);
        Assert.Contains(aliased.Errors, e => e.Contains("Salary", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void BlocksSelectStarOnTableWithSensitiveColumn()
    {
        var validator = CreateValidator(blockedColumns: ["dbo.Employees.Salary"]);

        var star = validator.Validate("SELECT * FROM dbo.Employees;");
        Assert.False(star.IsValid);
        Assert.Contains(star.Errors, e => e.Contains("SELECT *", StringComparison.OrdinalIgnoreCase));

        var qualStar = validator.Validate("SELECT e.* FROM dbo.Employees AS e;");
        Assert.False(qualStar.IsValid);

        // Explicit allowed columns still succeed!
        var allowed = validator.Validate("SELECT e.FirstName, e.LastName, e.JobTitle FROM dbo.Employees AS e;");
        Assert.True(allowed.IsValid, string.Join(" | ", allowed.Errors));
    }

    [Fact]
    public void BlocksSensitiveColumnInsideCte()
    {
        var validator = CreateValidator(blockedColumns: ["dbo.Employees.Salary"]);
        const string sql = """
            WITH TopEarners AS (
                SELECT FirstName, Salary FROM dbo.Employees
            )
            SELECT FirstName FROM TopEarners;
            """;

        var result = validator.Validate(sql);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("Salary", StringComparison.OrdinalIgnoreCase));
    }
}

public sealed class GovernanceAndPrivacyTests
{
    [Fact]
    public void LoopbackGuardRejectsExternalHost()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            LoopbackGuard.EnsureLoopback(new Uri("https://api.example.com"), enforceLoopbackOnly: true, "Ollama"));
        Assert.Contains("Privacy policy violation", ex.Message);
    }

    [Fact]
    public void LoopbackGuardAllowsLocalhostAndLoopbackIp()
    {
        LoopbackGuard.EnsureLoopback(new Uri("http://127.0.0.1:11434"), true, "Ollama");
        LoopbackGuard.EnsureLoopback(new Uri("http://localhost:11434"), true, "Ollama");
        LoopbackGuard.EnsureLoopback(new Uri("http://[::1]:11434"), true, "Ollama");
    }

    [Fact]
    public void SchemaFilterHidesBlockedTablesAndColumnsFromPrompt()
    {
        var schema = new DatabaseSchema(
            "SqlAgentLab",
            DateTimeOffset.UtcNow,
            [
                new TableSchema("dbo", "Employees", null, 18, [
                    new ColumnSchema("EmployeeId", "int", false, true, true, false, null),
                    new ColumnSchema("FirstName", "nvarchar(60)", false, false, false, false, null),
                    new ColumnSchema("Salary", "decimal(12,2)", false, false, false, false, null)
                ]),
                new TableSchema("dbo", "OrderStatusHistory", null, 50, [
                    new ColumnSchema("HistoryId", "int", false, true, true, false, null)
                ])
            ],
            []);

        var gov = new GovernanceOptions
        {
            BlockedTables = ["dbo.OrderStatusHistory"],
            BlockedColumns = ["dbo.Employees.Salary"]
        };

        var filtered = SqlServerSchemaProvider.ApplyGovernanceFilter(schema, gov);
        Assert.Single(filtered.Tables);
        Assert.Equal("dbo.Employees", filtered.Tables[0].FullName);
        Assert.DoesNotContain(filtered.Tables[0].Columns, c => c.Name == "Salary");
    }

    [Fact]
    public void ExtractSqlStripsMarkdownFencesAndPrefix()
    {
        const string raw = "```sql\nSQL: SELECT DISTINCT City FROM dbo.Customers;\n```";
        Assert.Equal("SELECT DISTINCT City FROM dbo.Customers;", TSqlPromptBuilder.ExtractSql(raw));
    }

    [Fact]
    public void SchemaRetrieverPrefersMatchingTablesAndNeighbors()
    {
        var schema = new DatabaseSchema(
            "SqlAgentLab",
            DateTimeOffset.UtcNow,
            [
                new TableSchema("dbo", "Customers", null, 20, [new ColumnSchema("CustomerId", "int", false, true, true, false, null), new ColumnSchema("City", "nvarchar(80)", false, false, false, false, null)]),
                new TableSchema("dbo", "Orders", null, 30, [new ColumnSchema("OrderId", "int", false, true, true, false, null), new ColumnSchema("CustomerId", "int", false, false, false, false, null)]),
                new TableSchema("dbo", "Departments", null, 6, [new ColumnSchema("DepartmentId", "int", false, true, true, false, null)]),
                new TableSchema("dbo", "Categories", null, 5, [new ColumnSchema("CategoryId", "int", false, true, true, false, null)]),
                new TableSchema("dbo", "Products", null, 20, [new ColumnSchema("ProductId", "int", false, true, true, false, null)])
            ],
            [
                new ForeignKeyInfo("FK_Orders_Customers", "dbo", "Orders", "CustomerId", "dbo", "Customers", "CustomerId")
            ]);

        var retriever = new SchemaRetriever();
        var subset = retriever.SelectRelevant(schema, "List distinct customer cities", null, maxTables: 2);
        Assert.Contains(subset.Tables, t => t.Name == "Customers");
        Assert.Contains(subset.Tables, t => t.Name == "Orders");
    }
}
