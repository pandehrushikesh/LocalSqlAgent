using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Data.SqlClient;
using SqlAgent.Core.Configuration;
using SqlAgent.Core.Models;

namespace SqlAgent.Templates;

public interface ITemplateExecutor
{
    Task<TemplateExecuteResponse> ExecuteAsync(
        RegisteredTemplate template,
        TemplateExecuteRequest request,
        string clientId,
        CancellationToken cancellationToken = default);

    void ClearCache(string? templateId = null);
}

/// <summary>
/// Deterministic, zero-LLM runtime executor for V3 promoted query templates.
/// Uses strongly-typed SqlParameter binding, ReadOnly DB connection, MaxRows caps, AST-index masking,
/// and optional per-template in-memory response caching.
/// </summary>
public sealed class ParameterizedTemplateExecutor : ITemplateExecutor
{
    private readonly string _connectionString;
    private readonly GovernanceOptions _governance;
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.Ordinal);

    public ParameterizedTemplateExecutor(string connectionString, GovernanceOptions governance)
    {
        _connectionString = connectionString;
        _governance = governance;
    }

    public async Task<TemplateExecuteResponse> ExecuteAsync(
        RegisteredTemplate template,
        TemplateExecuteRequest request,
        string clientId,
        CancellationToken cancellationToken = default)
    {
        if (!template.IsValid)
        {
            throw new InvalidOperationException($"Template '{template.Definition.Id}' v{template.Definition.Version} failed integrity checks: {string.Join(" | ", template.IntegrityErrors)}");
        }

        // Re-verify SHA-256 hash on every execution (defense-in-depth)
        var currentHash = TemplateSecurityValidator.ComputeSqlSha256(template.Definition.Sql);
        if (!string.Equals(template.Definition.SqlSha256, currentHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Template integrity hash mismatch detected at execution time.");
        }

        var (ok, sqlParams, canonicalKey, bindErrors) = TemplateSecurityValidator.BindParameters(
            template.Definition.Parameters, request.Parameters);
        if (!ok)
        {
            throw new ArgumentException(string.Join(" | ", bindErrors));
        }

        var def = template.Definition;
        var cacheKey = $"{def.Id}:v{def.Version}:{canonicalKey}";
        if (def.CacheTtlSeconds > 0 && _cache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAtUtc > DateTimeOffset.UtcNow)
        {
            return new TemplateExecuteResponse(def.Id, def.Version, clientId, CacheHit: true, cached.Result, DateTimeOffset.UtcNow);
        }

        var maxRows = Math.Clamp(def.MaxRows, 1, Math.Max(1, _governance.MaxRows));
        var timeout = Math.Clamp(def.CommandTimeoutSeconds, 1, 120);
        var maskedSet = template.MaskedOutputIndices.ToHashSet();

        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(cancellationToken);

        await using var cmd = new SqlCommand(def.Sql, conn)
        {
            CommandTimeout = timeout
        };
        foreach (var p in sqlParams)
        {
            cmd.Parameters.Add(p);
        }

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
        var result = new QueryExecutionResult(columns, rows, rows.Count, truncated, sw.ElapsedMilliseconds, maskedNames);

        if (def.CacheTtlSeconds > 0)
        {
            CleanupExpiredCache();
            _cache[cacheKey] = new CacheEntry(result, DateTimeOffset.UtcNow.AddSeconds(def.CacheTtlSeconds));
        }

        return new TemplateExecuteResponse(def.Id, def.Version, clientId, CacheHit: false, result, DateTimeOffset.UtcNow);
    }

    public void ClearCache(string? templateId = null)
    {
        if (string.IsNullOrWhiteSpace(templateId))
        {
            _cache.Clear();
            return;
        }

        var prefix = templateId.ToLowerInvariant() + ":";
        foreach (var key in _cache.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                _cache.TryRemove(key, out _);
            }
        }
    }

    private void CleanupExpiredCache()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var kv in _cache)
        {
            if (kv.Value.ExpiresAtUtc <= now)
            {
                _cache.TryRemove(kv.Key, out _);
            }
        }
    }

    private sealed record CacheEntry(QueryExecutionResult Result, DateTimeOffset ExpiresAtUtc);
}
