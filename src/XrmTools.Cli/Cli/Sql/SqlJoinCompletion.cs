namespace XrmTools.Cli.Sql;

using XrmTools.Environments;
using XrmTools.Sql;
using static XrmTools.Cli.FetchXml.FetchXmlLanguageServer;
using Range = XrmTools.Cli.FetchXml.FetchXmlLanguageServer.Range;

internal sealed record SqlJoinCompletion(SqlSelect Query, int End, TextEdit[]? Qualifications)
{
    internal static SqlJoinCompletion? Find(string text, int caret, int joinOffset)
    {
        var end = caret;
        while (end < text.Length && SqlTextPosition.IsNameCharacter(text[end])) end++;
        var rest = text.AsSpan(end).TrimStart();
        if (!rest.IsEmpty && rest[0] != ';')
        {
            var length = 0;
            while (length < rest.Length && SqlTextPosition.IsNameCharacter(rest[length])) length++;
            if (!rest[..length].Equals("WHERE", StringComparison.OrdinalIgnoreCase) &&
                !rest[..length].Equals("ORDER", StringComparison.OrdinalIgnoreCase)) return null;
        }

        SqlSelect query;
        try { query = DataverseSqlCompiler.Parse(text[..joinOffset]); }
        catch (DataverseSqlException) { return null; }
        if (query.IsAggregate || query.Columns.Any(projection => projection.IsWildcard) || query.Joins.Length >= DataverseSqlCompiler.MaxJoins) return null;
        if (query.Joins.Length != 0) return new(query, end, null);

        if (!rest.IsEmpty)
        {
            // Keep the original offsets for projection, filter and sort edits.
            try { query = DataverseSqlCompiler.Parse(text[..joinOffset] + new string(' ', end - joinOffset) + text[end..]); }
            catch (DataverseSqlException) { return null; }
        }
        var qualifier = $"[{(query.Alias ?? query.Table).Text}].";
        var qualifications = query.Columns.Select(projection => projection.Column)
            .Concat(query.Predicates.Select(predicate => predicate.Column)).Concat(query.Sort.Select(sort => sort.Column))
            .Where(column => column.Qualifier is null).Select(column => At(column.Name.Offset)).ToArray();
        return new(query, end, qualifications.Length == 0 ? null : qualifications);

        TextEdit At(int offset)
        {
            var position = SqlTextPosition.PositionAt(text, offset);
            return new(new(position, position), qualifier);
        }
    }

    internal CompletionItem[] Complete(string text, int caret, int start, SqlCompletionLabel[] tables,
        SqlSource[] parents, DataverseTableMetadata?[] metadata, CancellationToken token)
    {
        var related = new Dictionary<string, List<(string Parent, SqlRelationship Relationship)>>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < parents.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (metadata[i] is not { } table) continue;
            var parent = parents[i];
            foreach (var relationship in SqlExplorerDrop.Relationships(parent.Table.Text, table))
            {
                if (!related.TryGetValue(relationship.Table, out var matches)) related.Add(relationship.Table, matches = []);
                matches.Add((parent.Qualifier.Text, relationship));
            }
        }

        var range = new Range(SqlTextPosition.PositionAt(text, start), SqlTextPosition.PositionAt(text, End));
        var prefix = text.AsSpan(start, caret - start);
        var result = new List<CompletionItem>();
        var fallback = new List<CompletionItem>();
        foreach (var table in tables)
        {
            token.ThrowIfCancellationRequested();
            if (!DataverseEditorMetadata.MatchesName(table.Label, prefix)) continue;
            if (!related.TryGetValue(table.Label, out var matches))
            {
                fallback.Add(new(table.Label, table.Kind, new(range, table.Label), table.Detail, "1" + table.Label, table.Data));
                continue;
            }
            var choices = matches.DistinctBy(match => (match.Parent, match.Relationship.From, match.Relationship.To))
                .OrderBy(match => match.Parent, StringComparer.OrdinalIgnoreCase)
                .ThenBy(match => match.Relationship.SchemaName, StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var (parent, relationship) in choices)
            {
                var detail = $"{relationship.SchemaName ?? relationship.Table} ({parent}.{relationship.To} = {table.Label}.{relationship.From})";
                var label = choices.Length == 1 ? table.Label : $"{table.Label} via {parent}.{relationship.To} = {relationship.From}";
                var insertion = SqlExplorerDrop.FormatJoinSource(Query, parent, table.Label, relationship.From, relationship.To);
                result.Add(new(label, table.Kind, new(range, insertion), detail, "0" + label, table.Data, table.Label, Qualifications));
            }
        }
        result.AddRange(fallback);
        return result.ToArray();
    }
}
