using System.Diagnostics;
using SqlAgent.Core.Configuration;
using SqlAgent.Core.Models;
using SqlAgent.Execution;
using SqlAgent.Llm;
using SqlAgent.Schema;
using SqlAgent.Security;

namespace SqlAgent.Application;

/// <summary>
/// Reusable orchestration layer shared across SqlAgent.Web, future MCP servers, VS Code backends, and desktop hosts.
/// </summary>
public sealed class SqlAgentOrchestrator
{
    private readonly ISchemaProvider _schemaProvider;
    private readonly SchemaRetriever _retriever;
    private readonly ILlmClient _llm;
    private readonly ISqlValidator _validator;
    private readonly ISqlQueryExecutor _executor;
    private readonly IDmlExecutor _dmlExecutor;
    private readonly IDmlPreviewStore _previewStore;
    private readonly IAuditLogger _audit;
    private readonly GovernanceOptions _governance;
    private readonly OllamaOptions _ollamaOptions;
    private readonly SemanticHints? _hints;

    public SqlAgentOrchestrator(
        ISchemaProvider schemaProvider,
        SchemaRetriever retriever,
        ILlmClient llm,
        ISqlValidator validator,
        ISqlQueryExecutor executor,
        IDmlExecutor dmlExecutor,
        IDmlPreviewStore previewStore,
        IAuditLogger audit,
        GovernanceOptions governance,
        OllamaOptions ollamaOptions,
        SemanticHints? hints)
    {
        _schemaProvider = schemaProvider;
        _retriever = retriever;
        _llm = llm;
        _validator = validator;
        _executor = executor;
        _dmlExecutor = dmlExecutor;
        _previewStore = previewStore;
        _audit = audit;
        _governance = governance;
        _ollamaOptions = ollamaOptions;
        _hints = hints;
    }

