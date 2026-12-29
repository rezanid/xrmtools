using System.Net;
using XrmTools.Connections;

namespace XrmTools.Cli.Tests;

public sealed class ConnectionTests
{
    [Theory]
    [InlineData("HTTPS://Contoso.CRM4.DYNAMICS.COM:443/", "https://contoso.crm4.dynamics.com/")]
    [InlineData("https://contoso.api.crm.dynamics.com", "https://contoso.api.crm.dynamics.com/")]
    public void NormalizesOrganizationRoot(string value, string expected) =>
        Assert.Equal(expected, EnvironmentProfile.ParseOrganizationUrl(value).AbsoluteUri);

    [Theory]
    [InlineData("http://contoso.crm.dynamics.com")]
    [InlineData("https://contoso.crm.dynamics.com/api/data/v9.2")]
    [InlineData("https://contoso.crm.dynamics.com/..")]
    [InlineData("https://contoso.crm.dynamics.com?")]
    [InlineData("https://contoso.crm.dynamics.com/#")]
    [InlineData("https://user@contoso.crm.dynamics.com")]
    [InlineData("https://contoso.crm.dynamics.com:1234")]
    [InlineData("https://127.0.0.1")]
    [InlineData("https://localhost")]
    [InlineData("https://contoso..dynamics.com")]
    [InlineData("https://contoso.crm.dynamics.com\\")]
    public void RejectsInvalidOrganizationRoots(string value) =>
        Assert.Throws<ConnectionConfigurationException>(() => EnvironmentProfile.ParseOrganizationUrl(value));

    [Fact]
    public async Task ProfilePersistenceIsCaseInsensitiveAndIsolated()
    {
        using var temp = new TemporaryDirectory();
        var store = new FileEnvironmentProfileStore(Path.Combine(temp.Path, "first"));
        var other = new FileEnvironmentProfileStore(Path.Combine(temp.Path, "second"));

        Assert.Empty(await store.ListAsync(TestContext.Current.CancellationToken));
        await other.AddAsync(new EnvironmentProfile("Dev", new Uri("https://other.crm.dynamics.com")), TestContext.Current.CancellationToken);
        var saved = await store.AddAsync(Fakes.Profile, TestContext.Current.CancellationToken);
        var reopened = new FileEnvironmentProfileStore(Path.Combine(temp.Path, "first"));
        Assert.Equal(saved, await reopened.FindAsync("dEv", TestContext.Current.CancellationToken));
        Assert.Equal(saved, Assert.Single(await reopened.ListAsync(TestContext.Current.CancellationToken)));
        await Assert.ThrowsAnyAsync<ConnectionConfigurationException>(() =>
            reopened.AddAsync(new EnvironmentProfile("dev", new Uri("https://other.crm.dynamics.com")), TestContext.Current.CancellationToken));
        Assert.Equal(saved, await reopened.FindAsync("DEV", TestContext.Current.CancellationToken));
        Assert.Equal("other.crm.dynamics.com", Assert.Single(await other.ListAsync(TestContext.Current.CancellationToken)).OrganizationUrl.Host);
    }

    [Fact]
    public async Task ConcurrentAddsPublishOneCompleteProfile()
    {
        using var temp = new TemporaryDirectory();
        var first = new FileEnvironmentProfileStore(temp.Path);
        var second = new FileEnvironmentProfileStore(temp.Path);

        var results = await Task.WhenAll(AddAsync(first), AddAsync(second));
        Assert.Equal(1, results.Count(result => result));
        Assert.Equivalent(Fakes.Profile, Assert.Single(await first.ListAsync(TestContext.Current.CancellationToken)));
        Assert.Single(Directory.GetFiles(temp.Path, "catalog.json"));

        static async Task<bool> AddAsync(IEnvironmentProfileStore store)
        {
            try
            {
                await store.AddAsync(Fakes.Profile, TestContext.Current.CancellationToken);
                return true;
            }
            catch (ConnectionConfigurationException) { return false; }
        }
    }

