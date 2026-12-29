using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using SqlAgent.Core.Configuration;
using SqlAgent.Core.Models;

namespace SqlAgent.Execution;

public sealed record PendingDmlApproval(
    string Token,
    string ExactSql,
    string SqlSha256,
    SqlStatementKind StatementKind,
    string? TargetTable,
    int ExpectedAffectedRows,
    DateTimeOffset ExpiresAtUtc,
    string Prompt,
    string Model);

public interface IDmlPreviewStore
{
    PendingDmlApproval Create(
        string exactSql,
        SqlStatementKind statementKind,
        string? targetTable,
        int expectedAffectedRows,
        int ttlSeconds,
        string prompt,
        string model);

    PendingDmlApproval? Consume(string token);
    PendingDmlApproval? Remove(string token);
    int PendingCount { get; }
}

public sealed class InMemoryDmlPreviewStore : IDmlPreviewStore
{
    private readonly ConcurrentDictionary<string, PendingDmlApproval> _items = new(StringComparer.Ordinal);

    public int PendingCount
    {
        get
        {
            CleanupExpired();
            return _items.Count;
        }
    }

    public PendingDmlApproval Create(
        string exactSql,
        SqlStatementKind statementKind,
        string? targetTable,
        int expectedAffectedRows,
        int ttlSeconds,
        string prompt,
        string model)
    {
        CleanupExpired();

        var tokenBytes = RandomNumberGenerator.GetBytes(32);
        var token = Convert.ToBase64String(tokenBytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');

        var hash = ComputeSqlSha256(exactSql);
        var approval = new PendingDmlApproval(
            Token: token,
            ExactSql: exactSql,
            SqlSha256: hash,
            StatementKind: statementKind,
            TargetTable: targetTable,
            ExpectedAffectedRows: expectedAffectedRows,
            ExpiresAtUtc: DateTimeOffset.UtcNow.AddSeconds(Math.Max(30, ttlSeconds)),
            Prompt: prompt,
            Model: model);

        _items[token] = approval;
        return approval;
    }

    public PendingDmlApproval? Consume(string token)
    {
        CleanupExpired();
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        if (!_items.TryRemove(token, out var approval))
        {
            return null;
        }

        return approval.ExpiresAtUtc >= DateTimeOffset.UtcNow ? approval : null;
    }

    public PendingDmlApproval? Remove(string token)
    {
        CleanupExpired();
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        _items.TryRemove(token, out var approval);
        return approval;
    }

    public static string ComputeSqlSha256(string sql)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(sql.Trim()));
        return Convert.ToHexStringLower(bytes);
    }

    private void CleanupExpired()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var kv in _items)
        {
            if (kv.Value.ExpiresAtUtc < now)
            {
                _items.TryRemove(kv.Key, out _);
            }
        }
    }
}

public interface IDmlExecutor
{
    Task<DmlPreviewResult> PreviewAsync(
        SqlValidationResult validation,
        string prompt,
        string model,
        CancellationToken cancellationToken = default);

