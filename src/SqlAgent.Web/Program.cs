using System.Text.Json;
using System.Text.Json.Serialization;
using SqlAgent.Core.Configuration;
using SqlAgent.Core.Models;
using SqlAgent.Execution;
using SqlAgent.Llm;
using SqlAgent.Schema;
using SqlAgent.Security;
using SqlAgent.Web.Services;

var builder = WebApplication.CreateBuilder(args);

var jsonOpts = new JsonSerializerOptions
{
    PropertyNameCaseInsensitive = true,
    Converters = { new JsonStringEnumConverter() }
};
builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

// Load governance config
var contentRoot = builder.Environment.ContentRootPath;
var govPath = ResolvePath(contentRoot, builder.Configuration["SqlAgent:GovernanceConfigPath"] ?? "governance.json");
var governance = File.Exists(govPath)
    ? JsonSerializer.Deserialize<GovernanceOptions>(File.ReadAllText(govPath), jsonOpts) ?? new GovernanceOptions()
    : new GovernanceOptions();

// Enforce loopback-only binding for the local web server when privacy flag is enabled
var urls = builder.Configuration["Urls"] ?? "http://127.0.0.1:5055";
foreach (var url in urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
{
    if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
    {
        LoopbackGuard.EnsureLoopback(uri, governance.EnforceLoopbackOnly, "LocalSqlAgent Web UI");
    }
}

// Load semantic hints
var hintsPath = ResolvePath(contentRoot, builder.Configuration["SqlAgent:SemanticHintsPath"] ?? "semantic-hints.json");
var hints = File.Exists(hintsPath)
    ? JsonSerializer.Deserialize<SemanticHints>(File.ReadAllText(hintsPath), jsonOpts)
    : null;

// Ollama options
var ollamaOptions = new OllamaOptions();
builder.Configuration.GetSection(OllamaOptions.SectionName).Bind(ollamaOptions);
LoopbackGuard.EnsureLoopback(new Uri(ollamaOptions.BaseUrl), governance.EnforceLoopbackOnly, "Ollama endpoint");

var connectionString = builder.Configuration.GetConnectionString("SqlServer")
    ?? throw new InvalidOperationException("Missing ConnectionStrings:SqlServer in appsettings.json.");
var writeConnectionString = builder.Configuration.GetConnectionString("SqlServerWrite");
var usingSeparateWriteConnection = !string.IsNullOrWhiteSpace(writeConnectionString);
var effectiveWriteConnectionString = usingSeparateWriteConnection ? writeConnectionString! : connectionString;

var schemaCachePath = ResolvePath(contentRoot, builder.Configuration["SqlAgent:SchemaCachePath"] ?? "cache/schema.json");

builder.Services.AddSingleton(governance);
builder.Services.AddSingleton(ollamaOptions);
builder.Services.AddSingleton<ISchemaProvider>(_ => new SqlServerSchemaProvider(connectionString, schemaCachePath));
builder.Services.AddSingleton<SchemaRetriever>();
builder.Services.AddSingleton<ISqlValidator>(_ => new TSqlAstValidator(governance));
builder.Services.AddSingleton<ISqlQueryExecutor>(_ => new SqlQueryExecutor(connectionString, governance));
builder.Services.AddSingleton<IDmlPreviewStore, InMemoryDmlPreviewStore>();
builder.Services.AddSingleton<IDmlExecutor>(sp => new DmlSqlExecutor(
    effectiveWriteConnectionString,
    governance,
    sp.GetRequiredService<IDmlPreviewStore>()));
builder.Services.AddSingleton<IAuditLogger>(_ => new JsonlAuditLogger(governance.AuditLog, contentRoot));
builder.Services.AddHttpClient<ILlmClient, OllamaClient>((http, sp) =>
    new OllamaClient(http, sp.GetRequiredService<OllamaOptions>(), sp.GetRequiredService<GovernanceOptions>()));
builder.Services.AddSingleton(sp => new SqlAgentOrchestrator(
    sp.GetRequiredService<ISchemaProvider>(),
    sp.GetRequiredService<SchemaRetriever>(),
    sp.GetRequiredService<ILlmClient>(),
    sp.GetRequiredService<ISqlValidator>(),
    sp.GetRequiredService<ISqlQueryExecutor>(),
    sp.GetRequiredService<IDmlExecutor>(),
    sp.GetRequiredService<IDmlPreviewStore>(),
    sp.GetRequiredService<IAuditLogger>(),
    sp.GetRequiredService<GovernanceOptions>(),
    sp.GetRequiredService<OllamaOptions>(),
    hints));

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/api/status", async (
    ILlmClient llm,
    ISchemaProvider schemaProvider,
    GovernanceOptions gov,
    OllamaOptions ollama,
    CancellationToken ct) =>
{
    IReadOnlyList<string> models = [];
    string? ollamaError = null;
    try
    {
        models = await llm.ListModelsAsync(ct);
    }
    catch (Exception ex)
    {
        ollamaError = ex.Message;
    }

    string? dbName = null;
    int? visibleTableCount = null;
    string? dbError = null;
    try
    {
        var raw = await schemaProvider.GetSchemaAsync(false, ct);
        var visible = SqlServerSchemaProvider.ApplyGovernanceFilter(raw, gov);
        dbName = visible.DatabaseName;
        visibleTableCount = visible.Tables.Count;
    }
    catch (Exception ex)
    {
        dbError = ex.Message;
    }

    return Results.Ok(new
    {
        mode = gov.Mode.ToString(),
        loopbackOnly = gov.EnforceLoopbackOnly,
        maxRows = gov.MaxRows,
        maxRetries = gov.MaxRetries,
        commandTimeoutSeconds = gov.CommandTimeoutSeconds,
        dmlRequireWhereClause = gov.Dml.RequireWhereClause,
        dmlMaxAffectedRows = gov.Dml.MaxAffectedRows,
        usingSeparateWriteConnection,
        blockedSchemasCount = gov.BlockedSchemas.Count,
        blockedTablesCount = gov.BlockedTables.Count,
        blockedColumnsCount = gov.BlockedColumns.Count,
        maskedColumnsCount = gov.MaskedColumns.Count,
        defaultModel = ollama.Model,
        ollamaUrl = ollama.BaseUrl,
        availableModels = models,
        ollamaConnected = ollamaError is null,
        ollamaError,
        databaseName = dbName,
        visibleTableCount,
        databaseConnected = dbError is null,
        databaseError = dbError
    });
});

