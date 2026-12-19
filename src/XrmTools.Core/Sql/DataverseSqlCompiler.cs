#nullable enable
namespace XrmTools.Sql;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Xml;

internal sealed record SqlFetchXmlPlan(string Table, string FetchXml, int? Limit);
internal readonly record struct SqlCodeListValue(int Condition, int Index);
internal sealed record SqlCodeParameter(string Name, string Type, int[] Conditions, SqlCodeListValue[]? ListValues = null);
internal sealed record SqlCodeGenerationPlan(SqlFetchXmlPlan Translation, SqlCodeParameter[] Parameters, SqlHavingPlan? Having = null);
internal sealed record SqlHavingPlan(string? Alias, string Operator, decimal? Value, string? Parameter = null,
    bool FloatingPoint = false, SqlHavingPlan[]? Terms = null)
{
    internal bool Matches<T>(T row, Func<T, string, object?> read)
    {
        if (Terms is not { } terms) return MatchesValue(read(row, Alias!));

        bool isOr = Operator == "or";
        foreach (var term in terms)
            if (term.Matches(row, read) == isOr) return isOr;
        return !isOr;
    }

    private bool MatchesValue(object? value)
    {
        if (Operator == "null") return value is null;
        if (Operator == "not-null") return value is not null;
        if (value is null) return false;
        var threshold = Value ?? throw new InvalidOperationException("The HAVING parameter has no value.");
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        int comparison = FloatingPoint
            ? Convert.ToDouble(value, culture).CompareTo((double)threshold)
            : Convert.ToDecimal(value, culture).CompareTo(threshold);
        return Operator switch
        {
            "eq" => comparison == 0,
            "ne" => comparison != 0,
            "lt" => comparison < 0,
            "le" => comparison <= 0,
            "gt" => comparison > 0,
            "ge" => comparison >= 0,
            _ => throw new InvalidOperationException("Unknown HAVING comparison.")
        };
    }
}
internal readonly record struct SqlName(string Text, int Offset);
internal readonly record struct SqlColumn(SqlName Name, SqlName? Qualifier);
internal enum SqlAggregateKind { None, CountRows, CountColumn, CountDistinct, Sum, Avg, Min, Max }
internal readonly record struct SqlProjection(SqlColumn Column, SqlName? Alias, SqlAggregateKind Aggregate = SqlAggregateKind.None)
{
    internal SqlName OutputName => Alias ?? Column.Name;
}
internal readonly record struct SqlOperand(string? Text, bool IsString, int Offset, string? Parameter = null);
internal enum SqlRelativeDate { None, Today, Yesterday, LastXDays, NextXDays }
internal readonly record struct SqlHaving(SqlName Alias, string Operator, SqlOperand Operand = default, SqlHaving[]? Terms = null)
{
    internal IEnumerable<SqlOperand> ParameterOperands()
    {
        if (Terms is { } terms)
        {
            foreach (var term in terms)
                foreach (var operand in term.ParameterOperands()) yield return operand;
        }
        else if (Operand.Parameter is not null) yield return Operand;
    }
}
internal readonly record struct SqlPredicate(SqlColumn Column, string Operator, SqlOperand Operand = default, SqlOperand[]? List = null,
    bool IsRangeBound = false, SqlColumn? ColumnOperand = null, SqlRelativeDate RelativeDate = SqlRelativeDate.None)
{
    internal int OperandCount => List?.Length ?? (Operand.Text is null && Operand.Parameter is null ? 0 : 1);
    internal SqlOperand GetOperand(int index) => List is null ? Operand : List[index];
}
internal sealed record SqlExists(SqlSource Source, SqlColumn InnerLookup, SqlColumn OuterKey, bool Negated,
    IReadOnlyList<SqlPredicate> Predicates, SqlFilterGroup? Filter);
internal readonly record struct SqlFilterTerm(int PredicateIndex, SqlFilterGroup? Group = null, int? ExistsIndex = null);
internal sealed record SqlFilterGroup(bool IsOr, IReadOnlyList<SqlFilterTerm> Terms);
internal readonly record struct SqlSort(SqlColumn Column, bool Descending);
internal readonly record struct SqlSource(SqlName Table, SqlName? Alias)
{
    internal SqlName Qualifier => Alias ?? Table;
}
internal readonly record struct SqlJoin(SqlSource Source, SqlName ParentColumn, SqlName LinkedColumn, int ParentIndex, bool IsLeft = false);
internal sealed record SqlSelect(SqlName Table, SqlName? Alias, int? Limit, IReadOnlyList<SqlProjection> Columns,
    IReadOnlyList<SqlPredicate> Predicates, IReadOnlyList<SqlSort> Sort, SqlJoin[] Joins, IReadOnlyList<SqlColumn>? GroupBy = null,
    SqlFilterGroup? Filter = null, SqlHaving? Having = null, SqlExists[]? Exists = null, bool Distinct = false)
{
    internal IReadOnlyList<SqlExists> Existences => Exists ?? [];
    internal bool IsLinked(SqlColumn column) => column.Qualifier is { } qualifier && qualifier.Text != (Alias ?? Table).Text;
    internal SqlSource SourceAt(int index) => index == 0 ? new(Table, Alias) : Joins[index - 1].Source;
    internal int SourceIndex(SqlName? qualifier)
    {
        if (qualifier is null || qualifier.Value.Text == (Alias ?? Table).Text) return 0;
        for (int i = 0; i < Joins.Length; i++)
            if (Joins[i].Source.Qualifier.Text == qualifier.Value.Text) return i + 1;
        return -1;
    }

    internal bool IsAggregate => GroupBy is not null || Columns.Any(column => column.Aggregate != SqlAggregateKind.None);

    internal IEnumerable<SqlOperand> ParameterOperands()
    {
        foreach (var predicate in Predicates)
            for (int i = 0; i < predicate.OperandCount; i++)
                if (predicate.GetOperand(i) is { Parameter: not null } operand) yield return operand;
        foreach (var exists in Existences)
            foreach (var predicate in exists.Predicates)
                for (int i = 0; i < predicate.OperandCount; i++)
                    if (predicate.GetOperand(i) is { Parameter: not null } operand) yield return operand;
        if (Having is { } having)
            foreach (var operand in having.ParameterOperands()) yield return operand;
    }
}
internal readonly record struct SqlFrom(SqlName Table, SqlName? Alias, SqlSource[] Joined)
{
    internal string? FindTable(ReadOnlySpan<char> qualifier)
    {
        if (qualifier.Equals((Alias ?? Table).Text.AsSpan(), StringComparison.OrdinalIgnoreCase)) return Table.Text;
        foreach (var source in Joined)
            if (qualifier.Equals(source.Qualifier.Text.AsSpan(), StringComparison.OrdinalIgnoreCase)) return source.Table.Text;
        return null;
    }
}
internal readonly record struct SqlAnalysis(SqlSelect? Query, DataverseSqlException? Error, SqlFrom? From = null);
internal enum SqlColor { Keyword, Identifier, Comment, String, Number, Operator }
internal readonly record struct SqlColorSpan(int Offset, int Length, SqlColor Color);

internal sealed class DataverseSqlException(string message, int offset) : Exception(message)
{
    internal int Offset { get; } = offset;
}

