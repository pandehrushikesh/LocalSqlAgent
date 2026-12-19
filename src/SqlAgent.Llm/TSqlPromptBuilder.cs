using System.Text;
using System.Text.RegularExpressions;
using SqlAgent.Core.Models;
using SqlAgent.Core.Configuration;

namespace SqlAgent.Llm;

public static partial class TSqlPromptBuilder
{
    public static string BuildSystemPrompt(int maxRows)
    {
        return $$"""
            You are an expert Microsoft SQL Server (T-SQL) query generator.
            Return ONLY a single valid SQL Server SELECT query (CTEs with WITH ... AS are allowed).
            Do NOT include explanations, commentary, or markdown fences.

            Strict rules:
            - SQL Server T-SQL dialect ONLY. NEVER use LIMIT, OFFSET without ORDER BY, ILIKE, NOW(), or backticks.
            - Use TOP (n) or OFFSET ... ROWS FETCH NEXT n ROWS ONLY (with ORDER BY) to limit rows.
            - For "2nd highest" / "Nth highest" values, prefer DENSE_RANK() OVER (ORDER BY col DESC) in a CTE and filter WHERE rnk = N.
            - For "top N per group", use ROW_NUMBER() OVER (PARTITION BY group_col ORDER BY metric DESC) in a CTE.
            - Use explicit column names whenever possible instead of SELECT *.
            - Qualify tables with schema name (e.g., dbo.Orders) and use exact column names from the schema below.
            - Read-only ONLY: never emit INSERT, UPDATE, DELETE, MERGE, DROP, ALTER, CREATE, EXEC, SELECT ... INTO, or cross-database names.
            - If the user asks for many rows without specifying a count, cap with TOP ({{maxRows}}).
            - Use GETDATE() or CAST(GETDATE() AS DATE) for current date, and DATEADD/DATEDIFF for date math.
            """;
    }

    public static string BuildUserPrompt(
        string question,
        DatabaseSchema relevantSchema,
        SemanticHints? hints)
    {
        var sb = new StringBuilder();

        if (!string.IsNullOrWhiteSpace(hints?.DatabaseDescription))
        {
            sb.AppendLine($"Database: {hints.DatabaseDescription}");
            sb.AppendLine();
        }

        sb.AppendLine("Schema (tables and columns):");
        foreach (var table in relevantSchema.Tables)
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
            foreach (var fk in relevantSchema.ForeignKeys)
            {
                sb.AppendLine($"  {fk.FromFullTable}.{fk.FromColumn} -> {fk.ToFullTable}.{fk.ToColumn}");
            }
        }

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

        sb.AppendLine();
        sb.AppendLine("Examples:");
        sb.AppendLine("Q: List distinct cities of customers.");
        sb.AppendLine("SQL: SELECT DISTINCT c.City FROM dbo.Customers AS c ORDER BY c.City;");
        sb.AppendLine("Q: Find the 2nd highest value of a metric.");
        sb.AppendLine("SQL: WITH Ranked AS (SELECT col, DENSE_RANK() OVER (ORDER BY col DESC) AS rnk FROM dbo.Tbl) SELECT col FROM Ranked WHERE rnk = 2;");
        sb.AppendLine();
        sb.AppendLine($"Question: {question}");
        sb.Append("SQL:");

        return sb.ToString();
    }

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

        sb.Append("Return ONLY the corrected SQL Server SELECT query:");
        return sb.ToString();
    }

    public static string ExtractSql(string rawLlmOutput)
    {
        if (string.IsNullOrWhiteSpace(rawLlmOutput))
        {
            return string.Empty;
        }

        var trimmed = rawLlmOutput.Trim();

        // Extract fenced code block if present
        var fenceMatch = CodeFenceRegex().Match(trimmed);
        if (fenceMatch.Success)
        {
            trimmed = fenceMatch.Groups[1].Value.Trim();
        }

        // Strip common leading prefixes like "SQL:" or "Query:"
        if (trimmed.StartsWith("SQL:", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[4..].Trim();
        }
        else if (trimmed.StartsWith("Query:", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[6..].Trim();
        }

        return trimmed.Trim();
    }

    [GeneratedRegex(@"```(?:sql|tsql|mssql)?\s*([\s\S]*?)```", RegexOptions.IgnoreCase)]
    private static partial Regex CodeFenceRegex();
}
