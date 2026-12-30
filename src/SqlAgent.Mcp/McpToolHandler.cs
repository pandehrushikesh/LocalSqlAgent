using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using SqlAgent.Application;
using SqlAgent.Core.Configuration;
using SqlAgent.Core.Models;
using SqlAgent.Execution;
using SqlAgent.Schema;
using SqlAgent.Security;
using SqlAgent.Templates;

namespace SqlAgent.Mcp;

public static class McpJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };
}

public sealed class McpToolHandler
{
    private readonly ISchemaProvider _schemaProvider;
    private readonly ITemplateRegistry _templates;
    private readonly ITemplateExecutor _templateExecutor;
    private readonly SqlAgentOrchestrator _readOnlyOrchestrator;
    private readonly IDmlExecutor? _dmlPreviewExecutor;
    private readonly GovernanceOptions _governance;
    private readonly IAuditLogger _audit;

    public McpToolHandler(
        ISchemaProvider schemaProvider,
        ITemplateRegistry templates,
        ITemplateExecutor templateExecutor,
        SqlAgentOrchestrator readOnlyOrchestrator,
        IDmlExecutor? dmlPreviewExecutor,
        GovernanceOptions governance,
        IAuditLogger audit)
    {
        _schemaProvider = schemaProvider;
        _templates = templates;
        _templateExecutor = templateExecutor;
        _readOnlyOrchestrator = readOnlyOrchestrator;
        _dmlPreviewExecutor = dmlPreviewExecutor;
        _governance = governance;
        _audit = audit;
    }

    public static JsonArray GetToolDefinitions(bool dmlPreviewEnabled)
    {
        var tools = new JsonArray
        {
            Tool("list_tables",
                "List visible SQL Server tables (governance-filtered; blocked tables are hidden).",
                ObjSchema(new JsonObject())),
            Tool("describe_table",
                "Return visible columns, primary keys, and foreign-key relationships for a table (blocked columns are hidden).",
                ObjSchema(new JsonObject
                {
                    ["table"] = Prop("string", "Table name, e.g. 'dbo.Orders' or 'Orders'.")
                }, "table")),
            Tool("list_templates",
                "List valid promoted V3 read-only query templates and their typed parameter schemas.",
                ObjSchema(new JsonObject())),
            Tool("run_template",
                "Execute a promoted V3 read-only query template deterministically with zero LLM calls and typed SqlParameter binding.",
                ObjSchema(new JsonObject
                {
                    ["id"] = Prop("string", "Template ID, e.g. 'monthly_revenue'."),
                    ["version"] = Prop("integer", "Optional pinned template version (defaults to latest valid)."),
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["description"] = "Key-value map of parameter values matching the template schema."
                    }
                }, "id")),
            Tool("ask_select",
                "Translate a plain-English question into a validated READ-ONLY T-SQL SELECT query using the local Ollama LLM, execute it, and return rows. Never performs writes even if DmlConfirm mode is enabled.",
                ObjSchema(new JsonObject
                {
                    ["question"] = Prop("string", "Plain-English database question."),
                    ["modelOverride"] = Prop("string", "Optional installed local Ollama model name."),
                    ["includeTables"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject { ["type"] = "string" },
                        ["description"] = "Optional table names to pin into the LLM prompt."
                    }
                }, "question")),
            Tool("explain_sql",
                "Explain a T-SQL query in plain English using the local Ollama LLM (SQL text only; no row data sent).",
                ObjSchema(new JsonObject
                {
                    ["sql"] = Prop("string", "T-SQL query to explain."),
                    ["modelOverride"] = Prop("string", "Optional installed local Ollama model name.")
                }, "sql"))
        };

        if (dmlPreviewEnabled)
        {
            tools.Add(Tool("preview_dml",
                "Dry-run an INSERT/UPDATE/DELETE statement inside BEGIN TRAN, report affected rows and sample before/after preview, and ALWAYS roll back. Does NOT return an approval token; commits require human approval in the local Web UI.",
                ObjSchema(new JsonObject
                {
                    ["sql"] = Prop("string", "Targeted T-SQL INSERT, UPDATE, or DELETE statement (WHERE required for UPDATE/DELETE)."),
                    ["reason"] = Prop("string", "Short description of why this change is being previewed.")
                }, "sql")));
        }

