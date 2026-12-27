using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Nerdbank.Streams;
using XrmTools.OData;

namespace XrmTools.Cli.Tests;

public sealed partial class ODataLanguageServerTests
{
    [Fact]
    public async Task ExplorerDropReturnsAnEditUsingTheSelectedEnvironmentMetadata()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var (client, server) = FullDuplexStream.CreatePair();
        using var clientStream = client;
        using var serverStream = server;
        var schema = await DataverseODataSchemaTests.ReadSchemaAsync("accounts");
        var running = ODataLanguageServer.RunAsync(server, server, token, (_, _) => Task.FromResult(schema));
        const string organization = "https://dev.example.invalid";
        const string uri = "file:///drop.odata";
        const string target = "/accounts?$select=name";
        await CallAsync("initialize", new { });
        await SendAsync(client, new { jsonrpc = "2.0", method = "xrmtools/odata/setEnvironment",
            @params = new { name = "dev", organizationUrl = organization } }, token);
        await SendAsync(client, new { jsonrpc = "2.0", method = "textDocument/didOpen",
            @params = new { textDocument = new { uri, version = 1, text = "GET " + target + MetadataReadyProbe } } }, token);
        await WaitForMetadataAsync(client, uri, token);

        var drop = new ODataExplorerDrop(target, target.Length, "accounts", "accountnumber", organization);
        var edit = Assert.Single((await CallAsync("xrmtools/odata/explorerDrop", drop)).EnumerateArray());
        Assert.Equal(target.Length, edit.GetProperty("offset").GetInt32());
        Assert.Equal(",accountnumber", edit.GetProperty("text").GetString());
        var bare = drop with { Target = "accounts", Offset = 4, Column = "name" };
        var select = Assert.Single((await CallAsync("xrmtools/odata/explorerDrop", bare)).EnumerateArray());
        Assert.Equal(bare.Target.Length, select.GetProperty("offset").GetInt32());
        Assert.Equal("?$select=name", select.GetProperty("text").GetString());
        var key = Assert.Single((await CallAsync("xrmtools/odata/explorerDrop",
            bare with { Column = null, KeyColumns = ["accountnumber"] })).EnumerateArray());
        Assert.Equal(bare.Target.Length, key.GetProperty("offset").GetInt32());
        Assert.Equal("(accountnumber='{{accountnumber}}')", key.GetProperty("text").GetString());
        var navigation = drop with
        {
            Target = "/accounts({{accountId}})", Offset = 5, Column = null,
            Relationship = new("ownerid", null, null), Navigate = true
        };
        var path = Assert.Single((await CallAsync("xrmtools/odata/explorerDrop", navigation)).EnumerateArray());
        Assert.Equal(navigation.Target.Length, path.GetProperty("offset").GetInt32());
        Assert.Equal("/ownerid", path.GetProperty("text").GetString());
        Assert.Empty((await CallAsync("xrmtools/odata/explorerDrop", drop with
        {
            OrganizationUrl = "https://other.example.invalid"
        })).EnumerateArray());
        await CallAsync("shutdown", null);
        await SendAsync(client, new { jsonrpc = "2.0", method = "exit" }, token);
        await running.WaitAsync(token);

