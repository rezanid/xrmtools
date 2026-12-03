using System;

namespace XrmTools.Cli;

internal readonly record struct UrlSpan(int Start, int End)
{
    public ReadOnlySpan<char> Slice(string text) => text.AsSpan(Start, End - Start);
    public bool ContainsCaret(int offset) => offset >= Start && offset <= End;
}

internal enum ODataTokenKind
{
    End, Word, Literal, Placeholder, Open, Close, Slash, Question, Ampersand, Fragment, Semicolon, Comma, Equals, Colon, Minus
}

internal readonly record struct ODataToken(ODataTokenKind Kind, UrlSpan Span, bool IsEncoded = false, bool IsClosed = true);

internal ref struct ODataUrlLexer(ReadOnlySpan<char> text, int start)
{
    private readonly ReadOnlySpan<char> source = text;
    private int position = start;

    public ODataToken NextAfterOpaqueValue(bool nested)
    {
        while (position < source.Length)
        {
            char character = ReadCharacter(source, position, out int width);
            if ((width == 1 && character is '&' or '#') || (nested && character is ';' or ')'))
                break;
            position += width;
        }
        return Next();
    }

    public ODataToken Next()
    {
        while (position < source.Length && char.IsWhiteSpace(ReadCharacter(source, position, out int whitespace)))
            position += whitespace;

        int startPosition = position;
        if (position == source.Length) return new(ODataTokenKind.End, new(position, position));
        char character = ReadCharacter(source, position, out int width);
        position += width;
        if (character is '\'' or '"')
            return new(ODataTokenKind.Literal, new(startPosition, ReadString(character, out bool closed)), IsClosed: closed);
        if (character == '{' && position < source.Length && ReadCharacter(source, position, out int brace) == '{')
        {
            position += brace;
            bool closed = ReadPlaceholder();
            return new(ODataTokenKind.Placeholder, new(startPosition, position), IsClosed: closed);
        }
        if (character is '[' or '{')
            return new(ODataTokenKind.Literal, new(startPosition, ReadStructured(character, out bool closed)), IsClosed: closed);
        if (character == '-' && (position == source.Length ||
            ReadCharacter(source, position, out _) is not (>= '0' and <= '9') &&
            !source.Slice(position).StartsWith("INF".AsSpan(), StringComparison.Ordinal)))
            return new(ODataTokenKind.Minus, new(startPosition, position));

        var kind = Punctuation(character, width > 1);
        if (kind != ODataTokenKind.Word) return new(kind, new(startPosition, position), width > 1);

        bool numeric = character is >= '0' and <= '9' or '+' or '-';
        while (position < source.Length)
        {
            char next = ReadCharacter(source, position, out width);
            if (char.IsWhiteSpace(next) || next is '\'' or '"' or '[' or '{' ||
                (Punctuation(next, width > 1) != ODataTokenKind.Word && !(numeric && next == ':'))) break;
            position += width;
        }
        return new(ODataTokenKind.Word, new(startPosition, position));
    }

    private int ReadString(char quote, out bool closed)
    {
        while (position < source.Length)
        {
            char character = ReadCharacter(source, position, out int width);
            position += width;
            if (character == '{' && position < source.Length && ReadCharacter(source, position, out int brace) == '{')
            {
                position += brace;
                if (!ReadPlaceholder()) break;
            }
            else if (quote == '"' && character == '\\' && position < source.Length)
            {
                ReadCharacter(source, position, out width);
                position += width;
            }
            else if (character == quote)
            {
                if (quote == '\'' && position < source.Length && ReadCharacter(source, position, out width) == quote)
                    position += width;
                else
                {
                    closed = true;
                    return position;
                }
            }
        }
        closed = false;
        return position;
    }

    private bool ReadPlaceholder()
    {
        while (position < source.Length)
        {
            char character = ReadCharacter(source, position, out int width);
            position += width;
            if (character != '}' || position >= source.Length || ReadCharacter(source, position, out width) != '}')
                continue;
            position += width;
            return true;
        }
        return false;
    }

    private int ReadStructured(char opening, out bool closed)
    {
        Span<char> endings = stackalloc char[64];
        int count = 1;
        endings[0] = opening == '[' ? ']' : '}';
        while (position < source.Length)
        {
            char character = ReadCharacter(source, position, out int width);
            position += width;
            if (character == '"') ReadString(character, out _);
            else if (character is '[' or '{')
            {
                if (count == endings.Length) break;
                endings[count++] = character == '[' ? ']' : '}';
            }
            else if (character is ']' or '}')
            {
                if (character != endings[--count]) break;
                if (count == 0)
                {
                    closed = true;
                    return position;
                }
            }
        }
        closed = false;
        return position;
    }

    private static ODataTokenKind Punctuation(char character, bool encoded) => character switch
    {
        '(' => ODataTokenKind.Open, ')' => ODataTokenKind.Close,
        '/' => ODataTokenKind.Slash, ';' => ODataTokenKind.Semicolon,
        ',' => ODataTokenKind.Comma, '=' => ODataTokenKind.Equals, ':' => ODataTokenKind.Colon,
        '?' when !encoded => ODataTokenKind.Question,
        '&' when !encoded => ODataTokenKind.Ampersand,
        '#' when !encoded => ODataTokenKind.Fragment,
        _ => ODataTokenKind.Word
    };

    public static char ReadCharacter(ReadOnlySpan<char> source, int index, out int width)
    {
        char character = source[index];
        if (character == '%' && index + 2 < source.Length &&
            Hex(source[index + 1]) is >= 0 and var high && Hex(source[index + 2]) is >= 0 and var low)
        {
            width = 3;
            return (char)(high * 16 + low);
        }
        width = 1;
        return character;
    }

    private static int Hex(char character) => character switch
    {
        >= '0' and <= '9' => character - '0',
        >= 'a' and <= 'f' => character - 'a' + 10,
        >= 'A' and <= 'F' => character - 'A' + 10,
        _ => -1
    };
}
