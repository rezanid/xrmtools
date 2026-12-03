namespace XrmTools.Cli;

using static DataverseODataSchema;

internal readonly record struct ODataFilterCompletion(ODataUrlSyntax Syntax, int RootIndex, ODataExpression Expression,
    ODataPathSegment[] Expansion, UrlSpan Value)
{
    private static readonly string[] StringFunctions = ["contains", "startswith", "endswith"];

    public static QueryCompletion[] GetStarterFunctions(int offset) =>
        StringFunctions.Select(name => new QueryCompletion(name, "OData string function",
            new(offset, offset), name + "(", Kind: 3)).ToArray();

    public static ODataFilterCompletion? Find(ODataUrlSyntax syntax, string text, int rootIndex, int offset)
    {
        return FindFilter(syntax.Query, []);

        ODataFilterCompletion? FindFilter(IReadOnlyList<ODataQueryOption> options, ODataPathSegment[] expansion)
        {
            foreach (var option in options)
            {
                if (option.Value is not { } value || !value.ContainsCaret(offset)) continue;
                if (option.Kind == ODataOptionKind.Filter && option.Expressions is [{ } expression])
                    return new(syntax, rootIndex, expression, expansion, value);
                if (option.Kind != ODataOptionKind.Expand || option.Projection is not { } projection) continue;

                foreach (var item in projection)
                {
                    if (item.Group is not { } group || !group.Span.ContainsCaret(offset) || item.Path.Length == 0) continue;
                    var last = item.Path[^1].Name.Slice(text);
                    var path = ODataUrlSyntax.TextEquals(last, "$ref") || ODataUrlSyntax.TextEquals(last, "$count")
                        ? item.Path.AsSpan(0, item.Path.Length - 1) : item.Path.AsSpan();
                    return FindFilter(group.Options, [.. expansion, .. path]);
                }
            }
            return null;
        }
    }

    public QueryCompletion[] GetItems(DataverseODataSchema schema, string text, int offset,
        Func<DataverseChoiceColumn, DataverseChoiceOptions?>? getChoices = null,
        Action<EntityShape, UrlSpan>? observeMember = null)
    {
        var binder = new ODataSchemaBinding(schema, text);
        if (binder.BindPath(Syntax, RootIndex, Syntax.Path.Count, out var resource) is not null || resource is not { } request)
            return [];
        if (binder.BindSegments(Expansion, 0, Expansion.Length, ref resource) is not null || resource is not { } target)
            return [];
        return new FilterVisitor(schema, text, offset, target with { IsCollection = false },
            request with { IsCollection = false }, getChoices, observeMember).Complete(Expression, Value.End);
    }

    private readonly struct FilterVisitor(DataverseODataSchema schema, string text, int offset, Resource target, Resource request,
        Func<DataverseChoiceColumn, DataverseChoiceOptions?>? getChoices, Action<EntityShape, UrlSpan>? observeMember)
    {
        private static readonly string[] Comparisons = ["eq", "ne", "gt", "ge", "lt", "le"];
        private static readonly string[] Equality = ["eq", "ne"];
        private static readonly string[] Logical = ["and", "or"];

        public QueryCompletion[] Complete(ODataExpression expression, int end)
        {
            if (expression.Kind == ODataExpressionKind.Missing)
                return CompleteRoot(new(offset, offset));
            if (offset > expression.Span.End)
                return CompleteOperators(expression, end);
            return Visit(expression, null, 0) ?? [];
        }

        public QueryCompletion[]? Visit(ODataExpression expression, Scope? scope, int depth)
        {
            if (depth >= 64 || !expression.Span.ContainsCaret(offset)) return null;
            if (expression is { Kind: ODataExpressionKind.Member, Left: { } left, Right: { } right })
            {
                if (offset >= expression.Head.End)
                {
                    if (right is { Kind: ODataExpressionKind.Call, Items: [
                            { Kind: ODataExpressionKind.Lambda, Left: { Kind: ODataExpressionKind.Name } alias, Right: { } predicate } lambda
                        ] } && IsLambda(right.Head))
                    {
                        if (offset < lambda.Head.End || Resolve(left, scope, depth + 1) is not { IsCollection: true } collection)
                            return null;
                        var binding = new Scope(alias.Head, collection with { IsCollection = false }, scope);
                        if (offset < predicate.Span.Start)
                            return CompleteAliases(binding, new(offset, offset));
                        return Visit(predicate, binding, depth + 1);
                    }

                    if (right.Kind is ODataExpressionKind.Name or ODataExpressionKind.Missing &&
                        (right.Head.ContainsCaret(offset) || offset < right.Head.Start))
                        return CompleteMembers(left, right.Head, scope, depth + 1);
                    return Visit(right, scope, depth + 1);
                }
                return Visit(left, scope, depth + 1);
            }

            if (expression is { Kind: ODataExpressionKind.Binary, Left: { } operand, Right: { } value } &&
                Decode(expression.Head.Slice(text)) is "eq" or "ne" && offset >= expression.Head.End &&
                (value.Kind == ODataExpressionKind.Missing ||
                    value.Kind is ODataExpressionKind.Name or ODataExpressionKind.Literal && value.Span.ContainsCaret(offset)) &&
                Resolve(operand, scope, depth + 1) is { IsCollection: false } typed)
            {
                var span = offset < value.Span.Start ? new UrlSpan(offset, value.Span.End) : value.Span;
                var prefix = Decode(text.AsSpan(span.Start, offset - span.Start));
                if (typed.Type == "Edm.Boolean" || schema.GetEnum(typed.Type) is not null)
                    return ODataParameterValues.Complete(schema, [typed.Type], prefix.ToString(), span, json: false);
                if (typed.Type == "Edm.Int32" && getChoices is not null &&
                    FindChoiceColumn(operand, scope, depth + 1) is { } column &&
                    getChoices(column) is { } options)
                {
                    var items = options.Complete(prefix, span);
                    if (items.Length != 0) return items;
                }
            }

            if (expression.Kind is ODataExpressionKind.Name or ODataExpressionKind.Missing)
                return scope is not null ? CompleteAliases(scope, expression.Head) : CompleteRoot(expression.Head);

            if (expression.Left is { } a && Visit(a, scope, depth + 1) is { } leftItems) return leftItems;
            if (expression.Right is { } b && Visit(b, scope, depth + 1) is { } rightItems) return rightItems;
            if (expression.Items is { } children)
                foreach (var child in children)
                    if (Visit(child, scope, depth + 1) is { } items) return items;
            return null;
        }

        private QueryCompletion[] CompleteMembers(ODataExpression receiver, UrlSpan replacement, Scope? scope, int depth)
        {
            if (Resolve(receiver, scope, depth) is not { } resource) return [];
            if (offset < replacement.Start)
                replacement = new(offset, offset);
            return resource.IsCollection ? CompleteLambdas(resource, replacement, scope) : CompleteShape(resource, replacement);
        }

        private QueryCompletion[] CompleteLambdas(Resource resource, UrlSpan replacement, Scope? scope)
        {
            bool structured = schema.GetShape(resource.Type) is not null;
            if (!structured && !resource.Type.StartsWith("Edm.", StringComparison.Ordinal)) return [];

            var prefix = Decode(text.AsSpan(replacement.Start, offset - replacement.Start));
            bool matchesAny = "any".AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            bool matchesAll = "all".AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            if (!matchesAny && !matchesAll) return [];

            char initial = structured ? resource.Type[resource.Type.LastIndexOf('.') + 1] : 'v';
            string stem = char.IsAsciiLetter(initial) ? char.ToLowerInvariant(initial).ToString() : "v";
            string alias = stem;
            for (int suffix = 2; IsAliasInScope(alias, scope); suffix++)
                alias = stem + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);

            var items = new List<QueryCompletion>(3);
            if (matchesAny)
            {
                items.Add(Lambda("any", "At least one item matches the predicate"));
                items.Add(new("any()", "Collection has at least one item", replacement, "any()", Kind: 3,
                    FilterText: "any", AllowCommitCharacters: false));
            }
            if (matchesAll)
                items.Add(Lambda("all", "Every item matches the predicate"));
            return items.ToArray();

            QueryCompletion Lambda(string name, string detail) =>
                new(name, detail, replacement, name + "(", Kind: 3,
                    SnippetText: name + "(${1:" + alias + "}:$1" + (structured ? "/" : " ") + "$0)",
                    AllowCommitCharacters: false);
        }

        private bool IsAliasInScope(string alias, Scope? scope)
        {
            for (var binding = scope; binding is not null; binding = binding.Outer)
                if (Decode(binding.Alias.Slice(text)).Equals(alias.AsSpan(), StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        private QueryCompletion[] CompleteRoot(UrlSpan replacement)
        {
            var functions = CompleteWords(StringFunctions, replacement, "OData string function", function: true);
            var members = CompleteShape(target, replacement);
            return functions.Length == 0 ? members : [.. members.Take(ODataCompletionContext.Limit - functions.Length), .. functions];
        }

        private QueryCompletion[] CompleteShape(Resource resource, UrlSpan replacement)
        {
            if (schema.GetShape(resource.Type) is not { } shape) return [];
            if (observeMember is not null)
            {
                observeMember(shape, replacement);
                return [];
            }
            var prefix = Decode(text.AsSpan(replacement.Start, offset - replacement.Start));
            var columns = ODataCompletionContext.GetColumnItems(shape.Columns, prefix, replacement);
            if (columns.Length == ODataCompletionContext.Limit) return columns;

            List<QueryCompletion>? items = null;
            foreach (var navigation in shape.NavigationProperties)
            {
                if (!navigation.Name.AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                (items ??= [.. columns]).Add(new(navigation.Name, new Resource(navigation.TargetType, navigation.IsCollection).DisplayType,
                    replacement, navigation.Name, "navigation", Kind: 18));
                if (items.Count == ODataCompletionContext.Limit) break;
            }
            return items?.ToArray() ?? columns;
        }

        private QueryCompletion[] CompleteOperators(ODataExpression expression, int end)
        {
            var source = text.AsSpan(expression.Span.End, end - expression.Span.End);
            if (source.IsEmpty || !char.IsWhiteSpace(ODataUrlLexer.ReadCharacter(source, 0, out _))) return [];
            var lexer = new ODataUrlLexer(source, 0);
            var token = lexer.Next();
            UrlSpan replacement;
            if (token.Kind == ODataTokenKind.End) replacement = new(offset, offset);
            else if (token.Kind == ODataTokenKind.Word && token.Span.ContainsCaret(offset - expression.Span.End) &&
                lexer.Next().Kind == ODataTokenKind.End)
                replacement = new(expression.Span.End + token.Span.Start, expression.Span.End + token.Span.End);
            else return [];

            if (expression.Kind == ODataExpressionKind.Binary &&
                Decode(expression.Head.Slice(text)) is "eq" or "ne" or "gt" or "ge" or "lt" or "le" or "and" or "or" or "in" or "has" ||
                expression.Kind == ODataExpressionKind.Call && StringFunctions.Contains(Decode(expression.Head.Slice(text)).ToString()) ||
                expression.Right is { Kind: ODataExpressionKind.Call } call && IsLambda(call.Head))
                return CompleteWords(Logical, replacement, "Logical operator", function: false);
            if (Resolve(expression, null, 0) is not { IsCollection: false } resource || schema.GetShape(resource.Type) is not null)
                return [];
            return CompleteWords(resource.Type is "Edm.Boolean" or "Edm.Guid" || schema.GetEnum(resource.Type) is not null
                ? Equality : Comparisons, replacement, "Comparison operator", function: false);
        }

        private QueryCompletion[] CompleteWords(string[] words, UrlSpan replacement, string detail, bool function)
        {
            var prefix = Decode(text.AsSpan(replacement.Start, offset - replacement.Start));
            var items = new List<QueryCompletion>();
            foreach (string word in words)
                if (word.AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    items.Add(new(word, detail, replacement, function ? word + "(" : word, Kind: function ? 3 : 14));
            return items.ToArray();
        }

        private QueryCompletion[] CompleteAliases(Scope scope, UrlSpan replacement)
        {
            var prefix = Decode(text.AsSpan(replacement.Start, offset - replacement.Start));
            var items = new List<QueryCompletion>();
            for (Scope? binding = scope; binding is not null; binding = binding.Outer)
            {
                var name = Decode(binding.Alias.Slice(text));
                if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                string alias = name.ToString();
                if (items.Exists(item => item.Name == alias)) continue;
                items.Add(new(alias, binding.Item.Type, replacement, alias, Kind: 6));
            }
            if ("$it".AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                items.Add(new("$it", request.Type, replacement, "$it", Kind: 6));
            return items.ToArray();
        }

        private Resource? Resolve(ODataExpression expression, Scope? scope, int depth)
        {
            if (depth >= 64) return null;
            if (expression.Kind == ODataExpressionKind.Name)
            {
                var name = Decode(expression.Head.Slice(text));
                for (var binding = scope; binding is not null; binding = binding.Outer)
                    if (name.SequenceEqual(Decode(binding.Alias.Slice(text)))) return binding.Item;
                if (name is "$it") return request;
                if (scope is not null) return null; // Lambda member paths start with an alias or $it.
                return ResolveMember(target, expression);
            }
            if (expression is { Kind: ODataExpressionKind.Member, Left: { } left, Right: { Kind: ODataExpressionKind.Name } right } &&
                Resolve(left, scope, depth + 1) is { IsCollection: false } receiver)
                return ResolveMember(receiver, right);
            return null;
        }

        private Resource? ResolveMember(Resource receiver, ODataExpression expression) =>
            new ODataSchemaBinding(schema, text).BindExpressionMember(receiver, expression, out var result) is null ? result : null;

        private DataverseChoiceColumn? FindChoiceColumn(ODataExpression operand, Scope? scope, int depth)
        {
            Resource? owner = target;
            if (operand is { Kind: ODataExpressionKind.Member, Left: { } receiver, Right: { } member })
            {
                owner = Resolve(receiver, scope, depth);
                operand = member;
            }

            if (operand.Kind != ODataExpressionKind.Name || owner is not { IsCollection: false } resource ||
                schema.GetShape(resource.Type) is not { IsEntity: true } shape) return null;
            var name = Decode(operand.Head.Slice(text));
            const string dataverseNamespace = "Microsoft.Dynamics.CRM.";
            if (!shape.Name.StartsWith(dataverseNamespace, StringComparison.Ordinal) || name.IsEmpty ||
                name[0] is '$' or '@')
                return null;
            return new(shape.Name[dataverseNamespace.Length..], name.ToString());
        }

        private bool IsLambda(UrlSpan name) =>
            ODataUrlSyntax.TextEquals(name.Slice(text), "any") || ODataUrlSyntax.TextEquals(name.Slice(text), "all");

        private static ReadOnlySpan<char> Decode(ReadOnlySpan<char> name) =>
            name.Contains('%') ? Uri.UnescapeDataString(name.ToString()) : name;
    }

    private sealed record Scope(UrlSpan Alias, Resource Item, Scope? Outer);
}
