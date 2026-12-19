using System.Diagnostics;
using SqlAgent.Core.Configuration;
using SqlAgent.Core.Models;
using SqlAgent.Execution;
using SqlAgent.Llm;
using SqlAgent.Schema;
using SqlAgent.Security;

namespace SqlAgent.Web.Services;

public sealed class SqlAgentOrchestrator
{
    private readonly ISchemaProvider _schemaProvider;
    private readonly SchemaRetriever _retriever;
    private readonly ILlmClient _llm;
    private readonly ISqlValidator _validator;
    private readonly ISqlQueryExecutor _executor;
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
            request.IncludeTables);

        var selectedTableNames = subset.Tables.Select(t => t.FullName).ToList();
        var systemPrompt = TSqlPromptBuilder.BuildSystemPrompt(_governance.MaxRows);
        var baseUserPrompt = TSqlPromptBuilder.BuildUserPrompt(request.Question, subset, _hints);

        var maxAttempts = 1 + Math.Max(0, _governance.MaxRetries);
        var attempts = new List<AttemptTrace>();

        var currentPrompt = baseUserPrompt;
        var activeModel = string.IsNullOrWhiteSpace(request.ModelOverride)
            ? _ollamaOptions.Model
            : request.ModelOverride.Trim();

        string finalSql = string.Empty;
        SqlValidationResult? lastValidation = null;
        QueryExecutionResult? execResult = null;
        string? executionError = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var completion = await _llm.GenerateAsync(systemPrompt, currentPrompt, activeModel, ct);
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
                execResult = await _executor.ExecuteSelectAsync(validation.NormalizedSql, ct);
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
            RowCount: execResult?.RowCount,
            Truncated: execResult?.WasTruncated,
            ElapsedMilliseconds: totalSw.ElapsedMilliseconds,
            ExecutionError: executionError), ct);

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
            ExecutionError: executionError);
    }

    public async Task<AskResponse> RunValidatedSqlAsync(string sql, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var rawSchema = await _schemaProvider.GetSchemaAsync(false, ct);
        var validation = _validator.Validate(sql, rawSchema);

        QueryExecutionResult? execResult = null;
        string? executionError = null;

        if (validation.IsValid)
        {
            try
            {
                execResult = await _executor.ExecuteSelectAsync(validation.NormalizedSql, ct);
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
            RowCount: execResult?.RowCount,
            Truncated: execResult?.WasTruncated,
            ElapsedMilliseconds: sw.ElapsedMilliseconds,
            ExecutionError: executionError), ct);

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
            ExecutionError: executionError);
    }
}
