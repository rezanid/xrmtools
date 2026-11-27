#nullable enable
namespace XrmTools.Core.Tests.OData;

using System;
using System.Collections.Generic;
using System.Threading;
using XrmTools.OData;
using Xunit;

public class ODataGuardTests
{
    private static bool Evaluate(ODataDocument doc, ODataCapturedResponse? capture = null) =>
        doc.EvaluateGuards(doc.Requests[0], _ => capture, _ => { }, CancellationToken.None);

    [Theory]
    [InlineData("1 == 1.0", true)]
    [InlineData("2 != 2", false)]
    [InlineData("\"a\" == \"A\"", false)]
    [InlineData("\"x==y\" == \"x==y\"", true)]
    [InlineData("true == true", true)]
    [InlineData("null != false", true)]
    [InlineData("\"1\" == 1", false)]
    [InlineData("\"true\" != true", true)]
    public void ComparesScalars(string expression, bool expected)
    {
        var doc = ODataDocument.Parse("# @if " + expression + "\nGET /a");
        Assert.Equal(expected, Evaluate(doc));
    }

    [Fact]
    public void SelectsTypedScalarsAndTracksCaptures()
    {
        var capture = new ODataCapturedResponse { Body = "{\"x>=y\":5,\"string\":\"5\",\"ok\":true,\"none\":null}", Headers = new Dictionary<string, string> { ["X"] = "5" } };
        var doc = ODataDocument.Parse("@number = {{r.response.body.$['x>=y']}}\n# @if {{number}} == \"5\"\n# @if {{r.response.body.$['x>=y']}} == 5\n# @if {{r.response.body.$.string}} != 5\n# @if {{r.response.body.$.ok}} == true\n# @if {{r.response.body.$.none}} == null\n# @if {{r.response.headers.X}} == \"5\"\nGET /a");
        int count = 0;
        Assert.True(doc.EvaluateGuards(doc.Requests[0], name => { Assert.Equal("r", name); return capture; }, used => { Assert.Same(capture, used); count++; }, CancellationToken.None));
        Assert.Equal(6, count);
    }

    [Fact]
    public void BindsOnlyPreambleAndStopsAtSectionsOrDisabledRequests()
    {
        var doc = ODataDocument.Parse("# @if 1 == 1\n# GET /disabled\n### section\n# @if 2 == 2\nGET /one\nX-Test: value\n\n# @if 1 == 2\n### next\nGET /two");
        Assert.Empty(doc.Errors);
        Assert.Single(doc.Requests[0].Guards);
        Assert.Empty(doc.Requests[1].Guards);
        Assert.Equal("# @if 1 == 2", doc.Requests[0].Body);
        var copy = new ODataRequest();
        copy.Guards.AddRange(doc.Requests[0].Guards);
        doc.Requests[0].Guards.Clear();
        Assert.Single(copy.Guards);
    }

    [Fact]
    public void ReportsEveryMalformedGuardAndScopesFailuresToBoundRequest()
    {
        const string text = "GET /first\n###\n# @if 1 == 2\n# @if bad\n# @if 1 = 2\nGET /second";
        var doc = ODataDocument.Parse(text);
        Assert.Empty(doc.Errors);
        Assert.True(doc.EvaluateGuards(doc.Requests[0], _ => null, _ => { }, CancellationToken.None));
        Assert.Equal(2, ODataDiagnostics.Analyze(text).Count);
        string message = Assert.Throws<FormatException>(() => doc.EvaluateGuards(doc.Requests[1], _ => null, _ => { }, CancellationToken.None)).Message;
        Assert.Contains("Line 4", message);
        Assert.Contains("Line 5", message);
    }

    [Fact]
    public void ReportsReferencesAndHighlightsGuardWithoutChangingBody()
    {
        const string text = "  # @if {{missing}} == 1\r\nGET /x";
        var diagnostic = Assert.Single(ODataDiagnostics.Analyze(text));
        Assert.Equal("missing", text.Substring(diagnostic.Start, diagnostic.Length));
        Assert.Contains(ODataSyntax.Scan(text), span => span.Kind == ODataSyntaxKind.IfDirective && text.Substring(span.Start, span.Length) == "@if");
        Assert.Contains(ODataSyntax.Scan(text), span => span.Kind == ODataSyntaxKind.VariableReference && text.Substring(span.Start, span.Length) == "{{missing}}");
    }

