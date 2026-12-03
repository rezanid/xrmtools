namespace XrmTools.Cli;

using static DataverseODataSchema;

internal readonly record struct ODataOperationCompletion(ODataUrlSyntax Syntax, int RootIndex, int SegmentIndex,
    ODataArgumentCompletion? Argument = null, string? ValueParameter = null)
{
    public static bool SupportsMethod(string method) => IsGet(method) || method.Equals("POST", StringComparison.OrdinalIgnoreCase);

    public static ODataCompletionContext? FindBound(ODataUrlSyntax syntax, string text, int offset, int rootIndex)
    {
        for (int i = rootIndex + 1; i < syntax.Path.Count; i++)
        {
            var segment = syntax.Path[i];
            if (segment.Name.ContainsCaret(offset) &&
                segment.Name.Slice(text).IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_.") < 0)
                return new(segment.Name, null, Operation: new(syntax, rootIndex, i));
            if (ODataArgumentCompletion.Find(text, offset, segment) is { } argument)
                return new(argument.Replacement, null, Operation: new(syntax, rootIndex, i, argument));
            if (FindValue(syntax, text, offset, rootIndex, i) is { } value) return value;
        }

        var last = syntax.Path[^1];
        int end = last.Arguments?.End ?? last.Name.End;
        if (offset > end && text.AsSpan(end, offset - end).SequenceEqual("/"))
            return new(new(offset, offset), null, Operation: new(syntax, rootIndex, syntax.Path.Count));
        return null;
    }

    public static ODataCompletionContext? FindValue(ODataUrlSyntax syntax, string text, int offset, int root, int index)
    {
        var segment = syntax.Path[index];
        if (segment.Arguments is not { } arguments || !arguments.ContainsCaret(offset) ||
            segment.ArgumentExpressions is not { } parameters) return null;
        foreach (var parameter in parameters)
            if (parameter is { Kind: ODataExpressionKind.NamedArgument, Left.Kind: ODataExpressionKind.Name, Right: { } value } &&
                value.Kind is ODataExpressionKind.Literal or ODataExpressionKind.Name or ODataExpressionKind.Missing &&
                offset >= parameter.Head.End && offset <= value.Span.End)
            {
                var span = offset < value.Span.Start ? new UrlSpan(offset, value.Span.End) : value.Span;
                if (span.Slice(text).StartsWith("@")) return null;
                return new(span, null, Operation: new(syntax, root, index,
                    ValueParameter: Uri.UnescapeDataString(parameter.Left.Head.Slice(text).ToString())));
            }
        return null;
    }

    public QueryCompletion[] GetItems(DataverseODataSchema schema, string text, ReadOnlySpan<char> prefix,
        UrlSpan replacement, string method)
    {
        if (!ODataParameterValues.TryReceiver(schema, Syntax, text, RootIndex, SegmentIndex, out var receiver))
            return [];

        var segment = SegmentIndex < Syntax.Path.Count ? Syntax.Path[SegmentIndex] : default;
        if (ValueParameter is { } parameter)
        {
            if (!IsGet(method) || receiver is null && schema.TryGetResource(segment.Name.Slice(text), out _)) return [];
            var names = segment.ArgumentExpressions!.Where(static item => item.Kind == ODataExpressionKind.NamedArgument)
                .Select(item => Uri.UnescapeDataString(item.Left!.Head.Slice(text).ToString())).ToArray();
            var types = ODataParameterValues.Signatures(schema, segment.Name.Slice(text).ToString(), receiver, function: true)
                .Where(operation => ODataParameterValues.AcceptsNames(operation, names))
                .SelectMany(operation => operation.Parameters).Where(candidate => candidate.Name == parameter)
                .Select(candidate => candidate.Type);
            return ODataParameterValues.Complete(schema, types, Uri.UnescapeDataString(prefix.ToString()), replacement, json: false);
        }
        if (Argument is { } argument)
            return IsGet(method) ? GetParameters(schema, segment.Name.Slice(text), receiver, argument, prefix) : [];

        return GetNames(schema, receiver, prefix, replacement, method, segment.Arguments.HasValue);
    }

    public static QueryCompletion[] GetParameters(DataverseODataSchema schema, ReadOnlySpan<char> name, Resource? receiver,
        ODataArgumentCompletion argument, ReadOnlySpan<char> prefix)
    {
        return FindParameters(schema, name, receiver, argument.UsedNames, prefix, function: true)
            .Select(parameter => new QueryCompletion(parameter.Name, parameter.Type, argument.Replacement,
                argument.AppendEquals ? parameter.Name + "=" : parameter.Name, Kind: 6)).ToArray(); // Variable
    }

    public static IEnumerable<Parameter> FindParameters(DataverseODataSchema schema, ReadOnlySpan<char> name,
        Resource? receiver, string[] usedNames, ReadOnlySpan<char> prefix, bool function)
    {
        var candidates = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var operation in schema.GetOperations(name, serviceRoot: receiver is null))
        {
            if (operation.IsFunction != function || !schema.MatchesReceiver(operation, receiver) ||
                !usedNames.All(used => Array.Exists(operation.Parameters, parameter => parameter.Name == used)))
                continue;

            foreach (var parameter in operation.Parameters)
            {
                if (!parameter.Name.AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                    usedNames.Contains(parameter.Name, StringComparer.Ordinal))
                    continue;
                if (!candidates.TryGetValue(parameter.Name, out var types))
                    candidates.Add(parameter.Name, types = new(StringComparer.Ordinal));
                types.Add(parameter.Type);
            }
        }
        return candidates.Take(ODataCompletionContext.Limit)
            .Select(parameter => new Parameter(parameter.Key, string.Join(" | ", parameter.Value)));
    }

    public static QueryCompletion[] GetNames(DataverseODataSchema schema, Resource? receiver,
        ReadOnlySpan<char> prefix, UrlSpan replacement, string method, bool hasArguments)
    {
        if (!SupportsMethod(method)) return [];
        bool function = IsGet(method);
        if (!function && hasArguments) return [];
        var items = new List<QueryCompletion>();
        foreach (var (name, overloads) in schema.GetOperationGroups(serviceRoot: receiver is null))
        {
            var shortName = name.AsSpan()[(name.LastIndexOf('.') + 1)..];
            bool matchesShortName = shortName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            if (!matchesShortName && !name.AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;

            var matches = overloads.Where(operation => operation.IsFunction == function && schema.MatchesReceiver(operation, receiver)).ToArray();
            if (matches.Length == 0) continue;

            string newText = !function || hasArguments ? name : matches.Any(static operation => operation.Parameters.Length == 0)
                ? name + "()" : name + "(";
            string detail = string.Join(" | ", matches.Select(operation => FormatSignature(name, operation)).Distinct(StringComparer.Ordinal));
            items.Add(new(name, detail, replacement, newText, Kind: function ? 3 : 2, // Function, Method
                FilterText: matchesShortName && shortName.Length != name.Length ? shortName.ToString() : null));
            if (items.Count == ODataCompletionContext.Limit) break;
        }
        return items.ToArray();
    }

    private static string FormatSignature(string name, Operation operation)
    {
        var parameters = string.Join(", ", operation.Parameters.Select(static parameter => $"{parameter.Name}: {parameter.Type}"));
        string signature = $"{name}({parameters})";
        return operation.Result is { } result ? signature + " → " + result.DisplayType : signature;
    }

    public static bool IsGet(string method) => method.Equals("GET", StringComparison.OrdinalIgnoreCase);
}
