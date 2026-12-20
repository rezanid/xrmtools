#nullable enable
namespace XrmTools.Sql;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Xml;

internal sealed record SqlWindow(int Offset, int Fetch);
internal sealed record SqlFetchXmlPlan(string Table, string FetchXml, int? Limit, SqlWindow? Window = null);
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
internal readonly record struct SqlProjection(SqlColumn Column, SqlName? Alias, SqlAggregateKind Aggregate = SqlAggregateKind.None,
    bool IsWildcard = false, bool IsWildcardExpansion = false)
{
    internal SqlName OutputName => Alias ?? Column.Name;
}
internal readonly record struct SqlOperand(string? Text, bool IsString, int Offset, string? Parameter = null);
internal enum SqlRelativeDate { None, Today, Yesterday, LastXDays, NextXDays, ThisFiscalYear, ThisFiscalPeriod, FiscalPeriodAndYear, LastXHours, NextXHours }
internal enum SqlCurrentUser { None, UserId, UserOrUserTeams }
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
    bool IsRangeBound = false, SqlColumn? ColumnOperand = null, SqlRelativeDate RelativeDate = SqlRelativeDate.None,
    SqlCurrentUser CurrentUser = SqlCurrentUser.None)
{
    internal bool IsHierarchy => Operator is "under" or "eq-or-under";
    internal bool IsMultiChoice => Operator is "contain-values" or "not-contain-values";
    internal bool IsHourRange => RelativeDate is SqlRelativeDate.LastXHours or SqlRelativeDate.NextXHours;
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
    SqlFilterGroup? Filter = null, SqlHaving? Having = null, SqlExists[]? Exists = null, bool Distinct = false,
    SqlWindow? Window = null)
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
        "exists", "is_today", "is_yesterday", "in_last_days", "in_next_days", "is_current_user", "is_current_user_or_team",
        "in_last_hours", "in_next_hours", "is_descendant_of", "is_self_or_descendant_of",
        "contains_choices", "not_contains_choices",
        "is_this_fiscal_year", "is_this_fiscal_period", "in_fiscal_period_and_year",
        "insert", "update", "delete", "merge", "into", "exec", "execute", "offset", "fetch", "next", "row", "rows", "only", "go"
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
        if (query.Columns.Any(column => column.IsWildcard))
            throw new DataverseSqlException("Wildcard expansion requires Dataverse column metadata.", query.Table.Offset);
        return Emit(ResolveOrderAliases(query), sql.Length);
    }

    internal static SqlSelect Parse(string sql) => new Parser(sql).Parse();
    internal static IReadOnlyList<SqlColorSpan> Classify(string sql) => new Parser(sql, start: false).Classify();

    internal static (int Start, string[] Keywords)? FindWindowCompletion(string source, int caret)
    {
        var prefix = source.Substring(0, caret);
        IReadOnlyList<SqlColorSpan> tokens;
        try { tokens = Classify(prefix); }
        catch (DataverseSqlException) { return null; }
        var parts = tokens.Where(token => token.Color != SqlColor.Comment).ToArray();
        int offsetIndex = Array.FindLastIndex(parts, token =>
            prefix.AsSpan(token.Offset, token.Length).Equals("OFFSET".AsSpan(), StringComparison.OrdinalIgnoreCase));
        if (offsetIndex < 0)
        {
            int start = caret;
            if (parts.Length != 0 && parts[parts.Length - 1] is { Color: SqlColor.Identifier } last &&
                last.Offset + last.Length == caret &&
                "OFFSET".AsSpan().StartsWith(prefix.AsSpan(last.Offset, last.Length), StringComparison.OrdinalIgnoreCase))
                start = last.Offset;
            else if (caret == 0 || !char.IsWhiteSpace(prefix[caret - 1])) return null;
            var analysis = Analyze(prefix.Substring(0, start));
            return analysis.Query is { Window: null, Limit: null, Distinct: false, IsAggregate: false } query &&
                query.Sort.Count != 0 && query.Joins.Length == 0 ? (start, ["OFFSET"]) : null;
        }
        var before = Analyze(prefix.Substring(0, parts[offsetIndex].Offset)).Query;
        if (before is null || before.Sort.Count == 0 || before.Limit is not null || before.Distinct ||
            before.IsAggregate || before.Joins.Length != 0) return null;
        var tail = parts.Skip(offsetIndex + 1).ToArray();
        bool partial = tail.Length != 0 && tail[tail.Length - 1].Offset + tail[tail.Length - 1].Length == caret &&
            tail[tail.Length - 1].Color is SqlColor.Identifier or SqlColor.Keyword;
        int complete = tail.Length - (partial ? 1 : 0);
        bool Number(int index) => complete > index && tail[index].Color == SqlColor.Number &&
            prefix.AsSpan(tail[index].Offset, tail[index].Length).ToString().All(IsDigit);
        bool Word(int index, string word) => complete > index &&
            prefix.AsSpan(tail[index].Offset, tail[index].Length).Equals(word.AsSpan(), StringComparison.OrdinalIgnoreCase);
        if (!Number(0)) return null;
        string[]? options = complete switch
        {
            1 => ["ROW", "ROWS"],
            2 when Word(1, "ROW") || Word(1, "ROWS") => ["FETCH"],
            3 when (Word(1, "ROW") || Word(1, "ROWS")) && Word(2, "FETCH") => ["NEXT"],
            5 when (Word(1, "ROW") || Word(1, "ROWS")) && Word(2, "FETCH") && Word(3, "NEXT") && Number(4) => ["ROW", "ROWS"],
            6 when (Word(1, "ROW") || Word(1, "ROWS")) && Word(2, "FETCH") && Word(3, "NEXT") && Number(4) &&
                (Word(5, "ROW") || Word(5, "ROWS")) => ["ONLY"],
            _ => null
        };
        return options is null ? null : (partial ? tail[tail.Length - 1].Offset : caret, options);
    }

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
                return recovery.IsIncompleteColumnOperand(error.Offset) || recovery.IsIncompletePredicateCall(error.Offset)
                    ? new(null, null, from) : new(null, error, from);
            }
            catch (DataverseSqlException) { return new(null, error); }
        }
    }

    internal static void ValidateQualifiers(SqlSelect query)
    {
        foreach (var projection in query.Columns)
        {
            if (projection.IsWildcard)
            {
                if (query.Distinct || query.IsAggregate)
                    throw new DataverseSqlException("Wildcards require a single-table query without DISTINCT or aggregation.", projection.Column.Name.Offset);
                if (query.Joins.Length != 0 && projection.Column.Qualifier is null)
                    throw new DataverseSqlException("Qualify wildcards with a source alias when using JOIN.", projection.Column.Name.Offset);
                if (projection.Column.Qualifier is { } qualifier && query.SourceIndex(qualifier) < 0 &&
                    !(query.Joins.Length == 0 && qualifier.Text == query.Table.Text))
                    throw new DataverseSqlException($"Unknown table qualifier '{qualifier.Text}'.", qualifier.Offset);
            }
            else if (projection.Aggregate != SqlAggregateKind.CountRows) Validate(projection.Column);
        }
        if (query.GroupBy is { } groupBy)
            foreach (var group in groupBy) Validate(group);
        foreach (var predicate in query.Predicates)
        {
            Validate(predicate.Column);
            if (predicate.ColumnOperand is { Qualifier: { } qualifier } operand)
                Validate(new(operand.Name, qualifier));
        }
        foreach (var sort in query.Sort)
            if (FindOrderAlias(query, sort.Column) is null) Validate(sort.Column);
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

    private static SqlProjection? FindOrderAlias(SqlSelect query, SqlColumn column)
    {
        if (query.IsAggregate || column.Qualifier is not null) return null;
        foreach (var projection in query.Columns)
            if (!projection.IsWildcard && !projection.IsWildcardExpansion && projection.Alias is { } alias &&
                string.Equals(alias.Text, column.Name.Text, StringComparison.OrdinalIgnoreCase))
                return projection;
        return null;
    }

    internal static SqlSelect ResolveOrderAliases(SqlSelect query)
    {
        SqlSort[]? resolved = null;
        for (int i = 0; i < query.Sort.Count; i++)
        {
            var sort = query.Sort[i];
            if (FindOrderAlias(query, sort.Column) is not { } projection) continue;
            resolved ??= query.Sort.ToArray();
            resolved[i] = sort with { Column = projection.Column with { Name = projection.Column.Name with { Offset = sort.Column.Name.Offset } } };
        }
        return resolved is null ? query : query with { Sort = resolved };
    }

    internal static SqlFetchXmlPlan Emit(SqlSelect query, int sourceLength, string? primaryKey = null,
        bool parameterPlaceholders = false, bool aliasLinkedColumns = true)
    {
        if (query.Columns.Any(column => column.IsWildcard))
            throw new DataverseSqlException("Wildcard expansion requires Dataverse column metadata.", query.Table.Offset);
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

        return new(query.Table.Text, fetch.Append("</entity></fetch>").ToString(), query.Limit, query.Window);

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

    internal static int? FindPredicateCompletionStart(string source, int caret)
    {
        try { return new Parser(source).FindPredicateCompletionStart(caret); }
        catch (DataverseSqlException) { return null; }
    }

    internal static bool IsRelativeDateColumnCompletion(string source, int caret)
    {
        try { return new Parser(source).IsRelativeDateColumnCompletion(caret); }
        catch (DataverseSqlException) { return false; }
    }

    internal static bool IsHierarchyColumnCompletion(string source, int caret)
    {
        try { return new Parser(source).IsHierarchyColumnCompletion(caret); }
        catch (DataverseSqlException) { return false; }
    }

    internal static bool IsMultiChoiceColumnCompletion(string source, int caret)
    {
        try { return new Parser(source).IsMultiChoiceColumnCompletion(caret); }
        catch (DataverseSqlException) { return false; }
    }

    internal static (string Table, string Column, int Start, int End)? FindMultiChoiceCompletion(string source, int caret)
    {
        try { return new Parser(source).FindMultiChoiceCompletion(caret); }
        catch (DataverseSqlException) { return null; }
    }

    internal static SqlCurrentUser FindCurrentUserColumnCompletion(string source, int caret)
    {
        try { return new Parser(source).FindCurrentUserColumnCompletion(caret); }
        catch (DataverseSqlException) { return SqlCurrentUser.None; }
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

    internal static (string[] Aliases, int Start)? FindOrderAliasCompletion(string source, int caret)
    {
        try { return new Parser(source).FindOrderAliasCompletion(caret); }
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

        internal (string[] Aliases, int Start)? FindOrderAliasCompletion(int caret)
        {
            int start = caret;
            while (start > 0 && IsIdentifierPart(sql[start - 1])) start--;
            if (start > 0 && sql[start - 1] == '.') return null;
            if (!Take("SELECT")) return null;
            Take("DISTINCT");
            if (Take("TOP"))
            {
                bool parenthesized = Take("(");
                if (!TryReadLimit(out _)) return null;
                Advance();
                if (parenthesized) Expect(")");
            }
            var aliases = new List<string>();
            do
            {
                var projection = ReadProjection();
                if (projection.Alias is { } alias && !projection.IsWildcard) aliases.Add(alias.Text);
            } while (Take(","));
            if (!Take("FROM") || aliases.Count == 0) return null;
            Token previous = default, before = default;
            bool inOrder = false;
            while (current.Kind != Kind.End && current.Offset < start)
            {
                if (Is("ORDER")) inOrder = true;
                else if (Is("OFFSET") || Is("FETCH") || Is(";")) inOrder = false;
                (before, previous) = (previous, current);
                Advance();
            }
            if (!inOrder || previous.Length == 0 || !OnlyWhitespace(previous.Offset + previous.Length, start)) return null;
            var last = sql.AsSpan(previous.Offset, previous.Length);
            var penultimate = sql.AsSpan(before.Offset, before.Length);
            return last.SequenceEqual(",".AsSpan()) ||
                last.Equals("BY".AsSpan(), StringComparison.OrdinalIgnoreCase) &&
                penultimate.Equals("ORDER".AsSpan(), StringComparison.OrdinalIgnoreCase)
                ? (aliases.ToArray(), start) : null;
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
                !inProjection && !inSortOrGroup && word.Equals("NOT".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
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

        private enum PredicateArgument { None, Date, User, Teams, Hierarchy, MultiChoice }

        internal bool IsIncompletePredicateCall(int errorOffset)
        {
            if (errorOffset == sql.Length && FindPredicateCompletionStart(errorOffset) is { } start && start < errorOffset)
                return true;
            if (errorOffset < sql.Length && sql.Substring(errorOffset).All(IsIdentifierPart) &&
                new Parser(sql).FindMultiChoiceCompletion(sql.Length) is { Start: var valueStart } && valueStart == errorOffset)
                return true;
            if (errorOffset != sql.Length && (errorOffset >= sql.Length || sql[errorOffset] != ')')) return false;
            var argument = FunctionArgument(errorOffset, allowCount: true);
            if (argument == PredicateArgument.None) return false;
            if (errorOffset == sql.Length || argument is PredicateArgument.Date or PredicateArgument.Hierarchy) return true;
            int previous = errorOffset - 1;
            while (previous >= 0 && char.IsWhiteSpace(sql[previous])) previous--;
            return previous >= 0 && (sql[previous] == '.' || argument == PredicateArgument.MultiChoice && sql[previous] == ',');
        }

        internal bool IsRelativeDateColumnCompletion(int caret) =>
            FunctionArgument(caret, allowCount: false) == PredicateArgument.Date;

        internal bool IsHierarchyColumnCompletion(int caret) =>
            FunctionArgument(caret, allowCount: false) == PredicateArgument.Hierarchy;

        internal bool IsMultiChoiceColumnCompletion(int caret) =>
            FunctionArgument(caret, allowCount: false) == PredicateArgument.MultiChoice;

        internal SqlCurrentUser FindCurrentUserColumnCompletion(int caret) => FunctionArgument(caret, allowCount: false) switch
        {
            PredicateArgument.User => SqlCurrentUser.UserId,
            PredicateArgument.Teams => SqlCurrentUser.UserOrUserTeams,
            _ => SqlCurrentUser.None
        };

        private PredicateArgument FunctionArgument(int caret, bool allowCount)
        {
            var scan = new Parser(sql);
            var stack = new Stack<(PredicateArgument Function, bool Count)>();
            Token previous = default;
            while (scan.current.Kind != Kind.End && scan.current.Offset < caret)
            {
                if (scan.Is("("))
                    stack.Push((PredicateFunction(previous), false));
                else if (scan.Is(")") && stack.Count != 0)
                    stack.Pop();
                else if (scan.Is(",") && stack.Count != 0)
                {
                    var top = stack.Pop();
                    stack.Push((top.Function, true));
                }
                previous = scan.current;
                scan.Advance();
            }
            return stack.Count != 0 && (allowCount || !stack.Peek().Count) ? stack.Peek().Function : PredicateArgument.None;
        }

        internal int? FindPredicateCompletionStart(int caret)
        {
            int start = caret;
            while (start > 0 && IsIdentifierPart(sql[start - 1])) start--;
            var prefix = sql.AsSpan(start, caret - start);
            if (!"IS_TODAY".AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                !"NOT".AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                !"IS_YESTERDAY".AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                !"IN_LAST_DAYS".AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                !"IN_NEXT_DAYS".AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                !"IN_LAST_HOURS".AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                !"IN_NEXT_HOURS".AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                !"IS_DESCENDANT_OF".AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                !"IS_SELF_OR_DESCENDANT_OF".AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                !"CONTAINS_CHOICES".AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                !"NOT_CONTAINS_CHOICES".AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                !"IS_THIS_FISCAL_YEAR".AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                !"IS_THIS_FISCAL_PERIOD".AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                !"IN_FISCAL_PERIOD_AND_YEAR".AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                !"IS_CURRENT_USER".AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                !"IS_CURRENT_USER_OR_TEAM".AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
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
                text.Equals("NOT".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                text.SequenceEqual("(".AsSpan()) && PredicateFunction(before) == PredicateArgument.None &&
                    !sql.AsSpan(before.Offset, before.Length).Equals("IN".AsSpan(), StringComparison.OrdinalIgnoreCase)
                ? start : null;
        }

        private PredicateArgument PredicateFunction(Token token)
        {
            var name = sql.AsSpan(token.Offset, token.Length);
            if (name.Equals("IS_CURRENT_USER".AsSpan(), StringComparison.OrdinalIgnoreCase)) return PredicateArgument.User;
            if (name.Equals("IS_CURRENT_USER_OR_TEAM".AsSpan(), StringComparison.OrdinalIgnoreCase)) return PredicateArgument.Teams;
            if (name.Equals("IS_DESCENDANT_OF".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                name.Equals("IS_SELF_OR_DESCENDANT_OF".AsSpan(), StringComparison.OrdinalIgnoreCase)) return PredicateArgument.Hierarchy;
            if (name.Equals("CONTAINS_CHOICES".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                name.Equals("NOT_CONTAINS_CHOICES".AsSpan(), StringComparison.OrdinalIgnoreCase)) return PredicateArgument.MultiChoice;
            return name.Equals("IS_TODAY".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                name.Equals("IS_YESTERDAY".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                name.Equals("IN_LAST_DAYS".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                name.Equals("IN_NEXT_DAYS".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                name.Equals("IN_LAST_HOURS".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                name.Equals("IN_NEXT_HOURS".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                name.Equals("IS_THIS_FISCAL_YEAR".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                name.Equals("IS_THIS_FISCAL_PERIOD".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                name.Equals("IN_FISCAL_PERIOD_AND_YEAR".AsSpan(), StringComparison.OrdinalIgnoreCase) ? PredicateArgument.Date : PredicateArgument.None;
        }

        internal (string Table, string Column, int Start, int End)? FindMultiChoiceCompletion(int caret)
        {
            var scope = FindExistenceScope(caret);
            var from = scope?.From ?? FindFrom();
            if (from is null || caret <= from.Value.Table.Offset) return null;
            int filterStart = scope?.WhereOffset ?? from.Value.Table.Offset;
            while (current.Kind != Kind.End && current.Offset < caret)
            {
                if (current.Offset < filterStart || !Is("CONTAINS_CHOICES") && !Is("NOT_CONTAINS_CHOICES"))
                {
                    Advance();
                    continue;
                }
                Advance();
                if (!Take("(")) continue;
                var column = ReadColumn();
                while (Is(","))
                {
                    int start = current.Offset + current.Length;
                    Advance();
                    if (caret < start) return null;
                    bool partial = (current.Kind == Kind.Number || current.Kind == Kind.Word && !IsKeyword(CurrentText)) &&
                        caret >= current.Offset && caret <= current.Offset + current.Length;
                    if (partial || caret <= current.Offset && OnlyWhitespace(start, caret) &&
                        current.Kind is not (Kind.String or Kind.Parameter))
                    {
                        var qualifier = column.Qualifier?.Text;
                        var table = qualifier is null ? (from.Value.Joined.Length == 0 ? from.Value.Table.Text : null)
                            : from.Value.FindTable(qualifier.AsSpan());
                        return table is null ? null : partial ? (table, column.Name.Text, current.Offset, current.Offset + current.Length)
                            : (table, column.Name.Text, caret, caret);
                    }
                    if (current.Kind is not (Kind.Number or Kind.Parameter) || current.Offset + current.Length >= caret)
                        return null;
                    Advance();
                }
            }
            return null;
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

            SqlWindow? window = null;
            if (Is("OFFSET"))
            {
                var offsetPosition = current.Offset;
                Advance();
                if (sort is null) throw new DataverseSqlException("OFFSET requires ORDER BY.", offsetPosition);
                if (limit.HasValue) throw new DataverseSqlException("TOP cannot be combined with OFFSET/FETCH.", offsetPosition);
                if (distinct || joins is { Count: > 0 } || groups is not null ||
                    columns.Any(column => column.Aggregate != SqlAggregateKind.None) || having is not null)
                    throw new DataverseSqlException("OFFSET/FETCH supports only single-table queries without DISTINCT, grouping, or aggregates.", offsetPosition);
                int offset = ReadWindowNumber("OFFSET requires a nonnegative integer no larger than 2147483647.", allowZero: true);
                ExpectRow();
                Expect("FETCH");
                Expect("NEXT");
                int count = ReadWindowNumber("FETCH NEXT requires a positive integer no larger than 2147483647.", allowZero: false);
                ExpectRow();
                Expect("ONLY");
                window = new(offset, count);
            }
            else if (Is("FETCH"))
                throw Error("FETCH NEXT requires an OFFSET clause.");

            Take(";");
            if (current.Kind != Kind.End)
                throw Error("This SQL clause is outside the supported SELECT subset.");
            return new(table, alias, limit, columns, predicates ?? (IReadOnlyList<SqlPredicate>)Array.Empty<SqlPredicate>(),
                sort ?? (IReadOnlyList<SqlSort>)Array.Empty<SqlSort>(), joins?.ToArray() ?? [], groups, filter, having,
                existences?.ToArray() ?? [], distinct, window);
        }

        private int ReadWindowNumber(string message, bool allowZero)
        {
            if (current.Kind != Kind.Number || CurrentText.Length == 0) throw Error(message);
            int value = 0;
            foreach (char digit in CurrentText)
            {
                if (!IsDigit(digit) || value > (int.MaxValue - (digit - '0')) / 10) throw Error(message);
                value = value * 10 + digit - '0';
            }
            if (!allowZero && value == 0) throw Error(message);
            Advance();
            return value;
        }

        private void ExpectRow()
        {
            if (!Take("ROW") && !Take("ROWS")) throw Error("Expected ROW or ROWS.");
        }

        private SqlProjection ReadProjection()
        {
            if (TryReadAggregate(out var column, out var function))
            {
                Expect("AS");
                return new(column, ReadAlias(), function);
            }
            if (Is("*"))
            {
                var star = new SqlName("*", current.Offset);
                Advance();
                return new(new(star, null), null, IsWildcard: true);
            }
            var first = ReadName();
            if (!Take(".")) return new(new(first, null), Take("AS") ? ReadAlias() : null);
            if (Is("*"))
            {
                var star = new SqlName("*", current.Offset);
                Advance();
                return new(new(star, first), null, IsWildcard: true);
            }
            var name = new SqlColumn(ReadName(), first);
            return new(name, Take("AS") ? ReadAlias() : null);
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
                projection = columns.Find(candidate => candidate.Aggregate != SqlAggregateKind.None &&
                    string.Equals(candidate.OutputName.Text, name.Text, StringComparison.OrdinalIgnoreCase));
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
        private SqlName ReadAlias() => new(IdentifierAt(out var offset, preserveCase: true), offset);

        private SqlColumn ReadColumn()
        {
            var name = ReadName();
            return Take(".") ? new(ReadName(), name) : new(name, null);
        }

        private SqlFilterTerm ReadOr(List<SqlPredicate> predicates, List<SqlExists>? existences, int depth, bool negated = false)
        {
            var first = ReadAnd(predicates, existences, depth, negated);
            if (!Take("OR")) return first;
            var terms = new List<SqlFilterTerm> { first };
            do terms.Add(ReadAnd(predicates, existences, depth, negated));
            while (Take("OR"));
            return new(0, new(!negated, terms));
        }

        private SqlFilterTerm ReadAnd(List<SqlPredicate> predicates, List<SqlExists>? existences, int depth, bool negated)
        {
            var first = ReadTerm(predicates, existences, depth, negated);
            if (!Take("AND")) return first;
            var terms = new List<SqlFilterTerm> { first };
            do terms.Add(ReadTerm(predicates, existences, depth, negated));
            while (Take("AND"));
            return new(0, new(negated, terms));
        }

        private SqlFilterTerm ReadTerm(List<SqlPredicate> predicates, List<SqlExists>? existences, int depth, bool negated)
        {
            bool sawNot = false;
            while (Take("NOT"))
            {
                if (++depth > 64) throw Error("WHERE supports up to 64 nested groups or NOT operators.");
                sawNot = true;
                negated = !negated;
            }
            if (Take("("))
            {
                if (depth >= 64) throw Error("WHERE supports up to 64 nested groups.");
                if (sawNot && current.Kind == Kind.End) throw Error("Expected a predicate after NOT (.");
                var group = ReadOr(predicates, existences, depth + 1, negated);
                Expect(")");
                return group;
            }
            if (Take("EXISTS"))
            {
                if (existences is null) throw Error("Nested EXISTS predicates are not supported.");
                var exists = ReadExists(negated);
                int existenceIndex = existences.Count;
                existences.Add(exists);
                return new(0, ExistsIndex: existenceIndex);
            }
            if (sawNot && (current.Kind == Kind.End || Is(")") || Is("AND") || Is("OR")))
                throw Error("Expected a predicate or '(' after NOT.");
            int index = predicates.Count;
            var predicate = ReadPredicate(out var upperBound);
            if (negated)
            {
                predicate = Invert(predicate);
                if (upperBound is { } bound) upperBound = Invert(bound);
            }
            predicates.Add(predicate);
            SqlFilterTerm term = new(index);
            if (upperBound is { } upper)
            {
                predicates.Add(upper);
                term = new(0, new(predicate.Operator == "lt", [new(index), new(index + 1)]));
            }
            if (predicate.Operator is "null" or "not-null" ||
                !negated && predicate.Operator is not ("ne" or "not-in" or "not-like")) return term;
            var guarded = new List<SqlFilterTerm> { term };
            predicates.Add(new(predicate.Column, "not-null"));
            guarded.Add(new(predicates.Count - 1));
            if (predicate.ColumnOperand is { } other)
            {
                predicates.Add(new(other, "not-null"));
                guarded.Add(new(predicates.Count - 1));
            }
            return new(0, new(false, guarded));
        }

        private static SqlPredicate Invert(SqlPredicate predicate)
        {
            var inverse = predicate.Operator switch
            {
                "eq" => "ne", "ne" => "eq", "gt" => "le", "ge" => "lt",
                "lt" => "ge", "le" => "gt", "null" => "not-null", "not-null" => "null",
                "in" => "not-in", "not-in" => "in", "like" => "not-like", "not-like" => "like",
                _ => null
            };
            if (inverse is null)
                throw new DataverseSqlException("NOT is not supported for this Dataverse-specific predicate.", predicate.Column.Name.Offset);
            return predicate with { Operator = inverse };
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
            bool notContainsChoices = Is("NOT_CONTAINS_CHOICES");
            if (notContainsChoices || Is("CONTAINS_CHOICES"))
            {
                Advance();
                Expect("(");
                var choiceColumn = ReadColumn();
                var values = new List<SqlOperand>();
                do
                {
                    Expect(",");
                    if (current.Kind is not (Kind.Number or Kind.Parameter))
                        throw Error("Choice values must be integer literals or named parameters.");
                    var value = ReadOperand();
                    if (value.Parameter is null && !int.TryParse(value.Text,
                        System.Globalization.NumberStyles.AllowLeadingSign,
                        System.Globalization.CultureInfo.InvariantCulture, out _))
                        throw new DataverseSqlException("Choice values must be signed 32-bit integers.", value.Offset);
                    values.Add(value);
                } while (Is(","));
                Expect(")");
                return new(choiceColumn, notContainsChoices ? "not-contain-values" : "contain-values", List: values.ToArray());
            }
            bool includeSelf = Is("IS_SELF_OR_DESCENDANT_OF");
            if (includeSelf || Is("IS_DESCENDANT_OF"))
            {
                Advance();
                Expect("(");
                var key = ReadColumn();
                Expect(",");
                if (current.Kind is not (Kind.String or Kind.Parameter))
                    throw Error("A hierarchy predicate requires a quoted root GUID or named parameter.");
                var root = ReadOperand();
                if (root.Parameter is null && !Guid.TryParse(root.Text, out _))
                    throw new DataverseSqlException("A hierarchy predicate requires a valid root GUID.", root.Offset);
                Expect(")");
                return new(key, includeSelf ? "eq-or-under" : "under", root);
            }
            var currentUser = Is("IS_CURRENT_USER") ? SqlCurrentUser.UserId :
                Is("IS_CURRENT_USER_OR_TEAM") ? SqlCurrentUser.UserOrUserTeams : SqlCurrentUser.None;
            if (currentUser != SqlCurrentUser.None)
            {
                var name = currentUser == SqlCurrentUser.UserId ? "IS_CURRENT_USER" : "IS_CURRENT_USER_OR_TEAM";
                Advance();
                Expect("(");
                if (current.Kind is not (Kind.Word or Kind.Identifier))
                    throw Error($"{name} requires exactly one column argument.");
                var userColumn = ReadColumn();
                if (!Take(")"))
                    throw Error($"{name} requires exactly one column argument and a closing ')'.");
                return new(userColumn, currentUser == SqlCurrentUser.UserId ? "eq-userid" : "eq-useroruserteams",
                    CurrentUser: currentUser);
            }
            var relative = Is("IS_TODAY") ? SqlRelativeDate.Today :
                Is("IS_YESTERDAY") ? SqlRelativeDate.Yesterday :
                Is("IN_LAST_DAYS") ? SqlRelativeDate.LastXDays :
                Is("IN_NEXT_DAYS") ? SqlRelativeDate.NextXDays :
                Is("IN_LAST_HOURS") ? SqlRelativeDate.LastXHours :
                Is("IN_NEXT_HOURS") ? SqlRelativeDate.NextXHours :
                Is("IS_THIS_FISCAL_YEAR") ? SqlRelativeDate.ThisFiscalYear :
                Is("IS_THIS_FISCAL_PERIOD") ? SqlRelativeDate.ThisFiscalPeriod :
                Is("IN_FISCAL_PERIOD_AND_YEAR") ? SqlRelativeDate.FiscalPeriodAndYear : SqlRelativeDate.None;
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
                    SqlRelativeDate.NextXDays => "next-x-days",
                    SqlRelativeDate.LastXHours => "last-x-hours",
                    SqlRelativeDate.NextXHours => "next-x-hours",
                    SqlRelativeDate.ThisFiscalYear => "this-fiscal-year",
                    SqlRelativeDate.ThisFiscalPeriod => "this-fiscal-period",
                    _ => "in-fiscal-period-and-year"
                };
                SqlOperand count = default;
                SqlOperand[]? fiscalValues = null;
                if (relative is SqlRelativeDate.LastXDays or SqlRelativeDate.NextXDays or SqlRelativeDate.LastXHours or SqlRelativeDate.NextXHours)
                {
                    var unit = relative is SqlRelativeDate.LastXHours or SqlRelativeDate.NextXHours ? "hour" : "day";
                    Expect(",");
                    if (current.Kind is not (Kind.Number or Kind.Parameter))
                        throw Error($"The {unit} count must be an integer literal or named parameter.");
                    count = ReadOperand();
                    if (count.Parameter is null && !long.TryParse(count.Text,
                        System.Globalization.NumberStyles.AllowLeadingSign,
                        System.Globalization.CultureInfo.InvariantCulture, out _))
                        throw new DataverseSqlException($"The {unit} count must be a signed 64-bit integer.", count.Offset);
                }
                if (relative == SqlRelativeDate.FiscalPeriodAndYear)
                {
                    fiscalValues = new SqlOperand[2];
                    for (int i = 0; i < fiscalValues.Length; i++)
                    {
                        Expect(",");
                        if (current.Kind is not (Kind.Number or Kind.Parameter))
                            throw Error("The fiscal period and year must be integer literals or named parameters.");
                        var value = ReadOperand();
                        if (value.Parameter is null && !long.TryParse(value.Text,
                            System.Globalization.NumberStyles.AllowLeadingSign,
                            System.Globalization.CultureInfo.InvariantCulture, out _))
                            throw new DataverseSqlException("The fiscal period and year must be signed 64-bit integers.", value.Offset);
                        fiscalValues[i] = value;
                    }
                }
                Expect(")");
                return new(dateColumn, relativeOperation, count, List: fiscalValues, RelativeDate: relative);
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

        private string IdentifierAt(out int offset, bool preserveCase = false)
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
            return preserveCase ? text : text.ToLowerInvariant();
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
