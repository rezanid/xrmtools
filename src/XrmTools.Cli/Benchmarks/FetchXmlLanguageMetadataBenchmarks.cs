namespace XrmTools.Cli.Benchmarks;

using System.Net;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using Nerdbank.Streams;
using StreamJsonRpc;
using XrmTools.Cli.FetchXml;
using XrmTools.Cli.TestSupport;
using XrmTools.Connections;
using XrmTools.Environments;

[MemoryDiagnoser]
[Config(typeof(TailLatency))]
public class FetchXmlLanguageMetadataBenchmarks
{
    private const string DocumentUri = "file:///fetchxml-metadata-benchmark.fetchxml";
    private const string TableText = "<fetch><entity name='acc' /></fetch>";
    private const string AttributeText = "<fetch><entity name='account'><attribute name='sta' /></entity></fetch>";
    private const string NestedLinkText =
        "<fetch><entity name='account'><link-entity name='contact' alias='parent'>" +
        "<link-entity name='account' from='' to='' /></link-entity></entity></fetch>";
    private const string ChoiceText =
        "<fetch><entity name='account'><filter><condition attribute='statuscode' operator='eq' value='A'/>" +
        "</filter></entity></fetch>";

    private static readonly byte[] Catalog = CreateCatalog();
    private static readonly byte[] ExplorerAccount = CreateTableMetadata("account", fetchXml: false);
    private static readonly byte[] FetchXmlAccount = CreateTableMetadata("account", fetchXml: true);
    private static readonly byte[] ExplorerContact = CreateTableMetadata("contact", fetchXml: false);
    private static readonly byte[] FetchXmlContact = CreateTableMetadata("contact", fetchXml: true);
    private static readonly byte[] ExplorerTag = CreateTableMetadata("tag", fetchXml: false);
    private static readonly byte[] FetchXmlTag = CreateTableMetadata("tag", fetchXml: true);
    private static readonly byte[] ChoiceOptions = CreateChoiceOptions();
    private static readonly byte[] DateMetadata =
        """{"value":[{"LogicalName":"createdon","DateTimeBehavior":{"Value":"UserLocal"}}]}"""u8.ToArray();
    private static readonly EnvironmentProfile CatalogProfile =
        new("catalog-benchmark", new Uri("https://catalog-benchmark.crm.dynamics.com/"));

    private HttpClient http = null!;
    private BackendConnections connections = null!;
    private MetadataHandler handler = null!;
    private JsonRpc client = null!;
    private Task languageServer = null!;
    private Stream clientStream = null!;
    private Stream serverStream = null!;
    private CancellationTokenSource lifetime = null!;
    private SystemTextJsonFormatter formatter = null!;
    private int version = 1;
    private int environmentNumber;
    private DirectoryInfo? revisionDirectory;
    private AuthenticationRevisionStore? revisions;

    [Params("Explorer", "FetchXml")]
    public string ProjectionMode { get; set; } = null!;

    [Params(true, false)]
    public bool RevisionChecks { get; set; }

