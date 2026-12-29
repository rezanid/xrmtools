namespace XrmTools.Cli.Benchmarks;

using System.Net;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using Nerdbank.Streams;
using StreamJsonRpc;
using XrmTools.Cli.Sql;
using XrmTools.Cli.TestSupport;
using XrmTools.Connections;
using XrmTools.Environments;

[MemoryDiagnoser]
[Config(typeof(TailLatency))]
public class SqlLanguageMetadataBenchmarks
{
    private const string DocumentUri = "file:///sql-metadata-benchmark.xsql";
    private const string TableCompletionText = "SELECT name FROM ";
    private const string ValidQuery = "SELECT name FROM account WHERE name = 'value'";
    private static readonly byte[] Catalog = CreateCatalog();
    private static readonly byte[] DataverseTableMetadata = CreateTableMetadata(sqlEditor: false);
    private static readonly byte[] SqlTableMetadata = CreateTableMetadata(sqlEditor: true);
    private static readonly byte[] DateMetadata =
        """{"value":[{"LogicalName":"createdon","DateTimeBehavior":{"Value":"UserLocal"}}]}"""u8.ToArray();
    private static readonly byte[] StringMetadata =
        """{"value":[{"LogicalName":"name","MaxLength":100}]}"""u8.ToArray();

    private HttpClient http = null!;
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

    [Params(false, true)]
    public bool CompactCompletion { get; set; }

    [Params(true, false)]
    public bool RevisionChecks { get; set; }

