using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using SqlAgent.Core.Configuration;
using SqlAgent.Core.Models;

namespace SqlAgent.Templates;

public interface ITemplateRegistry
{
    Task<IReadOnlyList<RegisteredTemplate>> ReloadAsync(DatabaseSchema? schema, CancellationToken ct = default);
    IReadOnlyList<RegisteredTemplate> ListAll();
    RegisteredTemplate? GetLatest(string id);
    RegisteredTemplate? Get(string id, int version);
    Task<RegisteredTemplate> PromoteAsync(PromoteTemplateRequest request, DatabaseSchema? schema, string createdBy, CancellationToken ct = default);
    bool DeleteVersion(string id, int? version = null);
}

/// <summary>
/// Git-friendly versioned JSON template registry stored under templates/{id}.v{version}.json.
/// Verifies SHA-256 integrity, ReadOnly ScriptDom AST rules, and schema drift on every load.
/// Invalid or tampered files are quarantined (visible in status, never executable).
/// </summary>
public sealed class FileTemplateRegistry : ITemplateRegistry
{
    private readonly string _templatesDirectory;
    private readonly GovernanceOptions _governance;
    private readonly V3Options _v3Options;
    private readonly ConcurrentDictionary<string, RegisteredTemplate> _byKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public FileTemplateRegistry(string templatesDirectory, GovernanceOptions governance, V3Options v3Options)
    {
        _templatesDirectory = templatesDirectory;
        _governance = governance;
        _v3Options = v3Options;
    }

