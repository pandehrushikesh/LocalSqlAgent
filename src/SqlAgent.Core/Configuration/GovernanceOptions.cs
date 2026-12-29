namespace SqlAgent.Core.Configuration;

public enum AgentMode
{
    ReadOnly = 0,
    // Reserved for V2 (DML with dry-run + explicit human approval)
    DmlConfirm = 1
}

public sealed class GovernanceOptions
{
    public const string SectionName = "Governance";

    public AgentMode Mode { get; set; } = AgentMode.ReadOnly;
    public int MaxRows { get; set; } = 500;
    public int CommandTimeoutSeconds { get; set; } = 15;
    public int MaxRetries { get; set; } = 2;
    public bool EnforceLoopbackOnly { get; set; } = true;

    public DmlOptions Dml { get; set; } = new();

    public List<string> AllowedSchemas { get; set; } = ["dbo"];
    public List<string> BlockedSchemas { get; set; } = [];
    public List<string> BlockedTables { get; set; } = [];

    /// <summary>
    /// Format: "schema.table.column" (case-insensitive) or "table.column" (assumes dbo).
    /// Blocked columns are hidden from the LLM prompt AND rejected by the ScriptDom AST validator.
    /// Any SELECT * on a table that contains a blocked column is also rejected.
    /// </summary>
    public List<string> BlockedColumns { get; set; } = [];

    /// <summary>
    /// Format: "schema.table.column" or "table.column". Masked in returned UI result rows.
    /// Note: prefer BlockedColumns when the agent must not even filter/aggregate on a value.
    /// </summary>
    public List<string> MaskedColumns { get; set; } = [];

    public AuditLogOptions AuditLog { get; set; } = new();

