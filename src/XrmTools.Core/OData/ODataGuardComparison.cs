#nullable enable
namespace XrmTools.OData;

using System;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

internal sealed class ODataGuard(string expression, int line)
{
    public string Expression { get; } = expression;
    public int Line { get; } = line;
}

internal static class ODataGuardComparison
{
    internal readonly record struct Comparison(string Left, string Operator, string Right);
    private static readonly Regex Number = new(@"^-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?$", RegexOptions.CultureInvariant);

    public static Comparison Parse(string expression) => Parse(expression, ValidateOperand, false);

    internal static Comparison Parse(string expression, Action<string> validateLeft, bool selectorLeft)
    {
        bool quoted = false, escaped = false, placeholder = false;
        char bracketQuote = '\0';
        bool bracket = false;
        int operatorIndex = -1;
        for (int i = 0; i < expression.Length; i++)
        {
            char c = expression[i];
            if (selectorLeft && operatorIndex < 0 && !placeholder)
            {
                if (bracketQuote != '\0')
                {
                    if (escaped) escaped = false;
                    else if (c == '\\') escaped = true;
                    else if (c == bracketQuote) bracketQuote = '\0';
                    continue;
                }
                if (bracket && (c == '\'' || c == '"')) { bracketQuote = c; continue; }
                if (c == '[') { bracket = true; continue; }
                if (c == ']') { bracket = false; continue; }
                if (bracket) continue;
            }
            if (placeholder)
            {
                if (c == '}' && i + 1 < expression.Length && expression[i + 1] == '}') { placeholder = false; i++; }
                continue;
            }
            if (c == '{' && i + 1 < expression.Length && expression[i + 1] == '{') { placeholder = true; i++; continue; }
            if (quoted)
            {
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') quoted = false;
                continue;
            }
            if (c == '"') { quoted = true; continue; }
            if (c == '=' || c == '!' || c == '<' || c == '>')
            {
                if (operatorIndex >= 0 || (c != '=' && c != '!') || i + 1 >= expression.Length || expression[i + 1] != '=') throw Invalid();
                operatorIndex = i++;
            }
        }
        if (quoted || placeholder || operatorIndex < 0) throw Invalid();
        string left = expression.Substring(0, operatorIndex).Trim();
        string right = expression.Substring(operatorIndex + 2).Trim();
        validateLeft(left);
        ValidateOperand(right);
        return new(left, expression.Substring(operatorIndex, 2), right);
    }

    private static void ValidateOperand(string operand)
    {
        if (operand.Length == 0 || operand.Length > 65536) throw Invalid();
        if (operand[0] == '"') ValidateReferences(Unquote(operand));
        else
        {
            var match = ODataDocument.Variable.Match(operand);
            if (match.Success && match.Index == 0 && match.Length == operand.Length)
                ValidateReferences(operand);
            else if (operand != "null" && operand != "true" && operand != "false" && !Number.IsMatch(operand))
                throw Invalid();
            else if (Number.IsMatch(operand)) NormalizeNumber(operand);
        }
    }

    private static void ValidateReferences(string value)
    {
        string residue = ODataDocument.Variable.Replace(value, "");
        if (residue.Contains("{{") || residue.Contains("}}")) throw Invalid();
        foreach (Match match in ODataDocument.Variable.Matches(value))
        {
            string key = match.Groups[1].Value.Trim();
            if (key.Contains(".response")) ODataResponseReferences.ValidateSelector(key);
            else if (!Regex.IsMatch(key, @"^(?:[A-Za-z_][A-Za-z0-9_]*|\$[A-Za-z_][A-Za-z0-9_]*)$", RegexOptions.CultureInvariant)) throw Invalid();
        }
    }

    // Strict JSON string decoding, including escaped surrogate pairs and control characters.
    internal static string Unquote(string value)
    {
        if (value.Length < 2 || value[0] != '"' || value[value.Length - 1] != '"') throw Invalid();
        var result = new StringBuilder();
        for (int i = 1; i < value.Length - 1; i++)
        {
            char c = value[i];
            if (c == '{' && i + 1 < value.Length - 1 && value[i + 1] == '{')
            {
                int end = value.IndexOf("}}", i + 2, StringComparison.Ordinal);
                if (end < 0 || end >= value.Length - 1) throw Invalid();
                result.Append(value, i, end + 2 - i);
                i = end + 1;
                continue;
            }
            if (c < 0x20 || c == '"') throw Invalid();
            if (c != '\\') { result.Append(c); continue; }
            if (++i >= value.Length - 1) throw Invalid();
            c = value[i];
            switch (c)
            {
                case '"': case '\\': case '/': result.Append(c); break;
                case 'b': result.Append('\b'); break;
                case 'f': result.Append('\f'); break;
                case 'n': result.Append('\n'); break;
                case 'r': result.Append('\r'); break;
                case 't': result.Append('\t'); break;
                case 'u':
                    if (i + 4 >= value.Length - 1 || !ushort.TryParse(value.Substring(i + 1, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code)) throw Invalid();
                    result.Append((char)code);
                    i += 4;
                    break;
                default: throw Invalid();
            }
        }
        return result.ToString();
    }

    public static bool Evaluate(Comparison comparison, Func<string, JToken> resolve)
    {
        JToken left = resolve(comparison.Left);
        JToken right = resolve(comparison.Right);
        bool equal;
        if (IsNumber(left) && IsNumber(right))
            equal = string.Equals(NormalizeNumber(left.ToString()), NormalizeNumber(right.ToString()), StringComparison.Ordinal);
        else if (left.Type == JTokenType.String && right.Type == JTokenType.String)
            equal = string.Equals(left.Value<string>(), right.Value<string>(), StringComparison.Ordinal);
        else equal = left.Type == right.Type && JToken.DeepEquals(left, right);
        return comparison.Operator == "==" ? equal : !equal;
    }

    internal static JToken ParseScalar(string value)
    {
        if (value == "null") return JValue.CreateNull();
        if (value == "true") return new JValue(true);
        if (value == "false") return new JValue(false);
        if (Number.IsMatch(value)) { NormalizeNumber(value); return new JRaw(value); }
        throw Invalid();
    }

    internal static string NormalizeNumber(string value)
    {
        if (value.Length > 65536 || !Number.IsMatch(value)) throw Invalid();
        int e = value.IndexOfAny(['e', 'E']);
        int end = e < 0 ? value.Length : e;
        long exponent = 0;
        if (e >= 0 && !long.TryParse(value.Substring(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent)) throw Invalid();
        int start = value[0] == '-' ? 1 : 0;
        int dot = value.IndexOf('.', start, end - start);
        var digits = dot < 0 ? value.Substring(start, end - start) : value.Substring(start, dot - start) + value.Substring(dot + 1, end - dot - 1);
        int first = 0;
        while (first < digits.Length && digits[first] == '0') first++;
        if (first == digits.Length) return "0";
        int last = digits.Length - 1;
        while (digits[last] == '0') last--;
        try
        {
            exponent = checked(exponent - (dot < 0 ? 0 : end - dot - 1) + digits.Length - last - 1);
        }
        catch (OverflowException) { throw Invalid(); }
        return (start == 1 ? "-" : "") + digits.Substring(first, last - first + 1) + "e" + exponent.ToString(CultureInfo.InvariantCulture);
    }

    private static bool IsNumber(JToken value) => value.Type == JTokenType.Raw || value.Type == JTokenType.Integer || value.Type == JTokenType.Float;
    internal static FormatException Invalid() => new("Invalid @if comparison; expected JSON scalar operands or references and == or !=.");
}
