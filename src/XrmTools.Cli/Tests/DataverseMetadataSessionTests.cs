namespace XrmTools.Cli.Tests;

using System.Collections.Concurrent;
using System.Net;
using XrmTools.Connections;
using XrmTools.Environments;
using XrmTools.Runtime.Metadata;

public sealed class DataverseMetadataSessionTests
{
    private static readonly EnvironmentProfile Profile = new("Metadata", new Uri("https://metadata.crm.dynamics.com/"));
    private const string FullTable = """
        {"EntitySetName":"accounts","PrimaryIdAttribute":"accountid","Attributes":[
         {"LogicalName":"accountid","AttributeType":"Uniqueidentifier","AttributeTypeName":{"Value":"UniqueidentifierType"},"IsValidForRead":true},
         {"LogicalName":"name","AttributeType":"String","AttributeTypeName":{"Value":"StringType"},"IsValidForRead":true}]}
        """;
    private const string NarrowTable = """
        {"EntitySetName":"accounts","PrimaryIdAttribute":"accountid","Attributes":[
         {"LogicalName":"name","AttributeType":"String","AttributeTypeName":{"Value":"StringType"},"IsValidForRead":true}]}
        """;

    [Fact]
    public async Task SqlEditorProjectionKeepsEditorMetadataWithoutExplorerOnlyExpansions()
    {
        string? requestPath = null;
        var sender = new RequestSender((_, request, _) =>
        {
            requestPath = Uri.UnescapeDataString(request.RequestUri!.OriginalString);
            return Task.FromResult(JsonResponse("""
                {"DisplayName":{"UserLocalizedLabel":{"Label":"Account"}},
                 "TableType":"Standard","Description":{"UserLocalizedLabel":{"Label":"Accounts"}},
                 "PrimaryIdAttribute":"accountid","EntitySetName":"accounts",
                 "Attributes":[{"LogicalName":"name","AttributeType":"String",
                   "AttributeTypeName":{"Value":"StringType"},"DisplayName":{"UserLocalizedLabel":{"Label":"Name"}},
                   "Description":{"UserLocalizedLabel":{"Label":"The account name."}}}],
                 "ManyToOneRelationships":[{"SchemaName":"account_parent","ReferencedEntity":"account",
                   "ReferencedAttribute":"accountid","ReferencingEntity":"account","ReferencingAttribute":"parentid"}],
                 "OneToManyRelationships":[],
                 "ManyToManyRelationships":[{"SchemaName":"ignored"}],"Keys":[{"LogicalName":"ignored"}]}
                """));
        });
        var session = new DataverseMetadataSession(Profile, sender, CancellationToken.None);

        var metadata = await session.GetTableAsync("account", DataverseTableProjection.SqlEditor());

        Assert.Equal("Account", metadata.DisplayName);
        Assert.Equal("accountid", metadata.PrimaryIdAttribute);
        Assert.Equal("Name", Assert.Single(metadata.Columns).DisplayName);
        Assert.Equal("StringType", metadata.Columns[0].ColumnType);
        Assert.Equal("The account name.", metadata.Columns[0].Description);
        Assert.Equal(ExplorerRelationKind.ManyToOne, Assert.Single(metadata.Relations).Kind);
        Assert.Empty(metadata.Keys);
        var path = Assert.IsType<string>(requestPath);
        Assert.DoesNotContain("ManyToManyRelationships", path);
        Assert.DoesNotContain("Keys(", path);
        Assert.Contains("Attributes($select=LogicalName,AttributeType,AttributeTypeName,AttributeOf,DisplayName,Description,IsValidForRead)",
            path);
        Assert.Contains("ManyToOneRelationships($select=SchemaName,ReferencedEntity,ReferencedAttribute,ReferencingEntity,ReferencingAttribute)",
            path);
    }

