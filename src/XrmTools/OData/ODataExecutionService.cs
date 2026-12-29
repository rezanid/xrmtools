#nullable enable
namespace XrmTools.OData;

using System;
using System.Collections.Generic;
#if !NET11_0_OR_GREATER
using XrmTools.Environments;
#endif
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

internal sealed class ODataResponse : IDisposable
{
    public bool IsSkipped { get; set; }
    public string Status { get; set; } = "";
    public string Headers { get; set; } = "";
    public string Body { get; set; } = "";
    public byte[]? BodyBytes { get; set; }
    public string? MediaType { get; set; }
    public bool IsJson { get; set; }
    public bool PreviewTruncated { get; set; }
    public bool IsTruncated => PreviewTruncated || StoredBody is not null;
    public ODataStoredBody? StoredBody { get; set; }
    public IReadOnlyList<ODataAssertionResult> Assertions { get; set; } = Array.Empty<ODataAssertionResult>();
    public bool AssertionResultsEvicted { get; set; }
    public void Dispose()
    {
        StoredBody?.Release();
        StoredBody = null;
        BodyBytes = null;
    }
    public IReadOnlyDictionary<string, string> CapturableHeaders { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    public string? Principal { get; set; }
    public bool CanCapture { get; set; }
    public string Request { get; set; } = "";
    public string Raw { get; set; } = "";
    public int StatusCode { get; set; }
    public double ElapsedMilliseconds { get; set; }
    public long ContentByteLength { get; set; }
}

internal static class ODataTransport
{
    internal const int PreviewLimit = 256 * 1024;
    internal const long DownloadLimit = 100L * 1024 * 1024;

    internal static async Task<ODataResponse> SendCoreAsync(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send,
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // .NET Framework HttpClient disposes request content after sending.
        // Capture the redacted display before dispatch, so formatting cannot reread disposed content.
        var capturedRequest = await ODataResponseFormatter.RequestAsync(request).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var watch = Stopwatch.StartNew();
        // One send only: never retry mutations or forward bearer credentials across redirects.
        using var response = await send(request, cancellationToken).ConfigureAwait(false);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in response.Headers.Concat(response.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>()))
            if (!ODataCapturedResponse.IsCredentialHeader(header.Key)) headers[header.Key] = string.Join(", ", header.Value);
        var result = new ODataResponse
        {
            CapturableHeaders = headers,
            Status = $"{(int)response.StatusCode} {response.ReasonPhrase}",
            StatusCode = (int)response.StatusCode,
            Headers = ODataResponseFormatter.Headers(response.Headers) + ODataResponseFormatter.Headers(response.Content?.Headers),
            Request = $"{request.Method} {request.RequestUri}",
        };
        try
        {
            if (response.Content != null)
                await ReadBodyAsync(response.Content, result, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            result.ElapsedMilliseconds = watch.Elapsed.TotalMilliseconds;
            string raw = ODataResponseFormatter.Raw(capturedRequest, response, result.Body);
            result.Raw = raw.Length <= PreviewLimit ? raw : raw.Substring(0, PreviewLimit) + "\r\n[Preview truncated]";
            if (result.StoredBody != null && raw.Length <= PreviewLimit) result.Raw += "\r\n[Response body preview truncated]";
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    private static async Task ReadBodyAsync(HttpContent content, ODataResponse result, CancellationToken token)
    {
        if (content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            throw new FormatException("The response uses an unsupported content encoding.");
        var media = content.Headers.ContentType?.MediaType;
        result.MediaType = media;
        result.IsJson = media != null && (media.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
            media.EndsWith("+json", StringComparison.OrdinalIgnoreCase));
        var charset = content.Headers.ContentType?.CharSet?.Trim('"');
        var encoding = string.IsNullOrEmpty(charset) ? Encoding.UTF8 : Encoding.GetEncoding(charset);
        using var preview = new MemoryStream();
        using var input = await content.ReadAsStreamAsync().ConfigureAwait(false);
        using var abortRead = token.Register(() => input.Dispose());
        var buffer = new byte[64 * 1024];
        string? path = null;
        FileStream? file = null;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int count = await input.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false);
                if (count == 0) break;
                result.ContentByteLength += count;
                if (result.ContentByteLength > DownloadLimit)
                    throw new InvalidOperationException("The decoded response exceeded the 100 MiB download limit.");
                int previewCount = (int)Math.Min(count, PreviewLimit - preview.Length);
                if (file == null && previewCount < count)
                {
                    string candidate = Path.Combine(Path.GetTempPath(), $"XrmTools-OData-{Guid.NewGuid():N}.tmp");
#if !NET11_0_OR_GREATER
                    file = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None, buffer.Length, useAsync: true);
#else
                    var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write,
                        BufferSize = buffer.Length, Options = FileOptions.Asynchronous };
                    if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                    file = new FileStream(candidate, options);
#endif
                    path = candidate;
                    preview.Position = 0;
                    await preview.CopyToAsync(file, buffer.Length, token).ConfigureAwait(false);
                }
                if (file != null) await file.WriteAsync(buffer, 0, count, token).ConfigureAwait(false);
                preview.Write(buffer, 0, previewCount);
            }
            file?.Dispose();
            file = null;
            preview.Position = 0;
            using var reader = new StreamReader(preview, encoding, detectEncodingFromByteOrderMarks: true);
            result.Body = reader.ReadToEnd();
            if (path != null)
            {
                result.StoredBody = new ODataStoredBody(path, encoding);
                path = null;
            }
            else result.BodyBytes = preview.ToArray();
        }
        catch (Exception) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        finally
        {
            file?.Dispose();
            if (path != null) File.Delete(path);
        }
    }
}

