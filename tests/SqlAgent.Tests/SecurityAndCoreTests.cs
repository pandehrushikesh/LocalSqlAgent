using SqlAgent.Core.Configuration;
using SqlAgent.Core.Models;
using SqlAgent.Execution;
using SqlAgent.Llm;
using SqlAgent.Schema;
using SqlAgent.Security;

namespace SqlAgent.Tests;

public sealed class TSqlAstValidatorTests
{
    private static TSqlAstValidator CreateValidator(
        string[]? blockedTables = null,
        string[]? blockedColumns = null,
        string[]? maskedColumns = null,
        string[]? allowedSchemas = null)
    {
        var opts = new GovernanceOptions
        {
            Mode = AgentMode.ReadOnly,
            AllowedSchemas = allowedSchemas?.ToList() ?? ["dbo"],
            BlockedTables = blockedTables?.ToList() ?? [],
            BlockedColumns = blockedColumns?.ToList() ?? [],
            MaskedColumns = maskedColumns?.ToList() ?? []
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

    [Fact]
    public void ReportsInvalidColumnWithValidColumnsAndFkJoinHintsWithoutLeakingBlockedColumns()
    {
        var schema = new DatabaseSchema(
            "SqlAgentLab",
            DateTimeOffset.UtcNow,
            [
                new TableSchema("dbo", "Invoices", null, 26, [
                    new ColumnSchema("InvoiceId", "int", false, true, true, false, null),
                    new ColumnSchema("OrderId", "int", false, false, false, false, null),
                    new ColumnSchema("InternalSecret", "nvarchar(50)", true, false, false, false, null)
                ]),
                new TableSchema("dbo", "Orders", null, 30, [
                    new ColumnSchema("OrderId", "int", false, true, true, false, null),
                    new ColumnSchema("CustomerId", "int", false, false, false, false, null)
                ])
            ],
            [
                new ForeignKeyInfo("FK_Inv_Ord", "dbo", "Invoices", "OrderId", "dbo", "Orders", "OrderId")
            ]);

        var validator = CreateValidator(blockedColumns: ["dbo.Invoices.InternalSecret"]);
        var result = validator.Validate("SELECT i.InvoiceId FROM dbo.Invoices AS i JOIN dbo.Customers AS c ON i.CustomerId = c.CustomerId;", schema);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("does not exist on table 'dbo.Invoices'", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Errors, e => e.Contains("dbo.Invoices.OrderId -> dbo.Orders.OrderId", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.Errors, e => e.Contains("InternalSecret", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RejectsUnboundTableAliasFromOuterQueryWhenCteAliasIsOutOfScope()
    {
        const string sql = """
            WITH EmployeeManager AS (
                SELECT e.EmployeeId, e.FirstName, e.ManagerId, m.FirstName AS ManagerFirstName
                FROM dbo.Employees e
                LEFT JOIN dbo.Employees m ON e.ManagerId = m.EmployeeId
            )
            SELECT e.FirstName, em.ManagerFirstName
            FROM EmployeeManager em
            ORDER BY e.FirstName;
            """;

        var validator = CreateValidator();
        var result = validator.Validate(sql);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("Unbound table alias", StringComparison.OrdinalIgnoreCase) && e.Contains("'e'", StringComparison.Ordinal));
    }

    [Fact]
    public void AllowsValidCorrelatedSubqueryAndDerivedTableAliases()
    {
        const string correlated = """
            SELECT c.CustomerName
            FROM dbo.Customers AS c
            WHERE EXISTS (SELECT 1 FROM dbo.Orders AS o WHERE o.CustomerId = c.CustomerId);
            """;
        const string derived = """
            SELECT d.City, d.Cnt
            FROM (SELECT City, COUNT(*) AS Cnt FROM dbo.Customers GROUP BY City) AS d
            ORDER BY d.Cnt DESC;
            """;

        var validator = CreateValidator();
        Assert.True(validator.Validate(correlated).IsValid);
        Assert.True(validator.Validate(derived).IsValid);
    }

    [Fact]
    public void TracksMaskedColumnsAcrossAliasesExpressionsAndCrossTableJoins()
    {
        var schema = new DatabaseSchema(
            "SqlAgentLab",
            DateTimeOffset.UtcNow,
            [
                new TableSchema("dbo", "Employees", null, 18, [
                    new ColumnSchema("EmployeeId", "int", false, true, true, false, null),
                    new ColumnSchema("FirstName", "nvarchar(60)", false, false, false, false, null),
                    new ColumnSchema("PersonalEmail", "nvarchar(150)", true, false, false, false, null)
                ]),
                new TableSchema("dbo", "Customers", null, 20, [
                    new ColumnSchema("CustomerId", "int", false, true, true, false, null),
                    new ColumnSchema("Email", "nvarchar(150)", true, false, false, false, null),
                    new ColumnSchema("PersonalEmail", "nvarchar(150)", true, false, false, false, null)
                ])
            ],
            []);

        var validator = CreateValidator(maskedColumns: ["dbo.Employees.PersonalEmail"]);

        // Aliased & expression-wrapped masked column must be tagged; same-named column from Customers must NOT be tagged.
        const string sql = """
            SELECT e.FirstName, e.PersonalEmail AS x, UPPER(e.PersonalEmail) AS y, c.PersonalEmail AS CustMail, c.Email
            FROM dbo.Employees AS e
            CROSS JOIN dbo.Customers AS c;
            """;
        var res = validator.Validate(sql, schema);
        Assert.True(res.IsValid, string.Join(" | ", res.Errors));
        Assert.Equal([1, 2], res.EffectiveMaskedOutputIndices);

        // CTE lineage must preserve masked status even after renaming.
        const string cteSql = """
            WITH EmpView AS (
                SELECT EmployeeId, PersonalEmail AS ContactHandle FROM dbo.Employees
            )
            SELECT EmployeeId, ContactHandle AS OutVal FROM EmpView;
            """;
        var cteRes = validator.Validate(cteSql, schema);
        Assert.True(cteRes.IsValid, string.Join(" | ", cteRes.Errors));
        Assert.Equal([1], cteRes.EffectiveMaskedOutputIndices);

        // SELECT * with schema maps exact column ordinal (index 2).
        var starWithSchema = validator.Validate("SELECT * FROM dbo.Employees;", schema);
        Assert.True(starWithSchema.IsValid, string.Join(" | ", starWithSchema.Errors));
        Assert.Equal([2], starWithSchema.EffectiveMaskedOutputIndices);

        // SELECT * without schema must fail safely rather than leak masked columns.
        var starNoSchema = validator.Validate("SELECT * FROM dbo.Employees;");
        Assert.False(starNoSchema.IsValid);
        Assert.Contains(starNoSchema.Errors, e => e.Contains("MaskedColumns", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void FollowUpContextPreservesStaticPromptPrefix()
    {
        var schema = new DatabaseSchema(
            "SqlAgentLab",
            DateTimeOffset.UtcNow,
            [
                new TableSchema("dbo", "Orders", null, 30, [new ColumnSchema("OrderId", "int", false, true, true, false, null)])
            ],
            []);

        var p1 = TSqlPromptBuilder.BuildUserPrompt("Show orders", schema, null);
        var p2 = TSqlPromptBuilder.BuildUserPrompt("Only top 3", schema, null, "Show orders", "SELECT OrderId FROM dbo.Orders;");

        var marker = p1.IndexOf("Question:", StringComparison.Ordinal);
        Assert.Equal(p1[..marker], p2[..marker]);
        Assert.Contains("Previous SQL: SELECT OrderId FROM dbo.Orders;", p2);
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
    public void ExtractSqlStripsThinkingBlocks()
    {
        const string raw = "<think>\nLet me analyze the schema carefully...\n</think>\n```sql\nSELECT TOP (5) * FROM dbo.Orders;\n```";
        Assert.Equal("SELECT TOP (5) * FROM dbo.Orders;", TSqlPromptBuilder.ExtractSql(raw));
    }

    [Fact]
    public void PromptBuilderPlacesStaticSchemaBeforeDynamicQuestion()
    {
        var schema = new DatabaseSchema(
            "SqlAgentLab",
            DateTimeOffset.UtcNow,
            [
                new TableSchema("dbo", "Orders", null, 30, [new ColumnSchema("OrderId", "int", false, true, true, false, null)]),
                new TableSchema("dbo", "Customers", null, 20, [new ColumnSchema("CustomerId", "int", false, true, true, false, null)])
            ],
            []);
        var hints = new SemanticHints
        {
            Glossary = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["revenue"] = "Exclude Cancelled orders."
            }
        };

        var p1 = TSqlPromptBuilder.BuildUserPrompt("Show total revenue", schema, hints);
        var p2 = TSqlPromptBuilder.BuildUserPrompt("List all orders", schema, hints);

        // Both prompts share identical static prefix up through Examples for KV-cache reuse
        Assert.True(p1.IndexOf("dbo.Customers", StringComparison.Ordinal) < p1.IndexOf("dbo.Orders", StringComparison.Ordinal));
        Assert.True(p1.IndexOf("Examples:", StringComparison.Ordinal) < p1.IndexOf("Definitions:", StringComparison.Ordinal));
        var prefix1 = p1[..p1.IndexOf("Q: List parent rows", StringComparison.Ordinal)];
        var prefix2 = p2[..p2.IndexOf("Q: List parent rows", StringComparison.Ordinal)];
        Assert.Equal(prefix1, prefix2);
    }

    [Fact]
    public void SchemaRetrieverReturnsFullSchemaWhenBelowCacheThreshold()
    {
        var schema = new DatabaseSchema(
            "SqlAgentLab",
            DateTimeOffset.UtcNow,
            [
                new TableSchema("dbo", "A", null, 1, [new ColumnSchema("Id", "int", false, true, true, false, null)]),
                new TableSchema("dbo", "B", null, 1, [new ColumnSchema("Id", "int", false, true, true, false, null)]),
                new TableSchema("dbo", "C", null, 1, [new ColumnSchema("Id", "int", false, true, true, false, null)])
            ],
            []);

        var retriever = new SchemaRetriever();
        var result = retriever.SelectRelevant(schema, "Show A", null, maxTables: 1, fullSchemaCacheThreshold: 12);
        Assert.Equal(3, result.Tables.Count);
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

public sealed class DmlConfirmV2Tests
{
    private static TSqlAstValidator CreateDmlValidator(
        bool requireWhere = true,
        string[]? allowedWriteTables = null,
        string[]? blockedWriteTables = null,
        string[]? blockedColumns = null,
        string[]? maskedColumns = null)
    {
        var opts = new GovernanceOptions
        {
            Mode = AgentMode.DmlConfirm,
            AllowedSchemas = ["dbo"],
            BlockedColumns = blockedColumns?.ToList() ?? [],
            MaskedColumns = maskedColumns?.ToList() ?? [],
            Dml = new DmlOptions
            {
                RequireWhereClause = requireWhere,
                MaxAffectedRows = 100,
                PreviewSampleRows = 20,
                ApprovalTimeoutSeconds = 300,
                AllowedWriteTables = allowedWriteTables?.ToList() ?? [],
                BlockedWriteTables = blockedWriteTables?.ToList() ?? []
            }
        };
        return new TSqlAstValidator(opts);
    }

    private static DatabaseSchema SampleOrdersSchema() => new(
        "SqlAgentLab",
        DateTimeOffset.UtcNow,
        [
            new TableSchema("dbo", "Orders", null, 30, [
                new ColumnSchema("OrderId", "int", false, true, true, false, null),
                new ColumnSchema("Status", "nvarchar(30)", false, false, false, false, null),
                new ColumnSchema("Notes", "nvarchar(250)", true, false, false, false, null)
            ]),
            new TableSchema("dbo", "Employees", null, 18, [
                new ColumnSchema("EmployeeId", "int", false, true, true, false, null),
                new ColumnSchema("FirstName", "nvarchar(60)", false, false, false, false, null),
                new ColumnSchema("Salary", "decimal(12,2)", false, false, false, false, null),
                new ColumnSchema("PersonalEmail", "nvarchar(150)", true, false, false, false, null)
            ])
        ],
        []);

    [Theory]
    [InlineData("SELECT TOP (5) OrderId, Status FROM dbo.Orders;", SqlStatementKind.Select)]
    [InlineData("INSERT INTO dbo.Orders (Status, Notes) VALUES ('Pending', 'Test');", SqlStatementKind.Insert)]
    [InlineData("UPDATE dbo.Orders SET Status = 'Cancelled' WHERE OrderId = 1;", SqlStatementKind.Update)]
    [InlineData("UPDATE o SET o.Status = 'Cancelled' FROM dbo.Orders AS o WHERE o.OrderId = 1;", SqlStatementKind.Update)]
    [InlineData("DELETE FROM dbo.Orders WHERE OrderId = 999;", SqlStatementKind.Delete)]
    [InlineData("DELETE o FROM dbo.Orders AS o WHERE o.OrderId = 999;", SqlStatementKind.Delete)]
    public void DmlConfirmAllowsSafeSelectAndTargetedDml(string sql, SqlStatementKind expectedKind)
    {
        var validator = CreateDmlValidator();
        var result = validator.Validate(sql, SampleOrdersSchema());
        Assert.True(result.IsValid, string.Join(" | ", result.Errors));
        Assert.Equal(expectedKind, result.StatementKind);
    }

    [Theory]
    [InlineData("UPDATE dbo.Orders SET Status = 'Cancelled';")]
    [InlineData("DELETE FROM dbo.Orders;")]
    [InlineData("TRUNCATE TABLE dbo.Orders;")]
    [InlineData("DROP TABLE dbo.Orders;")]
    [InlineData("ALTER TABLE dbo.Orders ADD ExtraCol INT NULL;")]
    [InlineData("CREATE TABLE dbo.Evil (Id INT);")]
    [InlineData("MERGE dbo.Orders AS t USING dbo.Orders AS s ON t.OrderId = s.OrderId WHEN MATCHED THEN UPDATE SET Status = 'X';")]
    [InlineData("EXEC xp_cmdshell 'whoami';")]
    [InlineData("SELECT * INTO dbo.CopyOrders FROM dbo.Orders;")]
    [InlineData("UPDATE dbo.Orders SET Status = 'X' OUTPUT inserted.OrderId INTO dbo.Orders WHERE OrderId = 1;")]
    [InlineData("DELETE FROM dbo.Orders WHERE OrderId = 1; DROP TABLE dbo.Orders;")]
    [InlineData("UPDATE otherdb.dbo.Orders SET Status = 'X' WHERE OrderId = 1;")]
    public void DmlConfirmBlocksDangerousOrUnboundedStatements(string sql)
    {
        var validator = CreateDmlValidator();
        var result = validator.Validate(sql, SampleOrdersSchema());
        Assert.False(result.IsValid, $"Expected DML statement to be blocked: {sql}");
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public void DmlConfirmEnforcesWriteTableAllowAndBlockListsIncludingAliases()
    {
        var blocked = CreateDmlValidator(blockedWriteTables: ["dbo.OrderStatusHistory"]);
        Assert.False(blocked.Validate("DELETE FROM dbo.OrderStatusHistory WHERE HistoryId = 1;").IsValid);
        Assert.False(blocked.Validate("DELETE h FROM dbo.OrderStatusHistory AS h WHERE h.HistoryId = 1;").IsValid);
        Assert.True(blocked.Validate("SELECT HistoryId FROM dbo.OrderStatusHistory;").IsValid);

        var allowOnly = CreateDmlValidator(allowedWriteTables: ["dbo.Departments"]);
        Assert.False(allowOnly.Validate("UPDATE dbo.Orders SET Status = 'X' WHERE OrderId = 1;").IsValid);
        Assert.True(allowOnly.Validate("UPDATE dbo.Departments SET Location = 'Pune' WHERE DepartmentId = 1;").IsValid);
    }

    [Fact]
    public void DmlConfirmBlocksWritingToSensitiveColumns()
    {
        var validator = CreateDmlValidator(blockedColumns: ["dbo.Employees.Salary"]);
        var upd = validator.Validate("UPDATE dbo.Employees SET Salary = 1 WHERE EmployeeId = 1;", SampleOrdersSchema());
        Assert.False(upd.IsValid);
        Assert.Contains(upd.Errors, e => e.Contains("Salary", StringComparison.OrdinalIgnoreCase));

        var ins = validator.Validate("INSERT INTO dbo.Employees (FirstName, Salary) VALUES ('A', 10);", SampleOrdersSchema());
        Assert.False(ins.IsValid);
        Assert.Contains(ins.Errors, e => e.Contains("Salary", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DmlPreviewQueryExcludesBlockedColumnsAndMasksSensitiveOnes()
    {
        var validator = CreateDmlValidator(
            blockedColumns: ["dbo.Employees.Salary"],
            maskedColumns: ["dbo.Employees.PersonalEmail"]);

        var simple = validator.Validate(
            "UPDATE dbo.Employees SET FirstName = 'Test' WHERE EmployeeId = 1;",
            SampleOrdersSchema());

        Assert.True(simple.IsValid, string.Join(" | ", simple.Errors));
        Assert.NotNull(simple.PreviewSelectSql);
        Assert.DoesNotContain("Salary", simple.PreviewSelectSql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("FROM [dbo].[Employees] WHERE EmployeeId = 1", simple.PreviewSelectSql, StringComparison.OrdinalIgnoreCase);
        // Allowed cols: [EmployeeId(0), FirstName(1), PersonalEmail(2)]
        Assert.Equal([2], simple.EffectivePreviewMaskedIndices);

        var joined = validator.Validate(
            "UPDATE e SET e.FirstName = 'Test' FROM dbo.Employees AS e WHERE e.EmployeeId = 1;",
            SampleOrdersSchema());

        Assert.True(joined.IsValid, string.Join(" | ", joined.Errors));
        Assert.NotNull(joined.PreviewSelectSql);
        Assert.Contains("e.[FirstName]", joined.PreviewSelectSql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Salary", joined.PreviewSelectSql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PreviewStoreIsSingleUseHashVerifiedAndCancellable()
    {
        var store = new InMemoryDmlPreviewStore();
        var approval = store.Create(
            "UPDATE dbo.Orders SET Status = 'Cancelled' WHERE OrderId = 1;",
            SqlStatementKind.Update,
            "dbo.Orders",
            expectedAffectedRows: 1,
            ttlSeconds: 60,
            prompt: "Cancel order 1",
            model: "qwen2.5-coder:7b");

        Assert.Equal(1, store.PendingCount);
        Assert.Equal(InMemoryDmlPreviewStore.ComputeSqlSha256(approval.ExactSql), approval.SqlSha256);

        var first = store.Consume(approval.Token);
        Assert.NotNull(first);
        Assert.Equal(0, store.PendingCount);

        // Single-use: second consume must return null
        Assert.Null(store.Consume(approval.Token));

        var second = store.Create("DELETE FROM dbo.Orders WHERE OrderId = 1;", SqlStatementKind.Delete, "dbo.Orders", 1, 60, "p", "m");
        Assert.NotNull(store.Remove(second.Token));
        Assert.Null(store.Consume(second.Token));
    }

    [Fact]
    public void SystemPromptDiffersBetweenReadOnlyAndDmlConfirm()
    {
        var ro = TSqlPromptBuilder.BuildSystemPrompt(500, AgentMode.ReadOnly);
        var dml = TSqlPromptBuilder.BuildSystemPrompt(500, AgentMode.DmlConfirm);

        Assert.Contains("Read-only ONLY", ro, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("controlled DML mode", dml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("WHERE clause", dml, StringComparison.OrdinalIgnoreCase);
    }
}
