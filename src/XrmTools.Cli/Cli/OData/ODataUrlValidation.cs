namespace XrmTools.Cli;

internal static class ODataUrlValidation
{
    // Validate the recovered tree separately so completion can use it even when a URL is invalid.
    public static ODataUrlError? FindError(string text, ODataUrlSyntax syntax, bool strictUri = false,
        bool standaloneLambda = false)
    {
        if (strictUri && syntax.PathStart == 0 &&
            (text.StartsWith("http//", StringComparison.OrdinalIgnoreCase) ||
             text.StartsWith("https//", StringComparison.OrdinalIgnoreCase)))
        {
            int slash = text.IndexOf('/');
            return new(new(slash, slash + 1), "Expected ':' before the URI authority.");
        }

        int entityIndex = -1;
        bool terminal = false;
        for (int i = 0; i < syntax.Path.Count; i++)
        {
            var segment = syntax.Path[i];
            var name = segment.Name.Slice(text);
            if (terminal) return new(segment.Name, "A terminal OData segment cannot be followed by another segment.");
            terminal = EqualsAnyTerminal(name);
            if (ODataUrlSyntax.TextEquals(name, "$entity")) entityIndex = i;
            if (!name.IsEmpty && BadQualification(name) is int invalid)
                return new(CharacterAt(text, segment.Name.Start + invalid), "Expected a name on each side of the dot.");

            if (segment.ArgumentExpressions is not { } arguments) continue;
            foreach (var argument in arguments)
            {
                if (ValidateExpression(text, argument, pathArgument: strictUri) is { } error) return error;
            }
        }

        if (entityIndex >= 0)
        {
            bool hasId = false;
            foreach (var option in syntax.Query)
            {
                var name = option.Name.Slice(text);
                hasId |= ODataUrlSyntax.TextEquals(name, "$id") && option.Value is { } value && !value.Slice(text).Trim().IsEmpty;
                if (entityIndex == syntax.Path.Count - 1 && option.Kind is ODataOptionKind.Select or ODataOptionKind.Expand)
                    return new(option.Name, "A type cast is required before using this query option on $entity.");
            }
            if (!hasId && (strictUri || syntax.Query.Any(option => option.Value.HasValue)))
            {
                int end = syntax.Query.Count == 0 ? syntax.Path[^1].Name.End
                    : syntax.Query[^1].Value?.End ?? syntax.Query[^1].Name.End;
                return new(new(end, end), "$entity requires a $id query option.");
            }
        }

        return ValidateOptions(text, syntax.Query, strictUri, standaloneLambda);
    }

    private static ODataUrlError? ValidateOptions(string text, IReadOnlyList<ODataQueryOption> options,
        bool strictUri, bool standaloneLambda)
    {
        for (int i = 0; i < options.Count; i++)
        {
            var option = options[i];
            var name = option.Name.Slice(text);
            if (option.Value is not { } value)
            {
                if (strictUri && !name.IsEmpty && option.Kind != ODataOptionKind.Other)
                    return new(new(option.Name.End, option.Name.End), "Expected '=' and a value for this query option.");
                continue;
            }

            var spelling = value.Slice(text);
            if (strictUri && option.Kind == ODataOptionKind.Filter)
            {
                int equals = option.Name.End;
                if (equals < value.Start - 1 && char.IsWhiteSpace(ODataUrlLexer.ReadCharacter(text, equals, out _)))
                    return new(CharacterAt(text, equals), "Unexpected whitespace before '=' in $filter.");
                if (!spelling.IsEmpty && char.IsWhiteSpace(ODataUrlLexer.ReadCharacter(spelling, 0, out _)))
                    return new(CharacterAt(text, value.Start), "Unexpected whitespace after '=' in $filter.");
            }

            if (option.Expressions is { } expressions)
                foreach (var expression in expressions)
                {
                    if (ValidateExpression(text, expression, lambdaMember: standaloneLambda) is { } error) return error;
                }

            if (ODataUrlSyntax.TextEquals(name, "$levels") && option.Expressions is [var level] &&
                (level.Kind == ODataExpressionKind.Literal || strictUri && level.Kind != ODataExpressionKind.Placeholder))
            {
                var literal = level.Span.Slice(text);
                if (!ODataUrlSyntax.TextEquals(literal, "max") && !PositiveInteger(literal))
                    return new(level.Span, "$levels requires a positive integer without a leading zero, or 'max'.");
            }

            if (option.Projection is not { } projection) continue;
            foreach (var item in projection)
            {
                if (item.Group is not { } group) continue;
                if (option.Kind == ODataOptionKind.Expand && item.Path.Length > 0)
                {
                    var last = item.Path[^1].Name.Slice(text);
                    bool count = ODataUrlSyntax.TextEquals(last, "$count");
                    if (count || ODataUrlSyntax.TextEquals(last, "$ref"))
                        foreach (var child in group.Options)
                        {
                            if ((strictUri || child.Value.HasValue) && child.Name.Start != child.Name.End &&
                                !AllowedExpandOption(child.Name.Slice(text), count))
                                return new(child.Name, count ? "This option is invalid after $expand/$count."
                                    : "This option is invalid after $expand/$ref.");
                        }
                }
                if (ValidateOptions(text, group.Options, strictUri, standaloneLambda: false) is { } nestedError)
                    return nestedError;
            }
        }
        return null;
    }

