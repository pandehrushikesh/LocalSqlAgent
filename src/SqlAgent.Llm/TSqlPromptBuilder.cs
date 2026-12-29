using System.Text;
using System.Text.RegularExpressions;
using SqlAgent.Core.Models;
using SqlAgent.Core.Configuration;

namespace SqlAgent.Llm;

public static partial class TSqlPromptBuilder
{
    public static string BuildSystemPrompt(int maxRows, AgentMode mode = AgentMode.ReadOnly)
    {
        if (mode == AgentMode.DmlConfirm)
        {
            return $$"""
                You are an expert Microsoft SQL Server (T-SQL) query generator operating in controlled DML mode.
                Return ONLY a single valid SQL Server statement: SELECT (CTEs allowed), INSERT, UPDATE, or DELETE.
                Do NOT include explanations, commentary, or markdown fences.

                Strict rules:
                - SQL Server T-SQL dialect ONLY. NEVER use LIMIT, OFFSET without ORDER BY, ILIKE, NOW(), or backticks.
                - Use TOP (n) or OFFSET ... ROWS FETCH NEXT n ROWS ONLY (with ORDER BY) to limit rows.
                - For "2nd highest" / "Nth highest" values, prefer DENSE_RANK() OVER (ORDER BY col DESC) in a CTE and filter WHERE rnk = N.
                - For "top N per group", use ROW_NUMBER() OVER (PARTITION BY group_col ORDER BY metric DESC) in a CTE.
                - For "last", "latest", or "most recent" row queries, NEVER use MAX(amount/metric); use TOP (1) ORDER BY <date_or_timestamp_col> DESC, <pk_col> DESC (or ASC for first/oldest).
                - Use explicit column names whenever possible instead of SELECT *.
                - Qualify tables with schema name (e.g., dbo.Orders) and use exact column names from the schema below.
                - Follow the exact foreign-key Relationships paths when joining tables — NEVER invent join columns between tables that are not directly linked.
                - Keep queries minimal: prefer a single statement or one CTE over redundant nested CTEs.
                - For UPDATE and DELETE, ALWAYS include an explicit, narrow WHERE clause targeting only the intended rows.
                - For INSERT, always specify the explicit column list (never rely on positional VALUES).
                - NEVER emit DDL (CREATE, ALTER, DROP, TRUNCATE), MERGE, EXEC, WAITFOR, SELECT ... INTO, OUTPUT ... INTO, or cross-database names.
                - If the user asks a read question without specifying a count, cap with TOP ({{maxRows}}).
                - Use GETDATE() or CAST(GETDATE() AS DATE) for current date, and DATEADD/DATEDIFF for date math.
                """;
        }

        return $$"""
            You are an expert Microsoft SQL Server (T-SQL) query generator.
            Return ONLY a single valid SQL Server SELECT query (CTEs with WITH ... AS are allowed).
            Do NOT include explanations, commentary, or markdown fences.

            Strict rules:
            - SQL Server T-SQL dialect ONLY. NEVER use LIMIT, OFFSET without ORDER BY, ILIKE, NOW(), or backticks.
            - Use TOP (n) or OFFSET ... ROWS FETCH NEXT n ROWS ONLY (with ORDER BY) to limit rows.
            - For "2nd highest" / "Nth highest" values, prefer DENSE_RANK() OVER (ORDER BY col DESC) in a CTE and filter WHERE rnk = N.
            - For "top N per group", use ROW_NUMBER() OVER (PARTITION BY group_col ORDER BY metric DESC) in a CTE.
            - For "last", "latest", or "most recent" row queries, NEVER use MAX(amount/metric); use TOP (1) ORDER BY <date_or_timestamp_col> DESC, <pk_col> DESC (or ASC for first/oldest).
            - Use explicit column names whenever possible instead of SELECT *.
            - Qualify tables with schema name (e.g., dbo.Orders) and use exact column names from the schema below.
            - Follow the exact foreign-key Relationships paths when joining tables — NEVER invent join columns between tables that are not directly linked.
            - Keep queries minimal: prefer a single SELECT or one CTE over redundant nested CTEs.
            - Read-only ONLY: never emit INSERT, UPDATE, DELETE, MERGE, DROP, ALTER, CREATE, EXEC, SELECT ... INTO, or cross-database names.
            - If the user asks for many rows without specifying a count, cap with TOP ({{maxRows}}).
            - Use GETDATE() or CAST(GETDATE() AS DATE) for current date, and DATEADD/DATEDIFF for date math.
            """;
    }

