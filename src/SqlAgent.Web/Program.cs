using System.Text.Json;
using System.Text.Json.Serialization;
using SqlAgent.Application;
using SqlAgent.Core.Configuration;
using SqlAgent.Core.Models;
using SqlAgent.Execution;
using SqlAgent.Llm;
using SqlAgent.Schema;
using SqlAgent.Security;
using SqlAgent.Templates;
using SqlAgent.Web.Security;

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

// Load V3 options (defaults safely to LoopbackOnly)
var v3Options = new V3Options();
builder.Configuration.GetSection(V3Options.SectionName).Bind(v3Options);

// Enforce URL binding safety:
// - LoopbackOnly mode rejects any non-loopback Urls binding when EnforceLoopbackOnly is true.
// - LanAppOnly mode allows non-loopback Urls ONLY with valid hashed client API keys and HTTPS (unless AllowHttpInLanMode=true).
var urls = builder.Configuration["Urls"] ?? "http://127.0.0.1:5055";
var urlEntries = urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

if (v3Options.ExposureMode == V3ExposureMode.LanAppOnly)
{
    var validClients = v3Options.Clients
        .Where(c => c.Enabled && !string.IsNullOrWhiteSpace(c.ClientId) && V3ApiKeyAuthenticator.IsValidSha256Hex(c.ApiKeySha256))
        .ToList();

    if (validClients.Count == 0)
    {
        throw new InvalidOperationException(
            "V3 security violation: ExposureMode=LanAppOnly requires at least one enabled V3 client with a valid 64-char hex ApiKeySha256.");
    }

    v3Options.RequireApiKeyOnTemplates = true;

    foreach (var url in urlEntries)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && !LoopbackGuard.IsLoopbackUri(uri)
            && string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase)
            && !v3Options.AllowHttpInLanMode)
        {
            throw new InvalidOperationException(
                $"V3 security violation: non-loopback URL '{url}' must use https:// in LanAppOnly mode (or explicitly set V3:AllowHttpInLanMode=true behind a TLS reverse proxy).");
        }
    }
}
else
{
    foreach (var url in urlEntries)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            LoopbackGuard.EnsureLoopback(uri, governance.EnforceLoopbackOnly, "LocalSqlAgent Web UI");
        }
    }
}

// Load semantic hints
var hintsPath = ResolvePath(contentRoot, builder.Configuration["SqlAgent:SemanticHintsPath"] ?? "semantic-hints.json");
var hints = File.Exists(hintsPath)
    ? JsonSerializer.Deserialize<SemanticHints>(File.ReadAllText(hintsPath), jsonOpts)
    : null;

// Ollama options — ALWAYS stays loopback-locked even in V3 LanAppOnly mode!
var ollamaOptions = new OllamaOptions();
builder.Configuration.GetSection(OllamaOptions.SectionName).Bind(ollamaOptions);
LoopbackGuard.EnsureLoopback(new Uri(ollamaOptions.BaseUrl), governance.EnforceLoopbackOnly, "Ollama endpoint");

var connectionString = builder.Configuration.GetConnectionString("SqlServer")
    ?? throw new InvalidOperationException("Missing ConnectionStrings:SqlServer in appsettings.json.");
var writeConnectionString = builder.Configuration.GetConnectionString("SqlServerWrite");
var usingSeparateWriteConnection = !string.IsNullOrWhiteSpace(writeConnectionString);
var effectiveWriteConnectionString = usingSeparateWriteConnection ? writeConnectionString! : connectionString;

var schemaCachePath = ResolvePath(contentRoot, builder.Configuration["SqlAgent:SchemaCachePath"] ?? "cache/schema.json");
var templatesDir = ResolvePath(contentRoot, v3Options.TemplatesDirectory);

builder.Services.AddSingleton(governance);
builder.Services.AddSingleton(v3Options);
builder.Services.AddSingleton(ollamaOptions);
builder.Services.AddSingleton<V3RateLimiter>();
builder.Services.AddSingleton<ISchemaProvider>(_ => new SqlServerSchemaProvider(connectionString, schemaCachePath));
builder.Services.AddSingleton<SchemaRetriever>();
builder.Services.AddSingleton<ISqlValidator>(_ => new TSqlAstValidator(governance));
builder.Services.AddSingleton<ISqlQueryExecutor>(_ => new SqlQueryExecutor(connectionString, governance));
builder.Services.AddSingleton<IDmlPreviewStore, InMemoryDmlPreviewStore>();
builder.Services.AddSingleton<IDmlExecutor>(sp => new DmlSqlExecutor(
    effectiveWriteConnectionString,
    governance,
    sp.GetRequiredService<IDmlPreviewStore>()));
builder.Services.AddSingleton<ITemplateRegistry>(_ => new FileTemplateRegistry(templatesDir, governance, v3Options));
builder.Services.AddSingleton<ITemplateExecutor>(_ => new ParameterizedTemplateExecutor(connectionString, governance));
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

