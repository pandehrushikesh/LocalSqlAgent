using System.Text.Json;
using SqlAgent.Core.Models;

namespace SqlAgent.Templates;

public enum TemplateParameterType
{
    String = 0,
    Int = 1,
    BigInt = 2,
    Decimal = 3,
    Bool = 4,
    Date = 5,
    DateTime = 6,
    Guid = 7
}

public sealed record TemplateParameterDefinition(
    string Name,
    TemplateParameterType Type,
    bool Required = true,
    string? DefaultValue = null,
    decimal? MinValue = null,
    decimal? MaxValue = null,
    int? MaxLength = null,
    string? Description = null);

public sealed record QueryTemplateDefinition(
    string Id,
    int Version,
    string Description,
    string Sql,
    string SqlSha256,
    IReadOnlyList<TemplateParameterDefinition> Parameters,
    int MaxRows = 500,
    int CommandTimeoutSeconds = 15,
    int CacheTtlSeconds = 0,
    IReadOnlyList<string>? AllowedClients = null,
    DateTimeOffset CreatedAtUtc = default,
    string? CreatedBy = null,
    IReadOnlyList<string>? Tags = null)
{
    public IReadOnlyList<string> EffectiveAllowedClients => AllowedClients ?? [];
    public IReadOnlyList<string> EffectiveTags => Tags ?? [];
}

public sealed record RegisteredTemplate(
    QueryTemplateDefinition Definition,
    string FilePath,
    bool IsValid,
    IReadOnlyList<string> IntegrityErrors,
    IReadOnlyList<string> DriftWarnings,
    IReadOnlyList<int> MaskedOutputIndices);

public sealed record PromoteTemplateRequest(
    string Id,
    string Description,
    string Sql,
    IReadOnlyList<TemplateParameterDefinition>? Parameters = null,
    int? MaxRows = null,
    int? CommandTimeoutSeconds = null,
    int? CacheTtlSeconds = null,
    IReadOnlyList<string>? AllowedClients = null,
    IReadOnlyList<string>? Tags = null);

public sealed record TemplateExecuteRequest(
    Dictionary<string, JsonElement>? Parameters = null);

public sealed record TemplateExecuteResponse(
    string TemplateId,
    int Version,
    string ClientId,
    bool CacheHit,
    QueryExecutionResult Result,
    DateTimeOffset ExecutedAtUtc);

public sealed record TemplateSummaryDto(
    string Id,
    int Version,
    string Description,
    string Sql,
    string SqlSha256,
    bool IsValid,
    IReadOnlyList<string> IntegrityErrors,
    IReadOnlyList<string> DriftWarnings,
    IReadOnlyList<TemplateParameterDefinition> Parameters,
    int MaxRows,
    int CommandTimeoutSeconds,
    int CacheTtlSeconds,
    IReadOnlyList<string> AllowedClients,
    IReadOnlyList<string> Tags,
    DateTimeOffset CreatedAtUtc);

public sealed record InspectParametersRequest(string Sql);
public sealed record InspectParametersResponse(
    bool Valid,
    IReadOnlyList<string> DetectedParameters,
    IReadOnlyList<string> Errors);
