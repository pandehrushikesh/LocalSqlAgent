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

public sealed record SqlValidationResult(
    bool IsValid,
    string NormalizedSql,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> PassedChecks,
    IReadOnlyList<string> ReferencedTables,
    bool HasExplicitRowLimit)
{
    public static SqlValidationResult Success(
        string sql,
        IReadOnlyList<string> passedChecks,
        IReadOnlyList<string> referencedTables,
        bool hasExplicitRowLimit)
        => new(true, sql, [], passedChecks, referencedTables, hasExplicitRowLimit);

    public static SqlValidationResult Failure(
        string sql,
        IReadOnlyList<string> errors,
        IReadOnlyList<string> passedChecks,
        IReadOnlyList<string> referencedTables)
        => new(false, sql, errors, passedChecks, referencedTables, false);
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
    string? ExecutionError);

public sealed record AskRequest(
    string Question,
    bool Execute = true,
    string? ModelOverride = null,
    IReadOnlyList<string>? IncludeTables = null);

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
    string? ExecutionError);
