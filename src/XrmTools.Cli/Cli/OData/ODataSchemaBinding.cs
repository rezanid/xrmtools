using System.Globalization;
using XrmTools.Runtime;

namespace XrmTools.Cli;

using static DataverseODataSchema;

internal readonly struct ODataSchemaBinding(DataverseODataSchema schema, string text, Action<Resource, UrlSpan>? visitMember = null,
    bool allowBareFunctionImports = true)
{
    public ODataUrlError? FindError(ODataUrlSyntax syntax, int resourceIndex)
    {
        var error = BindPath(syntax, resourceIndex, syntax.Path.Count, out var resource);
        return error ?? (resource is { } result ? BindOptions(result, syntax.Query, 0, syntax.Query) : null);
    }

    public ODataUrlError? BindPath(ODataUrlSyntax syntax, int resourceIndex, int end, out Resource? resource)
    {
        resource = null;
        if (end <= resourceIndex) return null;
        var first = syntax.Path[resourceIndex];
        var name = Name(first.Name);
        if (name.IsEmpty || name[0] == '$' || IsDynamic(name)) return null;

        if (schema.TryGetResource(name, out var root))
        {
            if (BindKey(first, ref root) is { } keyError) return keyError;
            resource = root;
        }
        else
        {
            var imports = schema.GetOperations(name, serviceRoot: true);
            if (imports.Length == 0)
                return Error(first.Name, name.Contains('.') && schema.GetOperations(name, serviceRoot: false).Length != 0
                    ? "This operation cannot be called at the service root." : "Unknown entity set, singleton, or operation import.");
            if (BindOperation(first, imports, null, out resource) is { } operationError) return operationError;
        }

        return BindSegments(syntax.Path, resourceIndex + 1, end, ref resource);
    }

    public ODataUrlError? BindSegments(IReadOnlyList<ODataPathSegment> segments, int start, int end, ref Resource? resource)
    {
        bool cast = false;
        for (int i = start; i < end; i++)
        {
            if (resource is not { } current) return null;
            if (BindSegment(current, segments[i], ref cast, out resource) is { } error) return error;
        }

        return null;
    }

    private ODataUrlError? BindSegment(Resource current, ODataPathSegment segment, ref bool cast, out Resource? result)
    {
        result = null;
        var name = Name(segment.Name);
        if (name.IsEmpty || IsDynamic(name)) return null;
        var shape = schema.GetShape(current.Type);
        if (shape is not null) visitMember?.Invoke(current, segment.Name);
        if (name is "$value")
        {
            if (!current.IsCollection && (shape?.HasStream == true || shape is null &&
                current.Type.StartsWith("Edm.", StringComparison.Ordinal) && current.Type != "Edm.Stream"))
                return null;
            // External/typedef metadata may be unavailable.
            if (shape is null && !current.IsCollection && !current.Type.StartsWith("Edm.", StringComparison.Ordinal)) return null;
            return Error(segment.Name, "$value requires a primitive property or an entity with a media stream.");
        }
        if (name is "$ref" or "$count") return null;
        if (name[0] == '$') return null;
        if (name.Contains('.'))
        {
            if (schema.TryGetShape(name, out var derived) && derived is not null)
            {
                if (cast || !schema.IsAssignableTo(derived.Name, current.Type))
                    return Error(segment.Name, "This type cast is invalid for the preceding resource.");
                var target = new Resource(derived.Name, current.IsCollection);
                if (BindKey(segment, ref target) is { } keyError) return keyError;
                cast = true;
                result = target;
                return null;
            }
            var operations = schema.GetOperations(name, serviceRoot: false);
            if (operations.Length != 0)
            {
                cast = false;
                return BindOperation(segment, operations, current, out result);
            }
        }
        else if (schema.GetOperations(name, serviceRoot: true).Length != 0)
            return Error(segment.Name, "An operation import can only be called at the service root.");

        cast = false;
        if (shape is null) return null;
        if (TryFindNavigation(shape.NavigationProperties, name, out var navigation))
        {
            var target = new Resource(navigation.TargetType, navigation.IsCollection);
            if (BindKey(segment, ref target) is { } keyError) return keyError;
            result = target;
            return null;
        }
        if (FindColumn(shape.Columns, name) is { } column)
        {
            result = ParseType(column.Type);
            return null;
        }
        return shape.Open ? null : Error(segment.Name, "Unknown property, navigation property, or bound operation.");
    }

    private ODataUrlError? BindKey(ODataPathSegment segment, ref Resource resource)
    {
        if (segment.Arguments is not { } arguments) return null;
        if (!resource.IsCollection)
            return Error(arguments, "A key can only be applied to an entity collection.");
        resource = resource with { IsCollection = false };
        if (schema.GetShape(resource.Type) is not { IsEntity: true } entity || segment.ArgumentExpressions is not { Length: > 0 } keys)
            return null;

        foreach (var key in keys)
        {
            var value = key;
            string? type = null;
            if (key is { Kind: ODataExpressionKind.NamedArgument, Left: { } keyName, Right: { } argument })
            {
                var name = Name(keyName.Head);
                foreach (var declared in entity.Keys)
                    if (name.SequenceEqual(declared.Alias))
                    {
                        name = declared.Name;
                        break;
                    }
                type = FindColumn(entity.Columns, name)?.Type;
                if (type is null && !entity.Open && !IsDynamic(name))
                    return Error(keyName.Span, "Unknown key property.");
                value = argument;
            }
            else if (entity.Keys is [{ } declared])
                type = FindColumn(entity.Columns, declared.Name)?.Type;

            var spelling = Name(value.Span);
            if (value.Kind is ODataExpressionKind.Placeholder or ODataExpressionKind.Missing ||
                spelling.StartsWith("@") || IsDynamic(spelling)) continue;
            if (value.Kind is not ODataExpressionKind.Literal || type is { } edmType && !MatchesKeyType(spelling, edmType))
                return Error(value.Span, type is null ? "Expected a key literal or parameter alias."
                    : $"Expected a key literal of type {type}.");
        }
        return null;
    }

    private ODataUrlError? BindOperation(ODataPathSegment segment, Operation[] candidates, Resource? binding, out Resource? result)
    {
        result = null;
        bool matchedReceiver = false;
        bool matchedForm = false;
        bool matchedOverload = false;
        foreach (var candidate in candidates)
        {
            if (!schema.MatchesReceiver(candidate, binding)) continue;

            matchedReceiver = true;
            // Dataverse permits omitting empty parentheses on parameterless function imports.
            if (candidate.IsFunction != segment.Arguments.HasValue &&
                !(allowBareFunctionImports && binding is null && candidate.IsFunction && candidate.Parameters.Length == 0)) continue;
            matchedForm = true;
            if (candidate.IsFunction && !MatchesParameters(candidate.Parameters, segment.ArgumentExpressions ?? [])) continue;
            if (matchedOverload && result != candidate.Result) return null; // Ambiguous return type while editing.
            result = candidate.Result;
            matchedOverload = true;
        }
        if (matchedOverload) return null;
        if (!matchedReceiver) return Error(segment.Name, "This operation is not bound to the preceding resource type or cardinality.");
        if (!matchedForm) return Error(segment.Name, segment.Arguments.HasValue ?
            "Action parameters belong in the request body." : "A function call requires parentheses.");
        return Error(segment.Arguments ?? segment.Name, "No function overload matches these parameter names.");
    }

    private bool MatchesParameters(Parameter[] parameters, ODataExpression[] arguments)
    {
        // OData optional parameters are annotations. Missing parameters are left to the service.
        foreach (var argument in arguments)
        {
            if (argument is not { Kind: ODataExpressionKind.NamedArgument, Left: { } left }) continue;
            var name = Name(left.Head);
            bool found = false;
            foreach (var parameter in parameters)
                if (name.SequenceEqual(parameter.Name))
                {
                    found = true;
                    break;
                }
            if (!found) return false;
        }
        return true;
    }

    private ODataUrlError? BindOptions(Resource resource, IReadOnlyList<ODataQueryOption> options, int depth,
        IReadOnlyList<ODataQueryOption> aliases)
    {
        if (depth >= 64) return null;
        // The shape of a transformed row and computed aliases require expression binding.
        for (int i = 0; i < options.Count; i++)
            if (options[i].Kind is ODataOptionKind.Apply or ODataOptionKind.Compute) return null;

        for (int i = 0; i < options.Count; i++)
        {
            var option = options[i];
            if (option.Kind == ODataOptionKind.OrderBy && !resource.IsCollection)
                return Error(option.Name, "$orderby requires a collection of rows.");
            if (option.Projection is { } projection)
                foreach (var item in projection)
                {
                    Resource? target = resource;
                    var owner = resource;
                    bool cast = false;
                    foreach (var segment in item.Path)
                    {
                        if (target is not { } current) break;
                        owner = current;
                        if (Name(segment.Name) is "*") { target = null; break; }
                        if (BindSegment(current, segment, ref cast, out target) is { } pathError) return pathError;
                    }
                    if (item.Path.Length > 0 && option.Kind == ODataOptionKind.Expand && target.HasValue &&
                        schema.GetShape(owner.Type) is { } shape && FindColumn(shape.Columns, Name(item.Path[^1].Name)).HasValue)
                        return Error(item.Path[^1].Name, "$expand requires a navigation property.");
                    if (item.Group is { IsClosed: true } group)
                    {
                        // $ref/$count change the projection, but their options still refer to the related rows.
                        var scope = item.Path.Length > 0 && Name(item.Path[^1].Name) is "$ref" or "$count" ? owner : target;
                        if (scope is { } nested && BindOptions(nested, group.Options, depth + 1, aliases) is { } groupError) return groupError;
                    }
                }
            else if (option.Kind is ODataOptionKind.Filter or ODataOptionKind.OrderBy && option.Expressions is { } expressions)
                foreach (var expression in expressions)
                    if (BindExpression(resource with { IsCollection = false }, expression, depth + 1, out _, aliases) is { } error) return error;
        }
        return null;
    }

    public ODataUrlError? BindExpression(Resource resource, ODataExpression expression, out Resource? result) =>
        BindExpression(resource, expression, 0, out result);

    private ODataUrlError? BindExpression(Resource resource, ODataExpression expression, int depth, out Resource? result,
        IReadOnlyList<ODataQueryOption>? aliases = null)
    {
        result = null;
        if (depth >= 64) return null;
        var name = Name(expression.Head);
        if (expression.Kind == ODataExpressionKind.Name)
        {
            if (name is "$it" or "$this") { result = resource; return null; }
            if (name.IsEmpty || name[0] is '@' or '$' || IsDynamic(name)) return null;
            return BindExpressionMember(resource, expression, out result);
        }
        if (expression is { Kind: ODataExpressionKind.Member, Left: { } left, Right: { } right })
        {
            if (BindExpression(resource, left, depth + 1, out var owner, aliases) is { } error) return error;
            return owner is { } typed && right.Kind is ODataExpressionKind.Name or ODataExpressionKind.Call ?
                BindExpressionMember(typed, right, out result) : null;
        }
        if (expression.Kind == ODataExpressionKind.Call)
        {
            if (name.Contains('.')) return BindExpressionMember(resource, expression, out result);
            if (name is "cast" or "isof" or "any" or "all") return null;
        }
        Resource? leftType = null, rightType = null;
        if (expression.Left is { } a && BindExpression(resource, a, depth + 1, out leftType, aliases) is { } leftError) return leftError;
        if (expression.Right is { } b && BindExpression(resource, b, depth + 1, out rightType, aliases) is { } rightError) return rightError;
        if (expression is { Kind: ODataExpressionKind.Binary, Left: { } lhs, Right: { } rhs })
        {
            if (name is "eq" or "ne" or "lt" or "le" or "gt" or "ge")
                return CheckDateLiteral(leftType, rhs, aliases) ?? CheckDateLiteral(rightType, lhs, aliases);
            if (name is "in" && rhs is { Kind: ODataExpressionKind.Parenthesized, Items: { } list })
                foreach (var item in list)
                    if (CheckDateLiteral(leftType, item, aliases) is { } dateError) return dateError;
        }
        if (expression.Items is { } items)
            foreach (var item in items)
                if (BindExpression(resource, item, depth + 1, out _, aliases) is { } itemError) return itemError;
        return null;
    }

    private ODataUrlError? CheckDateLiteral(Resource? resource, ODataExpression value, IReadOnlyList<ODataQueryOption>? aliases)
    {
        if (resource is not { IsCollection: false, Type: var type } || DataverseDateTime.DateLiteralExample(type) is not { } example)
            return null;
        var spelling = Name(value.Span);
        if (spelling.StartsWith("@") && aliases is not null)
        {
            foreach (var alias in aliases)
                if (alias.Kind == ODataOptionKind.Alias && spelling.SequenceEqual(Name(alias.Name)) &&
                    alias.Expressions is [{ Kind: ODataExpressionKind.Literal } literal])
                    return CheckDateLiteral(resource, literal, null);
            return null;
        }
        if (value is { Kind: ODataExpressionKind.Parenthesized, Items: [{ } item] })
            return CheckDateLiteral(resource, item, aliases);
        if (value.Kind != ODataExpressionKind.Literal || spelling is "null" || IsDynamic(spelling) ||
            DataverseDateTime.MatchesEdmLiteral(spelling, type))
            return null;
        return Error(value.Span, $"Expected a {type} literal, for example {example}.");
    }

    public ODataUrlError? BindExpressionMember(Resource resource, ODataExpression expression, out Resource? result)
    {
        result = null;
        var name = Name(expression.Head);
        if (expression.Kind == ODataExpressionKind.Call)
        {
            if (!name.Contains('.') ||
                !Array.Exists(schema.GetOperations(name, serviceRoot: false), static operation => operation.Binding.HasValue))
                return null;
        }
        bool cast = false;
        return BindSegment(resource, new(expression.Head,
            expression.Kind == ODataExpressionKind.Call ? new(expression.Head.End, expression.Span.End) : null,
            expression.Items), ref cast, out result);
    }

    private ReadOnlySpan<char> Name(UrlSpan span)
    {
        var spelling = span.Slice(text);
        return spelling.Contains('%') ? Uri.UnescapeDataString(spelling.ToString()) : spelling;
    }

    private static bool IsDynamic(ReadOnlySpan<char> name) => name.Contains("{{", StringComparison.Ordinal);

    private static Resource ParseType(string type) => type.StartsWith("Collection(", StringComparison.Ordinal) && type.EndsWith(')')
        ? new(type[11..^1], true) : new(type, false);

    private static ODataUrlError Error(UrlSpan span, string message) => new(span, message);

    private static bool MatchesKeyType(ReadOnlySpan<char> value, string type) => type switch
    {
        "Edm.String" => value.StartsWith("'"),
        "Edm.Guid" => Guid.TryParseExact(value, "D", out _),
        "Edm.Boolean" => value is "true" or "false",
        "Edm.Int32" => int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _),
        "Edm.Int64" => long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _),
        "Edm.Date" or "Edm.DateTimeOffset" => DataverseDateTime.MatchesEdmLiteral(value, type),
        _ => true
    };

    internal static Column? FindColumn(Column[] columns, ReadOnlySpan<char> name)
    {
        int low = 0;
        int high = columns.Length - 1;
        while (low <= high)
        {
            int middle = (low + high) / 2;
            int order = name.SequenceCompareTo(columns[middle].Name);
            if (order == 0) return columns[middle];
            if (order < 0) high = middle - 1;
            else low = middle + 1;
        }
        return null;
    }

    internal static bool TryFindNavigation(NavigationProperty[] properties, ReadOnlySpan<char> name, out NavigationProperty property)
    {
        int low = 0;
        int high = properties.Length - 1;
        while (low <= high)
        {
            int middle = (low + high) / 2;
            int order = name.SequenceCompareTo(properties[middle].Name);
            if (order == 0) { property = properties[middle]; return true; }
            if (order < 0) high = middle - 1;
            else low = middle + 1;
        }
        property = default;
        return false;
    }
}
