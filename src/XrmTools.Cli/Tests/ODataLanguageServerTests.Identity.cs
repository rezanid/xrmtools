using System.Text.Json;
using Nerdbank.Streams;
using StreamJsonRpc;
using XrmTools.Connections;

namespace XrmTools.Cli.Tests;

public sealed partial class ODataLanguageServerTests
{
    [Fact]
    public async Task IdentityChangeDiscardsLateSchemaForTheSameProfile()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        using var directory = new TemporaryDirectory();
        using var reader = new AuthenticationRevisionStore(directory.Path);
        using var writer = new AuthenticationRevisionStore(directory.Path);
        var oldStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = new TaskCompletionSource<DataverseODataSchema>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newSchema = await DataverseODataSchemaTests.ReadSchemaAsync("contacts");
        var oldSchema = await DataverseODataSchemaTests.ReadSchemaAsync("accounts");
        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        using var clientTransport = clientStream;
        using var serverTransport = serverStream;
        var server = ODataLanguageServer.RunAsync(serverStream, serverStream, token, (environment, _) =>
        {
            if (environment.AuthenticationRevision != 0)
                return Task.FromResult(newSchema);
            oldStarted.TrySetResult();
            return old.Task;
        }, revisions: reader.ForProfile);
        using var formatter = new SystemTextJsonFormatter();
        using var client = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, formatter));
        client.StartListening();
        await client.InvokeWithParameterObjectAsync<JsonElement>("initialize", new { }, token);
        const string uri = "file:///identity.odata";
        const string text = "GET /con";
        await client.NotifyWithParameterObjectAsync("textDocument/didOpen",
            new { textDocument = new { uri, version = 1, text } });
        await client.NotifyWithParameterObjectAsync("xrmtools/odata/setEnvironment",
            new { name = "Dev", organizationUrl = "https://contoso.crm.dynamics.com/" });
        await oldStarted.Task.WaitAsync(token);
        using (await writer.ForProfile("Dev").BeginChangeAsync(token)) { }
        await WaitForContactAsync();
        old.SetResult(oldSchema);
        await WaitForContactAsync();
        await client.InvokeWithCancellationAsync("shutdown", [], token);
        await client.NotifyAsync("exit");
        await server.WaitAsync(token);

        async Task WaitForContactAsync()
        {
            while (true)
            {
                var result = await client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/completion",
                    new { textDocument = new { uri }, position = new { line = 0, character = text.Length } }, token);
                var items = result.ValueKind == JsonValueKind.Array ? result : result.GetProperty("items");
                if (items.EnumerateArray().Any(item => item.GetProperty("label").GetString() == "contacts"))
                    return;
                await Task.Delay(1, token);
            }
        }
    }
}
