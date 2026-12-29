namespace SqlAgent.Core.Models;

public sealed record DatabaseSchema(
    string DatabaseName,
    DateTimeOffset CapturedAtUtc,
    IReadOnlyList<TableSchema> Tables,
    IReadOnlyList<ForeignKeyInfo> ForeignKeys)
{
    public TableSchema? FindTable(string schema, string name)
        => Tables.FirstOrDefault(t =>
            string.Equals(t.Schema, schema, StringComparison.OrdinalIgnoreCase)
            && string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
}

public sealed record TableSchema(
    string Schema,
    string Name,
    string? Description,
    long EstimatedRowCount,
    IReadOnlyList<ColumnSchema> Columns)
{
    public string FullName => $"{Schema}.{Name}";
}

public sealed record ColumnSchema(
    string Name,
    string DataType,
    bool IsNullable,
    bool IsPrimaryKey,
    bool IsIdentity,
    bool IsComputed,
    string? Description);

public sealed record ForeignKeyInfo(
    string Name,
    string FromSchema,
    string FromTable,
    string FromColumn,
    string ToSchema,
    string ToTable,
    string ToColumn)
{
    public string FromFullTable => $"{FromSchema}.{FromTable}";
    public string ToFullTable => $"{ToSchema}.{ToTable}";
}

public enum SqlStatementKind
{
    Select = 0,
    Insert = 1,
    Update = 2,
    Delete = 3,
    Other = 4
}

public sealed record SqlValidationResult(
    bool IsValid,
    string NormalizedSql,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> PassedChecks,
    IReadOnlyList<string> ReferencedTables,
    bool HasExplicitRowLimit,
    IReadOnlyList<int>? MaskedOutputIndices = null,
    IReadOnlyList<string>? MaskedOutputLabels = null,
    SqlStatementKind StatementKind = SqlStatementKind.Select,
    string? TargetTable = null,
    string? PreviewSelectSql = null,
    IReadOnlyList<int>? PreviewMaskedIndices = null)
{
    public IReadOnlyList<int> EffectiveMaskedOutputIndices => MaskedOutputIndices ?? [];
    public IReadOnlyList<string> EffectiveMaskedOutputLabels => MaskedOutputLabels ?? [];
    public IReadOnlyList<int> EffectivePreviewMaskedIndices => PreviewMaskedIndices ?? [];

    public static SqlValidationResult Success(
        string sql,
        IReadOnlyList<string> passedChecks,
        IReadOnlyList<string> referencedTables,
        bool hasExplicitRowLimit,
        IReadOnlyList<int>? maskedOutputIndices = null,
        IReadOnlyList<string>? maskedOutputLabels = null,
        SqlStatementKind statementKind = SqlStatementKind.Select,
        string? targetTable = null,
        string? previewSelectSql = null,
        IReadOnlyList<int>? previewMaskedIndices = null)
        => new(
            true,
            sql,
            [],
            passedChecks,
            referencedTables,
            hasExplicitRowLimit,
            maskedOutputIndices ?? [],
            maskedOutputLabels ?? [],
            statementKind,
            targetTable,
            previewSelectSql,
            previewMaskedIndices ?? []);

    public static SqlValidationResult Failure(
        string sql,
        IReadOnlyList<string> errors,
        IReadOnlyList<string> passedChecks,
        IReadOnlyList<string> referencedTables,
        SqlStatementKind statementKind = SqlStatementKind.Other,
        string? targetTable = null)
        => new(false, sql, errors, passedChecks, referencedTables, false, [], [], statementKind, targetTable, null, []);
}

public sealed record QueryExecutionResult(
    IReadOnlyList<string> Columns,
    IReadOnlyList<object?[]> Rows,
    int RowCount,
    bool WasTruncated,
    long ElapsedMilliseconds,
    IReadOnlyList<string> MaskedColumnsApplied);

public sealed record AuditEntry(
    DateTimeOffset TimestampUtc,
    string Mode,
    string Model,
    string? Prompt,
    IReadOnlyList<string> SelectedTables,
    string? GeneratedSql,
    bool ValidationPassed,
    IReadOnlyList<string> ValidationErrors,
    int RetryCount,
    bool Executed,
    int? RowCount,
    bool? Truncated,
    long? ElapsedMilliseconds,
    string? ExecutionError,
    string? Action = null,
    string? StatementKind = null);

public sealed record DmlPreviewResult(
    string Token,
    string Sql,
    string SqlSha256,
    SqlStatementKind StatementKind,
    string? TargetTable,
    int AffectedRows,
    bool ExceedsMaxRows,
    int MaxAffectedRows,
    DateTimeOffset? ExpiresAtUtc,
    bool RolledBack,
    QueryExecutionResult? BeforeRows,
    QueryExecutionResult? AfterRows,
    long ElapsedMilliseconds,
    string? Note);

public sealed record DmlCommitRequest(string Token, string SqlSha256);

public sealed record DmlCancelRequest(string Token);

public sealed record DmlCommitResult(
    bool Committed,
    string Message,
    int? RowsAffected,
    int? ExpectedAffectedRows,
    long ElapsedMilliseconds,
    string? Error);

public sealed record AskRequest(
    string Question,
    bool Execute = true,
    string? ModelOverride = null,
    IReadOnlyList<string>? IncludeTables = null,
    string? PreviousQuestion = null,
    string? PreviousSql = null);

public sealed record ExplainRequest(
    string Sql,
    string? ModelOverride = null);

public sealed record ExplainResponse(
    string Sql,
    string Model,
    string Explanation,
    long ElapsedMs);

public sealed record AttemptTrace(
    int AttemptNumber,
    string Sql,
    bool ValidationPassed,
    IReadOnlyList<string> ValidationErrors,
    string? ExecutionError,
    long LlmElapsedMs);

public sealed record AskResponse(
    string Question,
    string Model,
    string FinalSql,
    bool ValidationPassed,
    IReadOnlyList<string> PassedChecks,
    IReadOnlyList<string> ValidationErrors,
    IReadOnlyList<string> SelectedTables,
    int RetryCount,
    long TotalElapsedMs,
    IReadOnlyList<AttemptTrace> Attempts,
    QueryExecutionResult? Result,
    string? ExecutionError,
    SqlStatementKind StatementKind = SqlStatementKind.Select,
    DmlPreviewResult? DmlPreview = null);
