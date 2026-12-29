namespace XrmTools.Cli.Tests;

using System.Collections.Concurrent;
using System.Text.Json;
using Nerdbank.Streams;
using StreamJsonRpc;
using XrmTools.Connections;
using XrmTools.Environments;
using XrmTools.Cli.Sql;

public sealed class SqlLanguageServerMetadataTests
{
    [Fact]
    public async Task IdentityChangeSupersedesAnInFlightCatalogForTheSameEnvironment()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var directory = new TemporaryDirectory();
        using var reader = new AuthenticationRevisionStore(directory.Path);
        using var writer = new AuthenticationRevisionStore(directory.Path);
        var oldStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldResult = new TaskCompletionSource<DataverseTableSuggestion[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        int loads = 0;
        await using var server = await LspHarness.StartAsync((environment, _) =>
        {
            Interlocked.Increment(ref loads);
            if (environment.AuthenticationRevision == 0)
            {
                oldStarted.TrySetResult();
                return oldResult.Task;
            }
            return Task.FromResult<DataverseTableSuggestion[]>([new("contact")]);
        }, (_, _, _) => throw new InvalidOperationException("No table details expected."),
            timeout.Token, Fakes.EditorRevisions(reader));
        const string uri = "file:///identity.xsql";
        const string text = "SELECT name FROM ";
        await server.SetEnvironmentAsync("Dev", "https://contoso.crm.dynamics.com/");
        await server.OpenAsync(uri, text);
        var pending = server.CompleteAsync(uri, text.Length, timeout.Token);
        await oldStarted.Task.WaitAsync(timeout.Token);
        using (await writer.ForProfile(Fakes.Profile).BeginChangeAsync(timeout.Token)) { }
        oldResult.SetResult([new("account")]);
        Assert.Empty((await pending).EnumerateArray());
        Assert.Equal("contact", await server.FirstCompletionLabelAsync(uri, text.Length, timeout.Token));
        using (await writer.ForProfile(Fakes.Other).BeginChangeAsync(timeout.Token)) { }
        Assert.Equal("contact", await server.FirstCompletionLabelAsync(uri, text.Length, timeout.Token));
        Assert.Equal(2, Volatile.Read(ref loads));
    }

    [Fact]
    public async Task EnvironmentSwitchKeepsCatalogAndDetailsIsolatedAndReusesWarmEntries()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var catalogLoads = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var detailLoads = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        await using var server = await LspHarness.StartAsync((environment, _) =>
        {
            catalogLoads.AddOrUpdate(environment.Name, 1, static (_, count) => count + 1);
            return Task.FromResult(environment.Name switch
            {
                "environment-a" => new[] { new DataverseTableSuggestion("account", "Account A", "Standard") },
                "environment-b" => new[] { new DataverseTableSuggestion("contact", "Contact B", "Standard") },
                _ => throw new InvalidOperationException($"Unexpected environment '{environment.Name}'.")
            });
        }, (environment, table, _) =>
        {
            detailLoads.AddOrUpdate(environment.Name, 1, static (_, count) => count + 1);
            return Task.FromResult(table switch
            {
                "account" => new DataverseTableMetadata([new("name", null, "Name A", "", "String", null, null, null, null)],
                    [], [], "Account A", "Standard"),
                "contact" => new DataverseTableMetadata([new("fullname", null, "Full Name B", "", "String", null, null, null, null)],
                    [], [], "Contact B", "Standard"),
                _ => throw new InvalidOperationException($"Unexpected table '{table}'.")
            });
        }, timeout.Token);

        await server.SetEnvironmentAsync("environment-a", "https://a.crm.dynamics.com/");
        await server.OpenAsync("file:///environment-switch.xsql", "SELECT name FROM ");
        Assert.Equal("account", await server.FirstCompletionLabelAsync("file:///environment-switch.xsql",
            "SELECT name FROM ".Length, timeout.Token));

        await server.ChangeAsync("file:///environment-switch.xsql", "SELECT name FROM account");
        var accountHover = await server.HoverAsync("file:///environment-switch.xsql",
            "SELECT name FROM ".Length + 1, timeout.Token);
        Assert.Contains("Account A", accountHover);

        await server.ChangeAsync("file:///environment-switch.xsql", "SELECT name FROM ");
        await server.SetEnvironmentAsync("environment-b", "https://b.crm.dynamics.com/");
        Assert.Equal("contact", await server.FirstCompletionLabelAsync("file:///environment-switch.xsql",
            "SELECT name FROM ".Length, timeout.Token));
        await server.ChangeAsync("file:///environment-switch.xsql", "SELECT fullname FROM contact");
        var contactHover = await server.HoverAsync("file:///environment-switch.xsql",
            "SELECT fullname FROM ".Length + 1, timeout.Token);
        Assert.Contains("Contact B", contactHover);