    public async Task<DatabaseSchema> GetVisibleSchemaAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        var raw = await _schemaProvider.GetSchemaAsync(forceRefresh, ct);
        return SqlServerSchemaProvider.ApplyGovernanceFilter(raw, _governance);
    }

    public async Task<AskResponse> AskAsync(AskRequest request, CancellationToken ct = default)
    {
        var totalSw = Stopwatch.StartNew();
        var rawSchema = await _schemaProvider.GetSchemaAsync(false, ct);
        var visibleSchema = SqlServerSchemaProvider.ApplyGovernanceFilter(rawSchema, _governance);

        var subset = _retriever.SelectRelevant(
            visibleSchema,
            request.Question,
            _hints,
            _ollamaOptions.MaxTablesInPrompt,
            request.IncludeTables,
            _ollamaOptions.FullSchemaCacheThreshold);

        var selectedTableNames = subset.Tables.Select(t => t.FullName).ToList();
        var systemPrompt = TSqlPromptBuilder.BuildSystemPrompt(_governance.MaxRows, _governance.Mode);
        var baseUserPrompt = TSqlPromptBuilder.BuildUserPrompt(
            request.Question,
            subset,
            _hints,
            request.PreviousQuestion,
            request.PreviousSql);

        var maxAttempts = 1 + Math.Max(0, _governance.MaxRetries);
        var attempts = new List<AttemptTrace>();

        var currentPrompt = baseUserPrompt;
        var activeModel = string.IsNullOrWhiteSpace(request.ModelOverride)
            ? _ollamaOptions.Model
            : request.ModelOverride.Trim();

        string finalSql = string.Empty;
        SqlValidationResult? lastValidation = null;
        QueryExecutionResult? execResult = null;
        DmlPreviewResult? dmlPreview = null;
        string? executionError = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var retryTemp = attempt > 1 ? Math.Max(_ollamaOptions.Temperature, 0.25) : (double?)null;
            var completion = await _llm.GenerateAsync(systemPrompt, currentPrompt, activeModel, retryTemp, ct);
            activeModel = completion.Model;
            finalSql = TSqlPromptBuilder.ExtractSql(completion.Text);

            var validation = _validator.Validate(finalSql, rawSchema);
            lastValidation = validation;

            if (!validation.IsValid)
            {
                attempts.Add(new AttemptTrace(
                    attempt,
                    finalSql,
                    false,
                    validation.Errors,
                    null,
                    completion.ElapsedMs));

                if (attempt < maxAttempts)
                {
                    currentPrompt = TSqlPromptBuilder.BuildRetryPrompt(baseUserPrompt, finalSql, validation.Errors);
                    continue;
                }

                break;
            }

            if (!request.Execute)
            {
                attempts.Add(new AttemptTrace(attempt, finalSql, true, [], null, completion.ElapsedMs));
                break;
            }

            try
            {
                executionError = null;
                if (validation.StatementKind is SqlStatementKind.Insert or SqlStatementKind.Update or SqlStatementKind.Delete)
                {
                    // Never auto-commit DML: always dry-run inside BEGIN TRAN and roll back.
                    dmlPreview = await _dmlExecutor.PreviewAsync(validation, request.Question, activeModel, ct);
                }
                else
                {
                    execResult = await _executor.ExecuteSelectAsync(validation.NormalizedSql, validation.EffectiveMaskedOutputIndices, ct);
                }

                attempts.Add(new AttemptTrace(attempt, finalSql, true, [], null, completion.ElapsedMs));
                break;
            }
            catch (Exception ex)
            {
                executionError = ex.Message;
                attempts.Add(new AttemptTrace(attempt, finalSql, true, [], executionError, completion.ElapsedMs));

                if (attempt < maxAttempts)
                {
                    currentPrompt = TSqlPromptBuilder.BuildRetryPrompt(
                        baseUserPrompt,
                        finalSql,
                        [$"SQL Server execution error: {ex.Message}"]);
                    continue;
                }

                break;
            }
        }

        totalSw.Stop();

        var validationPassed = lastValidation?.IsValid ?? false;
        var retryCount = Math.Max(0, attempts.Count - 1);
        var stmtKind = lastValidation?.StatementKind ?? SqlStatementKind.Select;
        var isDml = stmtKind is SqlStatementKind.Insert or SqlStatementKind.Update or SqlStatementKind.Delete;

        await _audit.WriteAsync(new AuditEntry(
            TimestampUtc: DateTimeOffset.UtcNow,
            Mode: _governance.Mode.ToString(),
            Model: activeModel,
            Prompt: request.Question,
            SelectedTables: selectedTableNames,
            GeneratedSql: finalSql,
            ValidationPassed: validationPassed,
            ValidationErrors: lastValidation?.Errors ?? [],
            RetryCount: retryCount,
            Executed: request.Execute && validationPassed,
            RowCount: dmlPreview?.AffectedRows ?? execResult?.RowCount,
            Truncated: execResult?.WasTruncated,
            ElapsedMilliseconds: totalSw.ElapsedMilliseconds,
            ExecutionError: executionError,
            Action: isDml ? (request.Execute ? "DML_PREVIEW" : "DML_GENERATE") : "SELECT",
            StatementKind: stmtKind.ToString()), ct);

        return new AskResponse(
            Question: request.Question,
            Model: activeModel,
            FinalSql: finalSql,
            ValidationPassed: validationPassed,
            PassedChecks: lastValidation?.PassedChecks ?? [],
            ValidationErrors: lastValidation?.Errors ?? [],
            SelectedTables: selectedTableNames,
            RetryCount: retryCount,
            TotalElapsedMs: totalSw.ElapsedMilliseconds,
            Attempts: attempts,
            Result: execResult,
            ExecutionError: executionError,
            StatementKind: stmtKind,
            DmlPreview: dmlPreview);
    }

    public async Task<AskResponse> RunValidatedSqlAsync(string sql, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var rawSchema = await _schemaProvider.GetSchemaAsync(false, ct);
        var validation = _validator.Validate(sql, rawSchema);

        QueryExecutionResult? execResult = null;
        DmlPreviewResult? dmlPreview = null;
        string? executionError = null;
        var isDml = validation.StatementKind is SqlStatementKind.Insert or SqlStatementKind.Update or SqlStatementKind.Delete;

        if (validation.IsValid)
        {
            try
            {
                if (isDml)
                {
                    dmlPreview = await _dmlExecutor.PreviewAsync(validation, "[manual DML preview]", "manual-sql", ct);
                }
                else
                {
                    execResult = await _executor.ExecuteSelectAsync(validation.NormalizedSql, validation.EffectiveMaskedOutputIndices, ct);
                }
            }
            catch (Exception ex)
            {
                executionError = ex.Message;
            }
        }

        sw.Stop();

        await _audit.WriteAsync(new AuditEntry(
            TimestampUtc: DateTimeOffset.UtcNow,
            Mode: _governance.Mode.ToString(),
            Model: "manual-sql",
            Prompt: "[manual SQL execution]",
            SelectedTables: validation.ReferencedTables,
            GeneratedSql: validation.NormalizedSql,
            ValidationPassed: validation.IsValid,
            ValidationErrors: validation.Errors,
            RetryCount: 0,
            Executed: validation.IsValid,
            RowCount: dmlPreview?.AffectedRows ?? execResult?.RowCount,
            Truncated: execResult?.WasTruncated,
            ElapsedMilliseconds: sw.ElapsedMilliseconds,
            ExecutionError: executionError,
            Action: isDml ? "DML_PREVIEW" : "SELECT",
            StatementKind: validation.StatementKind.ToString()), ct);

        return new AskResponse(
            Question: "[manual SQL]",
            Model: "manual-sql",
            FinalSql: validation.NormalizedSql,
            ValidationPassed: validation.IsValid,
            PassedChecks: validation.PassedChecks,
            ValidationErrors: validation.Errors,
            SelectedTables: validation.ReferencedTables,
            RetryCount: 0,
            TotalElapsedMs: sw.ElapsedMilliseconds,
            Attempts: [new AttemptTrace(1, validation.NormalizedSql, validation.IsValid, validation.Errors, executionError, 0)],
            Result: execResult,
            ExecutionError: executionError,
            StatementKind: validation.StatementKind,
            DmlPreview: dmlPreview);
    }

    public async Task<DmlCommitResult> CommitDmlAsync(DmlCommitRequest request, CancellationToken ct = default)
    {
        if (_governance.Mode != AgentMode.DmlConfirm)
        {
            return new DmlCommitResult(false, "DML commits are disabled while Mode is ReadOnly.", null, null, 0, "READ_ONLY_MODE");
        }

        var approval = _previewStore.Consume(request.Token);
        if (approval is null)
        {
            return new DmlCommitResult(false, "Approval token is invalid, expired, or already used. Run a new dry-run preview.", null, null, 0, "INVALID_OR_EXPIRED_TOKEN");
        }

        if (!string.Equals(approval.SqlSha256, request.SqlSha256, StringComparison.OrdinalIgnoreCase))
        {
            await _audit.WriteAsync(new AuditEntry(
                DateTimeOffset.UtcNow, _governance.Mode.ToString(), approval.Model, approval.Prompt,
                approval.TargetTable is null ? [] : [approval.TargetTable], approval.ExactSql,
                false, ["SQL SHA-256 hash mismatch on commit."], 0, false, null, null, 0, "SQL_HASH_MISMATCH",
                Action: "DML_COMMIT_ABORTED", StatementKind: approval.StatementKind.ToString()), ct);

            return new DmlCommitResult(false, "SQL hash mismatch — commit rejected.", null, approval.ExpectedAffectedRows, 0, "SQL_HASH_MISMATCH");
        }

        // Defense-in-depth: re-validate AST immediately before committing
        var rawSchema = await _schemaProvider.GetSchemaAsync(false, ct);
        var revalidation = _validator.Validate(approval.ExactSql, rawSchema);
        if (!revalidation.IsValid || revalidation.StatementKind != approval.StatementKind)
        {
            await _audit.WriteAsync(new AuditEntry(
                DateTimeOffset.UtcNow, _governance.Mode.ToString(), approval.Model, approval.Prompt,
                revalidation.ReferencedTables, approval.ExactSql,
                false, revalidation.Errors, 0, false, null, null, 0, "REVALIDATION_FAILED",
                Action: "DML_COMMIT_ABORTED", StatementKind: approval.StatementKind.ToString()), ct);

            return new DmlCommitResult(false, "Re-validation failed before commit.", null, approval.ExpectedAffectedRows, 0, string.Join(" | ", revalidation.Errors));
        }

        var result = await _dmlExecutor.CommitAsync(approval, ct);

        await _audit.WriteAsync(new AuditEntry(
            DateTimeOffset.UtcNow, _governance.Mode.ToString(), approval.Model, approval.Prompt,
            revalidation.ReferencedTables, approval.ExactSql,
            true, [], 0, result.Committed, result.RowsAffected, false, result.ElapsedMilliseconds, result.Error,
            Action: result.Committed ? "DML_COMMIT" : "DML_COMMIT_ABORTED",
            StatementKind: approval.StatementKind.ToString()), ct);

        return result;
    }

    public async Task<bool> CancelDmlAsync(string token, CancellationToken ct = default)
    {
        var removed = _previewStore.Remove(token);
        if (removed is null)
        {
            return false;
        }

        await _audit.WriteAsync(new AuditEntry(
            DateTimeOffset.UtcNow, _governance.Mode.ToString(), removed.Model, removed.Prompt,
            removed.TargetTable is null ? [] : [removed.TargetTable], removed.ExactSql,
            true, [], 0, false, removed.ExpectedAffectedRows, false, 0, null,
            Action: "DML_CANCELLED", StatementKind: removed.StatementKind.ToString()), ct);

        return true;
    }

    public async Task<ExplainResponse> ExplainSqlAsync(ExplainRequest request, CancellationToken ct = default)
    {
        var activeModel = string.IsNullOrWhiteSpace(request.ModelOverride)
            ? _ollamaOptions.Model
            : request.ModelOverride.Trim();

        var systemPrompt = TSqlPromptBuilder.BuildExplainSystemPrompt();
        var userPrompt = TSqlPromptBuilder.BuildExplainUserPrompt(request.Sql.Trim());
        var completion = await _llm.GenerateAsync(systemPrompt, userPrompt, activeModel, temperatureOverride: 0.1, ct);

        return new ExplainResponse(
            Sql: request.Sql.Trim(),
            Model: completion.Model,
            Explanation: completion.Text.Trim(),
            ElapsedMs: completion.ElapsedMs);
    }
}
