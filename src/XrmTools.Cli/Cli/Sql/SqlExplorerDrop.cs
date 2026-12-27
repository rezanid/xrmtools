namespace XrmTools.Cli.Sql;

using System.Text;
using System.Diagnostics.CodeAnalysis;
using XrmTools.Environments;
using XrmTools.Sql;

internal sealed record SqlDropRequest(string Text, int Offset, string Table, string? Column, string? PrimaryColumn,
    string? LinkedTable, string? From, string? To, string NewLine);
internal sealed record SqlDropEdit(int Start, int Length, string Text);
internal sealed record SqlDropChoice(string Label, SqlDropEdit Edit);
internal sealed record SqlDropResponse(SqlDropEdit? Edit = null, SqlDropChoice[]? Choices = null, string? Message = null);
internal readonly record struct SqlRelationship(string Table, string? SchemaName, string From, string To);

internal static class SqlExplorerDrop
{
    internal static SqlDropEdit? Plan(SqlDropRequest request)
    {
        var (text, offset, table, column, primary, linked, from, to, newLine) = request;
        if ((uint)offset > (uint)text.Length || !IsIdentifier(table)) return null;
        newLine = newLine is "\r\n" or "\r" ? newLine : "\n";

        if (linked is not null)
            return IsIdentifier(linked) && IsIdentifier(from) && IsIdentifier(to)
                ? PlanExplicitJoin(text, table, linked, from!, to!, newLine) : null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return CreateQuery(table, column ?? primary, newLine) is { } template
                ? new(0, text.Length, template) : null;
        }

        if (column is null)
            return DataverseSqlCompiler.FindTableCompletionStart(text[..offset]) is int start
                ? ReplaceName(start, Quote(table)) : null;

        if (!IsIdentifier(column)) return null;
        var analysis = DataverseSqlCompiler.Analyze(text);
        if (analysis.Query is { } query)
        {
            if (query.Columns.Count == 1 && query.Columns[0].IsWildcard && Matches(query.Table.Text, table))
                return new(query.Columns[0].Column.Name.Offset, 1, Quote(column!));
            return AddProjection(text, query, table, column!);
        }

        if (analysis is { From: { Joined.Length: 0 } source, Error.Offset: var errorOffset } &&
            Matches(source.Table.Text, table) && (uint)errorOffset < (uint)source.Table.Offset && text[errorOffset] == '*')
        {
            var wildcard = new SqlDropEdit(errorOffset, 1, Quote(column!));
            if (DataverseSqlCompiler.Analyze(text.Remove(errorOffset, 1).Insert(errorOffset, wildcard.Text)).Query is not null)
                return wildcard;
        }

        return DataverseSqlCompiler.FindColumnCompletion(text, offset) is { } slot && Matches(slot.Table, table)
            ? ReplaceName(slot.Start, Quote(column!)) : null;

