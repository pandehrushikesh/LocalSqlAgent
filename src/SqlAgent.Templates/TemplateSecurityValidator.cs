using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlAgent.Core.Configuration;
using SqlAgent.Core.Models;
using SqlAgent.Security;

namespace SqlAgent.Templates;

public static partial class TemplateSecurityValidator
{
    public static string ComputeSqlSha256(string sql)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(sql.Trim()));
        return Convert.ToHexStringLower(bytes);
    }

    public static bool IsValidTemplateId(string? id)
        => !string.IsNullOrWhiteSpace(id) && TemplateIdRegex().IsMatch(id.Trim());

    public static bool IsValidParameterName(string? name)
        => !string.IsNullOrWhiteSpace(name) && ParamNameRegex().IsMatch(name.Trim());

    /// <summary>
    /// Creates a strict ReadOnly governance clone so V3 templates can NEVER run DML/DDL/EXEC,
    /// even when V2 DmlConfirm mode is enabled for the local operator.
    /// </summary>
    public static GovernanceOptions CreateReadOnlyGovernanceClone(GovernanceOptions source)
    {
        return new GovernanceOptions
        {
            Mode = AgentMode.ReadOnly,
            MaxRows = source.MaxRows,
            CommandTimeoutSeconds = source.CommandTimeoutSeconds,
            MaxRetries = 0,
            EnforceLoopbackOnly = source.EnforceLoopbackOnly,
            AllowedSchemas = [.. source.AllowedSchemas],
            BlockedSchemas = [.. source.BlockedSchemas],
            BlockedTables = [.. source.BlockedTables],
            BlockedColumns = [.. source.BlockedColumns],
            MaskedColumns = [.. source.MaskedColumns],
            AuditLog = source.AuditLog
        };
    }

    public static (IReadOnlyList<string> Parameters, IReadOnlyList<string> ParseErrors) DetectSqlParameters(string sql)
    {
        var parser = new TSql170Parser(initialQuotedIdentifiers: true);
        using var reader = new StringReader(sql ?? string.Empty);
        var fragment = parser.Parse(reader, out var parseErrors);

        if (parseErrors.Count > 0)
        {
            return ([], parseErrors.Take(5).Select(e => $"Line {e.Line}, Col {e.Column}: {e.Message}").ToList());
        }

        var collector = new VariableCollector();
        fragment.Accept(collector);
        return (collector.Names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList(), []);
    }

    public static (bool IsValid, IReadOnlyList<string> Errors, IReadOnlyList<string> DriftWarnings, IReadOnlyList<int> MaskedIndices) ValidateTemplate(
        QueryTemplateDefinition template,
        GovernanceOptions governance,
        DatabaseSchema? fullSchema,
        bool verifyHash = true)
    {
        var errors = new List<string>();
        var driftWarnings = new List<string>();

        if (!IsValidTemplateId(template.Id))
        {
            errors.Add($"Invalid template ID '{template.Id}'. Use 2–64 lowercase letters, digits, '-' or '_'.");
        }

        if (template.Version < 1)
        {
            errors.Add("Template version must be >= 1.");
        }

        if (string.IsNullOrWhiteSpace(template.Sql))
        {
            errors.Add("Template SQL cannot be empty.");
            return (false, errors, driftWarnings, []);
        }

        if (verifyHash)
        {
            var expected = ComputeSqlSha256(template.Sql);
            if (!string.Equals(template.SqlSha256, expected, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add("SHA-256 integrity check failed: template SQL was modified on disk without re-promoting.");
            }
        }

        // Always enforce ReadOnly mode on V3 templates regardless of operator Mode
        var readOnlyGov = CreateReadOnlyGovernanceClone(governance);
        var validator = new TSqlAstValidator(readOnlyGov);
        var sqlValidation = validator.Validate(template.Sql, fullSchema);

        if (!sqlValidation.IsValid)
        {
            errors.AddRange(sqlValidation.Errors);
        }

        // Verify parameter declarations match every @param referenced in the SQL
        var (detectedParams, _) = DetectSqlParameters(template.Sql);
        var declaredSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var p in template.Parameters)
        {
            var norm = NormalizeParamName(p.Name);
            if (!IsValidParameterName(norm))
            {
                errors.Add($"Invalid parameter name '{p.Name}'. Expected format '@ParamName'.");
                continue;
            }

            if (!declaredSet.Add(norm))
            {
                errors.Add($"Duplicate parameter declaration '{norm}'.");
            }

            if (p.MinValue.HasValue && p.MaxValue.HasValue && p.MinValue > p.MaxValue)
            {
                errors.Add($"Parameter '{norm}' has MinValue > MaxValue.");
            }
        }

        foreach (var detected in detectedParams)
        {
            if (!declaredSet.Contains(detected))
            {
                errors.Add($"SQL references parameter '{detected}', which is not declared in template Parameters.");
            }
        }

        foreach (var declared in declaredSet)
        {
            if (!detectedParams.Any(d => string.Equals(d, declared, StringComparison.OrdinalIgnoreCase)))
            {
                driftWarnings.Add($"Declared parameter '{declared}' is not referenced in SQL.");
            }
        }

        // Schema-drift detection (referenced table disappeared)
        if (fullSchema is not null)
        {
            foreach (var fullTbl in sqlValidation.ReferencedTables)
            {
                var parts = fullTbl.Split('.', 2);
                if (parts.Length == 2 && fullSchema.FindTable(parts[0], parts[1]) is null)
                {
                    driftWarnings.Add($"Schema drift: referenced table '{fullTbl}' was not found in {fullSchema.DatabaseName}.");
                }
            }
        }

        return (errors.Count == 0, errors, driftWarnings, sqlValidation.EffectiveMaskedOutputIndices);
    }

    public static (bool Ok, List<SqlParameter> SqlParameters, string CanonicalParamKey, IReadOnlyList<string> Errors) BindParameters(
        IReadOnlyList<TemplateParameterDefinition> definitions,
        Dictionary<string, JsonElement>? rawValues)
    {
        var errors = new List<string>();
        var sqlParams = new List<SqlParameter>();
        var canonicalParts = new List<string>();

        var lookup = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        if (rawValues is not null)
        {
            foreach (var kv in rawValues)
            {
                lookup[NormalizeParamName(kv.Key)] = kv.Value;
            }
        }

        var declaredNames = definitions
            .Select(d => NormalizeParamName(d.Name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var extra in lookup.Keys)
        {
            if (!declaredNames.Contains(extra))
            {
                errors.Add($"Unexpected parameter '{extra}'.");
            }
        }

        foreach (var def in definitions.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
        {
            var name = NormalizeParamName(def.Name);
            var hasValue = lookup.TryGetValue(name, out var elem)
                           && elem.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);

            if (!hasValue)
            {
                if (def.DefaultValue is not null)
                {
                    if (!TryParseStringValue(def, def.DefaultValue, out var defaultObj, out var defErr))
                    {
                        errors.Add(defErr!);
                        continue;
                    }

                    sqlParams.Add(BuildSqlParameter(name, def, defaultObj));
                    canonicalParts.Add($"{name}={FormatCanonical(defaultObj)}");
                }
                else if (def.Required)
                {
                    errors.Add($"Missing required parameter '{name}'.");
                }
                else
                {
                    sqlParams.Add(BuildSqlParameter(name, def, DBNull.Value));
                    canonicalParts.Add($"{name}=<NULL>");
                }

                continue;
            }

            if (!TryParseJsonValue(def, elem, out var typedValue, out var err))
            {
                errors.Add(err!);
                continue;
            }

            sqlParams.Add(BuildSqlParameter(name, def, typedValue));
            canonicalParts.Add($"{name}={FormatCanonical(typedValue)}");
        }

        return (errors.Count == 0, sqlParams, string.Join("&", canonicalParts), errors);
    }

    public static string NormalizeParamName(string name)
    {
        var trimmed = (name ?? string.Empty).Trim();
        return trimmed.StartsWith('@') ? trimmed : "@" + trimmed;
    }

    private static bool TryParseJsonValue(
        TemplateParameterDefinition def,
        JsonElement elem,
        out object value,
        out string? error)
    {
        var raw = elem.ValueKind == JsonValueKind.String ? elem.GetString() ?? string.Empty : elem.GetRawText();
        return TryParseStringValue(def, raw, out value, out error);
    }

    private static bool TryParseStringValue(
        TemplateParameterDefinition def,
        string raw,
        out object value,
        out string? error)
    {
        var name = NormalizeParamName(def.Name);
        value = DBNull.Value;
        error = null;

        switch (def.Type)
        {
            case TemplateParameterType.String:
                var maxLen = def.MaxLength ?? 4000;
                if (raw.Length > maxLen)
                {
                    error = $"Parameter '{name}' exceeds MaxLength ({maxLen}).";
                    return false;
                }
                value = raw;
                return true;

            case TemplateParameterType.Int:
                if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i))
                {
                    error = $"Parameter '{name}' must be an integer.";
                    return false;
                }
                if (def.MinValue.HasValue && i < def.MinValue.Value)
                {
                    error = $"Parameter '{name}' must be >= {def.MinValue.Value}.";
                    return false;
                }
                if (def.MaxValue.HasValue && i > def.MaxValue.Value)
                {
                    error = $"Parameter '{name}' must be <= {def.MaxValue.Value}.";
                    return false;
                }
                value = i;
                return true;

            case TemplateParameterType.BigInt:
                if (!long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l))
                {
                    error = $"Parameter '{name}' must be a 64-bit integer.";
                    return false;
                }
                if (def.MinValue.HasValue && l < def.MinValue.Value)
                {
                    error = $"Parameter '{name}' must be >= {def.MinValue.Value}.";
                    return false;
                }
                if (def.MaxValue.HasValue && l > def.MaxValue.Value)
                {
                    error = $"Parameter '{name}' must be <= {def.MaxValue.Value}.";
                    return false;
                }
                value = l;
                return true;

            case TemplateParameterType.Decimal:
                if (!decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var dec))
                {
                    error = $"Parameter '{name}' must be a decimal number.";
                    return false;
                }
                if (def.MinValue.HasValue && dec < def.MinValue.Value)
                {
                    error = $"Parameter '{name}' must be >= {def.MinValue.Value}.";
                    return false;
                }
                if (def.MaxValue.HasValue && dec > def.MaxValue.Value)
                {
                    error = $"Parameter '{name}' must be <= {def.MaxValue.Value}.";
                    return false;
                }
                value = dec;
                return true;

            case TemplateParameterType.Bool:
                if (!bool.TryParse(raw, out var b))
                {
                    error = $"Parameter '{name}' must be true or false.";
                    return false;
                }
                value = b;
                return true;

            case TemplateParameterType.Date:
                if (!DateOnly.TryParse(raw, CultureInfo.InvariantCulture, out var d))
                {
                    error = $"Parameter '{name}' must be a valid date (YYYY-MM-DD).";
                    return false;
                }
                value = d.ToDateTime(TimeOnly.MinValue);
                return true;

            case TemplateParameterType.DateTime:
                if (!DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt))
                {
                    error = $"Parameter '{name}' must be a valid ISO date/time.";
                    return false;
                }
                value = dt;
                return true;

            case TemplateParameterType.Guid:
                if (!Guid.TryParse(raw, out var g))
                {
                    error = $"Parameter '{name}' must be a valid GUID.";
                    return false;
                }
                value = g;
                return true;

            default:
                error = $"Unsupported parameter type '{def.Type}'.";
                return false;
        }
    }

    private static SqlParameter BuildSqlParameter(string name, TemplateParameterDefinition def, object value)
    {
        var sqlDbType = def.Type switch
        {
            TemplateParameterType.String => SqlDbType.NVarChar,
            TemplateParameterType.Int => SqlDbType.Int,
            TemplateParameterType.BigInt => SqlDbType.BigInt,
            TemplateParameterType.Decimal => SqlDbType.Decimal,
            TemplateParameterType.Bool => SqlDbType.Bit,
            TemplateParameterType.Date => SqlDbType.Date,
            TemplateParameterType.DateTime => SqlDbType.DateTime2,
            TemplateParameterType.Guid => SqlDbType.UniqueIdentifier,
            _ => SqlDbType.NVarChar
        };

        var param = new SqlParameter(name, sqlDbType)
        {
            Value = value
        };

        if (sqlDbType == SqlDbType.NVarChar)
        {
            param.Size = Math.Clamp(def.MaxLength ?? 4000, 1, 4000);
        }

        return param;
    }

    private static string FormatCanonical(object val) => val switch
    {
        DBNull => "<NULL>",
        DateTime dt => dt.ToString("O", CultureInfo.InvariantCulture),
        decimal d => d.ToString(CultureInfo.InvariantCulture),
        _ => val.ToString() ?? string.Empty
    };

    private sealed class VariableCollector : TSqlFragmentVisitor
    {
        public HashSet<string> Names { get; } = new(StringComparer.OrdinalIgnoreCase);

        public override void ExplicitVisit(VariableReference node)
        {
            if (!string.IsNullOrWhiteSpace(node.Name))
            {
                Names.Add(node.Name);
            }
        }
    }

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_-]{1,63}$")]
    private static partial Regex TemplateIdRegex();

    [GeneratedRegex(@"^@[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex ParamNameRegex();
}
