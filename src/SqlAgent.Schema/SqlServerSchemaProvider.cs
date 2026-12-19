using System.Text.Json;
using Microsoft.Data.SqlClient;
using SqlAgent.Core.Configuration;
using SqlAgent.Core.Models;

namespace SqlAgent.Schema;

public interface ISchemaProvider
{
    Task<DatabaseSchema> GetSchemaAsync(bool forceRefresh = false, CancellationToken cancellationToken = default);
}

public sealed class SqlServerSchemaProvider : ISchemaProvider
{
    private readonly string _connectionString;
    private readonly string? _cacheFilePath;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private DatabaseSchema? _cached;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public SqlServerSchemaProvider(string connectionString, string? cacheFilePath = null)
    {
        _connectionString = connectionString;
        _cacheFilePath = cacheFilePath;
    }

    public async Task<DatabaseSchema> GetSchemaAsync(bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            if (!forceRefresh && _cached is not null)
            {
                return _cached;
            }

            if (!forceRefresh && _cacheFilePath is not null && File.Exists(_cacheFilePath))
            {
                var json = await File.ReadAllTextAsync(_cacheFilePath, cancellationToken);
                var loaded = JsonSerializer.Deserialize<DatabaseSchema>(json, JsonOptions);
                if (loaded is not null)
                {
                    _cached = loaded;
                    return _cached;
                }
            }

            var schema = await IntrospectAsync(cancellationToken);
            _cached = schema;

            if (_cacheFilePath is not null)
            {
                var dir = Path.GetDirectoryName(_cacheFilePath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                await File.WriteAllTextAsync(_cacheFilePath, JsonSerializer.Serialize(schema, JsonOptions), cancellationToken);
            }

            return schema;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<DatabaseSchema> IntrospectAsync(CancellationToken cancellationToken)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(cancellationToken);

        var dbName = conn.Database;

        const string tableSql = """
            SELECT
                s.name AS SchemaName,
                t.name AS TableName,
                CAST(ep.value AS NVARCHAR(500)) AS TableDescription,
                ISNULL(SUM(CASE WHEN i.index_id IN (0, 1) THEN p.rows ELSE 0 END), 0) AS RowCnt
            FROM sys.tables t
            INNER JOIN sys.schemas s ON s.schema_id = t.schema_id
            LEFT JOIN sys.indexes i ON i.object_id = t.object_id AND i.index_id IN (0, 1)
            LEFT JOIN sys.partitions p ON p.object_id = t.object_id AND p.index_id = i.index_id
            LEFT JOIN sys.extended_properties ep
                ON ep.major_id = t.object_id AND ep.minor_id = 0 AND ep.name = 'MS_Description'
            WHERE t.is_ms_shipped = 0
            GROUP BY s.name, t.name, CAST(ep.value AS NVARCHAR(500))
            ORDER BY s.name, t.name;
            """;

        const string columnSql = """
            SELECT
                s.name AS SchemaName,
                t.name AS TableName,
                c.name AS ColumnName,
                ty.name AS DataType,
                c.max_length,
                c.precision,
                c.scale,
                c.is_nullable,
                c.is_identity,
                c.is_computed,
                CASE WHEN EXISTS (
                    SELECT 1
                    FROM sys.index_columns ic
                    INNER JOIN sys.indexes idx ON idx.object_id = ic.object_id AND idx.index_id = ic.index_id
                    WHERE idx.is_primary_key = 1
                      AND ic.object_id = c.object_id
                      AND ic.column_id = c.column_id
                ) THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END AS IsPrimaryKey,
                CAST(ep.value AS NVARCHAR(500)) AS ColumnDescription
            FROM sys.columns c
            INNER JOIN sys.tables t ON t.object_id = c.object_id
            INNER JOIN sys.schemas s ON s.schema_id = t.schema_id
            INNER JOIN sys.types ty ON ty.user_type_id = c.user_type_id
            LEFT JOIN sys.extended_properties ep
                ON ep.major_id = c.object_id AND ep.minor_id = c.column_id AND ep.name = 'MS_Description'
            WHERE t.is_ms_shipped = 0
            ORDER BY s.name, t.name, c.column_id;
            """;

        const string fkSql = """
            SELECT
                fk.name AS FkName,
                fs.name AS FromSchema,
                ft.name AS FromTable,
                fc.name AS FromColumn,
                ts.name AS ToSchema,
                tt.name AS ToTable,
                tc.name AS ToColumn
            FROM sys.foreign_keys fk
            INNER JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
            INNER JOIN sys.tables ft ON ft.object_id = fkc.parent_object_id
            INNER JOIN sys.schemas fs ON fs.schema_id = ft.schema_id
            INNER JOIN sys.columns fc ON fc.object_id = fkc.parent_object_id AND fc.column_id = fkc.parent_column_id
            INNER JOIN sys.tables tt ON tt.object_id = fkc.referenced_object_id
            INNER JOIN sys.schemas ts ON ts.schema_id = tt.schema_id
            INNER JOIN sys.columns tc ON tc.object_id = fkc.referenced_object_id AND tc.column_id = fkc.referenced_column_id
            ORDER BY fs.name, ft.name, fk.name;
            """;

        var tableMeta = new List<(string Schema, string Name, string? Description, long RowCount)>();
        await using (var cmd = new SqlCommand(tableSql, conn))
        await using (var rdr = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            while (await rdr.ReadAsync(cancellationToken))
            {
                tableMeta.Add((
                    rdr.GetString(0),
                    rdr.GetString(1),
                    rdr.IsDBNull(2) ? null : rdr.GetString(2),
                    rdr.GetInt64(3)));
            }
        }

        var columnsByTable = new Dictionary<string, List<ColumnSchema>>(StringComparer.OrdinalIgnoreCase);
        await using (var cmd = new SqlCommand(columnSql, conn))
        await using (var rdr = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            while (await rdr.ReadAsync(cancellationToken))
            {
                var key = $"{rdr.GetString(0)}.{rdr.GetString(1)}";
                if (!columnsByTable.TryGetValue(key, out var list))
                {
                    list = [];
                    columnsByTable[key] = list;
                }

                var baseType = rdr.GetString(3);
                var maxLen = rdr.GetInt16(4);
                var precision = rdr.GetByte(5);
                var scale = rdr.GetByte(6);
                var formattedType = FormatDataType(baseType, maxLen, precision, scale);

                list.Add(new ColumnSchema(
                    Name: rdr.GetString(2),
                    DataType: formattedType,
                    IsNullable: rdr.GetBoolean(7),
                    IsPrimaryKey: rdr.GetBoolean(10),
                    IsIdentity: rdr.GetBoolean(8),
                    IsComputed: rdr.GetBoolean(9),
                    Description: rdr.IsDBNull(11) ? null : rdr.GetString(11)));
            }
        }

        var foreignKeys = new List<ForeignKeyInfo>();
        await using (var cmd = new SqlCommand(fkSql, conn))
        await using (var rdr = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            while (await rdr.ReadAsync(cancellationToken))
            {
                foreignKeys.Add(new ForeignKeyInfo(
                    Name: rdr.GetString(0),
                    FromSchema: rdr.GetString(1),
                    FromTable: rdr.GetString(2),
                    FromColumn: rdr.GetString(3),
                    ToSchema: rdr.GetString(4),
                    ToTable: rdr.GetString(5),
                    ToColumn: rdr.GetString(6)));
            }
        }

        var tables = tableMeta
            .Select(m =>
            {
                var key = $"{m.Schema}.{m.Name}";
                var cols = columnsByTable.TryGetValue(key, out var c) ? c : [];
                return new TableSchema(m.Schema, m.Name, m.Description, m.RowCount, cols);
            })
            .ToList();

        return new DatabaseSchema(dbName, DateTimeOffset.UtcNow, tables, foreignKeys);
    }

    private static string FormatDataType(string typeName, short maxLen, byte precision, byte scale)
    {
        return typeName.ToLowerInvariant() switch
        {
            "nvarchar" or "nchar" => maxLen == -1 ? $"{typeName}(max)" : $"{typeName}({maxLen / 2})",
            "varchar" or "char" or "varbinary" or "binary" => maxLen == -1 ? $"{typeName}(max)" : $"{typeName}({maxLen})",
            "decimal" or "numeric" => $"{typeName}({precision},{scale})",
            _ => typeName
        };
    }

    /// <summary>
    /// Returns a privacy-filtered view of the schema that omits blocked schemas, blocked tables,
    /// and blocked columns so the LLM never learns they exist.
    /// </summary>
    public static DatabaseSchema ApplyGovernanceFilter(DatabaseSchema raw, GovernanceOptions governance)
    {
        var visibleTables = raw.Tables
            .Where(t => !governance.IsTableBlocked(t.Schema, t.Name))
            .Select(t => t with
            {
                Columns = t.Columns
                    .Where(c => !governance.IsColumnBlocked(t.Schema, t.Name, c.Name))
                    .ToList()
            })
            .Where(t => t.Columns.Count > 0)
            .ToList();

        var visibleSet = visibleTables
            .Select(t => t.FullName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var visibleFks = raw.ForeignKeys
            .Where(fk =>
                visibleSet.Contains(fk.FromFullTable)
                && visibleSet.Contains(fk.ToFullTable)
                && !governance.IsColumnBlocked(fk.FromSchema, fk.FromTable, fk.FromColumn)
                && !governance.IsColumnBlocked(fk.ToSchema, fk.ToTable, fk.ToColumn))
            .ToList();

        return raw with
        {
            Tables = visibleTables,
            ForeignKeys = visibleFks
        };
    }
}