    public bool IsSchemaAllowed(string schema)
    {
        var s = Normalize(schema);
        if (BlockedSchemas.Any(b => string.Equals(Normalize(b), s, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (AllowedSchemas.Count == 0)
        {
            return true;
        }

        return AllowedSchemas.Any(a => string.Equals(Normalize(a), s, StringComparison.OrdinalIgnoreCase));
    }

    public bool IsTableBlocked(string schema, string table)
    {
        if (!IsSchemaAllowed(schema))
        {
            return true;
        }

        var full = $"{Normalize(schema)}.{Normalize(table)}";
        var bare = Normalize(table);
        return BlockedTables.Any(b =>
        {
            var nb = Normalize(b);
            return string.Equals(nb, full, StringComparison.OrdinalIgnoreCase)
                || (string.Equals(Normalize(schema), "dbo", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(nb, bare, StringComparison.OrdinalIgnoreCase));
        });
    }

    public bool IsColumnBlocked(string schema, string table, string column)
        => MatchesColumnRule(BlockedColumns, schema, table, column);

    public bool IsColumnMasked(string schema, string table, string column)
        => MatchesColumnRule(MaskedColumns, schema, table, column);

    public bool TableHasBlockedColumns(string schema, string table)
    {
        var fullPrefix = $"{Normalize(schema)}.{Normalize(table)}.";
        var isDbo = string.Equals(Normalize(schema), "dbo", StringComparison.OrdinalIgnoreCase);
        var barePrefix = $"{Normalize(table)}.";

        return BlockedColumns.Any(rule =>
        {
            var nr = Normalize(rule);
            return nr.StartsWith(fullPrefix, StringComparison.OrdinalIgnoreCase)
                || (isDbo && nr.StartsWith(barePrefix, StringComparison.OrdinalIgnoreCase) && nr.Count(c => c == '.') == 1);
        });
    }

    public HashSet<string> GetBlockedColumnNames(string schema, string table)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fullPrefix = $"{Normalize(schema)}.{Normalize(table)}.";
        var isDbo = string.Equals(Normalize(schema), "dbo", StringComparison.OrdinalIgnoreCase);
        var barePrefix = $"{Normalize(table)}.";

        foreach (var rule in BlockedColumns)
        {
            var nr = Normalize(rule);
            if (nr.StartsWith(fullPrefix, StringComparison.OrdinalIgnoreCase))
            {
                result.Add(nr[fullPrefix.Length..]);
            }
            else if (isDbo && nr.StartsWith(barePrefix, StringComparison.OrdinalIgnoreCase) && nr.Count(c => c == '.') == 1)
            {
                result.Add(nr[barePrefix.Length..]);
            }
        }

        return result;
    }

    private static bool MatchesColumnRule(IEnumerable<string> rules, string schema, string table, string column)
    {
        var full = $"{Normalize(schema)}.{Normalize(table)}.{Normalize(column)}";
        var twoPart = $"{Normalize(table)}.{Normalize(column)}";
        var isDbo = string.Equals(Normalize(schema), "dbo", StringComparison.OrdinalIgnoreCase);

        return rules.Any(rule =>
        {
            var nr = Normalize(rule);
            return string.Equals(nr, full, StringComparison.OrdinalIgnoreCase)
                || (isDbo && string.Equals(nr, twoPart, StringComparison.OrdinalIgnoreCase));
        });
    }

    public static string Normalize(string identifier)
        => identifier.Trim().Trim('[', ']');
}

public sealed class DmlOptions
{
    /// <summary>
    /// When true (default), UPDATE and DELETE statements without a WHERE clause are rejected at AST level.
    /// </summary>
    public bool RequireWhereClause { get; set; } = true;

    /// <summary>
    /// Maximum rows a single DML statement is allowed to affect. Exceeding this blocks approval & rolls back.
    /// </summary>
    public int MaxAffectedRows { get; set; } = 100;

    /// <summary>
    /// Maximum sample rows returned in dry-run before/after previews (never logged to audit.jsonl).
    /// </summary>
    public int PreviewSampleRows { get; set; } = 20;

    /// <summary>
    /// Lifetime (in seconds) of a single-use dry-run approval token.
    /// </summary>
    public int ApprovalTimeoutSeconds { get; set; } = 300;

    /// <summary>
    /// Optional explicit allowlist of writable tables ("schema.table" or "table" for dbo).
    /// Empty means any non-blocked table in AllowedSchemas.
    /// </summary>
    public List<string> AllowedWriteTables { get; set; } = [];

    /// <summary>
    /// Tables that can be queried with SELECT but never modified by INSERT/UPDATE/DELETE.
    /// </summary>
    public List<string> BlockedWriteTables { get; set; } = [];

    public bool IsTableWriteAllowed(string schema, string table)
    {
        var full = $"{GovernanceOptions.Normalize(schema)}.{GovernanceOptions.Normalize(table)}";
        var bare = GovernanceOptions.Normalize(table);
        var isDbo = string.Equals(GovernanceOptions.Normalize(schema), "dbo", StringComparison.OrdinalIgnoreCase);

        if (BlockedWriteTables.Any(b => MatchesTable(b, full, bare, isDbo)))
        {
            return false;
        }

        if (AllowedWriteTables.Count == 0)
        {
            return true;
        }

        return AllowedWriteTables.Any(a => MatchesTable(a, full, bare, isDbo));
    }

    private static bool MatchesTable(string rule, string full, string bare, bool isDbo)
    {
        var nr = GovernanceOptions.Normalize(rule);
        return string.Equals(nr, full, StringComparison.OrdinalIgnoreCase)
            || (isDbo && string.Equals(nr, bare, StringComparison.OrdinalIgnoreCase));
    }
}

public enum V3ExposureMode
{
    /// <summary>
    /// Default safest mode: binds to 127.0.0.1 only. Operator UI + V3 templates stay local.
    /// </summary>
    LoopbackOnly = 0,

    /// <summary>
    /// Opt-in LAN/external app mode: ONLY /api/v3/health and /api/v3/templates/* are reachable from non-loopback IPs,
    /// with mandatory per-client SHA-256 API keys and rate limiting. All LLM/DML/UI endpoints remain loopback-only.
    /// </summary>
    LanAppOnly = 1
}

public sealed class V3Options
{
    public const string SectionName = "V3";

    public V3ExposureMode ExposureMode { get; set; } = V3ExposureMode.LoopbackOnly;
    public string TemplatesDirectory { get; set; } = "../../templates";
    public bool RequireApiKeyOnTemplates { get; set; } = false;
    public bool AllowHttpInLanMode { get; set; } = false;
    public int DefaultRateLimitPerMinute { get; set; } = 60;
    public int DefaultCacheTtlSeconds { get; set; } = 0;
    public List<V3ClientOptions> Clients { get; set; } = [];
}

public sealed class V3ClientOptions
{
    public string ClientId { get; set; } = string.Empty;
    /// <summary>
    /// Lowercase hex SHA-256 hash of the client's plaintext API key (never store plaintext keys in config).
    /// </summary>
    public string ApiKeySha256 { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public int? RateLimitPerMinute { get; set; }
    /// <summary>
    /// Template IDs this client may execute. Use ["*"] to allow any template whose AllowedClients permits this client.
    /// </summary>
    public List<string> AllowedTemplates { get; set; } = [];
}

public sealed class AuditLogOptions
{
    public bool Enabled { get; set; } = true;
    public string Path { get; set; } = "logs/audit.jsonl";
    public bool StorePrompt { get; set; } = true;
    public bool StoreSql { get; set; } = true;
}

public sealed class OllamaOptions
{
    public const string SectionName = "Ollama";

    public string BaseUrl { get; set; } = "http://127.0.0.1:11434";
    public string Model { get; set; } = "qwen2.5-coder:7b";
    public int ContextWindow { get; set; } = 4096;
    public double Temperature { get; set; } = 0.0;
    public int TimeoutSeconds { get; set; } = 120;
    public int MaxTablesInPrompt { get; set; } = 6;
    /// <summary>
    /// When the visible schema has at most this many tables, always include the full schema
    /// in a deterministic order so Ollama reuses its CPU KV cache across consecutive queries.
    /// </summary>
    public int FullSchemaCacheThreshold { get; set; } = 12;
    public string KeepAlive { get; set; } = "15m";
    /// <summary>
    /// Optional Ollama thinking toggle (e.g. false for qwen3 models to skip slow reasoning blocks).
    /// </summary>
    public bool? DisableThinkingForReasoningModels { get; set; } = true;
}

public sealed class SemanticHints
{
    public string? DatabaseDescription { get; set; }
    public Dictionary<string, string> Glossary { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> TableHints { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public static class LoopbackGuard
{
    public static bool IsLoopbackUri(Uri uri)
    {
        if (uri.IsLoopback)
        {
            return true;
        }

        var host = uri.Host;
        return string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, "::1", StringComparison.OrdinalIgnoreCase);
    }

    public static void EnsureLoopback(Uri uri, bool enforceLoopbackOnly, string purpose)
    {
        if (enforceLoopbackOnly && !IsLoopbackUri(uri))
        {
            throw new InvalidOperationException(
                $"Privacy policy violation: {purpose} must use a loopback address (localhost / 127.0.0.1 / ::1), got '{uri}'.");
        }
    }
}
