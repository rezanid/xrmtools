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
    private const string FieldContractTable = """
        {"LogicalName":"account","SchemaName":"Account","LogicalCollectionName":"accounts","PrimaryNameAttribute":"name",
         "DisplayName":{"UserLocalizedLabel":{"Label":"Account"}},"TableType":"Standard",
         "Description":{"UserLocalizedLabel":{"Label":""}},"PrimaryIdAttribute":"accountid","EntitySetName":"accounts",
         "Attributes":[{"LogicalName":"name","SchemaName":"Name","AttributeType":"String",
           "AttributeTypeName":{"Value":"StringType"},"AttributeOf":"parent","DisplayName":{"UserLocalizedLabel":{"Label":"Column"}},
           "Description":{"UserLocalizedLabel":{"Label":""}},"IsPrimaryId":false,"IsPrimaryName":true,
           "IsCustomAttribute":false,"ModifiedOn":"2026-01-01T00:00:00Z","IsValidForRead":false,
           "IsValidForCreate":true,"IsValidForUpdate":false,"IsLogical":false,
           "RequiredLevel":{"Value":"ApplicationRequired"}}],
         "ManyToOneRelationships":[{"SchemaName":"parent","ReferencedEntity":"account","ReferencedAttribute":"accountid",
           "ReferencingEntity":"contact","ReferencingAttribute":"parentid","ReferencedEntityNavigationPropertyName":"children",
           "ReferencingEntityNavigationPropertyName":"parent"}],
         "OneToManyRelationships":[{"SchemaName":"children","ReferencedEntity":"account","ReferencedAttribute":"accountid",
           "ReferencingEntity":"contact","ReferencingAttribute":"parentid","ReferencedEntityNavigationPropertyName":"children",
           "ReferencingEntityNavigationPropertyName":"parent"}],
         "ManyToManyRelationships":[{"SchemaName":"tags","Entity1LogicalName":"account","Entity2LogicalName":"tag",
           "IntersectEntityName":"account_tag","Entity1NavigationPropertyName":"tags","Entity2NavigationPropertyName":"accounts",
           "Entity1IntersectAttribute":"accountid","Entity2IntersectAttribute":"tagid"}],
         "Keys":[{"LogicalName":"number","SchemaName":"Number","EntityLogicalName":"account","KeyAttributes":["accountnumber"],
           "DisplayName":{"UserLocalizedLabel":{"Label":"Account number"}}}]}
        """;

    [Fact]
    public void PublicBoundaryExposesTypedOperationsWithoutWireOrEditorProjections()
    {
        Assert.True(typeof(IDataverseMetadataSession).IsPublic);
        Assert.True(typeof(DataverseTableMetadata).IsPublic);
        Assert.Equal(
            ["GetChoiceOptionsAsync", "GetChoiceOptionsForColumnAsync", "GetColumnDetailsAsync", "GetCustomApiAsync",
                "GetDateTimeBehaviorsAsync", "GetSdkMessageAsync", "GetStringMaxLengthsAsync", "GetTableAsync", "GetTableCatalogAsync"],
            typeof(IDataverseMetadataSession).GetMethods().Select(method => method.Name).Order().ToArray());
        Assert.Equal(["Descriptive", "Full", "SelectedColumns"],
            typeof(DataverseTableProjection).GetMethods(System.Reflection.BindingFlags.Public |
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly)
                .Select(method => method.Name).Order().ToArray());
        Assert.Equal(typeof(DataverseEnvironmentConnection),
            typeof(DataverseMetadata).GetMethod(nameof(DataverseMetadata.OpenSession))!.GetParameters()[0].ParameterType);
        Assert.Equal(typeof(DataverseChoiceKind),
            typeof(IDataverseMetadataSession).GetMethod(nameof(IDataverseMetadataSession.GetChoiceOptionsAsync))!
                .GetParameters()[2].ParameterType);
    }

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

        var metadata = await session.GetTableAsync("account", Sql.SqlLanguageServer.MetadataProjection);

        Assert.Equal("Account", metadata.DisplayName);
        Assert.Equal("accountid", metadata.PrimaryIdAttribute);
        Assert.Equal("Name", Assert.Single(metadata.Columns).DisplayName);
        Assert.Equal("StringType", metadata.Columns[0].ColumnType);
        Assert.Equal("The account name.", metadata.Columns[0].Description);
        Assert.Equal(DataverseRelationshipKind.ManyToOne, Assert.Single(metadata.Relations).Kind);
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

        var fetchXml = await session.GetTableAsync("account", FetchXml.FetchXmlMetadataBinding.MetadataProjection);
        var explorer = await session.GetTableAsync("account", DataverseTableProjection.Full(includeAttributeTypeName: true));

        Assert.Equal("accountid", fetchXml.PrimaryIdAttribute);
        Assert.Equal("Account details", fetchXml.Description);
        var column = Assert.Single(fetchXml.Columns);
        Assert.Equal("StatusType", column.ColumnType);
        Assert.Equal("Status", column.DisplayName);
        Assert.Equal("Account state", column.Description);
        Assert.Contains(fetchXml.Relations, relation => relation.Kind == DataverseRelationshipKind.ManyToOne);
        var manyToMany = Assert.Single(fetchXml.Relations, relation => relation.Kind == DataverseRelationshipKind.ManyToMany);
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
    public async Task SdkMessageProjectionReadsOnlyRequestedDescendantsAndCachesTheResult()
    {
        string? path = null;
        var sender = new RequestSender((_, request, _) =>
        {
            path = Uri.UnescapeDataString(request.RequestUri!.OriginalString);
            return Task.FromResult(JsonResponse("""
                {"value":[{"sdkmessageid":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","name":"Update","isprivate":false,
                 "message_sdkmessagepair":[{"namespace":"http://schemas.microsoft.com/xrm/2011/Contracts",
                   "endpoint":"2011/Organization.svc","messagepair_sdkmessagerequest":[{"name":"Update",
                     "messagerequest_sdkmessagerequestfield":[{"name":"Target","optional":false,"position":0,
                       "publicname":"Target","clrparser":"Microsoft.Xrm.Sdk.Entity"}],
                     "messagerequest_sdkmessageresponse":[{"customizationlevel":0,
                       "messageresponse_sdkmessageresponsefield":[{"name":"EntityMetadata","publicname":"EntityMetadata",
                         "value":"Microsoft.Xrm.Sdk.EntityMetadata","clrformatter":"EntityMetadataFormatter",
                         "formatter":"responseFormatter","position":0,"parameterbindinginformation":"entity",
                         "customizationlevel":0}]}]}]}]}]}
                """));
        });
        var session = new DataverseMetadataSession(Profile, sender, CancellationToken.None);
        var projection = new DataverseSdkMessageProjection(DataverseSdkMessageFields.Name,
            DataverseSdkMessagePairFields.Namespace | DataverseSdkMessagePairFields.Endpoint,
            DataverseSdkMessageRequestFields.Name,
            DataverseSdkMessageRequestParameterFields.Name | DataverseSdkMessageRequestParameterFields.Optional |
                DataverseSdkMessageRequestParameterFields.Position | DataverseSdkMessageRequestParameterFields.PublicName |
                DataverseSdkMessageRequestParameterFields.ClrParser,
            DataverseSdkMessageResponseFields.All, DataverseSdkMessageResponseParameterFields.All);

        var result = await session.GetSdkMessageAsync("Update", projection);
        var cached = await session.GetSdkMessageAsync("Update", projection);

        Assert.Same(result, cached);
        Assert.Equal("Update", result!.Name);
        var pair = Assert.Single(result.Pairs!);
        Assert.Equal("2011/Organization.svc", pair.Endpoint);
        var requestMetadata = Assert.Single(pair.Requests!);
        var parameter = Assert.Single(requestMetadata.Parameters!);
        Assert.Equal("Target", parameter.Name);
        Assert.Equal("Microsoft.Xrm.Sdk.Entity", parameter.ClrParser);
        Assert.Equal(DataverseMetadataCollectionState.Present, requestMetadata.ParametersState);
        Assert.Equal(DataverseMetadataCollectionState.Present, requestMetadata.ResponsesState);
        var response = Assert.Single(requestMetadata.Responses!);
        Assert.Equal(DataverseMetadataCollectionState.Present, response.ParametersState);
        var responseParameter = Assert.Single(response.Parameters!);
        Assert.Equal("EntityMetadata", responseParameter.Name);
        Assert.Equal("Microsoft.Xrm.Sdk.EntityMetadata", responseParameter.Value);
        Assert.Null(responseParameter.FieldMask);
        Assert.Equal(1, sender.RequestCount);
        Assert.Contains("$select=name", path);
        Assert.Contains("message_sdkmessagepair($select=namespace,endpoint", path);
        Assert.Contains("messagerequest_sdkmessagerequestfield($select=name,optional,position,publicname,clrparser)", path);
        Assert.Contains("messagerequest_sdkmessageresponse", path);
        Assert.DoesNotContain("fieldmask", path);
    }

    [Fact]
    public async Task CustomApiReadsParameterCollectionsWithPagingAndCachesEquivalentIdentity()
    {
        var paths = new ConcurrentQueue<string>();
        var sender = new RequestSender((_, request, _) =>
        {
            string path = Uri.UnescapeDataString(request.RequestUri!.OriginalString);
            paths.Enqueue(path);
            string json = path.StartsWith("/api/data/v9.2/customapis?", StringComparison.Ordinal)
                ? """{"value":[{"customapiid":"bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb","uniquename":"new_DoThing","isfunction":false,"bindingtype":0,"isprivate":false}]}"""
                : """{"value":[]}""";
            return Task.FromResult(JsonResponse(json));
        });
        var session = new DataverseMetadataSession(Profile, sender, CancellationToken.None);
        var id = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

        var result = await session.GetCustomApiAsync(id);
        var cached = await session.GetCustomApiAsync(id);

        Assert.Same(result, cached);
        Assert.Equal("new_DoThing", result!.UniqueName);
        Assert.Empty(result.RequestParameters!);
        Assert.Empty(result.ResponseProperties!);
        Assert.Equal(DataverseMetadataCollectionState.Present, result.RequestParametersState);
        Assert.Equal(DataverseMetadataCollectionState.Present, result.ResponsePropertiesState);
        Assert.Equal(3, sender.RequestCount);
        Assert.Contains(paths, path => path.Contains("customapirequestparameters?$filter=_customapiid_value eq " + id, StringComparison.Ordinal));
        Assert.Contains(paths, path => path.Contains("customapiresponseproperties?$filter=_customapiid_value eq " + id, StringComparison.Ordinal));
    }

    [Fact]
    public async Task SpecializedAttributeMetadataUsesTypeCastsAndPreservesOptionSetLabels()
    {
        var paths = new ConcurrentQueue<string>();
        long requestTargetBytes = 0;
        long responsePayloadBytes = 0;
        var sender = new RequestSender((_, request, _) =>
        {
            string requestTarget = request.RequestUri!.OriginalString;
            Interlocked.Add(ref requestTargetBytes, System.Text.Encoding.UTF8.GetByteCount(requestTarget));
            string path = Uri.UnescapeDataString(requestTarget);
            paths.Enqueue(path);
            string response = path.Contains("StringAttributeMetadata", StringComparison.Ordinal)
                ? """{"value":[{"LogicalName":"name","MaxLength":160,"AutoNumberFormat":"ACC-{SEQNUM:4}"}]}"""
                : path.Contains("LookupAttributeMetadata", StringComparison.Ordinal)
                    ? """
                      {"value":[{"LogicalName":"parentcustomerid","Targets":["contact"]},
                      {"LogicalName":"lookupid","Targets":["account"]},
                      {"LogicalName":"ownerid","Targets":["systemuser","team"]}]}
                      """
                : path.Contains("PicklistAttributeMetadata", StringComparison.Ordinal)
                    ? """
                      {"value":[{"LogicalName":"category","GlobalOptionSet":{"Name":"account_category","IsGlobal":true,"OptionSetType":"Picklist",
                      "DisplayName":{"UserLocalizedLabel":{"Label":"Category"}},"Description":{"UserLocalizedLabel":{"Label":"Account category"}},
                      "Options":[{"Value":1,"Label":{"UserLocalizedLabel":{"Label":"Customer"}},"Description":{"UserLocalizedLabel":{"Label":"A customer"}}}]}}]}
                      """
                    : """
                      {"Attributes":[{"LogicalName":"name","AttributeType":"String","AttributeTypeName":{"Value":"StringType"}},
                      {"LogicalName":"category","AttributeType":"Picklist","AttributeTypeName":{"Value":"PicklistType"}},
                      {"LogicalName":"parentcustomerid","AttributeType":"Customer","AttributeTypeName":{"Value":"CustomerType"}},
                      {"LogicalName":"lookupid","AttributeType":"Lookup","AttributeTypeName":{"Value":"LookupType"}},
                      {"LogicalName":"ownerid","AttributeType":"Owner","AttributeTypeName":{"Value":"OwnerType"}}]}
                      """;
            Interlocked.Add(ref responsePayloadBytes, System.Text.Encoding.UTF8.GetByteCount(response));
            return Task.FromResult(JsonResponse(response));
        });
        var projection = new DataverseTableProjection(DataverseTableFields.None,
            DataverseAttributeFields.LogicalName | DataverseAttributeFields.AttributeType |
            DataverseAttributeFields.AttributeTypeName | DataverseAttributeFields.MaxLength |
            DataverseAttributeFields.AutoNumberFormat | DataverseAttributeFields.Targets |
            DataverseAttributeFields.OptionSet);
        var session = new DataverseMetadataSession(Profile, sender, CancellationToken.None);

        long allocatedBeforeCold = GC.GetAllocatedBytesForCurrentThread();
        var coldWatch = System.Diagnostics.Stopwatch.StartNew();
        var result = await session.GetTableAsync("account", projection);
        coldWatch.Stop();
        long coldAllocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBeforeCold;
        long coldRequestTargetBytes = requestTargetBytes;
        long coldResponsePayloadBytes = responsePayloadBytes;
        long allocatedBeforeWarm = GC.GetAllocatedBytesForCurrentThread();
        var warmWatch = System.Diagnostics.Stopwatch.StartNew();
        var reused = await session.GetTableAsync("account", projection);
        warmWatch.Stop();
        long warmAllocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBeforeWarm;

        Assert.Same(result, reused);
        var name = Assert.Single(result.Columns, column => column.LogicalName == "name");
        Assert.Equal(160, name.MaxLength);
        Assert.Equal("ACC-{SEQNUM:4}", name.AutoNumberFormat);
        var lookup = Assert.Single(result.Columns, column => column.LogicalName == "parentcustomerid");
        Assert.Equal(["contact"], lookup.Targets);
        Assert.Null(lookup.IsEntityReferenceStored);
        Assert.Equal(DataverseMetadataCollectionState.Present, lookup.TargetsState);
        Assert.Equal(["account"], Assert.Single(result.Columns, column => column.LogicalName == "lookupid").Targets);
        Assert.Equal(["systemuser", "team"],
            Assert.Single(result.Columns, column => column.LogicalName == "ownerid").Targets);
        var category = Assert.Single(result.Columns, column => column.LogicalName == "category");
        Assert.Equal("account_category", category.OptionSet!.Name);
        Assert.True(category.OptionSet.IsGlobal);
        Assert.Equal("Category", category.OptionSet.DisplayName!.UserLocalizedText);
        var option = Assert.Single(category.OptionSet.Options!);
        Assert.Equal(1, option.Value);
        Assert.Equal("Customer", option.Label!.UserLocalizedText);
        Assert.Equal("A customer", option.Description!.UserLocalizedText);
        Assert.Equal(4, sender.RequestCount);
        Assert.Contains(paths, path => path.Contains("StringAttributeMetadata?$select=LogicalName,MaxLength,AutoNumberFormat", StringComparison.Ordinal));
        Assert.Contains(paths, path => path.Contains("LookupAttributeMetadata?$select=LogicalName,Targets", StringComparison.Ordinal));
        Assert.DoesNotContain(paths, path => path.Contains("IsEntityReferenceStored", StringComparison.Ordinal));
        Assert.Contains(paths, path => path.Contains("PicklistAttributeMetadata?$select=LogicalName&$expand=OptionSet", StringComparison.Ordinal));
        Assert.Equal(DataverseMetadataCollectionState.Present, category.OptionSetState);
        Assert.Equal(DataverseMetadataCollectionState.Present, category.OptionSet!.OptionsState);
        var coldMilliseconds = new List<double> { coldWatch.Elapsed.TotalMilliseconds };
        var warmMilliseconds = new List<double> { warmWatch.Elapsed.TotalMilliseconds };
        var coldAllocations = new List<long> { coldAllocated };
        var warmAllocations = new List<long> { warmAllocated };
        for (int sample = 1; sample < 30; sample++)
        {
            long beforeColdRequests = requestTargetBytes;
            long beforeColdResponses = responsePayloadBytes;
            var sampleSession = new DataverseMetadataSession(Profile, sender, CancellationToken.None);
            long beforeColdAllocation = GC.GetAllocatedBytesForCurrentThread();
            var sampleColdWatch = System.Diagnostics.Stopwatch.StartNew();
            var sampleResult = await sampleSession.GetTableAsync("account", projection);
            sampleColdWatch.Stop();
            coldMilliseconds.Add(sampleColdWatch.Elapsed.TotalMilliseconds);
            coldAllocations.Add(GC.GetAllocatedBytesForCurrentThread() - beforeColdAllocation);
            Assert.Equal(coldRequestTargetBytes, requestTargetBytes - beforeColdRequests);
            Assert.Equal(coldResponsePayloadBytes, responsePayloadBytes - beforeColdResponses);
            int requestsAfterCold = sender.RequestCount;
            long beforeWarmAllocation = GC.GetAllocatedBytesForCurrentThread();
            var sampleWarmWatch = System.Diagnostics.Stopwatch.StartNew();
            Assert.Same(sampleResult, await sampleSession.GetTableAsync("account", projection));
            sampleWarmWatch.Stop();
            warmMilliseconds.Add(sampleWarmWatch.Elapsed.TotalMilliseconds);
            warmAllocations.Add(GC.GetAllocatedBytesForCurrentThread() - beforeWarmAllocation);
            Assert.Equal(requestsAfterCold, sender.RequestCount);
        }
        Assert.Equal(30 * 4, sender.RequestCount);
        TestContext.Current.TestOutputHelper!.WriteLine(
            $"G3A synthetic entity metadata (n={coldMilliseconds.Count}): " +
            $"cold={Percentile(coldMilliseconds, 0.50):F3}/{Percentile(coldMilliseconds, 0.95):F3} ms p50/p95, " +
            $"{PercentileLong(coldAllocations, 0.50):N0} current-thread B/op p50; " +
            $"warm={Percentile(warmMilliseconds, 0.50):F3}/{Percentile(warmMilliseconds, 0.95):F3} ms p50/p95, " +
            $"{PercentileLong(warmAllocations, 0.50):N0} current-thread B/op p50; " +
            $"GET targets={coldRequestTargetBytes} UTF-8 B/op; JSON payloads={coldResponsePayloadBytes} UTF-8 B/op; " +
            "requests=4 cold/0 warm.");

        static double Percentile(List<double> values, double percentile)
        {
            var ordered = values.Order().ToArray();
            return ordered[(int)Math.Ceiling(percentile * ordered.Length) - 1];
        }

        static long PercentileLong(List<long> values, double percentile)
        {
            var ordered = values.Order().ToArray();
            return ordered[(int)Math.Ceiling(percentile * ordered.Length) - 1];
        }
    }

    [Fact]
    public async Task AttributeCollectionStateDistinguishesUnrequestedMissingAndPresentEmpty()
    {
        var responses = new Queue<string>(
        [
            """{"PrimaryIdAttribute":"accountid"}""",
            """{"PrimaryIdAttribute":"accountid"}""",
            """{"PrimaryIdAttribute":"accountid","Attributes":[]}"""
        ]);
        var sender = new RequestSender((_, _, _) => Task.FromResult(JsonResponse(responses.Dequeue())));
        var session = new DataverseMetadataSession(Profile, sender, CancellationToken.None);

        var unrequested = await session.GetTableAsync("account", new(DataverseTableFields.PrimaryIdAttribute));
        var missing = await session.GetTableAsync("account", new(DataverseTableFields.PrimaryIdAttribute,
            DataverseAttributeFields.LogicalName));
        var presentEmpty = await session.GetTableAsync("account", new(DataverseTableFields.PrimaryIdAttribute,
            DataverseAttributeFields.LogicalName | DataverseAttributeFields.SchemaName));

        Assert.Equal(DataverseMetadataCollectionState.Unrequested, unrequested.ColumnsState);
        Assert.Equal(DataverseMetadataCollectionState.Missing, missing.ColumnsState);
        Assert.Equal(DataverseMetadataCollectionState.Present, presentEmpty.ColumnsState);
        Assert.Empty(presentEmpty.Columns);
    }

    [Fact]
    public async Task SdkMessageFailureIsNotCachedAndCancellationAvoidsRequests()
    {
        int attempts = 0;
        var sender = new RequestSender((_, _, _) => Task.FromResult(
            attempts++ == 0 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) :
                JsonResponse("""{"value":[]}""")));
        var session = new DataverseMetadataSession(Profile, sender, CancellationToken.None);
        var projection = new DataverseSdkMessageProjection(DataverseSdkMessageFields.Name);

        await Assert.ThrowsAsync<DataverseResponseException>(() => session.GetSdkMessageAsync("Update", projection));
        Assert.Null(await session.GetSdkMessageAsync("Update", projection));
        Assert.Equal(2, sender.RequestCount);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var cancelled = new DataverseMetadataSession(Profile, sender, cancellation.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            cancelled.GetSdkMessageAsync("Update", projection));
        Assert.Equal(2, sender.RequestCount);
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

        var first = session.GetTableAsync("account", DataverseTableProjection.SelectedColumns(["name"], includeRelationships: false));
        await started.Task;
        var second = session.GetTableAsync("ACCOUNT", DataverseTableProjection.SelectedColumns(["NAME"], includeRelationships: false));
        response.SetResult(JsonResponse(NarrowTable));

        var results = await Task.WhenAll(first, second);
        Assert.Equal(1, sender.RequestCount);
        Assert.Same(results[0], results[1]);
        Assert.Single(results[0].Columns);
    }

    [Fact]
    public async Task RequirementEquivalentProjectionsShareInflightAndCompletedWork()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sender = new RequestSender(async (_, _, token) =>
        {
            started.TrySetResult();
            return await response.Task.WaitAsync(token);
        });
        var session = new DataverseMetadataSession(Profile, sender, CancellationToken.None);
        string[] names = ["name", "accountid", "NAME"];
        var predefined = DataverseTableProjection.SelectedColumns(names, includeRelationships: true);
        var explicitRequirements = new DataverseTableProjection(
            DataverseTableFields.EntitySetName | DataverseTableFields.PrimaryIdAttribute,
            DataverseAttributeFields.IsValidForRead | DataverseAttributeFields.AttributeOf |
            DataverseAttributeFields.AttributeTypeName | DataverseAttributeFields.AttributeType | DataverseAttributeFields.LogicalName,
            ["ACCOUNTID", "NAME"], DataverseRelationshipFields.Endpoints, DataverseRelationshipFields.Endpoints);
        names[0] = "changed";
        Assert.Equal(predefined, explicitRequirements);
        Assert.Equal(predefined.GetHashCode(), explicitRequirements.GetHashCode());
        Assert.Equal(["accountid", "name"], predefined.AttributeNames);
        Assert.Throws<NotSupportedException>(() => ((IList<string>)predefined.AttributeNames!)[0] = "changed");

        var first = session.GetTableAsync("account", predefined);
        await started.Task;
        var second = session.GetTableAsync("ACCOUNT", explicitRequirements);
        response.SetResult(JsonResponse(FullTable));
        var results = await Task.WhenAll(first, second);
        Assert.Same(results[0], results[1]);
        Assert.Same(results[0], await session.GetTableAsync("account", explicitRequirements));
        Assert.Equal(1, sender.RequestCount);
    }

    [Fact]
    public async Task EachMetadataRequirementAndRelationshipTypeHasAnIndependentCacheIdentity()
    {
        var sender = new RequestSender((_, _, _) => Task.FromResult(JsonResponse(FullTable)));
        var session = new DataverseMetadataSession(Profile, sender, CancellationToken.None);
        DataverseTableProjection[] projections =
        [
            new(DataverseTableFields.PrimaryIdAttribute),
            new(DataverseTableFields.EntitySetName),
            new(DataverseTableFields.PrimaryIdAttribute, DataverseAttributeFields.LogicalName, ["name"]),
            new(DataverseTableFields.PrimaryIdAttribute, DataverseAttributeFields.LogicalName | DataverseAttributeFields.AttributeType, ["name"]),
            new(DataverseTableFields.PrimaryIdAttribute, DataverseAttributeFields.LogicalName, ["accountid"]),
            new(DataverseTableFields.PrimaryIdAttribute, DataverseAttributeFields.LogicalName),
            new(DataverseTableFields.PrimaryIdAttribute, manyToOneFields: DataverseRelationshipFields.Endpoints),
            new(DataverseTableFields.PrimaryIdAttribute, oneToManyFields: DataverseRelationshipFields.Endpoints),
            new(DataverseTableFields.PrimaryIdAttribute, manyToOneFields: DataverseRelationshipFields.All),
            new(DataverseTableFields.PrimaryIdAttribute, manyToManyFields: DataverseManyToManyFields.Endpoints),
            new(DataverseTableFields.PrimaryIdAttribute, keyFields: DataverseKeyFields.KeyAttributes),
            new(DataverseTableFields.PrimaryIdAttribute, keyFields: DataverseKeyFields.KeyAttributes | DataverseKeyFields.DisplayName)
        ];
        foreach (var projection in projections)
        {
            var first = await session.GetTableAsync("account", projection);
            Assert.Same(first, await session.GetTableAsync("ACCOUNT", projection));
        }
        Assert.Equal(projections.Length, sender.RequestCount);
    }

    [Fact]
    public async Task FieldRequirementsProduceOnlyRequestedSelectsAndExpansions()
    {
        string? path = null;
        var sender = new RequestSender((_, request, _) =>
        {
            path = Uri.UnescapeDataString(request.RequestUri!.OriginalString);
            return Task.FromResult(JsonResponse("""
                {"PrimaryIdAttribute":"accountid","Attributes":[{"LogicalName":"name","SchemaName":"Name"}],
                 "ManyToOneRelationships":[{"SchemaName":"ignored"}],
                 "OneToManyRelationships":[{"ReferencedEntity":"account","ReferencingAttribute":"parentid"}],
                 "ManyToManyRelationships":[{"IntersectEntityName":"ignored"}],
                 "Keys":[{"LogicalName":"number","KeyAttributes":["accountnumber"]}]}
                """));
        });
        var projection = new DataverseTableProjection(DataverseTableFields.PrimaryIdAttribute,
            DataverseAttributeFields.LogicalName | DataverseAttributeFields.SchemaName, ["NAME", "accountid"],
            oneToManyFields: DataverseRelationshipFields.ReferencedEntity | DataverseRelationshipFields.ReferencingAttribute,
            keyFields: DataverseKeyFields.LogicalName | DataverseKeyFields.KeyAttributes);
        var result = await new DataverseMetadataSession(Profile, sender, CancellationToken.None).GetTableAsync("account", projection);
        Assert.Equal("/api/data/v9.2/EntityDefinitions(LogicalName='account')?$select=PrimaryIdAttribute&$expand=" +
            "Attributes($select=LogicalName,SchemaName;$filter=LogicalName eq 'accountid' or LogicalName eq 'NAME')," +
            "OneToManyRelationships($select=ReferencedEntity,ReferencingAttribute),Keys($select=LogicalName,KeyAttributes)", path);
        Assert.Equal("Name", Assert.Single(result.Columns).SchemaName);
        Assert.Equal(DataverseRelationshipKind.OneToMany, Assert.Single(result.Relations).Kind);
        Assert.Equal(["accountnumber"], Assert.Single(result.Keys).KeyAttributes);
    }

    [Fact]
    public async Task EmptyAttributeSelectionsNormalizeAndDoNotExpandOrDeserializeResults()
    {
        string? path = null;
        var sender = new RequestSender((_, request, _) =>
        {
            path = Uri.UnescapeDataString(request.RequestUri!.OriginalString);
            return Task.FromResult(JsonResponse(FullTable));
        });
        var none = new DataverseTableProjection(DataverseTableFields.None);
        var empty = new DataverseTableProjection(DataverseTableFields.None, DataverseAttributeFields.All, []);
        Assert.Equal(none, empty);
        var session = new DataverseMetadataSession(Profile, sender, CancellationToken.None);
        Assert.Empty((await session.GetTableAsync("account", empty)).Columns);
        Assert.Empty((await session.GetTableAsync("account", none)).Columns);
        Assert.Equal("/api/data/v9.2/EntityDefinitions(LogicalName='account')?$select=MetadataId", path);
        Assert.Equal(1, sender.RequestCount);
    }

    [Fact]
    public void ProjectionRejectsUnknownFlagsAndInvalidSelectedNames()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new DataverseTableProjection((DataverseTableFields)512));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new DataverseTableProjection(DataverseTableFields.None, (DataverseAttributeFields)2097152));
        Assert.Throws<NotSupportedException>(() =>
            new DataverseTableProjection(DataverseTableFields.None, DataverseAttributeFields.IsEntityReferenceStored));
        Assert.Throws<NotSupportedException>(() =>
            new DataverseSdkMessageProjection(DataverseSdkMessageFields.Name,
                responseParameterFields: DataverseSdkMessageResponseParameterFields.FieldMask));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new DataverseTableProjection(DataverseTableFields.None, manyToOneFields: (DataverseRelationshipFields)128));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new DataverseTableProjection(DataverseTableFields.None, oneToManyFields: (DataverseRelationshipFields)128));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new DataverseTableProjection(DataverseTableFields.None, manyToManyFields: (DataverseManyToManyFields)256));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new DataverseTableProjection(DataverseTableFields.None, keyFields: (DataverseKeyFields)32));
        Assert.Throws<ArgumentException>(() => DataverseTableProjection.SelectedColumns(["name' or true"]));
    }

    public static IEnumerable<object[]> SelectableFields()
    {
        foreach (var (group, type) in new (string, Type)[]
        {
            ("table", typeof(DataverseTableFields)), ("attribute", typeof(DataverseAttributeFields)),
            ("manyToOne", typeof(DataverseRelationshipFields)), ("oneToMany", typeof(DataverseRelationshipFields)),
            ("manyToMany", typeof(DataverseManyToManyFields)), ("key", typeof(DataverseKeyFields))
        })
            foreach (var field in Enum.GetValues(type))
            {
                int value = Convert.ToInt32(field);
                bool requiresTypedMetadata = group == "attribute" &&
                    field.ToString() is "MaxLength" or "Targets" or "AutoNumberFormat" or
                        "IsEntityReferenceStored" or "OptionSet";
                if (!requiresTypedMetadata && value > 0 && (value & (value - 1)) == 0)
                    yield return [group, value, field.ToString()!];
            }
    }

    [Theory]
    [MemberData(nameof(SelectableFields))]
    public async Task EverySelectableFieldSurvivesItsHttpWireAndApplicationBoundary(string group, int value, string field)
    {
        string? path = null;
        var sender = new RequestSender((_, request, _) =>
        {
            path = Uri.UnescapeDataString(request.RequestUri!.OriginalString);
            // Extra fields deliberately exercise projection enforcement, not only a cooperative server.
            return Task.FromResult(JsonResponse(FieldContractTable));
        });
        var projection = new DataverseTableProjection(
            group == "table" ? (DataverseTableFields)value : DataverseTableFields.None,
            group == "attribute" ? (DataverseAttributeFields)value : DataverseAttributeFields.None,
            manyToOneFields: group == "manyToOne" ? (DataverseRelationshipFields)value : DataverseRelationshipFields.None,
            oneToManyFields: group == "oneToMany" ? (DataverseRelationshipFields)value : DataverseRelationshipFields.None,
            manyToManyFields: group == "manyToMany" ? (DataverseManyToManyFields)value : DataverseManyToManyFields.None,
            keyFields: group == "key" ? (DataverseKeyFields)value : DataverseKeyFields.None);
        var result = await new DataverseMetadataSession(Profile, sender, CancellationToken.None).GetTableAsync("account", projection);
        string? expansion = group switch
        {
            "attribute" => "Attributes", "manyToOne" => "ManyToOneRelationships",
            "oneToMany" => "OneToManyRelationships", "manyToMany" => "ManyToManyRelationships", "key" => "Keys", _ => null
        };
        Assert.Equal("/api/data/v9.2/EntityDefinitions(LogicalName='account')?$select=" +
            (expansion is null ? field : "MetadataId&$expand=" + expansion + "($select=" + field + ")"), path);
        object application = group switch
        {
            "attribute" => Assert.Single(result.Columns), "key" => Assert.Single(result.Keys),
            "table" => result, _ => Assert.Single(result.Relations)
        };
        using var document = System.Text.Json.JsonDocument.Parse(FieldContractTable);
        var wire = expansion is null ? document.RootElement : document.RootElement.GetProperty(expansion)[0];
        var expected = wire.GetProperty(field);
        if (field is "DisplayName" or "Description") expected = expected.GetProperty("UserLocalizedLabel").GetProperty("Label");
        else if (field == "AttributeTypeName") expected = expected.GetProperty("Value");
        else if (field == "RequiredLevel") expected = expected.GetProperty("Value");
        var actual = application.GetType().GetProperty(ApplicationProperty(field))!.GetValue(application);
        if (expected.ValueKind == System.Text.Json.JsonValueKind.Array)
            Assert.Equal(expected.EnumerateArray().Select(item => item.GetString()), Assert.IsType<string[]>(actual));
        else if (expected.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)
            Assert.Equal(expected.GetBoolean(), Assert.IsType<bool>(actual));
        else if (field == "ModifiedOn")
            Assert.Equal(expected.GetDateTime(), Assert.IsType<DateTime>(actual));
        else
            Assert.Equal(expected.GetString(), Assert.IsType<string>(actual));

        foreach (var other in SelectableFields().Where(item => (string)item[0] == group && (string)item[2] != field))
            Assert.Null(application.GetType().GetProperty(ApplicationProperty((string)other[2]))!.GetValue(application));
        Assert.Equal(1, sender.RequestCount);

        static string ApplicationProperty(string field) => field switch
        {
            "DisplayName" => "DisplayLabel",
            "Description" => "DescriptionText",
            "IsCustomAttribute" => "IsCustom",
            "ReferencedEntityNavigationPropertyName" or "Entity1NavigationPropertyName" => "ReferencedNavigationProperty",
            "ReferencingEntityNavigationPropertyName" or "Entity2NavigationPropertyName" => "ReferencingNavigationProperty",
            "Entity1LogicalName" => "ReferencedEntity",
            "Entity2LogicalName" => "ReferencingEntity",
            _ => field
        };
    }

    [Fact]
    public async Task RawValuesDistinguishOmissionsFromFallbacksAndActualSyntheticLookingValues()
    {
        var sender = new RequestSender((_, _, _) => Task.FromResult(JsonResponse("""
            {"Attributes":[{"AttributeType":"Unknown","DisplayName":{"UserLocalizedLabel":{"Label":"Column"}},
              "Description":{"UserLocalizedLabel":{"Label":""}}}],"Keys":[{}]}
            """)));
        var session = new DataverseMetadataSession(Profile, sender, CancellationToken.None);
        var omitted = await session.GetTableAsync("account", new DataverseTableProjection(
            DataverseTableFields.None, DataverseAttributeFields.SchemaName, keyFields: DataverseKeyFields.SchemaName));
        var actual = await session.GetTableAsync("account", new DataverseTableProjection(
            DataverseTableFields.All, DataverseAttributeFields.All, keyFields: DataverseKeyFields.All));
        var omittedColumn = Assert.Single(omitted.Columns);
        var actualColumn = Assert.Single(actual.Columns);
        Assert.Equal("Unknown", omittedColumn.ColumnType);
        Assert.Equal("Unknown", actualColumn.ColumnType);
        Assert.Null(omittedColumn.AttributeType);
        Assert.Equal("Unknown", actualColumn.AttributeType);
        Assert.Equal("Column", omittedColumn.DisplayName);
        Assert.Equal("Column", actualColumn.DisplayName);
        Assert.Null(omittedColumn.DisplayLabel);
        Assert.Equal("Column", actualColumn.DisplayLabel);
        Assert.Equal("", omittedColumn.Description);
        Assert.Equal("", actualColumn.Description);
        Assert.Null(omittedColumn.DescriptionText);
        Assert.Equal("", actualColumn.DescriptionText);
        Assert.Null(actualColumn.LogicalName);
        Assert.Null(actualColumn.AttributeTypeName);
        Assert.Equal("account", actual.DisplayName);
        Assert.Null(actual.DisplayLabel);
        Assert.Null(actual.LogicalName);
        Assert.Null(actual.DescriptionText);
        Assert.Equal("Key", Assert.Single(actual.Keys).DisplayName);
        Assert.Null(actual.Keys[0].DisplayLabel);
        Assert.Null(actual.Keys[0].EntityLogicalName);
    }

    [Fact]
    public async Task AttributeTypesRemainIndependentAndLabelsUseLocalizedFallbacks()
    {
        var sender = new RequestSender((_, _, _) => Task.FromResult(JsonResponse("""
            {"DisplayName":{"UserLocalizedLabel":{"Label":"Compte","LanguageCode":1036},
                            "LocalizedLabels":[{"Label":"Account","LanguageCode":1033},{"Label":"Compte","LanguageCode":1036}]},
             "Description":{"LocalizedLabels":[{"Label":"Account description","LanguageCode":1033}]},
             "Attributes":[{"LogicalName":"name","AttributeType":"String","AttributeTypeName":{"Value":"StringType"},
               "DisplayName":{"LocalizedLabels":[{"Label":"Name"}]}}],
             "Keys":[{"DisplayName":{"LocalizedLabels":[{"Label":"Localized key"}]}}]}
            """)));
        var session = new DataverseMetadataSession(Profile, sender, CancellationToken.None);
        var typeOnly = await session.GetTableAsync("account",
            new DataverseTableProjection(DataverseTableFields.None, DataverseAttributeFields.AttributeType));
        var typeNameOnly = await session.GetTableAsync("account",
            new DataverseTableProjection(DataverseTableFields.None, DataverseAttributeFields.AttributeTypeName));
        Assert.Equal("String", Assert.Single(typeOnly.Columns).AttributeType);
        Assert.Null(typeOnly.Columns[0].AttributeTypeName);
        Assert.Equal("String", typeOnly.Columns[0].ColumnType);
        Assert.Null(Assert.Single(typeNameOnly.Columns).AttributeType);
        Assert.Equal("StringType", typeNameOnly.Columns[0].AttributeTypeName);
        Assert.Equal("StringType", typeNameOnly.Columns[0].ColumnType);
        var labeled = await session.GetTableAsync("account", new DataverseTableProjection(
            DataverseTableFields.DisplayName, DataverseAttributeFields.DisplayName, keyFields: DataverseKeyFields.DisplayName));
        Assert.Equal("Compte", labeled.DisplayLabel);
        Assert.Equal("Compte", labeled.DisplayNameMetadata!.UserLocalizedText);
        Assert.Equal("Account", labeled.DisplayNameMetadata.LocalizedLabels![0].Text);
        Assert.Null(labeled.DescriptionMetadata);
        var described = await session.GetTableAsync("account", new DataverseTableProjection(DataverseTableFields.Description));
        Assert.Equal("Account description", Assert.Single(described.DescriptionMetadata!.LocalizedLabels!).Text);
        Assert.Null(described.DisplayNameMetadata);
        Assert.Equal("Name", Assert.Single(labeled.Columns).DisplayLabel);
        Assert.Equal("Localized key", Assert.Single(labeled.Keys).DisplayLabel);
        Assert.Equal("Localized key", labeled.Keys[0].DisplayName);
    }

    [Fact]
    public async Task FieldMetadataSurvivesTheExistingApplicationSerialization()
    {
        var sender = new RequestSender((_, _, _) => Task.FromResult(JsonResponse(FieldContractTable)));
        var original = await new DataverseMetadataSession(Profile, sender, CancellationToken.None).GetTableAsync("account",
            new DataverseTableProjection(DataverseTableFields.All, DataverseAttributeFields.All &
                ~(DataverseAttributeFields.MaxLength | DataverseAttributeFields.Targets | DataverseAttributeFields.AutoNumberFormat |
                  DataverseAttributeFields.IsEntityReferenceStored | DataverseAttributeFields.OptionSet),
                keyFields: DataverseKeyFields.All));
        string json = System.Text.Json.JsonSerializer.Serialize(original, ExplorerMetadataJson.Default.DataverseTableMetadata);
        var result = System.Text.Json.JsonSerializer.Deserialize(json, ExplorerMetadataJson.Default.DataverseTableMetadata)!;
        Assert.Equal("account", result.LogicalName);
        Assert.Equal("account", Assert.Single(result.Keys).EntityLogicalName);
        Assert.Equal("Account number", result.Keys[0].DisplayLabel);
        var column = Assert.Single(result.Columns);
        Assert.Equal("String", column.AttributeType);
        Assert.Equal("StringType", column.AttributeTypeName);
        Assert.Equal("Column", column.DisplayLabel);
        Assert.Equal("", column.DescriptionText);
        Assert.False(column.IsValidForRead);
        Assert.Equal("Account", result.DisplayLabel);
        Assert.Equal("", result.DescriptionText);
    }

    [Theory]
    [InlineData("planning")]
    [InlineData("sql-editor")]
    [InlineData("fetchxml")]
    [InlineData("explorer")]
    [InlineData("explorer-extended")]
    public async Task ConsumerFieldSetsRequestBytesAndProjectedPayloadsMatchPhase1H(string consumer)
    {
        const string endpoints = "ReferencedEntity,ReferencedAttribute,ReferencingEntity,ReferencingAttribute";
        const string namedEndpoints = "SchemaName," + endpoints;
        const string navigationEndpoints = namedEndpoints +
            ",ReferencedEntityNavigationPropertyName,ReferencingEntityNavigationPropertyName";
        const string manyToMany = "SchemaName,Entity1LogicalName,Entity2LogicalName,IntersectEntityName," +
            "Entity1IntersectAttribute,Entity2IntersectAttribute";
        const string extendedManyToMany = "SchemaName,Entity1LogicalName,Entity2LogicalName,IntersectEntityName," +
            "Entity1NavigationPropertyName,Entity2NavigationPropertyName,Entity1IntersectAttribute,Entity2IntersectAttribute";
        bool explorer = consumer.StartsWith("explorer", StringComparison.Ordinal);
        bool extended = consumer == "explorer-extended";
        string table = consumer == "planning" ? "PrimaryIdAttribute,EntitySetName" : explorer ?
            "LogicalName,DisplayName,TableType,Description,PrimaryIdAttribute,EntitySetName" :
            "DisplayName,TableType,Description,PrimaryIdAttribute";
        string attributes = consumer switch
        {
            "planning" => "LogicalName,AttributeType,AttributeTypeName,AttributeOf,IsValidForRead",
            "sql-editor" => "LogicalName,AttributeType,AttributeTypeName,AttributeOf,DisplayName,Description,IsValidForRead",
            "fetchxml" => "LogicalName,AttributeType,AttributeTypeName,DisplayName,Description",
            _ => "LogicalName,SchemaName,AttributeType,AttributeOf,DisplayName,Description,IsPrimaryId,IsPrimaryName,IsCustomAttribute,ModifiedOn" +
                (extended ? ",AttributeTypeName,IsValidForRead" : "")
        };
        var projection = consumer switch
        {
            "planning" => DataverseTableProjection.SelectedColumns(null, includeRelationships: true),
            "sql-editor" => Sql.SqlLanguageServer.MetadataProjection,
            "fetchxml" => FetchXml.FetchXmlMetadataBinding.MetadataProjection,
            _ => DataverseTableProjection.Full(extended)
        };
        string relationship = consumer == "planning" ? endpoints : explorer ? navigationEndpoints : namedEndpoints;
        string baseline = "/api/data/v9.2/EntityDefinitions(LogicalName='account')?$select=" + table +
            "&$expand=Attributes($select=" + attributes + "),ManyToOneRelationships($select=" + relationship +
            "),OneToManyRelationships($select=" + relationship + ")" +
            (explorer || consumer == "fetchxml" ? ",ManyToManyRelationships($select=" +
                (explorer ? extendedManyToMany : manyToMany) + ")" : "") +
            (explorer ? ",Keys($select=LogicalName,SchemaName,EntityLogicalName,KeyAttributes)" : "");
        const string fixture = """
            {"LogicalName":"account","DisplayName":{"UserLocalizedLabel":{"Label":"Account"}},"TableType":"Standard",
             "Description":{"UserLocalizedLabel":{"Label":"Accounts"}},"PrimaryIdAttribute":"accountid","EntitySetName":"accounts",
             "Attributes":[{"LogicalName":"name","SchemaName":"Name","AttributeType":"String",
               "AttributeTypeName":{"Value":"StringType"},"AttributeOf":null,"DisplayName":{"UserLocalizedLabel":{"Label":"Name"}},
               "Description":{"UserLocalizedLabel":{"Label":"Account name"}},"IsPrimaryId":false,"IsPrimaryName":true,
               "IsCustomAttribute":false,"ModifiedOn":"2026-01-01T00:00:00Z","IsValidForRead":true}],
             "ManyToOneRelationships":[{"SchemaName":"account_parent","ReferencedEntity":"account","ReferencedAttribute":"accountid",
               "ReferencingEntity":"account","ReferencingAttribute":"parentid","ReferencedEntityNavigationPropertyName":"children",
               "ReferencingEntityNavigationPropertyName":"parent"}],
             "OneToManyRelationships":[],
             "ManyToManyRelationships":[{"SchemaName":"account_tags","Entity1LogicalName":"account","Entity2LogicalName":"tag",
               "IntersectEntityName":"account_tag","Entity1NavigationPropertyName":"tags","Entity2NavigationPropertyName":"accounts",
               "Entity1IntersectAttribute":"accountid","Entity2IntersectAttribute":"tagid"}],
             "Keys":[{"LogicalName":"number","SchemaName":"Number","EntityLogicalName":"account","KeyAttributes":["accountnumber"]}]}
            """;
        string? observed = null;
        byte[]? payload = null;
        var sender = new RequestSender((_, request, _) =>
        {
            observed = Uri.UnescapeDataString(request.RequestUri!.OriginalString);
            payload = ProjectPayload(observed);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
        });
        var session = new DataverseMetadataSession(Profile, sender, CancellationToken.None);
        var result = await session.GetTableAsync("account", projection);
        Assert.Same(result, await session.GetTableAsync("ACCOUNT", projection));
        Assert.Equal(1, sender.RequestCount);
        Assert.Equal(System.Text.Encoding.UTF8.GetByteCount(baseline), System.Text.Encoding.UTF8.GetByteCount(observed!));
        Assert.Equal(ProjectPayload(baseline), payload);
        Assert.Equal(consumer == "planning" ? "name" : "Name", Assert.Single(result.Columns).DisplayName);
        Assert.Equal(explorer || consumer == "fetchxml" ? 2 : 1, result.Relations.Length);
        Assert.Equal(explorer ? 1 : 0, result.Keys.Length);
        TestContext.Current.TestOutputHelper!.WriteLine($"{consumer}: request={baseline.Length} B; payload={payload!.Length} B");

        byte[] ProjectPayload(string path)
        {
            using var document = System.Text.Json.JsonDocument.Parse(fixture);
            var root = new Dictionary<string, object>();
            var selects = System.Text.RegularExpressions.Regex.Matches(path, @"(?:(\w+)\()?\$select=([^);&]+)");
            foreach (System.Text.RegularExpressions.Match select in selects)
            {
                var fields = select.Groups[2].Value.Split(',').ToHashSet(StringComparer.Ordinal);
                string expansion = select.Groups[1].Value;
                if (expansion.Length == 0)
                {
                    foreach (var property in document.RootElement.EnumerateObject())
                        if (fields.Contains(property.Name)) root.Add(property.Name, property.Value);
                }
                else
                    root.Add(expansion, document.RootElement.GetProperty(expansion).EnumerateArray()
                        .Select(item => item.EnumerateObject().Where(property => fields.Contains(property.Name))
                            .ToDictionary(property => property.Name, property => property.Value)).ToArray());
            }
            return System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(root);
        }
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
        var projection = DataverseTableProjection.SelectedColumns(["name"], includeRelationships: false);
        var firstOperation = new DataverseMetadataSession(Profile, sender, CancellationToken.None);

        var narrow = await firstOperation.GetTableAsync("account", projection);
        var complete = await firstOperation.GetTableAsync("account",
            DataverseTableProjection.SelectedColumns(attributeNames: null, includeRelationships: false));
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
        Assert.Contains(observed, request => request.Path.Contains("Attributes(LogicalName='name')" + DataverseColumnDetailsReader.Select,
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
        var projection = DataverseTableProjection.SelectedColumns(["name"], includeRelationships: false);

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
            DataverseTableProjection.SelectedColumns(["name"], includeRelationships: false));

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
        var projection = DataverseTableProjection.SelectedColumns(["name"], includeRelationships: false);
        var session = new DataverseMetadataSession(Profile, sender, CancellationToken.None);
        Assert.Equal("accounts", (await session.GetTableAsync("account", projection)).EntitySetName);

        sender.Principal = "identity-b";
        await Assert.ThrowsAsync<ConnectionException>(() => session.GetTableAsync("account",
            DataverseTableProjection.SelectedColumns(["accountid"], includeRelationships: false)));

        var otherProfile = new EnvironmentProfile("Other", new Uri("https://other.crm.dynamics.com/"));
        var otherSession = new DataverseMetadataSession(otherProfile, sender, CancellationToken.None);
        Assert.Equal("otheraccounts", (await otherSession.GetTableAsync("account", projection)).EntitySetName);
        Assert.Equal(new[] { "metadata.crm.dynamics.com", "other.crm.dynamics.com" }, hosts.ToArray());
    }

    [Fact]
    public async Task PublicSessionRejectsChangedRevisionAndRetainsOtherEnvironment()
    {
        using var directory = new TemporaryDirectory();
        using var revisions = new AuthenticationRevisionStore(directory.Path);
        using var otherProcess = new AuthenticationRevisionStore(directory.Path);
        var sender = new RequestSender((_, _, _) => Task.FromResult(JsonResponse(NarrowTable)));
        var otherSender = new RequestSender((_, _, _) => Task.FromResult(JsonResponse(NarrowTable)));
        var other = new EnvironmentProfile("Other", new Uri("https://other.crm.dynamics.com/"));
        var session = DataverseMetadata.OpenSession(new(Profile, sender, revisions), CancellationToken.None);
        var otherSession = DataverseMetadata.OpenSession(new(other, otherSender, revisions), CancellationToken.None);
        var projection = DataverseTableProjection.SelectedColumns(["name"]);
        var before = await session.GetTableAsync("account", projection);
        var unaffected = await otherSession.GetTableAsync("account", projection);

        using (await otherProcess.ForProfile(Profile).BeginChangeAsync(CancellationToken.None)) { }
        sender.Principal = "identity-b";

        await Assert.ThrowsAsync<AuthenticationChangedException>(async () => await session.GetTableAsync("account", projection));
        Assert.Same(unaffected, await otherSession.GetTableAsync("account", projection));
        var replacement = DataverseMetadata.OpenSession(new(Profile, sender, revisions), CancellationToken.None);
        Assert.NotSame(before, await replacement.GetTableAsync("account", projection));
        Assert.Equal(2, sender.RequestCount);
        Assert.Equal(1, otherSender.RequestCount);
    }

    [Fact]
    public async Task PublicSessionDoesNotPublishInflightMetadataAfterIdentityChange()
    {
        using var directory = new TemporaryDirectory();
        using var revisions = new AuthenticationRevisionStore(directory.Path);
        using var otherProcess = new AuthenticationRevisionStore(directory.Path);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sender = new RequestSender((_, _, _) =>
        {
            started.TrySetResult();
            return response.Task;
        });
        var session = DataverseMetadata.OpenSession(new(Profile, sender, revisions), CancellationToken.None);
        var projection = DataverseTableProjection.SelectedColumns(["name"]);
        var pending = session.GetTableAsync("account", projection);
        await started.Task;
        using (await otherProcess.ForProfile(Profile).BeginChangeAsync(CancellationToken.None)) { }
        sender.Principal = "identity-b";
        response.SetResult(JsonResponse(NarrowTable));

        await Assert.ThrowsAsync<AuthenticationChangedException>(() => pending);
        await Assert.ThrowsAsync<AuthenticationChangedException>(async () => await session.GetTableAsync("account", projection));
        sender.Respond = (_, _, _) => Task.FromResult(JsonResponse(NarrowTable));
        var replacement = DataverseMetadata.OpenSession(new(Profile, sender, revisions), CancellationToken.None);
        Assert.Single((await replacement.GetTableAsync("account", projection)).Columns);
        Assert.Equal(2, sender.RequestCount);
    }

    [Fact]
    public async Task PublicSessionKeepsCacheForSameIdentityAndHonorsCancellation()
    {
        using var directory = new TemporaryDirectory();
        using var revisions = new AuthenticationRevisionStore(directory.Path);
        var sender = new RequestSender((_, _, _) => Task.FromResult(JsonResponse(NarrowTable)));
        using var cancellation = new CancellationTokenSource();
        var session = DataverseMetadata.OpenSession(new(Profile, sender, revisions), cancellation.Token);
        var projection = DataverseTableProjection.SelectedColumns(["name"]);
        var before = await session.GetTableAsync("account", projection);
        sender.Token = "renewed-token";
        Assert.Equal("identity-a", (await sender.GetTokenLeaseAsync(Profile, CancellationToken.None)).Principal);
        Assert.Same(before, await session.GetTableAsync("account", projection));
        Assert.Equal(1, sender.RequestCount);

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.GetTableAsync("account", projection));
        Assert.Equal(1, sender.RequestCount);
    }

    [Fact]
    public async Task PublicSessionRejectsMetadataWhenRevisionChangesDuringParsing()
    {
        using var directory = new TemporaryDirectory();
        using var revisions = new AuthenticationRevisionStore(directory.Path);
        using var otherProcess = new AuthenticationRevisionStore(directory.Path);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sender = new RequestSender((_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new PausedStream(NarrowTable, started, resume))
        }));
        var session = DataverseMetadata.OpenSession(new(Profile, sender, revisions), CancellationToken.None);
        var projection = DataverseTableProjection.SelectedColumns(["name"]);
        var pending = session.GetTableAsync("account", projection);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using (await otherProcess.ForProfile(Profile).BeginChangeAsync(CancellationToken.None)) { }
        resume.SetResult();

        await Assert.ThrowsAsync<AuthenticationChangedException>(() => pending);
        await Assert.ThrowsAsync<AuthenticationChangedException>(async () => await session.GetTableAsync("account", projection));
    }

    [Fact]
    public async Task PublicSessionRequiresAnIdentifiablePrincipal()
    {
        using var directory = new TemporaryDirectory();
        using var revisions = new AuthenticationRevisionStore(directory.Path);
        var sender = new RequestSender((_, _, _) => Task.FromResult(JsonResponse(NarrowTable))) { Principal = null };
        var session = DataverseMetadata.OpenSession(new(Profile, sender, revisions), CancellationToken.None);

        await Assert.ThrowsAsync<AuthenticationFailureException>(() =>
            session.GetTableAsync("account", DataverseTableProjection.SelectedColumns(["name"])));
        Assert.Equal(0, sender.RequestCount);
    }

    [Fact]
    public async Task PublicSessionCancelsAnInflightRead()
    {
        using var directory = new TemporaryDirectory();
        using var revisions = new AuthenticationRevisionStore(directory.Path);
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sender = new RequestSender(async (_, _, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return JsonResponse(NarrowTable);
        });
        var session = DataverseMetadata.OpenSession(new(Profile, sender, revisions), cancellation.Token);
        var pending = session.GetTableAsync("account", DataverseTableProjection.SelectedColumns(["name"]));
        await started.Task;
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public async Task PublicSessionRejectsAnActiveMutationAndCanRetry()
    {
        using var directory = new TemporaryDirectory();
        using var revisions = new AuthenticationRevisionStore(directory.Path);
        var sender = new RequestSender((_, _, _) => Task.FromResult(JsonResponse(NarrowTable)));
        var connection = new DataverseEnvironmentConnection(Profile, sender, revisions);
        using (await revisions.ForProfile(Profile).BeginChangeAsync(CancellationToken.None))
            Assert.Throws<AuthenticationChangedException>(() => DataverseMetadata.OpenSession(connection, CancellationToken.None));

        var session = DataverseMetadata.OpenSession(connection, CancellationToken.None);
        Assert.Single((await session.GetTableAsync("account", DataverseTableProjection.SelectedColumns(["name"]))).Columns);
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
    };

    private static HttpResponseMessage XmlResponse(string xml) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(xml, System.Text.Encoding.UTF8, "application/xml")
    };

    private sealed class PausedStream(string json, TaskCompletionSource started, TaskCompletionSource resume)
        : MemoryStream(System.Text.Encoding.UTF8.GetBytes(json))
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            started.TrySetResult();
            await resume.Task.WaitAsync(cancellationToken);
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }

    private sealed class RequestSender(
        Func<EnvironmentProfile, HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : IDataverseRequestSender
    {
        private int requestCount;
        public Func<EnvironmentProfile, HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Respond { get; set; } = respond;
        public string? Principal { get; set; } = "identity-a";
        public string Token { get; set; } = "token";
        public int RequestCount => Volatile.Read(ref requestCount);

        public Task<string> GetAccessTokenAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
            Task.FromResult(Token);

        public Task<AccessTokenLease> GetTokenLeaseAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
            Task.FromResult(new AccessTokenLease(Token, DateTimeOffset.UtcNow.AddHours(1)) { Principal = Principal });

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