    public async Task<IReadOnlyList<RegisteredTemplate>> ReloadAsync(DatabaseSchema? schema, CancellationToken ct = default)
    {
        Directory.CreateDirectory(_templatesDirectory);

        var loaded = new Dictionary<string, RegisteredTemplate>(StringComparer.OrdinalIgnoreCase);
        var files = Directory.GetFiles(_templatesDirectory, "*.json", SearchOption.TopDirectoryOnly);

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var raw = await File.ReadAllTextAsync(file, ct);
                var def = JsonSerializer.Deserialize<QueryTemplateDefinition>(raw, JsonOptions);
                if (def is null)
                {
                    continue;
                }

                var (isValid, errors, drift, maskedIndices) = TemplateSecurityValidator.ValidateTemplate(
                    def, _governance, schema, verifyHash: true);

                var reg = new RegisteredTemplate(def, file, isValid, errors, drift, maskedIndices);
                loaded[Key(def.Id, def.Version)] = reg;
            }
            catch (Exception ex)
            {
                var fallbackId = Path.GetFileNameWithoutExtension(file);
                var placeholder = new QueryTemplateDefinition(
                    Id: fallbackId,
                    Version: 0,
                    Description: "Corrupted template JSON",
                    Sql: string.Empty,
                    SqlSha256: string.Empty,
                    Parameters: []);
                loaded[$"__corrupt__:{file}"] = new RegisteredTemplate(
                    placeholder,
                    file,
                    IsValid: false,
                    IntegrityErrors: [$"Failed to parse template JSON: {ex.Message}"],
                    DriftWarnings: [],
                    MaskedOutputIndices: []);
            }
        }

        _byKey.Clear();
        foreach (var kv in loaded)
        {
            _byKey[kv.Key] = kv.Value;
        }

        return ListAll();
    }

    public IReadOnlyList<RegisteredTemplate> ListAll()
    {
        return _byKey.Values
            .OrderBy(t => t.Definition.Id, StringComparer.OrdinalIgnoreCase)
            .ThenByDescending(t => t.Definition.Version)
            .ToList();
    }

    public RegisteredTemplate? GetLatest(string id)
    {
        if (!TemplateSecurityValidator.IsValidTemplateId(id))
        {
            return null;
        }

        return _byKey.Values
            .Where(t => string.Equals(t.Definition.Id, id, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(t => t.Definition.Version)
            .FirstOrDefault();
    }

    public RegisteredTemplate? Get(string id, int version)
    {
        if (!TemplateSecurityValidator.IsValidTemplateId(id))
        {
            return null;
        }

        return _byKey.TryGetValue(Key(id, version), out var reg) ? reg : null;
    }

    public async Task<RegisteredTemplate> PromoteAsync(
        PromoteTemplateRequest request,
        DatabaseSchema? schema,
        string createdBy,
        CancellationToken ct = default)
    {
        var id = (request.Id ?? string.Empty).Trim().ToLowerInvariant();
        if (!TemplateSecurityValidator.IsValidTemplateId(id))
        {
            throw new ArgumentException($"Invalid template ID '{request.Id}'. Use 2–64 lowercase letters, digits, '-' or '_'.");
        }

        var normalizedSql = (request.Sql ?? string.Empty).Trim();
        var parameters = (request.Parameters ?? [])
            .Select(p => p with { Name = TemplateSecurityValidator.NormalizeParamName(p.Name) })
            .ToList();

        await _writeLock.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(_templatesDirectory);

            var existingMax = _byKey.Values
                .Where(t => string.Equals(t.Definition.Id, id, StringComparison.OrdinalIgnoreCase))
                .Select(t => t.Definition.Version)
                .DefaultIfEmpty(0)
                .Max();

            var nextVersion = existingMax + 1;
            var maxRows = Math.Clamp(request.MaxRows ?? _governance.MaxRows, 1, Math.Max(1, _governance.MaxRows));
            var timeout = Math.Clamp(request.CommandTimeoutSeconds ?? _governance.CommandTimeoutSeconds, 1, 120);
            var cacheTtl = Math.Clamp(request.CacheTtlSeconds ?? _v3Options.DefaultCacheTtlSeconds, 0, 3600);

            var def = new QueryTemplateDefinition(
                Id: id,
                Version: nextVersion,
                Description: (request.Description ?? string.Empty).Trim(),
                Sql: normalizedSql,
                SqlSha256: TemplateSecurityValidator.ComputeSqlSha256(normalizedSql),
                Parameters: parameters,
                MaxRows: maxRows,
                CommandTimeoutSeconds: timeout,
                CacheTtlSeconds: cacheTtl,
                AllowedClients: request.AllowedClients?.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [],
                CreatedAtUtc: DateTimeOffset.UtcNow,
                CreatedBy: createdBy,
                Tags: request.Tags?.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? []);

            var (isValid, errors, drift, maskedIndices) = TemplateSecurityValidator.ValidateTemplate(
                def, _governance, schema, verifyHash: true);

            if (!isValid)
            {
                throw new InvalidOperationException("Template failed read-only governance validation: " + string.Join(" | ", errors));
            }

            var filePath = Path.Combine(_templatesDirectory, $"{id}.v{nextVersion}.json");
            var tempPath = filePath + ".tmp";
            var json = JsonSerializer.Serialize(def, JsonOptions);
            await File.WriteAllTextAsync(tempPath, json, ct);
            File.Move(tempPath, filePath, overwrite: true);

            var reg = new RegisteredTemplate(def, filePath, true, [], drift, maskedIndices);
            _byKey[Key(def.Id, def.Version)] = reg;
            return reg;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public bool DeleteVersion(string id, int? version = null)
    {
        if (!TemplateSecurityValidator.IsValidTemplateId(id))
        {
            return false;
        }

        var targets = _byKey.Values
            .Where(t => string.Equals(t.Definition.Id, id, StringComparison.OrdinalIgnoreCase)
                        && (!version.HasValue || t.Definition.Version == version.Value))
            .ToList();

        if (targets.Count == 0)
        {
            return false;
        }

        foreach (var target in targets)
        {
            _byKey.TryRemove(Key(target.Definition.Id, target.Definition.Version), out _);
            if (File.Exists(target.FilePath))
            {
                File.Delete(target.FilePath);
            }
        }

        return true;
    }

    private static string Key(string id, int version) => $"{id.ToLowerInvariant()}:v{version}";
}
