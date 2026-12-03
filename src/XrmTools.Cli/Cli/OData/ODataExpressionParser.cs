namespace XrmTools.Cli;

internal ref partial struct ODataUrlParser
{
    private enum ExpressionMode { Common, Search, Apply, Compute }

    private ODataExpression[] ParseExpressionList(int depth, ExpressionMode mode, bool allowEmpty, bool allowDirection = false)
    {
        if (allowEmpty && current.Kind == ODataTokenKind.Close) return [];
        var items = new List<ODataExpression>();
        while (true)
        {
            var item = ParseExpression(depth, mode);
            if (allowDirection && (AtWord("asc") || AtWord("desc")))
            {
                var modifier = Advance().Span;
                item = new(ODataExpressionKind.Unary, new(item.Span.Start, modifier.End), modifier, Left: item);
            }
            items.Add(item);
            if (current.Kind != ODataTokenKind.Comma) break;
            Advance();
        }
        return items.ToArray();
    }

    private ODataExpression ParseExpression(int depth, ExpressionMode mode, int minimumPrecedence = 1)
    {
        if (depth >= MaxDepth)
        {
            Report(current.Span, "The OData URL exceeds the supported nesting depth.");
            return Missing();
        }

        var left = ParseOperand(depth, mode);
        if (left.Kind == ODataExpressionKind.Missing) return left;
        while (true)
        {
            var (precedence, kind, implicitOperator) = GetOperator(mode);
            if (precedence < minimumPrecedence) break;
            var operation = implicitOperator ? new UrlSpan(left.Span.End, current.Span.Start) : Advance().Span;
            var right = ParseExpression(depth + 1, mode, precedence + 1);
            if (right.Kind == ODataExpressionKind.Missing)
                Report(operation, "Expected an expression after this operator.");
            left = new(kind, new(left.Span.Start, Math.Max(operation.End, right.Span.End)), operation, left, right);
            if (right.Kind == ODataExpressionKind.Missing) break;
        }
        return left;
    }

    private ODataExpression ParseOperand(int depth, ExpressionMode mode)
    {
        if (AtWord(mode == ExpressionMode.Search ? "NOT" : "not") ||
            mode != ExpressionMode.Search && current.Kind == ODataTokenKind.Minus)
        {
            var operation = Advance().Span;
            var operand = ParseExpression(depth + 1, mode, 9);
            if (operand.Kind == ODataExpressionKind.Missing)
                Report(operation, "Expected an expression after this operator.");
            return new(ODataExpressionKind.Unary, new(operation.Start, operand.Span.End), operation, Right: operand);
        }
        if (current.Kind == ODataTokenKind.Open)
        {
            var opening = Advance().Span;
            var children = ParseExpressionList(depth + 1, mode, allowEmpty: false);
            RecoverToClosingParenthesis();
            var close = CloseGroup(opening);
            return new(ODataExpressionKind.Parenthesized, new(opening.Start, close.End), opening, Items: children);
        }
        if (current.Kind is not (ODataTokenKind.Word or ODataTokenKind.Literal or ODataTokenKind.Placeholder))
            return Missing();

        var token = Advance();
        var kind = token.Kind switch
        {
            ODataTokenKind.Placeholder => ODataExpressionKind.Placeholder,
            ODataTokenKind.Literal => ODataExpressionKind.Literal,
            _ when mode != ExpressionMode.Search && IsLiteral(token.Span) => ODataExpressionKind.Literal,
            _ => ODataExpressionKind.Name
        };
        if (kind == ODataExpressionKind.Name && mode != ExpressionMode.Search &&
            current.Kind == ODataTokenKind.Literal && current.Span.Start == token.Span.End)
        {
            // Typed literals keep both the qualified type and the quoted payload.
            var payload = Advance().Span;
            return new(ODataExpressionKind.Literal, new(token.Span.Start, payload.End), token.Span);
        }
        if (kind == ODataExpressionKind.Name && mode != ExpressionMode.Search && current.Kind == ODataTokenKind.Open)
        {
            var opening = Advance().Span;
            var arguments = ParseExpressionList(depth + 1, mode, allowEmpty: true);
            RecoverToClosingParenthesis();
            var close = CloseGroup(opening);
            return new(ODataExpressionKind.Call, new(token.Span.Start, close.End), token.Span, Items: arguments);
        }
        return new(kind, token.Span, token.Span);
    }

    private (int Precedence, ODataExpressionKind Kind, bool Implicit) GetOperator(ExpressionMode mode)
    {
        const ODataExpressionKind binary = ODataExpressionKind.Binary;
        if (mode == ExpressionMode.Search)
        {
            if (AtWord("OR")) return (2, binary, false);
            if (AtWord("AND")) return (3, binary, false);
            return current.Kind is ODataTokenKind.Word or ODataTokenKind.Literal or ODataTokenKind.Placeholder or ODataTokenKind.Open
                ? (3, binary, true) : default;
        }
        if (current.Kind == ODataTokenKind.Slash) return (11, ODataExpressionKind.Member, false);
        if (current.Kind == ODataTokenKind.Colon) return (1, ODataExpressionKind.Lambda, false);
        if (current.Kind == ODataTokenKind.Equals) return (1, ODataExpressionKind.NamedArgument, false);
        if (current.Kind != ODataTokenKind.Word) return default;

        // Most WORD tokens are identifiers. Use span patterns before the escaped spelling fallback.
        var spelling = current.Span.Slice(text);
        int precedence = WordPrecedence(spelling, mode);
        if (precedence == 0 && spelling.Length <= 15 && spelling.Contains('%'))
        {
            Span<char> decoded = stackalloc char[15];
            int length = 0;
            for (int position = 0; position < spelling.Length;)
            {
                decoded[length++] = ODataUrlLexer.ReadCharacter(spelling, position, out int width);
                position += width;
            }
            precedence = WordPrecedence(decoded[..length], mode);
        }
        return (precedence, binary, false);
    }

    private static int WordPrecedence(ReadOnlySpan<char> word, ExpressionMode mode) => word switch
    {
        "as" when mode is ExpressionMode.Apply or ExpressionMode.Compute => 1,
        "or" => 2,
        "and" => 3,
        "eq" or "ne" => 4,
        "with" when mode == ExpressionMode.Apply => 4,
        "gt" or "ge" or "lt" or "le" => 5,
        "add" or "sub" => 6,
        "mul" or "div" or "divby" or "mod" => 7,
        "has" or "in" => 10,
        _ => 0
    };

    private bool AtWord(string expected) => current.Kind == ODataTokenKind.Word &&
        ODataUrlSyntax.TextEquals(current.Span.Slice(text), expected);

    private bool IsLiteral(UrlSpan span)
    {
        var spelling = span.Slice(text);
        char first = ODataUrlLexer.ReadCharacter(spelling, 0, out _);
        return char.IsAsciiDigit(first) || first is '+' or '-' ||
            first == '.' && spelling.Length > 1 && char.IsAsciiDigit(spelling[1]) ||
            spelling is "true" or "false" or "null" or "INF" or "NaN" ||
            spelling.Length == 36 && Guid.TryParseExact(spelling, "D", out _);
    }

    private ODataExpression Missing()
    {
        var span = new UrlSpan(current.Span.Start, current.Span.Start);
        return new(ODataExpressionKind.Missing, span, span);
    }
}
