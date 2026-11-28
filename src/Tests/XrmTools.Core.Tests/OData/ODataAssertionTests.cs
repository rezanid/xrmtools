#nullable enable
namespace XrmTools.Core.Tests.OData;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using XrmTools.OData;
using Xunit;

public class ODataAssertionTests
{
    private static IReadOnlyList<ODataPreparedAssertion> Prepare(ODataDocument doc, Func<string, ODataCapturedResponse?>? resolver = null, Action<ODataCapturedResponse>? used = null) =>
        doc.PrepareAssertions(doc.Requests[0], resolver ?? (_ => null), used ?? (_ => { }), CancellationToken.None);
    private static IReadOnlyList<ODataAssertionResult> Evaluate(ODataDocument doc, IReadOnlyList<ODataPreparedAssertion> assertions, int status, ODataCapturedResponse response) =>
        doc.EvaluateAssertions(assertions, status, response, CancellationToken.None);

    [Fact]
    public void BindsPreambleCopiesEntriesAndPreservesBodyAndHeaders()
    {
        var doc = ODataDocument.Parse("# @assert status == 200\n# GET /disabled\n### section\n// @assert body.$ == null\nGET /one\nX: value\n# @assert status == 400\n\n# @assert status == 500\n### next\nGET /two");
        var first = doc.Requests[0];
        Assert.Single(first.Assertions);
        Assert.Equal("body.$ == null", first.Assertions[0].Expression);
        Assert.Single(first.Headers);
        Assert.Equal("# @assert status == 500", first.Body);
        Assert.Empty(doc.Requests[1].Assertions);
        var copy = doc.Resolve(first);
        first.Assertions.Clear();
        Assert.Single(copy.Assertions);
    }

    [Theory]
    [InlineData("status = 200")]
    [InlineData("status >= 200")]
    [InlineData("headers.X == 1")]
    [InlineData("{{v}} == 1")]
    [InlineData("body.$[-1] == 1")]
    [InlineData("body.$ == [1]")]
    [InlineData("body.$ == secret")]
    [InlineData("status == 1 == 2")]
    [InlineData("status == \"broken\\q\"")]
    public void InvalidAssertionsAreDiagnosedAndValidatedBeforeFalseGuards(string expression)
    {
        string text = "# @if false == true\n# @assert " + expression + "\nGET /x";
        var doc = ODataDocument.Parse(text);
        Assert.NotEmpty(ODataDiagnostics.Analyze(text));
        Assert.Contains("Line 2", Assert.Throws<FormatException>(() => doc.EvaluateGuards(doc.Requests[0], _ => null, _ => { }, CancellationToken.None)).Message);
        Assert.Throws<FormatException>(() => doc.Resolve(doc.Requests[0]));
    }

    [Fact]
    public void ClassifiesDirectivesAndReportsOrphansWithCorrectOffsets()
    {
        const string text = "  // @assert bad\r\n### next\r\nGET /x";
        var diagnostics = ODataDiagnostics.Analyze(text);
        Assert.Equal(2, diagnostics.Count);
        Assert.Contains(diagnostics, d => d.Message.Contains("must precede"));
        Assert.Contains(diagnostics, d => text.Substring(d.Start, d.Length) == "bad");
        Assert.Contains(ODataSyntax.Scan(text), s => s.Kind == ODataSyntaxKind.AssertDirective && text.Substring(s.Start, s.Length) == "@assert");
    }

    [Fact]
    public void ComparesTypedValuesAndOperatorCharactersInSelectorKeys()
    {
        var doc = ODataDocument.Parse("# @assert status == 200.0\n# @assert body.$['x>=y'] == 1e100\n# @assert body.$[\"a==b\"] != \"5\"\n# @assert body.$.nothing == null\n# @assert body.$.ok == true\nGET /x");
        var results = Evaluate(doc, Prepare(doc), 200, new ODataCapturedResponse { Body = "{\"x>=y\":10e99,\"a==b\":5,\"nothing\":null,\"ok\":true}" });
        Assert.All(results, r => { Assert.True(r.Passed); Assert.Equal(ODataAssertionErrorKind.None, r.ErrorKind); });
    }

    [Fact]
    public void DistinguishesUnavailableAndMissingFromNullAndNonScalar()
    {
        var doc = ODataDocument.Parse("# @assert body.$.missing == null\n# @assert body.$.value == null\n# @assert body.$.value == {{missing}}\n# @assert body.$.object == null\nGET /x");
        var results = Evaluate(doc, Prepare(doc), 200, new ODataCapturedResponse { Body = "{\"value\":null,\"object\":{}}" });
        Assert.Equal(ODataAssertionErrorKind.SelectorMissingOrWrongType, results[0].ErrorKind);
        Assert.True(results[1].Passed);
        Assert.Equal(ODataAssertionErrorKind.ExpectedUnavailable, results[2].ErrorKind);
        Assert.Equal(ODataAssertionErrorKind.NonScalar, results[3].ErrorKind);
        var invalid = Evaluate(doc, Prepare(doc), 200, new ODataCapturedResponse { Body = "{" });
        Assert.Equal(ODataAssertionErrorKind.InvalidJson, invalid[0].ErrorKind);
    }

