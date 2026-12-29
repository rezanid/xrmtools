using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Nerdbank.Streams;
using StreamJsonRpc;
using XrmTools.Cli;
using XrmTools.Cli.FetchXml;
using XrmTools.Connections;
using XrmTools.Environments;
using XrmTools.FetchXml;

namespace XrmTools.Cli.Tests;

public sealed class FetchXmlLanguageServerTests
{
    [Fact]
    public async Task IdentityChangeDiscardsLateMetadataForTheSameProfile()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        using var directory = new TemporaryDirectory();
        using var reader = new AuthenticationRevisionStore(directory.Path);
        using var writer = new AuthenticationRevisionStore(directory.Path);
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = new TaskCompletionSource<DataverseTableSuggestion[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        using var clientTransport = clientStream;
        using var serverTransport = serverStream;
        var server = FetchXmlLanguageServer.RunAsync(serverStream, serverStream, token, (environment, _) =>
        {
            if (environment.AuthenticationRevision != 0)
                return Task.FromResult<DataverseTableSuggestion[]>([new("contact")]);
            requested.TrySetResult();
            return old.Task;
        }, revisions: Fakes.EditorRevisions(reader));
        using var formatter = new SystemTextJsonFormatter();
        using var client = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, formatter));
        client.StartListening();
        await client.InvokeWithParameterObjectAsync<JsonElement>("initialize", new { }, token);
        await client.NotifyWithParameterObjectAsync("xrmtools/fetchxml/setEnvironment",
            new { name = "Dev", organizationUrl = "https://contoso.crm.dynamics.com/" });
        const string uri = "file:///identity.fetchxml";
        const string prefix = "<fetch><entity name='";
        await client.NotifyWithParameterObjectAsync("textDocument/didOpen",
            new { textDocument = new { uri, version = 1, text = prefix + "' /></fetch>" } });
        await requested.Task.WaitAsync(token);
        using (await writer.ForProfile(Fakes.Profile).BeginChangeAsync(token)) { }
        Assert.Equal("contact", await CompleteAsync());
        old.SetResult([new("account")]);
        Assert.Equal("contact", await CompleteAsync());
        await client.InvokeWithCancellationAsync("shutdown", [], token);
        await client.NotifyAsync("exit");
        await server.WaitAsync(token);

        async Task<string?> CompleteAsync()
        {
            var result = await client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/completion",
                new { textDocument = new { uri }, position = new { line = 0, character = prefix.Length } }, token);
            return Assert.Single(result.EnumerateArray()).GetProperty("label").GetString();
        }
    }

    [Fact]
    public async Task FirstQuoteCompletionReturnsColumnsWhenMetadataArrivesDuringTheRequest()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var tableRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var table = new TaskCompletionSource<DataverseTableMetadata>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        using var clientTransport = clientStream;
        using var serverTransport = serverStream;
        var server = FetchXmlLanguageServer.RunAsync(serverStream, serverStream, token,
            (_, _) => Task.FromResult<DataverseTableSuggestion[]>([new("account", Type: "Standard")]),
            (_, _, cancellation) =>
            {
                tableRequested.TrySetResult();
                return table.Task.WaitAsync(cancellation);
            });
        using var formatter = new SystemTextJsonFormatter();
        using var client = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, formatter));
        client.StartListening();
        await client.InvokeWithParameterObjectAsync<JsonElement>("initialize", new { }, token);
        await client.NotifyWithParameterObjectAsync("xrmtools/fetchxml/setEnvironment",
            new { name = "test", organizationUrl = "https://test.crm.dynamics.com/" });
        const string uri = "file:///test.fetch";
        const string prefix = "<fetch><entity name='account'><attribute name=\"";
        await client.NotifyWithParameterObjectAsync("textDocument/didOpen",
            new { textDocument = new { uri, version = 1, text = prefix + "\" /></entity></fetch>" } });

        var completing = client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/completion",
            new { textDocument = new { uri }, position = new { line = 0, character = prefix.Length },
                context = new { triggerKind = 2, triggerCharacter = "\"" } }, token);
        await tableRequested.Task.WaitAsync(token);
        table.SetResult(FetchXmlMetadataBindingTests.Metadata("account")!);
        var items = (await completing).EnumerateArray().ToArray();
        var name = Assert.Single(items, item => item.GetProperty("label").GetString() == "name");
        Assert.Equal("text", name.GetProperty("data").GetProperty("xrmtoolsSymbol").GetString());

        var hover = await client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/hover",
            new { textDocument = new { uri }, position = new { line = 0, character = prefix.IndexOf("entity", StringComparison.Ordinal) + 1 } }, token);
        Assert.Contains("Account (account)\nType: Standard", hover.GetProperty("contents").GetProperty("value").GetString());
        var choices = await client.InvokeWithParameterObjectAsync<FetchXmlRelationshipChoice[]>("xrmtools/fetchxml/relationships",
            new { parent = "account", linked = "contact" }, token);
        var choice = Assert.Single(choices);
        Assert.Equal("account_primary_contact (contactid → primarycontactid)", choice.Label);
        Assert.Equal(new FetchXmlRelationshipLink("contact", "contactid", "primarycontactid"), choice.Link);

        const string tablePrefix = "<fetch><entity name='COUNT";
        var partialNames = tablePrefix + "'><attribute name=\"AME\" /></entity></fetch>";
        await client.NotifyWithParameterObjectAsync("textDocument/didChange", new
        {
            textDocument = new { uri, version = 2 }, contentChanges = new[] { new { text = partialNames } }
        });
        var tableItems = await client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/completion",
            new { textDocument = new { uri }, position = new { line = 0, character = tablePrefix.Length } }, token);
        Assert.Equal("account", Assert.Single(tableItems.EnumerateArray()).GetProperty("label").GetString());

        var partialColumn = prefix + "AME\" /></entity></fetch>";
        await client.NotifyWithParameterObjectAsync("textDocument/didChange", new
        {
            textDocument = new { uri, version = 3 }, contentChanges = new[] { new { text = partialColumn } }
        });
        var columnItems = await client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/completion",
            new { textDocument = new { uri }, position = new { line = 0, character = prefix.Length + 3 } }, token);
        Assert.Contains(columnItems.EnumerateArray(), item => item.GetProperty("label").GetString() == "name");

        await client.InvokeWithCancellationAsync("shutdown", [], token);
        await client.NotifyAsync("exit");
        await server.WaitAsync(token);
    }

    [Fact]
    public async Task ChoiceCompletionLoadsOnlyOnDemandAndReusesTheResult()
    {
        var token = TestContext.Current.CancellationToken;
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource<DataverseChoiceOptions>(TaskCreationOptions.RunContinuationsAsynchronously);
        int loads = 0;
        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        using var clientTransport = clientStream;
        using var serverTransport = serverStream;
        var server = FetchXmlLanguageServer.RunAsync(serverStream, serverStream, token,
            (_, _) => Task.FromResult<DataverseTableSuggestion[]>([new("account")]),
            (_, table, _) => Task.FromResult(FetchXmlMetadataBindingTests.Metadata(table)!),
            (_, column, type, cancellation) =>
            {
                Assert.Equal(new DataverseChoiceColumn("account", "statuscode"), column);
                Assert.Equal("StatusAttributeMetadata", type);
                Interlocked.Increment(ref loads);
                requested.SetResult();
                return ready.Task.WaitAsync(cancellation);
            });
        using var formatter = new SystemTextJsonFormatter();
        using var client = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, formatter));
        client.StartListening();
        await client.InvokeWithParameterObjectAsync<JsonElement>("initialize", new { }, token);
        await client.NotifyWithParameterObjectAsync("xrmtools/fetchxml/setEnvironment",
            new { name = "test", organizationUrl = "https://test.crm.dynamics.com/" });
        const string uri = "file:///test.fetchxml";
        const string prefix = "<fetch><entity name='account'><filter><condition attribute='statuscode' operator='eq' value='";
        await client.NotifyWithParameterObjectAsync("textDocument/didOpen",
            new { textDocument = new { uri, version = 1, text = prefix + "'/></filter></entity></fetch>" } });
        await CompleteAsync(prefix.IndexOf("statuscode", StringComparison.Ordinal));
        Assert.Equal(0, Volatile.Read(ref loads));

        await using var json = new MemoryStream("""{"OptionSet":{"Options":[{"Value":1,"Label":{"UserLocalizedLabel":{"Label":"Active"}}}]}}"""u8.ToArray());
        var options = await DataverseChoiceOptions.ReadAsync(json, token);
        var completing = CompleteAsync(prefix.Length);
        await requested.Task.WaitAsync(token);
        ready.SetResult(options);
        var item = Assert.Single((await completing).EnumerateArray());
        Assert.Equal("Active", item.GetProperty("label").GetString());
        Assert.Equal("1", item.GetProperty("textEdit").GetProperty("newText").GetString());
        Assert.Single((await CompleteAsync(prefix.Length)).EnumerateArray());
        Assert.Equal(1, Volatile.Read(ref loads));

        await client.InvokeWithCancellationAsync("shutdown", [], token);
        await client.NotifyAsync("exit");
        await server.WaitAsync(token);

        Task<JsonElement> CompleteAsync(int character) => client.InvokeWithParameterObjectAsync<JsonElement>(
            "textDocument/completion", new { textDocument = new { uri }, position = new { line = 0, character } }, token);
    }

    [Fact]
    public async Task EnvironmentChangesRebindExistingDocumentsAndIgnoreLateMetadata()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var delayed = new TaskCompletionSource<DataverseTableSuggestion[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        using var clientTransport = clientStream;
        using var serverTransport = serverStream;
        var server = FetchXmlLanguageServer.RunAsync(serverStream, serverStream, token, LoadTablesAsync,
            (_, table, _) => Task.FromResult(FetchXmlMetadataBindingTests.Metadata(table)!));
        using var formatter = new SystemTextJsonFormatter();
        using var client = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, formatter));
        var notifications = new DiagnosticsReceiver();
        client.AddLocalRpcTarget(notifications);
        client.StartListening();
        await client.InvokeWithParameterObjectAsync<JsonElement>("initialize", new { }, token);

        const string uri = "file:///test.fetchxml";
        const string text = "<fetch><entity name='account'><attribute name='unknown' /></entity></fetch>";
        await client.NotifyWithParameterObjectAsync("textDocument/didOpen", new { textDocument = new { uri, version = 1, text } });
        Assert.Empty((await notifications.Reader.ReadAsync(token)).GetProperty("diagnostics").EnumerateArray());
        await SelectAsync("first");
        await firstRequested.Task.WaitAsync(token);
        await SelectAsync("second");
        await AssertDiagnosticAsync("FX101");
        delayed.SetResult([new("account"), new("contact")]);

        // The second environment has only contact. Completing on the unchanged document still uses it.
        var completions = await client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/completion",
            new { textDocument = new { uri }, position = new { line = 0, character = text.IndexOf("account", StringComparison.Ordinal) } }, token);
        Assert.Equal("contact", Assert.Single(completions.EnumerateArray()).GetProperty("label").GetString());
        await SelectAsync("first");
        await AssertDiagnosticAsync("FX102");
        await SelectAsync(null);
        Assert.Empty((await notifications.Reader.ReadAsync(token)).GetProperty("diagnostics").EnumerateArray());

        await client.InvokeWithCancellationAsync("shutdown", [], token);
        await client.NotifyAsync("exit");
        await server.WaitAsync(token);

        Task<DataverseTableSuggestion[]> LoadTablesAsync(ODataEnvironment environment, CancellationToken cancellationToken)
        {
            if (environment.Name != "first")
                return Task.FromResult<DataverseTableSuggestion[]>([new("contact")]);
            firstRequested.TrySetResult();
            return delayed.Task.WaitAsync(cancellationToken);
        }

        Task SelectAsync(string? name) => client.NotifyWithParameterObjectAsync("xrmtools/fetchxml/setEnvironment",
            new { name, organizationUrl = name is null ? null : $"https://{name}.crm.dynamics.com/" });

        async Task AssertDiagnosticAsync(string code)
        {
            while (true)
            {
                var notification = await notifications.Reader.ReadAsync(token);
                Assert.Equal(1, notification.GetProperty("version").GetInt32());
                var diagnostics = notification.GetProperty("diagnostics").EnumerateArray().ToArray();
                if (diagnostics.Length != 0)
                {
                    var diagnostic = Assert.Single(diagnostics);
                    Assert.Equal(code, diagnostic.GetProperty("code").GetString());
                    Assert.Equal(2, diagnostic.GetProperty("severity").GetInt32());
                    return;
                }
            }
        }
    }

    [Fact]
    public async Task PublishesVersionedDiagnosticsAndClearsThemAfterChangeAndClose()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var cancellationToken = timeout.Token;
        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        using var clientTransport = clientStream;
        using var serverTransport = serverStream;
        var server = FetchXmlLanguageServer.RunAsync(serverStream, serverStream, cancellationToken);
        await VerifyDiagnosticsAsync(clientStream, clientStream, cancellationToken);
        await server.WaitAsync(cancellationToken);
    }

    [Fact]
    public async Task RealCliServesFetchXmlDiagnosticsOverStdio()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var executable = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "xrmtools.exe" : "xrmtools");
        var startInfo = new ProcessStartInfo(executable)
        {
            ArgumentList = { "fetchxml", "lsp", "--stdio" },
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start the CLI.");
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await VerifyDiagnosticsAsync(process.StandardInput.BaseStream, process.StandardOutput.BaseStream, timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            Assert.Empty(await error);
            Assert.Equal(0, process.ExitCode);
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
    }

    private static async Task VerifyDiagnosticsAsync(Stream toServer, Stream fromServer, CancellationToken cancellationToken)
    {
        using var formatter = new SystemTextJsonFormatter();
        using var client = new JsonRpc(new HeaderDelimitedMessageHandler(toServer, fromServer, formatter));
        var notifications = new DiagnosticsReceiver();
        client.AddLocalRpcTarget(notifications);
        client.StartListening();

        var initialization = await client.InvokeWithParameterObjectAsync<JsonElement>("initialize", new { }, cancellationToken);
        var capabilities = initialization.GetProperty("capabilities");
        Assert.Equal("utf-16", capabilities.GetProperty("positionEncoding").GetString());
        var sync = capabilities.GetProperty("textDocumentSync");
        Assert.True(sync.GetProperty("openClose").GetBoolean());
        Assert.Equal(1, sync.GetProperty("change").GetInt32());
        Assert.Contains(capabilities.GetProperty("completionProvider").GetProperty("triggerCharacters").EnumerateArray(),
            trigger => trigger.GetString() == "<");
        Assert.Contains(capabilities.GetProperty("completionProvider").GetProperty("triggerCharacters").EnumerateArray(),
            trigger => trigger.GetString() == "/");
        Assert.True(capabilities.GetProperty("foldingRangeProvider").GetBoolean());
        Assert.True(capabilities.GetProperty("documentFormattingProvider").GetBoolean());
        Assert.True(capabilities.GetProperty("documentRangeFormattingProvider").GetBoolean());
        Assert.True(capabilities.GetProperty("hoverProvider").GetBoolean());
        await client.NotifyWithParameterObjectAsync("initialized", new { });

        const string uri = "file:///test.fetch";
        const string invalidLine = "  <!-- 🌐 --><entity name='account'><value>1</value></entity>";
        const string valid = "<fetch>\r\n<entity name='account'><filter><condition attribute='name' operator='null' /></filter></entity>\r\n</fetch>";
        await client.NotifyWithParameterObjectAsync("textDocument/didOpen",
            new { textDocument = new { uri, languageId = "XrmTools.FetchXmlLsp", version = 1, text = $"<fetch>\r\n{invalidLine}\r\n</fetch>" } });

        var opened = await notifications.Reader.ReadAsync(cancellationToken);
        Assert.Equal(uri, opened.GetProperty("uri").GetString());
        Assert.Equal(1, opened.GetProperty("version").GetInt32());
        var diagnostic = Assert.Single(opened.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("FX004", diagnostic.GetProperty("code").GetString());
        var range = diagnostic.GetProperty("range");
        Assert.Equal(1, range.GetProperty("start").GetProperty("line").GetInt32());
        Assert.Equal(invalidLine.IndexOf("value", StringComparison.Ordinal), range.GetProperty("start").GetProperty("character").GetInt32());
        Assert.Equal(invalidLine.IndexOf("value", StringComparison.Ordinal) + "value".Length,
            range.GetProperty("end").GetProperty("character").GetInt32());

        await client.NotifyWithParameterObjectAsync("textDocument/didChange",
            new { textDocument = new { uri, version = 1 }, contentChanges = new[] { new { text = "<wrong />" } } });
        await client.NotifyWithParameterObjectAsync("textDocument/didChange",
            new { textDocument = new { uri, version = 2 }, contentChanges = new[] { new { text = valid } } });

        var changed = await notifications.Reader.ReadAsync(cancellationToken);
        Assert.Equal(2, changed.GetProperty("version").GetInt32());
        Assert.Empty(changed.GetProperty("diagnostics").EnumerateArray());

        var options = new { tabSize = 2, insertSpaces = true };
        var formatted = await client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/formatting",
            new { textDocument = new { uri }, options }, cancellationToken);
        Assert.Equal("\r\n  ", formatted[0].GetProperty("newText").GetString());
        var selection = new { start = new { line = 1, character = 0 }, end = new { line = 2, character = 0 } };
        var selectedEdits = await client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/rangeFormatting",
            new { textDocument = new { uri }, options, range = selection }, cancellationToken);
        Assert.Equal("  ", selectedEdits[0].GetProperty("newText").GetString());
        var hover = await client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/hover",
            new { textDocument = new { uri }, position = new { line = 1,
                character = valid.IndexOf("'null'", StringComparison.Ordinal) - "<fetch>\r\n".Length + 2 } }, cancellationToken);
        Assert.Equal("plaintext", hover.GetProperty("contents").GetProperty("kind").GetString());
        Assert.Contains("Takes no value.", hover.GetProperty("contents").GetProperty("value").GetString());

        const string editing = "<fetch>\r\n  <entity name='account'>\r\n    <fil\r\n  </entity>\r\n</fetch>";
        await client.NotifyWithParameterObjectAsync("textDocument/didChange",
            new { textDocument = new { uri, version = 3 }, contentChanges = new[] { new { text = editing } } });
        Assert.Equal(3, (await notifications.Reader.ReadAsync(cancellationToken)).GetProperty("version").GetInt32());

        var completionRequest = new { textDocument = new { uri }, position = new { line = 2, character = 8 } };
        var completions = await client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/completion", completionRequest, cancellationToken);
        Assert.Equal("filter", Assert.Single(completions.EnumerateArray()).GetProperty("label").GetString());
        var folds = await client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/foldingRange", new { textDocument = new { uri } }, cancellationToken);
        Assert.Equal([0, 1], folds.EnumerateArray().Select(range => range.GetProperty("startLine").GetInt32()));

        const string closing = "<fetch>\r\n  <entity name='account'>\r\n    <filter></\r\n  </entity>\r\n</fetch>";
        await client.NotifyWithParameterObjectAsync("textDocument/didChange",
            new { textDocument = new { uri, version = 4 }, contentChanges = new[] { new { text = closing } } });
        Assert.Equal(4, (await notifications.Reader.ReadAsync(cancellationToken)).GetProperty("version").GetInt32());
        var closingCompletions = await client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/completion",
            new { textDocument = new { uri }, position = new { line = 2, character = "    <filter></".Length } }, cancellationToken);
        var closingItem = Assert.Single(closingCompletions.EnumerateArray());
        Assert.Equal("filter", closingItem.GetProperty("label").GetString());
        Assert.Equal("filter>", closingItem.GetProperty("textEdit").GetProperty("newText").GetString());

        await client.NotifyWithParameterObjectAsync("textDocument/didClose", new { textDocument = new { uri } });
        var closed = await notifications.Reader.ReadAsync(cancellationToken);
        Assert.Equal(uri, closed.GetProperty("uri").GetString());
        Assert.False(closed.TryGetProperty("version", out _));
        Assert.Empty(closed.GetProperty("diagnostics").EnumerateArray());
        completions = await client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/completion", completionRequest, cancellationToken);
        Assert.Empty(completions.EnumerateArray());

        await client.InvokeWithCancellationAsync("shutdown", [], cancellationToken);
        await client.NotifyAsync("exit");
    }

    private sealed class DiagnosticsReceiver
    {
        private readonly Channel<JsonElement> channel = Channel.CreateUnbounded<JsonElement>();

        public ChannelReader<JsonElement> Reader => channel.Reader;

        [JsonRpcMethod("textDocument/publishDiagnostics", UseSingleObjectParameterDeserialization = true)]
        public void Receive(JsonElement notification) => channel.Writer.TryWrite(notification.Clone());
    }
}