    [Fact]
    public void FingerprintsGuardAndRecursiveDependenciesOnly()
    {
        ODataDocument Doc(string a, string unused, string guard) => ODataDocument.Parse($"@a = {a}\n@b = {{{{a}}}}\n@unused = {unused}\n# @if {{{{b}}}} {guard}\nGET /x");
        var a = Doc("1", "x", "== 1");
        var b = Doc("1", "y", "== 1");
        var c = Doc("2", "x", "== 1");
        var d = Doc("1", "x", "!= 1");
        Assert.Equal(a.Fingerprint(a.Requests[0]), b.Fingerprint(b.Requests[0]));
        Assert.NotEqual(a.Fingerprint(a.Requests[0]), c.Fingerprint(c.Requests[0]));
        Assert.NotEqual(a.Fingerprint(a.Requests[0]), d.Fingerprint(d.Requests[0]));
    }

    [Theory]
    [InlineData("{{r.response.body.$}} == 1", "[1]")]
    [InlineData("{{r.response.body.$}} == 1", "{\"secret\":1}")]
    public void RejectsNonScalarResponse(string expression, string body)
    {
        var doc = ODataDocument.Parse("# @if " + expression + "\nGET /x");
        Assert.Throws<FormatException>(() => Evaluate(doc, new ODataCapturedResponse { Body = body }));
    }

    [Fact]
    public void NestedExpansionErrorsNeverRevealResolvedData()
    {
        var doc = ODataDocument.Parse("@secret = {{private-value}}\n# @if {{secret}} == 1\nGET /x");
        Assert.DoesNotContain("private-value", Assert.Throws<FormatException>(() => Evaluate(doc)).Message);
        Assert.DoesNotContain("private-value", Assert.Throws<FormatException>(() => doc.Fingerprint(doc.Requests[0])).Message);
    }

    [Theory]
    [InlineData("1 < 2")]
    [InlineData("1 <= 2")]
    [InlineData("1 > 2")]
    [InlineData("1 >= 2")]
    [InlineData("1 = 2")]
    [InlineData("abc == abc")]
    [InlineData("'a' == 'a'")]
    [InlineData("prefix{{v}} == 1")]
    [InlineData("{{v}}suffix == 1")]
    [InlineData("[1] == [1]")]
    [InlineData("01 == 1")]
    [InlineData("\"bad\\q\" == \"bad\"")]
    [InlineData("\"bad\\u12x4\" == \"bad\"")]
    [InlineData("\"unclosed == 1")]
    [InlineData("{{r.response.body.$[-1]}} == 1")]
    [InlineData("{{bad name}} == 1")]
    public void InvalidSyntaxIsDiagnosedEvenAfterFalse(string expression)
    {
        var text = "# @if false == true\n# @if " + expression + "\nGET /x";
        var doc = ODataDocument.Parse(text);
        Assert.NotEmpty(ODataDiagnostics.Analyze(text));
        Assert.Throws<FormatException>(() => Evaluate(doc));
    }

    [Theory]
    [InlineData("5")]
    [InlineData("true")]
    [InlineData("null")]
    public void DocumentAndEnvironmentReferencesRemainStrings(string value)
    {
        var doc = ODataDocument.Parse("@v = " + value + "\n# @if {{v}} == \"" + value + "\"\n# @if {{env}} == \"" + value + "\"\nGET /x");
        doc.SetEnvironmentVariables(new Dictionary<string, string> { ["env"] = value });
        Assert.True(Evaluate(doc));
        var unequal = ODataDocument.Parse("@v = " + value + "\n# @if {{v}} != " + value + "\nGET /x");
        Assert.True(Evaluate(unequal));
    }

    [Fact]
    public void JsonStringsDecodeEscapesAndExpandReferences()
    {
        var doc = ODataDocument.Parse("@v = world\n# @if \"hi {{v}}\\n\\u263a\\/\\\"\\\\\" == \"hi world\\n\u263a/\\\"\\\\\"\nGET /x");
        Assert.True(Evaluate(doc));
    }