    [Fact]
    public async Task FetchXmlProjectionLoadsEditorMetadataAndRelationshipsWithoutExplorerOnlyFields()
    {
        var paths = new ConcurrentQueue<string>();
        var sender = new RequestSender((_, request, _) =>
        {
            paths.Enqueue(Uri.UnescapeDataString(request.RequestUri!.OriginalString));
            return Task.FromResult(JsonResponse("""
                {"DisplayName":{"UserLocalizedLabel":{"Label":"Account"}},
                 "TableType":"Standard","Description":{"UserLocalizedLabel":{"Label":"Account details"}},
                 "PrimaryIdAttribute":"accountid","EntitySetName":"accounts",
                 "Attributes":[{"LogicalName":"statuscode","AttributeType":"Status",
                   "AttributeTypeName":{"Value":"StatusType"},"DisplayName":{"UserLocalizedLabel":{"Label":"Status"}},
                   "Description":{"UserLocalizedLabel":{"Label":"Account state"}}}],
                 "ManyToOneRelationships":[{"SchemaName":"account_primary_contact","ReferencedEntity":"contact",
                   "ReferencedAttribute":"contactid","ReferencingEntity":"account","ReferencingAttribute":"primarycontactid"}],
                 "OneToManyRelationships":[],
                 "ManyToManyRelationships":[{"SchemaName":"account_tag","Entity1LogicalName":"account",
                   "Entity2LogicalName":"tag","IntersectEntityName":"account_tag",
                   "Entity1IntersectAttribute":"accountid","Entity2IntersectAttribute":"tagid"}],
                 "Keys":[{"LogicalName":"ignored","SchemaName":"IgnoredKey"}]}
                """));
        });
        var session = new DataverseMetadataSession(Profile, sender, CancellationToken.None);

        var fetchXml = await session.GetTableAsync("account", DataverseTableProjection.FetchXml());
        var explorer = await session.GetTableAsync("account", DataverseTableProjection.Explorer(includeAttributeTypeName: true));

        Assert.Equal("accountid", fetchXml.PrimaryIdAttribute);
        Assert.Equal("Account details", fetchXml.Description);
        var column = Assert.Single(fetchXml.Columns);
        Assert.Equal("StatusType", column.ColumnType);
        Assert.Equal("Status", column.DisplayName);
        Assert.Equal("Account state", column.Description);
        Assert.Contains(fetchXml.Relations, relation => relation.Kind == ExplorerRelationKind.ManyToOne);
        var manyToMany = Assert.Single(fetchXml.Relations, relation => relation.Kind == ExplorerRelationKind.ManyToMany);
        Assert.Equal("account_tag", manyToMany.IntersectEntityName);
        Assert.Equal("accountid", manyToMany.Entity1IntersectAttribute);
        Assert.Equal("tagid", manyToMany.Entity2IntersectAttribute);
        Assert.Empty(fetchXml.Keys);
        Assert.Single(explorer.Keys);
        Assert.Equal(2, sender.RequestCount);

        string fetchPath = paths.First();
        Assert.Contains("$select=DisplayName,TableType,Description,PrimaryIdAttribute", fetchPath);
        Assert.Contains("Attributes($select=LogicalName,AttributeType,AttributeTypeName,DisplayName,Description)", fetchPath);
        Assert.Contains("ManyToOneRelationships($select=SchemaName,ReferencedEntity,ReferencedAttribute,ReferencingEntity,ReferencingAttribute)",
            fetchPath);
        Assert.Contains("ManyToManyRelationships($select=SchemaName,Entity1LogicalName,Entity2LogicalName,IntersectEntityName,Entity1IntersectAttribute,Entity2IntersectAttribute)",
            fetchPath);
        Assert.DoesNotContain("ReferencedEntityNavigationPropertyName", fetchPath);
        Assert.DoesNotContain("Entity1NavigationPropertyName", fetchPath);
        Assert.DoesNotContain("Keys(", fetchPath);
    }