// Load & integrity-check promoted V3 templates at startup (never blocks startup if SQL Server is offline)
using (var scope = app.Services.CreateScope())
{
    var schemaProvider = scope.ServiceProvider.GetRequiredService<ISchemaProvider>();
    var registry = scope.ServiceProvider.GetRequiredService<ITemplateRegistry>();
    DatabaseSchema? startupSchema = null;
    try
    {
        startupSchema = await schemaProvider.GetSchemaAsync(false);
    }
    catch
    {
        // Schema drift checks will run on next reload once DB is reachable
    }

    await registry.ReloadAsync(startupSchema);
}

// Middleware must run BEFORE static files and all endpoints so non-loopback callers are strictly sandboxed
app.UseMiddleware<V3AccessMiddleware>();

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/api/status", async (
    ILlmClient llm,
    ISchemaProvider schemaProvider,
    ITemplateRegistry templates,
    GovernanceOptions gov,
    V3Options v3,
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

    var allTemplates = templates.ListAll();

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
        v3ExposureMode = v3.ExposureMode.ToString(),
        v3TemplateCount = allTemplates.Count(t => t.IsValid),
        v3InvalidTemplateCount = allTemplates.Count(t => !t.IsValid),
        v3ClientCount = v3.Clients.Count(c => c.Enabled),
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

// ======================== V3 Deterministic Query Template API ========================

app.MapGet("/api/v3/health", (ITemplateRegistry templates, V3Options v3) =>
{
    var all = templates.ListAll();
    return Results.Ok(new
    {
        status = "ok",
        exposureMode = v3.ExposureMode.ToString(),
        validTemplates = all.Count(t => t.IsValid),
        quarantinedTemplates = all.Count(t => !t.IsValid),
        timestampUtc = DateTimeOffset.UtcNow
    });
});

app.MapGet("/api/v3/templates", (HttpContext ctx, ITemplateRegistry registry) =>
{
    var client = ctx.Items[V3AccessMiddleware.ClientItemKey] as AuthenticatedV3Client;
    var items = registry.ListAll()
        .Where(t => client is null || client.IsLoopbackLocal || (t.IsValid && client.CanAccessTemplate(t)))
        .Select(t => new TemplateSummaryDto(
            t.Definition.Id,
            t.Definition.Version,
            t.Definition.Description,
            client?.IsLoopbackLocal == true ? t.Definition.Sql : "[hidden for remote clients]",
            t.Definition.SqlSha256,
            t.IsValid,
            t.IntegrityErrors,
            t.DriftWarnings,
            t.Definition.Parameters,
            t.Definition.MaxRows,
            t.Definition.CommandTimeoutSeconds,
            t.Definition.CacheTtlSeconds,
            t.Definition.EffectiveAllowedClients,
            t.Definition.EffectiveTags,
            t.Definition.CreatedAtUtc))
        .ToList();

    return Results.Ok(items);
});

app.MapPost("/api/v3/templates/inspect-params", (InspectParametersRequest request) =>
{
    var (parameters, parseErrors) = TemplateSecurityValidator.DetectSqlParameters(request.Sql);
    return Results.Ok(new InspectParametersResponse(parseErrors.Count == 0, parameters, parseErrors));
});

