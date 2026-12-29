using System.Text.RegularExpressions;
using SqlAgent.Core.Configuration;
using SqlAgent.Core.Models;

namespace SqlAgent.Schema;

/// <summary>
/// Selects only the most relevant tables (plus FK-connected neighbors) for a user question.
/// This keeps CPU prompt evaluation fast and lowers hallucination rates on 3B–7B local models.
/// </summary>
public sealed partial class SchemaRetriever
{
    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "from", "with", "that", "this", "what", "which", "who", "show",
        "list", "get", "give", "find", "all", "top", "most", "least", "many", "much", "how",
        "are", "was", "were", "have", "has", "had", "not", "without", "only", "each", "per",
        "by", "in", "on", "of", "to", "is", "as", "an", "a", "or", "sql", "query", "table",
        "distinct", "unique", "second", "highest", "lowest", "max", "min", "avg", "sum", "count",
        "total", "value", "values", "rows", "records", "data", "me", "please", "number"
    };

    public DatabaseSchema SelectRelevant(
        DatabaseSchema visibleSchema,
        string question,
        SemanticHints? hints,
        int maxTables = 6,
        IReadOnlyList<string>? explicitTables = null,
        int fullSchemaCacheThreshold = 0)
    {
        if (explicitTables is { Count: > 0 })
        {
            var wanted = explicitTables
                .Select(GovernanceOptions.Normalize)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var pinned = visibleSchema.Tables
                .Where(t => wanted.Contains(t.FullName) || wanted.Contains(t.Name))
                .ToList();

            if (pinned.Count > 0)
            {
                return BuildSubset(visibleSchema, pinned);
            }
        }

        if (visibleSchema.Tables.Count <= maxTables
            || (fullSchemaCacheThreshold > 0 && visibleSchema.Tables.Count <= fullSchemaCacheThreshold))
        {
            return visibleSchema;
        }

        var tokens = Tokenize(question)
            .Where(t => !StopWords.Contains(t))
            .ToList();

        var scored = visibleSchema.Tables
            .Select(t => (Table: t, Score: ScoreTable(t, tokens, hints)))
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Table.FullName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var positive = scored.Where(x => x.Score > 0).ToList();

        if (positive.Count == 0)
        {
            // Fallback: include all tables up to maxTables so the model can still reason
            foreach (var item in scored.Take(maxTables))
            {
                selected.Add(item.Table.FullName);
            }
        }
        else
        {
            var coreCount = Math.Min(positive.Count, Math.Max(2, maxTables - 2));
            foreach (var item in positive.Take(coreCount))
            {
                selected.Add(item.Table.FullName);
            }

            // Expand one hop along foreign keys to help multi-table joins
            var neighborCandidates = new List<string>();
            foreach (var fk in visibleSchema.ForeignKeys)
            {
                if (selected.Contains(fk.FromFullTable) && !selected.Contains(fk.ToFullTable))
                {
                    neighborCandidates.Add(fk.ToFullTable);
                }
                else if (selected.Contains(fk.ToFullTable) && !selected.Contains(fk.FromFullTable))
                {
                    neighborCandidates.Add(fk.FromFullTable);
                }
            }

            foreach (var neighbor in neighborCandidates
                         .OrderByDescending(n => scored.FirstOrDefault(s => s.Table.FullName.Equals(n, StringComparison.OrdinalIgnoreCase)).Score))
            {
                if (selected.Count >= maxTables)
                {
                    break;
                }

                selected.Add(neighbor);
            }

            // Fill remaining slots with next highest scored matches
            foreach (var item in positive.Skip(coreCount))
            {
                if (selected.Count >= maxTables)
                {
                    break;
                }

                selected.Add(item.Table.FullName);
            }
        }

        var subsetTables = visibleSchema.Tables
            .Where(t => selected.Contains(t.FullName))
            .ToList();

        return BuildSubset(visibleSchema, subsetTables);
    }

    private static DatabaseSchema BuildSubset(DatabaseSchema full, IReadOnlyList<TableSchema> tables)
    {
        var names = tables.Select(t => t.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var fks = full.ForeignKeys
            .Where(fk => names.Contains(fk.FromFullTable) && names.Contains(fk.ToFullTable))
            .ToList();

        return full with { Tables = tables, ForeignKeys = fks };
    }

    private static int ScoreTable(TableSchema table, List<string> tokens, SemanticHints? hints)
    {
        var score = 0;
        var tableNameLower = table.Name.ToLowerInvariant();
        var tableSingular = Singularize(tableNameLower);

        string? tableHint = null;
        hints?.TableHints.TryGetValue(table.FullName, out tableHint);

        foreach (var token in tokens)
        {
            var tLower = token.ToLowerInvariant();
            var tSingular = Singularize(tLower);

            if (tableNameLower == tLower || tableSingular == tSingular)
            {
                score += 10;
            }
            else if (tableNameLower.Contains(tSingular, StringComparison.Ordinal))
            {
                score += 5;
            }

            foreach (var col in table.Columns)
            {
                var colLower = col.Name.ToLowerInvariant();
                if (colLower == tLower || colLower == tSingular)
                {
                    score += 4;
                }
                else if (tSingular.Length >= 3 && colLower.Contains(tSingular, StringComparison.Ordinal))
                {
                    score += 2;
                }
            }

            if (table.Description is not null && table.Description.Contains(tSingular, StringComparison.OrdinalIgnoreCase))
            {
                score += 2;
            }

            if (tableHint is not null && tableHint.Contains(tSingular, StringComparison.OrdinalIgnoreCase))
            {
                score += 2;
            }
        }

        return score;
    }

    private static List<string> Tokenize(string input)
        => WordRegex().Matches(input).Select(m => m.Value).ToList();

    private static string Singularize(string word)
    {
        if (word.Length > 4 && word.EndsWith("ies", StringComparison.Ordinal))
        {
            return word[..^3] + "y";
        }

        if (word.Length > 3 && word.EndsWith("es", StringComparison.Ordinal))
        {
            return word[..^2];
        }

        if (word.Length > 3 && word.EndsWith('s') && !word.EndsWith("ss", StringComparison.Ordinal))
        {
            return word[..^1];
        }

        return word;
    }

    [GeneratedRegex(@"[A-Za-z0-9_]+")]
    private static partial Regex WordRegex();
}
