using System.Globalization;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;

namespace XrmTools.Cli.Tests;

public sealed class ODataAbnfCorpusTests(ITestOutputHelper output)
{
    private const string CorpusSha256 = "B88DE65AD90240EEB5EB8B71FD17A9D3297440E4DE434DFA0456EF77EDCFD1B1";
    private static readonly XNamespace SuiteNamespace = "http://docs.oasis-open.org/odata/ns/testcases";

    [Fact]
    [Trait("Category", "OasisCorpus")]
    public async Task ReportsPublishedOData40Errata03Cases()
    {
        string? path = Environment.GetEnvironmentVariable("XRMTOOLS_ODATA_ABNF_CORPUS");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(path), "Set XRMTOOLS_ODATA_ABNF_CORPUS to the published OASIS XML file.");
        using var stream = File.OpenRead(path!);
        Assert.Equal(CorpusSha256, Convert.ToHexString(SHA256.HashData(stream)));
        stream.Position = 0;
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var suite = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        var cases = suite.Root!.Elements(SuiteNamespace + "TestCase").ToArray();
        Assert.Equal(577, cases.Length);

        var schema = await ODataSchemaBindingTests.ReadCorpusSchemaAsync();
        var rows = new List<Result>(cases.Length);
        for (int i = 0; i < cases.Length; i++)
        {
            var test = cases[i];
            string rule = (string)test.Attribute("Rule")!;
            var input = test.Element(SuiteNamespace + "Input")!.Value;
            int? failAt = (int?)test.Attribute("FailAt");
            try
            {
                rows.Add(Probe(i + 1, rule, input, failAt, schema));
            }
            catch (Exception exception)
            {
                rows.Add(new(i + 1, rule, failAt.HasValue ? "negative" : "positive", "crash", failAt, null,
                    exception.GetType().Name));
            }
        }

        foreach (var group in rows.GroupBy(row => row.Rule, StringComparer.OrdinalIgnoreCase).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var outcomes = group.GroupBy(row => (row.Expected, row.Outcome))
                .Select(result => $"{result.Key.Expected}/{result.Key.Outcome}={result.Count()}");
            output.WriteLine($"{group.Key}: {string.Join(", ", outcomes)}");
        }