app.MapPost("/api/v3/templates/promote", async (
    PromoteTemplateRequest request,
    ITemplateRegistry registry,
    ITemplateExecutor executor,
    ISchemaProvider schemaProvider,
    IAuditLogger audit,
    GovernanceOptions gov,
    CancellationToken ct) =>
{
    try
    {
        DatabaseSchema? rawSchema = null;
        try
        {
            rawSchema = await schemaProvider.GetSchemaAsync(false, ct);
        }
        catch
        {
            // Promote still enforces strict ReadOnly ScriptDom AST checks even without live schema
        }

        var created = await registry.PromoteAsync(request, rawSchema, "local-operator", ct);
        executor.ClearCache(created.Definition.Id);

        await audit.WriteAsync(new AuditEntry(
            DateTimeOffset.UtcNow, gov.Mode.ToString(), "v3-promote",
            $"Promoted template '{created.Definition.Id}' v{created.Definition.Version}",
            [], created.Definition.Sql, true, [], 0, false, null, null, 0, null,
            Action: "V3_TEMPLATE_PROMOTE", StatementKind: "Select"), ct);

        return Results.Ok(new TemplateSummaryDto(
            created.Definition.Id,
            created.Definition.Version,
            created.Definition.Description,
            created.Definition.Sql,
            created.Definition.SqlSha256,
            created.IsValid,
            created.IntegrityErrors,
            created.DriftWarnings,
            created.Definition.Parameters,
            created.Definition.MaxRows,
            created.Definition.CommandTimeoutSeconds,
            created.Definition.CacheTtlSeconds,
            created.Definition.EffectiveAllowedClients,
            created.Definition.EffectiveTags,
            created.Definition.CreatedAtUtc));
    }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapPost("/api/v3/templates/reload", async (
    ITemplateRegistry registry,
    ITemplateExecutor executor,
    ISchemaProvider schemaProvider,
    CancellationToken ct) =>
{
    DatabaseSchema? rawSchema = null;
    try
    {
        rawSchema = await schemaProvider.GetSchemaAsync(false, ct);
    }
    catch
    {
        // Reload still runs SHA-256 + AST verification without live schema
    }

    var all = await registry.ReloadAsync(rawSchema, ct);
    executor.ClearCache();
    return Results.Ok(new
    {
        total = all.Count,
        valid = all.Count(t => t.IsValid),
        quarantined = all.Count(t => !t.IsValid)
    });
});

app.MapPost("/api/v3/templates/{id}/execute", async (
    string id,
    TemplateExecuteRequest? request,
    HttpContext ctx,
    ITemplateRegistry registry,
    ITemplateExecutor executor,
    IAuditLogger audit,
    GovernanceOptions gov,
    CancellationToken ct) =>
{
    return await ExecuteTemplateAsync(id, version: null, request, ctx, registry, executor, audit, gov, ct);
});

app.MapPost("/api/v3/templates/{id}/v{version:int}/execute", async (
    string id,
    int version,
    TemplateExecuteRequest? request,
    HttpContext ctx,
    ITemplateRegistry registry,
    ITemplateExecutor executor,
    IAuditLogger audit,
    GovernanceOptions gov,
    CancellationToken ct) =>
{
    return await ExecuteTemplateAsync(id, version, request, ctx, registry, executor, audit, gov, ct);
});

app.MapDelete("/api/v3/templates/{id}", (
    string id,
    int? version,
    ITemplateRegistry registry,
    ITemplateExecutor executor) =>
{
    var deleted = registry.DeleteVersion(id, version);
    if (!deleted)
    {
        return Results.NotFound(new { error = $"Template '{id}' not found." });
    }

    executor.ClearCache(id);
    return Results.Ok(new { deleted = true, id, version });
});

app.Run();

static async Task<IResult> ExecuteTemplateAsync(
    string id,
    int? version,
    TemplateExecuteRequest? request,
    HttpContext ctx,
    ITemplateRegistry registry,
    ITemplateExecutor executor,
    IAuditLogger audit,
    GovernanceOptions gov,
    CancellationToken ct)
{
    var client = ctx.Items[V3AccessMiddleware.ClientItemKey] as AuthenticatedV3Client
        ?? new AuthenticatedV3Client("local-loopback", 60, ["*"], true);

    var template = version.HasValue ? registry.Get(id, version.Value) : registry.GetLatest(id);
    if (template is null)
    {
        return Results.NotFound(new { error = $"Template '{id}'{(version.HasValue ? $" v{version}" : "")} not found." });
    }

    if (!client.CanAccessTemplate(template))
    {
        await audit.WriteAsync(new AuditEntry(
            DateTimeOffset.UtcNow, gov.Mode.ToString(), $"v3:{client.ClientId}",
            $"[denied template access: {id}]", [], null,
            false, ["Client is not authorized for this template."], 0, false, null, null, 0,
            "TEMPLATE_FORBIDDEN", Action: "V3_AUTH_DENIED", StatementKind: "Select"), ct);

        return Results.Json(new { error = $"Client '{client.ClientId}' is not authorized to execute template '{id}'." }, statusCode: StatusCodes.Status403Forbidden);
    }

    if (!template.IsValid)
    {
        return Results.Conflict(new
        {
            error = "Template is quarantined due to integrity/governance failure.",
            details = template.IntegrityErrors
        });
    }

    try
    {
        var response = await executor.ExecuteAsync(template, request ?? new TemplateExecuteRequest(), client.ClientId, ct);

        await audit.WriteAsync(new AuditEntry(
            DateTimeOffset.UtcNow, gov.Mode.ToString(), $"v3:{client.ClientId}",
            $"template:{template.Definition.Id}:v{template.Definition.Version} (cacheHit={response.CacheHit})",
            [], null, true, [], 0, true, response.Result.RowCount, response.Result.WasTruncated,
            response.Result.ElapsedMilliseconds, null,
            Action: "V3_TEMPLATE_EXEC", StatementKind: "Select"), ct);

        return Results.Ok(response);
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
    catch (InvalidOperationException ex)
    {
        return Results.Conflict(new { error = ex.Message });
    }
    catch (Exception ex)
    {
        return Results.Problem(title: "Template execution failed", detail: ex.Message, statusCode: 500);
    }
}

static string ResolvePath(string contentRoot, string path)
    => Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(contentRoot, path));

sealed record RunSqlRequest(string Sql);