        async Task<JsonElement> CallAsync(string method, object? parameters)
        {
            await SendAsync(client, new { jsonrpc = "2.0", id = 1, method, @params = parameters }, token);
            var reply = await ReceiveAsync(client, token);
            Assert.False(reply.TryGetProperty("error", out _), reply.GetRawText());
            return reply.GetProperty("result");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RenameReturnsEditsForTheOpenDocument(bool supportsPrepareAndVersions)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var (client, server) = FullDuplexStream.CreatePair();
        using var clientStream = client;
        using var serverStream = server;
        const string uri = "file:///rename.odata";
        const string reference = "GET /accounts({{lookup.response.body.$.accountid}})?$filter=name eq '{{lookup}}'";
        const string text = "@lookup = demo\r\n# @name lookup\r\nGET /accounts\r\n###\r\n" + reference;
        var running = ODataLanguageServer.RunAsync(server, server, token,
            (_, _) => throw new InvalidOperationException("Rename should not load metadata."));
        var initialize = await RequestAsync("initialize", new { capabilities = new
        {
            textDocument = new { rename = new { prepareSupport = supportsPrepareAndVersions } },
            workspace = new { workspaceEdit = new { documentChanges = supportsPrepareAndVersions } }
        } });
        var provider = initialize.GetProperty("result").GetProperty("capabilities").GetProperty("renameProvider");
        Assert.True(supportsPrepareAndVersions ? provider.GetProperty("prepareProvider").GetBoolean() : provider.GetBoolean());

        await SendAsync(client, new { jsonrpc = "2.0", method = "textDocument/didOpen",
            @params = new { textDocument = new { uri, version = 7, text } } }, token);
        await ReadDiagnosticsAsync(client, uri, token);
        var position = new { line = 4, character = reference.IndexOf("lookup", StringComparison.Ordinal) };
        var textDocument = new { uri };
        if (supportsPrepareAndVersions)
        {
            var prepared = (await RequestAsync("textDocument/prepareRename", new { textDocument, position })).GetProperty("result");
            Assert.Equal("lookup", prepared.GetProperty("placeholder").GetString());
            Assert.Equal(position.character + "lookup".Length,
                prepared.GetProperty("range").GetProperty("end").GetProperty("character").GetInt32());
            var unavailable = await RequestAsync("textDocument/prepareRename", new { textDocument, position = new { line = 2, character = 8 } });
            Assert.Equal(JsonValueKind.Null, unavailable.GetProperty("result").ValueKind);
        }

        var result = (await RequestAsync("textDocument/rename", new { textDocument, position, newName = "accountLookup" })).GetProperty("result");
        JsonElement edits;
        if (supportsPrepareAndVersions)
        {
            var change = Assert.Single(result.GetProperty("documentChanges").EnumerateArray());
            Assert.Equal(uri, change.GetProperty("textDocument").GetProperty("uri").GetString());
            Assert.Equal(7, change.GetProperty("textDocument").GetProperty("version").GetInt32());
            edits = change.GetProperty("edits");
        }
        else edits = result.GetProperty("changes").GetProperty(uri);

        Assert.Collection(edits.EnumerateArray(), edit => CheckEdit(edit, 1, "# @name ".Length),
            edit => CheckEdit(edit, 4, position.character));
        var invalid = await RequestAsync("textDocument/rename", new { textDocument, position, newName = "bad name" });
        Assert.Equal(-32602, invalid.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Contains("letters, digits, or underscores", invalid.GetProperty("error").GetProperty("message").GetString());

        Assert.Equal(JsonValueKind.Null, (await RequestAsync("shutdown", null)).GetProperty("result").ValueKind);
        await SendAsync(client, new { jsonrpc = "2.0", method = "exit" }, token);
        await running.WaitAsync(token);

        async Task<JsonElement> RequestAsync(string method, object? parameters)
        {
            await SendAsync(client, new { jsonrpc = "2.0", id = 1, method, @params = parameters }, token);
            return await ReceiveAsync(client, token);
        }

        static void CheckEdit(JsonElement edit, int line, int column)
        {
            var start = edit.GetProperty("range").GetProperty("start");
            Assert.Equal(line, start.GetProperty("line").GetInt32());
            Assert.Equal(column, start.GetProperty("character").GetInt32());
            Assert.Equal("accountLookup", edit.GetProperty("newText").GetString());
        }
    }

    [Fact]
    public async Task MetadataCompletionUsesOnlyTheSelectedEnvironmentAndSharesTheFetch()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var (client, server) = FullDuplexStream.CreatePair();
        using var clientStream = client;
        using var serverStream = server;
        var dev = await DataverseODataSchemaTests.ReadSchemaAsync("accounts");
        var test = await DataverseODataSchemaTests.ReadSchemaAsync("accounts_test");
        var devReady = new TaskCompletionSource<DataverseODataSchema>(TaskCreationOptions.RunContinuationsAsynchronously);
        var testReady = new TaskCompletionSource<DataverseODataSchema>(TaskCreationOptions.RunContinuationsAsynchronously);
        var keysReady = new TaskCompletionSource<DataverseAlternateKeys>(TaskCreationOptions.RunContinuationsAsynchronously);
        int loads = 0;
        int keyLoads = 0;
        int choiceLoads = 0;
        var choiceReady = new TaskCompletionSource<DataverseChoiceOptions>(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = ODataLanguageServer.RunAsync(server, server, token, (environment, cancellationToken) =>
        {
            Interlocked.Increment(ref loads);
            return (environment.Name == "dev" ? devReady.Task : testReady.Task).WaitAsync(cancellationToken);
        }, (_, cancellationToken) =>
        {
            Interlocked.Increment(ref keyLoads);
            return keysReady.Task.WaitAsync(cancellationToken);
        }, (environment, column, cancellationToken) =>
        {
            Assert.Equal("dev", environment.Name);
            Assert.Equal(new DataverseChoiceColumn("account", "statecode"), column);
            Interlocked.Increment(ref choiceLoads);
            return choiceReady.Task.WaitAsync(cancellationToken);
        }, async (environment, column, cancellationToken) =>
        {
            Assert.Equal("dev", environment.Name);
            Assert.Equal(new DataverseChoiceColumn("contact", "fullname"), column);
            await using var metadata = new MemoryStream("""
                {
                  "DisplayName": { "UserLocalizedLabel": { "Label": "Full Name" } },
                  "Description": { "UserLocalizedLabel": { "Label": "The contact's full name." } },
                  "SchemaName": "FullName",
                  "AttributeType": "String",
                  "RequiredLevel": { "Value": "None" },
                  "IsValidForCreate": false,
                  "IsValidForUpdate": false
                }
                """u8.ToArray());
            return await DataverseColumnDetailsReader.ReadAsync(metadata, cancellationToken);
        }, loadTables: (environment, _) => Task.FromResult<DataverseTableSuggestion[]>(
            [new("account", Type: "Standard", EntitySetName: environment.Name == "dev" ? "accounts" : "accounts_test")]));
        const string uri = "file:///test.odata";
        const string shortLine = "GET /COUN";
        const string selectLine = "GET /accounts({{account1_id}})?$select=name,_own";
        const string expandLine = "GET /accounts?$expand=ownerid($select=na)";
        const string devLine = "GET https://dev.example.invalid/api/data/v9.2/accounts?$select=typo";
        const string keyLine = "GET /accounts(name='Ada',)";
        const string functionLine = "  GET /api/data/v9.2/WhoA";
        const string actionLine = "POST /accounts({{account1_id}})/Set";
        const string lambdaLine = "GET /accounts?$filter=contact_customer_accounts/any(c:c/full)";
        var document = shortLine + "\n###\n" + selectLine + "\n###\nGET https://other.example.invalid/api/data/v9.2/acc\n###\n" +
            expandLine + "\n###\n" + devLine + "\n###\n" + keyLine + "\n###\n" + functionLine + "\n###\n" + actionLine +
            "\n###\nGET /GetByS\n###\nGET /GetBySize()\n###\nPOST /accounts({{account1_id}})/Microsoft.Dynamics.CRM.SetStatus" +
            "\nContent-Type: application/json\n\n{\n  \"Reason\": \"one,two\",\n  \"St\n}\n###\n" + lambdaLine +
            "\n###\nGET /accounts\n  ?$select=name\n  &$orderby=unknownColumn" +
            "\n###\nGET /accounts\n  ?$filter=name " +
            "\n###\nGET /accounts?$filter=" +
            "\n###\nGET /accounts\n  ?$filter=" +
            "\n###\nGET /accounts?$expand=ownerid($filter=)" +
            "\n###\nGET /accounts\n  ?$select=name\n  &$filter";
        (int Line, int Column)[] emptyFilters =
        [
            (37, "GET /accounts?$filter=".Length),
            (40, "  ?$filter=".Length),
            (42, "GET /accounts?$expand=ownerid($filter=".Length)
        ];
        List<JsonElement> published = [];

        await SendAsync(client, new { jsonrpc = "2.0", id = 1, method = "initialize", @params = new
        {
            capabilities = new { textDocument = new { completion = new
            {
                completionItem = new { snippetSupport = true },
                completionList = new { itemDefaults = new[] { "editRange" } }
            }, documentSymbol = new { hierarchicalDocumentSymbolSupport = true } } }
        } }, token);
        Assert.True((await ReceiveAsync(client, token)).TryGetProperty("result", out _));
        await SendAsync(client, new { jsonrpc = "2.0", method = "textDocument/didOpen",
            @params = new { textDocument = new { uri, version = 1, text = document } } }, token);
        await ReadDiagnosticsAsync(client, uri, token);

        await SelectAsync("dev");
        var cold = await CompleteAsync(0, shortLine.Length);
        Assert.True(cold.GetProperty("isIncomplete").GetBoolean());
        Assert.Empty(cold.GetProperty("items").EnumerateArray());
        var (filterLine, filterColumn) = emptyFilters[0];
        var coldFilter = await CompleteAsync(filterLine, filterColumn);
        Assert.True(coldFilter.GetProperty("isIncomplete").GetBoolean());
        Assert.Contains(coldFilter.GetProperty("items").EnumerateArray(), item => item.GetProperty("label").GetString() == "contains");
        devReady.SetResult(dev);
        var ready = await ReadyAsync("standardTable");
        var table = Assert.Single(ready.GetProperty("items").EnumerateArray());
        Assert.Equal("accounts", table.GetProperty("label").GetString());
        Assert.True(ready.GetProperty("isIncomplete").GetBoolean());
        Assert.Equal(7, table.GetProperty("kind").GetInt32());
        Assert.Equal("standardTable", table.GetProperty("data").GetProperty("xrmtoolsSymbol").GetString());
        var column = Assert.Single((await CompleteAsync(2, selectLine.Length)).GetProperty("items").EnumerateArray());
        Assert.Equal("_ownerid_value", column.GetProperty("label").GetString());
        Assert.Equal(10, column.GetProperty("kind").GetInt32());
        Assert.Equal("lookup", column.GetProperty("data").GetProperty("xrmtoolsSymbol").GetString());
        var textColumn = Assert.Single((await CompleteAsync(2, selectLine.IndexOf("name", StringComparison.Ordinal) + 2))
            .GetProperty("items").EnumerateArray());
        Assert.Equal("text", textColumn.GetProperty("data").GetProperty("xrmtoolsSymbol").GetString());
        var navigation = Assert.Single((await CompleteAsync(6, expandLine.IndexOf("ownerid", StringComparison.Ordinal) + 2))
            .GetProperty("items").EnumerateArray());
        Assert.Equal("ownerid", navigation.GetProperty("label").GetString());
        Assert.Equal(18, navigation.GetProperty("kind").GetInt32());
        Assert.Equal("navigation", navigation.GetProperty("data").GetProperty("xrmtoolsSymbol").GetString());
        var expandedColumn = Assert.Single((await CompleteAsync(6, expandLine.Length - 1)).GetProperty("items").EnumerateArray());
        Assert.Equal("name", expandedColumn.GetProperty("label").GetString());
        Assert.Equal(selectLine.Length - 4, column.GetProperty("textEdit").GetProperty("range").GetProperty("start").GetProperty("character").GetInt32());
        Assert.Empty((await CompleteAsync(4, "GET https://other.example.invalid/api/data/v9.2/acc".Length)).EnumerateArray());
        Assert.Equal(1, loads);
        Assert.Equal(0, keyLoads);
        if (published.Count == 0) published.Add(await ReadDiagnosticsAsync(client, uri, token));
        Assert.Contains(published.SelectMany(DiagnosticItems), item => DiagnosticLine(item) == 8 &&
            item.GetProperty("severity").GetInt32() == 2);
        Assert.DoesNotContain(published.SelectMany(DiagnosticItems), item => DiagnosticLine(item) == 4);

        var loadingKeys = await CompleteAsync(10, keyLine.Length - 1);
        Assert.True(loadingKeys.GetProperty("isIncomplete").GetBoolean());
        int closingKeyLine = document.Count(character => character == '\n') + 2;
        await SendAsync(client, new { jsonrpc = "2.0", method = "textDocument/didChange",
            @params = new { textDocument = new { uri, version = 2 },
                contentChanges = new[] { new { text = document + "\n###\nGET /accounts(name='Ada')\n###\nGET /WhoAmI\n###\nGET /WhoAmI()\n###\nGET /GetBySize" } } } }, token);
        var beforeKeys = await ReadDiagnosticsAsync(client, uri, token);
        Assert.DoesNotContain(DiagnosticItems(beforeKeys), item => DiagnosticLine(item) == closingKeyLine);
        Assert.DoesNotContain(DiagnosticItems(beforeKeys), item =>
            DiagnosticLine(item) == closingKeyLine + 2 || DiagnosticLine(item) == closingKeyLine + 4);
        var missingArguments = Assert.Single(DiagnosticItems(beforeKeys), item => DiagnosticLine(item) == closingKeyLine + 6);
        Assert.Equal("A function call requires parentheses.", missingArguments.GetProperty("message").GetString());
        keysReady.SetResult(new(new() { ["accounts"] = [["name", "fax"]] }));
        var afterKeys = await ReadDiagnosticsAsync(client, uri, token);
        var keyWarning = Assert.Single(DiagnosticItems(afterKeys), item => DiagnosticLine(item) == closingKeyLine);
        Assert.Contains("Add fax", keyWarning.GetProperty("message").GetString());
        JsonElement loadedKeys;
        do
        {
            loadedKeys = await CompleteAsync(10, keyLine.Length - 1);
        } while (loadedKeys.GetProperty("isIncomplete").GetBoolean());
        var fax = Assert.Single(loadedKeys.GetProperty("items").EnumerateArray());
        Assert.Equal("fax", fax.GetProperty("label").GetString());
        Assert.Equal("fax=", fax.GetProperty("textEdit").GetProperty("newText").GetString());
        Assert.Equal(1, keyLoads);

        var function = Assert.Single((await CompleteAsync(12, functionLine.Length)).GetProperty("items").EnumerateArray());
        Assert.Equal(3, function.GetProperty("kind").GetInt32());
        Assert.Equal("WhoAmI()", function.GetProperty("textEdit").GetProperty("newText").GetString());
        var action = Assert.Single((await CompleteAsync(14, actionLine.Length)).GetProperty("items").EnumerateArray());
        Assert.Equal(2, action.GetProperty("kind").GetInt32());
        Assert.Equal("SetStatus", action.GetProperty("filterText").GetString());
        Assert.Equal("Microsoft.Dynamics.CRM.SetStatus", action.GetProperty("textEdit").GetProperty("newText").GetString());
        Assert.Contains("Status: Edm.Int32", action.GetProperty("detail").GetString());
        var stale = await CompleteAsync(14, actionLine.Length + 1);
        Assert.True(stale.GetProperty("isIncomplete").GetBoolean());
        Assert.Empty(stale.GetProperty("items").EnumerateArray());
        var functionWithParameter = Assert.Single((await CompleteAsync(16, "GET /GetByS".Length)).GetProperty("items").EnumerateArray());
        Assert.Equal(2, functionWithParameter.GetProperty("insertTextFormat").GetInt32());
        Assert.Equal("GetBySize($0)", functionWithParameter.GetProperty("textEdit").GetProperty("newText").GetString());
        var argument = Assert.Single((await CompleteAsync(18, "GET /GetBySize(".Length)).GetProperty("items").EnumerateArray());
        Assert.Equal("Size=", argument.GetProperty("textEdit").GetProperty("newText").GetString());
        Assert.Equal("Edm.Int32", argument.GetProperty("detail").GetString());
        var signature = await FeatureAsync("signatureHelp",
            new { textDocument = new { uri }, position = new { line = 18, character = "GET /GetBySize(".Length } });
        Assert.Equal("GetBySize(Size: Edm.Int32)", Assert.Single(signature.GetProperty("signatures").EnumerateArray())
            .GetProperty("label").GetString());
        Assert.Equal(0, signature.GetProperty("activeParameter").GetInt32());
        var bodyParameter = Assert.Single((await CompleteAsync(25, 5)).GetProperty("items").EnumerateArray());
        var bodyEdit = bodyParameter.GetProperty("textEdit");
        Assert.Equal("\"Status\": ", bodyEdit.GetProperty("newText").GetString());
        Assert.Equal(2, bodyEdit.GetProperty("range").GetProperty("start").GetProperty("character").GetInt32());
        Assert.Equal("Edm.Int32", bodyParameter.GetProperty("detail").GetString());
        var lambdaMember = Assert.Single((await CompleteAsync(28, lambdaLine.Length - 1)).GetProperty("items").EnumerateArray());
        Assert.Equal("fullname", lambdaMember.GetProperty("label").GetString());
        Assert.Equal(10, lambdaMember.GetProperty("kind").GetInt32());
        Assert.Equal(lambdaLine.IndexOf("full", StringComparison.Ordinal), lambdaMember.GetProperty("textEdit")
            .GetProperty("range").GetProperty("start").GetProperty("character").GetInt32());
        var continuation = Assert.Single((await CompleteAsync(31, "  ?$select=na".Length)).GetProperty("items").EnumerateArray());
        Assert.Equal("name", continuation.GetProperty("label").GetString());
        var continuationRange = continuation.GetProperty("textEdit").GetProperty("range");
        Assert.Equal(31, continuationRange.GetProperty("start").GetProperty("line").GetInt32());
        Assert.Equal("  ?$select=".Length, continuationRange.GetProperty("start").GetProperty("character").GetInt32());
        Assert.Contains(published.SelectMany(DiagnosticItems), item => DiagnosticLine(item) == 32 &&
            item.GetProperty("range").GetProperty("start").GetProperty("character").GetInt32() == "  &$orderby=".Length);
        var operators = (await CompleteAsync(35, "  ?$filter=name ".Length)).GetProperty("items").EnumerateArray();
        Assert.Contains(operators, item => item.GetProperty("label").GetString() == "eq");
        foreach (var (line, columnIndex) in emptyFilters)
        {
            var result = await CompleteAsync(line, columnIndex);
            var members = result.GetProperty("items").EnumerateArray();
            var name = Assert.Single(members, item => item.GetProperty("label").GetString() == "name");
            Assert.DoesNotContain(members, item => item.GetProperty("label").GetString() == "$filter");
            var editRange = name.GetProperty("textEdit").GetProperty("range");
            var defaultRange = result.GetProperty("itemDefaults").GetProperty("editRange");
            Assert.Equal(editRange.ToString(), defaultRange.ToString());
            Assert.Equal(line, defaultRange.GetProperty("start").GetProperty("line").GetInt32());
            Assert.Equal(columnIndex, defaultRange.GetProperty("start").GetProperty("character").GetInt32());
            Assert.Equal(columnIndex, defaultRange.GetProperty("end").GetProperty("character").GetInt32());
        }

        int filterOptionLine = document.Count(character => character == '\n');
        const string filterOption = "  &$filter";
        var optionList = await CompleteAsync(filterOptionLine, filterOption.Length);
        Assert.True(optionList.GetProperty("isIncomplete").GetBoolean());
        var filterOptionItem = Assert.Single(optionList.GetProperty("items").EnumerateArray());
        Assert.Equal("$filter", filterOptionItem.GetProperty("label").GetString());
        Assert.Empty(filterOptionItem.GetProperty("commitCharacters").EnumerateArray());

        await EditAsync(3, document + "=");
        var valueList = (await CompleteAsync(filterOptionLine, filterOption.Length + 1)).GetProperty("items").EnumerateArray();
        Assert.Contains(valueList, item => item.GetProperty("label").GetString() == "name");
        Assert.DoesNotContain(valueList, item => item.GetProperty("label").GetString() == "$filter");

        await EditAsync(4, document + "=AME");
        var filtered = Assert.Single((await CompleteAsync(filterOptionLine, filterOption.Length + 4))
            .GetProperty("items").EnumerateArray());
        Assert.Equal("name", filtered.GetProperty("label").GetString());

        const string comparison = "=statecode eq ";
        await EditAsync(5, document + comparison);
        int choiceColumn = filterOption.Length + comparison.Length;
        var pendingChoice = await CompleteAsync(filterOptionLine, choiceColumn);
        Assert.True(pendingChoice.GetProperty("isIncomplete").GetBoolean());
        await using var optionsJson = new MemoryStream("""{"OptionSet":{"Options":[{"Value":1,"Label":{"UserLocalizedLabel":{"Label":"Inactive"}}}]}}"""u8.ToArray());
        choiceReady.SetResult(await DataverseChoiceOptions.ReadAsync(optionsJson, token));
        JsonElement[] options;
        do
        {
            await Task.Delay(10, token);
            options = (await CompleteAsync(filterOptionLine, choiceColumn)).GetProperty("items").EnumerateArray().ToArray();
        } while (!options.Any(item => item.GetProperty("label").GetString() == "Inactive"));
        var choiceEdit = Assert.Single(options).GetProperty("textEdit");
        Assert.Equal("1", choiceEdit.GetProperty("newText").GetString());
        Assert.Equal(choiceColumn, choiceEdit.GetProperty("range").GetProperty("start").GetProperty("character").GetInt32());

        await EditAsync(6, document + comparison + "1");
        var numericChoice = Assert.Single((await CompleteAsync(filterOptionLine, choiceColumn + 1))
            .GetProperty("items").EnumerateArray());
        Assert.Equal("Inactive", numericChoice.GetProperty("label").GetString());
        Assert.Equal("1", numericChoice.GetProperty("filterText").GetString());
        var choiceHover = await FeatureAsync("hover", new { textDocument = new { uri },
            position = new { line = filterOptionLine, character = choiceColumn } });
        Assert.Equal("Inactive (1)", choiceHover.GetProperty("contents").GetProperty("value").GetString());
        Assert.Equal(1, choiceLoads);

        const string lambdaDraft = "GET /accounts?$filter=contact_customer_accounts/";
        await EditAsync(7, document + comparison + "1\n###\n" + lambdaDraft);
        var lambdaItems = (await CompleteAsync(filterOptionLine + 2, lambdaDraft.Length)).GetProperty("items").EnumerateArray();
        var any = Assert.Single(lambdaItems, item => item.GetProperty("label").GetString() == "any");
        Assert.Equal(2, any.GetProperty("insertTextFormat").GetInt32());
        Assert.Equal("any(${1:c}:$1/$0)", any.GetProperty("textEdit").GetProperty("newText").GetString());
        var exists = Assert.Single(lambdaItems, item => item.GetProperty("label").GetString() == "any()");
        Assert.Equal(1, exists.GetProperty("insertTextFormat").GetInt32());
        Assert.Equal("any()", exists.GetProperty("textEdit").GetProperty("newText").GetString());
        await EditAsync(8, document + comparison + "1\n###\n" + lambdaDraft + "any()");

        published.Clear();
        await SelectAsync("test");
        var switching = await CompleteAsync(0, shortLine.Length);
        Assert.Empty(switching.GetProperty("items").EnumerateArray());
        testReady.SetResult(test);
        var switched = await ReadyAsync();
        Assert.Equal("accounts_test", Assert.Single(switched.GetProperty("items").EnumerateArray()).GetProperty("label").GetString());
        if (published.Count < 2) published.Add(await ReadDiagnosticsAsync(client, uri, token));
        Assert.Empty(DiagnosticItems(published[0]));
        Assert.DoesNotContain(published.SelectMany(DiagnosticItems), item => DiagnosticLine(item) == 8);
        Assert.Empty((await CompleteAsync(10, keyLine.Length - 1)).GetProperty("items").EnumerateArray());
        Assert.Equal(1, keyLoads);
        await SelectAsync("dev");
        Assert.Equal("accounts", Assert.Single((await ReadyAsync()).GetProperty("items").EnumerateArray()).GetProperty("label").GetString());
        Assert.Equal(2, loads);
        const string edited = "POST /accounts";
        await EditAsync(9, edited);
        var afterEdit = await CompleteAsync(0, edited.Length);
        Assert.True(afterEdit.GetProperty("isIncomplete").GetBoolean());
        Assert.Equal("accounts", Assert.Single(afterEdit.GetProperty("items").EnumerateArray()).GetProperty("label").GetString());

        const string multilineExpansion = """
            GET /accounts
              ?$expand=contact_customer_accounts(
                $select=full;
                $filter=fullname ne null
                  and full
              )
            """;
        await EditAsync(10, multilineExpansion);
        var nestedColumn = Assert.Single((await CompleteAsync(2, "    $select=full".Length)).GetProperty("items").EnumerateArray());
        Assert.Equal("fullname", nestedColumn.GetProperty("label").GetString());
        var nestedFilterColumn = Assert.Single((await CompleteAsync(4, "      and full".Length)).GetProperty("items").EnumerateArray());
        Assert.Equal("fullname", nestedFilterColumn.GetProperty("label").GetString());
        var nestedFilterEdit = nestedFilterColumn.GetProperty("textEdit").GetProperty("range").GetProperty("start");
        Assert.Equal(4, nestedFilterEdit.GetProperty("line").GetInt32());
        Assert.Equal("      and ".Length, nestedFilterEdit.GetProperty("character").GetInt32());
        var nestedWarning = Assert.Single(DiagnosticItems(await EditAsync(11,
            multilineExpansion.Replace("$select=full;", "$select=fullname;", StringComparison.Ordinal))));
        Assert.Equal(4, DiagnosticLine(nestedWarning));
        Assert.Equal("      and ".Length, nestedWarning.GetProperty("range").GetProperty("start").GetProperty("character").GetInt32());

        var hover = await FeatureAsync("hover",
            new { textDocument = new { uri }, position = new { line = 2, character = "    $select=full".Length } });
        Assert.Equal("Full Name (fullname)\nType: String (Edm.String)\nTable: contact\nSchema name: FullName\n" +
            "Required level: Optional\nRead-only\n\nThe contact's full name.",
            hover.GetProperty("contents").GetProperty("value").GetString());
        var fold = Assert.Single((await FeatureAsync("foldingRange", new { textDocument = new { uri } })).EnumerateArray());
        Assert.Equal(1, fold.GetProperty("startLine").GetInt32());
        Assert.Equal(4, fold.GetProperty("endLine").GetInt32());

        const string broken = "###\n# @name contactList\nGET /accounts?$select=accountnuber";
        await EditAsync(12, broken);
        var symbol = Assert.Single((await FeatureAsync("documentSymbol", new { textDocument = new { uri } })).EnumerateArray());
        Assert.Equal("contactList", symbol.GetProperty("name").GetString());
        Assert.Equal(2, symbol.GetProperty("selectionRange").GetProperty("start").GetProperty("line").GetInt32());
        var actions = await FeatureAsync("codeAction", new { textDocument = new { uri },
            range = new { start = new { line = 2, character = 25 }, end = new { line = 2, character = 26 } } });
        var fix = Assert.Single(actions.EnumerateArray());
        Assert.Equal("accountnumber", Assert.Single(fix.GetProperty("edit").GetProperty("changes").GetProperty(uri).EnumerateArray())
            .GetProperty("newText").GetString());

        const string unclosed = "GET /accounts?$expand=contact_customer_accounts($select=fullname";
        await EditAsync(13, unclosed);
        var closers = await FeatureAsync("codeAction", new { textDocument = new { uri },
            range = new { start = new { line = 0, character = 47 }, end = new { line = 0, character = 48 } } });
        var closer = Assert.Single(closers.EnumerateArray());
        Assert.Equal("Close the OData group", closer.GetProperty("title").GetString());

        const string sortOption = "  &$orderby=";
        const string sortDirection = "  &$orderby=name ";
        await EditAsync(14, "GET /accounts\n  ?$select=name\n" + sortOption + "\n###\nGET /accounts\n  ?$select=name\n" + sortDirection);
        var orderBy = await CompleteAsync(2, sortOption.Length);
        var nameItem = Assert.Single(orderBy.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("label").GetString() == "name");
        Assert.Equal(10, nameItem.GetProperty("kind").GetInt32());
        Assert.Equal(sortOption.Length, nameItem.GetProperty("textEdit").GetProperty("range").GetProperty("start").GetProperty("character").GetInt32());
        Assert.Equal(sortOption.Length, orderBy.GetProperty("itemDefaults").GetProperty("editRange")
            .GetProperty("start").GetProperty("character").GetInt32());
        var directions = (await CompleteAsync(6, sortDirection.Length)).GetProperty("items").EnumerateArray();
        Assert.Equal(["asc", "desc"], directions.Select(item => item.GetProperty("label").GetString()));

        const string keyedSort = "GET /accounts(name='1',_ownerid_value='{{ownerId}}')\n" +
            "  ?$select=name\n  &$expand=ownerid($select=name)\n  &$orderby=";
        await EditAsync(15, keyedSort);
        Assert.Empty((await CompleteAsync(3, sortOption.Length)).GetProperty("items").EnumerateArray());
        var keyedDiagnostics = await EditAsync(16, keyedSort + "name");
        Assert.Contains(keyedDiagnostics.GetProperty("diagnostics").EnumerateArray(),
            item => item.GetProperty("message").GetString() == "$orderby requires a collection of rows.");

        const string narrowedSort = "  &$orderby=accountnumber,acc";
        await EditAsync(17, "GET /accounts\n  ?$select=accountid\n" + narrowedSort);
        var narrowed = Assert.Single((await CompleteAsync(2, narrowedSort.Length)).GetProperty("items").EnumerateArray());
        Assert.Equal("accountid", narrowed.GetProperty("label").GetString());

        await SendAsync(client, new { jsonrpc = "2.0", id = 2, method = "shutdown" }, token);
        await ReceiveResponseAsync(2);
        await SendAsync(client, new { jsonrpc = "2.0", method = "exit" }, token);
        await running.WaitAsync(token);

        Task SelectAsync(string profile) => SendAsync(client, new
        {
            jsonrpc = "2.0", method = "xrmtools/odata/setEnvironment",
            @params = new { name = profile, organizationUrl = $"https://{profile}.example.invalid" }
        }, token);

        async Task<JsonElement> EditAsync(int version, string text)
        {
            await SendAsync(client, new { jsonrpc = "2.0", method = "textDocument/didChange",
                @params = new { textDocument = new { uri, version }, contentChanges = new[] { new { text } } } }, token);
            return await ReadDiagnosticsAsync(client, uri, token);
        }

        async Task<JsonElement> CompleteAsync(int line, int character)
        {
            await SendAsync(client, new { jsonrpc = "2.0", id = 3, method = "textDocument/completion",
                @params = new { textDocument = new { uri }, position = new { line, character } } }, token);
            return (await ReceiveResponseAsync(3)).GetProperty("result");
        }

        async Task<JsonElement> FeatureAsync(string method, object parameters)
        {
            await SendAsync(client, new { jsonrpc = "2.0", id = 4, method = "textDocument/" + method, @params = parameters }, token);
            return (await ReceiveResponseAsync(4)).GetProperty("result");
        }

        async Task<JsonElement> ReceiveResponseAsync(int id)
        {
            while (true)
            {
                var response = await ReceiveAsync(client, token);
                if (response.TryGetProperty("id", out var responseId))
                {
                    Assert.Equal(id, responseId.GetInt32());
                    return response;
                }
                Assert.Equal("textDocument/publishDiagnostics", response.GetProperty("method").GetString());
                published.Add(response.GetProperty("params"));
            }
        }

        static IEnumerable<JsonElement> DiagnosticItems(JsonElement notification) =>
            notification.GetProperty("diagnostics").EnumerateArray();

        static int DiagnosticLine(JsonElement diagnostic) =>
            diagnostic.GetProperty("range").GetProperty("start").GetProperty("line").GetInt32();

        async Task<JsonElement> ReadyAsync(string? symbol = null)
        {
            while (true)
            {
                var response = await CompleteAsync(0, shortLine.Length);
                if (response.GetProperty("items").EnumerateArray().Any(item => symbol is null ||
                    item.TryGetProperty("data", out var data) && data.GetProperty("xrmtoolsSymbol").GetString() == symbol))
                    return response;
                await Task.Delay(1, token);
            }
        }
    }

    [Fact]
    public async Task CancellingHoverKeepsServerAvailable()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var (client, server) = FullDuplexStream.CreatePair();
        using var clientStream = client;
        using var serverStream = server;
        var schema = await DataverseODataSchemaTests.ReadSchemaAsync("accounts");
        var hoverStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = ODataLanguageServer.RunAsync(server, server, token, (_, _) => Task.FromResult(schema),
            loadColumnDetails: async (_, _, cancellationToken) =>
            {
                hoverStarted.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("The metadata request must only complete upon cancellation.");
            });
        const string uri = "file:///cancel.odata";
        const string query = "GET /accounts?$select=name";
        var textDocument = new { uri };
        await SendAsync(client, new { jsonrpc = "2.0", id = 1, method = "initialize", @params = new { capabilities = new { } } }, token);
        Assert.True((await ReceiveAsync(client, token)).TryGetProperty("result", out _));
        await SendAsync(client, new { jsonrpc = "2.0", method = "xrmtools/odata/setEnvironment",
            @params = new { name = "dev", organizationUrl = "https://dev.example.invalid" } }, token);
        await SendAsync(client, new { jsonrpc = "2.0", method = "textDocument/didOpen",
            @params = new { textDocument = new { uri, version = 1, text = query + MetadataReadyProbe } } }, token);
        await WaitForMetadataAsync(client, uri, token);

        await SendAsync(client, new { jsonrpc = "2.0", id = "hover", method = "textDocument/hover",
            @params = new { textDocument, position = new { line = 0, character = query.Length - 1 } } }, token);
        await hoverStarted.Task.WaitAsync(token);
        await SendAsync(client, new { jsonrpc = "2.0", method = "$/cancelRequest", @params = new { id = "hover" } }, token);
        var cancelled = await ReceiveAsync(client, token);
        Assert.Equal("hover", cancelled.GetProperty("id").GetString());
        Assert.Equal(-32800, cancelled.GetProperty("error").GetProperty("code").GetInt32());

        await SendAsync(client, new { jsonrpc = "2.0", id = 2, method = "textDocument/completion",
            @params = new { textDocument, position = new { line = 0, character = query.Length - 2 } } }, token);
        var completion = await ReceiveAsync(client, token);
        Assert.Contains(completion.GetProperty("result").GetProperty("items").EnumerateArray(),
            item => item.GetProperty("label").GetString() == "name");
        await SendAsync(client, new { jsonrpc = "2.0", id = 3, method = "shutdown" }, token);
        Assert.Equal(JsonValueKind.Null, (await ReceiveAsync(client, token)).GetProperty("result").ValueKind);
        await SendAsync(client, new { jsonrpc = "2.0", method = "exit" }, token);
        await running.WaitAsync(token);
    }

