using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using SqlAgent.Application;
using SqlAgent.Core.Configuration;
using SqlAgent.Core.Models;
using SqlAgent.Execution;
using SqlAgent.Llm;
using SqlAgent.Mcp;
using SqlAgent.Schema;
using SqlAgent.Security;
using SqlAgent.Templates;

var jsonOpts = new JsonSerializerOptions
{
    PropertyNameCaseInsensitive = true,
    Converters = { new JsonStringEnumConverter() }
};

var repoRoot = FindRepoRoot(args);
var webDir = Path.Combine(repoRoot, "src", "SqlAgent.Web");
var appSettingsPath = Path.Combine(webDir, "appsettings.json");

if (!File.Exists(appSettingsPath))
{
    await Console.Error.WriteLineAsync($"[LocalSqlAgent.Mcp] Could not find appsettings.json at '{appSettingsPath}'. Pass --root <path-to-LocalSqlAgent>.");
    return 1;
}

var appSettings = JsonNode.Parse(await File.ReadAllTextAsync(appSettingsPath))?.AsObject()
    ?? throw new InvalidOperationException("Invalid appsettings.json.");

var connectionString = Environment.GetEnvironmentVariable("SQLAGENT_CONN")
    ?? appSettings["ConnectionStrings"]?["SqlServer"]?.GetValue<string>()
    ?? throw new InvalidOperationException("Missing ConnectionStrings:SqlServer.");

var writeConnectionString = Environment.GetEnvironmentVariable("SQLAGENT_WRITE_CONN")
    ?? appSettings["ConnectionStrings"]?["SqlServerWrite"]?.GetValue<string>();
var effectiveWriteConn = !string.IsNullOrWhiteSpace(writeConnectionString) ? writeConnectionString : connectionString;

var govPath = ResolvePath(webDir, appSettings["SqlAgent"]?["GovernanceConfigPath"]?.GetValue<string>() ?? "../../config/governance.json");
var governance = File.Exists(govPath)
    ? JsonSerializer.Deserialize<GovernanceOptions>(await File.ReadAllTextAsync(govPath), jsonOpts) ?? new GovernanceOptions()
    : new GovernanceOptions();

var hintsPath = ResolvePath(webDir, appSettings["SqlAgent"]?["SemanticHintsPath"]?.GetValue<string>() ?? "../../config/semantic-hints.json");
var hints = File.Exists(hintsPath)
    ? JsonSerializer.Deserialize<SemanticHints>(await File.ReadAllTextAsync(hintsPath), jsonOpts)
    : null;

var ollamaOptions = appSettings["Ollama"] is JsonObject ollamaObj
    ? JsonSerializer.Deserialize<OllamaOptions>(ollamaObj.ToJsonString(), jsonOpts) ?? new OllamaOptions()
    : new OllamaOptions();

var v3Options = appSettings["V3"] is JsonObject v3Obj
    ? JsonSerializer.Deserialize<V3Options>(v3Obj.ToJsonString(), jsonOpts) ?? new V3Options()
    : new V3Options();

// Ollama ALWAYS stays strictly loopback-locked
LoopbackGuard.EnsureLoopback(new Uri(ollamaOptions.BaseUrl), governance.EnforceLoopbackOnly, "Ollama endpoint");

var schemaCachePath = ResolvePath(webDir, appSettings["SqlAgent"]?["SchemaCachePath"]?.GetValue<string>() ?? "cache/schema.json");
var templatesDir = ResolvePath(webDir, v3Options.TemplatesDirectory);

// MCP ask_select MUST stay strictly ReadOnly even when operator Web UI enables V2 DmlConfirm.
var readOnlyGovernance = TemplateSecurityValidator.CreateReadOnlyGovernanceClone(governance);

var schemaProvider = new SqlServerSchemaProvider(connectionString, schemaCachePath);
var retriever = new SchemaRetriever();
var readOnlyValidator = new TSqlAstValidator(readOnlyGovernance);
var selectExecutor = new SqlQueryExecutor(connectionString, readOnlyGovernance);
var previewStore = new InMemoryDmlPreviewStore();
var dmlExecutor = governance.Mode == AgentMode.DmlConfirm
    ? new DmlSqlExecutor(effectiveWriteConn, governance, previewStore)
    : null;
var audit = new JsonlAuditLogger(governance.AuditLog, webDir);

var templateRegistry = new FileTemplateRegistry(templatesDir, governance, v3Options);
var templateExecutor = new ParameterizedTemplateExecutor(connectionString, governance);

DatabaseSchema? startupSchema = null;
try
{
    startupSchema = await schemaProvider.GetSchemaAsync(false);
}
catch (Exception ex)
{
    await Console.Error.WriteLineAsync($"[LocalSqlAgent.Mcp] Warning: could not pre-load schema ({ex.Message}).");
}

await templateRegistry.ReloadAsync(startupSchema);

using var http = new HttpClient();
var llmClient = new OllamaClient(http, ollamaOptions, readOnlyGovernance);

var readOnlyOrchestrator = new SqlAgentOrchestrator(
    schemaProvider,
    retriever,
    llmClient,
    readOnlyValidator,
    selectExecutor,
    dmlExecutor ?? new DmlSqlExecutor(connectionString, readOnlyGovernance, previewStore),
    previewStore,
    audit,
    readOnlyGovernance,
    ollamaOptions,
    hints);

var toolHandler = new McpToolHandler(
    schemaProvider,
    templateRegistry,
    templateExecutor,
    readOnlyOrchestrator,
    dmlExecutor,
    governance,
    audit);

var server = new McpStdioServer(toolHandler, governance, Console.In, Console.Out, Console.Error);

await Console.Error.WriteLineAsync(
    $"[LocalSqlAgent.Mcp] Ready (Mode={governance.Mode}, Templates={templateRegistry.ListAll().Count(t => t.IsValid)}, Ollama={ollamaOptions.Model}).");

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

await server.RunAsync(cts.Token);
return 0;

static string FindRepoRoot(string[] args)
{
    var rootIdx = Array.FindIndex(args, a => string.Equals(a, "--root", StringComparison.OrdinalIgnoreCase));
    if (rootIdx >= 0 && rootIdx + 1 < args.Length)
    {
        return Path.GetFullPath(args[rootIdx + 1]);
    }

    var envRoot = Environment.GetEnvironmentVariable("SQLAGENT_ROOT");
    if (!string.IsNullOrWhiteSpace(envRoot))
    {
        return Path.GetFullPath(envRoot);
    }

    foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
    {
        var dir = new DirectoryInfo(start);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "LocalSqlAgent.slnx")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
    }

    return Directory.GetCurrentDirectory();
}

static string ResolvePath(string baseDir, string path)
    => Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(baseDir, path));