    [Fact]
    public async Task CorruptedProfileIsAConfigurationError()
    {
        using var temp = new TemporaryDirectory();
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "profile-dev.json"), "{", TestContext.Current.CancellationToken);
        var store = new FileEnvironmentProfileStore(temp.Path);
        await Assert.ThrowsAsync<ConnectionConfigurationException>(() => store.FindAsync("dev", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReadsLegacyFilesAndPreservesCurrentOnFirstCatalogWrite()
    {
        using var temp = new TemporaryDirectory();
        var token = TestContext.Current.CancellationToken;
        var legacy = Path.Combine(temp.Path, "profile-dev.json");
        await File.WriteAllTextAsync(legacy, """{"Name":"Dev","OrganizationUrl":"https://contoso.crm.dynamics.com"}""", token);
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "current"), "DEV", token);
        var store = new FileEnvironmentProfileStore(temp.Path);
        Assert.Equal("Dev", (await store.ReadCatalogAsync(token)).Current);

        await store.AddAsync(new EnvironmentProfile("QA", Fakes.Profile.OrganizationUrl), token);
        var reopened = new FileEnvironmentProfileStore(temp.Path);
        Assert.Equal("Dev", (await reopened.ReadCatalogAsync(token)).Current);
        Assert.True(File.Exists(legacy));
        await reopened.RemoveAsync((await reopened.FindAsync("Dev", token))!, token);
        Assert.Null(await reopened.FindAsync("Dev", token));
        Assert.Null(await reopened.GetCurrentNameAsync(token));
    }

    [Fact]
    public async Task MigrationReplacesCatalogWithoutDisruptingAnOpenReader()
    {
        using var home = new TemporaryDirectory();
        var token = TestContext.Current.CancellationToken;
        var path = Path.Combine(home.Path, "catalog.json");
        const string legacy = """
            {"Revision":"12345678-1234-1234-1234-123456789012","Profiles":[{"Name":"Dev","OrganizationUrl":"https://dev.crm.dynamics.com/"}]}
            """;
        await File.WriteAllTextAsync(path, legacy, token);
        using var reader = new StreamReader(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete));
        var store = new FileEnvironmentProfileStore(home.Path);
        var migrated = await store.ReadCatalogAsync(token);
        Assert.Null(migrated.Current);
        Assert.Equal(legacy, await reader.ReadToEndAsync(token));
        Assert.Equal(Assert.Single(migrated.Profiles), await store.FindAsync("dev", token));
    }

    [Fact]
    public async Task CancelledMigrationLeavesOriginalIntactAndRetryInvalidatesOldReaders()
    {
        using var home = new TemporaryDirectory();
        var token = TestContext.Current.CancellationToken;
        var path = Path.Combine(home.Path, "catalog.json");
        const string legacy = """
            {"Revision":"12345678-1234-1234-1234-123456789012","Current":"Dev",
             "Profiles":[{"Name":"Dev","OrganizationUrl":"https://contoso.crm.dynamics.com/"}]}
            """;
        await File.WriteAllTextAsync(path, legacy, token);
        using var revisions = new AuthenticationRevisionStore(Path.Combine(home.Path, "revisions"));
        var store = new FileEnvironmentProfileStore(home.Path, revisions);
        using var old = revisions.OpenLegacyRevision("dev", token);
        using (await old.BeginChangeAsync(token))
        {
            using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token);
            var pending = store.ReadCatalogAsync(cancelled.Token);
            cancelled.CancelAfter(100);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            Assert.Equal(legacy, await File.ReadAllTextAsync(path, token));
        }
        var before = old.Value;
        var migrated = await store.ReadCatalogAsync(token);
        Assert.Equal(before + 2, old.Value);
        Assert.Equal("Dev", migrated.Current);
        Assert.Equal(migrated.Revision, (await store.ReadCatalogAsync(token)).Revision);
        Assert.Equal(0, revisions.ForProfile(Assert.Single(migrated.Profiles)).Value);
    }

    [Theory]
    [InlineData("""{"Version":3,"Revision":"11111111-2222-3333-4444-555555555555","Profiles":[]}""")]
    [InlineData("""{"Revision":"11111111-2222-3333-4444-555555555555","Profiles":[{"Name":"Dev","OrganizationUrl":"https://dev.example.com"},{"Name":"DEV","OrganizationUrl":"https://qa.example.com"}]}""")]
    [InlineData("""{"Revision":"11111111-2222-3333-4444-555555555555","Profiles":[],"Current":"Dev"}""")]
    [InlineData("""{"Version":2,"Revision":"11111111-2222-3333-4444-555555555555","Entries":[{"Id":"11111111-2222-3333-4444-555555555555","Configuration":{"Name":"Dev","OrganizationUrl":"https://dev.example.com"}}]}""")]
    [InlineData("""{"Version":2,"Revision":"11111111-2222-3333-4444-555555555555","Entries":[],"CurrentId":"22222222-3333-4444-5555-666666666666"}""")]
    [InlineData("""{"Version":2,"Revision":"11111111-2222-3333-4444-555555555555","Entries":[{"Id":"11111111-2222-3333-4444-555555555555","Generation":0,"Configuration":{"Name":"Dev","OrganizationUrl":"https://dev.example.com"}},{"Id":"11111111-2222-3333-4444-555555555555","Generation":0,"Configuration":{"Name":"QA","OrganizationUrl":"https://qa.example.com"}}]}""")]
    public async Task InvalidCatalogIsNeverReplacedOrReconstructedFromLegacyFiles(string invalid)
    {
        using var home = new TemporaryDirectory();
        var token = TestContext.Current.CancellationToken;
        var path = Path.Combine(home.Path, "catalog.json");
        await File.WriteAllTextAsync(path, invalid, token);
        await File.WriteAllTextAsync(Path.Combine(home.Path, "profile-dev.json"),
            """{"Name":"Dev","OrganizationUrl":"https://dev.example.com"}""", token);
        var store = new FileEnvironmentProfileStore(home.Path);
        await Assert.ThrowsAsync<ConnectionConfigurationException>(() => store.ReadCatalogAsync(token));
        await Assert.ThrowsAsync<ConnectionConfigurationException>(() => store.AddAsync(Fakes.Other, token));
        Assert.Equal(invalid, await File.ReadAllTextAsync(path, token));
    }

    [Fact]
    public async Task WhoAmISendsAuthenticatedGetAndReadsIds()
    {
        var authentication = new FakeAuthentication();
        using var http = new HttpClient(new StubHttpHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://contoso.crm.dynamics.com/api/data/v9.2/WhoAmI", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("test-access-token", request.Headers.Authorization?.Parameter);
            Assert.Equal("4.0", Assert.Single(request.Headers.GetValues("OData-Version")));
            Assert.Equal("4.0", Assert.Single(request.Headers.GetValues("OData-MaxVersion")));
            Assert.Equal("application/json", Assert.Single(request.Headers.Accept).MediaType);
            Assert.Null(request.Content);
            return Task.FromResult(Fakes.SuccessResponse());
        }));

        Assert.Equal(Fakes.Identity, await new DataverseClient(http, authentication).WhoAmIAsync(Fakes.Profile, TestContext.Current.CancellationToken));
        Assert.Equal(1, authentication.SilentCalls);
        Assert.Equal(0, authentication.InteractiveCalls);
    }

    [Fact]
    public async Task AuthenticationFailurePreventsHttpRequest()
    {
        var authentication = new FakeAuthentication { Failure = new SignInRequiredException() };
        using var http = new HttpClient(new StubHttpHandler((_, _) => throw new InvalidOperationException("Unexpected HTTP call.")));
        await Assert.ThrowsAsync<SignInRequiredException>(() =>
            new DataverseClient(http, authentication).WhoAmIAsync(Fakes.Profile, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("""{"error":{"code":"0x8004a104","message":"internal Dataverse detail"}}""", "environment is disabled")]
    [InlineData("""{"error":{"code":"0x12345678","message":"internal Dataverse detail"}}""", "HTTP 404")]
    [InlineData("malformed", "HTTP 404")]
    public async Task WhoAmIDistinguishesDisabledEnvironmentFromOtherNotFoundErrors(string body, string expectedMessage)
    {
        using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") })));
        var client = new DataverseClient(http, new FakeAuthentication());
        var error = await Assert.ThrowsAnyAsync<ConnectionException>(() =>
            client.WhoAmIAsync(Fakes.Profile, TestContext.Current.CancellationToken));
        Assert.Contains(expectedMessage, error.Message);
        Assert.DoesNotContain("internal Dataverse detail", error.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "", typeof(DataverseResponseException))]
    [InlineData(HttpStatusCode.Forbidden, "server private details", typeof(ConnectionException))]
    [InlineData(HttpStatusCode.Found, "redirect details", typeof(ConnectionException))]
    [InlineData(HttpStatusCode.OK, "malformed", typeof(ConnectionException))]
    [InlineData(HttpStatusCode.OK, "{}", typeof(ConnectionException))]
    [InlineData(HttpStatusCode.OK, "null", typeof(ConnectionException))]
    [InlineData(HttpStatusCode.OK, "{\"UserId\":\"invalid\"}", typeof(ConnectionException))]
    public async Task HandlesUnsuccessfulResponses(HttpStatusCode status, string body, Type errorType)
    {
        using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(status) { Content = new StringContent(body) })));
        var error = await Assert.ThrowsAnyAsync<ConnectionException>(
            () => new DataverseClient(http, new FakeAuthentication()).WhoAmIAsync(Fakes.Profile, TestContext.Current.CancellationToken));
        Assert.IsAssignableFrom(errorType, error);
        if (body.Length != 0)
            Assert.DoesNotContain(body, error.Message);
    }

    [Fact]
    public async Task CancelsInFlightRequest()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new StubHttpHandler(async (_, token) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException();
        }));
        var pending = new DataverseClient(http, new FakeAuthentication()).WhoAmIAsync(Fakes.Profile, cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public async Task CancelledProfileAddPublishesNothing()
    {
        using var temp = new TemporaryDirectory();
        var store = new FileEnvironmentProfileStore(temp.Path);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.AddAsync(Fakes.Profile, new CancellationToken(true)));
        Assert.Empty(await store.ListAsync(TestContext.Current.CancellationToken));
    }
}
