#nullable enable
namespace XrmTools.OData;

using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;

/// <summary>Formats the managed HTTP exchange, not a byte-for-byte wire capture.</summary>
internal static class ODataResponseFormatter
{
    public static string Time(double milliseconds) => milliseconds < 1000 ? $"{milliseconds:0.##} ms" : $"{milliseconds / 1000:0.##} s";
    public static string Size(long bytes) => bytes < 1024 ? $"{bytes} B" : bytes < 1024 * 1024 ? $"{bytes / 1024d:0.#} KB" : $"{bytes / (1024d * 1024):0.#} MB";

    public static string AssertionSummary(ODataResponse response)
    {
        if (response.AssertionResultsEvicted) return "Assertions unavailable";
        if (response.Assertions.Count == 0) return "";
        int passed = response.Assertions.Count(assertion => assertion.Passed);
        return $"Assertions: {passed}/{response.Assertions.Count} passed";
    }

    public static string AssertionDetails(ODataResponse response)
    {
        if (response.AssertionResultsEvicted) return "Assertion results are no longer available (retention limit reached).";
        var text = new StringBuilder();
        foreach (var assertion in response.Assertions)
        {
            if (text.Length >= 65536) { text.AppendLine("[Additional assertion results omitted from display.]"); break; }
            text.Append("Line ").Append(assertion.Line + 1).Append(": ")
                .AppendLine(assertion.Passed ? "Passed" : assertion.Error != null ? "Could not evaluate" : "Failed");
            if (assertion.Error != null) text.Append("  ").Append(assertion.Selector).Append(": ").AppendLine(assertion.Error);
            else if (!assertion.Passed)
            {
                text.Append("  Expected ").Append(assertion.Selector).Append(' ').Append(assertion.Operator).Append(' ')
                    .AppendLine(assertion.ExpectedPreview ?? "[preview unavailable]");
                text.Append("  Actual: ").AppendLine(assertion.ActualPreview ?? "[preview unavailable]");
            }
        }
        return text.ToString();
    }

    internal static bool IsSensitive(string name) =>
        name.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Cookie", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase);

    public static string Headers(HttpHeaders? headers)
    {
        if (headers == null) return "";
        var text = new StringBuilder();
        foreach (var header in headers.OrderBy(h => h.Key, StringComparer.OrdinalIgnoreCase))
            text.Append(header.Key).Append(": ").AppendLine(IsSensitive(header.Key) ? "[redacted]" : string.Join(", ", header.Value));
        return text.ToString();
    }

    public static async Task<string> RequestAsync(HttpRequestMessage request)
    {
        var text = new StringBuilder("=== REQUEST ===").AppendLine()
            .AppendLine($"{request.Method} {request.RequestUri} HTTP/{request.Version}")
            .Append(Headers(request.Headers)).Append(Headers(request.Content?.Headers)).AppendLine();
        if (request.Content != null) text.AppendLine(await request.Content.ReadAsStringAsync().ConfigureAwait(false));
        return text.ToString();
    }

    public static string Raw(string capturedRequest, HttpResponseMessage response, string responseBody)
    {
        var text = new StringBuilder(capturedRequest);
        text.AppendLine().AppendLine("=== RESPONSE ===")
            .AppendLine($"HTTP/{response.Version} {(int)response.StatusCode} {response.ReasonPhrase}")
            .Append(Headers(response.Headers)).Append(Headers(response.Content?.Headers)).AppendLine().Append(responseBody);
        return text.ToString();
    }
}