    private static ODataUrlError? ValidateExpression(string text, ODataExpression expression, bool pathArgument = false,
        bool lambdaMember = false)
    {
        if (expression.Kind == ODataExpressionKind.Call)
        {
            var name = expression.Head.Slice(text);
            bool all = ODataUrlSyntax.TextEquals(name, "all");
            if (all || ODataUrlSyntax.TextEquals(name, "any"))
            {
                if (!lambdaMember) return new(expression.Head, "A lambda operator needs a collection path.");
                if ((all || expression.Items is { Length: > 0 }) &&
                    expression.Items is not [{ Kind: ODataExpressionKind.Lambda, Left.Kind: ODataExpressionKind.Name }])
                    return new(expression.Head, "Expected a lambda variable and predicate.");
            }
        }

        if (pathArgument && expression.Kind == ODataExpressionKind.Literal)
        {
            var literal = expression.Span.Slice(text);
            if (!literal.IsEmpty && ODataUrlLexer.ReadCharacter(literal, 0, out int quote) == '\'')
            {
                int slash = literal[quote..].IndexOf('/');
                if (slash >= 0)
                    return new(CharacterAt(text, expression.Span.Start + quote + slash), "Encode '/' as %2F inside a path string.");
            }
        }

        if (expression.Left is { } left && ValidateExpression(text, left, pathArgument) is { } leftError) return leftError;
        if (expression.Right is { } right &&
            ValidateExpression(text, right, pathArgument, expression.Kind == ODataExpressionKind.Member) is { } rightError)
            return rightError;
        if (expression.Items is { } items)
            foreach (var item in items)
            {
                if (ValidateExpression(text, item, pathArgument) is { } itemError) return itemError;
            }
        return null;
    }

    private static int? BadQualification(ReadOnlySpan<char> name)
    {
        if (name.IndexOfAny('.', '%') < 0) return null;
        bool needsName = true;
        int dot = 0;
        for (int index = 0; index < name.Length;)
        {
            char character = ODataUrlLexer.ReadCharacter(name, index, out int width);
            if (character == '.')
            {
                if (needsName) return index;
                dot = index;
                needsName = true;
            }
            else needsName = false;
            index += width;
        }
        return needsName ? dot : null;
    }

    private static bool EqualsAnyTerminal(ReadOnlySpan<char> name) =>
        ODataUrlSyntax.TextEquals(name, "$value") || ODataUrlSyntax.TextEquals(name, "$ref") ||
        ODataUrlSyntax.TextEquals(name, "$count");

    private static bool PositiveInteger(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty || ODataUrlLexer.ReadCharacter(text, 0, out _) == '0') return false;
        for (int i = 0; i < text.Length;)
        {
            if (!char.IsAsciiDigit(ODataUrlLexer.ReadCharacter(text, i, out int width))) return false;
            i += width;
        }
        return true;
    }

    private static bool AllowedExpandOption(ReadOnlySpan<char> name, bool count) =>
        ODataUrlSyntax.TextEquals(name, "$filter") || ODataUrlSyntax.TextEquals(name, "$search") || !count &&
        (ODataUrlSyntax.TextEquals(name, "$orderby") || ODataUrlSyntax.TextEquals(name, "$skip") ||
         ODataUrlSyntax.TextEquals(name, "$top") || ODataUrlSyntax.TextEquals(name, "$count"));

    private static UrlSpan CharacterAt(string text, int offset)
    {
        ODataUrlLexer.ReadCharacter(text, offset, out int width);
        return new(offset, offset + width);
    }
}