        string reportPath = Path.ChangeExtension(Path.GetFullPath(path!), ".results.tsv");
        File.WriteAllLines(reportPath, new[] { "Case\tRule\tExpected\tLayer\tOutcome\tFailAt\tDiagnosticOffset\tDetail" }
            .Concat(rows.Select(row => string.Join('\t', row.Index.ToString(CultureInfo.InvariantCulture), row.Rule,
                row.Expected, GetLayer(row), row.Outcome, row.FailAt?.ToString(CultureInfo.InvariantCulture),
                row.DiagnosticOffset?.ToString(CultureInfo.InvariantCulture), CleanCell(row.Detail)))));
        output.WriteLine($"Case results: {reportPath}");
        Assert.DoesNotContain(rows, row => row.Outcome is "crash" or "invalid-span");
        Assert.Equal(476, rows.Count(row => GetLayer(row) == "valid"));
        Assert.Equal(42, rows.Count(row => GetLayer(row) == "syntax"));
        Assert.Equal(8, rows.Count(row => GetLayer(row) == "schema"));
        Assert.All(rows.Where(row => GetLayer(row) != "outside"), row =>
        {
            string expected = GetLayer(row) switch { "syntax" => "diagnostic", "schema" => "binding-diagnostic", _ => "clean-tree" };
            Assert.True(row.Outcome == expected, $"Case {row.Index} ({row.Rule}): expected {expected}, got {row.Outcome}. {row.Detail}");
        });
    }

    private static Result Probe(int index, string rule, string input, int? failAt, DataverseODataSchema schema)
    {
        string expected = failAt.HasValue ? "negative" : "positive";
        var entry = GetEntry(rule);
        if (entry == Entry.Outside)
            return new(index, rule, expected, "outside", failAt, null, "No equivalent editor URL entry point.");

        string prefix = entry switch
        {
            Entry.Query or Entry.SingleOption => "/Oasis?",
            Entry.Expression or Entry.Literal or Entry.Identifier => "/Oasis?$filter=",
            Entry.Parameter => "/Oasis.Probe(",
            _ => ""
        };
        string text = prefix + input + (entry == Entry.Parameter ? ")" : "");
        var syntax = ODataUrlSyntax.Parse(text);
        var diagnostic = ValidateFragment(rule, input, prefix.Length) ??
            (syntax.Errors.Count != 0 ? syntax.Errors[0] : ODataUrlValidation.FindError(text, syntax, strictUri: true,
                standaloneLambda: rule.Equals("anyExpr", StringComparison.OrdinalIgnoreCase)));
        if (diagnostic is null && entry == Entry.SingleOption && syntax.Query.Count > 1)
        {
            int separator = syntax.Query[0].Value?.End ?? syntax.Query[0].Name.End;
            diagnostic = new ODataUrlError(new(separator, separator + 1), "Expected one standalone query option.");
        }
        if (diagnostic is { } error)
        {
            if (!IsWithin(error.Span, new(0, text.Length)))
                return new(index, rule, expected, "invalid-span", failAt, null, error.Message);
            int relativeOffset = Math.Clamp(error.Span.Start - prefix.Length, 0, input.Length);
            return new(index, rule, expected, "diagnostic", failAt, relativeOffset, error.Message);
        }

        var check = Inspect(entry, syntax, text);
        if (check.Outcome != "clean-tree") return new(index, rule, expected, check.Outcome, failAt, null, check.Detail);
        if (IsSchemaCase(index) || index is 147 or 148 or 150 or 152 or 176 or 177 or 180 or 193 or 194 or 195 or 197 or 458 or 461)
            if (new ODataSchemaBinding(schema, text, allowBareFunctionImports: false).FindError(syntax, 0) is { } bindingError)
                return IsWithin(bindingError.Span, new(prefix.Length, prefix.Length + input.Length)) ?
                    new(index, rule, expected, "binding-diagnostic", failAt, bindingError.Span.Start - prefix.Length, bindingError.Message)
                    : new(index, rule, expected, "invalid-span", failAt, null, bindingError.Message);
        return new(index, rule, expected, check.Outcome, failAt, null, check.Detail);
    }

    // The pinned suite's schema cases need its model to determine what the name or key denotes.
    private static string GetLayer(Result row) => row.Outcome == "outside" ? "outside" : row.FailAt is null ? "valid"
        : IsSchemaCase(row.Index) ? "schema" : "syntax";

    private static bool IsSchemaCase(int index) => index is 125 or 149 or 151 or 153 or 179 or 181 or 196 or 459;

    // These rules specify a particular token type in isolation. The synthetic $filter wrapper
    // cannot tell which EDM type the corpus expects from the spelling alone.
    private static ODataUrlError? ValidateFragment(string rule, string input, int start)
    {
        int offset = rule.ToLowerInvariant() switch
        {
            "binary" when !input.StartsWith("binary'", StringComparison.OrdinalIgnoreCase) => 0,
            "booleanvalue" when input is not ("true" or "false") => 0,
            "datetimeoffsetvalue" when input.IndexOf('T') is >= 0 and var t &&
                input.AsSpan(t + 1).StartsWith("24:") => t + 1,
            "timeofdayvalue" when input.StartsWith("24:", StringComparison.Ordinal) => 0,
            "decimalvalue" when input.EndsWith('.') => input.Length - 1,
            "decimalvalue" when input.AsSpan().TrimStart('+').TrimStart('-').StartsWith(".") => input.IndexOf('.'),
            "guidvalue" when !Guid.TryParseExact(input, "D", out _) => InvalidGuidOffset(input),
            "odataidentifier" when input.Length > 0 && char.IsAsciiDigit(input[0]) => 0,
            "odataidentifier" => input.IndexOf('.'),
            _ => -1
        };
        return offset < 0 ? null : new(new(start + offset, start + Math.Min(offset + 1, input.Length)),
            $"Invalid spelling for the standalone {rule} production.");
    }

    private static int InvalidGuidOffset(string input)
    {
        for (int offset = 0; offset < Math.Min(36, input.Length); offset++)
        {
            if (offset is 8 or 13 or 18 or 23 ? input[offset] != '-' : !char.IsAsciiHexDigit(input[offset]))
                return offset;
        }
        return Math.Min(36, input.Length);
    }

    private static (string Outcome, string Detail) Inspect(Entry entry, ODataUrlSyntax syntax, string text)
    {
        foreach (var segment in syntax.Path)
        {
            if (!IsWithin(segment.Name, new(0, text.Length)) ||
                segment.Arguments is { } arguments && !IsWithin(arguments, new(segment.Name.End, text.Length)))
                return ("invalid-span", "Path segment outside the source.");
            if (segment.Arguments is { } argumentSpan && segment.ArgumentExpressions is { } values)
            {
                if (!ValidExpressions(values, argumentSpan))
                    return ("invalid-span", "Path argument outside its container.");
                if (values.Any(HasMissing))
                    return ("partial-tree", "Missing path argument.");
                int start = values.Length > 0 ? values[^1].Span.End
                    : argumentSpan.Start + WidthAt(text, argumentSpan.Start);
                int end = argumentSpan.End - (argumentSpan.Slice(text).EndsWith("%29", StringComparison.OrdinalIgnoreCase) ? 3 : 1);
                if (start > end || !OnlyWhitespace(text.AsSpan(start, end - start)))
                    return ("partial-tree", "Unmodeled text in a path argument list.");
            }
        }

        var options = InspectOptions(syntax.Query, text, new(0, text.Length));
        if (options is not null) return options.Value;

        if (entry == Entry.SingleOption && syntax.Query.Count != 1)
            return ("partial-tree", "Standalone option split into multiple options.");
        if (entry == Entry.Parameter && (syntax.Path.Count != 1 ||
            syntax.Path[0].ArgumentExpressions is not [{ Kind: ODataExpressionKind.NamedArgument }]))
            return ("partial-tree", "Expected one named argument.");
        if (entry is Entry.Expression or Entry.Literal or Entry.Identifier)
        {
            if (syntax.Query.Count != 1 || syntax.Query[0].Expressions is not [var expression])
                return ("partial-tree", "Expected one expression.");
            if (entry == Entry.Literal && expression.Kind != ODataExpressionKind.Literal ||
                entry == Entry.Identifier && (expression.Kind != ODataExpressionKind.Name || expression.Span.Slice(text).Contains('.')))
                return ("partial-tree", "Unexpected node kind for the standalone grammar rule.");
        }
        return ("clean-tree", "");
    }

    private static (string Outcome, string Detail)? InspectOptions(IEnumerable<ODataQueryOption> options, string text, UrlSpan container)
    {
        foreach (var option in options)
        {
            if (!IsWithin(option.Name, container) ||
                option.Value is { } invalid && !IsWithin(invalid, new(option.Name.End, container.End)))
                return ("invalid-span", "Query option outside its container.");
            if (option.Value is not { } value) continue;
            if (option.Expressions is { Length: > 0 } expressions)
            {
                if (!ValidExpressions(expressions, value)) return ("invalid-span", "Expression outside its source value.");
                if (expressions.Any(HasMissing)) return ("partial-tree", "Missing expression.");
                if (!OnlyWhitespace(text.AsSpan(expressions[^1].Span.End, value.End - expressions[^1].Span.End)))
                    return ("partial-tree", "Unmodeled text after a query expression.");
            }
            if (option.Projection is not { } projection) continue;
            foreach (var item in projection)
            {
                if (!IsWithin(item.Span, value) || item.Path.Any(segment => !IsWithin(segment.Name, item.Span)))
                    return ("invalid-span", "Projection outside its source value.");
                if (item.Group is not { } group) continue;
                if (!IsWithin(group.Span, item.Span)) return ("invalid-span", "Nested option group outside its projection.");
                if (InspectOptions(group.Options, text, group.Span) is { } child) return child;
            }
        }
        return null;
    }

    private static bool ValidExpressions(IEnumerable<ODataExpression> items, UrlSpan parent)
    {
        foreach (var item in items)
            if (!IsWithin(item.Span, parent) || !IsWithin(item.Head, item.Span) ||
                item.Left is { } left && !ValidExpressions([left], item.Span) ||
                item.Right is { } right && !ValidExpressions([right], item.Span) ||
                item.Items is { } children && !ValidExpressions(children, item.Span))
                return false;
        return true;
    }

    private static bool HasMissing(ODataExpression item) => item.Kind == ODataExpressionKind.Missing ||
        item.Left is { } left && HasMissing(left) || item.Right is { } right && HasMissing(right) ||
        item.Items is { } children && children.Any(HasMissing);

    private static bool IsWithin(UrlSpan span, UrlSpan parent) =>
        span.Start >= parent.Start && span.End >= span.Start && span.End <= parent.End;

    private static int WidthAt(string source, int index)
    {
        ODataUrlLexer.ReadCharacter(source, index, out int width);
        return width;
    }

    private static bool OnlyWhitespace(ReadOnlySpan<char> value)
    {
        for (int index = 0; index < value.Length;)
        {
            if (!char.IsWhiteSpace(ODataUrlLexer.ReadCharacter(value, index, out int width))) return false;
            index += width;
        }
        return true;
    }

    private static string CleanCell(string value) => value.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');

    private static Entry GetEntry(string rule) => rule.ToLowerInvariant() switch
    {
        "odatauri" or "odatarelativeuri" or "resourcepath" => Entry.Url,
        "queryoptions" => Entry.Query,
        "customqueryoption" or "deltatoken" or "expand" or "filter" or "orderby" or "select" or "skiptoken" => Entry.SingleOption,
        "anyexpr" or "boolcommonexpr" or "commonexpr" or "firstmemberexpr" or "isofexpr" or "notexpr" or "propertypathexpr" => Entry.Expression,
        "functionparameter" => Entry.Parameter,
        "entitysetname" or "odataidentifier" => Entry.Identifier,
        "binary" or "booleanvalue" or "bytevalue" or "complexinuri" or "datetimeoffsetvalue" or "datevalue" or "decimalvalue" or
        "doublevalue" or "duration" or "enum" or "guidvalue" or "int16value" or "int32value" or "int64value" or
        "nullvalue" or "primitiveliteral" or "sbytevalue" or "singlevalue" or "string" or "timeofdayvalue" => Entry.Literal,
        _ when rule.StartsWith("geo", StringComparison.OrdinalIgnoreCase) => Entry.Literal,
        _ => Entry.Outside
    };

    private enum Entry { Outside, Url, Query, SingleOption, Expression, Parameter, Literal, Identifier }
    private sealed record Result(int Index, string Rule, string Expected, string Outcome, int? FailAt, int? DiagnosticOffset, string Detail);
}
