namespace XrmTools.Cli;

using XrmTools.OData;
using static DataverseODataSchema;

internal static class ODataExplorerDropPlanner
{
    // Null delegates ordinary text insertion to the editor. An empty array keeps the query unchanged.
    public static ODataExplorerDropEdit[]? Plan(ODataExplorerDrop drop, DataverseODataSchema? schema, Uri? organization)
    {
        string text = drop.Target;
        if ((uint)drop.Offset > (uint)text.Length) return [];
        var syntax = ODataUrlSyntax.Parse(text);
        int end = FindQueryEnd(text);
        if (drop.Offset > end) return drop.Relationship is null && drop.KeyColumns is null ? null : [];
        if (drop.KeyColumns is { } keys)
            return DropKey(drop, syntax, keys, schema, organization);

        bool implicitSelect = drop.Column is not null && drop.UseImplicitSelect;
        var scope = FindScope(syntax.Query, drop.Offset, end, onNavigation: drop.Column is null || implicitSelect,
            includeNavigationEnd: implicitSelect || drop.Relationship is not null);
        var active = scope.Options.FirstOrDefault(option =>
            drop.Offset >= option.Name.Start && drop.Offset <= (option.Value?.End ?? option.Name.End));
        if (drop.Column is not null && active.Kind is not (ODataOptionKind.Select or ODataOptionKind.OrderBy or ODataOptionKind.Filter))
        {
            if (!implicitSelect) return null;
            active = scope.Options.FirstOrDefault(option => option.Kind == ODataOptionKind.Select);
        }
        if (syntax.Path.Count == 0) return drop.Relationship is null ? null : [];
        if (schema is null || organization is null ||
            !ODataServiceRoot.TryLocate(syntax, text, organization, out int root, out _) ||
            root >= syntax.Path.Count)
            return [];

        var binder = new ODataSchemaBinding(schema, text);
        if (binder.BindPath(syntax, root, syntax.Path.Count, out var resource) is not null ||
            binder.BindSegments(scope.Path, 0, scope.Path.Length, ref resource) is not null ||
            resource is not { } target || schema.GetShape(target.Type) is not { IsEntity: true } shape)
            return [];
        if (!schema.TryGetResource(drop.EntitySet, out var draggedTable)) return [];

        if (drop.Relationship is { } relationship)
            return DropRelationship(drop, relationship, syntax, root, scope, shape, draggedTable, binder, schema);

        if (drop.Column is null)
            return AddExpansion(text, scope, shape, draggedTable);

        if (active.Kind == ODataOptionKind.Filter)
            return AddFilterColumn(drop, syntax, root, active, shape, target, draggedTable, schema);
        if (!schema.IsAssignableTo(shape.Name, draggedTable.Type) ||
            FindWireColumn(shape, drop.Column) is not { } column ||
            (active.Kind == ODataOptionKind.OrderBy && !target.IsCollection))
            return [];

        if (active.Kind is not (ODataOptionKind.Select or ODataOptionKind.OrderBy))
            return [AddOption(text, scope, "$select", column)];
        return ContainsColumn(active, text, column) ? [] : [AppendToList(text, active, column)];
    }

    private static ODataExplorerDropEdit[] DropKey(ODataExplorerDrop drop, ODataUrlSyntax syntax, string[] keys,
        DataverseODataSchema? schema, Uri? organization)
    {
        string text = drop.Target;
        if (keys.Length == 0 || schema is null || organization is null ||
            schema.GetKeyShape(drop.EntitySet) is not { } shape ||
            !ODataServiceRoot.TryLocate(syntax, text, organization, out int root, out _) ||
            root >= syntax.Path.Count) return [];

        var segment = syntax.Path[^1];
        int end = segment.Arguments?.End ?? segment.Name.End;
        if (drop.Offset < segment.Name.Start || drop.Offset > end ||
            segment.ArgumentExpressions is { Length: > 0 }) return [];
        var following = new ODataUrlLexer(text, end).Next();
        if (following.Kind is not (ODataTokenKind.End or ODataTokenKind.Question or ODataTokenKind.Fragment)) return [];

        var name = segment.Name.Slice(text);
        if (root == syntax.Path.Count - 1)
        {
            if (!ODataUrlSyntax.TextEquals(name, drop.EntitySet)) return [];
        }
        else
        {
            var binder = new ODataSchemaBinding(schema, text);
            if (binder.BindPath(syntax, root, syntax.Path.Count - 1, out var parent) is not null ||
                parent is not { IsCollection: false } owner || schema.GetShape(owner.Type) is not { } parentShape ||
                !ODataSchemaBinding.TryFindNavigation(parentShape.NavigationProperties, name, out var nav) ||
                !nav.IsCollection || nav.TargetType != shape.Name) return [];
        }

        var assignments = new string[keys.Length];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < keys.Length; i++)
        {
            string key = keys[i];
            string wireName = DataverseAlternateKeys.WireName(shape, key);
            if (!seen.Add(wireName) || ODataSchemaBinding.FindColumn(shape.Columns, wireName) is not { } column)
                return [];
            string placeholder = "{{" + key + "}}";
            assignments[i] = wireName + "=" + (column.Type == "Edm.String" ? "'" + placeholder + "'" : placeholder);
        }

