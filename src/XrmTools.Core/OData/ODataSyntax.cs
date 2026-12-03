#nullable enable
namespace XrmTools.OData;

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using XrmTools.Cli;

internal enum ODataSyntaxKind
{
    Heading,
    Comment,
    NameDirective,
    IfDirective,
    AssertDirective,
    VariableDeclaration,
    VariableReference,
    HttpMethod,
    RequestTarget,
    HttpVersion,
    HeaderName,
    HeaderValue,
    JsonProperty,
    JsonString,
    JsonEscape,
    JsonNumber,
    JsonKeyword,
    JsonPunctuation,
    UrlPath,
    UrlKeyword,
    UrlFunction,
    UrlString,
    UrlNumber,
    UrlOperator,
    UrlPunctuation
}

/// <summary>A nonempty, UTF-16 range in the original document (not normalized text).</summary>
internal readonly struct ODataSyntaxSpan(int start, int length, ODataSyntaxKind kind)
{
    public int Start { get; } = start;
    public int Length { get; } = length;
    public int End => Start + Length;
    public ODataSyntaxKind Kind { get; } = kind;
}

/// <summary>
/// Tolerant lexical scanning only; does not validate or execute requests. Section, header and
/// body transitions match ODataDocument, including malformed request lines and body delimiters.
/// </summary>
internal static class ODataSyntax
{
    private static readonly string[] Methods = ["GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS"];
    private static readonly Regex Reference = new(@"\{\{[^{}]*(?:\}\}|$)", RegexOptions.Compiled);
    private static readonly Regex Declaration = new(@"^@[A-Za-z_][A-Za-z0-9_]*", RegexOptions.Compiled);
    private static readonly Regex Directive = new(@"^@name(?![A-Za-z0-9_])", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Version = new(@"\s+(HTTP/(?:\d+(?:\.\d*)?)?)$", RegexOptions.Compiled);
    private static readonly Regex RequestLine = new(@"^(GET|POST|PUT|PATCH|DELETE|HEAD|OPTIONS)\s+(\S.*?)(?:\s+HTTP/(\d+(?:\.\d+)?))?$", RegexOptions.Compiled);

    public static bool IsHeading(string trimmed) => trimmed.StartsWith("###", StringComparison.Ordinal);
    public static bool IsComment(string trimmed) => trimmed.StartsWith("#", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal);
    public static bool IsLineComment(string trimmed) => trimmed.StartsWith("//", StringComparison.Ordinal);
    public static bool IsJsonMediaType(string value)
    {
        int separator = value.IndexOf(';');
        string mediaType = (separator < 0 ? value : value.Substring(0, separator)).Trim();
        return mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
            mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase);
    }
    public static bool IsNameDirective(string comment) => Directive.IsMatch(comment);
    public static bool IsIfDirective(string value) => value.StartsWith("@if", StringComparison.Ordinal) && (value.Length == 3 || !(char.IsLetterOrDigit(value[3]) || value[3] == '_'));
    public static bool IsAssertDirective(string value) => value.StartsWith("@assert", StringComparison.Ordinal) && (value.Length == 7 || !(char.IsLetterOrDigit(value[7]) || value[7] == '_'));
    public static Match MatchRequestLine(string trimmed) => RequestLine.Match(trimmed);
    public static bool TryContinueTarget(string previous, string trimmed, int indentation, int queryIndentation,
        bool hasQuery, out bool startsOption, out bool separate)
    {
        startsOption = separate = false;
        if (trimmed.Length == 0 || IsComment(trimmed)) return false;
        char first = trimmed[0];
        startsOption = indentation > 0 && first == (hasQuery ? '&' : '?');
        if (!startsOption)
        {
            if (!hasQuery || first is '?' or '&' ||
                (indentation <= queryIndentation && !(first == ')' && indentation == queryIndentation)))
                return false;
            if (MatchRequestLine(trimmed).Success) return false;
        }

        var lexer = new ODataUrlLexer(previous.AsSpan(), 0);
        var last = lexer.Next();
        ODataToken beforeLast = default;
        for (var next = lexer.Next(); next.Kind != ODataTokenKind.End; next = lexer.Next())
        {
            beforeLast = last;
            last = next;
        }
        if (!last.IsClosed || last.Kind == ODataTokenKind.Fragment) return false;

        int colon = trimmed.IndexOf(':');
        if (!startsOption && colon > 0 && IsHeaderName(trimmed.Substring(0, colon).TrimEnd()) &&
            !(last.Kind == ODataTokenKind.Open && beforeLast.Span.Slice(previous) is "any" or "all"))
            return false;

        var firstToken = new ODataUrlLexer(trimmed.AsSpan(), 0).Next();
        separate = !startsOption &&
            last.Kind is not (ODataTokenKind.Open or ODataTokenKind.Slash or ODataTokenKind.Equals or
                ODataTokenKind.Colon or ODataTokenKind.Comma or ODataTokenKind.Semicolon) &&
            firstToken.Kind is not (ODataTokenKind.Close or ODataTokenKind.Slash or ODataTokenKind.Equals or
                ODataTokenKind.Colon or ODataTokenKind.Comma or ODataTokenKind.Semicolon) &&
            (firstToken.Kind != ODataTokenKind.Open || IsUrlOperator(last.Span.Slice(previous)));
        return true;
    }

