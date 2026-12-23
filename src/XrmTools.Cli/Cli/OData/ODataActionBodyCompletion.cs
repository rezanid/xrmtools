using System.Text.Json;
using static XrmTools.Runtime.Metadata.DataverseODataSchema;

namespace XrmTools.Cli;

internal readonly record struct ODataActionBodyCompletion(UrlSpan Replacement, string Prefix, bool HasColon, bool Quoted,
    string[] UsedNames, ODataActionBodyCompletion.Step[]? Path = null, bool IsValue = false, string? DeclaredType = null,
    string[]? RootNames = null)
{
    public static ODataActionBodyCompletion? Find(string body, int caret)
    {
        int index = SkipWhitespace(body, 0);
        if (index >= body.Length || body[index] != '{' || caret <= index) return null;
        return FindObject(body, caret, index, 0);
    }

    private static ODataActionBodyCompletion? FindObject(string body, int caret, int index, int depth)
    {
        if (depth >= 64) return null;

        UrlSpan? replacement = null;
        string prefix = "";
        bool hasColon = false;
        bool quoted = false;
        var used = new List<string>();
        string? declaredType = null;
        string? nestedName = null;
        ODataActionBodyCompletion? nested = null;
        while (true)
        {
            int slotStart = index + 1;
            index = SkipWhitespace(body, slotStart);
            if (index == body.Length || body[index] == '}')
            {
                if (replacement is null && caret >= slotStart && caret <= index) replacement = new(caret, caret);
                break;
            }

            int start = index;
            bool isQuoted = body[index] == '"';
            int end = isQuoted ? ReadString(body, index) : ReadBareName(body, index);
            if (start == end) break;
            int colon = SkipWhitespace(body, end);
            bool followedByColon = colon < body.Length && body[colon] == ':';
            if (caret >= start && caret <= end)
            {
                replacement = new(start, end);
                quoted = isQuoted;
                hasColon = followedByColon;
                int prefixStart = start + (isQuoted && caret > start ? 1 : 0);
                int prefixEnd = isQuoted && caret == end && end > start + 1 && body[end - 1] == '"' ? end - 1 : caret;
                prefix = body[prefixStart..prefixEnd];
            }
            if (!followedByColon) break;
            index = ReadValue(body, colon + 1);
            string? name = isQuoted ? DecodeString(body[start..end]) : body[start..end];
            if (name is not null)
            {
                if (replacement is null || replacement.Value.Start != start) used.Add(name);
                int valueStart = SkipWhitespace(body, colon + 1);
                if (name == "@odata.type" && valueStart < index)
                    declaredType = DecodeString(body[valueStart..index]);
                if (caret > colon && caret <= index)
                {
                    nested = FindValue(body, caret, colon + 1, index, depth + 1);
                    nestedName = name;
                }
            }
            if (index == body.Length || body[index] != ',') break;
        }
        if (nested is { } child)
            return child with { Path = [new(nestedName, declaredType), .. child.Path ?? []], RootNames = used.ToArray() };
        return replacement is { } span ? new(span, prefix, hasColon, quoted, used.ToArray(), DeclaredType: declaredType) : null;
    }

    private static ODataActionBodyCompletion? FindValue(string body, int caret, int start, int end, int depth)
    {
        if (depth >= 64) return null;
        start = SkipWhitespace(body, start);
        if (start < end && body[start] is '{' or '[' && caret <= start) return null;
        if (caret > start && start < end && body[start] == '{')
            return FindObject(body, caret, start, depth + 1);
        if (caret > start && start < end && body[start] == '[')
        {
            int itemStart = start + 1;
            while (itemStart <= caret && itemStart <= end)
            {
                int itemEnd = ReadValue(body, itemStart, ']');
                if (caret <= itemEnd)
                {
                    var item = FindValue(body, caret, itemStart, itemEnd, depth + 1);
                    return item is { } match ? match with { Path = [new(null, null), .. match.Path ?? []] } : null;
                }
                if (itemEnd >= end || body[itemEnd] != ',') break;
                itemStart = itemEnd + 1;
            }
            return null;
        }
        while (end > start && char.IsWhiteSpace(body[end - 1])) end--;
        if (end > start && caret > end) return null;
        if (start < end && body.AsSpan(start).StartsWith("{{")) return null;
        var replacement = caret < start ? new UrlSpan(caret, end) : new(start, Math.Max(end, caret));
        string prefix = caret <= start ? "" : body[start..Math.Min(caret, end)];
        return new(replacement, prefix, false, false, [], IsValue: true);
    }

    public QueryCompletion[] GetItems(DataverseODataSchema schema, ODataUrlSyntax syntax, string target, int rootIndex)
    {
        int index = syntax.Path.Count - 1;
        if (index < rootIndex || syntax.Path[index].Arguments.HasValue ||
            !ODataParameterValues.TryReceiver(schema, syntax, target, rootIndex, index, out var receiver)) return [];

        string name = syntax.Path[index].Name.Slice(target).ToString();
        if (Path is not { Length: > 0 } path)
            return PropertyItems(ODataOperationCompletion.FindParameters(schema, name, receiver, UsedNames, Prefix, function: false));

        var rootNames = RootNames ?? [];
        var types = ODataParameterValues.Signatures(schema, name, receiver, function: false)
            .Where(operation => ODataParameterValues.AcceptsNames(operation, rootNames))
            .SelectMany(operation => operation.Parameters)
            .Where(parameter => parameter.Name == path[0].Name)
            .Select(parameter => parameter.Type);
        bool typeValue = IsValue && path.Length > 1 && path[^1].Name == "@odata.type";
        int end = typeValue ? path.Length - 1 : path.Length;
        for (int i = 1; i < end; i++)
        {
            var step = path[i];
            types = types.Select(type => ChildType(schema, type, step)).OfType<string>();
        }
        if (typeValue) return TypeItems(schema, types);
        if (IsValue)
            return ODataParameterValues.Complete(schema, types, Prefix, Replacement, json: true);
        var declared = DeclaredType;
        var properties = types.Select(type => ODataParameterValues.ResolveShape(schema, type, declared))
            .OfType<EntityShape>().SelectMany(BodyProperties);
        return PropertyItems(properties);
    }

    private static IEnumerable<Parameter> BodyProperties(EntityShape shape)
    {
        if (shape.IsEntity) yield return new("@odata.type", "Dataverse entity type");
        foreach (var column in shape.Columns) yield return new(column.Name, column.Type);
    }

    private QueryCompletion[] TypeItems(DataverseODataSchema schema, IEnumerable<string> types)
    {
        string prefix = Prefix.Trim('"');
        bool hash = prefix.StartsWith('#');
        if (hash) prefix = prefix[1..];
        string filterStart = Prefix.StartsWith('"') ? "\"" : "";
        string filterEnd = Prefix.Length > 1 && Prefix.EndsWith('"') ? "\"" : "";
        if (hash) filterStart += "#";
        var matches = new List<QueryCompletion>();
        foreach (var shape in types.Distinct(StringComparer.Ordinal).SelectMany(schema.GetConcreteEntityTypes)
            .DistinctBy(shape => shape.Name, StringComparer.Ordinal))
        {
            string shortName = shape.Name[(shape.Name.LastIndexOf('.') + 1)..];
            bool shortMatch = shortName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            if (!shortMatch && !shape.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            matches.Add(new(shortName, shape.Name, Replacement,
                JsonSerializer.Serialize((hash ? "#" : "") + shape.Name, ODataLanguageServer.ProtocolJson.Default.String),
                Symbol: "table", Kind: 7, FilterText: filterStart + (shortMatch ? shortName : shape.Name) + filterEnd));
            if (matches.Count == ODataCompletionContext.Limit) break;
        }
        return matches.ToArray();
    }

    private QueryCompletion[] PropertyItems(IEnumerable<Parameter> properties)
    {
        var (replacement, prefix, hasColon, quoted, used, _, _, _, _) = this;
        return properties.Where(parameter => parameter.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                !used.Contains(parameter.Name, StringComparer.Ordinal))
            .DistinctBy(parameter => parameter.Name, StringComparer.Ordinal).Take(ODataCompletionContext.Limit)
            .Select(parameter =>
            {
                string property = JsonSerializer.Serialize(parameter.Name, ODataLanguageServer.ProtocolJson.Default.String);
                return new QueryCompletion(parameter.Name, parameter.Type, replacement,
                    hasColon ? property : property + ": ", Kind: 10, FilterText: quoted ? property : parameter.Name);
            }).ToArray();
    }

    private static string? ChildType(DataverseODataSchema schema, string type, Step step)
    {
        if (step.Name is null) return ODataParameterValues.TryCollectionElement(type, out var element) ? element : null;
        var shape = ODataParameterValues.ResolveShape(schema, type, step.OwnerType);
        if (shape is null) return null;
        foreach (var column in shape.Columns)
            if (column.Name == step.Name) return column.Type;
        return null;
    }

    private static int ReadValue(string text, int index, char closing = '}')
    {
        int depth = 0;
        while (index < text.Length)
        {
            char character = text[index];
            if (depth == 0 && (character == ',' || character == closing)) break;
            if (character == '"') { index = ReadString(text, index); continue; }
            if (character is '{' or '[') depth++;
            if (character is '}' or ']') depth--;
            index++;
        }
        return index;
    }

    private static int ReadString(string text, int start)
    {
        int index = start + 1;
        while (index < text.Length)
        {
            if (text[index] == '\n') break;
            char character = text[index++];
            if (character == '\\' && index < text.Length) index++;
            else if (character == '"') break;
        }
        return index;
    }

    private static int ReadBareName(string text, int index)
    {
        while (index < text.Length && (char.IsAsciiLetterOrDigit(text[index]) || text[index] == '_')) index++;
        return index;
    }

    private static int SkipWhitespace(string text, int index)
    {
        while (index < text.Length && char.IsWhiteSpace(text[index])) index++;
        return index;
    }

    private static string? DecodeString(string text)
    {
        try { return JsonSerializer.Deserialize(text, ODataLanguageServer.ProtocolJson.Default.String); }
        catch (JsonException) { return null; }
    }

    internal readonly record struct Step(string? Name, string? OwnerType);
}