    [Fact]
    public void FingerprintsReferencesDecodedFromJsonEscapes()
    {
        ODataDocument Doc(string value) => ODataDocument.Parse("@v = " + value + "\n# @if \"\\u007b\\u007bv\\u007d\\u007d\" == \"x\"\nGET /x");
        var first = Doc("x");
        var second = Doc("y");
        Assert.True(Evaluate(first));
        Assert.NotEqual(first.Fingerprint(first.Requests[0]), second.Fingerprint(second.Requests[0]));
    }

    [Fact]
    public void MalformedDirectiveWithoutWhitespaceIsDiagnosed()
    {
        var text = "# @if=1\nGET /x";
        var doc = ODataDocument.Parse(text);
        Assert.Single(ODataDiagnostics.Analyze(text));
        Assert.Throws<FormatException>(() => Evaluate(doc));
    }

    [Fact]
    public void BareIfRemainsVariableDeclaration()
    {
        var doc = ODataDocument.Parse("@if = value\nGET /{{if}}");
        Assert.Empty(doc.Requests[0].Guards);
        Assert.Equal("/value", doc.Resolve(doc.Requests[0]).Target);
        Assert.Contains(ODataSyntax.Scan("@if = value"), span => span.Kind == ODataSyntaxKind.VariableDeclaration);
    }

    [Theory]
    [InlineData("1e-100", "0", false)]
    [InlineData("1e100", "10e99", true)]
    [InlineData("1.23456789012345678901234567890123456789", "1.23456789012345678901234567890123456788", false)]
    [InlineData("1234567890123456789012345678901234567890", "123456789012345678901234567890123456789e1", true)]
    [InlineData("-0.000e999", "0", true)]
    [InlineData("1e-1000000000", "10e-1000000001", true)]
    public void ComparesLiteralNumbersExactly(string left, string right, bool equal)
    {
        var doc = ODataDocument.Parse("# @if " + left + " == " + right + "\nGET /x");
        Assert.Equal(equal, Evaluate(doc));
    }

    [Theory]
    [InlineData("1e-100", "0", false)]
    [InlineData("1e100", "10e99", true)]
    [InlineData("1.23456789012345678901234567890123456789", "1.23456789012345678901234567890123456788", false)]
    [InlineData("1234567890123456789012345678901234567890", "123456789012345678901234567890123456789e1", true)]
    public void ComparesCapturedNumbersWithoutFloatingPointRounding(string captured, string literal, bool equal)
    {
        var doc = ODataDocument.Parse("# @if {{r.response.body.$.value[0]}} == " + literal + "\nGET /x");
        Assert.Equal(equal, Evaluate(doc, new ODataCapturedResponse { Body = "{\"other\":1e1000,\"value\":[" + captured + "]}" }));
    }

    [Fact]
    public void DoubleQuotedSelectorKeysInsideStringsRemainInsidePlaceholder()
    {
        var doc = ODataDocument.Parse("# @if \"prefix {{r.response.body.$[\"a==b\"]}} suffix\" == \"prefix 1e100 suffix\"\nGET /x");
        Assert.Empty(ODataDiagnostics.Analyze("# @name r\nGET /r\n###\n# @if \"prefix {{r.response.body.$[\"a==b\"]}} suffix\" == \"prefix 1e100 suffix\"\nGET /x"));
        Assert.True(Evaluate(doc, new ODataCapturedResponse { Body = "{\"a==b\":1e100}" }));
    }

    [Fact]
    public void CapturedStringsCannotBeConfusedWithTaggedNumbers()
    {
        var doc = ODataDocument.Parse("# @if {{r.response.body.$.value}} == \"n:1\"\nGET /x");
        Assert.True(Evaluate(doc, new ODataCapturedResponse { Body = "{\"value\":\"n:1\"}" }));
    }

    [Fact]
    public void OutOfBoundsNumberFailsSafely()
    {
        var doc = ODataDocument.Parse("# @if {{r.response.body.$}} == 1\nGET /x");
        Assert.Throws<FormatException>(() => Evaluate(doc, new ODataCapturedResponse { Body = "1e999999999999999999999999" }));
    }

    [Fact]
    public void HonorsCancellation()
    {
        var doc = ODataDocument.Parse("# @if 1 == 1\nGET /x");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => doc.EvaluateGuards(doc.Requests[0], _ => null, _ => { }, cts.Token));
    }
}
