using System.Text.Json;
using SqlAgent.Core.Configuration;
using SqlAgent.Core.Models;
using SqlAgent.Schema;
using SqlAgent.Templates;

namespace SqlAgent.Tests;

public sealed class V3TemplatesTests
{
    [Fact]
    public void TemplateValidatorForcesReadOnlyEvenWhenGovernanceIsDmlConfirm()
    {
        var gov = new GovernanceOptions
        {
            Mode = AgentMode.DmlConfirm,
            AllowedSchemas = ["dbo"]
        };

        var dmlSql = "DELETE FROM dbo.Orders WHERE OrderId = 1;";
        var def = new QueryTemplateDefinition(
            Id: "bad_delete",
            Version: 1,
            Description: "Should be blocked",
            Sql: dmlSql,
            SqlSha256: TemplateSecurityValidator.ComputeSqlSha256(dmlSql),
            Parameters: []);

        var (isValid, errors, _, _) = TemplateSecurityValidator.ValidateTemplate(def, gov, null);
        Assert.False(isValid);
        Assert.Contains(errors, e => e.Contains("Read-only mode allows only SELECT", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void TemplateValidatorDetectsSha256TamperingAndUndeclaredParameters()
    {
        var gov = new GovernanceOptions { Mode = AgentMode.ReadOnly, AllowedSchemas = ["dbo"] };
        const string sql = "SELECT OrderId FROM dbo.Orders WHERE YEAR(OrderDate) = @Year AND Status = @Status;";

        var tampered = new QueryTemplateDefinition(
            Id: "orders_by_year",
            Version: 1,
            Description: "Test",
            Sql: sql,
            SqlSha256: "0000000000000000000000000000000000000000000000000000000000000000",
            Parameters: [new TemplateParameterDefinition("@Year", TemplateParameterType.Int)]);

        var (isValid, errors, _, _) = TemplateSecurityValidator.ValidateTemplate(tampered, gov, null);
        Assert.False(isValid);
        Assert.Contains(errors, e => e.Contains("SHA-256", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(errors, e => e.Contains("@Status", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DetectSqlParametersExtractsVariablesWithoutGlobalVars()
    {
        const string sql = "SELECT TOP (@Limit) OrderId, @@ROWCOUNT AS Rc FROM dbo.Orders WHERE YEAR(OrderDate) = @Year;";
        var (parameters, errors) = TemplateSecurityValidator.DetectSqlParameters(sql);
        Assert.Empty(errors);
        Assert.Equal(["@Limit", "@Year"], parameters);
    }

    [Fact]
    public void BindParametersValidatesTypesRangesAndRejectsUnexpectedParams()
    {
        var defs = new List<TemplateParameterDefinition>
        {
            new("@Year", TemplateParameterType.Int, Required: true, MinValue: 2000, MaxValue: 2100),
            new("@City", TemplateParameterType.String, Required: false, DefaultValue: "Pune", MaxLength: 20)
        };

        // Valid input uses default for @City
        var validJson = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"Year": 2026}""")!;
        var okRes = TemplateSecurityValidator.BindParameters(defs, validJson);
        Assert.True(okRes.Ok, string.Join(" | ", okRes.Errors));
        Assert.Equal(2, okRes.SqlParameters.Count);

        // SQL injection attempt in string stays a literal parameter value
        var injJson = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"Year": 2026, "City": "'; DROP TABLE x; --"}""")!;
        var injRes = TemplateSecurityValidator.BindParameters(defs, injJson);
        Assert.True(injRes.Ok, string.Join(" | ", injRes.Errors));
        var cityParam = injRes.SqlParameters.Single(p => p.ParameterName == "@City");
        Assert.Equal("'; DROP TABLE x; --", cityParam.Value);

        // Out-of-range int rejected
        var rangeJson = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"Year": 1990}""")!;
        Assert.False(TemplateSecurityValidator.BindParameters(defs, rangeJson).Ok);

        // Unexpected param rejected
        var extraJson = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"Year": 2026, "Unknown": 1}""")!;
        Assert.False(TemplateSecurityValidator.BindParameters(defs, extraJson).Ok);
    }

    [Fact]
    public async Task FileTemplateRegistryVersionsQuarantinesTamperedAndRejectsTraversal()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "LocalSqlAgent_V3Tests_" + Guid.NewGuid().ToString("N"));
        try
        {
            var gov = new GovernanceOptions { Mode = AgentMode.ReadOnly, AllowedSchemas = ["dbo"], MaxRows = 100 };
            var v3 = new V3Options();
            var registry = new FileTemplateRegistry(tempDir, gov, v3);

            // Reject path traversal ID
            await Assert.ThrowsAsync<ArgumentException>(() => registry.PromoteAsync(
                new PromoteTemplateRequest("../evil", "desc", "SELECT 1 AS X;"), null, "test"));

            // Promote v1 then v2
            var v1 = await registry.PromoteAsync(
                new PromoteTemplateRequest("sample_kpi", "v1", "SELECT TOP (1) Amount FROM dbo.Payments ORDER BY PaymentDate DESC;"),
                null,
                "test");
            Assert.Equal(1, v1.Definition.Version);
            Assert.True(v1.IsValid);

            var v2 = await registry.PromoteAsync(
                new PromoteTemplateRequest("sample_kpi", "v2", "SELECT TOP (2) Amount FROM dbo.Payments ORDER BY PaymentDate DESC;"),
                null,
                "test");
            Assert.Equal(2, v2.Definition.Version);

            // Tamper v1 file on disk and verify Reload quarantines it while keeping v2 valid
            var content = await File.ReadAllTextAsync(v1.FilePath);
            await File.WriteAllTextAsync(v1.FilePath, content.Replace("TOP (1)", "TOP (99)"));

            await registry.ReloadAsync(null);
            var reloadedV1 = registry.Get("sample_kpi", 1);
            var reloadedV2 = registry.Get("sample_kpi", 2);
            Assert.NotNull(reloadedV1);
            Assert.False(reloadedV1!.IsValid);
            Assert.Contains(reloadedV1.IntegrityErrors, e => e.Contains("SHA-256", StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(reloadedV2);
            Assert.True(reloadedV2!.IsValid);

            // Delete v1 only
            Assert.True(registry.DeleteVersion("sample_kpi", 1));
            Assert.Null(registry.Get("sample_kpi", 1));
            Assert.NotNull(registry.Get("sample_kpi", 2));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SeedTemplatesPassIntegrityAndAstChecks()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "LocalSqlAgent.slnx")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        var templatesDir = Path.Combine(dir!.FullName, "templates");
        var gov = new GovernanceOptions { Mode = AgentMode.ReadOnly, AllowedSchemas = ["dbo"], MaxRows = 500 };
        var registry = new FileTemplateRegistry(templatesDir, gov, new V3Options());

        var loaded = await registry.ReloadAsync(null);
        Assert.Contains(loaded, t => t.Definition.Id == "last_payment" && t.IsValid);
        Assert.Contains(loaded, t => t.Definition.Id == "monthly_revenue" && t.IsValid);
    }

    [Fact]
    public async Task LiveV3TemplateExecutionAndCacheHitAgainstSqlAgentLab()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("SQLAGENT_LIVE_DB"), "1", StringComparison.Ordinal))
        {
            return;
        }

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "LocalSqlAgent.slnx")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        var connStr = Environment.GetEnvironmentVariable("SQLAGENT_TEST_CONN")
            ?? "Server=localhost;Database=SqlAgentLab;Integrated Security=True;TrustServerCertificate=True;Encrypt=False;";

        var gov = new GovernanceOptions { Mode = AgentMode.ReadOnly, AllowedSchemas = ["dbo"], MaxRows = 500 };
        var schema = await new SqlServerSchemaProvider(connStr).GetSchemaAsync(forceRefresh: true);
        var registry = new FileTemplateRegistry(Path.Combine(dir!.FullName, "templates"), gov, new V3Options());
        await registry.ReloadAsync(schema);

        var executor = new ParameterizedTemplateExecutor(connStr, gov);

        // Zero-param last_payment template
        var lastPay = registry.GetLatest("last_payment")!;
        Assert.True(lastPay.IsValid);
        var r1 = await executor.ExecuteAsync(lastPay, new TemplateExecuteRequest(), "live-test");
        Assert.False(r1.CacheHit);
        Assert.Equal(1, r1.Result.RowCount);
        Assert.Equal(42500.00m, Convert.ToDecimal(r1.Result.Rows[0][0]));

        // Parameterized monthly_revenue template: miss then cache hit
        var monthly = registry.GetLatest("monthly_revenue")!;
        Assert.True(monthly.IsValid);
        var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"Year": 2026}""")!;
        var m1 = await executor.ExecuteAsync(monthly, new TemplateExecuteRequest(args), "live-test");
        var m2 = await executor.ExecuteAsync(monthly, new TemplateExecuteRequest(args), "live-test");
        Assert.False(m1.CacheHit);
        Assert.True(m2.CacheHit);
        Assert.True(m1.Result.RowCount > 0);
    }
}
