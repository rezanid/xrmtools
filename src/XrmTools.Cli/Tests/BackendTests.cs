using System.Net;
using System.Text;
using System.Text.Json;
using XrmTools.Cli.TestSupport;
using XrmTools.Connections;
using XrmTools.Environments;

namespace XrmTools.Cli.Tests;

public sealed class BackendTests
{
    private const string Accounts = DataverseWebApi.ApiRoot + "accounts";

    [Fact]
    public async Task ExplorerExpandsTableWithOnePipeAndConcurrentSummaryRequests()
    {
        int started = 0;
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var backend = await CreateHarnessAsync(async (request, token) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(Fakes.Profile.OrganizationUrl.Host, request.RequestUri!.Host);
            var query = Uri.UnescapeDataString(request.RequestUri.Query);
            string payload;
            if (request.RequestUri.AbsolutePath.EndsWith("/systemforms", StringComparison.Ordinal))
            {
                Assert.Contains("$filter=objecttypecode eq 'account'", query);
                Assert.DoesNotContain("formxml", query);
                Assert.DoesNotContain("formjson", query);
                payload = """
                    {"value":[{"formid":"776c6eb5-0041-426c-9075-e21ced857957","name":"General","type":2,
                    "formactivationstate":1,"formpresentation":1,"isdefault":true,"uniquename":"accountmain"}]}
                    """;
            }
            else if (request.RequestUri.AbsolutePath.EndsWith("/savedqueries", StringComparison.Ordinal))
            {
                Assert.Contains("$filter=returnedtypecode eq 'account'", query);
                Assert.DoesNotContain("fetchxml", query);
                Assert.DoesNotContain("offlinesqlquery", query);
                payload = """
                    {"value":[{"savedqueryid":"86e33be1-1625-46ad-b261-74ad6755f6d7","name":"Active Accounts",
                    "querytype":0,"isquickfindquery":true,"modifiedon":"2026-01-02T03:04:05Z"}]}
                    """;
            }
            else
            {
                Assert.EndsWith("/EntityDefinitions(LogicalName='account')", request.RequestUri.AbsolutePath);
                payload = """{"Attributes":[{"LogicalName":"name","AttributeType":"String"}]}""";
            }

            if (Interlocked.Increment(ref started) == 3) allStarted.SetResult();
            await allStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
        });
        using var download = new MemoryStream();
        Assert.Equal(200, await backend.TransferAsync(new()
        {
            Operation = "explorer.tableChildren", Environment = Fakes.Profile.Name, Table = "account"
        }, null, download));
        var children = JsonSerializer.Deserialize(download.ToArray(), ExplorerMetadataJson.Default.ExplorerTableChildren)!;
        Assert.Equal(3, started);
        Assert.Equal(1, backend.Authentication.Acquisitions);
        Assert.Equal("name", Assert.Single(children.Metadata.Columns).LogicalName);
        var form = Assert.Single(children.Forms);
        Assert.Equal(Guid.Parse("776c6eb5-0041-426c-9075-e21ced857957"), form.FormId);
        Assert.Equal(2, form.Type);
        Assert.Equal(1, form.FormPresentation);
        Assert.True(form.IsDefault);
        var view = Assert.Single(children.Views);
        Assert.Equal(Guid.Parse("86e33be1-1625-46ad-b261-74ad6755f6d7"), view.SavedQueryId);
        Assert.Equal(0, view.QueryType);
        Assert.True(view.IsQuickFindQuery);
        Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), view.ModifiedOn);
    }

    [Fact]
    public async Task ExplorerExpansionDoesNotPublishPartialResultsWhenAListFails()
    {
        await using var backend = await CreateHarnessAsync((request, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath.EndsWith("/savedqueries", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"value":[]}""") }));
        var reply = await backend.CallAsync(new()
        {
            Operation = "explorer.tableChildren", Environment = Fakes.Profile.Name, Table = "account"
        });
        Assert.Equal("error", reply.Kind);
        Assert.Equal("connection", reply.Code);
        Assert.Contains("could not load views", reply.Message);
        Assert.Null(reply.Pipe);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("account")]
    [InlineData("deleted_table")]
    public async Task ExplorerStreamsSortedTableSummariesAndFiltersRefreshes(string? logicalName)
    {
        int requests = 0;
        const string account = """
            {"MetadataId":"776c6eb5-0041-426c-9075-e21ced857957","LogicalName":"account","SchemaName":"Account",
             "EntitySetName":"accounts","TableType":"Standard","OwnershipType":"UserOwned","PrimaryIdAttribute":"accountid",
             "PrimaryNameAttribute":"name","ModifiedOn":"2026-01-02T03:04:05Z",
             "DisplayName":{"UserLocalizedLabel":{"Label":"Account"}},
             "Description":{"LocalizedLabels":[{"Label":""},{"Label":"A customer account"}]}}
            """;
        await using var backend = await CreateHarnessAsync((request, _) =>
        {
            requests++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(Fakes.Profile.OrganizationUrl.Host, request.RequestUri!.Host);
            Assert.Equal(DataverseWebApi.ApiRoot + "EntityDefinitions", request.RequestUri.AbsolutePath);
            var query = Uri.UnescapeDataString(request.RequestUri.Query);
            Assert.StartsWith("?$select=MetadataId,LogicalName,", query);
            Assert.DoesNotContain("$expand", query);
            if (logicalName is null) Assert.DoesNotContain("$filter", query);
            else Assert.EndsWith($"&$filter=LogicalName eq '{logicalName}'", query);
            string rows = logicalName switch
            {
                null => """{"LogicalName":"contact"},{"LogicalName":" "},""" + account,
                "account" => account,
                _ => ""
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"value\":[" + rows + "]}", Encoding.UTF8, "application/json")
            });
        });
        using var download = new MemoryStream();
        Assert.Equal(200, await backend.TransferAsync(new()
        {
            Operation = "explorer.tables", Environment = Fakes.Profile.Name, Table = logicalName
        }, null, download));
        var tables = JsonSerializer.Deserialize(download.ToArray(), ExplorerMetadataJson.Default.ExplorerTableArray)!;
        Assert.Equal(1, requests);
        if (logicalName == "deleted_table")
        {
            Assert.Empty(tables);
            return;
        }
        Assert.Equal(logicalName is null ? ["Account", "contact"] : new[] { "Account" },
            tables.Select(table => table.DisplayName));
        var first = tables[0];
        Assert.Equal(Guid.Parse("776c6eb5-0041-426c-9075-e21ced857957"), first.MetadataId);
        Assert.Equal("Account", first.SchemaName);
        Assert.Equal("accounts", first.EntitySetName);
        Assert.Equal("A customer account", first.Description);
        Assert.Equal("UserOwned", first.OwnershipType);
        Assert.Equal("Standard", first.TableType);
        Assert.Equal("accountid", first.PrimaryIdAttribute);
        Assert.Equal("name", first.PrimaryNameAttribute);
        Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), first.ModifiedOn);
    }

    [Fact]
    public async Task ExplorerListsSolutionsAndKeepsOnlyMemberTablesAcrossPages()
    {
        const string solutionId = "776c6eb5-0041-426c-9075-e21ced857957";
        const string accountId = "356c6eb5-0041-426c-9075-e21ced857957";
        const string contactId = "886c6eb5-0041-426c-9075-e21ced857957";
        const string excludedId = "456c6eb5-0041-426c-9075-e21ced857957";
        await using var backend = await CreateHarnessAsync((request, _) =>
        {
            var uri = request.RequestUri!;
            var query = Uri.UnescapeDataString(uri.Query);
            string json;
            switch (uri.AbsolutePath)
            {
                case DataverseWebApi.ApiRoot + "solutions":
                    Assert.Contains("$filter=isvisible eq true", query);
                    json = $$"""{"value":[{"solutionid":"{{solutionId}}","friendlyname":"Contoso Core","uniquename":"contoso_core"}]}""";
                    break;
                case DataverseWebApi.ApiRoot + "solutioncomponents" when query.Contains("$skiptoken=second"):
                    json = $$"""{"value":[{"objectid":"{{contactId}}"}]}""";
                    break;
                case DataverseWebApi.ApiRoot + "solutioncomponents":
                    Assert.Contains($"componenttype eq 1 and _solutionid_value eq {solutionId}", query);
                    var next = new Uri(uri, DataverseWebApi.ApiRoot + "solutioncomponents?$skiptoken=second");
                    json = $$"""{"value":[{"objectid":"{{accountId}}"}],"@odata.nextLink":"{{next}}"}""";
                    break;
                case DataverseWebApi.ApiRoot + "EntityDefinitions":
                    json = $$"""{"value":[{"MetadataId":"{{contactId}}","LogicalName":"contact"},{"MetadataId":"{{excludedId}}","LogicalName":"outside"},{"MetadataId":"{{accountId}}","LogicalName":"account"}]}""";
                    break;
                default:
                    throw new InvalidOperationException($"Unexpected request: {uri}.");
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        });
        using var solutionDownload = new MemoryStream();
        Assert.Equal(200, await backend.TransferAsync(new()
        {
            Operation = "explorer.solutions", Environment = Fakes.Profile.Name
        }, null, solutionDownload));
        var solution = Assert.Single(JsonSerializer.Deserialize(solutionDownload.ToArray(), ExplorerMetadataJson.Default.ExplorerSolutionArray)!);
        Assert.Equal(new ExplorerSolution(Guid.Parse(solutionId), "Contoso Core", "contoso_core"), solution);

        using var tableDownload = new MemoryStream();
        Assert.Equal(200, await backend.TransferAsync(new()
        {
            Operation = "explorer.tables", Environment = Fakes.Profile.Name, SolutionId = solution.SolutionId
        }, null, tableDownload));
        var tables = JsonSerializer.Deserialize(tableDownload.ToArray(), ExplorerMetadataJson.Default.ExplorerTableArray)!;
        Assert.Equal(new[] { "account", "contact" }, tables.Select(table => table.LogicalName));
    }

    [Fact]
    public async Task ExplorerTableListRejectsInvalidRefreshNamesBeforeHttp()
    {
        await using var backend = await CreateHarnessAsync((_, _) => throw new InvalidOperationException("Unexpected HTTP request."));
        var reply = await backend.CallAsync(new()
        {
            Operation = "explorer.tables", Environment = Fakes.Profile.Name, Table = "account' or 'a' eq 'a"
        });
        Assert.Equal("configuration", reply.Code);
        Assert.Null(reply.Pipe);
    }

    [Fact]
    public async Task ExplorerStreamsShapedTableMetadataFromOneDataverseRequest()
    {
        int requests = 0;
        await using var backend = await CreateHarnessAsync((request, _) =>
        {
            requests++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(Fakes.Profile.OrganizationUrl.Host, request.RequestUri!.Host);
            Assert.Equal(DataverseWebApi.ApiRoot + "EntityDefinitions(LogicalName='account')", request.RequestUri.AbsolutePath);
            Assert.Contains("$expand=Attributes(", request.RequestUri.Query);
            Assert.Contains("AttributeOf", request.RequestUri.Query);
            Assert.Contains("ManyToOneRelationships(", request.RequestUri.Query);
            Assert.Contains("OneToManyRelationships(", request.RequestUri.Query);
            Assert.Contains("ManyToManyRelationships(", request.RequestUri.Query);
            Assert.Contains("ReferencingEntityNavigationPropertyName", request.RequestUri.Query);
            Assert.Contains("Entity2NavigationPropertyName", request.RequestUri.Query);
            Assert.Contains("Keys(", request.RequestUri.Query);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {
                      "Attributes": [
                        { "LogicalName": "name", "SchemaName": "Name", "AttributeType": "String", "IsPrimaryName": true },
                        { "LogicalName": "accountid", "AttributeType": "Uniqueidentifier", "IsPrimaryId": true,
                          "IsCustomAttribute": false, "ModifiedOn": "2026-01-02T03:04:05Z",
                          "DisplayName": { "UserLocalizedLabel": { "Label": "Account ID" } },
                          "Description": { "LocalizedLabels": [{ "Label": " " }, { "Label": "Unique account ID" }] } },
                        { "LogicalName": "parentaccountidname", "AttributeType": "String", "AttributeOf": "parentaccountid" }
                      ],
                      "ManyToOneRelationships": [
                        { "SchemaName": "z_owner", "ReferencedEntity": "systemuser", "ReferencingAttribute": "ownerid",
                          "ReferencedEntityNavigationPropertyName": "user_accounts", "ReferencingEntityNavigationPropertyName": "owninguser" },
                        { "SchemaName": "A_parent" }
                      ],
                      "OneToManyRelationships": [{ "SchemaName": "z_contacts", "ReferencingEntity": "contact" }],
                      "ManyToManyRelationships": [{ "SchemaName": "account_tags", "Entity1LogicalName": "account",
                        "Entity2LogicalName": "tag", "IntersectEntityName": "account_tag",
                        "Entity1NavigationPropertyName": "account_tags", "Entity2NavigationPropertyName": "tag_accounts" }],
                      "Keys": [{ "LogicalName": "account_key", "SchemaName": "Account_Key", "KeyAttributes": ["name"] }]
                    }
                    """, Encoding.UTF8, "application/json")
            });
        });
        using var download = new MemoryStream();
        Assert.Equal(200, await backend.TransferAsync(new()
        {
            Operation = "explorer.tableMetadata", Environment = Fakes.Profile.Name,
            OrganizationUrl = Fakes.Profile.OrganizationUrl.AbsoluteUri, Table = "account"
        }, null, download));
        var metadata = JsonSerializer.Deserialize(download.ToArray(), ExplorerMetadataJson.Default.ExplorerTableMetadata)!;

        Assert.Equal(1, requests);
        Assert.Collection(metadata.Columns, column =>
        {
            Assert.Equal("Account ID", column.DisplayName);
            Assert.Equal("Unique account ID", column.Description);
            Assert.True(column.IsPrimaryId);
            Assert.False(column.IsCustom);
            Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), column.ModifiedOn);
        }, column =>
        {
            Assert.Equal("name", column.DisplayName);
            Assert.Equal("String", column.ColumnType);
            Assert.True(column.IsPrimaryName);
            Assert.Null(column.AttributeOf);
        }, column =>
        {
            Assert.Equal("parentaccountidname", column.LogicalName);
            Assert.Equal("parentaccountid", column.AttributeOf);
        });
        Assert.Equal(["A_parent", "z_owner", "z_contacts", "account_tags"], metadata.Relations.Select(relation => relation.SchemaName));
        Assert.Equal("ownerid", metadata.Relations[1].ReferencingAttribute);
        Assert.Equal("user_accounts", metadata.Relations[1].ReferencedNavigationProperty);
        Assert.Equal("owninguser", metadata.Relations[1].ReferencingNavigationProperty);
        Assert.Equal(ExplorerRelationKind.ManyToMany, metadata.Relations[3].Kind);
        Assert.Equal("account_tag", metadata.Relations[3].IntersectEntityName);
        Assert.Equal("account_tags", metadata.Relations[3].ReferencedNavigationProperty);
        Assert.Equal("tag_accounts", metadata.Relations[3].ReferencingNavigationProperty);
        Assert.Equal("name", Assert.Single(Assert.IsType<string[]>(Assert.Single(metadata.Keys).KeyAttributes)));
    }

    [Theory]
    [InlineData(null, "configuration")]
    [InlineData("account')?$expand=other", "configuration")]
    [InlineData("account", "connection")]
    public async Task ExplorerMetadataReportsErrorsBeforeOpeningTheDataPipe(string? table, string code)
    {
        int requests = 0;
        await using var backend = await CreateHarnessAsync((_, _) =>
        {
            requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        var error = await backend.CallAsync(new() { Operation = "explorer.tableMetadata", Environment = Fakes.Profile.Name, Table = table });
        Assert.Equal("error", error.Kind);
        Assert.Equal(code, error.Code);
        Assert.Null(error.Pipe);
        Assert.Equal(code == "connection" ? 1 : 0, requests);
    }

    [Fact]
    public async Task ExplorerMetadataCancellationReachesDataverseBeforeThePipeOpens()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var token = TestContext.Current.CancellationToken;
        await using var backend = await CreateHarnessAsync(async (_, requestToken) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, requestToken);
            throw new InvalidOperationException("The request should have been cancelled.");
        });
        var id = Guid.NewGuid();
        await backend.SendAsync(new() { Id = id, Operation = "explorer.tableMetadata", Environment = Fakes.Profile.Name, Table = "account" });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        await backend.SendAsync(new() { Id = id, Operation = "cancel" });
        var reply = await backend.ReceiveAsync();
        Assert.Equal(id, reply.Id);
        Assert.Equal("cancelled", reply.Code);
        Assert.Null(reply.Pipe);
    }

    [Fact]
    public async Task MissingCredentialIsIdentifiedBeforeOpeningTheUploadPipe()
    {
        var reference = new AppSecretReference(AppSecretSource.EnvironmentVariable, "XRMTOOLS_TEST_" + Guid.NewGuid().ToString("N"));
        var profile = new EnvironmentProfile(Fakes.Profile.Name, Fakes.Profile.OrganizationUrl,
            new(AppCredentialKind.ClientSecret, Guid.NewGuid(), Guid.NewGuid(), "DEV", reference));
        await using var backend = await BackendHarness.CreateAsync(profile, (_, _) => throw new InvalidOperationException("Unexpected HTTP request."),
            TestContext.Current.CancellationToken, timeout: TimeSpan.FromSeconds(10));
        var result = await backend.CallAsync(new()
        {
            Operation = "http.send", Environment = profile.Name, Method = "POST", Path = Accounts, Upload = true
        });
        Assert.Equal("error", result.Kind);
        Assert.Equal("missingCredential", result.Code);
        Assert.Equal(profile.Name, result.Environment);
        Assert.Equal(reference, result.CredentialReference);
    }

    [Fact]
    public async Task VsixImportPreservesConflictAndDoesNotReimportDeletedProfiles()
    {
        await using var backend = await CreateHarnessAsync((_, _) => throw new InvalidOperationException());
        var original = new EnvironmentProfile(Fakes.Profile.Name, new Uri("https://legacy.crm.dynamics.com"));
        var source = Guid.NewGuid().ToString("N");
        var request = new BackendRequest { Operation = "profiles.importVsix", ImportSource = source, Profiles = [original], Current = original.Name };
        var imported = await backend.CallAsync(request);
        Assert.Equal("complete", imported.Kind);
        var catalog = imported.Catalog!;
        Assert.Contains(source, catalog.VsixImports!);
        Assert.Equal("Dev VS", catalog.Current);
        Assert.Equal("Dev → Dev VS", Assert.Single(imported.RenamedProfiles!));
        Assert.Equal([Fakes.Profile.OrganizationUrl, original.OrganizationUrl], catalog.Profiles.Select(p => p.OrganizationUrl));
        await backend.CallAsync(new() { Operation = "profiles.save", Revision = catalog.Revision, Profiles = [Fakes.Profile] });
        var retried = await backend.CallAsync(request);
        Assert.Contains(source, retried.Catalog!.VsixImports!);
        Assert.Empty(retried.RenamedProfiles!);
        Assert.Equal(Fakes.Profile, Assert.Single(retried.Catalog.Profiles));
    }

    [Fact]
    public async Task ReportsIdentityWithoutATokenAndRejectsRequestsBoundToADifferentIdentity()
    {
        var sends = 0;
        await using var backend = await CreateHarnessAsync((request, _) =>
        {
            sends++;
            Assert.Equal("Bearer offline-token", request.Headers.Authorization?.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        });
        var identity = await backend.CallAsync(new() { Operation = "auth.identity", Environment = "Dev" });
        Assert.Equal("complete", identity.Kind);
        Assert.Equal("user:offline", identity.Principal);
        Assert.DoesNotContain("offline-token", System.Text.Json.JsonSerializer.Serialize(identity, BackendJson.Default.BackendEvent));

        var rejected = await backend.CallAsync(new()
        {
            Operation = "http.send", Environment = "Dev", Method = "PATCH", Path = Accounts, ExpectedPrincipal = "other"
        });
        Assert.Equal("connection", rejected.Code);
        Assert.Contains("identity changed", rejected.Message);
        Assert.Equal(0, sends);

        await backend.SendAsync(new()
        {
            Id = Guid.NewGuid(), Operation = "http.send", Environment = "Dev", Method = "PATCH", Path = Accounts,
            ExpectedPrincipal = identity.Principal
        });
        Assert.Equal(204, (await backend.ReceiveAsync()).Status);
        Assert.Equal("complete", (await backend.ReceiveAsync()).Kind);
        Assert.Equal(1, sends);
        Assert.Equal(1, backend.Authentication.Acquisitions);
    }

    [Fact]
    public async Task StaleOrganizationUrlIsRejectedBeforeAuthentication()
    {
        await using var backend = await CreateHarnessAsync((_, _) => throw new InvalidOperationException("Unexpected Web API request."));
        var rejected = await backend.CallAsync(new()
        {
            Operation = "http.send", Environment = "Dev", Method = "PATCH", Path = Accounts,
            OrganizationUrl = "https://other.crm.dynamics.com", Upload = true
        });
        Assert.Equal("configuration", rejected.Code);
        Assert.Contains("URL changed", rejected.Message);
        Assert.Equal(0, backend.Authentication.Acquisitions);
    }

    [Fact]
    public async Task CatalogUsesFirstUrlMatchAndRenameUpdatesCurrentWithoutAlias()
    {
        await using var backend = await CreateHarnessAsync((_, _) => throw new InvalidOperationException());
        var later = new EnvironmentProfile("Alpha", Fakes.Profile.OrganizationUrl);
        var result = await backend.CallAsync(new() { Operation = "profiles.import", Profiles = [Fakes.Profile, later], Current = "dev" });
        Assert.Equal("complete", result.Kind);
        var lookup = await backend.CallAsync(new() { Operation = "profiles.resolveUrl", OrganizationUrl = later.OrganizationUrl.AbsoluteUri });
        Assert.Equal(Fakes.Profile, lookup.Profile);
        var before = (await backend.CallAsync(new() { Operation = "profiles.list" })).Catalog!;
        Assert.Equal("complete", (await backend.CallAsync(new()
        {
            Operation = "profiles.import", Profiles = [Fakes.Profile, later], Current = "dev"
        })).Kind);
        Assert.Equal(before.Revision, (await backend.CallAsync(new() { Operation = "profiles.list" })).Catalog?.Revision);
        Assert.Equal("Dev", before.Current);

        Assert.Equal("complete", (await backend.CallAsync(new()
        {
            Operation = "profiles.rename", Environment = "DEV", NewName = "Renamed profile"
        })).Kind);
        lookup = await backend.CallAsync(new() { Operation = "profiles.resolveUrl", OrganizationUrl = later.OrganizationUrl.AbsoluteUri });
        Assert.Equal("Renamed profile", lookup.Profile?.Name);
        var after = (await backend.CallAsync(new() { Operation = "profiles.list" })).Catalog!;
        Assert.Equal("Renamed profile", after.Current);
        Assert.DoesNotContain(after.Profiles, item => item.Name == "Dev");

        var stale = await backend.CallAsync(new() { Operation = "profiles.save", Profiles = [later], Revision = before.Revision });
        Assert.Equal("configuration", stale.Code);
        Assert.Equal(2, (await backend.CallAsync(new() { Operation = "profiles.list" })).Catalog?.Profiles.Length);
        var saved = await backend.CallAsync(new() { Operation = "profiles.save", Profiles = [later], Current = "Alpha", Revision = after.Revision });
        Assert.Equal("complete", saved.Kind);
        Assert.Equal(later, Assert.Single((await backend.CallAsync(new() { Operation = "profiles.list" })).Catalog!.Profiles));
    }

    [Fact]
    public async Task DraftTestDoesNotPersistAndOwnerIsForwardedForSignIn()
    {
        await using var backend = await CreateHarnessAsync((_, _) => throw new InvalidOperationException());
        var draft = new EnvironmentProfile("Unsaved", Fakes.Profile.OrganizationUrl);
        var tested = await backend.CallAsync(new() { Operation = "profiles.test", Profile = draft, SignInMethod = "wam", OwnerWindow = 42 });
        Assert.Equal(Fakes.Identity, tested.Identity);
        Assert.Equal((draft, InteractiveSignInMethod.Wam, (nint)42), backend.LastDraft);
        Assert.Null(await backend.Profiles.FindAsync(draft.Name, TestContext.Current.CancellationToken));

        var signedIn = await backend.CallAsync(new() { Operation = "auth.signIn", Environment = "Dev", SignInMethod = "wam", OwnerWindow = 43 });
        Assert.Equal("complete", signedIn.Kind);
        Assert.Equal((InteractiveSignInMethod.Wam, (nint)43), backend.Authentication.LastSignIn);
    }

    [Fact]
    public async Task DismissedSignInReturnsCancellationWithoutACallerCancellation()
    {
        await using var backend = await BackendHarness.CreateAsync(Fakes.Profile, (_, _) => throw new InvalidOperationException(),
            TestContext.Current.CancellationToken, () => throw new SignInCancelledException(), TimeSpan.FromSeconds(45));
        var reply = await backend.CallAsync(new() { Operation = "profiles.test", Profile = Fakes.Profile, SignInMethod = "wam" });
        Assert.Equal("error", reply.Kind);
        Assert.Equal("cancelled", reply.Code);
    }

    [Fact]
    public async Task StreamsBinaryUploadAndDownloadAndReusesWarmToken()
    {
        var payload = new byte[3 * 1024 * 1024];
        new Random(923).NextBytes(payload);
        var calls = 0;
        await using var backend = await CreateHarnessAsync(async (request, token) =>
        {
            Assert.Equal("Bearer offline-token", request.Headers.Authorization?.ToString());
            Assert.Equal("https://contoso.crm.dynamics.com" + Accounts, request.RequestUri!.AbsoluteUri);
            if (request.Method == HttpMethod.Post)
            {
                Assert.Equal("application/octet-stream", request.Content!.Headers.ContentType?.MediaType);
                Assert.Equal(payload, await request.Content.ReadAsByteArrayAsync(token));
            }
            calls++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(payload, writable: false)) };
        });

        using var input = new MemoryStream(payload, writable: false);
        using var downloaded = new MemoryStream();
        var post = await backend.TransferAsync(HttpMethod.Post, Accounts, input, downloaded, "application/octet-stream");
        Assert.Equal(200, post);
        Assert.Equal(payload, downloaded.ToArray());
        Assert.Equal(200, await backend.TransferAsync(HttpMethod.Get, Accounts, null, Stream.Null));
        Assert.Equal(2, calls);
        Assert.Equal(1, backend.Authentication.Acquisitions);
    }

    [Fact]
    public async Task BatchRelaysMultipartAndKeepsIndividualStatusLines()
    {
        using var get = new HttpRequestMessage(HttpMethod.Get, Accounts);
        using var write = new HttpRequestMessage(HttpMethod.Patch, Accounts + "(abc)") { Content = new StringContent("{\"name\":\"example\"}") };
        using var batch = new DataverseBatchContent(Fakes.Profile,
            [new DataverseBatchOperation(get), new DataverseChangeSet([new(write, "1")])]);
        using var upload = new MemoryStream();
        await batch.CopyToAsync(upload, TestContext.Current.CancellationToken);
        upload.Position = 0;
        const string response = "--result\r\nContent-Type: application/http\r\n\r\nHTTP/1.1 400 Bad Request\r\n\r\n--result--\r\n";
        await using var backend = await CreateHarnessAsync(async (request, token) =>
        {
            Assert.EndsWith("/$batch", request.RequestUri!.AbsolutePath);
            var mime = request.Content!.Headers.ContentType;
            Assert.Equal(batch.Headers.ContentType?.ToString(), mime?.ToString());
            var text = await request.Content.ReadAsStringAsync(token);
            Assert.Contains("GET https://contoso.crm.dynamics.com" + Accounts + " HTTP/1.1\r\n\r\n\r\n--batch_", text);
            Assert.Contains("Content-ID: 1\r\n", text);
            Assert.Contains("{\"name\":\"example\"}", text);
            var content = new StringContent(response);
            content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse("multipart/mixed; boundary=result");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        using var downloaded = new MemoryStream();
        Assert.Equal(200, await backend.TransferAsync(HttpMethod.Post, DataverseWebApi.ApiRoot + "$batch", upload, downloaded,
            batch.Headers.ContentType!.ToString()));
        Assert.Equal(response, System.Text.Encoding.UTF8.GetString(downloaded.ToArray()));
    }

    [Fact]
    public async Task CancellingARequestKeepsTheBackendAvailable()
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var backend = await CreateHarnessAsync(async (_, token) =>
        {
            reached.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        });
        var id = Guid.NewGuid();
        await backend.SendAsync(new() { Id = id, Operation = "http.send", Environment = "Dev", Method = "GET", Path = Accounts });
        await reached.Task.WaitAsync(TestContext.Current.CancellationToken);
        await backend.SendAsync(new() { Id = id, Operation = "cancel" });
        Assert.Equal("cancelled", (await backend.ReceiveAsync()).Code);
        Assert.Equal(1, (await backend.CallAsync(new() { Operation = "hello" })).Version);
    }

    [Theory]
    [InlineData("https://other.example/api/data/v9.2/accounts", null)]
    [InlineData("/api/data/v9.2/../../foo", null)]
    [InlineData(Accounts, "Authorization")]
    [InlineData(Accounts, "Host")]
    public async Task RejectsUnscopedRequestsBeforeAuthentication(string path, string? header)
    {
        await using var backend = await CreateHarnessAsync((_, _) => throw new InvalidOperationException("Network must not be reached."));
        var result = await backend.CallAsync(new()
        {
            Operation = "http.send", Environment = "Dev", Method = "GET", Path = path,
            Headers = header is null ? null : new() { [header] = ["invalid"] }
        });
        Assert.Equal("configuration", result.Code);
        Assert.Equal(0, backend.Authentication.Acquisitions);
    }

    private static Task<BackendHarness> CreateHarnessAsync(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        BackendHarness.CreateAsync(Fakes.Profile, send, TestContext.Current.CancellationToken, () => Fakes.Identity, TimeSpan.FromSeconds(45));
}