    [GlobalSetup]
    public async Task SetUpAsync()
    {
        handler = new();
        if (RevisionChecks)
        {
            revisionDirectory = Directory.CreateTempSubdirectory("xrmtools-fetch-revisions-");
            revisions = new AuthenticationRevisionStore(revisionDirectory.FullName);
        }
        http = new(handler);
        connections = new BackendConnections(http, _ => new BackendAuthentication());
        lifetime = new();
        (clientStream, serverStream) = FullDuplexStream.CreatePair();
        Func<ODataEnvironment, CancellationToken, Task<DataverseTableSuggestion[]>> loadTables =
            ProjectionMode == "FetchXml"
                ? (environment, token) => ExplorerTableMetadataReader.ListTableSuggestionsFromRuntimeAsync(
                    connections, Profile(environment), token, includeDisplayNames: false)
                : (environment, token) => ExplorerTableMetadataReader.ListTableSuggestionsAsync(
                    connections, Profile(environment), token, includeDisplayNames: false);
        Func<ODataEnvironment, string, CancellationToken, Task<DataverseTableMetadata>> loadTable =
            ProjectionMode == "FetchXml"
                ? (environment, table, token) => ExplorerTableMetadataReader.ReadFetchXmlAsync(
                    connections, Profile(environment), table, token)
                : (environment, table, token) => ExplorerTableMetadataReader.ReadAsync(
                    connections, Profile(environment), table, token, includeAttributeTypeName: true);
        languageServer = FetchXmlLanguageServer.RunAsync(serverStream, serverStream, lifetime.Token,
            loadTables,
            loadTable,
            (environment, column, type, token) => DataverseChoiceOptions.LoadAsync(
                connections, Profile(environment), column, type, token),
            (environment, table, token) => ExplorerTableMetadataReader.ReadDateBehaviorsAsync(
                connections, Profile(environment), table, token),
            RevisionChecks ? environment => Task.FromResult<AuthenticationRevision?>(revisions!.ForProfile(Profile(environment))) : null);
        formatter = new();
        client = new(new HeaderDelimitedMessageHandler(clientStream, clientStream, formatter));
        client.StartListening();
        await client.InvokeWithParameterObjectAsync<JsonElement>("initialize", new { });
        await client.NotifyWithParameterObjectAsync("textDocument/didOpen",
            new { textDocument = new { uri = DocumentUri, version, text = TableText } });
        await SelectNewEnvironmentAsync();
        if (await CompleteAsync(TableText, CursorAfter(TableText, "name='acc")) != 1)
            throw new InvalidOperationException("The synthetic table catalog did not load.");
        await ChangeAsync(AttributeText);
        _ = await CompleteAsync(AttributeText, CursorAfter(AttributeText, "name='sta"));
        Console.WriteLine($"FetchXML LSP synthetic metadata ({ProjectionMode}) bytes: catalog={Catalog.Length}, " +
            $"Explorer account={ExplorerAccount.Length}, FetchXML account={FetchXmlAccount.Length}, " +
            $"Explorer contact={ExplorerContact.Length}, FetchXML contact={FetchXmlContact.Length}, " +
            $"Explorer tag={ExplorerTag.Length}, FetchXML tag={FetchXmlTag.Length}, choice options={ChoiceOptions.Length}");
        handler.Reset();
    }

    [IterationSetup(Target = nameof(ColdCatalogCompletionAsync))]
    public async Task PrepareColdCatalogAsync()
    {
        await ChangeAsync(TableText);
        handler.Reset();
    }

    [IterationSetup(Target = nameof(WarmCatalogCompletionAsync))]
    public async Task PrepareWarmCatalogAsync()
    {
        await ChangeAsync(TableText);
        await SelectNewEnvironmentAsync();
        _ = await CompleteAsync(TableText, CursorAfter(TableText, "name='acc"));
        handler.Reset();
    }

    [IterationSetup(Target = nameof(ColdNestedLinkCompletionAsync))]
    public async Task PrepareColdNestedLinkAsync()
    {
        await SelectNewEnvironmentAsync();
        await CompleteAsync(TableText, CursorAfter(TableText, "name='acc"));
        await ChangeAsync(NestedLinkText);
        handler.Reset();
    }

    [IterationSetup(Target = nameof(RepeatedNestedLinkEditingAsync))]
    public async Task PrepareRepeatedNestedLinkEditingAsync()
    {
        await SelectNewEnvironmentAsync();
        await CompleteAsync(TableText, CursorAfter(TableText, "name='acc"));
        await ChangeAsync(NestedLinkText);
        _ = await CompleteAsync(NestedLinkText, CursorAfter(NestedLinkText, "to='"));
        handler.Reset();
    }

    [IterationSetup(Target = nameof(ColdRelationshipResolutionAsync))]
    public async Task PrepareColdRelationshipResolutionAsync()
    {
        await ChangeAsync(TableText);
        await SelectNewEnvironmentAsync();
        await CompleteAsync(TableText, CursorAfter(TableText, "name='acc"));
        handler.Reset();
    }

    [IterationSetup(Target = nameof(WarmRelationshipResolutionAsync))]
    public async Task PrepareWarmRelationshipResolutionAsync()
    {
        await ChangeAsync(TableText);
        await SelectNewEnvironmentAsync();
        await CompleteAsync(TableText, CursorAfter(TableText, "name='acc"));
        if (await RelationshipChoicesAsync("account", "tag") == 0)
            throw new InvalidOperationException("The synthetic many-to-many relationship was not resolved.");
        handler.Reset();
    }