    [Fact]
    public void ResolvesExpectedBeforeDispatchAndPreviewsNonSensitiveCaptures()
    {
        var capture = new ODataCapturedResponse { Body = "{\"value\":5}", Headers = new Dictionary<string, string> { ["X-Rate-Limit"] = "20" } };
        var doc = ODataDocument.Parse("@v = {{r.response.headers.X-Rate-Limit}}\n# @assert status == {{missing}}\n# @assert body.$ == {{r.response.body.$.value}}\n# @assert body.$ == \"{{v}}\"\nGET /x");
        int count = 0;
        var prepared = Prepare(doc, _ => capture, _ => count++);
        Assert.Equal(2, count);
        capture.Body = "{\"value\":10}";
        var results = Evaluate(doc, prepared, 200, new ODataCapturedResponse { Body = "6" });
        Assert.Equal(3, results.Count);
        Assert.Equal(ODataAssertionErrorKind.ExpectedUnavailable, results[0].ErrorKind);
        Assert.Equal("5", results[1].ExpectedPreview);
        Assert.Equal("\"20\"", results[2].ExpectedPreview);
        Assert.Equal(2, results[1].Line);
        Assert.Throws<FormatException>(() => Prepare(doc, _ => capture, _ => throw new FormatException("principal mismatch")));
    }