        await server.ChangeAsync("file:///environment-switch.xsql", "SELECT name FROM ");
        await server.SetEnvironmentAsync("environment-a", "https://a.crm.dynamics.com/");
        Assert.Equal("account", await server.FirstCompletionLabelAsync("file:///environment-switch.xsql",
            "SELECT name FROM ".Length, timeout.Token));
        Assert.Equal(1, catalogLoads["environment-a"]);
        Assert.Equal(1, catalogLoads["environment-b"]);
        Assert.Equal(1, detailLoads["environment-a"]);
        Assert.Equal(1, detailLoads["environment-b"]);
    }

    [Fact]
    public async Task CancelingCompletionWaitDoesNotCancelSharedMetadataLoad()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<DataverseTableSuggestion[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        int loads = 0;
        await using var server = await LspHarness.StartAsync(async (_, token) =>
        {
            Interlocked.Increment(ref loads);
            started.TrySetResult();
            return await response.Task.WaitAsync(token);
        }, (_, _, _) => throw new InvalidOperationException("Incomplete SQL must not load table details."),
            timeout.Token);
        await server.SetEnvironmentAsync("environment-a", "https://a.crm.dynamics.com/");
        await server.OpenAsync("file:///canceled-completion.xsql", "SELECT name FROM ");

        using var cancellation = new CancellationTokenSource();
        var canceledCompletion = server.CompleteAsync("file:///canceled-completion.xsql",
            "SELECT name FROM ".Length, cancellation.Token);
        await started.Task.WaitAsync(timeout.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledCompletion);

        response.SetResult([new("account", "Account", "Standard")]);
        Assert.Equal("account", await server.FirstCompletionLabelAsync("file:///canceled-completion.xsql",
            "SELECT name FROM ".Length, timeout.Token));
        Assert.Equal(1, Volatile.Read(ref loads));
    }

    private sealed class LspHarness(
        JsonRpc client,
        Task server,
        Stream clientStream,
        Stream serverStream,
        SystemTextJsonFormatter formatter,
        CancellationTokenSource lifetime) : IAsyncDisposable
    {
        private int version = 1;

        public static async Task<LspHarness> StartAsync(
            Func<ODataEnvironment, CancellationToken, Task<DataverseTableSuggestion[]>> loadTables,
            Func<ODataEnvironment, string, CancellationToken, Task<DataverseTableMetadata>> loadDetails,
            CancellationToken token, ResolveRevisionAsync? revisions = null)
        {
            var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            var (clientStream, serverStream) = FullDuplexStream.CreatePair();
            var server = SqlLanguageServer.RunAsync(serverStream, serverStream, loadTables, loadDetails, lifetime.Token,
                revisions: revisions);
            var formatter = new SystemTextJsonFormatter();
            var client = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, formatter));
            client.StartListening();
            var harness = new LspHarness(client, server, clientStream, serverStream, formatter, lifetime);
            await client.InvokeWithParameterObjectAsync<JsonElement>("initialize", new { }, token);
            return harness;
        }

        public Task SetEnvironmentAsync(string name, string url) =>
            client.NotifyWithParameterObjectAsync("xrmtools/sql/setEnvironment", new { name, organizationUrl = url });

        public Task OpenAsync(string uri, string text) =>
            client.NotifyWithParameterObjectAsync("textDocument/didOpen",
                new { textDocument = new { uri, version, text } });

        public Task ChangeAsync(string uri, string text) =>
            client.NotifyWithParameterObjectAsync("textDocument/didChange",
                new { textDocument = new { uri, version = Interlocked.Increment(ref version) },
                    contentChanges = new[] { new { text } } });

        public async Task<JsonElement> CompleteAsync(string uri, int character, CancellationToken token) =>
            await client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/completion",
                new { textDocument = new { uri }, position = new { line = 0, character } }, token);

        public async Task<string> FirstCompletionLabelAsync(string uri, int character, CancellationToken token)
        {
            var items = await CompleteAsync(uri, character, token);
            return Assert.IsType<string>(Assert.Single(items.EnumerateArray()).GetProperty("label").GetString());
        }

        public async Task<string> HoverAsync(string uri, int character, CancellationToken token)
        {
            var response = await client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/hover",
                new { textDocument = new { uri }, position = new { line = 0, character } }, token);
            return response.GetProperty("contents").GetProperty("value").GetString() ?? "";
        }

        public async ValueTask DisposeAsync()
        {
            await client.InvokeWithCancellationAsync("shutdown", [], lifetime.Token);
            await client.NotifyAsync("exit");
            await server;
            client.Dispose();
            formatter.Dispose();
            serverStream.Dispose();
            clientStream.Dispose();
            lifetime.Dispose();
        }
    }
}
