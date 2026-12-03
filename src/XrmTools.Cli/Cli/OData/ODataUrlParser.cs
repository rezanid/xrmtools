namespace XrmTools.Cli;

internal ref partial struct ODataUrlParser
{
    private const int MaxDepth = 64;
    private readonly string text;
    private readonly int pathStart;
    private ODataUrlLexer lexer;
    private ODataToken current;
    private int previousEnd;
    private List<ODataUrlError>? errors;

    public ODataUrlParser(string text)
    {
        this.text = text;
        pathStart = ODataUrlSyntax.FindPathStart(text);
        lexer = new(text, pathStart);
        current = lexer.Next();
        previousEnd = pathStart;
    }

    public ODataUrlSyntax Parse()
    {
        var path = new List<ODataPathSegment>();
        var query = new List<ODataQueryOption>();
        while (!AtEnd && current.Kind != ODataTokenKind.Question)
        {
            if (IsRawSlash) Advance();
            else path.Add(ParseSegment(projection: false));
        }

        if (current.Kind == ODataTokenKind.Question)
        {
            int start = Advance().Span.End;
            while (true)
            {
                query.Add(ParseOption(start, nested: false, depth: 0));
                if (current.Kind != ODataTokenKind.Ampersand) break;
                start = Advance().Span.End;
            }
        }
        return new(pathStart, path, query, errors ?? (IReadOnlyList<ODataUrlError>)Array.Empty<ODataUrlError>());
    }

    private ODataPathSegment ParseSegment(bool projection)
    {
        int start = current.Span.Start;
        while (!AtEnd && !IsRawSlash && current.Kind is not (ODataTokenKind.Open or ODataTokenKind.Question) &&
            !(projection && AtProjectionBoundary))
            Advance();

        var name = new UrlSpan(start, Math.Max(start, previousEnd));
        if (projection || current.Kind != ODataTokenKind.Open) return new(name, null);

        var opening = Advance().Span;
        var arguments = ParseExpressionList(depth: 1, ExpressionMode.Common, allowEmpty: true);
        RecoverToClosingParenthesis();
        var close = CloseGroup(opening);
        return new(name, new(opening.Start, close.End), arguments);
    }

    private ODataQueryOption ParseOption(int start, bool nested, int depth)
    {
        int nameStart = Math.Max(start, current.Span.Start);
        while (!AtOptionBoundary(nested) && !IsOptionEquals(nested)) Advance();
        var name = new UrlSpan(nameStart, Math.Max(nameStart, previousEnd));
        var kind = GetOptionKind(name.Slice(text));
        if (!IsOptionEquals(nested))
        {
            // Keep an insertion point after '?' or ';' even when the name is missing.
            if (name.Start == name.End) name = new(start, current.Span.Start);
            return new(name, null, kind);
        }

        if (kind == ODataOptionKind.Other)
        {
            int opaqueStart = current.Span.End;
            current = lexer.NextAfterOpaqueValue(nested);
            previousEnd = current.Span.Start;
            return new(name, new(opaqueStart, current.Span.Start), kind);
        }

        int valueStart = Advance().Span.End;
        ODataProjectionItem[]? projection = null;
        ODataExpression[]? expressions = null;
        if (depth < MaxDepth)
        {
            switch (kind)
            {
                case ODataOptionKind.Select:
                case ODataOptionKind.Expand:
                    projection = ParseProjection(valueStart, depth + 1);
                    break;
                case ODataOptionKind.OrderBy:
                    expressions = ParseExpressionList(depth + 1, ExpressionMode.Common, allowEmpty: false, allowDirection: true);
                    break;
                case ODataOptionKind.Compute:
                    expressions = ParseExpressionList(depth + 1, ExpressionMode.Compute, allowEmpty: false);
                    break;
                case ODataOptionKind.Filter:
                case ODataOptionKind.Alias:
                case ODataOptionKind.Scalar:
                    expressions = [ParseExpression(depth + 1, ExpressionMode.Common)];
                    break;
                case ODataOptionKind.Search:
                    expressions = [ParseExpression(depth + 1, ExpressionMode.Search)];
                    break;
                case ODataOptionKind.Apply:
                    expressions = [ParseExpression(depth + 1, ExpressionMode.Apply)];
                    break;
            }
        }
        SkipValue(nested);
        return new(name, new(valueStart, current.Span.Start), kind, projection, expressions);
    }

    private ODataProjectionItem[] ParseProjection(int start, int depth)
    {
        var items = new List<ODataProjectionItem>();
        while (true)
        {
            var path = new List<ODataPathSegment>();
            while (!AtProjectionBoundary && current.Kind != ODataTokenKind.Open)
            {
                if (current.Kind == ODataTokenKind.Slash) Advance();
                else path.Add(ParseSegment(projection: true));
            }
            ODataOptionGroup? group = current.Kind == ODataTokenKind.Open ? ParseOptionGroup(depth) : null;
            // Retain every list item's extent, including an empty item after a comma.
            while (!AtProjectionBoundary) Advance();
            items.Add(new(new(start, current.Span.Start), path.ToArray(), group));
            if (current.Kind != ODataTokenKind.Comma) break;
            start = Advance().Span.End;
        }
        return items.ToArray();
    }

    private ODataOptionGroup ParseOptionGroup(int depth)
    {
        var opening = Advance().Span;
        int start = opening.End;
        var options = new List<ODataQueryOption>();
        while (true)
        {
            options.Add(ParseOption(start, nested: true, depth));
            if (current.Kind != ODataTokenKind.Semicolon) break;
            start = Advance().Span.End;
        }
        int end = current.Span.Start;
        bool closed = current.Kind == ODataTokenKind.Close;
        CloseGroup(opening);
        return new(new(opening.End, end), options.ToArray(), closed);
    }

    private bool IsRawSlash => current is { Kind: ODataTokenKind.Slash, IsEncoded: false };
    private bool AtEnd => current.Kind is ODataTokenKind.End or ODataTokenKind.Fragment;
    private bool AtProjectionBoundary => AtOptionBoundary(nested: true) ||
        current.Kind is ODataTokenKind.Comma or ODataTokenKind.Ampersand;

    private bool AtOptionBoundary(bool nested) => AtEnd || (nested
        ? current.Kind is ODataTokenKind.Close or ODataTokenKind.Semicolon
        : current.Kind == ODataTokenKind.Ampersand);

    private bool IsOptionEquals(bool nested) => current.Kind == ODataTokenKind.Equals && (nested || !current.IsEncoded);

    private void SkipValue(bool nested)
    {
        int groups = 0;
        while (!AtEnd && !(groups == 0 && AtOptionBoundary(nested)))
        {
            if (current.Kind == ODataTokenKind.Open) groups++;
            else if (current.Kind == ODataTokenKind.Close && groups > 0) groups--;
            Advance();
        }
    }

    private void RecoverToClosingParenthesis()
    {
        int groups = 0;
        while (!AtEnd && current.Kind is not (ODataTokenKind.Question or ODataTokenKind.Ampersand or ODataTokenKind.Semicolon))
        {
            if (current.Kind == ODataTokenKind.Close && groups == 0) break;
            if (current.Kind == ODataTokenKind.Open) groups++;
            else if (current.Kind == ODataTokenKind.Close) groups--;
            Advance();
        }
    }

    private UrlSpan CloseGroup(UrlSpan opening)
    {
        if (current.Kind == ODataTokenKind.Close) return Advance().Span;
        Report(opening, "Missing closing parenthesis in the OData URL.");
        return new(current.Span.Start, current.Span.Start);
    }

    private ODataToken Advance()
    {
        var value = current;
        if (!value.IsClosed) Report(value.Span, "Unterminated literal or placeholder in the OData URL.");
        previousEnd = value.Span.End;
        current = lexer.Next();
        return value;
    }

    private void Report(UrlSpan span, string message)
    {
        if ((errors?.Count ?? 0) < 20) (errors ??= []).Add(new(span, message));
    }

    private static ODataOptionKind GetOptionKind(ReadOnlySpan<char> name)
    {
        if (!name.IsEmpty && ODataUrlLexer.ReadCharacter(name, 0, out _) == '@') return ODataOptionKind.Alias;
        if (ODataUrlSyntax.TextEquals(name, "$select")) return ODataOptionKind.Select;
        if (ODataUrlSyntax.TextEquals(name, "$expand")) return ODataOptionKind.Expand;
        if (ODataUrlSyntax.TextEquals(name, "$filter")) return ODataOptionKind.Filter;
        if (ODataUrlSyntax.TextEquals(name, "$orderby")) return ODataOptionKind.OrderBy;
        if (ODataUrlSyntax.TextEquals(name, "$compute")) return ODataOptionKind.Compute;
        if (ODataUrlSyntax.TextEquals(name, "$search")) return ODataOptionKind.Search;
        if (ODataUrlSyntax.TextEquals(name, "$apply")) return ODataOptionKind.Apply;
        if (ODataUrlSyntax.TextEquals(name, "$top") || ODataUrlSyntax.TextEquals(name, "$skip") ||
            ODataUrlSyntax.TextEquals(name, "$count") || ODataUrlSyntax.TextEquals(name, "$levels") ||
            ODataUrlSyntax.TextEquals(name, "$index")) return ODataOptionKind.Scalar;
        return ODataOptionKind.Other;
    }
}
