using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using SqlAgent.Core.Configuration;
using SqlAgent.Core.Models;
using SqlAgent.Execution;
using SqlAgent.Llm;
using SqlAgent.Schema;
using SqlAgent.Security;

// Usage:
//   dotnet run --project tools\SqlAgent.Benchmark -- [model1,model2,...] [--questions path] [--max-tables 6] [--retries 2]
var repoRoot = FindRepoRoot(Directory.GetCurrentDirectory());
var modelsArg = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));
var models = string.IsNullOrWhiteSpace(modelsArg)
    ? ["qwen2.5-coder:3b", "qwen2.5-coder:7b"]
    : modelsArg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

var questionsPath = GetArgValue(args, "--questions") ?? Path.Combine(repoRoot, "tools", "SqlAgent.Benchmark", "questions.json");
var maxTables = int.TryParse(GetArgValue(args, "--max-tables"), out var mt) ? mt : 6;
var fullThreshold = int.TryParse(GetArgValue(args, "--full-threshold"), out var ft) ? ft : 12;
var maxRetries = int.TryParse(GetArgValue(args, "--retries"), out var mr) ? mr : 2;
var connStr = GetArgValue(args, "--conn")
    ?? "Server=localhost;Database=SqlAgentLab;Integrated Security=True;TrustServerCertificate=True;Encrypt=False;";
var ollamaUrl = GetArgValue(args, "--ollama") ?? "http://127.0.0.1:11434";
var outPrefix = GetArgValue(args, "--out") ?? Path.Combine(repoRoot, "logs", "benchmark-latest");

var jsonOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true, WriteIndented = true };
var questions = JsonSerializer.Deserialize<List<BenchmarkQuestion>>(await File.ReadAllTextAsync(questionsPath), jsonOpts)
    ?? throw new InvalidOperationException("No questions loaded.");

var hintsPath = Path.Combine(repoRoot, "config", "semantic-hints.json");
var hints = File.Exists(hintsPath)
    ? JsonSerializer.Deserialize<SemanticHints>(await File.ReadAllTextAsync(hintsPath), jsonOpts)
    : null;

var governance = new GovernanceOptions
{
    Mode = AgentMode.ReadOnly,
    MaxRows = 500,
    CommandTimeoutSeconds = 15,
    MaxRetries = maxRetries,
    EnforceLoopbackOnly = true,
    AllowedSchemas = ["dbo"]
};

var schemaProvider = new SqlServerSchemaProvider(connStr);
var rawSchema = await schemaProvider.GetSchemaAsync(forceRefresh: true);
var visibleSchema = SqlServerSchemaProvider.ApplyGovernanceFilter(rawSchema, governance);
var retriever = new SchemaRetriever();
var validator = new TSqlAstValidator(governance);
var executor = new SqlQueryExecutor(connStr, governance);

Console.WriteLine($"Loaded {questions.Count} benchmark questions against {rawSchema.DatabaseName} ({rawSchema.Tables.Count} tables).");
Console.WriteLine($"Models: {string.Join(", ", models)} | MaxTables: {maxTables} | MaxRetries: {maxRetries}");
Console.WriteLine();

// Pre-compute reference results
var refResults = new Dictionary<string, QueryExecutionResult>(StringComparer.OrdinalIgnoreCase);
foreach (var q in questions)
{
    refResults[q.Id] = await executor.ExecuteSelectAsync(q.ReferenceSql);
}

var allModelReports = new List<ModelBenchmarkReport>();