        SqlDropEdit ReplaceName(int start, string value)
        {
            int end = offset;
            while (end < text.Length && SqlTextPosition.IsNameCharacter(text[end])) end++;
            return new(start, end - start, value);
        }
    }

    private static SqlDropEdit? AddProjection(string text, SqlSelect query, string table, string column)
    {
        if (query.IsAggregate || query.Columns.Any(projection => projection.IsWildcard)) return null;
        var root = query.Alias ?? query.Table;
        var joined = Array.Find(query.Joins, join => Matches(join.Source.Table.Text, table));
        SqlName? qualifier = Matches(query.Table.Text, table) ? root :
            joined.Source.Table.Text is not null ? joined.Source.Qualifier : null;
        if (qualifier is null || query.Columns.Any(projection => Matches(projection.OutputName.Text, column))) return null;

        var last = query.Columns[^1];
        var name = query.Joins.Length == 0 && last.Column.Qualifier is null
            ? Quote(column) : $"{Quote(qualifier.Value.Text)}.{Quote(column)}";
        return new(SqlTextPosition.NameEnd(text, last.Alias ?? last.Column.Name), 0, ", " + name);
    }

    internal static string? CreateQuery(string table, string? column, string newLine)
    {
        newLine = newLine is "\r\n" or "\r" ? newLine : "\n";
        return IsIdentifier(table) && IsIdentifier(column)
            ? $"SELECT {Quote(column!)}{newLine}FROM {Quote(table)}{newLine}" : null;
    }

    internal static SqlSelect? FindRelationshipTarget(SqlDropRequest request)
    {
        if (request.Column is not null || request.LinkedTable is not null || !IsIdentifier(request.Table)) return null;
        var query = DataverseSqlCompiler.Analyze(request.Text).Query;
        return CanAddJoin(query) && request.Offset >= query.Table.Offset &&
            request.Offset <= SqlTextPosition.NameEnd(request.Text, query.Alias ?? query.Table) ? query : null;
    }

    internal static SqlDropChoice[] PlanRelationships(SqlDropRequest request, SqlSelect query, DataverseTableMetadata metadata)
    {
        var parent = query.Table.Text;
        var linked = request.Table;
        var newLine = request.NewLine is "\r\n" or "\r" ? request.NewLine : "\n";
        return Relationships(parent, metadata).Where(relation => Matches(relation.Table, linked))
            .DistinctBy(relation => (relation.From, relation.To))
            .Select(relation => new SqlDropChoice($"{relation.SchemaName ?? linked} ({relation.From} = {relation.To})",
                Join(request.Text, query, linked, relation.From, relation.To, newLine)))
            .OrderBy(choice => choice.Label, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static IEnumerable<SqlRelationship> Relationships(string parent, DataverseTableMetadata metadata)
    {
        foreach (var relation in metadata.Relations)
        {
            if (relation.Kind == DataverseRelationshipKind.ManyToMany || !IsIdentifier(relation.ReferencedEntity) ||
                !IsIdentifier(relation.ReferencingEntity) || !IsIdentifier(relation.ReferencedAttribute) ||
                !IsIdentifier(relation.ReferencingAttribute)) continue;
            if (Matches(relation.ReferencedEntity, parent))
                yield return new(relation.ReferencingEntity!, relation.SchemaName, relation.ReferencingAttribute!, relation.ReferencedAttribute!);
            if (Matches(relation.ReferencingEntity, parent))
                yield return new(relation.ReferencedEntity!, relation.SchemaName, relation.ReferencedAttribute!, relation.ReferencingAttribute!);
        }
    }

    private static SqlDropEdit? PlanExplicitJoin(string text, string table, string linked, string from, string to, string newLine)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            var seed = CreateQuery(table, to, newLine)!;
            return new(0, text.Length, Join(seed, DataverseSqlCompiler.Parse(seed), linked, from, to, newLine).Text);
        }
        var query = DataverseSqlCompiler.Analyze(text).Query;
        if (!CanAddJoin(query)) return null;

        if (FindSource(query, table) is { } source)
            return source.IsLeft ? null : Join(text, query, linked, from, to, newLine, source.Qualifier);
        if (FindSource(query, linked) is { } reverse)
            return reverse.IsLeft ? null : Join(text, query, table, to, from, newLine, reverse.Qualifier);
        return null;
    }

    private static bool CanAddJoin([NotNullWhen(true)] SqlSelect? query) =>
        query is { IsAggregate: false, Joins.Length: < DataverseSqlCompiler.MaxJoins } &&
        !query.Columns.Any(projection => projection.IsWildcard);

    private static (SqlName Qualifier, bool IsLeft)? FindSource(SqlSelect query, string table)
    {
        (SqlName, bool)? result = null;
        for (int i = 0; i <= query.Joins.Length; i++)
        {
            var source = query.SourceAt(i);
            if (!Matches(source.Table.Text, table)) continue;
            if (result.HasValue) return null;
            result = (source.Qualifier, i > 0 && query.Joins[i - 1].IsLeft);
        }
        return result;
    }

    private static SqlDropEdit Join(string text, SqlSelect query, string linked, string from, string to, string newLine,
        SqlName? parent = null)
    {
        var root = query.Alias ?? query.Table;
        var qualifier = parent ?? root;
        var join = $"{newLine}INNER JOIN {FormatJoinSource(query, qualifier.Text, linked, from, to)}";
        if (query.Joins.Length != 0)
        {
            var last = query.Joins[^1];
            var lastColumn = last.ParentColumn.Offset > last.LinkedColumn.Offset ? last.ParentColumn : last.LinkedColumn;
            return new(SqlTextPosition.NameEnd(text, lastColumn), 0, join);
        }
        var edits = new List<(int Offset, string Text)> { (SqlTextPosition.NameEnd(text, root), join) };
        var prefix = Quote(root.Text) + ".";
        foreach (var column in query.Columns.Select(projection => projection.Column)
                     .Concat(query.Predicates.Select(predicate => predicate.Column)).Concat(query.Sort.Select(sort => sort.Column)))
        {
            if (column.Qualifier is null) edits.Add((column.Name.Offset, prefix));
        }
        edits.Sort(static (left, right) => left.Offset.CompareTo(right.Offset));
        var output = new StringBuilder(text.Length + join.Length);
        var offset = 0;
        foreach (var edit in edits)
        {
            output.Append(text.AsSpan(offset, edit.Offset - offset));
            output.Append(edit.Text);
            offset = edit.Offset;
        }
        output.Append(text.AsSpan(offset));
        return new(0, text.Length, output.ToString());
    }

    internal static string FormatJoinSource(SqlSelect query, string parent, string linked, string from, string to)
    {
        var related = linked;
        while (Matches(related, (query.Alias ?? query.Table).Text) || query.Joins.Any(join => Matches(related, join.Source.Qualifier.Text)))
            related = "related_" + related;
        return $"{Quote(linked)} AS {Quote(related)} ON {Quote(related)}.{Quote(from)} = {Quote(parent)}.{Quote(to)}";
    }

    private static bool IsIdentifier(string? value) => value is { Length: > 0 } &&
        (char.IsAsciiLetter(value[0]) || value[0] == '_') && value.All(SqlTextPosition.IsNameCharacter);

    private static bool Matches(string? left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static string Quote(string identifier) => $"[{identifier}]";
}
