using System.Text.Json;
using System.Text.Json.Nodes;
using SqlAgent.Application;
using SqlAgent.Core.Configuration;
using SqlAgent.Core.Models;
using SqlAgent.Execution;
using SqlAgent.Llm;
using SqlAgent.Mcp;
using SqlAgent.Schema;
using SqlAgent.Security;
using SqlAgent.Templates;

namespace SqlAgent.Tests;

public sealed class McpServerTests
{
    private static DatabaseSchema BuildSampleSchema() => new(
        "SqlAgentLab",
        DateTimeOffset.UtcNow,
        [
            new TableSchema("dbo", "Employees", "Staff", 18, [
                new ColumnSchema("EmployeeId", "int", false, true, true, false, null),
                new ColumnSchema("FirstName", "nvarchar(60)", false, false, false, false, null),
                new ColumnSchema("Salary", "decimal(12,2)", false, false, false, false, null)
            ]),
            new TableSchema("dbo", "OrderStatusHistory", "Internal", 40, [
                new ColumnSchema("HistoryId", "int", false, true, true, false, null)
            ])
        ],
        []);

    private static (McpStdioServer Server, StringWriter Log) CreateServer(
        AgentMode mode,
        string llmResponse = "SELECT FirstName FROM dbo.Employees;",
        IDmlExecutor? dmlExecutor = null)
    {
        var gov = new GovernanceOptions
        {
            Mode = mode,
            AllowedSchemas = ["dbo"],
            BlockedTables = ["dbo.OrderStatusHistory"],
            BlockedColumns = ["dbo.Employees.Salary"]
        };

        var roGov = TemplateSecurityValidator.CreateReadOnlyGovernanceClone(gov);
        var schema = BuildSampleSchema();
        var schemaProvider = new StubSchemaProvider(schema);
        var llm = new StubLlmClient(llmResponse);
        var audit = new NoopAuditLogger();
        var previewStore = new InMemoryDmlPreviewStore();

        var roOrchestrator = new SqlAgentOrchestrator(
            schemaProvider,
            new SchemaRetriever(),
            llm,
            new TSqlAstValidator(roGov),
            new StubSelectExecutor(),
            new StubDmlExecutor(),
            previewStore,
            audit,
            roGov,
            new OllamaOptions { Model = "stub-model" },
            hints: null);

        var tempDir = Path.Combine(Path.GetTempPath(), "McpTests_" + Guid.NewGuid().ToString("N"));
        var registry = new FileTemplateRegistry(tempDir, gov, new V3Options());
        var handler = new McpToolHandler(
            schemaProvider,
            registry,
            new StubTemplateExecutor(),
            roOrchestrator,
            dmlExecutor,
            gov,
            audit);

        var log = new StringWriter();
        var server = new McpStdioServer(handler, gov, new StringReader(string.Empty), new StringWriter(), log);
        return (server, log);
    }

