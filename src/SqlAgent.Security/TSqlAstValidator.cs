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
        var statementKind = stmt switch
        {
            SelectStatement => SqlStatementKind.Select,
            InsertStatement => SqlStatementKind.Insert,
            UpdateStatement => SqlStatementKind.Update,
            DeleteStatement => SqlStatementKind.Delete,
            _ => SqlStatementKind.Other
        };

        if (_governance.Mode == AgentMode.ReadOnly)
        {
            if (stmt is not SelectStatement selectStmt)
            {
                errors.Add($"Read-only mode allows only SELECT statements (found {stmt.GetType().Name}).");
                return SqlValidationResult.Failure(normalized, errors, passed, [], statementKind);
            }

            if (selectStmt.Into is not null)
            {
                errors.Add("SELECT ... INTO is blocked in read-only mode because it creates a table.");
                return SqlValidationResult.Failure(normalized, errors, passed, [], statementKind);
            }

            passed.Add("SELECT/CTE read-only statement (no INTO, DML, DDL, or EXEC)");
        }
        else if (_governance.Mode == AgentMode.DmlConfirm)
        {
            if (stmt is SelectStatement selectStmt)
            {
                if (selectStmt.Into is not null)
                {
                    errors.Add("SELECT ... INTO is blocked because it creates a table.");
                    return SqlValidationResult.Failure(normalized, errors, passed, [], statementKind);
                }

                passed.Add("SELECT/CTE read-only statement");
            }
            else if (stmt is InsertStatement or UpdateStatement or DeleteStatement)
            {
                passed.Add($"{statementKind.ToString().ToUpperInvariant()} allowed in DmlConfirm mode (dry-run + approval required)");
            }
            else
            {
                errors.Add($"DmlConfirm mode allows only SELECT, INSERT, UPDATE, or DELETE statements (found {stmt.GetType().Name}). DDL, MERGE, TRUNCATE, and EXEC are blocked.");
                return SqlValidationResult.Failure(normalized, errors, passed, [], statementKind);
            }
        }

        var visitor = new GovernanceVisitor(_governance, fullSchema, errors, referencedTables);
        stmt.Accept(visitor);

        if (errors.Count > 0)
        {
            return SqlValidationResult.Failure(
                normalized,
                errors.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                passed,
                referencedTables.ToList(),
                statementKind,
                visitor.DmlTargetTable);
        }

        IReadOnlyList<int> maskedIndices = [];
        IReadOnlyList<string> maskedLabels = [];
        string? previewSelectSql = null;
        IReadOnlyList<int> previewMaskedIndices = [];

        if (stmt is SelectStatement rootSelect && _governance.MaskedColumns.Count > 0)
        {
            var maskAnalysis = MaskedProjectionAnalyzer.Analyze(rootSelect, _governance, fullSchema);
            if (maskAnalysis.Errors.Count > 0)
            {
                return SqlValidationResult.Failure(
                    normalized,
                    maskAnalysis.Errors.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    passed,
                    referencedTables.ToList(),
                    statementKind);
            }

            maskedIndices = maskAnalysis.MaskedIndices;
            maskedLabels = maskAnalysis.MaskedLabels;
            if (maskedIndices.Count > 0)
            {
                passed.Add($"AST masking lineage tagged {maskedIndices.Count} output column(s)");
            }
        }
        else if (statementKind is SqlStatementKind.Update or SqlStatementKind.Delete)
        {
            (previewSelectSql, previewMaskedIndices) = BuildDmlPreviewQuery(stmt, normalized, visitor, fullSchema, _governance);
            if (_governance.Dml.RequireWhereClause)
            {
                passed.Add("Explicit WHERE clause verified");
            }

            if (!string.IsNullOrWhiteSpace(visitor.DmlTargetTable))
            {
                passed.Add($"Target table write policy passed ({visitor.DmlTargetTable})");
            }
        }
        else if (statementKind == SqlStatementKind.Insert && !string.IsNullOrWhiteSpace(visitor.DmlTargetTable))
        {
            passed.Add($"Target table write policy passed ({visitor.DmlTargetTable})");
        }

        passed.Add("No cross-database or linked-server references");
        passed.Add("No blocked procedures or external rowset calls");
        passed.Add("Schema, table, and sensitive-column governance checks passed");

        var hasExplicitLimit = visitor.RootHasExplicitRowLimit;

        return SqlValidationResult.Success(
            normalized,
            passed,
            referencedTables.OrderBy(t => t).ToList(),
            hasExplicitLimit,
            maskedIndices,
            maskedLabels,
            statementKind,
            visitor.DmlTargetTable,
            previewSelectSql,
            previewMaskedIndices);
    }

    private static (string? Sql, IReadOnlyList<int> MaskedIndices) BuildDmlPreviewQuery(
        TSqlStatement stmt,
        string sourceSql,
        GovernanceVisitor visitor,
        DatabaseSchema? schema,
        GovernanceOptions governance)
    {
        if (schema is null || string.IsNullOrWhiteSpace(visitor.DmlTargetSchema) || string.IsNullOrWhiteSpace(visitor.DmlTargetName))
        {
            return (null, []);
        }

        var tableMeta = schema.FindTable(visitor.DmlTargetSchema, visitor.DmlTargetName);
        if (tableMeta is null)
        {
            return (null, []);
        }

        WhereClause? whereClause = null;
        FromClause? fromClause = null;

        if (stmt is UpdateStatement upd)
        {
            whereClause = upd.UpdateSpecification?.WhereClause;
            fromClause = upd.UpdateSpecification?.FromClause;
        }
        else if (stmt is DeleteStatement del)
        {
            whereClause = del.DeleteSpecification?.WhereClause;
            fromClause = del.DeleteSpecification?.FromClause;
        }

        var qualifierPrefix = string.IsNullOrWhiteSpace(visitor.DmlTargetQualifier)
            ? string.Empty
            : $"{visitor.DmlTargetQualifier}.";

        var allowedCols = tableMeta.Columns
            .Where(c => !governance.IsColumnBlocked(tableMeta.Schema, tableMeta.Name, c.Name))
            .ToList();

        if (allowedCols.Count == 0)
        {
            return (null, []);
        }

        var maskedIndices = new List<int>();
        var selectCols = new List<string>(allowedCols.Count);
        for (var i = 0; i < allowedCols.Count; i++)
        {
            var col = allowedCols[i];
            selectCols.Add($"{qualifierPrefix}[{col.Name.Replace("]", "]]")}]");
            if (governance.IsColumnMasked(tableMeta.Schema, tableMeta.Name, col.Name))
            {
                maskedIndices.Add(i);
            }
        }

        var fromSql = fromClause is not null
            ? SliceFragment(sourceSql, fromClause)
            : $"FROM [{tableMeta.Schema.Replace("]", "]]")}].[{tableMeta.Name.Replace("]", "]]")}]";

        var whereSql = whereClause is not null
            ? " " + SliceFragment(sourceSql, whereClause)
            : string.Empty;

        var sampleRows = Math.Clamp(governance.Dml.PreviewSampleRows, 1, 100);
        return ($"SELECT TOP ({sampleRows}) {string.Join(", ", selectCols)} {fromSql}{whereSql};", maskedIndices);
    }

    private static string SliceFragment(string sql, TSqlFragment fragment)
    {
        var start = fragment.StartOffset;
        var length = fragment.FragmentLength;
        if (start < 0 || length <= 0 || start + length > sql.Length)
        {
            return string.Empty;
        }

        return sql.Substring(start, length).Trim();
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
        private readonly HashSet<string> _validQualifiers = new(StringComparer.OrdinalIgnoreCase);

        public bool RootHasExplicitRowLimit { get; private set; }
        public string? DmlTargetSchema { get; private set; }
        public string? DmlTargetName { get; private set; }
        public string? DmlTargetQualifier { get; private set; }
        public string? DmlTargetTable => DmlTargetSchema is not null && DmlTargetName is not null
            ? $"{DmlTargetSchema}.{DmlTargetName}"
            : null;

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

            // Visit CTE definitions before the main query
            if (node.WithCtesAndXmlNamespaces is not null)
            {
                foreach (var cte in node.WithCtesAndXmlNamespaces.CommonTableExpressions)
                {
                    var savedAliases = SnapshotAliases();
                    var savedQualifiers = new HashSet<string>(_validQualifiers, StringComparer.OrdinalIgnoreCase);
                    var savedTableCount = _queryTables.Count;

                    _aliasMap.Clear();
                    _validQualifiers.Clear();
                    _queryTables.Clear();

                    cte.QueryExpression?.Accept(this);

                    RestoreScope(savedAliases, savedQualifiers, savedTableCount);
                }
            }

            node.QueryExpression?.Accept(this);
        }

        public override void ExplicitVisit(QuerySpecification node)
        {
            // Snapshot scope so inner aliases & tables don't leak unexpectedly, while keeping outer aliases visible for correlated subqueries
            var outerAliasSnapshot = SnapshotAliases();
            var outerQualifiers = new HashSet<string>(_validQualifiers, StringComparer.OrdinalIgnoreCase);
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

            RestoreScope(outerAliasSnapshot, outerQualifiers, outerTableCount);
        }

        public override void ExplicitVisit(QueryDerivedTable node)
        {
            var outerAliasSnapshot = SnapshotAliases();
            var outerQualifiers = new HashSet<string>(_validQualifiers, StringComparer.OrdinalIgnoreCase);
            var outerTableCount = _queryTables.Count;

            _aliasMap.Clear();
            _validQualifiers.Clear();
            _queryTables.Clear();

            node.QueryExpression?.Accept(this);

            RestoreScope(outerAliasSnapshot, outerQualifiers, outerTableCount);

            if (!string.IsNullOrWhiteSpace(node.Alias?.Value))
            {
                _validQualifiers.Add(node.Alias.Value);
            }
        }

        public override void ExplicitVisit(SchemaObjectFunctionTableReference node)
        {
            var fnName = node.SchemaObject?.BaseIdentifier?.Value ?? string.Empty;
            if (BlockedFunctions.Contains(fnName)
                || fnName.StartsWith("xp_", StringComparison.OrdinalIgnoreCase)
                || fnName.StartsWith("sp_", StringComparison.OrdinalIgnoreCase))
            {
                _errors.Add($"Function/procedure '{fnName}' is blocked by security policy.");
            }

            if (!string.IsNullOrWhiteSpace(node.Alias?.Value))
            {
                _validQualifiers.Add(node.Alias.Value);
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(InlineDerivedTable node)
        {
            if (!string.IsNullOrWhiteSpace(node.Alias?.Value))
            {
                _validQualifiers.Add(node.Alias.Value);
            }

            base.ExplicitVisit(node);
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
                _validQualifiers.Add(string.IsNullOrWhiteSpace(node.Alias?.Value) ? rawTable : node.Alias.Value);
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

            if (!string.IsNullOrWhiteSpace(node.Alias?.Value))
            {
                // Matches SQL Server binding: once aliased, only the alias is valid in scope.
                _aliasMap[node.Alias.Value] = resolved;
                _validQualifiers.Add(node.Alias.Value);
            }
            else
            {
                _aliasMap[rawTable] = resolved;
                _aliasMap[fullName] = resolved;
                _validQualifiers.Add(rawTable);
                _validQualifiers.Add(fullName);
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
                    else
                    {
                        ValidateColumnExists(tbl, colName);
                    }
                }
                else if (!_validQualifiers.Contains(qualifier))
                {
                    var valid = _validQualifiers.OrderBy(q => q, StringComparer.OrdinalIgnoreCase).ToList();
                    var hint = valid.Count > 0 ? $" Valid aliases/tables in scope: {string.Join(", ", valid)}." : string.Empty;
                    _errors.Add($"Unbound table alias or name '{qualifier}' in '{qualifier}.{colName}'.{hint}");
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
                else
                {
                    ValidateColumnExists(new ResolvedTable(schema, table), colName);
                }
            }
            else if (identifiers.Count >= 4)
            {
                _errors.Add("4-part column references (linked servers) are blocked.");
            }
        }

        private Dictionary<string, ResolvedTable> SnapshotAliases()
            => new(_aliasMap, StringComparer.OrdinalIgnoreCase);

        private void RestoreScope(
            Dictionary<string, ResolvedTable> savedAliases,
            HashSet<string> savedQualifiers,
            int savedTableCount)
        {
            _aliasMap.Clear();
            foreach (var kv in savedAliases)
            {
                _aliasMap[kv.Key] = kv.Value;
            }

            _validQualifiers.Clear();
            foreach (var q in savedQualifiers)
            {
                _validQualifiers.Add(q);
            }

            if (_queryTables.Count > savedTableCount)
            {
                _queryTables.RemoveRange(savedTableCount, _queryTables.Count - savedTableCount);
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
        {
            if (_governance.Mode == AgentMode.ReadOnly)
            {
                _errors.Add("INSERT statements are blocked in read-only mode.");
                return;
            }

            var spec = node.InsertSpecification;
            if (spec is null)
            {
                return;
            }

            if (spec.OutputIntoClause is not null)
            {
                _errors.Add("OUTPUT ... INTO is blocked by security policy.");
            }

            if (node.WithCtesAndXmlNamespaces is not null)
            {
                VisitCtes(node.WithCtesAndXmlNamespaces);
            }

            if (spec.Target is NamedTableReference namedTarget)
            {
                VisitAndCheckWriteTarget(namedTarget, hasFromClause: false);
                if (DmlTargetSchema is not null && DmlTargetName is not null)
                {
                    var targetResolved = new ResolvedTable(DmlTargetSchema, DmlTargetName);
                    foreach (var col in spec.Columns)
                    {
                        var colName = col.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value;
                        if (string.IsNullOrWhiteSpace(colName)) continue;
                        if (_governance.IsColumnBlocked(targetResolved.Schema, targetResolved.Table, colName))
                        {
                            _errors.Add($"Writing to sensitive/blocked column '{targetResolved.Schema}.{targetResolved.Table}.{colName}' is denied.");
                        }
                        else
                        {
                            ValidateColumnExists(targetResolved, colName);
                        }
                    }
                }
            }
            else
            {
                spec.Target?.Accept(this);
            }

            spec.OutputClause?.Accept(this);
            spec.InsertSource?.Accept(this);
        }

        public override void ExplicitVisit(UpdateStatement node)
        {
            if (_governance.Mode == AgentMode.ReadOnly)
            {
                _errors.Add("UPDATE statements are blocked in read-only mode.");
                return;
            }

            var spec = node.UpdateSpecification;
            if (spec is null)
            {
                return;
            }

            if (spec.OutputIntoClause is not null)
            {
                _errors.Add("OUTPUT ... INTO is blocked by security policy.");
            }

            if (_governance.Dml.RequireWhereClause && spec.WhereClause is null)
            {
                _errors.Add("UPDATE without a WHERE clause is blocked by DML governance policy.");
            }

            if (node.WithCtesAndXmlNamespaces is not null)
            {
                VisitCtes(node.WithCtesAndXmlNamespaces);
            }

            if (spec.FromClause is not null)
            {
                spec.FromClause.Accept(this);
            }

            if (spec.Target is NamedTableReference namedTarget)
            {
                VisitAndCheckWriteTarget(namedTarget, hasFromClause: spec.FromClause is not null);
            }
            else
            {
                spec.Target?.Accept(this);
            }

            foreach (var clause in spec.SetClauses)
            {
                if (clause is AssignmentSetClause assign)
                {
                    assign.Column?.Accept(this);
                    assign.NewValue?.Accept(this);
                }
                else
                {
                    clause.Accept(this);
                }
            }

            spec.WhereClause?.Accept(this);
            spec.OutputClause?.Accept(this);
        }

        public override void ExplicitVisit(DeleteStatement node)
        {
            if (_governance.Mode == AgentMode.ReadOnly)
            {
                _errors.Add("DELETE statements are blocked in read-only mode.");
                return;
            }

            var spec = node.DeleteSpecification;
            if (spec is null)
            {
                return;
            }

            if (spec.OutputIntoClause is not null)
            {
                _errors.Add("OUTPUT ... INTO is blocked by security policy.");
            }

            if (_governance.Dml.RequireWhereClause && spec.WhereClause is null)
            {
                _errors.Add("DELETE without a WHERE clause is blocked by DML governance policy.");
            }

            if (node.WithCtesAndXmlNamespaces is not null)
            {
                VisitCtes(node.WithCtesAndXmlNamespaces);
            }

            if (spec.FromClause is not null)
            {
                spec.FromClause.Accept(this);
            }

            if (spec.Target is NamedTableReference namedTarget)
            {
                VisitAndCheckWriteTarget(namedTarget, hasFromClause: spec.FromClause is not null);
            }
            else
            {
                spec.Target?.Accept(this);
            }

            spec.WhereClause?.Accept(this);
            spec.OutputClause?.Accept(this);
        }

        public override void ExplicitVisit(MergeStatement node)
            => _errors.Add("MERGE statements are blocked by security policy.");

        public override void ExplicitVisit(TruncateTableStatement node)
            => _errors.Add("TRUNCATE TABLE statements are blocked by security policy.");

        private void VisitCtes(WithCtesAndXmlNamespaces withClause)
        {
            foreach (var cte in withClause.CommonTableExpressions)
            {
                if (!string.IsNullOrWhiteSpace(cte.ExpressionName?.Value))
                {
                    _cteNames.Add(cte.ExpressionName.Value);
                }
            }

            foreach (var cte in withClause.CommonTableExpressions)
            {
                var savedAliases = SnapshotAliases();
                var savedQualifiers = new HashSet<string>(_validQualifiers, StringComparer.OrdinalIgnoreCase);
                var savedTableCount = _queryTables.Count;

                _aliasMap.Clear();
                _validQualifiers.Clear();
                _queryTables.Clear();

                cte.QueryExpression?.Accept(this);

                RestoreScope(savedAliases, savedQualifiers, savedTableCount);
            }
        }

        private void VisitAndCheckWriteTarget(NamedTableReference target, bool hasFromClause)
        {
            var obj = target.SchemaObject;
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

            var rawName = obj.BaseIdentifier?.Value ?? string.Empty;
            var rawSchema = obj.SchemaIdentifier?.Value;

            ResolvedTable? resolved = null;
            if (hasFromClause && rawSchema is null && _aliasMap.TryGetValue(rawName, out var aliasTarget))
            {
                resolved = aliasTarget;
                DmlTargetQualifier = rawName;
            }
            else
            {
                var schema = string.IsNullOrWhiteSpace(rawSchema) ? "dbo" : rawSchema;
                if (!_governance.IsSchemaAllowed(schema))
                {
                    _errors.Add($"Access to schema '{schema}' is blocked by governance policy.");
                    return;
                }

                if (_governance.IsTableBlocked(schema, rawName))
                {
                    _errors.Add($"Access to table '{schema}.{rawName}' is blocked by governance policy.");
                    return;
                }

                resolved = new ResolvedTable(schema, rawName);
                _referencedTables.Add($"{schema}.{rawName}");
                _queryTables.Add(resolved);

                if (!string.IsNullOrWhiteSpace(target.Alias?.Value))
                {
                    _aliasMap[target.Alias.Value] = resolved;
                    _validQualifiers.Add(target.Alias.Value);
                    DmlTargetQualifier = target.Alias.Value;
                }
                else
                {
                    _aliasMap[rawName] = resolved;
                    _aliasMap[$"{schema}.{rawName}"] = resolved;
                    _validQualifiers.Add(rawName);
                    _validQualifiers.Add($"{schema}.{rawName}");
                    DmlTargetQualifier = hasFromClause ? rawName : null;
                }
            }

            if (resolved is not null)
            {
                DmlTargetSchema = resolved.Schema;
                DmlTargetName = resolved.Table;

                if (!_governance.Dml.IsTableWriteAllowed(resolved.Schema, resolved.Table))
                {
                    _errors.Add($"Write access to table '{resolved.Schema}.{resolved.Table}' is blocked by DML governance policy.");
                }
            }
        }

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

        private void ValidateColumnExists(ResolvedTable tbl, string colName)
        {
            if (_schema is null)
            {
                return;
            }

            var tableSchema = _schema.FindTable(tbl.Schema, tbl.Table);
            if (tableSchema is null)
            {
                return;
            }

            var exists = tableSchema.Columns.Any(c => string.Equals(c.Name, colName, StringComparison.OrdinalIgnoreCase));
            if (exists)
            {
                return;
            }

            // Never leak blocked column names in validation hints
            var allowedCols = tableSchema.Columns
                .Where(c => !_governance.IsColumnBlocked(tableSchema.Schema, tableSchema.Name, c.Name))
                .Select(c => c.Name)
                .ToList();

            var fkHints = _schema.ForeignKeys
                .Where(fk =>
                    (string.Equals(fk.FromFullTable, tableSchema.FullName, StringComparison.OrdinalIgnoreCase)
                     || string.Equals(fk.ToFullTable, tableSchema.FullName, StringComparison.OrdinalIgnoreCase))
                    && !_governance.IsTableBlocked(fk.FromSchema, fk.FromTable)
                    && !_governance.IsTableBlocked(fk.ToSchema, fk.ToTable))
                .Select(fk => $"{fk.FromFullTable}.{fk.FromColumn} -> {fk.ToFullTable}.{fk.ToColumn}")
                .Take(5)
                .ToList();

            var hint = $"Column '{colName}' does not exist on table '{tableSchema.FullName}'. Valid columns: {string.Join(", ", allowedCols)}.";
            if (fkHints.Count > 0)
            {
                hint += $" Join paths: {string.Join("; ", fkHints)}.";
            }

            _errors.Add(hint);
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

    /// <summary>
    /// Computes exact 0-based output column indices that originate from any MaskedColumns entry.
    /// Tracks aliases, expressions (UPPER/LEFT/CASE/COALESCE), scalar subqueries, CTEs, derived tables,
    /// UNION branches, and SELECT * expansions (using schema metadata).
    /// </summary>
    private static class MaskedProjectionAnalyzer
    {
        public sealed record OutputCol(string Name, bool IsMasked);

        public sealed record Result(
            IReadOnlyList<int> MaskedIndices,
            IReadOnlyList<string> MaskedLabels,
            IReadOnlyList<string> Errors);

        public static Result Analyze(SelectStatement root, GovernanceOptions governance, DatabaseSchema? schema)
        {
            var errors = new List<string>();
            var cteOutputs = new Dictionary<string, List<OutputCol>>(StringComparer.OrdinalIgnoreCase);

            if (root.WithCtesAndXmlNamespaces is not null)
            {
                foreach (var cte in root.WithCtesAndXmlNamespaces.CommonTableExpressions)
                {
                    var name = cte.ExpressionName?.Value;
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        continue;
                    }

                    var cols = AnalyzeQueryExpression(cte.QueryExpression, [], cteOutputs, governance, schema, errors);
                    if (cte.Columns.Count > 0 && cte.Columns.Count == cols.Count)
                    {
                        cols = cols.Select((c, i) => new OutputCol(cte.Columns[i].Value, c.IsMasked)).ToList();
                    }

                    cteOutputs[name] = cols;
                }
            }

            var rootOutputs = AnalyzeQueryExpression(root.QueryExpression, [], cteOutputs, governance, schema, errors);

            var indices = new List<int>();
            var labels = new List<string>();
            for (var i = 0; i < rootOutputs.Count; i++)
            {
                if (rootOutputs[i].IsMasked)
                {
                    indices.Add(i);
                    labels.Add(string.IsNullOrWhiteSpace(rootOutputs[i].Name) ? $"Column{i + 1}" : rootOutputs[i].Name);
                }
            }

            return new Result(indices, labels, errors);
        }

        private sealed record SourceBinding(
            string Qualifier,
            string? Schema,
            string? Table,
            List<OutputCol>? VirtualColumns);

        private static List<OutputCol> AnalyzeQueryExpression(
            QueryExpression expr,
            List<SourceBinding> outerSources,
            Dictionary<string, List<OutputCol>> cteOutputs,
            GovernanceOptions governance,
            DatabaseSchema? schema,
            List<string> errors)
        {
            switch (expr)
            {
                case QueryParenthesisExpression paren:
                    return AnalyzeQueryExpression(paren.QueryExpression, outerSources, cteOutputs, governance, schema, errors);

                case BinaryQueryExpression binary:
                {
                    var left = AnalyzeQueryExpression(binary.FirstQueryExpression, outerSources, cteOutputs, governance, schema, errors);
                    var right = AnalyzeQueryExpression(binary.SecondQueryExpression, outerSources, cteOutputs, governance, schema, errors);
                    var count = Math.Max(left.Count, right.Count);
                    var merged = new List<OutputCol>(count);
                    for (var i = 0; i < count; i++)
                    {
                        var l = i < left.Count ? left[i] : new OutputCol($"Column{i + 1}", false);
                        var r = i < right.Count ? right[i] : new OutputCol($"Column{i + 1}", false);
                        merged.Add(new OutputCol(l.Name, l.IsMasked || r.IsMasked));
                    }

                    return merged;
                }

                case QuerySpecification qs:
                {
                    var localSources = new List<SourceBinding>();
                    if (qs.FromClause is not null)
                    {
                        foreach (var tr in qs.FromClause.TableReferences)
                        {
                            CollectSources(tr, outerSources, cteOutputs, governance, schema, errors, localSources);
                        }
                    }

                    var allSources = new List<SourceBinding>(localSources.Count + outerSources.Count);
                    allSources.AddRange(localSources);
                    allSources.AddRange(outerSources);

                    var outputs = new List<OutputCol>();
                    foreach (var elem in qs.SelectElements)
                    {
                        if (elem is SelectStarExpression star)
                        {
                            ExpandWildcard(star, localSources, allSources, governance, schema, errors, outputs);
                        }
                        else if (elem is SelectScalarExpression scalar)
                        {
                            var colName = GetScalarOutputName(scalar);
                            var isMasked = ExpressionTouchesMaskedColumn(scalar.Expression, allSources, cteOutputs, governance, schema, errors);
                            outputs.Add(new OutputCol(colName, isMasked));
                        }
                    }

                    return outputs;
                }

                default:
                    return [];
            }
        }

        private static void CollectSources(
            TableReference tr,
            List<SourceBinding> outerSources,
            Dictionary<string, List<OutputCol>> cteOutputs,
            GovernanceOptions governance,
            DatabaseSchema? schema,
            List<string> errors,
            List<SourceBinding> target)
        {
            switch (tr)
            {
                case JoinTableReference join:
                    CollectSources(join.FirstTableReference, outerSources, cteOutputs, governance, schema, errors, target);
                    CollectSources(join.SecondTableReference, outerSources, cteOutputs, governance, schema, errors, target);
                    break;

                case JoinParenthesisTableReference paren:
                    CollectSources(paren.Join, outerSources, cteOutputs, governance, schema, errors, target);
                    break;

                case NamedTableReference named:
                {
                    var rawTable = named.SchemaObject.BaseIdentifier?.Value ?? string.Empty;
                    var rawSchema = named.SchemaObject.SchemaIdentifier?.Value;
                    var qualifier = string.IsNullOrWhiteSpace(named.Alias?.Value) ? rawTable : named.Alias.Value;

                    if (rawSchema is null && cteOutputs.TryGetValue(rawTable, out var cteCols))
                    {
                        target.Add(new SourceBinding(qualifier, null, null, cteCols));
                    }
                    else
                    {
                        var effSchema = string.IsNullOrWhiteSpace(rawSchema) ? "dbo" : rawSchema;
                        target.Add(new SourceBinding(qualifier, effSchema, rawTable, null));
                    }

                    break;
                }

                case QueryDerivedTable derived:
                {
                    var alias = derived.Alias?.Value ?? string.Empty;
                    var cols = AnalyzeQueryExpression(derived.QueryExpression, outerSources, cteOutputs, governance, schema, errors);
                    if (derived.Columns.Count > 0 && derived.Columns.Count == cols.Count)
                    {
                        cols = cols.Select((c, i) => new OutputCol(derived.Columns[i].Value, c.IsMasked)).ToList();
                    }

                    target.Add(new SourceBinding(alias, null, null, cols));
                    break;
                }
            }
        }

        private static void ExpandWildcard(
            SelectStarExpression star,
            List<SourceBinding> localSources,
            List<SourceBinding> allSources,
            GovernanceOptions governance,
            DatabaseSchema? schema,
            List<string> errors,
            List<OutputCol> outputs)
        {
            IEnumerable<SourceBinding> sourcesToExpand;
            if (star.Qualifier is null)
            {
                sourcesToExpand = localSources;
            }
            else
            {
                var q = star.Qualifier.Identifiers[^1].Value;
                var match = allSources.FirstOrDefault(s => string.Equals(s.Qualifier, q, StringComparison.OrdinalIgnoreCase));
                sourcesToExpand = match is not null ? [match] : [];
            }

            foreach (var src in sourcesToExpand)
            {
                if (src.VirtualColumns is not null)
                {
                    outputs.AddRange(src.VirtualColumns);
                    continue;
                }

                var tblSchema = src.Schema ?? "dbo";
                var tblName = src.Table ?? string.Empty;
                var tableMeta = schema?.FindTable(tblSchema, tblName);

                if (tableMeta is null)
                {
                    if (TableHasMaskedColumns(governance, tblSchema, tblName))
                    {
                        errors.Add($"SELECT * is blocked on table '{tblSchema}.{tblName}' because it has MaskedColumns and schema metadata is unavailable to map output positions. Specify explicit column names.");
                    }
                    continue;
                }

                foreach (var col in tableMeta.Columns)
                {
                    outputs.Add(new OutputCol(col.Name, governance.IsColumnMasked(tblSchema, tblName, col.Name)));
                }
            }
        }

        private static bool ExpressionTouchesMaskedColumn(
            ScalarExpression? expr,
            List<SourceBinding> sources,
            Dictionary<string, List<OutputCol>> cteOutputs,
            GovernanceOptions governance,
            DatabaseSchema? schema,
            List<string> errors)
        {
            if (expr is null)
            {
                return false;
            }

            var detector = new ExpressionMaskVisitor(sources, cteOutputs, governance, schema, errors);
            expr.Accept(detector);
            return detector.FoundMasked;
        }

        private sealed class ExpressionMaskVisitor : TSqlFragmentVisitor
        {
            private readonly List<SourceBinding> _sources;
            private readonly Dictionary<string, List<OutputCol>> _cteOutputs;
            private readonly GovernanceOptions _governance;
            private readonly DatabaseSchema? _schema;
            private readonly List<string> _errors;

            public bool FoundMasked { get; private set; }

            public ExpressionMaskVisitor(
                List<SourceBinding> sources,
                Dictionary<string, List<OutputCol>> cteOutputs,
                GovernanceOptions governance,
                DatabaseSchema? schema,
                List<string> errors)
            {
                _sources = sources;
                _cteOutputs = cteOutputs;
                _governance = governance;
                _schema = schema;
                _errors = errors;
            }

            public override void ExplicitVisit(ColumnReferenceExpression node)
            {
                if (FoundMasked || node.ColumnType == ColumnType.Wildcard)
                {
                    return;
                }

                var ids = node.MultiPartIdentifier?.Identifiers;
                if (ids is null || ids.Count == 0)
                {
                    return;
                }

                var colName = ids[^1].Value;

                if (ids.Count == 1)
                {
                    foreach (var src in _sources)
                    {
                        if (IsMaskedInSource(src, colName, _governance))
                        {
                            FoundMasked = true;
                            return;
                        }
                    }
                }
                else if (ids.Count == 2)
                {
                    var qual = ids[0].Value;
                    var src = _sources.FirstOrDefault(s => string.Equals(s.Qualifier, qual, StringComparison.OrdinalIgnoreCase));
                    if (src is not null && IsMaskedInSource(src, colName, _governance))
                    {
                        FoundMasked = true;
                    }
                }
                else if (ids.Count == 3)
                {
                    if (_governance.IsColumnMasked(ids[0].Value, ids[1].Value, colName))
                    {
                        FoundMasked = true;
                    }
                }
            }

            public override void ExplicitVisit(ScalarSubquery node)
            {
                if (FoundMasked)
                {
                    return;
                }

                var cols = AnalyzeQueryExpression(node.QueryExpression, _sources, _cteOutputs, _governance, _schema, _errors);
                if (cols.Any(c => c.IsMasked))
                {
                    FoundMasked = true;
                }
            }

            private static bool IsMaskedInSource(SourceBinding src, string colName, GovernanceOptions governance)
            {
                if (src.VirtualColumns is not null)
                {
                    return src.VirtualColumns.Any(c => c.IsMasked && string.Equals(c.Name, colName, StringComparison.OrdinalIgnoreCase));
                }

                return src.Schema is not null && src.Table is not null
                    && governance.IsColumnMasked(src.Schema, src.Table, colName);
            }
        }

        private static bool TableHasMaskedColumns(GovernanceOptions governance, string schema, string table)
        {
            var fullPrefix = $"{GovernanceOptions.Normalize(schema)}.{GovernanceOptions.Normalize(table)}.";
            var isDbo = string.Equals(GovernanceOptions.Normalize(schema), "dbo", StringComparison.OrdinalIgnoreCase);
            var barePrefix = $"{GovernanceOptions.Normalize(table)}.";

            return governance.MaskedColumns.Any(rule =>
            {
                var nr = GovernanceOptions.Normalize(rule);
                return nr.StartsWith(fullPrefix, StringComparison.OrdinalIgnoreCase)
                    || (isDbo && nr.StartsWith(barePrefix, StringComparison.OrdinalIgnoreCase) && nr.Count(c => c == '.') == 1);
            });
        }

        private static string GetScalarOutputName(SelectScalarExpression scalar)
        {
            if (!string.IsNullOrWhiteSpace(scalar.ColumnName?.Value))
            {
                return scalar.ColumnName.Value;
            }

            if (scalar.Expression is ColumnReferenceExpression colRef
                && colRef.MultiPartIdentifier?.Identifiers is { Count: > 0 } ids)
            {
                return ids[^1].Value;
            }

            return string.Empty;
        }
    }
}