    [Fact]
    public async Task RealExecutablePublishesDiagnosticsAndCompletesODataQueryOptions()
    {
        var executable = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "xrmtools.exe" : "xrmtools");
        var info = new ProcessStartInfo(executable)
        {
            ArgumentList = { "odata", "lsp", "--stdio" },
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        // The server should work without resolving any CLI environment settings.
        info.Environment["XRMTOOLS_HOME"] = "invalid-relative-path";
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Failed to start the OData language server.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var input = process.StandardInput.BaseStream;
        var output = process.StandardOutput.BaseStream;
        var stderr = process.StandardError.ReadToEndAsync(token);
        const string uri = "file:///test.odata";

        try
        {
            await SendAsync(input, new { jsonrpc = "2.0", id = "init", method = "initialize", @params = new { capabilities = new { } } }, token);
            var initialize = await ReceiveAsync(output, token);
            Assert.Equal("init", initialize.GetProperty("id").GetString());
            var capabilities = initialize.GetProperty("result").GetProperty("capabilities");
            Assert.Equal("utf-16", capabilities.GetProperty("positionEncoding").GetString());
            Assert.True(capabilities.GetProperty("textDocumentSync").GetProperty("openClose").GetBoolean());
            Assert.Equal(1, capabilities.GetProperty("textDocumentSync").GetProperty("change").GetInt32());
            Assert.True(capabilities.GetProperty("documentFormattingProvider").GetBoolean());
            Assert.Equal("\n", capabilities.GetProperty("documentOnTypeFormattingProvider")
                .GetProperty("firstTriggerCharacter").GetString());
            Assert.Contains("=", capabilities.GetProperty("completionProvider").GetProperty("triggerCharacters").EnumerateArray()
                .Select(character => character.GetString()));
            await SendAsync(input, new { jsonrpc = "2.0", method = "initialized", @params = new { } }, token);

            const string invalidLine = "WRONG /rocket🚀";
            await SendAsync(input, new
            {
                jsonrpc = "2.0", method = "textDocument/didOpen",
                @params = new { textDocument = new { uri, languageId = "odata", version = 1, text = $"### Demo\r\n  {invalidLine}\r\n" } }
            }, token);
            var opened = await ReadDiagnosticsAsync(output, uri, token);
            Assert.Equal(1, opened.GetProperty("version").GetInt32());
            var diagnostic = Assert.Single(opened.GetProperty("diagnostics").EnumerateArray());
            Assert.Contains("expected METHOD URL", diagnostic.GetProperty("message").GetString());
            var range = diagnostic.GetProperty("range");
            Assert.Equal(1, range.GetProperty("start").GetProperty("line").GetInt32());
            Assert.Equal(2, range.GetProperty("start").GetProperty("character").GetInt32());
            Assert.Equal(2 + invalidLine.Length, range.GetProperty("end").GetProperty("character").GetInt32());

            await ChangeAsync(2, "GET /accounts\n");
            await ChangeAsync(3, "@bad\n# @name 123\nGET /accounts HTTP/2\nInvalid header\n");
            var fixedDocument = await ReadDiagnosticsAsync(output, uri, token);
            Assert.Equal(2, fixedDocument.GetProperty("version").GetInt32());
            Assert.Empty(fixedDocument.GetProperty("diagnostics").EnumerateArray());
            var invalidAgain = await ReadDiagnosticsAsync(output, uri, token);
            Assert.Equal(3, invalidAgain.GetProperty("version").GetInt32());
            Assert.Collection(invalidAgain.GetProperty("diagnostics").EnumerateArray(),
                item => Assert.Contains("expected @name = value", item.GetProperty("message").GetString()),
                item => Assert.Contains("expected # @name identifier", item.GetProperty("message").GetString()),
                item => Assert.Contains("HTTP/1.1", item.GetProperty("message").GetString()),
                item => Assert.Contains("expected a header", item.GetProperty("message").GetString()));

            const string edit = "  PATCH /contacts({{createContact.response.body.$.contactid}})?$se";
            const string nestedEdit = "GET /contacts?$expand=parentcustomerid_account($se)";
            await ChangeAsync(4, $"### Reassign contact\r\n{edit}\r\n\r\nGET /accounts?$se\r\n###\r\n{nestedEdit}");
            Assert.Empty((await ReadDiagnosticsAsync(output, uri, token)).GetProperty("diagnostics").EnumerateArray());
            var completion = Assert.Single((await CompleteAsync(1, edit.Length)).GetProperty("items").EnumerateArray());
            Assert.Equal("$select", completion.GetProperty("label").GetString());
            Assert.False(completion.TryGetProperty("data", out _));
            Assert.Empty(completion.GetProperty("commitCharacters").EnumerateArray());
            Assert.Equal(1, completion.GetProperty("insertTextFormat").GetInt32());
            Assert.Equal("$select", completion.GetProperty("filterText").GetString());
            var textEdit = completion.GetProperty("textEdit");
            Assert.Equal("$select=", textEdit.GetProperty("newText").GetString());
            var replacement = textEdit.GetProperty("range");
            Assert.Equal(1, replacement.GetProperty("start").GetProperty("line").GetInt32());
            Assert.Equal(edit.Length - 3, replacement.GetProperty("start").GetProperty("character").GetInt32());
            Assert.Equal(edit.Length, replacement.GetProperty("end").GetProperty("character").GetInt32());
            await SendAsync(input, new
            {
                jsonrpc = "2.0", id = "invalid", method = "textDocument/completion",
                @params = new { textDocument = new { uri }, position = new[] { 1, 2 } }
            }, token);
            var invalid = await ReceiveAsync(output, token);
            Assert.Equal("invalid", invalid.GetProperty("id").GetString());
            Assert.True(invalid.TryGetProperty("error", out _));
            Assert.Single((await CompleteAsync(1, edit.Length)).GetProperty("items").EnumerateArray());
            Assert.Empty((await CompleteAsync(3, "GET /accounts?$se".Length)).EnumerateArray());
            var nested = Assert.Single((await CompleteAsync(5, nestedEdit.Length - 1)).GetProperty("items").EnumerateArray());
            Assert.Equal(14, nested.GetProperty("kind").GetInt32());
            Assert.Equal("$select=", nested.GetProperty("textEdit").GetProperty("newText").GetString());

            const string filter = "GET /accounts?$filter=name eq";
            await ChangeAsync(5, filter);
            var filterError = Assert.Single((await ReadDiagnosticsAsync(output, uri, token))
                .GetProperty("diagnostics").EnumerateArray());
            Assert.Contains("Expected an expression", filterError.GetProperty("message").GetString());
            Assert.Equal(filter.Length - 2, filterError.GetProperty("range").GetProperty("start").GetProperty("character").GetInt32());
            await ChangeAsync(6, filter + " 'Ada'");
            Assert.Empty((await ReadDiagnosticsAsync(output, uri, token)).GetProperty("diagnostics").EnumerateArray());

            const string invalidExpand = "GET /accounts?$expand=contacts/$ref($select=name)";
            await ChangeAsync(7, invalidExpand);
            int selectColumn = invalidExpand.IndexOf("$select", StringComparison.Ordinal);
            AssertExpandDiagnostic(await ReadDiagnosticsAsync(output, uri, token), selectColumn);
            await ChangeAsync(8, "  " + invalidExpand);
            AssertExpandDiagnostic(await ReadDiagnosticsAsync(output, uri, token), 2 + selectColumn);
            await ChangeAsync(9, invalidExpand.Replace("$ref(", "$count(").Replace("$select=name", "$filter=active"));
            Assert.Empty((await ReadDiagnosticsAsync(output, uri, token)).GetProperty("diagnostics").EnumerateArray());

            const string longTarget = "/accounts?$select=name,accountnumber&$expand=contact_customer_accounts($select=fullname;" +
                "$filter=statecode eq 0 and contains(fullname,'Ada and Grace') and emailaddress1 ne null and startswith(fullname,'A'))&$top=20";
            const string tail = "\r\nAccept: application/json\r\n\r\n{ \"note\": \"untouched\" }\r\n###\r\nGET /contacts?$select=fullname" +
                "\r\n###\r\nGET /contacts?$filter=";
            string original = "### Accounts\r\nGET " + longTarget + tail;
            await ChangeAsync(10, original);
            await ReadDiagnosticsAsync(output, uri, token);
            var formatEdit = Assert.Single((await FormatAsync()).EnumerateArray());
            Assert.Equal(1, formatEdit.GetProperty("range").GetProperty("start").GetProperty("line").GetInt32());
            Assert.Equal(4, formatEdit.GetProperty("range").GetProperty("start").GetProperty("character").GetInt32());
            Assert.Equal(4 + longTarget.Length, formatEdit.GetProperty("range").GetProperty("end").GetProperty("character").GetInt32());
            string formattedTarget = formatEdit.GetProperty("newText").GetString()!;
            Assert.Equal("/accounts\r\n  ?$select=name,accountnumber\r\n  &$expand=contact_customer_accounts(\r\n" +
                "    $select=fullname;\r\n    $filter=statecode eq 0\r\n      and contains(fullname,'Ada and Grace')\r\n" +
                "      and emailaddress1 ne null\r\n      and startswith(fullname,'A')\r\n  )\r\n  &$top=20", formattedTarget);
            string formatted = original.Replace(longTarget, formattedTarget, StringComparison.Ordinal);
            var requests = ODataDocument.Parse(formatted).Requests;
            Assert.Equal(ODataDocument.Parse(original).Requests.Select(request => request.Target), requests.Select(request => request.Target));
            Assert.Equal("Accept", Assert.Single(requests[0].Headers).Key);
            Assert.Equal("{ \"note\": \"untouched\" }", requests[0].Body);
            await ChangeAsync(11, formatted);
            await ReadDiagnosticsAsync(output, uri, token);
            Assert.Empty((await FormatAsync()).EnumerateArray());
            var tabEdit = Assert.Single((await FormatAsync(insertSpaces: false)).EnumerateArray());
            Assert.Contains("\r\n\t\t\tand contains", tabEdit.GetProperty("newText").GetString());

            await ChangeAsync(12, "GET /accounts\r\n?$select=name");
            await ReadDiagnosticsAsync(output, uri, token);
            await SendAsync(input, new
            {
                jsonrpc = "2.0", id = "indent", method = "textDocument/onTypeFormatting",
                @params = new { textDocument = new { uri }, position = new { line = 1, character = 0 },
                    ch = "\n", options = new { tabSize = 2, insertSpaces = true } }
            }, token);
            var indentEdit = Assert.Single((await ReceiveAsync(output, token)).GetProperty("result").EnumerateArray());
            Assert.Equal("  ", indentEdit.GetProperty("newText").GetString());
            Assert.Equal(1, indentEdit.GetProperty("range").GetProperty("start").GetProperty("line").GetInt32());

            static void AssertExpandDiagnostic(JsonElement response, int column)
            {
                var error = Assert.Single(response.GetProperty("diagnostics").EnumerateArray());
                Assert.Contains("$expand/$ref", error.GetProperty("message").GetString());
                Assert.Equal(column, error.GetProperty("range").GetProperty("start").GetProperty("character").GetInt32());
            }

            await SendAsync(input, new { jsonrpc = "2.0", method = "textDocument/didClose", @params = new { textDocument = new { uri } } }, token);
            var closed = await ReadDiagnosticsAsync(output, uri, token);
            Assert.Empty(closed.GetProperty("diagnostics").EnumerateArray());
            Assert.False(closed.TryGetProperty("version", out _));

            await SendAsync(input, new { jsonrpc = "2.0", id = 2, method = "shutdown" }, token);
            var shutdown = await ReceiveAsync(output, token);
            Assert.Equal(2, shutdown.GetProperty("id").GetInt32());
            Assert.Equal(JsonValueKind.Null, shutdown.GetProperty("result").ValueKind);
            await SendAsync(input, new { jsonrpc = "2.0", method = "exit" }, token);
            await process.WaitForExitAsync(token);
            Assert.Equal(0, process.ExitCode);
            Assert.Empty(await stderr);
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }

        Task ChangeAsync(int version, string text) => SendAsync(input, new
        {
            jsonrpc = "2.0", method = "textDocument/didChange",
            @params = new { textDocument = new { uri, version }, contentChanges = new[] { new { text } } }
        }, token);

        async Task<JsonElement> FormatAsync(bool insertSpaces = true)
        {
            await SendAsync(input, new { jsonrpc = "2.0", id = "format", method = "textDocument/formatting",
                @params = new { textDocument = new { uri }, options = new { tabSize = 2, insertSpaces } } }, token);
            return (await ReceiveAsync(output, token)).GetProperty("result");
        }

        async Task<JsonElement> CompleteAsync(int line, int character)
        {
            await SendAsync(input, new
            {
                jsonrpc = "2.0", id = 4, method = "textDocument/completion",
                @params = new { textDocument = new { uri }, position = new { line, character } }
            }, token);
            return (await ReceiveAsync(output, token)).GetProperty("result");
        }
    }