    [IterationSetup(Target = nameof(ColdChoiceCompletionAsync))]
    public async Task PrepareColdChoiceCompletionAsync()
    {
        await SelectNewEnvironmentAsync();
        await CompleteAsync(TableText, CursorAfter(TableText, "name='acc"));
        await ChangeAsync(AttributeText);
        _ = await CompleteAsync(AttributeText, CursorAfter(AttributeText, "name='sta"));
        await ChangeAsync(ChoiceText);
        handler.Reset();
    }

    [IterationSetup(Target = nameof(WarmChoiceCompletionAsync))]
    public async Task PrepareWarmChoiceCompletionAsync()
    {
        await SelectNewEnvironmentAsync();
        await CompleteAsync(TableText, CursorAfter(TableText, "name='acc"));
        await ChangeAsync(AttributeText);
        _ = await CompleteAsync(AttributeText, CursorAfter(AttributeText, "name='sta"));
        await ChangeAsync(ChoiceText);
        _ = await CompleteAsync(ChoiceText, CursorAfter(ChoiceText, "value='A"));
        handler.Reset();
    }

    [Benchmark]
    public async Task<int> ColdCatalogCompletionAsync()
    {
        await SelectNewEnvironmentAsync();
        int count = await CompleteAsync(TableText, CursorAfter(TableText, "name='acc"));
        RequireRequests(catalog: 1, table: 0, choices: 0, expectedResponseBytes: Catalog.Length);
        return count;
    }

    [Benchmark]
    public async Task<int> WarmCatalogCompletionAsync()
    {
        int count = await CompleteAsync(TableText, CursorAfter(TableText, "name='acc"));
        RequireRequests(catalog: 0, table: 0, choices: 0, expectedResponseBytes: 0);
        return count;
    }

    [Benchmark]
    public async Task<int> ColdNestedLinkCompletionAsync()
    {
        int count = await CompleteAsync(NestedLinkText, CursorAfter(NestedLinkText, "to='"));
        RequireRequests(catalog: 0, table: 1, choices: 0, expectedResponseBytes: TablePayloadBytes("contact"));
        return count;
    }

    [Benchmark]
    public async Task<int> RepeatedNestedLinkEditingAsync()
    {
        int count = 0;
        for (int edit = 0; edit < 5; edit++)
        {
            string text = NestedLinkText.Replace("to=''", $"to='parentcustomerid{edit}'", StringComparison.Ordinal);
            await ChangeAsync(text);
            count += await CompleteAsync(text, CursorAfter(text, "to='"));
        }
        RequireRequests(catalog: 0, table: 0, choices: 0, expectedResponseBytes: 0);
        return count;
    }

    [Benchmark]
    public async Task<int> ColdRelationshipResolutionAsync()
    {
        int count = await RelationshipChoicesAsync("account", "tag");
        RequireRequests(catalog: 0, table: 2, choices: 0,
            expectedResponseBytes: TablePayloadBytes("account") + TablePayloadBytes("tag"));
        if (count == 0) throw new InvalidOperationException("The synthetic many-to-many relationship was not resolved.");
        return count;
    }

    [Benchmark]
    public async Task<int> WarmRelationshipResolutionAsync()
    {
        int count = await RelationshipChoicesAsync("account", "tag");
        RequireRequests(catalog: 0, table: 0, choices: 0, expectedResponseBytes: 0);
        if (count == 0) throw new InvalidOperationException("The synthetic many-to-many relationship was not resolved.");
        return count;
    }

    [Benchmark]
    public async Task<int> ColdChoiceCompletionAsync()
    {
        int count = await CompleteAsync(ChoiceText, CursorAfter(ChoiceText, "value='A"));
        RequireRequests(catalog: 0, table: 0, choices: 1, expectedResponseBytes: ChoiceOptions.Length);
        return count;
    }

    [Benchmark]
    public async Task<int> WarmChoiceCompletionAsync()
    {
        int count = await CompleteAsync(ChoiceText, CursorAfter(ChoiceText, "value='A"));
        RequireRequests(catalog: 0, table: 0, choices: 0, expectedResponseBytes: 0);
        return count;
    }

