#nullable enable
namespace XrmTools.OData;

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Serialization;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

internal enum ODataAssertionErrorKind
{
    None, ExpectedUnavailable, SelectorMissingOrWrongType, InvalidJson, NonScalar, BodyUnavailable, NumberOutOfRange
}

internal enum ODataExpectedErrorKind
{
    None, UnresolvedVariable, MissingCapture, SelectorMissingOrWrongType, NonScalar, InvalidJson, BodyUnavailable, NumberOutOfRange, LimitExceeded, Other
}

internal sealed class ODataAssertion(string expression, int line)
{
    public string Expression { get; } = expression;
    public int Line { get; } = line;
}

internal sealed class ODataPreparedAssertion
{
    internal ODataPreparedAssertion(int line, string selector, string op, JToken? expected, string? error, ODataAssertionErrorKind errorKind, ODataExpectedErrorKind expectedErrorKind)
    {
        Line = line;
        Selector = selector;
        Operator = op;
        Expected = expected?.DeepClone();
        Error = error;
        ErrorKind = errorKind;
        ExpectedErrorKind = expectedErrorKind;
    }

    public int Line { get; }
    public string Selector { get; }
    public string Operator { get; }
    public string? Error { get; }
    public ODataAssertionErrorKind ErrorKind { get; }
    private JToken? Expected { get; }
    public ODataExpectedErrorKind ExpectedErrorKind { get; }
    internal bool Compare(JToken actual) => ODataGuardComparison.Evaluate(new("actual", Operator, "expected"), operand => operand == "actual" ? actual : Expected!);
    internal string ExpectedPreview() => ODataAssertionComparison.Preview(Expected!);
}

internal sealed class ODataAssertionResult(int line, bool passed, string? error, string? expectedPreview, string? actualPreview, ODataAssertionErrorKind errorKind, ODataExpectedErrorKind expectedErrorKind, string selector, string @operator)
{
    [JsonPropertyName("line")]
    public int Line { get; } = line;
    [JsonPropertyName("passed")]
    public bool Passed { get; } = passed;
    [JsonPropertyName("selector")]
    public string Selector { get; } = selector;
    [JsonPropertyName("operator")]
    public string Operator { get; } = @operator;
    [JsonPropertyName("error")]
    public string? Error { get; } = error;
    [JsonPropertyName("expectedPreview")]
    public string? ExpectedPreview { get; } = expectedPreview;
    [JsonPropertyName("actualPreview")]
    public string? ActualPreview { get; } = actualPreview;
    [JsonPropertyName("errorKind")]
    public ODataAssertionErrorKind ErrorKind { get; } = errorKind;
    [JsonPropertyName("expectedErrorKind")]
    public ODataExpectedErrorKind ExpectedErrorKind { get; } = expectedErrorKind;
}

internal static class ODataAssertionComparison
{
    internal static FormatException Invalid() => new("Invalid @assert comparison; expected status or body.$ selector, == or !=, and a JSON scalar or reference.");

    internal static ODataGuardComparison.Comparison Parse(string expression)
    {
        try { return ODataGuardComparison.Parse(expression, ValidateLeft, true); }
        catch (FormatException) { throw Invalid(); }
    }

    private static void ValidateLeft(string left)
    {
        if (left == "status") return;
        if (!left.StartsWith("body.$", StringComparison.Ordinal) || left.Length > 65536) throw Invalid();
        ODataResponseReferences.ValidateSelector("current.response." + left);
    }

    internal static IReadOnlyList<ODataAssertionResult> Evaluate(IReadOnlyList<ODataPreparedAssertion> assertions, int statusCode, ODataCapturedResponse response, CancellationToken token)
    {
        if (assertions == null) throw new ArgumentNullException(nameof(assertions));
        if (response == null) throw new ArgumentNullException(nameof(response));
        var results = new List<ODataAssertionResult>();
        int previewBudget = 16384, selectorBudget = 4 * 1024 * 1024;
        foreach (var assertion in assertions)
        {
            token.ThrowIfCancellationRequested();
            string selector = Bound(assertion.Selector);
            if (selector.Length > selectorBudget) selector = "[selector omitted]";
            else selectorBudget -= selector.Length;
            if (assertion.Error != null)
            {
                results.Add(new(assertion.Line, false, assertion.Error, null, null, assertion.ErrorKind, assertion.ExpectedErrorKind, selector, assertion.Operator));
                continue;
            }
            try
            {
                JToken actual = assertion.Selector == "status" ? new JValue(statusCode) :
                    ODataResponseReferences.SelectScalar("current.response." + assertion.Selector, _ => response, _ => { }, token);
                bool passed = assertion.Compare(actual);
                string? expectedPreview = null, actualPreview = null;
                if (!passed && previewBudget >= 320)
                {
                    expectedPreview = assertion.ExpectedPreview();
                    actualPreview = Preview(actual);
                    previewBudget -= expectedPreview.Length + actualPreview.Length;
                }
                results.Add(new(assertion.Line, passed, null, expectedPreview, actualPreview, ODataAssertionErrorKind.None, ODataExpectedErrorKind.None, selector, assertion.Operator));
            }
            catch (ODataScalarSelectionException ex)
            {
                string message = ex.Kind == ODataAssertionErrorKind.InvalidJson ? "Actual response body is not valid JSON." :
                    ex.Kind == ODataAssertionErrorKind.NonScalar ? "Actual response selection is not a scalar." : "Actual response selector is missing or has the wrong type.";
                results.Add(new(assertion.Line, false, message, null, null, ex.Kind, ODataExpectedErrorKind.None, selector, assertion.Operator));
            }
            catch (FormatException) { results.Add(new(assertion.Line, false, "Actual response value unavailable; check the body selector and JSON response.", null, null, ODataAssertionErrorKind.SelectorMissingOrWrongType, ODataExpectedErrorKind.None, selector, assertion.Operator)); }
            catch (OverflowException) { results.Add(new(assertion.Line, false, "Actual response number is out of range.", null, null, ODataAssertionErrorKind.NumberOutOfRange, ODataExpectedErrorKind.None, selector, assertion.Operator)); }
            catch (IOException) { results.Add(new(assertion.Line, false, "Actual response body is unavailable.", null, null, ODataAssertionErrorKind.BodyUnavailable, ODataExpectedErrorKind.None, selector, assertion.Operator)); }
            catch (UnauthorizedAccessException) { results.Add(new(assertion.Line, false, "Actual response body is unavailable.", null, null, ODataAssertionErrorKind.BodyUnavailable, ODataExpectedErrorKind.None, selector, assertion.Operator)); }
        }
        return results.AsReadOnly();
    }

    internal static string Preview(JToken value)
    {
        string text = value.Type == JTokenType.Raw ? value.ToString() : value.ToString(Formatting.None);
        return Bound(text);
    }

    internal static string Bound(string text)
    {
        const int limit = 160;
        if (text.Length <= limit) return text;
        int length = limit - 1;
        if (char.IsHighSurrogate(text[length - 1]) && char.IsLowSurrogate(text[length])) length--;
        return text.Substring(0, length) + "…";
    }
}