/// <summary>Compiles a read-only SQL subset into one FetchXML query.</summary>
internal static class DataverseSqlCompiler
{
    internal const int MaxJoins = 15;
    private static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "select", "top", "distinct", "from", "where", "order", "by", "asc", "desc", "and", "or",
        "not", "is", "null", "as", "join", "inner", "left", "right", "full", "outer", "cross", "on", "union", "group", "having", "in", "like", "between",
        "exists", "today", "yesterday", "last_x_days", "next_x_days",
        "insert", "update", "delete", "merge", "into", "exec", "execute", "offset", "fetch", "go"
    };

    internal static SqlFetchXmlPlan Compile(string sql)
    {
        var query = Parse(sql);
        ValidateQualifiers(query);
        if (query.Joins.Length != 0)
            throw new DataverseSqlException("Join translation requires Dataverse relationship metadata.", query.Joins[0].Source.Table.Offset);
        if (query.Existences.Count != 0)
            throw new DataverseSqlException("EXISTS translation requires Dataverse relationship metadata.", query.Existences[0].Source.Table.Offset);
        if (query.IsAggregate)
            throw new DataverseSqlException("Aggregate translation requires Dataverse column metadata.", query.Table.Offset);
        if (query.Distinct)
            throw new DataverseSqlException("DISTINCT translation requires Dataverse column metadata.", query.Table.Offset);
        return Emit(query, sql.Length);
    }

    internal static SqlSelect Parse(string sql) => new Parser(sql).Parse();
    internal static IReadOnlyList<SqlColorSpan> Classify(string sql) => new Parser(sql, start: false).Classify();

    internal static SqlAnalysis Analyze(string sql)
    {
        try
        {
            var query = Parse(sql);
            ValidateQualifiers(query);
            return new(query, null, new(query.Table, query.Alias, Array.ConvertAll(query.Joins, join => join.Source)));
        }
        catch (DataverseSqlException error)
        {
            try
            {
                var recovery = new Parser(sql);
                var from = recovery.FindFrom();
                return recovery.IsIncompleteColumnOperand(error.Offset) || recovery.IsIncompleteRelativeDate(error.Offset)
                    ? new(null, null, from) : new(null, error, from);
            }
            catch (DataverseSqlException) { return new(null, error); }
        }
    }

    internal static void ValidateQualifiers(SqlSelect query)
    {
        foreach (var projection in query.Columns)
            if (projection.Aggregate != SqlAggregateKind.CountRows) Validate(projection.Column);
        if (query.GroupBy is { } groupBy)
            foreach (var group in groupBy) Validate(group);
        foreach (var predicate in query.Predicates)
        {
            Validate(predicate.Column);
            if (predicate.ColumnOperand is { Qualifier: { } qualifier } operand)
                Validate(new(operand.Name, qualifier));
        }
        foreach (var sort in query.Sort) Validate(sort.Column);
        foreach (var exists in query.Existences)
        {
            var innerQualifier = exists.Source.Qualifier.Text;
            if (exists.InnerLookup.Qualifier?.Text != innerQualifier)
                throw new DataverseSqlException("EXISTS correlation must use the inner table alias.", exists.InnerLookup.Name.Offset);
            if (exists.OuterKey.Qualifier?.Text != (query.Alias ?? query.Table).Text)
                throw new DataverseSqlException("EXISTS correlation must reference the outer FROM table.", exists.OuterKey.Name.Offset);
            if (query.SourceIndex(exists.OuterKey.Qualifier) < 0)
                throw new DataverseSqlException($"Unknown outer table qualifier '{exists.OuterKey.Qualifier?.Text}'.", exists.OuterKey.Name.Offset);
            if (query.SourceIndex(exists.Source.Qualifier) >= 0)
                throw new DataverseSqlException("EXISTS inner aliases must be distinct from outer table names and aliases.",
                    exists.Source.Qualifier.Offset);
            foreach (var predicate in exists.Predicates)
            {
                if (predicate.ColumnOperand is not null)
                    throw new DataverseSqlException("EXISTS child filters must compare columns to literal values.", predicate.ColumnOperand.Value.Name.Offset);
                if (predicate.Column.Qualifier?.Text != innerQualifier)
                    throw new DataverseSqlException("EXISTS child filters must reference only the inner table alias.", predicate.Column.Name.Offset);
            }
        }

        void Validate(SqlColumn column)
        {
            if (query.Joins.Length != 0 && column.Qualifier is null)
                throw new DataverseSqlException("Qualify column names with the table or alias when using JOIN.", column.Name.Offset);
            if (column.Qualifier is { } qualifier && query.SourceIndex(qualifier) < 0)
                throw new DataverseSqlException($"Unknown table qualifier '{qualifier.Text}'.", qualifier.Offset);
        }
    }

    internal static SqlFetchXmlPlan Emit(SqlSelect query, int sourceLength, string? primaryKey = null,
        bool parameterPlaceholders = false, bool aliasLinkedColumns = true)
    {
        var aggregate = query.IsAggregate;
        var fetch = new StringBuilder(Math.Min(sourceLength, 1024));
        fetch.Append("<fetch");
        if (aggregate) fetch.Append(" aggregate=\"true\"");
        if (query.Distinct) fetch.Append(" distinct=\"true\"");
        if (query.Limit is int limit) fetch.Append(" top=\"").Append(limit).Append('"');
        if (query.Sort.Count != 0) fetch.Append(" useraworderby=\"true\"");
        fetch.Append("><entity name=\"").Append(query.Table.Text).Append("\">");
        var hasRootProjection = false;
        foreach (var projection in query.Columns)
        {
            if (query.IsLinked(projection.Column)) continue;
            WriteProjection(projection, linked: false);
            hasRootProjection = true;
        }
        // An empty root projection would retrieve all root columns. When paging from the many side,
        // request only its key and let the SQL result projection omit it.
        if (!hasRootProjection && primaryKey is not null)
            fetch.Append("<attribute name=\"").Append(primaryKey).Append("\" />");

        WriteJoins(0);

        if (query.Filter is { } filter) WriteFilter(filter);
        foreach (var sort in query.Sort)
        {
            fetch.Append(aggregate ? "<order alias=\"" : "<order attribute=\"").Append(sort.Column.Name.Text).Append("\" descending=\"")
                .Append(sort.Descending ? "true" : "false").Append('"');
            WriteEntityName(sort.Column);
            fetch.Append(" />");
        }

        return new(query.Table.Text, fetch.Append("</entity></fetch>").ToString(), query.Limit);

        void WriteJoins(int parentIndex)
        {
            for (int index = parentIndex; index < query.Joins.Length; index++)
            {
                var join = query.Joins[index];
                if (join.ParentIndex != parentIndex) continue;
                var qualifier = join.Source.Qualifier.Text;
                fetch.Append("<link-entity name=\"").Append(join.Source.Table.Text).Append("\" from=\"").Append(join.LinkedColumn.Text)
                    .Append("\" to=\"").Append(join.ParentColumn.Text).Append("\" link-type=\"")
                    .Append(join.IsLeft ? "outer" : "inner").Append("\" alias=\"")
                    .Append(qualifier).Append("\">");
                foreach (var projection in query.Columns)
                    if (projection.Column.Qualifier?.Text == qualifier) WriteProjection(projection, linked: true);
                WriteJoins(index + 1);
                fetch.Append("</link-entity>");
            }
        }

        void WriteFilter(SqlFilterGroup group, IReadOnlyList<SqlPredicate>? predicates = null, bool root = true)
        {
            predicates ??= query.Predicates;
            fetch.Append(group.IsOr ? "<filter type=\"or\">" : "<filter type=\"and\">");
            foreach (var term in group.Terms)
            {
                if (term.Group is { } child) WriteFilter(child, predicates, root);
                else if (term.ExistsIndex is { } existsIndex && root) WriteExists(query.Existences[existsIndex]);
                else WriteCondition(predicates[term.PredicateIndex], root);
            }
            fetch.Append("</filter>");
        }

        void WriteExists(SqlExists exists)
        {
            fetch.Append("<link-entity name=\"").Append(exists.Source.Table.Text).Append("\" from=\"")
                .Append(exists.InnerLookup.Name.Text).Append("\" to=\"").Append(exists.OuterKey.Name.Text)
                .Append("\" link-type=\"").Append(exists.Negated ? "not any" : "any").Append("\">");
            if (exists.Filter is { } filter) WriteFilter(filter, exists.Predicates, root: false);
            fetch.Append("</link-entity>");
        }

        void WriteCondition(SqlPredicate predicate, bool includeEntityName)
        {
            fetch.Append("<condition attribute=\"").Append(predicate.Column.Name.Text)
                .Append("\" operator=\"").Append(predicate.Operator).Append('"');
            if (predicate.List is { } values)
            {
                if (includeEntityName) WriteEntityName(predicate.Column);
                fetch.Append('>');
                foreach (var operand in values)
                {
                    fetch.Append("<value>");
                    WriteAttributeValue(fetch, ReadValue(operand));
                    fetch.Append("</value>");
                }
                fetch.Append("</condition>");
                return;
            }
            if (predicate.ColumnOperand is { } other)
                fetch.Append(" valueof=\"").Append(other.Name.Text).Append('"');
            else if (predicate.OperandCount != 0)
            {
                fetch.Append(" value=\"");
                WriteAttributeValue(fetch, ReadValue(predicate.Operand));
                fetch.Append('"');
            }
            if (includeEntityName) WriteEntityName(predicate.Column);
            fetch.Append(" />");
        }

        string ReadValue(SqlOperand operand)
        {
            if (operand.Parameter is { } parameter && !parameterPlaceholders)
                throw new DataverseSqlException($"Supply a value for @{parameter} before translating this query.", operand.Offset);
            return operand.Text ?? "";
        }

        void WriteProjection(SqlProjection projection, bool linked)
        {
            var source = projection.Aggregate == SqlAggregateKind.CountRows ? primaryKey ?? throw new DataverseSqlException(
                "COUNT(*) requires Dataverse primary key metadata.", projection.Column.Name.Offset) : projection.Column.Name.Text;
            fetch.Append("<attribute name=\"").Append(source).Append('"');
            if (aggregate || (linked && aliasLinkedColumns) ||
                projection.Alias is { } alias && alias.Text != source)
                fetch.Append(" alias=\"").Append(projection.OutputName.Text).Append('"');
            if (aggregate)
                fetch.Append(projection.Aggregate switch
                {
                    SqlAggregateKind.CountRows => " aggregate=\"count\"",
                    SqlAggregateKind.CountColumn => " aggregate=\"countcolumn\"",
                    SqlAggregateKind.CountDistinct => " aggregate=\"countcolumn\" distinct=\"true\"",
                    SqlAggregateKind.Sum => " aggregate=\"sum\"",
                    SqlAggregateKind.Avg => " aggregate=\"avg\"",
                    SqlAggregateKind.Min => " aggregate=\"min\"",
                    SqlAggregateKind.Max => " aggregate=\"max\"",
                    _ => " groupby=\"true\""
                });
            fetch.Append(" />");
        }

        void WriteEntityName(SqlColumn column)
        {
            if (query.IsLinked(column))
                fetch.Append(" entityname=\"").Append(column.Qualifier!.Value.Text).Append('"');
        }
    }

    internal static int? FindTableCompletionStart(string beforeCaret)
        => FindTableCompletion(beforeCaret)?.Start;

    internal static (int Start, int? JoinOffset)? FindTableCompletion(string beforeCaret)
    {
        try { return new Parser(beforeCaret).FindTableCompletion(); }
        catch (DataverseSqlException) { return null; }
    }

    internal static (string Table, int Start, SqlAggregateKind Aggregate)? FindColumnCompletion(string source, int caret)
    {
        try { return new Parser(source).FindColumnCompletion(caret) ?? new Parser(source).FindUnqualifiedColumnCompletion(caret); }
        catch (DataverseSqlException) { return null; }
    }

    internal static int? FindRelativePredicateCompletionStart(string source, int caret)
    {
        try { return new Parser(source).FindRelativePredicateCompletionStart(caret); }
        catch (DataverseSqlException) { return null; }
    }

    internal static bool IsRelativeDateColumnCompletion(string source, int caret)
    {
        try { return new Parser(source).IsRelativeDateColumnCompletion(caret); }
        catch (DataverseSqlException) { return false; }
    }

    internal static (string[] Aliases, int Start)? FindHavingAliasCompletion(string source, int caret)
    {
        int start = caret;
        while (start > 0 && IsIdentifierPart(source[start - 1])) start--;
        int keywordEnd = start;
        while (keywordEnd > 0 && char.IsWhiteSpace(source[keywordEnd - 1])) keywordEnd--;
        if (keywordEnd == 0) return null;
        int keywordStart = keywordEnd - 1;
        if (source[keywordStart] != '(')
        {
            if (keywordEnd == start) return null;
            while (keywordStart > 0 && IsIdentifierPart(source[keywordStart - 1])) keywordStart--;
            var keyword = source.AsSpan(keywordStart, keywordEnd - keywordStart);
            if (!keyword.Equals("HAVING".AsSpan(), StringComparison.OrdinalIgnoreCase) &&
                !keyword.Equals("AND".AsSpan(), StringComparison.OrdinalIgnoreCase) &&
                !keyword.Equals("OR".AsSpan(), StringComparison.OrdinalIgnoreCase)) return null;
        }
        if (source.LastIndexOf("HAVING", keywordEnd - 1, StringComparison.OrdinalIgnoreCase) < 0) return null;

        try { return new Parser(source).ReadHavingAliases(keywordStart) is { } aliases ? (aliases, start) : null; }
        catch (DataverseSqlException) { return null; }
    }

    internal static (string Table, string Column, int Start, int End)? FindChoiceCompletion(string source, int caret)
    {
        try { return new Parser(source).FindChoiceCompletion(caret); }
        catch (DataverseSqlException) { return null; }
    }

    private sealed class Parser
    {
        private readonly string sql;
        private int cursor;
        private Token current;

        internal Parser(string sql, bool start = true)
        {
            this.sql = sql;
            if (start) Advance();
        }

        internal IReadOnlyList<SqlColorSpan> Classify()
        {
            var spans = new List<SqlColorSpan>();
            try
            {
                do
                {
                    Advance(spans);
                    if (current.Kind == Kind.End) break;
                    if (Is("("))
                    {
                        int previous = spans.Count - 1;
                        while (previous >= 0 && spans[previous].Color == SqlColor.Comment) previous--;
                        if (previous >= 0 && spans[previous] is { Color: SqlColor.Identifier } candidate &&
                            ReadAggregateFunction(sql.AsSpan(candidate.Offset, candidate.Length)) != SqlAggregateKind.None)
                            spans[previous] = candidate with { Color = SqlColor.Keyword };
                    }
                    var color = current.Kind switch
                    {
                        Kind.Word when IsKeyword(CurrentText) => SqlColor.Keyword,
                        Kind.Number => SqlColor.Number,
                        Kind.String => SqlColor.String,
                        Kind.Symbol => SqlColor.Operator,
                        _ => SqlColor.Identifier
                    };
                    spans.Add(new(current.Offset, current.Length, color));
                } while (true);
            }
            catch (DataverseSqlException error)
            {
                var first = sql[error.Offset];
                var color = first == '/' ? SqlColor.Comment : first is '[' or '"' ? SqlColor.Identifier : SqlColor.String;
                spans.Add(new(error.Offset, sql.Length - error.Offset, color));
            }
            return spans;
        }

        internal (string Table, int Start, SqlAggregateKind Aggregate)? FindColumnCompletion(int caret)
        {
            int start = caret;
            while (start > 0 && IsIdentifierPart(sql[start - 1])) start--;
            if (start == 0 || sql[start - 1] != '.') return null;
            var qualifierEnd = start - 1;
            var tokens = new Parser(sql);
            Token preceding = default, opening = default, function = default, beforeFunction = default;
            while (tokens.current.Kind != Kind.End && tokens.current.Offset < qualifierEnd)
            {
                (beforeFunction, function, opening, preceding) = (function, opening, preceding, tokens.current);
                tokens.Advance();
            }
            if (tokens.current.Offset != qualifierEnd || tokens.current.Kind != Kind.Symbol ||
                preceding.Kind is not (Kind.Word or Kind.Identifier)) return null;
            if ((FindExistenceFrom(caret) ?? FindFrom()) is not { } from) return null;
            var qualifier = sql.AsSpan(preceding.Offset, preceding.Length);
            if (preceding.Kind == Kind.Identifier) qualifier = qualifier.Slice(1, qualifier.Length - 2);
            var aggregate = caret < from.Table.Offset ? AggregateBefore(opening, function, beforeFunction) : SqlAggregateKind.None;
            return from.FindTable(qualifier) is { } table ? (table, start, aggregate) : null;
        }

        private SqlFrom? FindExistenceFrom(int caret) => FindExistenceScope(caret)?.From;

        private (SqlFrom From, int WhereOffset)? FindExistenceScope(int caret)
        {
            var scan = new Parser(sql);
            (SqlFrom From, int WhereOffset)? match = null;
            while (scan.current.Kind != Kind.End && scan.current.Offset < caret)
            {
                if (!scan.Take("EXISTS"))
                {
                    scan.Advance();
                    continue;
                }
                if (!scan.Is("(")) continue;
                int opening = scan.current.Offset;
                scan.Advance();
                if (!scan.Take("SELECT") || scan.current.Kind != Kind.Number || !scan.CurrentText.SequenceEqual("1".AsSpan()))
                    continue;
                scan.Advance();
                if (!scan.Take("FROM")) continue;
                var (table, alias) = scan.ReadSource();
                if (alias is null) continue;
                int whereOffset = scan.current.Offset;
                if (!scan.Take("WHERE")) continue;
                int closing = scan.FindClosingParenthesis(opening);
                if (caret > whereOffset && caret <= closing)
                    match = (new(table, alias, []), whereOffset);
            }
            return match;
        }

        private int FindClosingParenthesis(int openingOffset)
        {
            var scan = new Parser(sql);
            var depth = 0;
            while (scan.current.Kind != Kind.End)
            {
                if (scan.current.Offset == openingOffset) depth = 1;
                else if (depth != 0 && scan.Is("(")) depth++;
                else if (depth != 0 && scan.Is(")") && --depth == 0) return scan.current.Offset;
                scan.Advance();
            }
            return sql.Length;
        }

        internal string[]? ReadHavingAliases(int keywordStart)
        {
            if (!Take("SELECT")) return null;
            var aliases = new List<string>();
            do
            {
                var projection = ReadProjection();
                if (projection.Aggregate != SqlAggregateKind.None) aliases.Add(projection.OutputName.Text);
            } while (Take(","));
            if (!Take("FROM")) return null;
            ReadSource();
            bool inHaving = false;
            bool expectsAggregate = false;
            while (current.Kind != Kind.End && !Is(";") && !Is("ORDER") && current.Offset <= keywordStart)
            {
                if (Is("HAVING")) inHaving = true;
                if (Is("HAVING") || Is("AND") || Is("OR")) expectsAggregate = inHaving;
                else if (!Is("(")) expectsAggregate = false;
                if (current.Offset == keywordStart)
                    return expectsAggregate ? aliases.ToArray() : null;
                Advance();
            }
            return null;
        }

        internal (string Table, int Start, SqlAggregateKind Aggregate)? FindUnqualifiedColumnCompletion(int caret)
        {
            if ((FindExistenceFrom(caret) ?? FindFrom()) is not { Joined.Length: 0 } from) return null;
            var scan = new Parser(sql);
            Token previous = default, previousPrevious = default, beforePrevious = default;
            var inProjection = true;
            var inSortOrGroup = false;
            while (scan.current.Kind != Kind.End && scan.current.Offset + scan.current.Length <= caret)
            {
                if (scan.current.Offset + scan.current.Length == caret && scan.current.Kind == Kind.Word &&
                    !IsKeyword(scan.CurrentText)) break;
                (beforePrevious, previousPrevious, previous) = (previousPrevious, previous, scan.current);
                if (scan.CurrentText.Equals("FROM".AsSpan(), StringComparison.OrdinalIgnoreCase)) inProjection = false;
                if (scan.CurrentText.Equals("GROUP".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                    scan.CurrentText.Equals("ORDER".AsSpan(), StringComparison.OrdinalIgnoreCase)) inSortOrGroup = true;
                scan.Advance();
            }

            var start = Math.Min(scan.current.Offset, caret);
            if (previous.Length == 0 || !OnlyWhitespace(previous.Offset + previous.Length, start)) return null;
            if (scan.current.Offset <= caret && scan.current.Kind is Kind.String or Kind.Identifier or Kind.Parameter) return null;
            var word = sql.AsSpan(previous.Offset, previous.Length);
            var before = sql.AsSpan(previousPrevious.Offset, previousPrevious.Length);
            var aggregate = inProjection ? AggregateBefore(previous, previousPrevious, beforePrevious) : SqlAggregateKind.None;
            bool slot = aggregate != SqlAggregateKind.None ||
                word.Equals("SELECT".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                inProjection && word.Equals("DISTINCT".AsSpan(), StringComparison.OrdinalIgnoreCase) &&
                    !before.Equals("COUNT".AsSpan(), StringComparison.OrdinalIgnoreCase) &&
                    !before.SequenceEqual("(".AsSpan()) ||
                word.Equals("WHERE".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                word.Equals("AND".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                word.Equals("OR".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                !inProjection && !inSortOrGroup && word.SequenceEqual("(".AsSpan()) &&
                    !before.Equals("IN".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                word.Equals("BY".AsSpan(), StringComparison.OrdinalIgnoreCase) &&
                    (before.Equals("ORDER".AsSpan(), StringComparison.OrdinalIgnoreCase) || before.Equals("GROUP".AsSpan(), StringComparison.OrdinalIgnoreCase)) ||
                previous.Kind == Kind.Symbol && IsComparison(previous) ||
                word.SequenceEqual(",".AsSpan()) && (inProjection || inSortOrGroup) ||
                inProjection && (word.SequenceEqual(")".AsSpan()) || previous.Kind == Kind.Number &&
                    before.Equals("TOP".AsSpan(), StringComparison.OrdinalIgnoreCase));
            return slot ? (from.Table.Text, start, aggregate) : null;
        }

        private SqlAggregateKind AggregateBefore(Token opening, Token function, Token beforeFunction)
        {
            if (opening.Kind == Kind.Word && sql.AsSpan(opening.Offset, opening.Length).Equals("DISTINCT".AsSpan(), StringComparison.OrdinalIgnoreCase))
                return ReadAggregateBefore(function, beforeFunction) == SqlAggregateKind.CountColumn
                    ? SqlAggregateKind.CountDistinct : SqlAggregateKind.None;
            return ReadAggregateBefore(opening, function);
        }

        private SqlAggregateKind ReadAggregateBefore(Token opening, Token function) =>
            opening is { Kind: Kind.Symbol, Length: 1 } && sql[opening.Offset] == '(' && function.Kind == Kind.Word
                ? ReadAggregateFunction(sql.AsSpan(function.Offset, function.Length)) : SqlAggregateKind.None;

        internal SqlFrom? FindFrom()
        {
            if (!Take("SELECT")) return null;
            while (current.Kind != Kind.End)
            {
                if (Take(";")) return null;
                if (Take("FROM"))
                {
                    var (table, alias) = ReadSource();
                    List<SqlSource>? joined = null;
                    while (TakeJoin(out _, tolerant: true))
                    {
                        if (current.Kind is not (Kind.Word or Kind.Identifier) ||
                            current.Kind == Kind.Word && IsKeyword(CurrentText) || joined?.Count == MaxJoins) break;
                        var (linked, linkedAlias) = ReadSource();
                        (joined ??= new()).Add(new(linked, linkedAlias));
                        // The ON expression may still be incomplete while the user is editing.
                        while (current.Kind != Kind.End && !Is("JOIN") && !Is("INNER") && !Is("LEFT") && !Is("WHERE") &&
                            !Is("GROUP") && !Is("ORDER") && !Is(";"))
                            Advance();
                    }
                    return new(table, alias, joined?.ToArray() ?? []);
                }
                Advance();
            }
            return null;
        }

        internal bool IsIncompleteColumnOperand(int errorOffset)
        {
            if (errorOffset != sql.Length) return false;
            var scan = new Parser(sql);
            Token previousPrevious = default, previous = default, last = default;
            while (scan.current.Kind != Kind.End)
            {
                (previousPrevious, previous, last) = (previous, last, scan.current);
                scan.Advance();
            }

            return previousPrevious.Kind == Kind.Symbol && IsComparison(previousPrevious) &&
                (previous.Kind is Kind.Word or Kind.Identifier) &&
                last.Kind == Kind.Symbol && sql.AsSpan(last.Offset, last.Length).SequenceEqual(".".AsSpan());
        }

        internal bool IsIncompleteRelativeDate(int errorOffset) =>
            errorOffset == sql.Length && FindRelativePredicateCompletionStart(errorOffset) is { } start && start < errorOffset ||
            (errorOffset == sql.Length || errorOffset < sql.Length && sql[errorOffset] == ')') &&
            RelativeDateArgument(errorOffset, allowCount: true);

        internal bool IsRelativeDateColumnCompletion(int caret) => RelativeDateArgument(caret, allowCount: false);

        private bool RelativeDateArgument(int caret, bool allowCount)
        {
            var scan = new Parser(sql);
            var stack = new Stack<(bool Relative, bool Count)>();
            Token previous = default;
            while (scan.current.Kind != Kind.End && scan.current.Offset < caret)
            {
                if (scan.Is("("))
                    stack.Push((IsRelativeFunction(previous), false));
                else if (scan.Is(")") && stack.Count != 0)
                    stack.Pop();
                else if (scan.Is(",") && stack.Count != 0)
                {
                    var top = stack.Pop();
                    stack.Push((top.Relative, true));
                }
                previous = scan.current;
                scan.Advance();
            }
            return stack.Count != 0 && stack.Peek().Relative && (allowCount || !stack.Peek().Count);
        }

        internal int? FindRelativePredicateCompletionStart(int caret)
        {
            int start = caret;
            while (start > 0 && IsIdentifierPart(sql[start - 1])) start--;
            var prefix = sql.AsSpan(start, caret - start);
            if (!"TODAY".AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                !"YESTERDAY".AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                !"LAST_X_DAYS".AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                !"NEXT_X_DAYS".AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return null;
            var scan = new Parser(sql);
            Token previous = default, before = default;
            bool inWhere = false;
            while (scan.current.Kind != Kind.End && scan.current.Offset < start)
            {
                if (scan.Is("WHERE")) inWhere = true;
                else if (scan.Is("ORDER") || scan.Is("GROUP") || scan.Is("HAVING")) inWhere = false;
                (before, previous) = (previous, scan.current);
                scan.Advance();
            }
            if (!inWhere || previous.Length == 0) return null;
            var text = sql.AsSpan(previous.Offset, previous.Length);
            return text.Equals("WHERE".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                text.Equals("AND".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                text.Equals("OR".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                text.SequenceEqual("(".AsSpan()) && !IsRelativeFunction(before) &&
                    !sql.AsSpan(before.Offset, before.Length).Equals("IN".AsSpan(), StringComparison.OrdinalIgnoreCase)
                ? start : null;
        }

        private bool IsRelativeFunction(Token token)
        {
            var name = sql.AsSpan(token.Offset, token.Length);
            return name.Equals("TODAY".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                name.Equals("YESTERDAY".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                name.Equals("LAST_X_DAYS".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                name.Equals("NEXT_X_DAYS".AsSpan(), StringComparison.OrdinalIgnoreCase);
        }

        internal (string Table, string Column, int Start, int End)? FindChoiceCompletion(int caret)
        {
            var scope = FindExistenceScope(caret);
            var from = scope?.From ?? FindFrom();
            if (from is null || caret <= from.Value.Table.Offset) return null;
            var activeFrom = from.Value;
            if (scope is { } existenceScope)
            {
                while (current.Kind != Kind.End && current.Offset < existenceScope.WhereOffset) Advance();
                if (current.Offset != existenceScope.WhereOffset || !Take("WHERE")) return null;
                return FindValueSlotInFilter();
            }
            while (current.Offset < caret)
            {
                if (Take("WHERE")) return FindValueSlotInFilter();
                if (current.Kind == Kind.End || Take(";")) return null;
                Advance();
            }
            return null;

            (string Table, string Column, int Start, int End)? FindValueSlotInFilter()
            {
                while (current.Offset < caret && current.Kind != Kind.End)
                {
                    if (Take("(") || Take(")") || Take("AND") || Take("OR")) continue;
                    if (Take("ORDER") || Take("GROUP") || Take(";")) return null;
                    var column = ReadColumn();
                    if (Take("IS"))
                    {
                        Take("NOT");
                        if (!Take("NULL")) return null;
                        continue;
                    }
                    bool negated = Take("NOT");
                    if (Is("BETWEEN"))
                    {
                        int afterBetween = current.Offset + current.Length;
                        Advance();
                        if (ValueSlot(column, afterBetween) is { } lower) return lower;
                        if (!SkipValue() || !Is("AND")) return null;
                        int afterAnd = current.Offset + current.Length;
                        Advance();
                        if (ValueSlot(column, afterAnd) is { } upper) return upper;
                        if (!SkipValue()) return null;
                        continue;
                    }
                    if (Take("LIKE"))
                    {
                        if (!SkipValue()) return null;
                        continue;
                    }
                    if (Take("IN"))
                    {
                        if (!Is("(")) return null;
                        do
                        {
                            int afterSeparator = current.Offset + current.Length;
                            Advance();
                            if (ValueSlot(column, afterSeparator) is { } slot) return slot;
                            if (!SkipValue()) return null;
                        }
                        while (Is(","));
                        if (!Take(")")) return null;
                    }
                    else
                    {
                        if (negated || ComparisonOperator() is null) return null;
                        int afterOperator = current.Offset + current.Length;
                        Advance();
                        if (current.Kind is Kind.Word or Kind.Identifier && HasDotAfterCurrent())
                            return null;
                        if (ValueSlot(column, afterOperator) is { } slot) return slot;
                        if (!SkipValue()) return null;
                    }
                }
                return null;
            }

            bool SkipValue()
            {
                if (current.Kind is (Kind.Word or Kind.Identifier) && current.Offset + current.Length < caret)
                {
                    Advance();
                    if (Take("."))
                    {
                        if (current.Kind is not (Kind.Word or Kind.Identifier) || current.Offset + current.Length >= caret)
                            return false;
                        Advance();
                    }
                    return true;
                }
                if (current.Kind is not (Kind.Number or Kind.String or Kind.Parameter or Kind.Word) ||
                    current.Offset + current.Length >= caret) return false;
                Advance();
                return true;
            }

            (string Table, string Column, int Start, int End)? ValueSlot(SqlColumn column, int start)
            {
                if (caret < start) return null;
                bool partial = (current.Kind == Kind.Number || current.Kind == Kind.Word && !IsKeyword(CurrentText)) &&
                    caret >= current.Offset && caret <= current.Offset + current.Length;
                if (!partial && (caret > current.Offset || !OnlyWhitespace(start, caret) ||
                    caret == current.Offset && current.Kind is Kind.String or Kind.Parameter)) return null;
                var qualifier = column.Qualifier?.Text;
                var table = qualifier is null ? (activeFrom.Joined.Length == 0 ? activeFrom.Table.Text : null) : activeFrom.FindTable(qualifier.AsSpan());
                return table is null ? null : partial ? (table, column.Name.Text, current.Offset, current.Offset + current.Length) :
                    (table, column.Name.Text, caret, caret);
            }

            bool HasDotAfterCurrent()
            {
                int index = current.Offset + current.Length;
                while (index < sql.Length && char.IsWhiteSpace(sql[index])) index++;
                if (index >= sql.Length || sql[index] != '.' || caret <= index) return false;
                index++;
                while (index < sql.Length && char.IsWhiteSpace(sql[index])) index++;
                while (index < sql.Length && IsIdentifierPart(sql[index])) index++;
                return caret <= index;
            }
        }

        internal (int Start, int? JoinOffset)? FindTableCompletion()
        {
            if (!Take("SELECT")) return null;
            while (current.Kind != Kind.End)
            {
                if (current.Kind == Kind.Symbol && CurrentText[0] == ';') return null;
                if (current.Kind == Kind.Word)
                {
                    if (Is("GROUP") || Is("ORDER")) return null;
                    var sourceOffset = current.Offset;
                    if (Take("FROM"))
                    {
                        if (CompleteSource(sourceOffset + 4) is { } start) return (start, null);
                        continue;
                    }
                    if (Is("INNER") || Is("LEFT") || Is("JOIN"))
                    {
                        if (Is("INNER") || Is("LEFT"))
                        {
                            var left = Take("LEFT");
                            if (left) Take("OUTER");
                            else Advance();
                        }
                        var end = current.Offset + current.Length;
                        if (Take("JOIN") && CompleteSource(end) is { } start) return (start, sourceOffset);
                        continue;
                    }
                }
                Advance();
            }
            return null;
        }

        private int? CompleteSource(int end)
        {
            if (end == sql.Length || !OnlyWhitespace(end, current.Offset) || current.Offset == end) return null;
            if (current.Kind == Kind.Word && CurrentText.Equals("dbo".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                var table = current.Offset;
                var afterTable = table + current.Length;
                Advance();
                if (current.Kind == Kind.End) return afterTable == sql.Length ? table : null;
                var afterDot = current.Offset + current.Length;
                if (!Take(".") || !OnlyWhitespace(afterDot, current.Offset)) return null;
            }
            var start = current.Offset;
            return current.Kind == Kind.End || current.Kind == Kind.Word && start + current.Length == sql.Length
                ? start : null;
        }

        private bool OnlyWhitespace(int start, int end)
        {
            for (var index = start; index < end; index++)
                if (!char.IsWhiteSpace(sql[index])) return false;
            return true;
        }

        internal SqlSelect Parse()
        {
            Expect("SELECT");
            bool distinct = Take("DISTINCT");
            int? limit = null;
            if (Take("TOP"))
            {
                var parenthesized = Take("(");
                if (!TryReadLimit(out var count))
                    throw Error("TOP requires a whole number from 1 to 5000.");
                limit = count;
                Advance();
                if (parenthesized) Expect(")");
            }

            var columns = new List<SqlProjection>();
            do
                columns.Add(ReadProjection());
            while (Take(","));
            Expect("FROM");
            var (table, alias) = ReadSource();
            List<SqlJoin>? joins = null;
            while (TakeJoin(out bool isLeft))
            {
                joins ??= new();
                if (joins.Count == MaxJoins) throw Error($"FetchXML supports at most {MaxJoins} joins.");
                joins.Add(ReadJoin(new(table, alias), joins) with { IsLeft = isLeft });
            }

            List<SqlPredicate>? predicates = null;
            List<SqlExists>? existences = null;
            SqlFilterGroup? filter = null;
            if (Take("WHERE"))
            {
                predicates = new();
                existences = new();
                var term = ReadOr(predicates, existences, 0);
                filter = term.Group ?? new(false, [term]);
            }

            List<SqlColumn>? groups = null;
            if (Take("GROUP"))
            {
                Expect("BY");
                groups = new();
                do groups.Add(ReadColumn());
                while (Take(","));
            }

            SqlHaving? having = Take("HAVING") ? ReadHavingGroup(columns, alias ?? table, 0, isOr: true) : null;

            List<SqlSort>? sort = null;
            if (Take("ORDER"))
            {
                Expect("BY");
                sort = new();
                do
                {
                    var column = ReadColumn();
                    var descending = Take("DESC");
                    if (!descending) Take("ASC");
                    sort.Add(new(column, descending));
                } while (Take(","));
            }

            Take(";");
            if (current.Kind != Kind.End)
                throw Error("This SQL clause is outside the supported SELECT subset.");
            return new(table, alias, limit, columns, predicates ?? (IReadOnlyList<SqlPredicate>)Array.Empty<SqlPredicate>(),
                sort ?? (IReadOnlyList<SqlSort>)Array.Empty<SqlSort>(), joins?.ToArray() ?? [], groups, filter, having,
                existences?.ToArray() ?? [], distinct);
        }

        private SqlProjection ReadProjection()
        {
            if (TryReadAggregate(out var column, out var function))
            {
                Expect("AS");
                return new(column, ReadName(), function);
            }
            var name = ReadColumn();
            return new(name, Take("AS") ? ReadName() : null);
        }

        private SqlHaving ReadHavingGroup(List<SqlProjection> columns, SqlName qualifier, int depth, bool isOr)
        {
            int offset = current.Offset;
            var first = ReadTerm();
            if (!Take(isOr ? "OR" : "AND")) return first;
            var terms = new List<SqlHaving> { first };
            do terms.Add(ReadTerm());
            while (Take(isOr ? "OR" : "AND"));
            return new(new("", offset), isOr ? "or" : "and", Terms: terms.ToArray());

            SqlHaving ReadTerm()
            {
                if (isOr) return ReadHavingGroup(columns, qualifier, depth, isOr: false);
                if (!Take("(")) return ReadHavingPredicate(columns, qualifier);
                if (depth >= 64) throw Error("HAVING supports up to 64 nested groups.");
                var group = ReadHavingGroup(columns, qualifier, depth + 1, isOr: true);
                Expect(")");
                return group;
            }
        }

        private SqlHaving ReadHavingPredicate(List<SqlProjection> columns, SqlName qualifier)
        {
            int offset = current.Offset;
            SqlProjection projection;
            if (TryReadAggregate(out var column, out var function))
            {
                if (column.Qualifier is { } source && source.Text != qualifier.Text)
                    throw new DataverseSqlException($"Unknown table qualifier '{source.Text}'.", source.Offset);
                projection = columns.Find(candidate => candidate.Aggregate == function && candidate.Column.Name.Text == column.Name.Text);
            }
            else
            {
                var name = ReadName();
                projection = columns.Find(candidate => candidate.Aggregate != SqlAggregateKind.None && candidate.OutputName.Text == name.Text);
            }
            if (projection.Alias is not { } alias)
                throw new DataverseSqlException("HAVING must refer to an aggregate in SELECT or its alias.", offset);
            alias = alias with { Offset = offset };
            if (Take("IS"))
            {
                bool negated = Take("NOT");
                Expect("NULL");
                return new(alias, negated ? "not-null" : "null");
            }
            var operation = ComparisonOperator() ?? throw Error("HAVING requires a comparison or an IS NULL test.");
            Advance();
            var operand = ReadOperand();
            if (operand.IsString) throw new DataverseSqlException("HAVING requires a numeric literal or parameter.", operand.Offset);
            return new(alias, operation, operand);
        }

        private bool TryReadAggregate(out SqlColumn column, out SqlAggregateKind function)
        {
            var first = current;
            var afterFirst = cursor;
            function = current.Kind == Kind.Word ? ReadAggregateFunction(CurrentText) : SqlAggregateKind.None;
            if (function != SqlAggregateKind.None)
            {
                Advance();
                if (Take("("))
                {
                    if (function == SqlAggregateKind.CountColumn)
                    {
                        if (Take("*")) function = SqlAggregateKind.CountRows;
                        else if (Take("DISTINCT")) function = SqlAggregateKind.CountDistinct;
                    }
                    column = function == SqlAggregateKind.CountRows ? new SqlColumn(new("*", first.Offset), null) : ReadColumn();
                    Expect(")");
                    return true;
                }
                current = first;
                cursor = afterFirst;
            }
            column = default;
            return false;
        }

        private static SqlAggregateKind ReadAggregateFunction(ReadOnlySpan<char> name)
        {
            if (name.Length == 5 && name.Equals("COUNT".AsSpan(), StringComparison.OrdinalIgnoreCase))
                return SqlAggregateKind.CountColumn;
            if (name.Length != 3) return SqlAggregateKind.None;
            if (name.Equals("SUM".AsSpan(), StringComparison.OrdinalIgnoreCase)) return SqlAggregateKind.Sum;
            if (name.Equals("AVG".AsSpan(), StringComparison.OrdinalIgnoreCase)) return SqlAggregateKind.Avg;
            if (name.Equals("MIN".AsSpan(), StringComparison.OrdinalIgnoreCase)) return SqlAggregateKind.Min;
            if (name.Equals("MAX".AsSpan(), StringComparison.OrdinalIgnoreCase)) return SqlAggregateKind.Max;
            return SqlAggregateKind.None;
        }

        private (SqlName Table, SqlName? Alias) ReadSource()
        {
            var table = ReadName();
            if (Take("."))
            {
                if (table.Text != "dbo") throw new DataverseSqlException("Only the dbo schema is supported.", table.Offset);
                table = ReadName();
            }
            return (table, Take("AS") ? ReadName() : null);
        }

        private bool TakeJoin(out bool isLeft, bool tolerant = false)
        {
            isLeft = Take("LEFT");
            if (isLeft) Take("OUTER");
            else if (!Take("INNER")) return Take("JOIN");
            if (tolerant) return Take("JOIN");
            Expect("JOIN");
            return true;
        }

        private SqlJoin ReadJoin(SqlSource root, List<SqlJoin> joins)
        {
            var (linked, linkedAlias) = ReadSource();
            var source = new SqlSource(linked, linkedAlias);
            var linkedQualifier = source.Qualifier;
            if (FindParent(linkedQualifier) >= 0)
                throw new DataverseSqlException("Joined tables must have distinct names or aliases.", linkedQualifier.Offset);
            Expect("ON");
            var first = ReadColumn();
            Expect("=");
            var second = ReadColumn();
            if (first.Qualifier?.Text == linkedQualifier.Text) (first, second) = (second, first);
            int parent = FindParent(first.Qualifier);
            if (parent >= 0 && second.Qualifier?.Text == linkedQualifier.Text)
            {
                if (parent > 0 && joins[parent - 1].IsLeft)
                    throw new DataverseSqlException("A JOIN can reference the FROM table or a table introduced by INNER JOIN. Joining from a LEFT JOIN table is not supported.", first.Qualifier!.Value.Offset);
                return new(source, first.Name, second.Name, parent);
            }
            throw new DataverseSqlException("JOIN ON must compare the new table with a qualified column from an earlier table.", first.Name.Offset);

            int FindParent(SqlName? qualifier)
            {
                if (qualifier?.Text == root.Qualifier.Text) return 0;
                for (int i = 0; i < joins.Count; i++)
                    if (qualifier?.Text == joins[i].Source.Qualifier.Text) return i + 1;
                return -1;
            }
        }

        private SqlName ReadName() => new(IdentifierAt(out var offset), offset);

        private SqlColumn ReadColumn()
        {
            var name = ReadName();
            return Take(".") ? new(ReadName(), name) : new(name, null);
        }

        private SqlFilterTerm ReadOr(List<SqlPredicate> predicates, List<SqlExists>? existences, int depth)
        {
            var first = ReadAnd(predicates, existences, depth);
            if (!Take("OR")) return first;
            var terms = new List<SqlFilterTerm> { first };
            do terms.Add(ReadAnd(predicates, existences, depth));
            while (Take("OR"));
            return new(0, new(true, terms));
        }

        private SqlFilterTerm ReadAnd(List<SqlPredicate> predicates, List<SqlExists>? existences, int depth)
        {
            var first = ReadTerm(predicates, existences, depth);
            if (!Take("AND")) return first;
            var terms = new List<SqlFilterTerm> { first };
            do terms.Add(ReadTerm(predicates, existences, depth));
            while (Take("AND"));
            return new(0, new(false, terms));
        }

        private SqlFilterTerm ReadTerm(List<SqlPredicate> predicates, List<SqlExists>? existences, int depth)
        {
            if (Take("("))
            {
                if (depth >= 64) throw Error("WHERE supports up to 64 nested groups.");
                var group = ReadOr(predicates, existences, depth + 1);
                Expect(")");
                return group;
            }
            bool negated = Take("NOT");
            if (Take("EXISTS"))
            {
                if (existences is null) throw Error("Nested EXISTS predicates are not supported.");
                var exists = ReadExists(negated);
                int existenceIndex = existences.Count;
                existences.Add(exists);
                return new(0, ExistsIndex: existenceIndex);
            }
            if (negated) throw Error("Expected EXISTS after NOT.");
            int index = predicates.Count;
            var predicate = ReadPredicate(out var upperBound);
            predicates.Add(predicate);
            if (upperBound is { } upper)
            {
                predicates.Add(upper);
                return new(0, new(predicate.Operator == "lt", [new(index), new(index + 1)]));
            }
            if (predicate.Operator is not ("ne" or "not-in" or "not-like")) return new(index);

            // A negated comparison with a NULL left operand is UNKNOWN in SQL.
            // Keep the guard inside this term so other branches of an OR can still match.
            predicates.Add(new(predicate.Column, "not-null"));
            return new(0, new(false, [new(index), new(index + 1)]));
        }

        private SqlExists ReadExists(bool negated)
        {
            var predicates = new List<SqlPredicate>();
            Expect("(");
            Expect("SELECT");
            if (current.Kind != Kind.Number || !CurrentText.SequenceEqual("1".AsSpan()))
                throw Error("EXISTS subqueries must select the literal 1.");
            Advance();
            Expect("FROM");
            var (table, alias) = ReadSource();
            if (alias is null) throw new DataverseSqlException("EXISTS subqueries require an explicit table alias.", table.Offset);
            Expect("WHERE");
            var where = ReadOr(predicates, null, 0);
            Expect(")");

            var source = new SqlSource(table, alias);
            var correlationIndices = new List<int>();
            for (int i = 0; i < predicates.Count; i++)
            {
                var predicate = predicates[i];
                if (predicate.Operator != "eq" || predicate.ColumnOperand is not { } other) continue;
                bool leftIsInner = predicate.Column.Qualifier?.Text == source.Qualifier.Text;
                bool rightIsInner = other.Qualifier?.Text == source.Qualifier.Text;
                if (leftIsInner != rightIsInner) correlationIndices.Add(i);
            }
            if (where.Group is { IsOr: true })
                throw new DataverseSqlException("EXISTS requires one direct correlation joined to child filters with AND.", table.Offset);

            var rootTerms = where.Group?.Terms ?? [where];
            var correlationTerms = rootTerms.Where(term => term.Group is null && term.ExistsIndex is null &&
                term.PredicateIndex >= 0 && term.PredicateIndex < predicates.Count &&
                correlationIndices.Contains(term.PredicateIndex)).ToArray();
            if (correlationIndices.Count != 1 || correlationTerms.Length != 1 ||
                correlationTerms[0].PredicateIndex != correlationIndices[0])
                throw new DataverseSqlException("EXISTS requires exactly one direct correlation in the top-level AND group.", table.Offset);

            var predicateIndex = correlationTerms[0].PredicateIndex;
            var correlated = predicates[predicateIndex];
            var otherColumn = correlated.ColumnOperand!.Value;
            var inner = correlated.Column.Qualifier?.Text == source.Qualifier.Text ? correlated.Column : otherColumn;
            var outer = correlated.Column.Qualifier?.Text == source.Qualifier.Text ? otherColumn : correlated.Column;
            if (outer.Qualifier is null)
                throw new DataverseSqlException("EXISTS correlation must qualify both the inner and outer columns.", correlated.Column.Name.Offset);

            var childPredicates = new List<SqlPredicate>(predicates.Count - 1);
            var remappedIndices = new int[predicates.Count];
            for (int i = 0; i < predicates.Count; i++)
            {
                if (i == predicateIndex) continue;
                remappedIndices[i] = childPredicates.Count;
                childPredicates.Add(predicates[i]);
            }
            SqlFilterTerm Remap(SqlFilterTerm term) => term.Group is { } group
                ? term with { Group = new(group.IsOr, group.Terms.Select(Remap).ToArray()) }
                : term.ExistsIndex is not null ? term
                : term with { PredicateIndex = remappedIndices[term.PredicateIndex] };
            var childTerms = rootTerms.Where(term => term.Group is not null || term.ExistsIndex is not null ||
                term.PredicateIndex != predicateIndex).Select(Remap).ToArray();
            SqlFilterGroup? childFilter = childTerms.Length == 0 ? null : new(false, childTerms);
            return new(source, inner, outer, negated, childPredicates, childFilter);
        }

        private SqlPredicate ReadPredicate(out SqlPredicate? upperBound)
        {
            upperBound = null;
            var relative = Is("TODAY") ? SqlRelativeDate.Today :
                Is("YESTERDAY") ? SqlRelativeDate.Yesterday :
                Is("LAST_X_DAYS") ? SqlRelativeDate.LastXDays :
                Is("NEXT_X_DAYS") ? SqlRelativeDate.NextXDays : SqlRelativeDate.None;
            if (relative != SqlRelativeDate.None)
            {
                Advance();
                Expect("(");
                var dateColumn = ReadColumn();
                var relativeOperation = relative switch
                {
                    SqlRelativeDate.Today => "today",
                    SqlRelativeDate.Yesterday => "yesterday",
                    SqlRelativeDate.LastXDays => "last-x-days",
                    _ => "next-x-days"
                };
                SqlOperand count = default;
                if (relative is SqlRelativeDate.LastXDays or SqlRelativeDate.NextXDays)
                {
                    Expect(",");
                    if (current.Kind is not (Kind.Number or Kind.Parameter))
                        throw Error("The day count must be an integer literal or named parameter.");
                    count = ReadOperand();
                    if (count.Parameter is null && !long.TryParse(count.Text,
                        System.Globalization.NumberStyles.AllowLeadingSign,
                        System.Globalization.CultureInfo.InvariantCulture, out _))
                        throw new DataverseSqlException("The day count must be a signed 64-bit integer.", count.Offset);
                }
                Expect(")");
                return new(dateColumn, relativeOperation, count, RelativeDate: relative);
            }
            var column = ReadColumn();
            if (Take("IS"))
            {
                var negate = Take("NOT");
                Expect("NULL");
                return new(column, negate ? "not-null" : "null");
            }

            bool negated = Take("NOT");
            if (Take("BETWEEN"))
            {
                var lower = ReadOperand();
                Expect("AND");
                upperBound = new(column, negated ? "gt" : "le", ReadOperand(), IsRangeBound: true);
                return new(column, negated ? "lt" : "ge", lower, IsRangeBound: true);
            }
            if (Take("IN"))
            {
                Expect("(");
                var list = new List<SqlOperand>();
                do list.Add(ReadOperand());
                while (Take(","));
                Expect(")");
                return new(column, negated ? "not-in" : "in", List: list.ToArray());
            }

            if (Take("LIKE"))
            {
                if (current.Kind is not (Kind.String or Kind.Parameter))
                    throw Error("LIKE requires a string pattern or named parameter.");
                return new(column, negated ? "not-like" : "like", ReadOperand());
            }

            if (negated) throw Error("Expected BETWEEN, IN, or LIKE after NOT.");
            var operation = ComparisonOperator();
            if (operation is null)
                throw Error("Expected =, <>, !=, >, >=, <, <=, [NOT] BETWEEN, [NOT] IN, [NOT] LIKE, IS NULL, or IS NOT NULL.");
            Advance();
            if (current.Kind == Kind.Identifier || current.Kind == Kind.Word && !IsKeyword(CurrentText) && !Is("NULL"))
                return new(column, operation, ColumnOperand: ReadColumn());
            return new(column, operation, ReadOperand());
        }

        private bool IsComparison(Token token)
        {
            if (token.Kind != Kind.Symbol) return false;
            var text = sql.AsSpan(token.Offset, token.Length);
            return text.SequenceEqual("=".AsSpan()) || text.SequenceEqual("<>".AsSpan()) || text.SequenceEqual("!=".AsSpan()) ||
                text.SequenceEqual(">".AsSpan()) || text.SequenceEqual(">=".AsSpan()) ||
                text.SequenceEqual("<".AsSpan()) || text.SequenceEqual("<=".AsSpan());
        }

        private string? ComparisonOperator() => current.Kind == Kind.Symbol ? CurrentText switch
        {
            "=" => "eq",
            "<>" or "!=" => "ne",
            ">" => "gt",
            ">=" => "ge",
            "<" => "lt",
            "<=" => "le",
            _ => null
        } : null;

        private SqlOperand ReadOperand()
        {
            if (current.Kind == Kind.Parameter)
            {
                var name = CurrentText.Slice(1).ToString();
                var offset = current.Offset;
                Advance();
                return new(null, false, offset, name);
            }
            if (current.Kind is not (Kind.String or Kind.Number))
                throw Error("Expected a string, numeric literal, or named parameter.");
            var isString = current.Kind == Kind.String;
            var literal = isString ? QuotedValue() : CurrentText.ToString();
            try { XmlConvert.VerifyXmlChars(literal); }
            catch (XmlException) { throw Error("The literal contains a character FetchXML cannot represent."); }
            var valueOffset = current.Offset;
            Advance();
            return new(literal, isString, valueOffset);
        }

        private string IdentifierAt(out int offset)
        {
            offset = current.Offset;
            if (current.Kind is not (Kind.Word or Kind.Identifier))
                throw Error("Expected a Dataverse logical table or column name.");
            var text = current.Kind == Kind.Word ? CurrentText.ToString() : QuotedValue();
            if (text.Length == 0 || !IsIdentifierStart(text[0]) || current.Kind == Kind.Word && IsKeyword(text.AsSpan(), text))
                throw Error("Expected a Dataverse logical table or column name.");
            foreach (var character in text)
            {
                if (!IsIdentifierPart(character))
                    throw Error("Expected a Dataverse logical table or column name.");
            }
            Advance();
            return text.ToLowerInvariant();
        }

        private void Expect(string text)
        {
            if (!Take(text)) throw Error($"Expected {text}.");
        }

        private bool Take(string text)
        {
            if (!Is(text)) return false;
            Advance();
            return true;
        }

        private bool Is(string text) => current.Kind is Kind.Word or Kind.Symbol &&
            CurrentText.Equals(text.AsSpan(), StringComparison.OrdinalIgnoreCase);

        private DataverseSqlException Error(string message) => new(message, current.Offset);
        private ReadOnlySpan<char> CurrentText => sql.AsSpan(current.Offset, current.Length);

        private bool TryReadLimit(out int limit)
        {
            limit = 0;
            if (current.Kind != Kind.Number) return false;
            foreach (var digit in CurrentText)
            {
                if (!IsDigit(digit)) return false;
                limit = limit * 10 + digit - '0';
                if (limit > 5_000) return false;
            }
            return limit > 0;
        }

        private void Advance(List<SqlColorSpan>? colors = null)
        {
            SkipTrivia(colors);
            var start = cursor;
            if (cursor == sql.Length)
            {
                current = new(Kind.End, start, 0);
                return;
            }

            var first = sql[cursor++];
            if (first is 'N' or 'n' && At('\''))
            {
                cursor++;
                first = '\'';
            }

            Kind kind;
            if (first is '\'' or '[' or '"')
            {
                var close = first == '[' ? ']' : first;
                ScanQuoted(close, start);
                kind = first == '\'' ? Kind.String : Kind.Identifier;
            }
            else
            {
                kind = Kind.Symbol;
                if (IsDigit(first) || first == '-' && cursor < sql.Length && IsDigit(sql[cursor]))
                {
                    kind = Kind.Number;
                    while (cursor < sql.Length && IsDigit(sql[cursor])) cursor++;
                    if (At('.') && cursor + 1 < sql.Length && IsDigit(sql[cursor + 1]))
                    {
                        cursor++;
                        while (cursor < sql.Length && IsDigit(sql[cursor])) cursor++;
                    }
                }
                else if (first == '@' && cursor < sql.Length && IsIdentifierStart(sql[cursor]))
                {
                    kind = Kind.Parameter;
                    do cursor++;
                    while (cursor < sql.Length && IsIdentifierPart(sql[cursor]));
                }
                else if (IsIdentifierStart(first))
                {
                    kind = Kind.Word;
                    while (cursor < sql.Length && IsIdentifierPart(sql[cursor])) cursor++;
                }
                else if (first is '<' or '>' or '!' && At('=') || first == '<' && At('>'))
                {
                    cursor++;
                }
            }
            current = new(kind, start, cursor - start);
        }

        private void ScanQuoted(char quote, int opening)
        {
            while (cursor < sql.Length)
            {
                if (sql[cursor++] != quote) continue;
                if (!At(quote)) return;
                cursor++;
            }
            throw new DataverseSqlException("Unterminated quoted value.", opening);
        }

        private string QuotedValue()
        {
            var token = CurrentText;
            var leading = current.Kind == Kind.String && token[0] != '\'' ? 2 : 1;
            var quote = token[token.Length - 1];
            var content = token.Slice(leading, token.Length - leading - 1);
            var text = content.ToString();
            return content.IndexOf(quote) < 0 ? text : text.Replace(new string(quote, 2), quote.ToString());
        }

        private void SkipTrivia(List<SqlColorSpan>? colors)
        {
            while (cursor < sql.Length)
            {
                if (char.IsWhiteSpace(sql[cursor]))
                    cursor++;
                else if (AtPair('-', '-'))
                {
                    int start = cursor;
                    while (cursor < sql.Length && sql[cursor] is not ('\r' or '\n')) cursor++;
                    colors?.Add(new(start, cursor - start, SqlColor.Comment));
                }
                else if (AtPair('/', '*'))
                {
                    int start = cursor;
                    ReadBlockComment();
                    colors?.Add(new(start, cursor - start, SqlColor.Comment));
                }
                else
                    return;
            }
        }

        private void ReadBlockComment()
        {
            var start = cursor;
            cursor += 2;
            var depth = 1;
            while (cursor < sql.Length)
            {
                if (AtPair('*', '/'))
                {
                    cursor += 2;
                    if (--depth == 0) return;
                }
                else if (AtPair('/', '*'))
                {
                    cursor += 2;
                    depth++;
                }
                else cursor++;
            }
            throw new DataverseSqlException("Unterminated block comment.", start);
        }

        private bool At(char value) => cursor < sql.Length && sql[cursor] == value;
        private bool AtPair(char first, char second) => At(first) && cursor + 1 < sql.Length && sql[cursor + 1] == second;
    }

    private static void WriteAttributeValue(StringBuilder output, string value)
    {
        // Names come from the logical-name parser. Literals are the only untrusted XML attribute text.
        foreach (var character in value)
        {
            switch (character)
            {
                case '&': output.Append("&amp;"); break;
                case '<': output.Append("&lt;"); break;
                case '>': output.Append("&gt;"); break;
                case '"': output.Append("&quot;"); break;
                case '\r': output.Append("&#xD;"); break;
                case '\n': output.Append("&#xA;"); break;
                case '\t': output.Append("&#x9;"); break;
                default: output.Append(character); break;
            }
        }
    }

    private static bool IsIdentifierStart(char value) => value is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or '_';
    private static bool IsKeyword(ReadOnlySpan<char> value, string? text = null) =>
#if NET11_0_OR_GREATER
        Keywords.GetAlternateLookup<ReadOnlySpan<char>>().Contains(value);
#else
        Keywords.Contains(text ?? value.ToString());
#endif
    private static bool IsIdentifierPart(char value) => IsIdentifierStart(value) || IsDigit(value);
    private static bool IsDigit(char value) => value is >= '0' and <= '9';

    private enum Kind { End, Word, Identifier, String, Number, Symbol, Parameter }
    private readonly record struct Token(Kind Kind, int Offset, int Length);
}
