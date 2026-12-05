namespace XrmTools.Cli;

internal readonly record struct ODataCompletionContext(UrlSpan Replacement, string? EntitySet,
    bool Expand = false, ODataPathSegment[]? Expansion = null, ODataArgumentCompletion? Key = null,
    ODataOperationCompletion? Operation = null, bool HasArguments = false, ODataFilterCompletion? Filter = null,
    ODataOrderByCompletion? OrderBy = null, ODataProjectionItem[]? SelectedColumns = null)
{
    public const int Limit = 100;

    public QueryCompletion[] GetItems(DataverseODataSchema schema, string target, int offset,
        DataverseAlternateKeys? alternateKeys = null, string method = "GET")
    {
        var prefix = target.AsSpan(Replacement.Start, offset - Replacement.Start);
        if (Filter is { } filter)
            return filter.GetItems(schema, target, offset);
        if (OrderBy is { } orderBy)
            return orderBy.GetItems(schema, target, prefix, Replacement);
        if (Operation is { } operation)
            return operation.GetItems(schema, target, prefix, Replacement, method);
        if (Key is { } key && EntitySet is { } setName)
        {
            if (schema.GetKeyShape(setName) is { } shape)
                return key.GetKeyItems(shape, alternateKeys?.GetGroups(setName) ?? [], prefix);
            return ODataOperationCompletion.IsGet(method)
                ? ODataOperationCompletion.GetParameters(schema, setName, null, key, prefix) : [];
        }
        if (EntitySet is not null)
        {
            if (!schema.TryGetResource(EntitySet, out var root)) return [];
            DataverseODataSchema.Resource? resource = root;
            if (Expansion is { Length: > 0 } path &&
                new ODataSchemaBinding(schema, target).BindSegments(path, 0, path.Length, ref resource) is not null)
                return [];
            if (resource is not { } resolved || schema.GetShape(resolved.Type) is not { } projectionShape) return [];
            if (!Expand)
            {
                HashSet<string>? used = null;
                if (SelectedColumns is { Length: > 1 } columns)
                {
                    foreach (var column in columns)
                        if (column is { Group: null, Path: [{ Name: var name }] } && name != Replacement)
                            (used ??= new(StringComparer.OrdinalIgnoreCase)).Add(Uri.UnescapeDataString(name.Slice(target).ToString()));
                }
                return GetColumnItems(projectionShape.Columns, prefix, Replacement, used);
            }
            var navigations = new List<QueryCompletion>();
            foreach (var navigation in projectionShape.NavigationProperties)
            {
                if (navigation.Name.AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    var detail = navigation.IsCollection ? $"Collection({navigation.TargetType})" : navigation.TargetType;
                    navigations.Add(new(navigation.Name, detail, Replacement, navigation.Name, "navigation"));
                }
                if (navigations.Count == Limit) break;
            }
            return navigations.ToArray();
        }

        var items = new List<QueryCompletion>();
        var operations = ODataOperationCompletion.GetNames(schema, null, prefix, Replacement, method, HasArguments);
        int tableLimit = Limit - Math.Min(20, operations.Length);
        foreach (var name in schema.EntitySets)
        {
            if (name.AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                items.Add(new(name, "Dataverse entity set", Replacement, name, "table"));
            if (items.Count == tableLimit) break;
        }
        items.AddRange(operations.Take(Limit - items.Count));
        return items.ToArray();
    }

    public static QueryCompletion[] GetColumnItems(DataverseODataSchema.Column[] columns, ReadOnlySpan<char> prefix, UrlSpan replacement,
        HashSet<string>? used = null)
    {
        Span<int> matches = stackalloc int[Limit];
        int count = 0;
        for (int i = 0; i < columns.Length && count < matches.Length; i++)
            if (columns[i].Name.AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && used?.Contains(columns[i].Name) != true)
                matches[count++] = i;
        if (count == 0) return [];

        var items = new QueryCompletion[count];
        for (int i = 0; i < count; i++)
        {
            var column = columns[matches[i]];
            items[i] = new(column.Name, column.Type, replacement, column.Name, GetColumnSymbol(column));
        }
        return items;
    }

    private static string GetColumnSymbol(DataverseODataSchema.Column column) => column.Type switch
    {
        "Edm.String" => "text",
        "Edm.Boolean" => "boolean",
        "Edm.Date" or "Edm.DateTimeOffset" or "Edm.TimeOfDay" => "dateTime",
        "Edm.Byte" or "Edm.SByte" or "Edm.Int16" or "Edm.Int32" or "Edm.Int64" or "Edm.Decimal" or "Edm.Double" or "Edm.Single" => "number",
        "Edm.Guid" when column.Name.Length > "_value".Length && column.Name[0] == '_' &&
            column.Name.EndsWith("_value", StringComparison.Ordinal) => "lookup",
        _ => "column"
    };
}

internal static class ODataSemanticCompletion
{
    public static ODataCompletionContext? FindContext(ODataUrlSyntax syntax, string target, int offset, Uri organizationUrl,
        string method = "GET")
    {
        if (!ODataServiceRoot.TryLocate(syntax, target, organizationUrl, out int index, out int start) || offset < start)
            return null;
        if (syntax.Path.Count == index)
            return offset == start && syntax.Query.Count == 0 ? new(new(start, start), null) : null;

        var segment = syntax.Path[index];
        var name = segment.Name;
        if (!IsIdentifier(name.Slice(target))) return null;
        if (offset >= name.Start && offset <= name.End)
            return new(name, null, HasArguments: segment.Arguments.HasValue);
        if (ODataArgumentCompletion.Find(target, offset, segment) is { } key)
            return new(key.Replacement, name.Slice(target).ToString(), Key: key);
        if (ODataOperationCompletion.IsGet(method) &&
            ODataOperationCompletion.FindValue(syntax, target, offset, index, index) is { } operationValue)
            return operationValue;
        if (ODataOperationCompletion.SupportsMethod(method) &&
            ODataOperationCompletion.FindBound(syntax, target, offset, index) is { } operation)
            return operation;
        if (ODataFilterCompletion.Find(syntax, target, index, offset) is { } filter)
            return new(new(offset, offset), null, Filter: filter);
        if (ODataOrderByCompletion.Find(syntax, target, index, offset) is { } orderBy)
            return orderBy;
        if (syntax.Path.Count != index + 1) return null;
        return FindProjection(target, syntax.Query, offset, name.Slice(target).ToString(), []);
    }

    private static ODataCompletionContext? FindProjection(string target, IReadOnlyList<ODataQueryOption> options,
        int offset, string entity, ODataPathSegment[] expansion)
    {
        foreach (var option in options)
        {
            if (option.Value is not { } value || !value.ContainsCaret(offset) || option.Projection is not { } projection) continue;
            if (option.Kind == ODataOptionKind.Select && FindColumn(target, projection, offset) is { } column)
                return new(column, entity, Expansion: expansion, SelectedColumns: projection);
            if (option.Kind != ODataOptionKind.Expand) continue;
            foreach (var item in projection)
            {
                if (!item.Span.ContainsCaret(offset)) continue;
                if (GetSimpleName(item, target, offset) is { } navigation)
                    return new(navigation, entity, Expand: true, Expansion: expansion);
                if (item.Path.Length == 0 || item.Group is not { } group || !group.Span.ContainsCaret(offset)) continue;
                var terminal = item.Path[^1].Name.Slice(target);
                if (ODataUrlSyntax.TextEquals(terminal, "$ref") || ODataUrlSyntax.TextEquals(terminal, "$count")) return null;
                return FindProjection(target, group.Options, offset, entity, [.. expansion, .. item.Path]);
            }
        }
        return null;
    }

    private static UrlSpan? FindColumn(string target, ODataProjectionItem[] list, int offset)
    {
        foreach (var entry in list)
            if (entry.Span.ContainsCaret(offset) && entry.Group is null)
                return GetSimpleName(entry, target, offset);
        return null;
    }

    private static UrlSpan? GetSimpleName(ODataProjectionItem item, string target, int offset)
    {
        if (item.Path.Length == 0 && item.Group is null && item.Span.Slice(target).Trim().IsEmpty)
            return new(offset, offset);
        if (item.Path.Length != 1) return null;
        var name = item.Path[0].Name;
        return name.ContainsCaret(offset) && IsIdentifier(name.Slice(target)) ? name : null;
    }

    private static bool IsIdentifier(ReadOnlySpan<char> value)
    {
        foreach (char character in value)
            if (!IsIdentifierCharacter(character))
                return false;
        return true;
    }

    private static bool IsIdentifierCharacter(char character) => char.IsAsciiLetterOrDigit(character) || character == '_';
}