    [Fact]
    public async Task ToolsListNeverExposesCommitDmlAndGatesPreviewDmlByMode()
    {
        var (roServer, _) = CreateServer(AgentMode.ReadOnly);
        var roResp = JsonNode.Parse((await roServer.ProcessLineAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}"""))!)!;
        var roNames = roResp["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToList();

        Assert.Contains("list_tables", roNames);
        Assert.Contains("describe_table", roNames);
        Assert.Contains("list_templates", roNames);
        Assert.Contains("run_template", roNames);
        Assert.Contains("ask_select", roNames);
        Assert.Contains("explain_sql", roNames);
        Assert.DoesNotContain("preview_dml", roNames);
        Assert.DoesNotContain("commit_dml", roNames);

        var (dmlServer, _) = CreateServer(AgentMode.DmlConfirm, dmlExecutor: new StubDmlExecutor());
        var dmlResp = JsonNode.Parse((await dmlServer.ProcessLineAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}"""))!)!;
        var dmlNames = dmlResp["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToList();

        Assert.Contains("preview_dml", dmlNames);
        Assert.DoesNotContain("commit_dml", dmlNames);
    }

    [Fact]
    public async Task ListAndDescribeHideBlockedTablesAndColumns()
    {
        var (server, _) = CreateServer(AgentMode.ReadOnly);

        var listRaw = await server.ProcessLineAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"list_tables","arguments":{}}}""");
        var listText = JsonNode.Parse(listRaw!)!["result"]!["content"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("dbo.Employees", listText);
        Assert.DoesNotContain("OrderStatusHistory", listText);

        var descRaw = await server.ProcessLineAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"describe_table","arguments":{"table":"dbo.Employees"}}}""");
        var descText = JsonNode.Parse(descRaw!)!["result"]!["content"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("FirstName", descText);
        Assert.DoesNotContain("Salary", descText);

        var blockedRaw = await server.ProcessLineAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"describe_table","arguments":{"table":"dbo.OrderStatusHistory"}}}""");
        Assert.True(JsonNode.Parse(blockedRaw!)!["result"]!["isError"]!.GetValue<bool>());
    }

    [Fact]
    public async Task AskSelectStaysReadOnlyEvenWhenServerModeIsDmlConfirm()
    {
        var (server, _) = CreateServer(
            AgentMode.DmlConfirm,
            llmResponse: "DELETE FROM dbo.Employees WHERE EmployeeId = 1;",
            dmlExecutor: new StubDmlExecutor());

        var raw = await server.ProcessLineAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"ask_select","arguments":{"question":"Delete employee 1"}}}""");
        var result = JsonNode.Parse(raw!)!["result"]!;
        Assert.True(result["isError"]!.GetValue<bool>());
        var text = result["content"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("Read-only mode allows only SELECT", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PreviewDmlOmitsApprovalTokenAndRollsBack()
    {
        var (server, _) = CreateServer(AgentMode.DmlConfirm, dmlExecutor: new StubDmlExecutor());
        var raw = await server.ProcessLineAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"preview_dml","arguments":{"sql":"UPDATE dbo.Employees SET FirstName = 'Test' WHERE EmployeeId = 1;"}}}""");
        var result = JsonNode.Parse(raw!)!["result"]!;
        Assert.False(result["isError"]!.GetValue<bool>());
        var payload = JsonNode.Parse(result["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
        Assert.True(payload["rolledBack"]!.GetValue<bool>());
        Assert.False(payload.ContainsKey("token"));
        Assert.False(payload.ContainsKey("sqlSha256"));
    }

    [Fact]
    public async Task StdioLoopHandlesHandshakeNotificationErrorsAndPing()
    {
        var (server, _) = CreateServer(AgentMode.ReadOnly);
        var inputText = string.Join('\n',
        [
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05"}}""",
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            """{"jsonrpc":"2.0","id":2,"method":"ping"}""",
            """{not valid json""",
            """{"jsonrpc":"2.0","id":3,"method":"does/not/exist"}""",
            """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"unknown_tool"}}"""
        ]);

        var gov = new GovernanceOptions { Mode = AgentMode.ReadOnly, AllowedSchemas = ["dbo"] };
        var roOrchestrator = new SqlAgentOrchestrator(
            new StubSchemaProvider(BuildSampleSchema()),
            new SchemaRetriever(),
            new StubLlmClient("SELECT 1;"),
            new TSqlAstValidator(gov),
            new StubSelectExecutor(),
            new StubDmlExecutor(),
            new InMemoryDmlPreviewStore(),
            new NoopAuditLogger(),
            gov,
            new OllamaOptions(),
            null);

        var output = new StringWriter();
        var log = new StringWriter();
        var stdio = new McpStdioServer(
            new McpToolHandler(
                new StubSchemaProvider(BuildSampleSchema()),
                new FileTemplateRegistry(Path.Combine(Path.GetTempPath(), "McpEmpty_" + Guid.NewGuid().ToString("N")), gov, new V3Options()),
                new StubTemplateExecutor(),
                roOrchestrator,
                null,
                gov,
                new NoopAuditLogger()),
            gov,
            new StringReader(inputText),
            output,
            log);

        await stdio.RunAsync();

        var lines = output.ToString()
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonNode.Parse(l)!)
            .ToList();

        // 5 responses (notification emits no output)
        Assert.Equal(5, lines.Count);
        Assert.Equal("LocalSqlAgent", lines[0]["result"]!["serverInfo"]!["name"]!.GetValue<string>());
        Assert.Equal(2, lines[1]["id"]!.GetValue<int>());
        Assert.Equal(-32700, lines[2]["error"]!["code"]!.GetValue<int>());
        Assert.Equal(-32601, lines[3]["error"]!["code"]!.GetValue<int>());
        Assert.Equal(-32602, lines[4]["error"]!["code"]!.GetValue<int>());
        Assert.Contains("Client initialized", log.ToString());
        _ = server;
    }

    private sealed class StubSchemaProvider(DatabaseSchema schema) : ISchemaProvider
    {
        public Task<DatabaseSchema> GetSchemaAsync(bool forceRefresh = false, CancellationToken cancellationToken = default)
            => Task.FromResult(schema);
    }

    private sealed class StubLlmClient(string response) : ILlmClient
    {
        public Task<LlmCompletion> GenerateAsync(string systemPrompt, string userPrompt, string? modelOverride = null, double? temperatureOverride = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new LlmCompletion(response, modelOverride ?? "stub-model", 5));

        public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>(["stub-model"]);
    }

    private sealed class StubSelectExecutor : ISqlQueryExecutor
    {
        public Task<QueryExecutionResult> ExecuteSelectAsync(string sql, CancellationToken cancellationToken = default)
            => Task.FromResult(new QueryExecutionResult(["FirstName"], [["Asha"]], 1, false, 1, []));

        public Task<QueryExecutionResult> ExecuteSelectAsync(string sql, IReadOnlyList<int>? maskedOutputIndices, CancellationToken cancellationToken = default)
            => ExecuteSelectAsync(sql, cancellationToken);
    }

    private sealed class StubDmlExecutor : IDmlExecutor
    {
        public Task<DmlPreviewResult> PreviewAsync(SqlValidationResult validation, string prompt, string model, CancellationToken cancellationToken = default)
            => Task.FromResult(new DmlPreviewResult(
                Token: "should-never-leak",
                Sql: validation.NormalizedSql,
                SqlSha256: "should-never-leak",
                StatementKind: validation.StatementKind,
                TargetTable: validation.TargetTable,
                AffectedRows: 1,
                ExceedsMaxRows: false,
                MaxAffectedRows: 100,
                ExpiresAtUtc: DateTimeOffset.UtcNow.AddMinutes(5),
                RolledBack: true,
                BeforeRows: null,
                AfterRows: null,
                ElapsedMilliseconds: 3,
                Note: "stub"));

        public Task<DmlCommitResult> CommitAsync(PendingDmlApproval approval, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Commit must never be called from MCP.");
    }

    private sealed class StubTemplateExecutor : ITemplateExecutor
    {
        public Task<TemplateExecuteResponse> ExecuteAsync(RegisteredTemplate template, TemplateExecuteRequest request, string clientId, CancellationToken cancellationToken = default)
            => Task.FromResult(new TemplateExecuteResponse(
                template.Definition.Id,
                template.Definition.Version,
                clientId,
                false,
                new QueryExecutionResult(["Ok"], [[1]], 1, false, 1, []),
                DateTimeOffset.UtcNow));

        public void ClearCache(string? templateId = null) { }
    }

    private sealed class NoopAuditLogger : IAuditLogger
    {
        public Task WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<AuditEntry>> ReadRecentAsync(int limit = 50, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<AuditEntry>>([]);
    }
}