    public static string BuildUserPrompt(
        string question,
        DatabaseSchema relevantSchema,
        SemanticHints? hints,
        string? previousQuestion = null,
        string? previousSql = null)
    {
        var sb = new StringBuilder();

        if (!string.IsNullOrWhiteSpace(hints?.DatabaseDescription))
        {
            sb.AppendLine($"Database: {hints.DatabaseDescription}");
            sb.AppendLine();
        }

        sb.AppendLine("Schema (tables and columns):");
        foreach (var table in relevantSchema.Tables.OrderBy(t => t.FullName, StringComparer.OrdinalIgnoreCase))
        {
            sb.Append($"TABLE {table.FullName} (~{table.EstimatedRowCount} rows)");
            if (!string.IsNullOrWhiteSpace(table.Description))
            {
                sb.Append($" -- {table.Description}");
            }

            sb.AppendLine();
            sb.Append("  (");
            var colParts = table.Columns.Select(c =>
            {
                var pk = c.IsPrimaryKey ? " PK" : string.Empty;
                var nul = c.IsNullable ? " NULL" : " NOT NULL";
                return $"{c.Name} {c.DataType}{pk}{nul}";
            });
            sb.Append(string.Join(", ", colParts));
            sb.AppendLine(")");

            if (hints?.TableHints is not null && hints.TableHints.TryGetValue(table.FullName, out var hint))
            {
                sb.AppendLine($"  HINT: {hint}");
            }
        }

        if (relevantSchema.ForeignKeys.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Relationships:");
            foreach (var fk in relevantSchema.ForeignKeys.OrderBy(f => f.FromFullTable, StringComparer.OrdinalIgnoreCase).ThenBy(f => f.FromColumn, StringComparer.OrdinalIgnoreCase))
            {
                sb.AppendLine($"  {fk.FromFullTable}.{fk.FromColumn} -> {fk.ToFullTable}.{fk.ToColumn}");
            }
        }

        // Static examples placed BEFORE dynamic definitions/question to maximize Ollama CPU KV-cache reuse
        sb.AppendLine();
        sb.AppendLine("Examples:");
        sb.AppendLine("Q: List distinct cities of customers.");
        sb.AppendLine("SQL: SELECT DISTINCT c.City FROM dbo.Customers AS c ORDER BY c.City;");
        sb.AppendLine("Q: Find the 2nd highest value of a metric.");
        sb.AppendLine("SQL: WITH Ranked AS (SELECT col, DENSE_RANK() OVER (ORDER BY col DESC) AS rnk FROM dbo.Tbl) SELECT col FROM Ranked WHERE rnk = 2;");
        sb.AppendLine("Q: List parent rows with no matching child rows.");
        sb.AppendLine("SQL: SELECT p.Name FROM dbo.Parents AS p LEFT JOIN dbo.Children AS c ON c.ParentId = p.ParentId WHERE c.ChildId IS NULL;");
        sb.AppendLine("Q: What is the amount of the last/latest record?");
        sb.AppendLine("SQL: SELECT TOP (1) r.Amount, r.RecordDate FROM dbo.Records AS r ORDER BY r.RecordDate DESC, r.RecordId DESC;");

        if (hints?.Glossary is { Count: > 0 })
        {
            var matched = hints.Glossary
                .Where(kv => question.Contains(kv.Key, StringComparison.OrdinalIgnoreCase)
                             || kv.Key.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                                  .Any(w => w.Length >= 4 && question.Contains(w, StringComparison.OrdinalIgnoreCase)))
                .Take(6)
                .ToList();

            if (matched.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Definitions:");
                foreach (var kv in matched)
                {
                    sb.AppendLine($"  - {kv.Key}: {kv.Value}");
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(previousSql))
        {
            sb.AppendLine();
            sb.AppendLine("Previous turn (refine this query rather than starting over unless requested):");
            if (!string.IsNullOrWhiteSpace(previousQuestion))
            {
                sb.AppendLine($"Previous question: {previousQuestion}");
            }
            sb.AppendLine($"Previous SQL: {previousSql}");
        }

        sb.AppendLine();
        sb.AppendLine($"Question: {question}");
        sb.Append("SQL:");

        return sb.ToString();
    }

    public static string BuildExplainSystemPrompt()
    {
        return """
            You are a helpful Microsoft SQL Server (T-SQL) tutor.
            Explain the given T-SQL query in clear, concise plain English (3 to 6 short bullet points).
            Focus on:
            - What question the query answers
            - How tables are joined or filtered
            - Any key T-SQL syntax used (e.g., TOP, DISTINCT, CTEs, DENSE_RANK, ROW_NUMBER, LEFT JOIN ... IS NULL, OFFSET/FETCH, DATEADD)
            - Any edge cases like ties, NULLs, or excluded statuses
            Do NOT invent data or claim to have seen query results.
            """;
    }

    public static string BuildExplainUserPrompt(string sql)
        => $"Explain this SQL Server query:\n```sql\n{sql}\n```";

    public static string BuildRetryPrompt(
        string originalUserPrompt,
        string previousSql,
        IReadOnlyList<string> errors)
    {
        var sb = new StringBuilder();
        sb.AppendLine(originalUserPrompt);
        sb.AppendLine();
        sb.AppendLine("Your previous SQL failed validation or execution:");
        sb.AppendLine(previousSql);
        sb.AppendLine("Errors:");
        foreach (var err in errors)
        {
            sb.AppendLine($"- {err}");
        }

        sb.AppendLine("DO NOT repeat the previous broken query. Fix every error above and double-check all column names and foreign-key join paths against the Schema and Relationships sections.");
        sb.Append("Return ONLY the corrected SQL Server SELECT query:");
        return sb.ToString();
    }

    public static string ExtractSql(string rawLlmOutput)
    {
        if (string.IsNullOrWhiteSpace(rawLlmOutput))
        {
            return string.Empty;
        }

        // Strip <think>...</think> reasoning blocks emitted by reasoning models (e.g., qwen3, deepseek-r1)
        var cleaned = ThinkBlockRegex().Replace(rawLlmOutput, string.Empty).Trim();

        // Extract fenced code block if present
        var fenceMatch = CodeFenceRegex().Match(cleaned);
        if (fenceMatch.Success)
        {
            cleaned = fenceMatch.Groups[1].Value.Trim();
        }

        // Strip common leading prefixes like "SQL:" or "Query:"
        if (cleaned.StartsWith("SQL:", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned[4..].Trim();
        }
        else if (cleaned.StartsWith("Query:", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned[6..].Trim();
        }

        return cleaned.Trim();
    }

    [GeneratedRegex(@"<think>[\s\S]*?</think>", RegexOptions.IgnoreCase)]
    private static partial Regex ThinkBlockRegex();

    [GeneratedRegex(@"```(?:sql|tsql|mssql)?\s*([\s\S]*?)```", RegexOptions.IgnoreCase)]
    private static partial Regex CodeFenceRegex();
}