        string predicate = string.Join(",", assignments);
        if (segment.Arguments is not { } arguments)
            return [new(segment.Name.End, "(" + predicate + ")", "Alternate key")];
        var lexer = new ODataUrlLexer(text, arguments.Start);
        var open = lexer.Next();
        var close = lexer.Next();
        if (open.Kind != ODataTokenKind.Open || close.Kind != ODataTokenKind.Close) return [];
        return [new(open.Span.End, predicate, "Alternate key")];
    }

    private static ODataExplorerDropEdit[] DropRelationship(ODataExplorerDrop drop, ODataExplorerRelationship relationship,
        ODataUrlSyntax syntax, int root, DropScope scope, EntityShape shape, Resource source,
        ODataSchemaBinding binder, DataverseODataSchema schema)
    {
        int pathEnd = 0;
        if (drop.Navigate && !TryGetKeyedPathEnd(drop, syntax, root, binder, schema, out pathEnd))
            return [];

        var option = scope.Options.FirstOrDefault(item => item.Kind == ODataOptionKind.Expand);
        var edits = new List<ODataExplorerDropEdit>(2);
        if (schema.IsAssignableTo(shape.Name, source.Type))
            Add(relationship.NavigationProperty);
        if (relationship is { PartnerTable: { Length: > 0 } partner, PartnerNavigationProperty: { Length: > 0 } reverse } &&
            schema.IsAssignableTo(shape.Name, source.Type[..(source.Type.LastIndexOf('.') + 1)] + partner))
            Add(reverse);
        return edits.ToArray();

        void Add(string name)
        {
            if (edits.Exists(edit => edit.Label == name) ||
                !ODataSchemaBinding.TryFindNavigation(shape.NavigationProperties, name, out var navigation)) return;
            if (drop.Navigate)
            {
                edits.Add(new(pathEnd, "/" + navigation.Name, navigation.Name));
                return;
            }
            if (option.Projection is { } existing)
                foreach (var item in existing)
                    if (item.Path.Length > 0 && Matches(item.Path[0].Name, drop.Target, navigation.Name))
                    {
                        edits.Add(new(item.Path[0].Name.End, "", navigation.Name));
                        return;
                    }
            edits.Add(option.Kind == ODataOptionKind.Expand
                ? AppendToList(drop.Target, option, navigation.Name)
                : AddOption(drop.Target, scope, "$expand", navigation.Name));
        }
    }

    private static bool TryGetKeyedPathEnd(ODataExplorerDrop drop, ODataUrlSyntax syntax, int root,
        ODataSchemaBinding binder, DataverseODataSchema schema, out int end)
    {
        end = 0;
        var segment = syntax.Path[^1];
        if (segment is not { Arguments: { } key, ArgumentExpressions.Length: > 0 } ||
            drop.Offset < syntax.Path[root].Name.Start || drop.Offset > key.End)
            return false;
        var keyText = key.Slice(drop.Target);
        if (!keyText.EndsWith(")", StringComparison.Ordinal) && !keyText.EndsWith("%29", StringComparison.Ordinal))
            return false;
        var lexer = new ODataUrlLexer(drop.Target, key.End);
        if (lexer.Next().Kind is not (ODataTokenKind.End or ODataTokenKind.Question or ODataTokenKind.Fragment))
            return false;

        // Arguments on a function call aren't a row key.
        var name = segment.Name.Slice(drop.Target);
        bool keyed = root == syntax.Path.Count - 1
            ? schema.TryGetResource(name, out var resource) && resource.IsCollection
            : binder.BindPath(syntax, root, syntax.Path.Count - 1, out var parent) is null &&
                parent is { IsCollection: false } owner && schema.GetShape(owner.Type) is { } shape &&
                ODataSchemaBinding.TryFindNavigation(shape.NavigationProperties, name, out var nav) && nav.IsCollection;
        if (!keyed) return false;
        end = key.End;
        return true;
    }

    private static DropScope FindScope(IReadOnlyList<ODataQueryOption> query, int offset, int end,
        bool onNavigation, bool includeNavigationEnd)
    {
        foreach (var option in query)
        {
            if (option.Kind != ODataOptionKind.Expand || option.Projection is not { } projection) continue;
            foreach (var item in projection)
            {
                if (item.Path.Length == 0) continue;
                int nameEnd = item.Path[^1].Name.End;
                bool onName = onNavigation && item.Path[0].Name.Start <= offset &&
                    (offset < nameEnd || (includeNavigationEnd && offset == nameEnd));
                if (item.Group is { } group && (onName || group.Span.ContainsCaret(offset)))
                {
                    var nested = FindScope(group.Options, offset, group.Span.End, onNavigation, includeNavigationEnd);
                    return nested with { Path = [.. item.Path, .. nested.Path] };
                }
                if (onName && item.Group is null)
                    return new([], item.Path, item.Path[^1].Name.End, NeedsGroup: true);
            }
        }
        return new(query, [], end);
    }

    private static string? FindWireColumn(EntityShape shape, string logicalName) =>
        ODataSchemaBinding.FindColumn(shape.Columns, logicalName)?.Name ??
        ODataSchemaBinding.FindColumn(shape.Columns, "_" + logicalName + "_value")?.Name;

    private static ODataExplorerDropEdit[] AddFilterColumn(ODataExplorerDrop drop, ODataUrlSyntax syntax, int root,
        ODataQueryOption option, EntityShape shape, Resource target, Resource draggedTable, DataverseODataSchema schema)
    {
        if (!target.IsCollection) return [];
        if (option.Value is not { } value)
            return schema.IsAssignableTo(shape.Name, draggedTable.Type) && FindWireColumn(shape, drop.Column!) is { } name
                ? [new(option.Name.End, "=" + name, name)] : [];
        int offset = drop.Offset < value.Start && value.Slice(drop.Target).Trim().IsEmpty ? value.Start : drop.Offset;
        if (ODataFilterCompletion.Find(syntax, drop.Target, root, offset) is not { } filter)
            return [];

        string? column = null;
        filter.GetItems(schema, drop.Target, offset, observeMember: (owner, span) =>
        {
            if (span.Start == offset && span.End == offset && schema.IsAssignableTo(owner.Name, draggedTable.Type))
                column = FindWireColumn(owner, drop.Column!);
        });
        if (column is null) return [];
        var lexer = new ODataUrlLexer(drop.Target.AsSpan(0, offset), value.Start);
        var previous = default(ODataToken);
        for (var token = lexer.Next(); token.Kind != ODataTokenKind.End; token = lexer.Next()) previous = token;
        bool needsSpace = previous.Kind == ODataTokenKind.Word && previous.Span.End == offset;
        return [new(offset, needsSpace ? " " + column : column, column)];
    }

    private static bool ContainsColumn(ODataQueryOption option, string text, string name)
    {
        if (option.Projection is { } projection)
            return projection.Any(item => item.Path is [{ } segment] && Matches(segment.Name, text, name));
        return option.Expressions?.Any(item =>
        {
            var term = ODataOrderByCompletion.SortExpression(item, text);
            return term.Kind == ODataExpressionKind.Name && Matches(term.Head, text, name);
        }) == true;
    }

    private static ODataExplorerDropEdit[] AddExpansion(string text, DropScope scope, EntityShape shape,
        Resource draggedTable)
    {
        var option = scope.Options.FirstOrDefault(item => item.Kind == ODataOptionKind.Expand);
        return shape.NavigationProperties
            .Where(item => item.TargetType == draggedTable.Type &&
                !(option.Projection?.Any(existing => existing.Path.Length > 0 &&
                    Matches(existing.Path[0].Name, text, item.Name)) ?? false))
            .OrderBy(item => item.Name, StringComparer.Ordinal)
            .Select(item => option.Kind == ODataOptionKind.Expand
                ? AppendToList(text, option, item.Name)
                : AddOption(text, scope, "$expand", item.Name))
            .ToArray();
    }

    private static ODataExplorerDropEdit AddOption(string text, DropScope scope, string option, string name)
    {
        string value = option + "=" + name;
        if (scope.NeedsGroup) return new(scope.End, "(" + value + ")", name);
        bool nested = scope.Path.Length > 0;
        int end = scope.End;
        while (end > 0 && char.IsWhiteSpace(text[end - 1])) end--;
        string separator = scope.Options.Count == 0 ? (nested ? "" : "?") :
            scope.Options[^1].Name.Slice(text).Trim().IsEmpty ? "" : nested ? ";" : "&";
        return new(end, separator + value, name);
    }

    private static ODataExplorerDropEdit AppendToList(string text, ODataQueryOption option, string name)
    {
        if (option.Value is not { } value) return new(option.Name.End, "=" + name, name);
        var lexer = new ODataUrlLexer(text.AsSpan(0, value.End), value.Start);
        int offset = value.Start;
        var previous = ODataTokenKind.End;
        for (var token = lexer.Next(); token.Kind != ODataTokenKind.End; token = lexer.Next())
        {
            offset = token.Span.End;
            previous = token.Kind;
        }
        return new(offset, previous is ODataTokenKind.End or ODataTokenKind.Comma ? name : "," + name, name);
    }

    private static bool Matches(UrlSpan span, string text, string name) =>
        span.Slice(text).Equals(name, StringComparison.OrdinalIgnoreCase) ||
        (span.Slice(text).Contains('%') &&
            string.Equals(Uri.UnescapeDataString(span.Slice(text).ToString()), name, StringComparison.OrdinalIgnoreCase));

    private static int FindQueryEnd(string text)
    {
        var lexer = new ODataUrlLexer(text, 0);
        for (var token = lexer.Next(); ; token = lexer.Next())
            if (token.Kind is ODataTokenKind.End or ODataTokenKind.Fragment) return token.Span.Start;
    }

    private readonly record struct DropScope(IReadOnlyList<ODataQueryOption> Options, ODataPathSegment[] Path, int End,
        bool NeedsGroup = false);
}
