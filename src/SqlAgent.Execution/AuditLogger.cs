using System.Text.Json;
using SqlAgent.Core.Configuration;
using SqlAgent.Core.Models;

namespace SqlAgent.Execution;

public interface IAuditLogger
{
    Task WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AuditEntry>> ReadRecentAsync(int limit = 50, CancellationToken cancellationToken = default);
}

public sealed class JsonlAuditLogger : IAuditLogger
{
    private readonly AuditLogOptions _options;
    private readonly string _resolvedPath;
    private readonly SemaphoreSlim _lock = new(1, 1);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false
    };

    public JsonlAuditLogger(AuditLogOptions options, string baseDirectory)
    {
        _options = options;
        _resolvedPath = Path.IsPathRooted(options.Path)
            ? options.Path
            : Path.Combine(baseDirectory, options.Path);
    }

    public async Task WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default)
    {
        if (!_options.Enabled)
        {
            return;
        }

        var sanitized = entry with
        {
            Prompt = _options.StorePrompt ? entry.Prompt : "[redacted]",
            GeneratedSql = _options.StoreSql ? entry.GeneratedSql : "[redacted]"
        };

        var line = JsonSerializer.Serialize(sanitized, JsonOptions) + Environment.NewLine;

        await _lock.WaitAsync(cancellationToken);
        try
        {
            var dir = Path.GetDirectoryName(_resolvedPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            await File.AppendAllTextAsync(_resolvedPath, line, cancellationToken);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<IReadOnlyList<AuditEntry>> ReadRecentAsync(int limit = 50, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_resolvedPath))
        {
            return [];
        }

        await _lock.WaitAsync(cancellationToken);
        try
        {
            var lines = await File.ReadAllLinesAsync(_resolvedPath, cancellationToken);
            var entries = new List<AuditEntry>();
            for (var i = lines.Length - 1; i >= 0 && entries.Count < limit; i--)
            {
                if (string.IsNullOrWhiteSpace(lines[i]))
                {
                    continue;
                }

                try
                {
                    var item = JsonSerializer.Deserialize<AuditEntry>(lines[i], JsonOptions);
                    if (item is not null)
                    {
                        entries.Add(item);
                    }
                }
                catch (JsonException)
                {
                    // Skip malformed line without breaking UI history
                }
            }

            return entries;
        }
        finally
        {
            _lock.Release();
        }
    }
}