foreach (var model in models)
{
    Console.WriteLine($"=== Benchmarking: {model} ===");
    using var http = new HttpClient();
    var llm = new OllamaClient(http, new OllamaOptions
    {
        BaseUrl = ollamaUrl,
        Model = model,
        ContextWindow = 4096,
        Temperature = 0.0,
        TimeoutSeconds = 120,
        MaxTablesInPrompt = maxTables
    }, governance);

    // Warmup ping so cold model load doesn't skew latency metrics
    Console.Write("  Warming up model... ");
    try
    {
        var warm = await llm.GenerateAsync("Return SELECT 1;", "SELECT 1", model);
        Console.WriteLine($"done ({warm.ElapsedMs} ms cold load).");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"FAILED: {ex.Message}");
        continue;
    }

    var results = new List<QuestionBenchmarkResult>();
    var sysPrompt = TSqlPromptBuilder.BuildSystemPrompt(governance.MaxRows);

    foreach (var q in questions)
    {
        var subset = retriever.SelectRelevant(visibleSchema, q.Question, hints, maxTables, fullSchemaCacheThreshold: fullThreshold);
        var selectedTables = subset.Tables.Select(t => t.FullName).ToList();
        var basePrompt = TSqlPromptBuilder.BuildUserPrompt(q.Question, subset, hints);
        var prompt = basePrompt;

        var totalSw = Stopwatch.StartNew();
        var attempt1Valid = false;
        var finalValid = false;
        var executedOk = false;
        var exactMatch = false;
        var retries = 0;
        var finalSql = string.Empty;
        string? errorNote = null;
        string? mismatchReason = null;

        for (var attempt = 1; attempt <= 1 + maxRetries; attempt++)
        {
            retries = attempt - 1;
            LlmCompletion completion;
            try
            {
                var retryTemp = attempt > 1 ? 0.25 : (double?)null;
                completion = await llm.GenerateAsync(sysPrompt, prompt, model, retryTemp);
            }
            catch (Exception ex)
            {
                errorNote = $"LLM error: {ex.Message}";
                break;
            }

            finalSql = TSqlPromptBuilder.ExtractSql(completion.Text);
            var validation = validator.Validate(finalSql, rawSchema);
            if (attempt == 1) attempt1Valid = validation.IsValid;
            finalValid = validation.IsValid;

            if (!validation.IsValid)
            {
                errorNote = string.Join(" | ", validation.Errors);
                if (attempt <= maxRetries)
                {
                    prompt = TSqlPromptBuilder.BuildRetryPrompt(basePrompt, finalSql, validation.Errors);
                    continue;
                }
                break;
            }

            try
            {
                var candidate = await executor.ExecuteSelectAsync(validation.NormalizedSql);
                executedOk = true;
                errorNote = null;
                var comparison = CompareResults(refResults[q.Id], candidate, q.OrderSensitive);
                exactMatch = comparison.Matched;
                mismatchReason = comparison.Reason;
                break;
            }
            catch (Exception ex)
            {
                errorNote = $"SQL error: {ex.Message}";
                if (attempt <= maxRetries)
                {
                    prompt = TSqlPromptBuilder.BuildRetryPrompt(basePrompt, finalSql, [errorNote]);
                    continue;
                }
                break;
            }
        }

        totalSw.Stop();

        var badge = exactMatch ? "MATCH" : executedOk ? "DIFF " : "FAIL ";
        var info = exactMatch ? "" : (mismatchReason ?? errorNote ?? "");
        Console.WriteLine($"  [{badge}] {q.Id,-29} {totalSw.ElapsedMilliseconds,6} ms  retries={retries}  {Truncate(info, 70)}");

        results.Add(new QuestionBenchmarkResult(
            q.Id, q.Category, q.Question, selectedTables,
            attempt1Valid, finalValid, executedOk, exactMatch,
            retries, totalSw.ElapsedMilliseconds, finalSql, errorNote, mismatchReason));
    }

    var latencies = results.Select(r => r.ElapsedMs).OrderBy(x => x).ToList();
    var avgMs = latencies.Count > 0 ? latencies.Average() : 0;
    var medianMs = latencies.Count > 0 ? latencies[latencies.Count / 2] : 0;

    var report = new ModelBenchmarkReport(
        model,
        questions.Count,
        results.Count(r => r.Attempt1AstValid),
        results.Count(r => r.ExecutedOk),
        results.Count(r => r.ExactMatch),
        results.Sum(r => r.Retries),
        Math.Round(avgMs, 0),
        medianMs,
        results);

    allModelReports.Add(report);

    Console.WriteLine();
    Console.WriteLine($"  Summary {model}: Exact {report.ExactMatchCount}/{report.Total} | Exec {report.ExecutedOkCount}/{report.Total} | AST@1 {report.AstValidAttempt1Count}/{report.Total} | Retries {report.TotalRetries} | Avg {report.AvgLatencyMs} ms | Median {report.MedianLatencyMs} ms");
    Console.WriteLine();
}

// Save reports
var outDir = Path.GetDirectoryName(outPrefix);
if (!string.IsNullOrWhiteSpace(outDir))
{
    Directory.CreateDirectory(outDir);
}

var jsonReportPath = outPrefix + ".json";
var mdReportPath = outPrefix + ".md";
await File.WriteAllTextAsync(jsonReportPath, JsonSerializer.Serialize(allModelReports, jsonOpts));
await File.WriteAllTextAsync(mdReportPath, BuildMarkdownReport(allModelReports, questions.Count));

Console.WriteLine($"Reports saved:\n  {jsonReportPath}\n  {mdReportPath}");

