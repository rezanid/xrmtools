using System.IO.Pipes;
using System.Text.Json;
using System.Threading.Channels;
using XrmTools.Connections;

namespace XrmTools.Cli.TestSupport;

internal sealed class BackendHarness : IAsyncDisposable
{
    public static readonly Lazy<bool> RestrictedPipesAvailable = new(CanConnectToRestrictedPipe);

    private static bool CanConnectToRestrictedPipe()
    {
        var name = "xrmtools-probe-" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var client = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.Asynchronous);
        try { client.Connect(1000); }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows()) { return false; }
        return true;
    }

    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("xrmtools-relay-");
    private readonly Channel<string> input = Channel.CreateUnbounded<string>();
    private readonly Channel<string> output = Channel.CreateUnbounded<string>();
    private readonly HttpClient http;
    private readonly CancellationTokenSource lifetime;
    private readonly Task server;
    /// <summary>The saved ID of the imported profile. Import assigns a new identity, so it differs from the source profile.</summary>
    public Guid ProfileId { get; private set; }

    public FileEnvironmentProfileStore Profiles { get; }
    public BackendAuthentication Authentication { get; } = new();
    public (EnvironmentProfile, InteractiveSignInMethod?, nint)? LastDraft { get; private set; }

    private BackendHarness(EnvironmentProfile profile, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send,
        CancellationToken cancellationToken, Func<WhoAmIResult>? draftIdentity, TimeSpan? timeout)
    {
        Profiles = new FileEnvironmentProfileStore(directory.FullName);
        http = new HttpClient(new StubDataverseHandler(send));
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout is { } limit)
            lifetime.CancelAfter(limit);
        server = new BackendServer(Profiles, new BackendConnections(http, _ => Authentication), (profile, method, owner, _, _) =>
        {
            LastDraft = (profile, method, owner);
            return Task.FromResult(draftIdentity?.Invoke() ?? throw new InvalidOperationException("Unexpected draft test."));
        }, RestrictedPipesAvailable.Value ? null : (name, direction) =>
            new NamedPipeServerStream(name, direction, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
            .RunAsync(new ControlReader(input.Reader), new ControlWriter(output.Writer), lifetime.Token);
    }

    public static async Task<BackendHarness> CreateAsync(EnvironmentProfile profile,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, CancellationToken cancellationToken,
        Func<WhoAmIResult>? draftIdentity = null, TimeSpan? timeout = null, bool negotiate = true)
    {
        var harness = new BackendHarness(profile, send, cancellationToken, draftIdentity, timeout);
        try
        {
            await harness.Profiles.ImportAsync([profile], null, cancellationToken);
            harness.ProfileId = BackendCatalog.From(await harness.Profiles.ReadCatalogAsync(cancellationToken))
                .Profiles.Single(saved => saved.Name == profile.Name).Id!.Value;
            if (negotiate)
                Expect(await harness.CallAsync(new() { Operation = "hello", Version = BackendServer.ProtocolVersion }), Guid.Empty, "complete");
            return harness;
        }
        catch
        {
            await harness.DisposeAsync();
            throw;
        }
    }

    public ValueTask SendAsync(BackendRequest request) =>
        input.Writer.WriteAsync(JsonSerializer.Serialize(request, BackendJson.Default.BackendRequest), lifetime.Token);

    public async Task<BackendEvent> ReceiveAsync() =>
        JsonSerializer.Deserialize(await output.Reader.ReadAsync(lifetime.Token), BackendJson.Default.BackendEvent)!;

    public async Task<BackendEvent> CallAsync(BackendRequest request)
    {
        request = request with { Id = Guid.NewGuid() };
        await SendAsync(request);
        var result = await ReceiveAsync();
        if (request.Id != result.Id)
            throw new InvalidOperationException("Mismatched backend request ID.");
        return result;
    }

    public Task<int?> TransferAsync(HttpMethod method, string path, Stream? upload, Stream download,
        string? contentType = null) =>
        TransferAsync(new BackendRequest
        {
            Operation = "http.send", ProfileId = ProfileId, Method = method.Method, Path = path,
            Upload = upload is not null, ContentLength = upload?.Length,
            Headers = contentType is null ? null : new() { ["Content-Type"] = [contentType] }
        }, upload, download);

    public async Task<int?> TransferAsync(BackendRequest request, Stream? upload, Stream download)
    {
        request = request with { Id = Guid.NewGuid() };
        await SendAsync(request);
        if (upload is not null)
        {
            var ready = await ReceiveAsync();
            Expect(ready, request.Id, "upload");
            using var pipe = new NamedPipeClientStream(".", ready.Pipe!, PipeDirection.Out, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(lifetime.Token);
            await upload.CopyToAsync(pipe, lifetime.Token);
        }
        var headers = await ReceiveAsync();
        Expect(headers, request.Id, "headers");
        if (headers.Pipe is { } downloadPipe)
        {
            using var pipe = new NamedPipeClientStream(".", downloadPipe, PipeDirection.In, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(lifetime.Token);

            await pipe.CopyToAsync(download, lifetime.Token);
        }
        Expect(await ReceiveAsync(), request.Id, "complete");
        return headers.Status;
    }

    private static void Expect(BackendEvent message, Guid id, string kind)
    {
        if (id != Guid.Empty && message.Id != id || message.Kind != kind)
            throw new InvalidOperationException($"Expected backend event {kind}. Received {message.Kind}: {message.Code} {message.Message}");
    }

    public async ValueTask DisposeAsync()
    {
        input.Writer.TryComplete();
        try { await server; }
        finally
        {
            lifetime.Dispose();
            http.Dispose();
            directory.Delete(recursive: true);
        }
    }
}

internal sealed class BackendAuthentication : IEnvironmentAuthentication
{
    public int Acquisitions { get; private set; }
    public string Principal { get; set; } = "user:offline";
    public string? Account { get; set; }
    public TimeSpan Lifetime { get; set; } = TimeSpan.FromHours(1);
    public (InteractiveSignInMethod, nint)? LastSignIn { get; private set; }
    public Exception? Failure { get; set; }
    /// <summary>When set, interactive sign-in waits for it, like an account picker the user has not closed yet.</summary>
    public Task? HoldSignIn { get; set; }
    public TaskCompletionSource SignInStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<string> GetAccessTokenAsync(EnvironmentProfile profile, CancellationToken token) => Task.FromResult("offline-token");
    public Task<AccessTokenLease> GetTokenLeaseAsync(EnvironmentProfile profile, CancellationToken token)
    {
        if (Failure is not null)
            return Task.FromException<AccessTokenLease>(Failure);
        Acquisitions++;
        return Task.FromResult(new AccessTokenLease("offline-token", DateTimeOffset.UtcNow.Add(Lifetime)) { Principal = Principal, Account = Account });
    }
    public Task SignInAsync(EnvironmentProfile profile, InteractiveSignInMethod method, Func<string, Task> instructions,
        CancellationToken token) => SignInAsync(profile, method, instructions, token, 0);
    public Task SignInAsync(EnvironmentProfile profile, InteractiveSignInMethod method, Func<string, Task> instructions,
        CancellationToken token, nint owner)
    {
        LastSignIn = (method, owner);
        SignInStarted.TrySetResult();
        return HoldSignIn?.WaitAsync(token) ?? Task.CompletedTask;
    }
    public Task SignOutAsync(EnvironmentProfile profile, CancellationToken token) => Task.CompletedTask;
}

file sealed class ControlReader(ChannelReader<string> reader) : TextReader
{
    public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        while (await reader.WaitToReadAsync(cancellationToken))
            if (reader.TryRead(out var line))
                return line;
        return null;
    }
}

file sealed class ControlWriter(ChannelWriter<string> writer) : TextWriter
{
    public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
    public override Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default) =>
        writer.WriteAsync(buffer.ToString(), cancellationToken).AsTask();
}

internal sealed class StubDataverseHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        send(request, cancellationToken);
}
