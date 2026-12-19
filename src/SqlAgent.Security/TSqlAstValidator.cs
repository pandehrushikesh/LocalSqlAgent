using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlAgent.Core.Configuration;
using SqlAgent.Core.Models;

namespace SqlAgent.Security;

public interface ISqlValidator
{
    SqlValidationResult Validate(string sql, DatabaseSchema? fullSchema = null);
}

/// <summary>
/// Deterministic T-SQL AST validator powered by Microsoft.SqlServer.TransactSql.ScriptDom.
/// Enforces read-only governance, single statement execution, no dangerous procs/rowsets,
/// no cross-DB / linked-server names, and table/column allowlists & blocklists (including SELECT * checks).
/// </summary>
public sealed class TSqlAstValidator : ISqlValidator
{
    private readonly GovernanceOptions _governance;

    private static readonly HashSet<string> BlockedFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "OPENROWSET",
        "OPENDATASOURCE",
        "OPENQUERY",
        "OPENXML",
        "FN_MY_PERMISSIONS"
    };

    public TSqlAstValidator(GovernanceOptions governance)
    {
        _governance = governance;
    }

    public SqlValidationResult Validate(string sql, DatabaseSchema? fullSchema = null)
    {
        var errors = new List<string>();
        var passed = new List<string>();
        var referencedTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(sql))
        {
            return SqlValidationResult.Failure(sql ?? string.Empty, ["Generated SQL is empty."], passed, []);
        }

        var normalized = sql.Trim();
        var parser = new TSql170Parser(initialQuotedIdentifiers: true);
        using var reader = new StringReader(normalized);
        var fragment = parser.Parse(reader, out var parseErrors);

        if (parseErrors.Count > 0)
        {
            foreach (var err in parseErrors.Take(5))
            {
                errors.Add($"T-SQL syntax error (line {err.Line}, col {err.Column}): {err.Message}");
            }

            return SqlValidationResult.Failure(normalized, errors, passed, []);
        }

        passed.Add("T-SQL syntax parsed (ScriptDom TSql170)");

        if (fragment is not TSqlScript script)
        {
            return SqlValidationResult.Failure(normalized, ["Unexpected SQL script structure."], passed, []);
        }

        if (script.Batches.Count != 1)
        {
            errors.Add($"Only a single SQL batch is allowed (found {script.Batches.Count}).");
            return SqlValidationResult.Failure(normalized, errors, passed, []);
        }

        var statements = script.Batches[0].Statements;
        if (statements.Count != 1)
        {
            errors.Add($"Only a single SQL statement is allowed (found {statements.Count}).");
            return SqlValidationResult.Failure(normalized, errors, passed, []);
        }

        passed.Add("Single statement only");

        var stmt = statements[0];

        if (_governance.Mode == AgentMode.ReadOnly)
        {
            if (stmt is not SelectStatement selectStmt)
            {
                errors.Add($"Read-only mode allows only SELECT statements (found {stmt.GetType().Name}).");
                return SqlValidationResult.Failure(normalized, errors, passed, []);
            }

            if (selectStmt.Into is not null)
            {
                errors.Add("SELECT ... INTO is blocked in read-only mode because it creates a table.");
                return SqlValidationResult.Failure(normalized, errors, passed, []);
            }

            passed.Add("SELECT/CTE read-only statement (no INTO, DML, DDL, or EXEC)");
        }

        var visitor = new GovernanceVisitor(_governance, fullSchema, errors, referencedTables);
        stmt.Accept(visitor);

        if (errors.Count > 0)
        {
            return SqlValidationResult.Failure(normalized, errors.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), passed, referencedTables.ToList());
        }

        passed.Add("No cross-database or linked-server references");
        passed.Add("No blocked procedures or external rowset calls");
        passed.Add("Schema, table, and sensitive-column governance checks passed");

        var hasExplicitLimit = visitor.RootHasExplicitRowLimit;

        return SqlValidationResult.Success(normalized, passed, referencedTables.OrderBy(t => t).ToList(), hasExplicitLimit);
    }

    private sealed class GovernanceVisitor : TSqlFragmentVisitor
    {
        private readonly GovernanceOptions _governance;
        private readonly DatabaseSchema? _schema;
        private readonly List<string> _errors;
        private readonly HashSet<string> _referencedTables;
        private readonly HashSet<string> _cteNames = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<ResolvedTable> _queryTables = [];
        private readonly Dictionary<string, ResolvedTable> _aliasMap = new(StringComparer.OrdinalIgnoreCase);

        public bool RootHasExplicitRowLimit { get; private set; }

        public GovernanceVisitor(
            GovernanceOptions governance,
            DatabaseSchema? schema,
            List<string> errors,
            HashSet<string> referencedTables)
        {
            _governance = governance;
            _schema = schema;
            _errors = errors;
            _referencedTables = referencedTables;
        }

        public override void ExplicitVisit(SelectStatement node)
        {
            if (node.WithCtesAndXmlNamespaces is not null)
            {
                foreach (var cte in node.WithCtesAndXmlNamespaces.CommonTableExpressions)
                {
                    if (!string.IsNullOrWhiteSpace(cte.ExpressionName?.Value))
                    {
                        _cteNames.Add(cte.ExpressionName.Value);
                    }
                }
            }

            if (node.QueryExpression is QuerySpecification qs)
            {
                if (qs.TopRowFilter is not null || qs.OffsetClause is not null)
                {
                    RootHasExplicitRowLimit = true;
                }
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(QuerySpecification node)
        {
            // Snapshot scope so inner aliases & tables don't leak unexpectedly, while keeping outer aliases visible for correlated subqueries
            var outerAliasSnapshot = new Dictionary<string, ResolvedTable>(_aliasMap, StringComparer.OrdinalIgnoreCase);
            var outerTableCount = _queryTables.Count;

            // Visit FROM first so aliases & real tables are registered before SELECT/WHERE checks
            if (node.FromClause is not null)
            {
                node.FromClause.Accept(this);
            }

            var localTables = _queryTables.Skip(outerTableCount).ToList();

            // Check SELECT expressions (including wildcard SELECT * / t.*)
            foreach (var elem in node.SelectElements)
            {
                if (elem is SelectStarExpression star)
                {
                    ValidateWildcard(star, localTables);
                }
                else
                {
                    elem.Accept(this);
                }
            }

            node.WhereClause?.Accept(this);
            node.GroupByClause?.Accept(this);
            node.HavingClause?.Accept(this);
            node.OrderByClause?.Accept(this);
            node.TopRowFilter?.Accept(this);
            node.OffsetClause?.Accept(this);

            // Restore outer alias map and table list
            _aliasMap.Clear();
            foreach (var kv in outerAliasSnapshot)
            {
                _aliasMap[kv.Key] = kv.Value;
            }

            if (_queryTables.Count > outerTableCount)
            {
                _queryTables.RemoveRange(outerTableCount, _queryTables.Count - outerTableCount);
            }
        }

        public override void ExplicitVisit(NamedTableReference node)
        {
            var obj = node.SchemaObject;
            if (obj.ServerIdentifier is not null)
            {
                _errors.Add($"Linked-server references are blocked: '{FormatSchemaObject(obj)}'.");
                return;
            }

            if (obj.DatabaseIdentifier is not null)
            {
                _errors.Add($"Cross-database references are blocked: '{FormatSchemaObject(obj)}'.");
                return;
            }

            var rawTable = obj.BaseIdentifier?.Value ?? string.Empty;
            var rawSchema = obj.SchemaIdentifier?.Value;

            // Skip CTE references declared inside this query
            if (rawSchema is null && _cteNames.Contains(rawTable))
            {
                return;
            }

            var schema = string.IsNullOrWhiteSpace(rawSchema) ? "dbo" : rawSchema;
            var fullName = $"{schema}.{rawTable}";

            if (!_governance.IsSchemaAllowed(schema))
            {
                _errors.Add($"Access to schema '{schema}' is blocked by governance policy.");
                return;
            }

            if (_governance.IsTableBlocked(schema, rawTable))
            {
                _errors.Add($"Access to table '{fullName}' is blocked by governance policy.");
                return;
            }

            _referencedTables.Add(fullName);

            var resolved = new ResolvedTable(schema, rawTable);
            _queryTables.Add(resolved);
            _aliasMap[rawTable] = resolved;
            _aliasMap[fullName] = resolved;

            if (!string.IsNullOrWhiteSpace(node.Alias?.Value))
            {
                _aliasMap[node.Alias.Value] = resolved;
            }
        }

        public override void ExplicitVisit(ColumnReferenceExpression node)
        {
            if (node.ColumnType == ColumnType.Wildcard)
            {
                return;
            }

            var identifiers = node.MultiPartIdentifier?.Identifiers;
            if (identifiers is null || identifiers.Count == 0)
            {
                return;
            }

            var colName = identifiers[^1].Value;
            if (identifiers.Count == 1)
            {
                // Unqualified column: check against all real tables currently in scope
                foreach (var tbl in _queryTables)
                {
                    if (_governance.IsColumnBlocked(tbl.Schema, tbl.Table, colName))
                    {
                        _errors.Add($"Access to sensitive/blocked column '{tbl.Schema}.{tbl.Table}.{colName}' is denied.");
                    }
                }
            }
            else if (identifiers.Count == 2)
            {
                var qualifier = identifiers[0].Value;
                if (_aliasMap.TryGetValue(qualifier, out var tbl))
                {
                    if (_governance.IsColumnBlocked(tbl.Schema, tbl.Table, colName))
                    {
                        _errors.Add($"Access to sensitive/blocked column '{tbl.Schema}.{tbl.Table}.{colName}' is denied.");
                    }
                }
            }
            else if (identifiers.Count == 3)
            {
                var schema = identifiers[0].Value;
                var table = identifiers[1].Value;
                if (_governance.IsColumnBlocked(schema, table, colName))
                {
                    _errors.Add($"Access to sensitive/blocked column '{schema}.{table}.{colName}' is denied.");
                }
            }
            else if (identifiers.Count >= 4)
            {
                _errors.Add("4-part column references (linked servers) are blocked.");
            }
        }

        public override void ExplicitVisit(FunctionCall node)
        {
            var fnName = node.FunctionName?.Value ?? string.Empty;
            if (BlockedFunctions.Contains(fnName)
                || fnName.StartsWith("xp_", StringComparison.OrdinalIgnoreCase)
                || fnName.StartsWith("sp_", StringComparison.OrdinalIgnoreCase))
            {
                _errors.Add($"Function/procedure '{fnName}' is blocked by security policy.");
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(OpenRowsetTableReference node)
            => _errors.Add("OPENROWSET is blocked by security policy.");

        public override void ExplicitVisit(OpenQueryTableReference node)
            => _errors.Add("OPENQUERY is blocked by security policy.");

        public override void ExplicitVisit(OpenXmlTableReference node)
            => _errors.Add("OPENXML is blocked by security policy.");

        public override void ExplicitVisit(BulkOpenRowset node)
            => _errors.Add("BULK OPENROWSET is blocked by security policy.");

        public override void ExplicitVisit(ExecuteStatement node)
            => _errors.Add("EXEC / EXECUTE statements are blocked in read-only mode.");

        public override void ExplicitVisit(WaitForStatement node)
            => _errors.Add("WAITFOR statements are blocked by security policy.");

        public override void ExplicitVisit(InsertStatement node)
            => _errors.Add("INSERT statements are blocked in read-only mode.");

        public override void ExplicitVisit(UpdateStatement node)
            => _errors.Add("UPDATE statements are blocked in read-only mode.");

        public override void ExplicitVisit(DeleteStatement node)
            => _errors.Add("DELETE statements are blocked in read-only mode.");

        public override void ExplicitVisit(MergeStatement node)
            => _errors.Add("MERGE statements are blocked in read-only mode.");

        public override void ExplicitVisit(DropTableStatement node)
            => _errors.Add("DDL statements are blocked in read-only mode.");

        public override void ExplicitVisit(AlterTableStatement node)
            => _errors.Add("DDL statements are blocked in read-only mode.");

        public override void ExplicitVisit(CreateTableStatement node)
            => _errors.Add("DDL statements are blocked in read-only mode.");

        private void ValidateWildcard(SelectStarExpression star, List<ResolvedTable> localTables)
        {
            if (star.Qualifier is null)
            {
                var offenders = localTables
                    .Where(t => _governance.TableHasBlockedColumns(t.Schema, t.Table))
                    .Select(t => $"{t.Schema}.{t.Table}")
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (offenders.Count > 0)
                {
                    _errors.Add($"SELECT * is blocked on tables with sensitive/blocked columns ({string.Join(", ", offenders)}). Specify allowed column names explicitly.");
                }
            }
            else
            {
                var parts = star.Qualifier.Identifiers;
                var qualifier = parts.Count == 1
                    ? parts[0].Value
                    : string.Join(".", parts.Select(p => p.Value));

                if (_aliasMap.TryGetValue(qualifier, out var tbl) && _governance.TableHasBlockedColumns(tbl.Schema, tbl.Table))
                {
                    _errors.Add($"SELECT {qualifier}.* is blocked because '{tbl.Schema}.{tbl.Table}' contains sensitive/blocked columns. Specify allowed column names explicitly.");
                }
                else if (_cteNames.Contains(qualifier) && localTables.Count == 0 && _schema is null)
                {
                    // Safe CTE projection (underlying tables already validated)
                }
            }
        }

        private static string FormatSchemaObject(SchemaObjectName obj)
        {
            var parts = new List<string>();
            if (obj.ServerIdentifier is not null) parts.Add(obj.ServerIdentifier.Value);
            if (obj.DatabaseIdentifier is not null) parts.Add(obj.DatabaseIdentifier.Value);
            if (obj.SchemaIdentifier is not null) parts.Add(obj.SchemaIdentifier.Value);
            if (obj.BaseIdentifier is not null) parts.Add(obj.BaseIdentifier.Value);
            return string.Join(".", parts);
        }

        private sealed record ResolvedTable(string Schema, string Table);
    }
}
