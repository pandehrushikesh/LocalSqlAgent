using Microsoft.Data.SqlClient;
using SqlAgent.Core.Configuration;
using SqlAgent.Core.Models;
using SqlAgent.Execution;
using SqlAgent.Schema;
using SqlAgent.Security;

namespace SqlAgent.Tests;

/// <summary>
/// Opt-in live SQL Server integration tests for V2 (DmlConfirm) against SqlAgentLab.
/// Run with: $env:SQLAGENT_LIVE_DB="1"; dotnet test --filter FullyQualifiedName~LiveSqlServerV2Tests
/// Cleans up its synthetic test department row in a finally block.
/// </summary>
public sealed class LiveSqlServerV2Tests
{
    private const string DefaultConnStr =
        "Server=localhost;Database=SqlAgentLab;Integrated Security=True;TrustServerCertificate=True;Encrypt=False;";

    private const string TestDeptName = "__SqlAgentV2TestDept__";

    [Fact]
    public async Task DmlConfirmEndToEndDryRunPreviewCommitDriftAndCleanup()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("SQLAGENT_LIVE_DB"), "1", StringComparison.Ordinal))
        {
            return;
        }

        var connStr = Environment.GetEnvironmentVariable("SQLAGENT_TEST_CONN") ?? DefaultConnStr;

        var governance = new GovernanceOptions
        {
            Mode = AgentMode.DmlConfirm,
            MaxRows = 500,
            CommandTimeoutSeconds = 15,
            AllowedSchemas = ["dbo"],
            BlockedColumns = ["dbo.Employees.Salary"],
            MaskedColumns = ["dbo.Employees.PersonalEmail"],
            Dml = new DmlOptions
            {
                RequireWhereClause = true,
                MaxAffectedRows = 10,
                PreviewSampleRows = 10,
                ApprovalTimeoutSeconds = 120,
                AllowedWriteTables = ["dbo.Departments"]
            }
        };

        var schemaProvider = new SqlServerSchemaProvider(connStr);
        var rawSchema = await schemaProvider.GetSchemaAsync(forceRefresh: true);
        var validator = new TSqlAstValidator(governance);
        var previewStore = new InMemoryDmlPreviewStore();
        var dmlExecutor = new DmlSqlExecutor(connStr, governance, previewStore);
        var selectExecutor = new SqlQueryExecutor(connStr, governance);

        var initialCount = await CountTestDeptAsync(connStr);
        Assert.Equal(0, initialCount);

        try
        {
            // 1. Dry-run INSERT must roll back and NOT persist row
            var insertSql = $"INSERT INTO dbo.Departments (DepartmentName, Location, Budget) VALUES (N'{TestDeptName}', N'Pune', 100000.00);";
            var insertVal = validator.Validate(insertSql, rawSchema);
            Assert.True(insertVal.IsValid, string.Join(" | ", insertVal.Errors));
            Assert.Equal(SqlStatementKind.Insert, insertVal.StatementKind);

            var insertPreview = await dmlExecutor.PreviewAsync(insertVal, "Add test dept", "live-test");
            Assert.True(insertPreview.RolledBack);
            Assert.False(insertPreview.ExceedsMaxRows);
            Assert.Equal(1, insertPreview.AffectedRows);
            Assert.NotEmpty(insertPreview.Token);
            Assert.Equal(0, await CountTestDeptAsync(connStr));

            // 2. Commit INSERT with single-use approval token
            var approval = previewStore.Consume(insertPreview.Token);
            Assert.NotNull(approval);
            Assert.Null(previewStore.Consume(insertPreview.Token)); // Single-use check

            var insertCommit = await dmlExecutor.CommitAsync(approval!);
            Assert.True(insertCommit.Committed, insertCommit.Message);
            Assert.Equal(1, insertCommit.RowsAffected);
            Assert.Equal(1, await CountTestDeptAsync(connStr));

            // 3. Dry-run UPDATE (simple) captures BeforeRows & AfterRows, rolls back cleanly
            var updateSql = $"UPDATE dbo.Departments SET Location = N'Mumbai' WHERE DepartmentName = N'{TestDeptName}';";
            var updateVal = validator.Validate(updateSql, rawSchema);
            Assert.True(updateVal.IsValid, string.Join(" | ", updateVal.Errors));
            Assert.NotNull(updateVal.PreviewSelectSql);

            var updatePreview = await dmlExecutor.PreviewAsync(updateVal, "Move test dept", "live-test");
            Assert.True(updatePreview.RolledBack);
            Assert.Equal(1, updatePreview.AffectedRows);
            Assert.NotNull(updatePreview.BeforeRows);
            Assert.NotNull(updatePreview.AfterRows);
            var locColIdx = updatePreview.BeforeRows!.Columns.ToList().FindIndex(c => c.Equals("Location", StringComparison.OrdinalIgnoreCase));
            Assert.True(locColIdx >= 0);
            Assert.Equal("Pune", updatePreview.BeforeRows.Rows[0][locColIdx]?.ToString());
            Assert.Equal("Mumbai", updatePreview.AfterRows!.Rows[0][locColIdx]?.ToString());
            Assert.Equal("Pune", await GetTestDeptLocationAsync(connStr)); // Still rolled back!

            // Discard update preview cleanly
            Assert.NotNull(previewStore.Remove(updatePreview.Token));

            // 4. Dry-run UPDATE (joined alias form: UPDATE d SET ... FROM dbo.Departments AS d WHERE ...)
            var joinedUpdateSql = $"UPDATE d SET d.Location = N'Bengaluru' FROM dbo.Departments AS d WHERE d.DepartmentName = N'{TestDeptName}';";
            var joinedVal = validator.Validate(joinedUpdateSql, rawSchema);
            Assert.True(joinedVal.IsValid, string.Join(" | ", joinedVal.Errors));
            var joinedPreview = await dmlExecutor.PreviewAsync(joinedVal, "Move test dept (alias)", "live-test");
            Assert.True(joinedPreview.RolledBack);
            Assert.Equal(1, joinedPreview.AffectedRows);
            Assert.Equal("Bengaluru", joinedPreview.AfterRows!.Rows[0][locColIdx]?.ToString());
            previewStore.Remove(joinedPreview.Token);

            // 5. MaxAffectedRows overflow check (tight limit = 1 against all departments)
            var tightGov = new GovernanceOptions
            {
                Mode = AgentMode.DmlConfirm,
                CommandTimeoutSeconds = 15,
                AllowedSchemas = ["dbo"],
                Dml = new DmlOptions { RequireWhereClause = true, MaxAffectedRows = 1, PreviewSampleRows = 5, AllowedWriteTables = ["dbo.Departments"] }
            };
            var tightValidator = new TSqlAstValidator(tightGov);
            var tightExecutor = new DmlSqlExecutor(connStr, tightGov, new InMemoryDmlPreviewStore());
            var bulkVal = tightValidator.Validate("UPDATE dbo.Departments SET Location = N'Nowhere' WHERE DepartmentId > 0;", rawSchema);
            Assert.True(bulkVal.IsValid);
            var bulkPreview = await tightExecutor.PreviewAsync(bulkVal, "Bulk update", "live-test");
            Assert.True(bulkPreview.RolledBack);
            Assert.True(bulkPreview.ExceedsMaxRows);
            Assert.Empty(bulkPreview.Token);

            // 6. AST-based V1 Masking check live against SqlAgentLab (alias bypass must STILL be redacted!)
            var maskVal = validator.Validate(
                "SELECT TOP (3) e.FirstName, e.PersonalEmail AS NotEmail, c.Email FROM dbo.Employees AS e CROSS JOIN dbo.Customers AS c;",
                rawSchema);
            Assert.True(maskVal.IsValid, string.Join(" | ", maskVal.Errors));
            Assert.Equal([1], maskVal.EffectiveMaskedOutputIndices);
            var maskRes = await selectExecutor.ExecuteSelectAsync(maskVal.NormalizedSql, maskVal.EffectiveMaskedOutputIndices);
            Assert.All(maskRes.Rows, r => Assert.Equal("***REDACTED***", r[1]?.ToString()));
            Assert.All(maskRes.Rows, r => Assert.NotEqual("***REDACTED***", r[2]?.ToString()));

            // 7. Optimistic row-count drift abort: preview DELETE (1 row), change row externally, commit must abort
            var deleteSql = $"DELETE FROM dbo.Departments WHERE DepartmentName = N'{TestDeptName}';";
            var deleteVal = validator.Validate(deleteSql, rawSchema);
            Assert.True(deleteVal.IsValid, string.Join(" | ", deleteVal.Errors));
            var driftPreview = await dmlExecutor.PreviewAsync(deleteVal, "Delete test dept", "live-test");
            Assert.Equal(1, driftPreview.AffectedRows);

            // Rename row so the approved DELETE now matches 0 rows instead of 1
            await ExecRawAsync(connStr, $"UPDATE dbo.Departments SET DepartmentName = N'{TestDeptName}_2' WHERE DepartmentName = N'{TestDeptName}';");
            var driftApproval = previewStore.Consume(driftPreview.Token)!;
            var driftResult = await dmlExecutor.CommitAsync(driftApproval);
            Assert.False(driftResult.Committed);
            Assert.Equal("ROW_COUNT_DRIFT", driftResult.Error);

            // Rename back and clean up cleanly via V2 DELETE preview + commit
            await ExecRawAsync(connStr, $"UPDATE dbo.Departments SET DepartmentName = N'{TestDeptName}' WHERE DepartmentName = N'{TestDeptName}_2';");
            var cleanupPreview = await dmlExecutor.PreviewAsync(deleteVal, "Cleanup test dept", "live-test");
            var cleanupCommit = await dmlExecutor.CommitAsync(previewStore.Consume(cleanupPreview.Token)!);
            Assert.True(cleanupCommit.Committed, cleanupCommit.Message);
            Assert.Equal(1, cleanupCommit.RowsAffected);
            Assert.Equal(0, await CountTestDeptAsync(connStr));
        }
        finally
        {
            await ExecRawAsync(connStr, $"DELETE FROM dbo.Departments WHERE DepartmentName IN (N'{TestDeptName}', N'{TestDeptName}_2');");
        }
    }

    private static async Task<int> CountTestDeptAsync(string connStr)
    {
        await using var conn = new SqlConnection(connStr);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand($"SELECT COUNT(*) FROM dbo.Departments WHERE DepartmentName IN (N'{TestDeptName}', N'{TestDeptName}_2');", conn);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    private static async Task<string?> GetTestDeptLocationAsync(string connStr)
    {
        await using var conn = new SqlConnection(connStr);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand($"SELECT Location FROM dbo.Departments WHERE DepartmentName = N'{TestDeptName}';", conn);
        return (await cmd.ExecuteScalarAsync())?.ToString();
    }

    private static async Task ExecRawAsync(string connStr, string sql)
    {
        await using var conn = new SqlConnection(connStr);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }
}