static (bool Matched, string? Reason) CompareResults(QueryExecutionResult expected, QueryExecutionResult actual, bool orderSensitive)
{
    if (expected.RowCount != actual.RowCount)
    {
        return (false, $"Row count expected {expected.RowCount}, got {actual.RowCount}");
    }

    if (expected.Columns.Count != actual.Columns.Count)
    {
        return (false, $"Col count expected {expected.Columns.Count}, got {actual.Columns.Count}");
    }

    var expRows = expected.Rows.Select(NormalizeRow).ToList();
    var actRows = actual.Rows.Select(NormalizeRow).ToList();

    if (!orderSensitive)
    {
        expRows.Sort(StringComparer.Ordinal);
        actRows.Sort(StringComparer.Ordinal);
    }

    for (var i = 0; i < expRows.Count; i++)
    {
        if (!string.Equals(expRows[i], actRows[i], StringComparison.Ordinal))
        {
            return (false, $"Row {i + 1} mismatch: expected ({expRows[i]}), got ({actRows[i]})");
        }
    }

    return (true, null);
}

static string NormalizeRow(object?[] row)
{
    return string.Join(" | ", row.Select(v => v switch
    {
        null => "<NULL>",
        decimal d => Math.Round(d, 2).ToString("0.00", CultureInfo.InvariantCulture),
        double db => Math.Round(db, 2).ToString("0.00", CultureInfo.InvariantCulture),
        float f => Math.Round(f, 2).ToString("0.00", CultureInfo.InvariantCulture),
        int i => i.ToString(CultureInfo.InvariantCulture),
        long l => l.ToString(CultureInfo.InvariantCulture),
        _ => v.ToString()?.Trim().ToLowerInvariant() ?? string.Empty
    }));
}

static string BuildMarkdownReport(List<ModelBenchmarkReport> reports, int totalQuestions)
{
    var sb = new StringBuilder();
    sb.AppendLine($"# LocalSqlAgent V1 Benchmark Report ({DateTimeOffset.Now:yyyy-MM-dd HH:mm})");
    sb.AppendLine();
    sb.AppendLine($"Dataset: `SqlAgentLab` ({totalQuestions} questions, warm model runs)");
    sb.AppendLine();
    sb.AppendLine("| Model | Exact Match | Exec OK | AST@1 | Total Retries | Avg Latency | Median Latency |");
    sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|");
    foreach (var r in reports)
    {
        sb.AppendLine($"| `{r.Model}` | {r.ExactMatchCount}/{r.Total} | {r.ExecutedOkCount}/{r.Total} | {r.AstValidAttempt1Count}/{r.Total} | {r.TotalRetries} | {r.AvgLatencyMs:0} ms | {r.MedianLatencyMs} ms |");
    }

    sb.AppendLine();
    foreach (var r in reports)
    {
        var misses = r.Results.Where(x => !x.ExactMatch).ToList();
        sb.AppendLine($"## `{r.Model}` — Non-Exact Cases ({misses.Count})");
        if (misses.Count == 0)
        {
            sb.AppendLine("- All questions matched reference results!");
        }
        else
        {
            foreach (var m in misses)
            {
                sb.AppendLine($"- **{m.Id}** (`{m.Category}`): {m.MismatchReason ?? m.ErrorNote}");
                sb.AppendLine($"  - Tables sent: `{string.Join(", ", m.SelectedTables)}`");
                sb.AppendLine($"  - SQL: `{m.FinalSql.Replace("\r", " ").Replace("\n", " ")}`");
            }
        }
        sb.AppendLine();
    }

    return sb.ToString();
}

static string? GetArgValue(string[] args, string flag)
{
    var idx = Array.FindIndex(args, a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));
    return idx >= 0 && idx + 1 < args.Length ? args[idx + 1] : null;
}

static string FindRepoRoot(string startDir)
{
    var dir = new DirectoryInfo(startDir);
    while (dir is not null)
    {
        if (File.Exists(Path.Combine(dir.FullName, "LocalSqlAgent.slnx")))
        {
            return dir.FullName;
        }
        dir = dir.Parent;
    }
    return startDir;
}

static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

sealed record BenchmarkQuestion(string Id, string Category, string Question, string ReferenceSql, bool OrderSensitive);

sealed record QuestionBenchmarkResult(
    string Id,
    string Category,
    string Question,
    IReadOnlyList<string> SelectedTables,
    bool Attempt1AstValid,
    bool FinalAstValid,
    bool ExecutedOk,
    bool ExactMatch,
    int Retries,
    long ElapsedMs,
    string FinalSql,
    string? ErrorNote,
    string? MismatchReason);

sealed record ModelBenchmarkReport(
    string Model,
    int Total,
    int AstValidAttempt1Count,
    int ExecutedOkCount,
    int ExactMatchCount,
    int TotalRetries,
    double AvgLatencyMs,
    long MedianLatencyMs,
    IReadOnlyList<QuestionBenchmarkResult> Results);
