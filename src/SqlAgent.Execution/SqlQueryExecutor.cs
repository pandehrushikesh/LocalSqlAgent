using System.Diagnostics;
using Microsoft.Data.SqlClient;
using SqlAgent.Core.Configuration;
using SqlAgent.Core.Models;

namespace SqlAgent.Execution;

public interface ISqlQueryExecutor
{
    Task<QueryExecutionResult> ExecuteSelectAsync(string sql, CancellationToken cancellationToken = default);
    Task<QueryExecutionResult> ExecuteSelectAsync(string sql, IReadOnlyList<int>? maskedOutputIndices, CancellationToken cancellationToken = default);
}

public sealed class SqlQueryExecutor : ISqlQueryExecutor
{
    private readonly string _connectionString;
    private readonly GovernanceOptions _governance;

    public SqlQueryExecutor(string connectionString, GovernanceOptions governance)
    {
        _connectionString = connectionString;
        _governance = governance;
    }

    public Task<QueryExecutionResult> ExecuteSelectAsync(string sql, CancellationToken cancellationToken = default)
        => ExecuteSelectAsync(sql, null, cancellationToken);

    public async Task<QueryExecutionResult> ExecuteSelectAsync(
        string sql,
        IReadOnlyList<int>? maskedOutputIndices,
        CancellationToken cancellationToken = default)
    {
        var maxRows = Math.Max(1, _governance.MaxRows);
        var timeoutSeconds = Math.Max(1, _governance.CommandTimeoutSeconds);

        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(cancellationToken);

        await using var cmd = new SqlCommand(sql, conn)
        {
            CommandTimeout = timeoutSeconds
        };

        var sw = Stopwatch.StartNew();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

        var colCount = reader.FieldCount;
        var columns = new string[colCount];
        var maskedFlags = new bool[colCount];
        var maskedNames = new List<string>();

        if (maskedOutputIndices is not null)
        {
            // Preferred path: exact 0-based output column indices computed by ScriptDom AST lineage analysis.
            // Prevents both alias bypass (SELECT Email AS x) and cross-table false positives.
            var indexSet = maskedOutputIndices.ToHashSet();
            for (var i = 0; i < colCount; i++)
            {
                var name = reader.GetName(i);
                columns[i] = string.IsNullOrWhiteSpace(name) ? $"Column{i + 1}" : name;
                if (indexSet.Contains(i))
                {
                    maskedFlags[i] = true;
                    maskedNames.Add(columns[i]);
                }
            }
        }
        else
        {
            // Legacy fallback when caller did not provide AST-computed indices.
            var maskedSimpleNames = _governance.MaskedColumns
                .Select(r => GovernanceOptions.Normalize(r).Split('.').Last())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            for (var i = 0; i < colCount; i++)
            {
                var name = reader.GetName(i);
                columns[i] = string.IsNullOrWhiteSpace(name) ? $"Column{i + 1}" : name;
                if (maskedSimpleNames.Contains(columns[i]))
                {
                    maskedFlags[i] = true;
                    maskedNames.Add(columns[i]);
                }
            }
        }

        var rows = new List<object?[]>();
        var truncated = false;

        while (await reader.ReadAsync(cancellationToken))
        {
            if (rows.Count >= maxRows)
            {
                truncated = true;
                break;
            }

            var values = new object?[colCount];
            for (var i = 0; i < colCount; i++)
            {
                if (reader.IsDBNull(i))
                {
                    values[i] = null;
                }
                else if (maskedFlags[i])
                {
                    values[i] = "***REDACTED***";
                }
                else
                {
                    var val = reader.GetValue(i);
                    values[i] = val switch
                    {
                        DateTime dt => dt.ToString("yyyy-MM-dd HH:mm:ss"),
                        DateOnly d => d.ToString("yyyy-MM-dd"),
                        TimeSpan ts => ts.ToString(),
                        byte[] bytes => $"[binary {bytes.Length} bytes]",
                        decimal dec => dec,
                        _ => val
                    };
                }
            }

            rows.Add(values);
        }

        sw.Stop();
        return new QueryExecutionResult(columns, rows, rows.Count, truncated, sw.ElapsedMilliseconds, maskedNames);
    }
}