    [GlobalSetup]
    public async Task SetUpAsync()
    {
        handler = new MetadataHandler();
        if (RevisionChecks)
        {
            revisionDirectory = Directory.CreateTempSubdirectory("xrmtools-sql-revisions-");
            revisions = new AuthenticationRevisionStore(revisionDirectory.FullName);
        }
        http = new HttpClient(handler);
        var connections = new BackendConnections(http, _ => new BackendAuthentication());
        lifetime = new CancellationTokenSource();
        (clientStream, serverStream) = FullDuplexStream.CreatePair();
        languageServer = SqlLanguageServer.RunAsync(serverStream, serverStream,
            (environment, token) => ExplorerTableMetadataReader.ListTableSuggestionsFromRuntimeAsync(
                connections, Profile(environment), token),
            (environment, table, token) => ExplorerTableMetadataReader.ReadAsync(
                connections, Profile(environment), table, token, includeAttributeTypeName: true, sqlEditor: true),
            lifetime.Token,
            (environment, column, type, token) => DataverseChoiceOptions.LoadAsync(
                connections, Profile(environment), column, type, token),
            (environment, table, token) => ExplorerTableMetadataReader.ReadDateBehaviorsAsync(
                connections, Profile(environment), table, token),
            (environment, table, token) => ExplorerTableMetadataReader.ReadStringLengthsAsync(
                connections, Profile(environment), table, token),
            RevisionChecks ? environment => Task.FromResult<AuthenticationRevision?>(revisions!.ForProfile(Profile(environment))) : null);
        formatter = new SystemTextJsonFormatter();
        client = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, formatter));
        client.StartListening();
        await client.InvokeWithParameterObjectAsync<JsonElement>("initialize", new
        {
            capabilities = new
            {
                textDocument = new
                {
                    completion = new
                    {
                        completionList = new { itemDefaults = CompactCompletion ? new[] { "editRange" } : [] }
                    }
                }
            }
        });
        await client.NotifyWithParameterObjectAsync("textDocument/didOpen",
            new { textDocument = new { uri = DocumentUri, version, text = TableCompletionText } });
        await SelectNewEnvironmentAsync();
        if (await CompleteTablesAsync() != 301)
            throw new InvalidOperationException("The synthetic table catalog did not load.");
        await ChangeAsync(ValidQuery);
        _ = await CompleteColumnsAsync();
        Console.WriteLine($"SQL LSP synthetic metadata bytes: catalog={Catalog.Length}, " +
            $"Explorer={DataverseTableMetadata.Length}, SQL projection={SqlTableMetadata.Length}");
        handler.Reset();
    }

    [IterationSetup(Target = nameof(ColdTableCompletionAsync))]
    public async Task PrepareColdCompletionAsync()
    {
        await ChangeAsync(TableCompletionText);
        await SelectNewEnvironmentAsync();
        handler.Reset();
    }

    [IterationSetup(Target = nameof(WarmTableCompletionAsync))]
    public async Task PrepareWarmCompletionAsync()
    {
        await ChangeAsync(TableCompletionText);
        await SelectNewEnvironmentAsync();
        _ = await CompleteTablesAsync();
        handler.Reset();
    }

    [IterationSetup(Target = nameof(RepeatedEditingAsync))]
    public async Task PrepareRepeatedEditingAsync()
    {
        await ChangeAsync(TableCompletionText);
        await SelectNewEnvironmentAsync();
        await ChangeAsync(ValidQuery);
        _ = await CompleteColumnsAsync();
        handler.Reset();
    }

    [Benchmark]
    public async Task<int> ColdTableCompletionAsync()
    {
        int count = await CompleteTablesAsync();
        if (handler.RequestCount != 1 || handler.ResponseBytes != Catalog.Length)
            throw new InvalidOperationException("A cold table completion must issue one catalog request.");
        return count;
    }

    [Benchmark]
    public async Task<int> WarmTableCompletionAsync()
    {
        int count = await CompleteTablesAsync();
        if (handler.RequestCount != 0)
            throw new InvalidOperationException("A warm table completion unexpectedly reloaded metadata.");
        return count;
    }

    [Benchmark]
    public async Task<int> RepeatedEditingAsync()
    {
        int count = 0;
        for (int edit = 0; edit < 5; edit++)
        {
            string text = ValidQuery.Replace("'value'", $"'value{edit}'", StringComparison.Ordinal);
            await ChangeAsync(text);
            count += await CompleteColumnsAsync();
        }
        if (handler.RequestCount != 0)
            throw new InvalidOperationException(
                $"Repeated editing reloaded already-cached metadata ({handler.RequestCount} request(s), {handler.ResponseBytes} bytes).");
        return count;
    }

    private async Task SelectNewEnvironmentAsync()
    {
        int number = Interlocked.Increment(ref environmentNumber);
        string name = $"bench-{number}";
        await client.NotifyWithParameterObjectAsync("xrmtools/sql/setEnvironment",
            new { name, organizationUrl = $"https://{name}.crm.dynamics.com/" });
    }

    private async Task ChangeAsync(string text)
    {
        int nextVersion = Interlocked.Increment(ref version);
        await client.NotifyWithParameterObjectAsync("textDocument/didChange",
            new { textDocument = new { uri = DocumentUri, version = nextVersion }, contentChanges = new[] { new { text } } });
    }

    private async Task<int> CompleteTablesAsync()
    {
        var response = await client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/completion",
            new { textDocument = new { uri = DocumentUri }, position = new { line = 0, character = TableCompletionText.Length } });
        return CompactCompletion ? response.GetProperty("items").GetArrayLength() : response.GetArrayLength();
    }

    private async Task<int> CompleteColumnsAsync()
    {
        const string prefix = "SELECT na";
        var response = await client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/completion",
            new { textDocument = new { uri = DocumentUri }, position = new { line = 0, character = prefix.Length } });
        var items = CompactCompletion ? response.GetProperty("items") : response;
        return items.GetArrayLength();
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, EnvironmentProfile> profiles = new();
    private EnvironmentProfile Profile(ODataEnvironment environment) =>
        profiles.GetOrAdd(environment.Name, static (name, url) => new(name, url), environment.OrganizationUrl);

    private static byte[] CreateCatalog()
    {
        var tables = Enumerable.Range(0, 301).Select(index =>
        {
            string name = index == 0 ? "account" : $"custom_table{index:D3}";
            string display = index == 0 ? "Account" : $"Custom Table {index:D3}";
            return new
            {
                LogicalName = name,
                DisplayName = new { UserLocalizedLabel = new { Label = display } },
                TableType = "Standard",
                IsActivity = false,
                EntitySetName = index == 0 ? "accounts" : $"{name}s",
                DataProviderId = (Guid?)null
            };
        }).ToArray();
        return JsonSerializer.SerializeToUtf8Bytes(new { value = tables });
    }

    private static byte[] CreateTableMetadata(bool sqlEditor)
    {
        var attributes = Enumerable.Range(0, 128).Select(index =>
        {
            string name = index switch
            {
                0 => "accountid",
                1 => "name",
                2 => "createdon",
                _ => $"column{index:D3}"
            };
            string type = index switch
            {
                0 => "Uniqueidentifier",
                2 => "DateTime",
                _ => "String"
            };
            return sqlEditor
                ? (object)new
                {
                    LogicalName = name,
                    AttributeType = type,
                    AttributeTypeName = new { Value = type + "Type" },
                    AttributeOf = (string?)null,
                    DisplayName = new { UserLocalizedLabel = new { Label = name == "name" ? "Account Name" : name } },
                    Description = new { UserLocalizedLabel = new { Label = $"Synthetic {name} description." } },
                    IsValidForRead = true
                }
                : new
                {
                    LogicalName = name,
                    SchemaName = name,
                    AttributeType = type,
                    AttributeTypeName = new { Value = type + "Type" },
                    AttributeOf = (string?)null,
                    DisplayName = new { UserLocalizedLabel = new { Label = name == "name" ? "Account Name" : name } },
                    Description = new { UserLocalizedLabel = new { Label = $"Synthetic {name} description." } },
                    IsPrimaryId = index == 0,
                    IsPrimaryName = index == 1,
                    IsCustomAttribute = index > 2,
                    ModifiedOn = DateTime.UnixEpoch,
                    IsValidForRead = true
                };
        }).ToArray();
        var manyToOne = Enumerable.Range(0, 12).Select(index => new
        {
            SchemaName = $"account_relation_{index:D2}",
            ReferencedEntity = "account",
            ReferencedAttribute = "accountid",
            ReferencingEntity = $"custom_table{index:D3}",
            ReferencingAttribute = $"accountid{index:D2}",
            ReferencedEntityNavigationPropertyName = $"account_{index:D2}",
            ReferencingEntityNavigationPropertyName = $"custom_table_{index:D2}"
        }).ToArray();
        var oneToMany = Enumerable.Range(0, 12).Select(index => new
        {
            SchemaName = $"account_children_{index:D2}",
            ReferencedEntity = "account",
            ReferencedAttribute = "accountid",
            ReferencingEntity = $"custom_table{index:D3}",
            ReferencingAttribute = $"parentaccountid{index:D2}",
            ReferencedEntityNavigationPropertyName = $"account_children_{index:D2}",
            ReferencingEntityNavigationPropertyName = $"account_{index:D2}"
        }).ToArray();
        if (sqlEditor)
            return JsonSerializer.SerializeToUtf8Bytes(new
            {
                DisplayName = new { UserLocalizedLabel = new { Label = "Account" } },
                TableType = "Standard",
                Description = new { UserLocalizedLabel = new { Label = "Synthetic account table." } },
                PrimaryIdAttribute = "accountid",
                Attributes = attributes,
                ManyToOneRelationships = manyToOne,
                OneToManyRelationships = oneToMany
            });

        var manyToMany = Enumerable.Range(0, 24).Select(index => new
        {
            SchemaName = $"account_many_{index:D2}",
            Entity1LogicalName = "account",
            Entity2LogicalName = $"custom_table{index:D3}",
            IntersectEntityName = $"account_custom{index:D3}",
            Entity1NavigationPropertyName = $"account_custom_{index:D2}",
            Entity2NavigationPropertyName = $"custom_account_{index:D2}",
            Entity1IntersectAttribute = "accountid",
            Entity2IntersectAttribute = $"customid{index:D2}"
        }).ToArray();
        var keys = Enumerable.Range(0, 8).Select(index => new
        {
            LogicalName = $"alternatekey{index:D2}",
            SchemaName = $"AlternateKey{index:D2}",
            DisplayName = new { UserLocalizedLabel = new { Label = $"Alternate Key {index:D2}" } },
            KeyAttributes = new[] { $"column{index:D3}" }
        }).ToArray();
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            DisplayName = new { UserLocalizedLabel = new { Label = "Account" } },
            TableType = "Standard",
            Description = new { UserLocalizedLabel = new { Label = "Synthetic account table." } },
            PrimaryIdAttribute = "accountid",
            EntitySetName = "accounts",
            Attributes = attributes,
            ManyToOneRelationships = manyToOne,
            OneToManyRelationships = oneToMany,
            ManyToManyRelationships = manyToMany,
            Keys = keys
        });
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
        private int requestCount;
        private long responseBytes;

        public int RequestCount => Volatile.Read(ref requestCount);
        public long ResponseBytes => Interlocked.Read(ref responseBytes);

        public void Reset()
        {
            Interlocked.Exchange(ref requestCount, 0);
            Interlocked.Exchange(ref responseBytes, 0);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref requestCount);
            string path = Uri.UnescapeDataString(request.RequestUri!.OriginalString);
            byte[] content = path.Contains("DateTimeAttributeMetadata", StringComparison.Ordinal)
                ? DateMetadata
                : path.Contains("StringAttributeMetadata", StringComparison.Ordinal)
                    ? StringMetadata
                    : path.Contains("EntityDefinitions(LogicalName=", StringComparison.Ordinal)
                        ? path.Contains("ManyToManyRelationships", StringComparison.Ordinal) ? DataverseTableMetadata : SqlTableMetadata
                        : Catalog;
            Interlocked.Add(ref responseBytes, content.Length);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(content)
            });
        }
    }

    private sealed class TailLatency : ManualConfig
    {
        public TailLatency() => AddColumn(StatisticColumn.P95);
    }
}