    [Fact]
    public void ExpectedErrorsHaveSanitizedDetailedCategoriesAndRegisterFoundCaptures()
    {
        var doc = ODataDocument.Parse("@nested = {{undefined_private}}\n# @assert status == {{nested}}\n# @assert status == {{absent.response.body.$}}\n# @assert status == {{missing.response.body.$.private_key}}\n# @assert status == {{object.response.body.$}}\n# @assert status == {{invalid.response.body.$}}\n# @assert status == {{headers.response.headers.Authorization}}\nGET /x");
        var captures = new Dictionary<string, ODataCapturedResponse>
        {
            ["missing"] = new() { Body = "{\"private_value\":7}" },
            ["object"] = new() { Body = "{\"private_value\":7}" },
            ["invalid"] = new() { Body = "{\"private_value\":" },
            ["headers"] = new() { Headers = new Dictionary<string, string> { ["X-Private"] = "secret-header" } }
        };
        var used = new List<ODataCapturedResponse>();
        var prepared = Prepare(doc, name => captures.TryGetValue(name, out var capture) ? capture : null, used.Add);
        var expected = new[] { ODataExpectedErrorKind.UnresolvedVariable, ODataExpectedErrorKind.MissingCapture, ODataExpectedErrorKind.SelectorMissingOrWrongType, ODataExpectedErrorKind.NonScalar, ODataExpectedErrorKind.InvalidJson, ODataExpectedErrorKind.SelectorMissingOrWrongType };
        Assert.Equal(expected, prepared.Select(p => p.ExpectedErrorKind));
        Assert.Equal(new[] { captures["missing"], captures["object"], captures["invalid"], captures["headers"] }, used);
        var results = Evaluate(doc, prepared, 200, new ODataCapturedResponse());
        Assert.Equal(expected, results.Select(r => r.ExpectedErrorKind));
        Assert.All(results, result =>
        {
            Assert.Equal(ODataAssertionErrorKind.ExpectedUnavailable, result.ErrorKind);
            Assert.DoesNotContain("private", result.Error!, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("secret", result.Error!, StringComparison.OrdinalIgnoreCase);
            Assert.Null(result.ExpectedPreview);
        });
        Assert.Throws<FormatException>(() => Prepare(doc, name => captures.TryGetValue(name, out var capture) ? capture : null, _ => throw new FormatException("principal mismatch")));
    }

    [Fact]
    public void CapturedPreviewsAreTypedAndSurrogateSafeAtBoundary()
    {
        string large = new string('a', 157) + "\ud83d\ude00" + new string('z', 40);
        var capture = new ODataCapturedResponse { Body = Newtonsoft.Json.JsonConvert.SerializeObject(new { text = large, number = 123, truth = true, nil = (string?)null }), Headers = new Dictionary<string, string> { ["X-Rate-Limit"] = "20" } };
        var doc = ODataDocument.Parse("# @assert body.$ == {{r.response.body.$.text}}\n# @assert body.$ == {{r.response.body.$.number}}\n# @assert body.$ == {{r.response.body.$.truth}}\n# @assert body.$ == {{r.response.body.$.nil}}\n# @assert body.$ == {{r.response.headers.X-Rate-Limit}}\nGET /x");
        var prepared = Prepare(doc, _ => capture);
        var results = Evaluate(doc, prepared, 200, new ODataCapturedResponse { Body = Newtonsoft.Json.JsonConvert.SerializeObject(new string('b', 157) + "\ud83d\ude00" + new string('c', 40)) });
        Assert.EndsWith("\u2026", results[0].ExpectedPreview);
        Assert.EndsWith("\u2026", results[0].ActualPreview);
        Assert.False(char.IsHighSurrogate(results[0].ExpectedPreview![results[0].ExpectedPreview!.Length - 2]));
        Assert.False(char.IsHighSurrogate(results[0].ActualPreview![results[0].ActualPreview!.Length - 2]));
        Assert.Equal("123", results[1].ExpectedPreview);
        Assert.Equal("true", results[2].ExpectedPreview);
        Assert.Equal("null", results[3].ExpectedPreview);
        Assert.Equal("\"20\"", results[4].ExpectedPreview);
        Assert.All(results, r => Assert.True((r.ExpectedPreview?.Length ?? 0) <= 160 && (r.ActualPreview?.Length ?? 0) <= 160));
    }

    [Fact]
    public void ResultsIncludeBoundedSelectorAndOperatorForSuccessFailureAndErrors()
    {
        var doc = ODataDocument.Parse("# @assert status == 201\n# @assert status != 200\n# @assert body.$.missing != null\n# @assert status != {{undefined}}\n# @assert status == 200\nGET /x");
        var results = Evaluate(doc, Prepare(doc), 200, new ODataCapturedResponse { Body = "{}" });
        Assert.Equal(new[] { "==", "!=", "!=", "!=", "==" }, results.Select(r => r.Operator));
        Assert.Equal(new[] { "status", "status", "body.$.missing", "status", "status" }, results.Select(r => r.Selector));
        Assert.False(results[0].Passed); Assert.False(results[1].Passed); Assert.NotNull(results[2].Error); Assert.NotNull(results[3].Error); Assert.True(results[4].Passed);
        string key = new string('a', 150) + "\ud83d\ude00" + new string('b', 100);
        var longDoc = ODataDocument.Parse("# @assert body.$['" + key + "'] != null\nGET /x");
        var result = Assert.Single(Evaluate(longDoc, Prepare(longDoc), 200, new ODataCapturedResponse { Body = "{}" }));
        Assert.True(result.Selector.Length <= 160);
        Assert.False(char.IsHighSurrogate(result.Selector[result.Selector.Length - 2]));
        Assert.Equal("!=", result.Operator);
    }

    [Fact]
    public void FingerprintsAssertionAndRecursiveVariableDependencies()
    {
        ODataDocument Doc(string value, string unused, string op) => ODataDocument.Parse($"@a = {value}\n@b = {{{{a}}}}\n@unused = {unused}\n# @assert status {op} \"{{{{b}}}}\"\nGET /x");
        var first = Doc("a", "x", "=="); var same = Doc("a", "y", "=="); var changed = Doc("b", "x", "=="); var op = Doc("a", "x", "!=");
        Assert.Equal(first.Fingerprint(first.Requests[0]), same.Fingerprint(same.Requests[0]));
        Assert.NotEqual(first.Fingerprint(first.Requests[0]), changed.Fingerprint(changed.Requests[0]));
        Assert.NotEqual(first.Fingerprint(first.Requests[0]), op.Fingerprint(op.Requests[0]));
    }

    [Fact]
    public void FileBackedResponseIsBorrowedAndRemainsUsable()
    {
        string path = Path.Combine(Environment.CurrentDirectory, "odata-assert-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, "{\"value\":1.234567890123456789}");
        var response = new ODataCapturedResponse { StoredBody = new ODataStoredBody(path, Encoding.UTF8) };
        try
        {
            var doc = ODataDocument.Parse("# @assert body.$.value == 1.234567890123456789\nGET /x");
            Assert.True(Assert.Single(Evaluate(doc, Prepare(doc), 200, response)).Passed);
            using var reader = response.OpenBody(); Assert.Contains("value", reader.ReadToEnd());
        }
        finally { response.Dispose(); }
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void LimitsPreviewsAndHonorsCancellation()
    {
        string expression = "# @assert body.$ == \"" + new string('x', 500) + "\"\n";
        var doc = ODataDocument.Parse(string.Concat(Enumerable.Repeat(expression, 200)) + "GET /x");
        var prepared = Prepare(doc);
        var results = Evaluate(doc, prepared, 200, new ODataCapturedResponse { Body = "\"" + new string('y', 500) + "\"" });
        Assert.Equal(200, results.Count);
        Assert.All(results, r => { Assert.True((r.ExpectedPreview?.Length ?? 0) <= 160); Assert.True((r.ActualPreview?.Length ?? 0) <= 160); });
        Assert.True(results.Sum(r => (r.ExpectedPreview?.Length ?? 0) + (r.ActualPreview?.Length ?? 0)) <= 16384);
        using var cts = new CancellationTokenSource(); cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => doc.PrepareAssertions(doc.Requests[0], _ => null, _ => { }, cts.Token));
        Assert.Throws<OperationCanceledException>(() => doc.EvaluateAssertions(prepared, 200, new ODataCapturedResponse(), cts.Token));
    }

    [Fact]
    public void MissingExpectedDoesNotPreventFingerprintOrDispatchPreparation()
    {
        var doc = ODataDocument.Parse("# @assert status == {{missing}}\nGET /x");
        Assert.NotEmpty(doc.Fingerprint(doc.Requests[0]));
        Assert.Equal(ODataAssertionErrorKind.ExpectedUnavailable, Assert.Single(Prepare(doc)).ErrorKind);
    }

    [Fact]
    public void LiteralSelectorKeysAreNotVariableReferences()
    {
        const string text = "# @assert body.$['{{missing}}==x'] == 1\nGET /x";
        var doc = ODataDocument.Parse(text);
        Assert.Empty(ODataDiagnostics.Analyze(text));
        Assert.NotEmpty(doc.Fingerprint(doc.Requests[0]));
        Assert.True(Assert.Single(Evaluate(doc, Prepare(doc), 200, new ODataCapturedResponse { Body = "{\"{{missing}}==x\":1}" })).Passed);
    }

    [Fact]
    public void PreparationBoundsValuesButStillChecksLaterCaptures()
    {
        string literal = "# @assert body.$ == \"" + new string('x', 64000) + "\"\n";
        var doc = ODataDocument.Parse(string.Concat(Enumerable.Repeat(literal, 66)) + "# @assert status == {{r.response.body.$}}\nGET /x");
        int count = 0;
        var prepared = Prepare(doc, _ => new ODataCapturedResponse { Body = "1" }, _ => count++);
        Assert.Equal(1, count); Assert.Equal(67, prepared.Count);
        Assert.Contains(prepared, entry => entry.ErrorKind == ODataAssertionErrorKind.ExpectedUnavailable);
    }

    [Fact]
    public void FailedComparisonShowsBoundedScalarPreviews()
    {
        var doc = ODataDocument.Parse("# @assert status == 201\nGET /x");
        var result = Assert.Single(Evaluate(doc, Prepare(doc), 200, new ODataCapturedResponse()));
        Assert.False(result.Passed); Assert.Null(result.Error);
        Assert.Equal("201", result.ExpectedPreview); Assert.Equal("200", result.ActualPreview);
    }
    [Fact]
    public void EmbeddedAndNestedReferencesReportFailuresAndTrackCaptures()
    {
        var doc = ODataDocument.Parse("@v = {{r.response.body.$.absent}}\n# @assert status == \"prefix {{v}}\"\n# @assert status == {{r.response.body.$.value}}\nGET /x");
        var capture = new ODataCapturedResponse { Body = "{\"value\":200}" };
        int count = 0;
        var prepared = Prepare(doc, _ => capture, used => { Assert.Same(capture, used); count++; });
        Assert.Equal(2, count);
        Assert.Equal(ODataExpectedErrorKind.SelectorMissingOrWrongType, prepared[0].ExpectedErrorKind);
        Assert.True(Evaluate(doc, prepared, 200, new ODataCapturedResponse())[1].Passed);
        Assert.Throws<FormatException>(() => Prepare(doc, _ => capture, _ => throw new FormatException("principal mismatch")));
    }

    [Fact]
    public void CredentialHeadersCannotBeCapturedOrPreviewed()
    {
        Assert.Throws<ArgumentException>(() => new ODataCapturedResponse { Headers = new Dictionary<string, string> { ["Authorization"] = "secret" } });
        var doc = ODataDocument.Parse("# @assert status == {{r.response.headers['Authorization']}}\nGET /x");
        int count = 0;
        var prepared = Prepare(doc, _ => new ODataCapturedResponse(), _ => count++);
        var result = Assert.Single(Evaluate(doc, prepared, 200, new ODataCapturedResponse()));
        Assert.Equal(1, count);
        Assert.Equal(ODataExpectedErrorKind.SelectorMissingOrWrongType, result.ExpectedErrorKind);
        Assert.Null(result.ExpectedPreview);
        Assert.DoesNotContain("Authorization", result.Error!);
    }

}