    Task<DmlCommitResult> CommitAsync(
        PendingDmlApproval approval,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Executes DML strictly in two steps:
/// 1) PreviewAsync runs inside BEGIN TRAN, captures exact affected row count + optional before/after sample rows, and ALWAYS rolls back.
/// 2) CommitAsync re-runs the approved exact SQL inside BEGIN TRAN and only commits if actual rowsAffected matches ExpectedAffectedRows
///    and stays within MaxAffectedRows; otherwise it rolls back automatically.
/// </summary>
public sealed class DmlSqlExecutor : IDmlExecutor
{
    private readonly string _connectionString;
    private readonly GovernanceOptions _governance;
    private readonly IDmlPreviewStore _previewStore;

    public DmlSqlExecutor(string connectionString, GovernanceOptions governance, IDmlPreviewStore previewStore)
    {
        _connectionString = connectionString;
        _governance = governance;
        _previewStore = previewStore;
    }

    public async Task<DmlPreviewResult> PreviewAsync(
        SqlValidationResult validation,
        string prompt,
        string model,
        CancellationToken cancellationToken = default)
    {
        if (validation.StatementKind is not (SqlStatementKind.Insert or SqlStatementKind.Update or SqlStatementKind.Delete))
        {
            throw new InvalidOperationException($"Expected INSERT/UPDATE/DELETE statement, got {validation.StatementKind}.");
        }

        var timeoutSeconds = Math.Max(1, _governance.CommandTimeoutSeconds);
        var maxAffected = Math.Max(1, _governance.Dml.MaxAffectedRows);
        var sw = Stopwatch.StartNew();

        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(cancellationToken);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(cancellationToken);

        var rolledBack = false;
        QueryExecutionResult? beforeRows = null;
        QueryExecutionResult? afterRows = null;
        int affectedRows;

        try
        {
            if (!string.IsNullOrWhiteSpace(validation.PreviewSelectSql)
                && validation.StatementKind is SqlStatementKind.Update or SqlStatementKind.Delete)
            {
                beforeRows = await ReadPreviewRowsAsync(
                    conn,
                    tx,
                    validation.PreviewSelectSql,
                    validation.EffectivePreviewMaskedIndices,
                    timeoutSeconds,
                    cancellationToken);
            }

            await using (var cmd = new SqlCommand(validation.NormalizedSql, conn, tx)
            {
                CommandTimeout = timeoutSeconds
            })
            {
                affectedRows = await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            if (affectedRows <= maxAffected
                && validation.StatementKind == SqlStatementKind.Update
                && !string.IsNullOrWhiteSpace(validation.PreviewSelectSql))
            {
                afterRows = await ReadPreviewRowsAsync(
                    conn,
                    tx,
                    validation.PreviewSelectSql,
                    validation.EffectivePreviewMaskedIndices,
                    timeoutSeconds,
                    cancellationToken);
            }

            await tx.RollbackAsync(cancellationToken);
            rolledBack = true;
        }
        finally
        {
            if (!rolledBack)
            {
                try
                {
                    await tx.RollbackAsync(CancellationToken.None);
                    rolledBack = true;
                }
                catch
                {
                    // Connection already closed or rolled back by SQL Server
                }
            }
        }

        sw.Stop();

        var exceedsMax = affectedRows > maxAffected;
        var sqlHash = InMemoryDmlPreviewStore.ComputeSqlSha256(validation.NormalizedSql);

        PendingDmlApproval? approval = null;
        string? note;
        if (exceedsMax)
        {
            note = $"Blocked: statement would affect {affectedRows} row(s), exceeding MaxAffectedRows ({maxAffected}). Narrow your WHERE clause.";
        }
        else if (affectedRows == 0)
        {
            note = "Dry-run affected 0 rows. Nothing to commit.";
        }
        else
        {
            approval = _previewStore.Create(
                validation.NormalizedSql,
                validation.StatementKind,
                validation.TargetTable,
                affectedRows,
                _governance.Dml.ApprovalTimeoutSeconds,
                prompt,
                model);

            note = validation.StatementKind == SqlStatementKind.Insert
                ? "Dry-run executed inside a transaction and rolled back. Review the SQL and click Approve & Commit to persist."
                : "Dry-run executed inside a transaction and rolled back. Review affected row count and sample rows before approving.";
        }

        return new DmlPreviewResult(
            Token: approval?.Token ?? string.Empty,
            Sql: validation.NormalizedSql,
            SqlSha256: sqlHash,
            StatementKind: validation.StatementKind,
            TargetTable: validation.TargetTable,
            AffectedRows: affectedRows,
            ExceedsMaxRows: exceedsMax,
            MaxAffectedRows: maxAffected,
            ExpiresAtUtc: approval?.ExpiresAtUtc,
            RolledBack: rolledBack,
            BeforeRows: beforeRows,
            AfterRows: afterRows,
            ElapsedMilliseconds: sw.ElapsedMilliseconds,
            Note: note);
    }

    public async Task<DmlCommitResult> CommitAsync(
        PendingDmlApproval approval,
        CancellationToken cancellationToken = default)
    {
        var timeoutSeconds = Math.Max(1, _governance.CommandTimeoutSeconds);
        var maxAffected = Math.Max(1, _governance.Dml.MaxAffectedRows);
        var sw = Stopwatch.StartNew();

        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(cancellationToken);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(cancellationToken);

        var completed = false;
        try
        {
            int rowsAffected;
            await using (var cmd = new SqlCommand(approval.ExactSql, conn, tx)
            {
                CommandTimeout = timeoutSeconds
            })
            {
                rowsAffected = await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            if (rowsAffected > maxAffected)
            {
                await tx.RollbackAsync(cancellationToken);
                completed = true;
                sw.Stop();
                return new DmlCommitResult(
                    Committed: false,
                    Message: $"Aborted and rolled back: affected {rowsAffected} rows, exceeding MaxAffectedRows ({maxAffected}).",
                    RowsAffected: rowsAffected,
                    ExpectedAffectedRows: approval.ExpectedAffectedRows,
                    ElapsedMilliseconds: sw.ElapsedMilliseconds,
                    Error: "MAX_AFFECTED_ROWS_EXCEEDED");
            }

            if (rowsAffected != approval.ExpectedAffectedRows)
            {
                await tx.RollbackAsync(cancellationToken);
                completed = true;
                sw.Stop();
                return new DmlCommitResult(
                    Committed: false,
                    Message: $"Aborted and rolled back: expected {approval.ExpectedAffectedRows} row(s) from dry-run, but execution would affect {rowsAffected} row(s). Data changed between preview and commit — please re-preview.",
                    RowsAffected: rowsAffected,
                    ExpectedAffectedRows: approval.ExpectedAffectedRows,
                    ElapsedMilliseconds: sw.ElapsedMilliseconds,
                    Error: "ROW_COUNT_DRIFT");
            }

            await tx.CommitAsync(cancellationToken);
            completed = true;
            sw.Stop();
            return new DmlCommitResult(
                Committed: true,
                Message: $"Committed {rowsAffected} row(s) to {approval.TargetTable ?? "database"}.",
                RowsAffected: rowsAffected,
                ExpectedAffectedRows: approval.ExpectedAffectedRows,
                ElapsedMilliseconds: sw.ElapsedMilliseconds,
                Error: null);
        }
        catch (Exception ex)
        {
            if (!completed)
            {
                try
                {
                    await tx.RollbackAsync(CancellationToken.None);
                }
                catch
                {
                    // Ignore rollback error if transaction already aborted by SQL Server
                }
            }

            sw.Stop();
            return new DmlCommitResult(
                Committed: false,
                Message: "Commit failed and was rolled back.",
                RowsAffected: null,
                ExpectedAffectedRows: approval.ExpectedAffectedRows,
                ElapsedMilliseconds: sw.ElapsedMilliseconds,
                Error: ex.Message);
        }
    }

    private async Task<QueryExecutionResult> ReadPreviewRowsAsync(
        SqlConnection conn,
        SqlTransaction tx,
        string previewSql,
        IReadOnlyList<int> maskedIndices,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        var maxSample = Math.Clamp(_governance.Dml.PreviewSampleRows, 1, 100);
        var maskedSet = maskedIndices.ToHashSet();

        await using var cmd = new SqlCommand(previewSql, conn, tx)
        {
            CommandTimeout = timeoutSeconds
        };

        var sw = Stopwatch.StartNew();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

        var colCount = reader.FieldCount;
        var columns = new string[colCount];
        var maskedNames = new List<string>();
        for (var i = 0; i < colCount; i++)
        {
            var name = reader.GetName(i);
            columns[i] = string.IsNullOrWhiteSpace(name) ? $"Column{i + 1}" : name;
            if (maskedSet.Contains(i))
            {
                maskedNames.Add(columns[i]);
            }
        }

        var rows = new List<object?[]>();
        var truncated = false;
        while (await reader.ReadAsync(cancellationToken))
        {
            if (rows.Count >= maxSample)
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
                else if (maskedSet.Contains(i))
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