    [Benchmark]
    public async Task<int> LegacyCatalogReaderAsync()
    {
        handler.Reset();
        int count = (await ExplorerTableMetadataReader.ListTableSuggestionsAsync(
            connections, CatalogProfile, CancellationToken.None, includeDisplayNames: false)).Length;
        RequireRequests(catalog: 1, table: 0, choices: 0, expectedResponseBytes: Catalog.Length);
        return count;
    }

    [Benchmark]
    public async Task<int> RuntimeCatalogReaderAsync()
    {
        handler.Reset();
        int count = (await ExplorerTableMetadataReader.ListTableSuggestionsFromRuntimeAsync(
            connections, CatalogProfile, CancellationToken.None, includeDisplayNames: false)).Length;
        RequireRequests(catalog: 1, table: 0, choices: 0, expectedResponseBytes: Catalog.Length);
        return count;
    }

    private async Task SelectNewEnvironmentAsync()
    {
        int number = Interlocked.Increment(ref environmentNumber);
        string name = $"fetch-bench-{number}";
        await client.NotifyWithParameterObjectAsync("xrmtools/fetchxml/setEnvironment",
            new { name, organizationUrl = $"https://{name}.crm.dynamics.com/" });
    }

    private async Task ChangeAsync(string text)
    {
        int nextVersion = Interlocked.Increment(ref version);
        await client.NotifyWithParameterObjectAsync("textDocument/didChange",
            new { textDocument = new { uri = DocumentUri, version = nextVersion }, contentChanges = new[] { new { text } } });
    }