    [Fact]
    public async Task TableCatalogUsesRuntimePagingAndCanSkipLabels()
    {
        var paths = new ConcurrentQueue<string>();
        var sender = new RequestSender((_, request, _) =>
        {
            string path = Uri.UnescapeDataString(request.RequestUri!.OriginalString);
            paths.Enqueue(path);
            string json = paths.Count == 1
                ? """{"value":[{"LogicalName":"account","TableType":"Standard","IsActivity":false,"EntitySetName":"accounts"}],"@odata.nextLink":"https://metadata.crm.dynamics.com/api/data/v9.2/EntityDefinitions?$skiptoken=next"}"""
                : """{"value":[{"LogicalName":"contact","TableType":"Standard","IsActivity":false,"EntitySetName":"contacts"}]}""";
            return Task.FromResult(JsonResponse(json));
        });
        var session = new DataverseMetadataSession(Profile, sender, CancellationToken.None);

        var catalog = await session.GetTableCatalogAsync(includeDisplayNames: false);

        Assert.Equal(["", ""], catalog.Select(table => table.DisplayName));
        Assert.Equal(["account", "contact"], catalog.Select(table => table.LogicalName));
        Assert.Equal(2, sender.RequestCount);
        Assert.DoesNotContain("DisplayName", paths.First());
        Assert.Contains("$skiptoken=next", paths.Last());
    }

    [Fact]
    public async Task ConcurrentEquivalentRequestsShareOneReadWithinAnOperation()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sender = new RequestSender(async (_, _, token) =>
        {
            started.TrySetResult();
            return await response.Task.WaitAsync(token);
        });
        var session = new DataverseMetadataSession(Profile, sender, CancellationToken.None);

        var first = session.GetTableAsync("account", DataverseTableProjection.Sql(["name"], includeRelationships: false));
        await started.Task;
        var second = session.GetTableAsync("ACCOUNT", DataverseTableProjection.Sql(["NAME"], includeRelationships: false));
        response.SetResult(JsonResponse(NarrowTable));