internal sealed class ODataExecutionService
{
    private readonly Func<Task<DataverseEnvironment?>> selectEnvironment;
    private readonly Func<DataverseEnvironment, CancellationToken, Task<string?>> getPrincipal;
    private readonly Func<DataverseEnvironment, HttpRequestMessage, CancellationToken, string?, Task<HttpResponseMessage>> send;

#if !NET11_0_OR_GREATER
    // The VSIX uses the backend's operation binding as the identity evidence: it changes with the profile, the
    // signed-in principal or the sign-in revision, and the backend refuses to send a request under a stale binding.
    public ODataExecutionService(IEnvironmentSelection environments, IDataverseConnection connection)
        : this(environments.GetSelectedEnvironmentAsync,
            async (environment, token) => await connection.PrepareAsync(environment, true, token).ConfigureAwait(false),
            (environment, request, token, binding) => connection.SendAsync(environment, request, false, token, binding)) { }
#endif

    internal ODataExecutionService(Func<Task<DataverseEnvironment?>> selectEnvironment,
        Func<DataverseEnvironment, CancellationToken, Task<string?>> getPrincipal,
        Func<DataverseEnvironment, HttpRequestMessage, CancellationToken, string?, Task<HttpResponseMessage>> send)
    {
        this.selectEnvironment = selectEnvironment;
        this.getPrincipal = getPrincipal;
        this.send = send;
    }

    public Task<DataverseEnvironment?> GetEnvironmentAsync() => selectEnvironment();

    public async Task<ODataResponse> SendAsync(ODataDocument document, ODataRequest request, DataverseEnvironment expected, CancellationToken cancellationToken,
        ODataCaptureSession? session = null, ODataCaptureSession.Run run = default)
    {
        var used = new List<ODataCapturedResponse>();
        var preparation = await Task.Run(() =>
        {
            if (!document.EvaluateGuards(request, name => session?.Get(name), response => used.Add(response), cancellationToken))
                return (Request: (ODataRequest?)null, Assertions: (IReadOnlyList<ODataPreparedAssertion>)Array.Empty<ODataPreparedAssertion>());
            var resolved = document.Resolve(request, name => session?.Get(name), response => used.Add(response), cancellationToken);
            var assertions = document.PrepareAssertions(request, name => session?.Get(name), response => used.Add(response), cancellationToken);
            return (Request: (ODataRequest?)resolved, Assertions: assertions);
        }, cancellationToken);
        var captured = expected with { };
        await VerifyEnvironmentAsync(captured, cancellationToken);
        if (preparation.Request == null) return new ODataResponse { IsSkipped = true, Status = "Skipped: an @if condition evaluated to false." };
        var resolved = preparation.Request;
        using var message = ODataRequestBuilder.Build(resolved, captured.BaseServiceUrl!);
        var principal = await getPrincipal(captured, cancellationToken);
        await VerifyEnvironmentAsync(captured, cancellationToken);
        if (used.Count > 0)
        {
            if (principal == null || used.Any(value => value.Principal == null || !string.Equals(value.Principal, principal, StringComparison.Ordinal)))
                throw new InvalidOperationException("Cannot verify that the authenticated identity matches the captured response. Sign in with the same account and manually send the named request again.");
            if (session == null || !session.AreCurrent(used, run.Epoch))
                throw new InvalidOperationException("A referenced response or environment changed. Manually send the named request again.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        var response = await ODataTransport.SendCoreAsync((http, token) => send(captured, http, token, principal), message, deadline.Token);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (preparation.Assertions.Count != 0)
            {
                var actual = new ODataCapturedResponse { Body = response.Body, StoredBody = response.StoredBody };
                response.Assertions = await Task.Run(() => document.EvaluateAssertions(preparation.Assertions, response.StatusCode, actual, cancellationToken), cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            response.Principal = principal;
            if (session != null && request.RequestName.Length != 0 && response.StatusCode >= 200 && response.StatusCode < 300 && response.Assertions.All(assertion => assertion.Passed))
            {
                var current = await selectEnvironment();
                cancellationToken.ThrowIfCancellationRequested();
                response.CanCapture = SameEnvironment(current, captured);
                if (!response.CanCapture) session.SetEnvironment(current);
            }
            return response;
        }
        catch { response.Dispose(); throw; }
    }

    private static bool SameEnvironment(DataverseEnvironment? current, DataverseEnvironment expected) =>
        current?.IsValid == true && current.ConnectionString == expected.ConnectionString && current.Name == expected.Name;

    private async Task VerifyEnvironmentAsync(DataverseEnvironment expected, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var current = await selectEnvironment();
        if (!SameEnvironment(current, expected))
            throw new InvalidOperationException("The environment changed. Review the selected environment and send again.");
        cancellationToken.ThrowIfCancellationRequested();
    }
}