app.MapGet("/api/schema", async (bool? refresh, SqlAgentOrchestrator orchestrator, CancellationToken ct) =>
{
    try
    {
        var schema = await orchestrator.GetVisibleSchemaAsync(refresh ?? false, ct);
        return Results.Ok(schema);
    }
    catch (Exception ex)
    {
        return Results.Problem(title: "Failed to load database schema", detail: ex.Message, statusCode: 500);
    }
});

app.MapPost("/api/ask", async (AskRequest request, SqlAgentOrchestrator orchestrator, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.Question))
    {
        return Results.BadRequest(new { error = "Question cannot be empty." });
    }

    try
    {
        var response = await orchestrator.AskAsync(request, ct);
        return Results.Ok(response);
    }
    catch (Exception ex)
    {
        return Results.Problem(title: "Query processing failed", detail: ex.Message, statusCode: 500);
    }
});

app.MapPost("/api/run-sql", async (RunSqlRequest request, SqlAgentOrchestrator orchestrator, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.Sql))
    {
        return Results.BadRequest(new { error = "SQL cannot be empty." });
    }

    var response = await orchestrator.RunValidatedSqlAsync(request.Sql, ct);
    return Results.Ok(response);
});

app.MapPost("/api/explain", async (ExplainRequest request, SqlAgentOrchestrator orchestrator, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.Sql))
    {
        return Results.BadRequest(new { error = "SQL cannot be empty." });
    }

    try
    {
        var response = await orchestrator.ExplainSqlAsync(request, ct);
        return Results.Ok(response);
    }
    catch (Exception ex)
    {
        return Results.Problem(title: "SQL explanation failed", detail: ex.Message, statusCode: 500);
    }
});

app.MapPost("/api/dml/commit", async (DmlCommitRequest request, SqlAgentOrchestrator orchestrator, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.Token) || string.IsNullOrWhiteSpace(request.SqlSha256))
    {
        return Results.BadRequest(new { error = "Token and SqlSha256 are required." });
    }

    var result = await orchestrator.CommitDmlAsync(request, ct);
    return result.Committed ? Results.Ok(result) : Results.Conflict(result);
});

app.MapPost("/api/dml/cancel", async (DmlCancelRequest request, SqlAgentOrchestrator orchestrator, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.Token))
    {
        return Results.BadRequest(new { error = "Token is required." });
    }

    var cancelled = await orchestrator.CancelDmlAsync(request.Token, ct);
    return Results.Ok(new { cancelled });
});

app.MapGet("/api/audit", async (int? limit, IAuditLogger audit, CancellationToken ct) =>
{
    var entries = await audit.ReadRecentAsync(Math.Clamp(limit ?? 40, 1, 200), ct);
    return Results.Ok(entries);
});

app.Run();

static string ResolvePath(string contentRoot, string path)
    => Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(contentRoot, path));

sealed record RunSqlRequest(string Sql);
