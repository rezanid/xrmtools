#nullable enable
namespace XrmTools.WebApi;

using Microsoft.VisualStudio.Threading;
using Microsoft.Win32.SafeHandles;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.Composition;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using XrmTools.Environments;
using XrmTools.FetchXml;

[Export]
internal sealed class CliWebApiTransport
{
    private const string ApiRoot = "/api/data/v9.2/";
    private readonly Func<string, object, Func<JsonElement, Task>, CancellationToken, Task<JsonElement>> callBackend;

    [ImportingConstructor]
    public CliWebApiTransport(CliBackendClient backend) : this(backend.CallAsync) { }

    internal CliWebApiTransport(Func<string, object, Func<JsonElement, Task>, CancellationToken, Task<JsonElement>> callBackend)
    {
        this.callBackend = callBackend;
    }

    public async Task<HttpResponseMessage> SendAsync(DataverseEnvironment environment, HttpRequestMessage request, CancellationToken token,
        string? binding = null)
    {
        var profileId = CliDataverseConnection.RequireProfileId(environment);
        var target = request.RequestUri ?? throw new InvalidOperationException("The Dataverse request has no URL.");
        var url = environment.BaseServiceUrl!;
        if (!target.IsAbsoluteUri)
            target = new Uri(url, target);
        if (!string.Equals(target.GetLeftPart(UriPartial.Authority), url.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase) ||
            !target.AbsolutePath.StartsWith(ApiRoot, StringComparison.Ordinal) || target.Fragment.Length != 0)
            throw new InvalidOperationException("The request must target the selected environment's Dataverse Web API.");

        var headers = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in request.Headers)
            headers.Add(header.Key, header.Value.ToArray());
        var content = request.Content;
        var contentLength = content?.Headers.ContentLength;
        if (content is not null)
            foreach (var header in content.Headers.Where(header => !header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)))
                headers.Add(header.Key, header.Value.ToArray());

        return await RelayAsync("http.send", new
        {
            profileId,
            organizationUrl = url.GetLeftPart(UriPartial.Authority),
            method = request.Method.Method,
            path = target.PathAndQuery,
            binding,
            headers,
            upload = content is not null,
            contentLength
        }, request, token).ConfigureAwait(false);
    }

    public Task<ExplorerTableChildren> ReadTableChildrenAsync(DataverseEnvironment environment, string logicalName, CancellationToken token) =>
        ReadExplorerAsync("explorer.tableChildren", environment, logicalName, ExplorerMetadataJson.Default.ExplorerTableChildren, token);

    public Task<ExplorerTable[]> ListTablesAsync(DataverseEnvironment environment, string? logicalName, CancellationToken token, Guid? solutionId = null) =>
        ReadExplorerAsync("explorer.tables", environment, logicalName, ExplorerMetadataJson.Default.ExplorerTableArray, token, solutionId);

    public Task<ExplorerSolution[]> ListSolutionsAsync(DataverseEnvironment environment, CancellationToken token) =>
        ReadExplorerAsync("explorer.solutions", environment, null, ExplorerMetadataJson.Default.ExplorerSolutionArray, token);

    internal async Task<FetchXmlQueryPage> ReadSqlPageAsync(DataverseEnvironment environment, string entitySet, string fetchXml,
        JsonElement[] sqlColumns, CancellationToken token)
    {
        using var response = await RelayAsync("sql.page", new
        {
            profileId = CliDataverseConnection.RequireProfileId(environment),
            organizationUrl = environment.BaseServiceUrl!.GetLeftPart(UriPartial.Authority),
            entitySet,
            fetchXml,
            sqlColumns
        }, request: null, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using var text = new StreamReader(body);
        using var json = new Newtonsoft.Json.JsonTextReader(text)
        {
            DateParseHandling = Newtonsoft.Json.DateParseHandling.None,
            FloatParseHandling = Newtonsoft.Json.FloatParseHandling.Decimal
        };
        var page = await JObject.LoadAsync(json, token).ConfigureAwait(false);
        return new((JArray)page["rows"]!, (bool)page["more"]!, (string?)page["cookie"]);
    }

    private async Task<T> ReadExplorerAsync<T>(string operation, DataverseEnvironment environment, string? logicalName,
        JsonTypeInfo<T> type, CancellationToken token, Guid? solutionId = null) where T : class
    {
        using var response = await RelayAsync(operation, new
        {
            profileId = CliDataverseConnection.RequireProfileId(environment),
            organizationUrl = environment.BaseServiceUrl!.GetLeftPart(UriPartial.Authority),
            table = logicalName,
            solutionId
        }, request: null, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync(body, type, token).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The backend returned no Explorer metadata.");
    }

    private async Task<HttpResponseMessage> RelayAsync(string operation, object arguments, HttpRequestMessage? request, CancellationToken token)
    {
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var relayToken = lifetime.Token;
        var responseReady = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = RunAsync();
        try { return await responseReady.Task.ConfigureAwait(false); }
        catch
        {
            lifetime.Dispose();
            throw;
        }

        async Task RunAsync()
        {
            HttpResponseMessage? bodyless = null;
            var uploadStarted = false;
            try
            {
                await callBackend(operation, arguments, async message =>
                {
                    switch (message.GetProperty("kind").GetString())
                    {
                        case "upload":
                            uploadStarted = true;
                            using (var upload = OpenPipe(message, PipeDirection.Out, relayToken))
                            using (relayToken.Register(() => upload.Dispose()))
                            {
                                await request!.Content!.CopyToAsync(upload).ConfigureAwait(false);
                            }
                            break;
                        case "headers":
                            var response = new HttpResponseMessage((HttpStatusCode)message.GetProperty("status").GetInt32())
                            {
                                RequestMessage = request
                            };
                            try
                            {
                                if (message.TryGetProperty("pipe", out _))
                                {
                                    var pipe = OpenPipe(message, PipeDirection.In, relayToken);
                                    response.Content = new StreamContent(new ResponseStream(pipe, completed.Task, lifetime));
                                }
                                else
                                {
                                    response.Content = new ByteArrayContent([]);
                                    bodyless = response;
                                }
                                foreach (var header in message.GetProperty("headers").EnumerateObject())
                                {
                                    var values = header.Value.EnumerateArray().Select(value => value.GetString()!).ToArray();
                                    if (!response.Headers.TryAddWithoutValidation(header.Name, values))
                                        response.Content.Headers.TryAddWithoutValidation(header.Name, values);
                                }
                            }
                            catch
                            {
                                response.Dispose();
                                throw;
                            }

                            if (bodyless is null)
                                responseReady.TrySetResult(response);
                            break;
                    }
                }, relayToken).ConfigureAwait(false);
                completed.TrySetResult(null);
                if (bodyless is not null)
                {
                    lifetime.Dispose();
                    responseReady.TrySetResult(bodyless);
                }
                else if (!responseReady.Task.IsCompleted)
                {
                    responseReady.TrySetException(new InvalidOperationException("The backend returned no HTTP response."));
                }
            }
            catch (Exception error)
            {
                bodyless?.Dispose();
                if (uploadStarted && error is CliBackendException backendError)
                    backendError.InputConsumed = true;
                if (token.IsCancellationRequested)
                    error = new OperationCanceledException(token);
                if (!responseReady.TrySetException(error))
                    completed.TrySetResult(error);
            }
        }
    }

    private static NamedPipeClientStream OpenPipe(JsonElement message, PipeDirection direction, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        const string prefix = "xrmtools-";
        var name = message.GetProperty("pipe").GetString();
        if (name is null || !name.StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(name.Substring(prefix.Length), "N", out _))
            throw new InvalidOperationException("The backend returned an invalid pipe name.");

        // The backend creates one server instance before announcing the pipe. Open it directly
        // because the Framework client's WaitNamedPipe can time out in restricted Windows hosts.
        const uint genericRead = 0x80000000;
        const uint genericWrite = 0x40000000;
        const uint openExisting = 3;
        const uint fileFlagOverlapped = 0x40000000;
        const uint securitySqosPresent = 0x00100000;
        const uint securityIdentification = 0x00010000;
        var handle = CreateFile(@"\\.\pipe\" + name, direction == PipeDirection.In ? genericRead : genericWrite,
            0, IntPtr.Zero, openExisting, fileFlagOverlapped | securitySqosPresent | securityIdentification, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid)
                throw new IOException("Could not open the Dataverse backend data pipe.", new Win32Exception(Marshal.GetLastWin32Error()));
            return new NamedPipeClientStream(direction, isAsync: true, isConnected: true, handle);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafePipeHandle CreateFile(string path, uint access, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flags, IntPtr template);

    // EOF on the byte pipe alone cannot distinguish a successful download from a failed transfer.
    private sealed class ResponseStream(Stream pipe, Task<Exception?> completion, CancellationTokenSource lifetime) : Stream
    {
        private int disposed;
        public override bool CanRead => pipe.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var read = await pipe.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
            if (read == 0 && count != 0 &&
                await completion.WithCancellation(cancellationToken).ConfigureAwait(false) is { } error)
                ExceptionDispatchInfo.Capture(error).Throw();
            return read;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref disposed, 1) == 0)
            {
                pipe.Dispose();
                if (!completion.IsCompleted)
                    lifetime.Cancel();
                lifetime.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