    public static bool HasTargetQuery(string target)
    {
        int question = target.IndexOf('?');
        if (question < 0) return false;
        // A question mark inside a quoted key or an editor substitution is data.
        char quote = '\0';
        for (int i = 0; i < target.Length; i++)
        {
            char character = target[i];
            if (character == '{' && i + 1 < target.Length && target[i + 1] == '{')
            {
                int close = target.IndexOf("}}", i + 2, StringComparison.Ordinal);
                if (close < 0) return false;
                i = close + 1;
            }
            else if (character == quote) quote = '\0';
            else if (quote == '\0')
            {
                if (character is '\'' or '"') quote = character;
                else if (character == '?') return true;
                else if (character == '#') return false;
            }
        }
        return false;
    }

    /// <summary>
    /// Returns ordered, nonoverlapping spans. Incomplete declarations, method prefixes,
    /// versions, header names and placeholders are retained for editing. Placeholders take
    /// precedence over enclosing syntax, even in bodies, comments and headings.
    /// </summary>
    public static IReadOnlyList<ODataSyntaxSpan> Scan(string text, bool classifyUrl = true)
    {
        if (text == null) throw new ArgumentNullException(nameof(text));
        var result = new List<ODataSyntaxSpan>();
        bool request = false, body = false;
        bool continuingGet = false, hasQuery = false;
        int queryIndentation = 0;
        string previousTargetPart = "";
        bool jsonBody = false, firstBodyLine = true, jsonFinished = false;
        bool allowsBodyComments = true;
        int jsonDepth = 0;
        for (int offset = 0; offset < text.Length;)
        {
            int end = offset;
            while (end < text.Length && text[end] != '\r' && text[end] != '\n') end++;
            var line = text.Substring(offset, end - offset);
            int start = 0, length = line.Length;
            while (start < length && char.IsWhiteSpace(line[start])) start++;
            while (length > start && char.IsWhiteSpace(line[length - 1])) length--;
            var trimmed = line.Substring(start, length - start);
            var tokens = new List<ODataSyntaxSpan>();
            void Add(int at, int count, ODataSyntaxKind kind)
            {
                if (count > 0) tokens.Add(new(offset + at, count, kind));
            }

            if (IsHeading(trimmed))
            {
                Add(start, trimmed.Length, ODataSyntaxKind.Heading);
                request = body = false;
                continuingGet = hasQuery = jsonBody = false;
                allowsBodyComments = true;
                firstBodyLine = true;
                jsonFinished = false;
                jsonDepth = 0;
            }
            else if (body && allowsBodyComments && IsLineComment(trimmed))
                Add(start, trimmed.Length, ODataSyntaxKind.Comment);
            else if (body)
            {
                if (trimmed.Length != 0 && firstBodyLine)
                {
                    if ((trimmed[0] == '{' && !trimmed.StartsWith("{{", StringComparison.Ordinal)) || trimmed[0] == '[')
                        jsonBody = true;
                    firstBodyLine = false;
                }
                if (jsonBody && !jsonFinished && trimmed.Length != 0)
                    jsonFinished = ScanJson(line, text, offset, Add, ref jsonDepth);
            }
            else if (trimmed.Length == 0)
            {
                if (request) body = true;
                continuingGet = false;
            }
            else if (IsComment(trimmed))
            {
                int markerLength = trimmed[0] == '#' ? 1 : 2;
                int directiveStart = start + markerLength;
                while (directiveStart < length && char.IsWhiteSpace(line[directiveStart])) directiveStart++;
                var directiveText = line.Substring(directiveStart, length - directiveStart);
                var directive = Directive.Match(directiveText);
                if (!request && IsIfDirective(directiveText))
                {
                    Add(start, directiveStart - start, ODataSyntaxKind.Comment);
                    Add(directiveStart, 3, ODataSyntaxKind.IfDirective);
                    Add(directiveStart + 3, length - directiveStart - 3, ODataSyntaxKind.Comment);
                }
                else if (!request && IsAssertDirective(directiveText))
                {
                    Add(start, directiveStart - start, ODataSyntaxKind.Comment);
                    Add(directiveStart, 7, ODataSyntaxKind.AssertDirective);
                    Add(directiveStart + 7, length - directiveStart - 7, ODataSyntaxKind.Comment);
                }
                else
                if (!request && directive.Success)
                {
                    Add(start, directiveStart - start, ODataSyntaxKind.Comment);
                    Add(directiveStart, directive.Length, ODataSyntaxKind.NameDirective);
                    Add(directiveStart + directive.Length, length - directiveStart - directive.Length, ODataSyntaxKind.Comment);
                }
                else Add(start, trimmed.Length, ODataSyntaxKind.Comment);
            }
            else if (!request && trimmed[0] == '@')
            {
                var declaration = Declaration.Match(trimmed);
                Add(start, declaration.Success ? declaration.Length : 1, ODataSyntaxKind.VariableDeclaration);
            }
            else if (!request)
            {
                // The parser enters headers even when the first request line is invalid.
                request = true;
                int methodEnd = start;
                while (methodEnd < length && !char.IsWhiteSpace(line[methodEnd])) methodEnd++;
                var method = line.Substring(start, methodEnd - start);
                var match = MatchRequestLine(trimmed);
                continuingGet = match.Success && method == "GET";
                previousTargetPart = continuingGet ? match.Groups[2].Value : "";
                hasQuery = continuingGet && HasTargetQuery(previousTargetPart);
                queryIndentation = start;
                if (Array.Exists(Methods, supported => supported.StartsWith(method, StringComparison.Ordinal)))
                {
                    Add(start, method.Length, ODataSyntaxKind.HttpMethod);
                    int targetStart = methodEnd;
                    while (targetStart < length && char.IsWhiteSpace(line[targetStart])) targetStart++;
                    int targetEnd = length;
                    var version = Version.Match(line.Substring(methodEnd, length - methodEnd));
                    if (version.Success)
                    {
                        targetEnd = methodEnd + version.Index;
                        Add(methodEnd + version.Groups[1].Index, version.Groups[1].Length, ODataSyntaxKind.HttpVersion);
                    }
                    while (targetEnd > targetStart && char.IsWhiteSpace(line[targetEnd - 1])) targetEnd--;
                    if (classifyUrl) ScanUrl(line.AsSpan(targetStart, targetEnd - targetStart), targetStart, query: false, Add);
                    else Add(targetStart, targetEnd - targetStart, ODataSyntaxKind.RequestTarget);
                }
            }
            else if (continuingGet && TryContinueTarget(previousTargetPart, trimmed, start, queryIndentation,
                hasQuery, out bool startsOption, out _))
            {
                if (classifyUrl) ScanUrl(trimmed.AsSpan(), start, query: true, Add);
                else Add(start, trimmed.Length, ODataSyntaxKind.RequestTarget);
                hasQuery = true;
                if (startsOption) queryIndentation = start;
                previousTargetPart = trimmed;
            }
            else
            {
                continuingGet = false;
                int colon = line.IndexOf(':');
                if (colon > 0)
                {
                    int headerEnd = colon;
                    while (headerEnd > start && char.IsWhiteSpace(line[headerEnd - 1])) headerEnd--;
                    Add(start, headerEnd - start, ODataSyntaxKind.HeaderName);
                    int valueStart = colon + 1;
                    while (valueStart < length && char.IsWhiteSpace(line[valueStart])) valueStart++;
                    Add(valueStart, length - valueStart, ODataSyntaxKind.HeaderValue);
                    if (headerEnd > start && line.Substring(start, headerEnd - start).Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                    {
                        allowsBodyComments = jsonBody = IsJsonMediaType(line.Substring(valueStart, length - valueStart));
                    }
                }
                else if (colon < 0 && IsHeaderName(trimmed))
                    Add(start, trimmed.Length, ODataSyntaxKind.HeaderName);
            }

            var references = Reference.Matches(line);
            foreach (var token in tokens)
            {
                int cursor = token.Start;
                foreach (Match match in references)
                {
                    int referenceStart = offset + match.Index, referenceEnd = referenceStart + match.Length;
                    if (referenceEnd <= cursor) continue;
                    if (referenceStart >= token.End) break;
                    if (referenceStart > cursor) result.Add(new(cursor, referenceStart - cursor, token.Kind));
                    cursor = Math.Min(token.End, referenceEnd);
                }
                if (cursor < token.End) result.Add(new(cursor, token.End - cursor, token.Kind));
            }
            foreach (Match match in references)
                result.Add(new(offset + match.Index, match.Length, ODataSyntaxKind.VariableReference));

            offset = end;
            if (offset < text.Length && text[offset] == '\r') offset++;
            if (offset < text.Length && text[offset] == '\n') offset++;
        }
        result.Sort((left, right) => left.Start.CompareTo(right.Start));
        return result.AsReadOnly();
    }

    private static void ScanUrl(ReadOnlySpan<char> source, int offset, bool query, Action<int, int, ODataSyntaxKind> add)
    {
        var lexer = new ODataUrlLexer(source, 0);
        var token = lexer.Next();
        while (token.Kind != ODataTokenKind.End)
        {
            var next = lexer.Next();
            var word = source.Slice(token.Span.Start, token.Span.End - token.Span.Start);
            if (token.Kind is ODataTokenKind.Question or ODataTokenKind.Ampersand) query = true;
            var kind = token.Kind switch
            {
                ODataTokenKind.Word => WordKind(word, next.Kind, query),
                ODataTokenKind.Literal => ODataSyntaxKind.UrlString,
                ODataTokenKind.Placeholder => ODataSyntaxKind.RequestTarget,
                ODataTokenKind.Fragment => ODataSyntaxKind.Comment,
                _ => ODataSyntaxKind.UrlPunctuation
            };
            add(offset + token.Span.Start, word.Length, kind);
            token = next;
        }
    }

    private static ODataSyntaxKind WordKind(ReadOnlySpan<char> word, ODataTokenKind next, bool query)
    {
        var head = ODataUrlLexer.ReadCharacter(word, 0, out _);
        if (head is '$' or '@') return ODataSyntaxKind.UrlKeyword;
        if (word is "true" or "false" or "null" or "asc" or "desc") return ODataSyntaxKind.UrlKeyword;
        if (query && IsUrlOperator(word)) return ODataSyntaxKind.UrlOperator;
        if (next == ODataTokenKind.Open && (query || word.IndexOf('.') >= 0)) return ODataSyntaxKind.UrlFunction;
        if (head is >= '0' and <= '9' or '+' or '-') return ODataSyntaxKind.UrlNumber;
        return query ? ODataSyntaxKind.RequestTarget : ODataSyntaxKind.UrlPath;
    }

    private static bool IsUrlOperator(ReadOnlySpan<char> word) =>
        word is "eq" or "ne" or "gt" or "ge" or "lt" or "le" or "and" or "or" or "not" or "in" or "has" or
            "add" or "sub" or "mul" or "div" or "divby" or "mod" or "as";

    private static bool ScanJson(string line, string text, int offset, Action<int, int, ODataSyntaxKind> add, ref int depth)
    {
        int index = 0;
        while (index < line.Length)
        {
            int start = index++;
            char character = line[start];
            if (character == '{' && index < line.Length && line[index] == '{')
            {
                int close = line.IndexOf("}}", index + 1, StringComparison.Ordinal);
                index = close < 0 ? line.Length : close + 2;
                continue;
            }
            if (character == '"')
            {
                bool closed = false;
                while (index < line.Length)
                {
                    char next = line[index++];
                    if (next == '\\' && index < line.Length) index++;
                    else if (next == '"') { closed = true; break; }
                }
                int colon = offset + index;
                while (colon < text.Length && char.IsWhiteSpace(text[colon])) colon++;
                if (closed && colon < text.Length && text[colon] == ':')
                    add(start, index - start, ODataSyntaxKind.JsonProperty);
                else
                    AddJsonStringSpans(line, start, index, add);
            }
            else if (character == '-' || character is >= '0' and <= '9')
            {
                while (index < line.Length && line[index] is >= '0' and <= '9' or '.' or 'e' or 'E' or '+' or '-') index++;
                add(start, index - start, ODataSyntaxKind.JsonNumber);
            }
            else if (char.IsLetter(character))
            {
                while (index < line.Length && char.IsLetterOrDigit(line[index])) index++;
                if (line.Substring(start, index - start) is "true" or "false" or "null")
                    add(start, index - start, ODataSyntaxKind.JsonKeyword);
            }
            else if (character is '{' or '}' or '[' or ']' or ':' or ',')
            {
                add(start, 1, ODataSyntaxKind.JsonPunctuation);
                if (character is '{' or '[') depth++;
                if ((character is '}' or ']') && --depth <= 0) return true;
            }
        }
        return depth == 0;
    }

    private static void AddJsonStringSpans(string line, int start, int end, Action<int, int, ODataSyntaxKind> add)
    {
        int run = start;
        for (int i = start + 1; i + 1 < end; i++)
        {
            if (line[i] != '\\') continue;
            add(run, i - run, ODataSyntaxKind.JsonString);
            int length = line[i + 1] == 'u' && i + 6 <= end &&
                Uri.IsHexDigit(line[i + 2]) && Uri.IsHexDigit(line[i + 3]) &&
                Uri.IsHexDigit(line[i + 4]) && Uri.IsHexDigit(line[i + 5]) ? 6 : 2;
            add(i, length, ODataSyntaxKind.JsonEscape);
            i += length - 1;
            run = i + 1;
        }
        add(run, end - run, ODataSyntaxKind.JsonString);
    }

    private static bool IsHeaderName(string value)
    {
        foreach (char c in value)
            if (!(c >= 'A' && c <= 'Z') && !(c >= 'a' && c <= 'z') && !(c >= '0' && c <= '9') && "!#$%&'*+-.^_`|~".IndexOf(c) < 0)
                return false;
        return value.Length > 0;
    }
}