    private async Task<int> CompleteAsync(string text, int character)
    {
        var response = await client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/completion",
            new { textDocument = new { uri = DocumentUri }, position = new { line = 0, character } });
        return response.GetArrayLength();
    }

    private async Task<int> RelationshipChoicesAsync(string parent, string linked)
    {
        var response = await client.InvokeWithParameterObjectAsync<JsonElement>(
            "xrmtools/fetchxml/relationships", new { parent, linked });
        return response.GetArrayLength();
    }

    private void RequireRequests(int catalog, int table, int choices, long expectedResponseBytes)
    {
        if (handler.CatalogRequests != catalog || handler.TableRequests != table || handler.ChoiceRequests != choices ||
            handler.ResponseBytes != expectedResponseBytes)
            throw new InvalidOperationException(
                $"Unexpected metadata request counts: catalog={handler.CatalogRequests}, table={handler.TableRequests}, " +
                $"choices={handler.ChoiceRequests}, bytes={handler.ResponseBytes}; " +
                $"expected {catalog}/{table}/{choices}/{expectedResponseBytes} bytes.");
    }

    private long TablePayloadBytes(string table) => (ProjectionMode == "FetchXml" ? table switch
    {
        "account" => FetchXmlAccount,
        "contact" => FetchXmlContact,
        _ => FetchXmlTag
    } : table switch
    {
        "account" => ExplorerAccount,
        "contact" => ExplorerContact,
        _ => ExplorerTag
    }).Length;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, EnvironmentProfile> profiles = new();
    private EnvironmentProfile Profile(ODataEnvironment environment) =>
        profiles.GetOrAdd(environment.Name, static (name, url) => new(name, url), environment.OrganizationUrl);

    private static int CursorAfter(string text, string marker)
    {
        int index = text.IndexOf(marker, StringComparison.Ordinal);
        return index < 0 ? throw new InvalidOperationException($"Missing benchmark marker '{marker}'.") : index + marker.Length;
    }

    private static byte[] CreateCatalog()
    {
        var tables = new[]
        {
            new { LogicalName = "account", TableType = "Standard", IsActivity = false, EntitySetName = "accounts", DataProviderId = (Guid?)null },
            new { LogicalName = "contact", TableType = "Standard", IsActivity = false, EntitySetName = "contacts", DataProviderId = (Guid?)null },
            new { LogicalName = "tag", TableType = "Standard", IsActivity = false, EntitySetName = "tags", DataProviderId = (Guid?)null }
        };
        return JsonSerializer.SerializeToUtf8Bytes(new { value = tables });
    }

    private static byte[] CreateTableMetadata(string table, bool fetchXml)
    {
        var attributes = Enumerable.Range(0, 96).Select(index =>
        {
            string name = table switch
            {
                "account" => index switch
                {
                    0 => "accountid",
                    1 => "name",
                    2 => "createdon",
                    3 => "statuscode",
                    4 => "statecode",
                    5 => "segment",
                    _ => $"accountcolumn{index:D3}"
                },
                "contact" => index switch
                {
                    0 => "contactid",
                    1 => "fullname",
                    2 => "parentcustomerid",
                    _ => $"contactcolumn{index:D3}"
                },
                _ => index switch
                {
                    0 => "tagid",
                    1 => "name",
                    _ => $"tagcolumn{index:D3}"
                }
            };
            string type = name switch
            {
                "accountid" or "contactid" or "tagid" => "Uniqueidentifier",
                "createdon" => "DateTime",
                "statuscode" => "Status",
                "statecode" => "State",
                "segment" => "MultiSelectPicklist",
                "primarycontactid" or "parentcustomerid" => "Lookup",
                "fullname" or "name" => "String",
                _ => "String"
            };
            return fetchXml
                ? (object)new
                {
                    LogicalName = name,
                    AttributeType = type,
                    AttributeTypeName = new { Value = type + "Type" },
                    AttributeOf = (string?)null,
                    DisplayName = new { UserLocalizedLabel = new { Label = name } },
                    Description = new { UserLocalizedLabel = new { Label = $"Synthetic {name}." } }
                }
                : new
                {
                    LogicalName = name,
                    SchemaName = name,
                    AttributeType = type,
                    AttributeTypeName = new { Value = type + "Type" },
                    AttributeOf = (string?)null,
                    DisplayName = new { UserLocalizedLabel = new { Label = name } },
                    Description = new { UserLocalizedLabel = new { Label = $"Synthetic {name}." } },
                    IsPrimaryId = name is "accountid" or "contactid" or "tagid",
                    IsPrimaryName = name is "name" or "fullname",
                    IsCustomAttribute = true,
                    ModifiedOn = DateTime.UnixEpoch,
                    IsValidForRead = true
                };
        }).ToArray();

        object[] manyToOne = table switch
        {
            "contact" =>
            [
                new
                {
                    SchemaName = "contact_parent_account",
                    ReferencedEntity = "account",
                    ReferencedAttribute = "accountid",
                    ReferencingEntity = "contact",
                    ReferencingAttribute = "parentcustomerid",
                    ReferencedEntityNavigationPropertyName = "parentcustomerid_account",
                    ReferencingEntityNavigationPropertyName = "contact_parentcustomerid"
                }
            ],
            "account" =>
            [
                new
                {
                    SchemaName = "account_primary_contact",
                    ReferencedEntity = "contact",
                    ReferencedAttribute = "contactid",
                    ReferencingEntity = "account",
                    ReferencingAttribute = "primarycontactid",
                    ReferencedEntityNavigationPropertyName = "primarycontactid_contact",
                    ReferencingEntityNavigationPropertyName = "account_primarycontactid"
                }
            ],
            _ => []
        };
        object[] oneToMany = table == "account"
            ? [
                new
                {
                    SchemaName = "account_parent_contact",
                    ReferencedEntity = "account",
                    ReferencedAttribute = "accountid",
                    ReferencingEntity = "contact",
                    ReferencingAttribute = "parentcustomerid",
                    ReferencedEntityNavigationPropertyName = "account_contacts",
                    ReferencingEntityNavigationPropertyName = "contact_parentcustomerid_account"
                }
            ]
            : [];
        object[] manyToMany = table == "account"
            ? [
                new
                {
                    SchemaName = "account_tag",
                    Entity1LogicalName = "account",
                    Entity2LogicalName = "tag",
                    IntersectEntityName = "account_tag",
                    Entity1IntersectAttribute = "accountid",
                    Entity2IntersectAttribute = "tagid",
                    Entity1NavigationPropertyName = "account_tags",
                    Entity2NavigationPropertyName = "tag_accounts"
                }
            ]
            : [];
        var keys = Enumerable.Range(0, 6).Select(index => new
        {
            LogicalName = $"alternatekey{index:D2}",
            SchemaName = $"AlternateKey{index:D2}",
            DisplayName = new { UserLocalizedLabel = new { Label = $"Alternate Key {index:D2}" } },
            EntityLogicalName = table,
            KeyAttributes = new[] { $"accountcolumn{index:D3}" }
        }).ToArray();
        var metadata = new
        {
            DisplayName = new { UserLocalizedLabel = new { Label = char.ToUpperInvariant(table[0]) + table[1..] } },
            TableType = "Standard",
            Description = new { UserLocalizedLabel = new { Label = $"Synthetic {table} table." } },
            PrimaryIdAttribute = table + "id",
            EntitySetName = table + "s",
            Attributes = attributes,
            ManyToOneRelationships = manyToOne,
            OneToManyRelationships = oneToMany,
            ManyToManyRelationships = manyToMany,
            Keys = keys
        };
        return JsonSerializer.SerializeToUtf8Bytes(metadata);
    }

    private static byte[] CreateChoiceOptions()
    {
        var options = Enumerable.Range(0, 80).Select(index => new
        {
            Value = index,
            Label = new { UserLocalizedLabel = new { Label = index switch { 0 => "Active", 1 => "Inactive", _ => $"Status {index:D2}" } } }
        }).ToArray();
        return JsonSerializer.SerializeToUtf8Bytes(new { OptionSet = new { Options = options }, GlobalOptionSet = (object?)null });
    }

    [GlobalCleanup]
    public async Task CleanUpAsync()
    {
        await client.InvokeWithCancellationAsync("shutdown", [], lifetime.Token);
        await client.NotifyAsync("exit");
        await languageServer;
        client.Dispose();
        formatter.Dispose();
        serverStream.Dispose();
        clientStream.Dispose();
        lifetime.Dispose();
        http.Dispose();
        revisions?.Dispose();
        revisionDirectory?.Delete(recursive: true);
    }

    private sealed class MetadataHandler : HttpMessageHandler
    {
        private int catalogRequests;
        private int tableRequests;
        private int choiceRequests;
        private long responseBytes;

        public int CatalogRequests => Volatile.Read(ref catalogRequests);
        public int TableRequests => Volatile.Read(ref tableRequests);
        public int ChoiceRequests => Volatile.Read(ref choiceRequests);
        public long ResponseBytes => Interlocked.Read(ref responseBytes);

        public void Reset()
        {
            Interlocked.Exchange(ref catalogRequests, 0);
            Interlocked.Exchange(ref tableRequests, 0);
            Interlocked.Exchange(ref choiceRequests, 0);
            Interlocked.Exchange(ref responseBytes, 0);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string path = Uri.UnescapeDataString(request.RequestUri!.OriginalString);
            byte[] content;
            if (path.Contains("StatusAttributeMetadata", StringComparison.Ordinal) ||
                path.Contains("StateAttributeMetadata", StringComparison.Ordinal) ||
                path.Contains("MultiSelectPicklistAttributeMetadata", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref choiceRequests);
                content = ChoiceOptions;
            }
            else if (path.Contains("DateTimeAttributeMetadata", StringComparison.Ordinal))
                content = DateMetadata;
            else if (path.Contains("EntityDefinitions?$select=", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref catalogRequests);
                content = Catalog;
            }
            else if (path.Contains("EntityDefinitions(LogicalName=", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref tableRequests);
                bool fetchXmlProjection = !path.Contains("Keys($select=", StringComparison.Ordinal);
                content = path.Contains("LogicalName='contact'", StringComparison.Ordinal)
                    ? fetchXmlProjection ? FetchXmlContact : ExplorerContact
                    : path.Contains("LogicalName='tag'", StringComparison.Ordinal)
                        ? fetchXmlProjection ? FetchXmlTag : ExplorerTag
                        : fetchXmlProjection ? FetchXmlAccount : ExplorerAccount;
            }
            else
                throw new InvalidOperationException($"Unexpected metadata request '{path}'.");

            Interlocked.Add(ref responseBytes, content.Length);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) });
        }
    }

    private sealed class TailLatency : ManualConfig
    {
        public TailLatency() => AddColumn(StatisticColumn.P95);
    }
}