    private const string MetadataReadyProbe = "\n###\nGET /accounts?$select=unknowncolumn";

    private static async Task WaitForMetadataAsync(Stream stream, string uri, CancellationToken token)
    {
        while (true)
        {
            var diagnostics = (await ReadDiagnosticsAsync(stream, uri, token)).GetProperty("diagnostics");
            if (diagnostics.EnumerateArray().Any(item => item.GetProperty("severity").GetInt32() == 2)) return;
        }
    }

    private static async Task<JsonElement> ReadDiagnosticsAsync(Stream stream, string uri, CancellationToken token)
    {
        var message = await ReceiveAsync(stream, token);
        Assert.Equal("textDocument/publishDiagnostics", message.GetProperty("method").GetString());
        var parameters = message.GetProperty("params");
        Assert.Equal(uri, parameters.GetProperty("uri").GetString());
        return parameters;
    }

    private static async Task SendAsync(Stream stream, object message, CancellationToken token)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(message);
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n"), token);
        await stream.WriteAsync(body, token);
        await stream.FlushAsync(token);
    }

    private static async Task<JsonElement> ReceiveAsync(Stream stream, CancellationToken token)
    {
        var header = new StringBuilder();
        var next = new byte[1];
        do
        {
            await stream.ReadExactlyAsync(next, token);
            header.Append((char)next[0]);
        } while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal));
        const string prefix = "Content-Length:";
        var length = Assert.Single(header.ToString().Split("\r\n"),
            line => line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        var body = new byte[int.Parse(length.AsSpan(prefix.Length), CultureInfo.InvariantCulture)];
        await stream.ReadExactlyAsync(body, token);
        return JsonSerializer.Deserialize<JsonElement>(body);
    }
}