        var results = await Task.WhenAll(first, second);
        Assert.Equal(1, sender.RequestCount);
        Assert.Same(results[0], results[1]);
        Assert.Single(results[0].Columns);
    }

    [Fact]
    public async Task DifferentProjectionsAndIndependentOperationsDoNotReusePartialMetadata()
    {
        var requests = new ConcurrentQueue<string>();
        var sender = new RequestSender((_, request, _) =>
        {
            string path = Uri.UnescapeDataString(request.RequestUri!.OriginalString);
            requests.Enqueue(path);
            return Task.FromResult(JsonResponse(path.Contains("$filter=LogicalName eq 'name'", StringComparison.OrdinalIgnoreCase)
                ? NarrowTable : FullTable));
        });
        var projection = DataverseTableProjection.Sql(["name"], includeRelationships: false);
        var firstOperation = new DataverseMetadataSession(Profile, sender, CancellationToken.None);

        var narrow = await firstOperation.GetTableAsync("account", projection);
        var complete = await firstOperation.GetTableAsync("account",
            DataverseTableProjection.Sql(attributeNames: null, includeRelationships: false));
        var nextOperation = new DataverseMetadataSession(Profile, sender, CancellationToken.None);
        var nextNarrow = await nextOperation.GetTableAsync("account", projection);

        Assert.Single(narrow.Columns);
        Assert.Equal(2, complete.Columns.Length);
        Assert.Single(nextNarrow.Columns);
        Assert.Equal(3, sender.RequestCount);
        var paths = requests.ToArray();
        Assert.Contains("$filter=LogicalName eq 'name'", paths[0], StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("$filter=", paths[1], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("$filter=LogicalName eq 'name'", paths[2], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DateAndStringMetadataUseNarrowCaseInsensitiveProjections()
    {
        var requests = new ConcurrentQueue<string>();
        var sender = new RequestSender((_, request, _) =>
        {
            string path = Uri.UnescapeDataString(request.RequestUri!.OriginalString);
            requests.Enqueue(path);
            return Task.FromResult(JsonResponse(path.Contains("DateTimeAttributeMetadata", StringComparison.Ordinal)
                ? """{"value":[{"LogicalName":"createdon","DateTimeBehavior":{"Value":"UserLocal"}}]}"""
                : """{"value":[{"LogicalName":"name","MaxLength":80}]}"""));
        });
        var session = new DataverseMetadataSession(Profile, sender, CancellationToken.None);

        var dates = await session.GetDateTimeBehaviorsAsync("account", ["CreatedOn", "createdon"]);
        var lengths = await session.GetStringMaxLengthsAsync("account", ["NAME"]);

        Assert.Equal("UserLocal", dates["createdon"]);
        Assert.Equal<int?>(80, lengths["name"]);
        Assert.Equal(2, sender.RequestCount);
        Assert.All(requests, path => Assert.Contains("$filter=LogicalName eq", path, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ODataMetadataReadsUseRuntimeAndPreserveTheirTypedProjections()
    {
        const string csdl = """
            <Schema Namespace="Microsoft.Dynamics.CRM" xmlns="http://docs.oasis-open.org/odata/ns/edm">
              <EntityType Name="account"><Key><PropertyRef Name="accountid" /></Key>
                <Property Name="accountid" Type="Edm.Guid" />
                <Property Name="name" Type="Edm.String" />
              </EntityType>
              <Function Name="GetBySize"><Parameter Name="Size" Type="Edm.Int32" /><ReturnType Type="Edm.Guid" /></Function>
              <EntityContainer Name="Default">
                <EntitySet Name="accounts" EntityType="Microsoft.Dynamics.CRM.account" />
                <FunctionImport Name="GetBySize" Function="Microsoft.Dynamics.CRM.GetBySize" />
              </EntityContainer>
            </Schema>
            """;
        var requests = new ConcurrentQueue<(string Path, string? Accept)>();
        var sender = new RequestSender((_, request, _) =>
        {
            string path = Uri.UnescapeDataString(request.RequestUri!.OriginalString);
            requests.Enqueue((path, request.Headers.Accept.FirstOrDefault()?.MediaType));
            string response = path switch
            {
                var value when value.EndsWith("$metadata", StringComparison.Ordinal) => csdl,
                var value when value.Contains("Attributes(LogicalName='statuscode')?$select=AttributeType", StringComparison.Ordinal) =>
                    """{"AttributeType":"Status"}""",
                var value when value.Contains("StatusAttributeMetadata", StringComparison.Ordinal) =>
                    """{"OptionSet":{"Options":[{"Value":1,"Label":{"UserLocalizedLabel":{"Label":"Active"}}}]}}""",
                var value when value.Contains("Attributes(LogicalName='name')", StringComparison.Ordinal) =>
                    """{"DisplayName":{"LocalizedLabels":[{"Label":"Name"}]},"Description":{"UserLocalizedLabel":{"Label":"Account name"}},"SchemaName":"Name","AttributeType":"String","RequiredLevel":{"Value":"ApplicationRequired"},"IsValidForCreate":true,"IsValidForUpdate":false}""",
                _ => """{"value":[{"EntitySetName":"accounts","Keys":[{"EntityKeyIndexStatus":"Active","KeyAttributes":["accountnumber"]}]}]}"""
            };
            return Task.FromResult(path.EndsWith("$metadata", StringComparison.Ordinal)
                ? XmlResponse(response) : JsonResponse(response));
        });
        var session = new DataverseMetadataSession(Profile, sender, CancellationToken.None);

        var schema = await session.GetODataSchemaAsync();
        var alternateKeys = await session.GetAlternateKeysAsync();
        var details = await session.GetColumnDetailsAsync("account", "name");
        var choices = await session.GetChoiceOptionsForColumnAsync("account", "statuscode");

        Assert.Equal(["accounts"], schema.EntitySets);
        Assert.True(schema.GetOperations("GetBySize", serviceRoot: true).Length > 0);
        Assert.Equal(["accountnumber"], Assert.Single(alternateKeys.GetGroups("accounts")));
        Assert.True(alternateKeys.TryGetCompleteGroups("accounts", out _));
        Assert.Equal("Name", details.DisplayName);
        Assert.Equal("Account name", details.Description);
        Assert.Equal("ApplicationRequired", details.RequiredLevel);
        Assert.Equal(["Active"], choices.Select(option => option.Label));
        Assert.Equal(5, sender.RequestCount);

        var observed = requests.ToArray();
        Assert.Contains(observed, request => request.Path == "/api/data/v9.2/$metadata" && request.Accept == "application/xml");
        Assert.Contains(observed, request => request.Path.Contains("Attributes(LogicalName='name')" + DataverseColumnDetails.Select,
            StringComparison.Ordinal));
        Assert.Contains(observed, request => request.Path.EndsWith("Attributes(LogicalName='statuscode')?$select=AttributeType",
            StringComparison.Ordinal));
        Assert.Contains(observed, request => request.Path.Contains("StatusAttributeMetadata?$select=LogicalName&$expand=OptionSet($select=Options),GlobalOptionSet($select=Options)",
            StringComparison.Ordinal));
    }

    [Fact]
    public async Task ODataMetadataReadsRemainIdentityAndEnvironmentScoped()
    {
        var hosts = new ConcurrentQueue<string>();
        var sender = new RequestSender((profile, _, _) =>
        {
            hosts.Enqueue(profile.OrganizationUrl.Host);
            string setName = profile.Name == "Other" ? "otheraccounts" : "accounts";
            return Task.FromResult(XmlResponse($"""
                <Schema Namespace="Microsoft.Dynamics.CRM" xmlns="http://docs.oasis-open.org/odata/ns/edm">
                  <EntityType Name="account" />
                  <EntityContainer Name="Default">
                    <EntitySet Name="{setName}" EntityType="Microsoft.Dynamics.CRM.account" />
                  </EntityContainer>
                </Schema>
                """));
        });
        var session = new DataverseMetadataSession(Profile, sender, CancellationToken.None);
        Assert.Equal(["accounts"], (await session.GetODataSchemaAsync()).EntitySets);

        sender.Principal = "identity-b";
        await Assert.ThrowsAsync<ConnectionException>(() => session.GetAlternateKeysAsync());

        var otherProfile = new EnvironmentProfile("Other", new Uri("https://other.crm.dynamics.com/"));
        var otherSession = new DataverseMetadataSession(otherProfile, sender, CancellationToken.None);
        Assert.Equal(["otheraccounts"], (await otherSession.GetODataSchemaAsync()).EntitySets);
        Assert.Equal(["metadata.crm.dynamics.com", "other.crm.dynamics.com"], hosts.ToArray());
    }

    [Fact]
    public async Task ODataMetadataCancellationAndFailuresCanRecover()
    {
        const string csdl = """
            <Schema Namespace="Microsoft.Dynamics.CRM" xmlns="http://docs.oasis-open.org/odata/ns/edm">
              <EntityContainer Name="Default"><EntitySet Name="accounts" EntityType="Microsoft.Dynamics.CRM.account" /></EntityContainer>
              <EntityType Name="account" />
            </Schema>
            """;
        int attempts = 0;
        var sender = new RequestSender((_, _, _) =>
        {
            if (Interlocked.Increment(ref attempts) == 1) throw new HttpRequestException("temporary");
            return Task.FromResult(XmlResponse(csdl));
        });
        var session = new DataverseMetadataSession(Profile, sender, CancellationToken.None);

        await Assert.ThrowsAsync<HttpRequestException>(() => session.GetODataSchemaAsync());
        Assert.Equal(["accounts"], (await session.GetODataSchemaAsync()).EntitySets);
        Assert.Equal(2, sender.RequestCount);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sender.Respond = async (_, _, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return XmlResponse(csdl);
        };
        using var cancellation = new CancellationTokenSource();
        var canceledSession = new DataverseMetadataSession(Profile, sender, cancellation.Token);
        var pending = canceledSession.GetODataSchemaAsync();
        await started.Task;
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public async Task FailedAndCanceledReadsDoNotPoisonOtherOperations()
    {
        int attempts = 0;
        var sender = new RequestSender((_, _, _) =>
        {
            if (Interlocked.Increment(ref attempts) == 1) throw new HttpRequestException("temporary");
            return Task.FromResult(JsonResponse(NarrowTable));
        });
        var session = new DataverseMetadataSession(Profile, sender, CancellationToken.None);
        var projection = DataverseTableProjection.Sql(["name"], includeRelationships: false);

        await Assert.ThrowsAsync<HttpRequestException>(() => session.GetTableAsync("account", projection));
        Assert.Single((await session.GetTableAsync("account", projection)).Columns);
        Assert.Equal(2, sender.RequestCount);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sender.Respond = async (_, _, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return JsonResponse(NarrowTable);
        };
        using var cancellation = new CancellationTokenSource();
        var canceledSession = new DataverseMetadataSession(Profile, sender, cancellation.Token);
        var canceledRead = canceledSession.GetTableAsync("account", projection);
        await started.Task;
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledRead);

        sender.Respond = (_, _, _) => Task.FromResult(JsonResponse(NarrowTable));
        var recovered = new DataverseMetadataSession(Profile, sender, CancellationToken.None);
        Assert.Single((await recovered.GetTableAsync("account", projection)).Columns);
        Assert.Equal(4, sender.RequestCount);
    }

    [Fact]
    public async Task PreCanceledOperationReturnsCanceledTaskWithoutSendingRequest()
    {
        var sender = new RequestSender((_, _, _) => throw new InvalidOperationException("No request expected."));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var session = new DataverseMetadataSession(Profile, sender, cancellation.Token);

        var read = session.GetTableAsync("account",
            DataverseTableProjection.Sql(["name"], includeRelationships: false));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        Assert.Equal(0, sender.RequestCount);
    }

    [Fact]
    public async Task SessionIsBoundToItsFirstIdentityAndSelectedEnvironment()
    {
        var hosts = new ConcurrentQueue<string>();
        var sender = new RequestSender((profile, _, _) =>
        {
            hosts.Enqueue(profile.OrganizationUrl.Host);
            return Task.FromResult(JsonResponse(profile.Name == "Other"
                ? """{"EntitySetName":"otheraccounts","PrimaryIdAttribute":"accountid","Attributes":[{"LogicalName":"name","AttributeType":"String"}]}"""
                : NarrowTable));
        });
        var projection = DataverseTableProjection.Sql(["name"], includeRelationships: false);
        var session = new DataverseMetadataSession(Profile, sender, CancellationToken.None);
        Assert.Equal("accounts", (await session.GetTableAsync("account", projection)).EntitySetName);

        sender.Principal = "identity-b";
        await Assert.ThrowsAsync<ConnectionException>(() => session.GetTableAsync("account",
            DataverseTableProjection.Sql(["accountid"], includeRelationships: false)));

        var otherProfile = new EnvironmentProfile("Other", new Uri("https://other.crm.dynamics.com/"));
        var otherSession = new DataverseMetadataSession(otherProfile, sender, CancellationToken.None);
        Assert.Equal("otheraccounts", (await otherSession.GetTableAsync("account", projection)).EntitySetName);
        Assert.Equal(new[] { "metadata.crm.dynamics.com", "other.crm.dynamics.com" }, hosts.ToArray());
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
    };

    private static HttpResponseMessage XmlResponse(string xml) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(xml, System.Text.Encoding.UTF8, "application/xml")
    };

    private sealed class RequestSender(
        Func<EnvironmentProfile, HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : IDataverseRequestSender
    {
        private int requestCount;
        public Func<EnvironmentProfile, HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Respond { get; set; } = respond;
        public string? Principal { get; set; } = "identity-a";
        public int RequestCount => Volatile.Read(ref requestCount);

        public Task<string> GetAccessTokenAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
            Task.FromResult("token");

        public Task<AccessTokenLease> GetTokenLeaseAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
            Task.FromResult(new AccessTokenLease("token", DateTimeOffset.UtcNow.AddHours(1)) { Principal = Principal });

        public Task<HttpResponseMessage> SendAsync(EnvironmentProfile profile, HttpRequestMessage request,
            CancellationToken cancellationToken, string? expectedPrincipal = null, Func<Task>? readyToSend = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (expectedPrincipal is not null && !string.Equals(expectedPrincipal, Principal, StringComparison.Ordinal))
                throw new ConnectionException("The authenticated identity changed.");
            Interlocked.Increment(ref requestCount);
            return Respond(profile, request, cancellationToken);
        }
    }
}