        return tools;
    }

    public async Task<(bool IsError, object Payload)> CallToolAsync(string name, JsonObject? args, CancellationToken ct)
    {
        try
        {
            return name switch
            {
                "list_tables" => await ListTablesAsync(ct),
                "describe_table" => await DescribeTableAsync(args, ct),
                "list_templates" => ListTemplates(),
                "run_template" => await RunTemplateAsync(args, ct),
                "ask_select" => await AskSelectAsync(args, ct),
                "explain_sql" => await ExplainSqlAsync(args, ct),
                "preview_dml" => await PreviewDmlAsync(args, ct),
                _ => throw new KeyNotFoundException($"Unknown MCP tool '{name}'.")
            };
        }
        catch (KeyNotFoundException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (true, new { error = ex.Message });
        }
    }

    private async Task<(bool, object)> ListTablesAsync(CancellationToken ct)
    {
        var raw = await _schemaProvider.GetSchemaAsync(false, ct);
        var visible = SqlServerSchemaProvider.ApplyGovernanceFilter(raw, _governance);
        return (false, new
        {
            database = visible.DatabaseName,
            tableCount = visible.Tables.Count,
            tables = visible.Tables
                .OrderBy(t => t.FullName, StringComparer.OrdinalIgnoreCase)
                .Select(t => new
                {
                    name = t.FullName,
                    estimatedRowCount = t.EstimatedRowCount,
                    columnCount = t.Columns.Count,
                    description = t.Description
                })
                .ToList()
        });
    }

    private async Task<(bool, object)> DescribeTableAsync(JsonObject? args, CancellationToken ct)
    {
        var tableArg = GetRequiredString(args, "table");
        var raw = await _schemaProvider.GetSchemaAsync(false, ct);
        var visible = SqlServerSchemaProvider.ApplyGovernanceFilter(raw, _governance);

        var parts = tableArg.Split('.', 2);
        var schemaName = parts.Length == 2 ? GovernanceOptions.Normalize(parts[0]) : "dbo";
        var tableName = parts.Length == 2 ? GovernanceOptions.Normalize(parts[1]) : GovernanceOptions.Normalize(parts[0]);

        var table = visible.FindTable(schemaName, tableName);
        if (table is null)
        {
            return (true, new { error = $"Table '{schemaName}.{tableName}' was not found or is blocked by governance policy." });
        }

        var fks = visible.ForeignKeys
            .Where(fk => string.Equals(fk.FromFullTable, table.FullName, StringComparison.OrdinalIgnoreCase)
                         || string.Equals(fk.ToFullTable, table.FullName, StringComparison.OrdinalIgnoreCase))
            .Select(fk => $"{fk.FromFullTable}.{fk.FromColumn} -> {fk.ToFullTable}.{fk.ToColumn}")
            .ToList();

        return (false, new
        {
            table = table.FullName,
            estimatedRowCount = table.EstimatedRowCount,
            description = table.Description,
            columns = table.Columns.Select(c => new
            {
                name = c.Name,
                dataType = c.DataType,
                isPrimaryKey = c.IsPrimaryKey,
                isNullable = c.IsNullable,
                isComputed = c.IsComputed,
                description = c.Description
            }).ToList(),
            foreignKeys = fks
        });
    }

    private (bool, object) ListTemplates()
    {
        var valid = _templates.ListAll()
            .Where(t => t.IsValid)
            .Select(t => new
            {
                id = t.Definition.Id,
                version = t.Definition.Version,
                description = t.Definition.Description,
                parameters = t.Definition.Parameters,
                maxRows = t.Definition.MaxRows,
                cacheTtlSeconds = t.Definition.CacheTtlSeconds,
                driftWarnings = t.DriftWarnings,
                tags = t.Definition.EffectiveTags
            })
            .ToList();

        return (false, new { count = valid.Count, templates = valid });
    }

    private async Task<(bool, object)> RunTemplateAsync(JsonObject? args, CancellationToken ct)
    {
        var id = GetRequiredString(args, "id");
        int? version = null;
        if (args?["version"] is JsonValue vVal && vVal.TryGetValue<int>(out var parsedVer))
        {
            version = parsedVer;
        }

        var tpl = version.HasValue ? _templates.Get(id, version.Value) : _templates.GetLatest(id);
        if (tpl is null)
        {
            return (true, new { error = $"Template '{id}'{(version.HasValue ? $" v{version}" : "")} not found." });
        }

        if (!tpl.IsValid)
        {
            return (true, new { error = $"Template '{id}' is quarantined.", details = tpl.IntegrityErrors });
        }

        Dictionary<string, JsonElement>? parameters = null;
        if (args?["parameters"] is JsonObject pObj)
        {
            parameters = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(pObj.ToJsonString(), McpJson.Options);
        }

        var response = await _templateExecutor.ExecuteAsync(
            tpl,
            new TemplateExecuteRequest(parameters),
            clientId: "mcp-local",
            ct);

        await _audit.WriteAsync(new AuditEntry(
            DateTimeOffset.UtcNow, _governance.Mode.ToString(), "mcp-local",
            $"mcp:run_template:{tpl.Definition.Id}:v{tpl.Definition.Version} (cacheHit={response.CacheHit})",
            [], null, true, [], 0, true, response.Result.RowCount, response.Result.WasTruncated,
            response.Result.ElapsedMilliseconds, null,
            Action: "MCP_TEMPLATE_EXEC", StatementKind: "Select"), ct);

        return (false, response);
    }

    private async Task<(bool, object)> AskSelectAsync(JsonObject? args, CancellationToken ct)
    {
        var question = GetRequiredString(args, "question");
        var modelOverride = args?["modelOverride"]?.GetValue<string>();
        List<string>? includeTables = null;
        if (args?["includeTables"] is JsonArray arr)
        {
            includeTables = arr.Select(n => n?.GetValue<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Cast<string>().ToList();
        }

        // _readOnlyOrchestrator is strictly configured with AgentMode.ReadOnly — never executes DML/DDL.
        var res = await _readOnlyOrchestrator.AskAsync(
            new AskRequest(question, Execute: true, ModelOverride: modelOverride, IncludeTables: includeTables),
            ct);

        return (!res.ValidationPassed || res.ExecutionError is not null, new
        {
            model = res.Model,
            sql = res.FinalSql,
            validationPassed = res.ValidationPassed,
            validationErrors = res.ValidationErrors,
            executionError = res.ExecutionError,
            selectedTables = res.SelectedTables,
            retryCount = res.RetryCount,
            totalElapsedMs = res.TotalElapsedMs,
            result = res.Result
        });
    }

    private async Task<(bool, object)> ExplainSqlAsync(JsonObject? args, CancellationToken ct)
    {
        var sql = GetRequiredString(args, "sql");
        var modelOverride = args?["modelOverride"]?.GetValue<string>();
        var res = await _readOnlyOrchestrator.ExplainSqlAsync(new ExplainRequest(sql, modelOverride), ct);
        return (false, res);
    }

    private async Task<(bool, object)> PreviewDmlAsync(JsonObject? args, CancellationToken ct)
    {
        if (_governance.Mode != AgentMode.DmlConfirm || _dmlPreviewExecutor is null)
        {
            return (true, new { error = "preview_dml is disabled while Governance Mode is ReadOnly." });
        }

        var sql = GetRequiredString(args, "sql");
        var reason = args?["reason"]?.GetValue<string>() ?? "[mcp preview_dml]";

        var rawSchema = await _schemaProvider.GetSchemaAsync(false, ct);
        var validator = new TSqlAstValidator(_governance);
        var validation = validator.Validate(sql, rawSchema);

        if (!validation.IsValid)
        {
            return (true, new { error = "DML validation failed.", details = validation.Errors });
        }

        if (validation.StatementKind is not (SqlStatementKind.Insert or SqlStatementKind.Update or SqlStatementKind.Delete))
        {
            return (true, new { error = $"Expected INSERT, UPDATE, or DELETE statement, got {validation.StatementKind}." });
        }

        var preview = await _dmlPreviewExecutor.PreviewAsync(validation, reason, "mcp-local", ct);

        await _audit.WriteAsync(new AuditEntry(
            DateTimeOffset.UtcNow, _governance.Mode.ToString(), "mcp-local", reason,
            validation.ReferencedTables, validation.NormalizedSql,
            true, [], 0, true, preview.AffectedRows, false, preview.ElapsedMilliseconds, null,
            Action: "MCP_DML_PREVIEW", StatementKind: preview.StatementKind.ToString()), ct);

        // Intentionally omit approval token so autonomous MCP clients can NEVER commit DML.
        return (false, new
        {
            rolledBack = preview.RolledBack,
            statementKind = preview.StatementKind,
            targetTable = preview.TargetTable,
            affectedRows = preview.AffectedRows,
            exceedsMaxRows = preview.ExceedsMaxRows,
            maxAffectedRows = preview.MaxAffectedRows,
            beforeRows = preview.BeforeRows,
            afterRows = preview.AfterRows,
            note = "Dry-run ALWAYS rolled back. Autonomous MCP clients cannot commit DML; execute approved changes in the local Web UI."
        });
    }

    private static string GetRequiredString(JsonObject? args, string key)
    {
        var val = args?[key]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(val))
        {
            throw new ArgumentException($"Missing required string argument '{key}'.");
        }

        return val.Trim();
    }

    private static JsonObject Tool(string name, string description, JsonObject inputSchema) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["inputSchema"] = inputSchema
    };

    private static JsonObject ObjSchema(JsonObject properties, params string[] required)
    {
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties
        };

        if (required.Length > 0)
        {
            var reqArr = new JsonArray();
            foreach (var r in required)
            {
                reqArr.Add(r);
            }
            schema["required"] = reqArr;
        }

        return schema;
    }

    private static JsonObject Prop(string type, string description) => new()
    {
        ["type"] = type,
        ["description"] = description
    };
}
