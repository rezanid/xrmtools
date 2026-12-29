using System.Net;
using XrmTools.Connections;

namespace XrmTools.Cli.Tests;

public sealed class TenantDiscoveryTests
{
    private const string Tenant = "11111111-1111-1111-1111-111111111111";
    private static readonly Guid ClientId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    [Fact]
    public async Task RenameKeepsOnlyTheOriginalProfilesSignInAndRecreationCannotRecoverIt()
    {
        using var data = new TemporaryDirectory();
        var token = TestContext.Current.CancellationToken;
        var authPath = Path.Combine(data.Path, "auth");
        using var revisions = new AuthenticationRevisionStore(Path.Combine(data.Path, "revisions"));
        var store = new FileEnvironmentProfileStore(Path.Combine(data.Path, "profiles"), revisions, authPath);
        var dev = await store.AddAsync(Fakes.Profile, token);
        var other = await store.AddAsync(Fakes.Other, token);
        var requests = 0;
        using var http = new HttpClient(new StubHttpHandler((_, _) =>
        {
            requests++;
            return Task.FromResult(Redirect($"https://login.microsoftonline.com/{Tenant}/oauth2/authorize"));
        }));
        var fake = new FakeAuthentication();
        var discovery = new TenantDiscoveringAuthentication(http, authPath, ClientId, _ => fake);
        await discovery.SignInAsync(dev, InteractiveSignInMethod.Browser, _ => Task.CompletedTask, token);
        var msal = new MsalEnvironmentAuthentication(new(ClientId, Guid.Parse(Tenant)), authPath);
        var key = msal.CacheKey(dev);
        var wam = Path.Combine(authPath, key + ".wam-account");
        var cache = Path.Combine(authPath, key + ".msal");
        var otherCache = Path.Combine(authPath, msal.CacheKey(other) + ".msal");
        var unrelated = Path.Combine(authPath, key + ".pfx");
        foreach (var path in new[] { wam, cache, otherCache, unrelated })
            await File.WriteAllTextAsync(path, "isolated fixture", token);

        await store.RenameAsync("dev", "Renamed Dev", token);
        var renamed = (await store.FindAsync("Renamed Dev", token))!;
        Assert.Equal(dev.Id, renamed.Id);
        Assert.Equal(renamed.Name, await store.GetCurrentNameAsync(token));
        Assert.Equal(key, msal.CacheKey(renamed));
        Assert.Same(revisions.ForProfile(dev), revisions.ForProfile(renamed));
        Assert.True(File.Exists(wam));
        Assert.True(File.Exists(cache));
        Assert.Equal("test-access-token", await discovery.GetAccessTokenAsync(renamed, token));
        await Assert.ThrowsAsync<SignInRequiredException>(() => discovery.GetAccessTokenAsync(other, token));

        await store.RemoveAsync(renamed, token);
        Assert.False(File.Exists(wam));
        Assert.False(File.Exists(cache));
        Assert.True(File.Exists(otherCache));
        Assert.True(File.Exists(unrelated));
        Assert.Empty(Directory.EnumerateFiles(authPath, "*.tenant"));
        var recreated = await store.AddAsync(renamed, token);
        Assert.NotEqual(renamed.Id, recreated.Id);
        Assert.NotEqual(key, msal.CacheKey(recreated));
        Assert.NotSame(revisions.ForProfile(renamed), revisions.ForProfile(recreated));
        await Assert.ThrowsAsync<SignInRequiredException>(() => discovery.GetAccessTokenAsync(recreated, token));
        Assert.Null(await store.GetCurrentNameAsync(token));
        Assert.Equal(1, requests);
        Assert.Equal(1, fake.InteractiveCalls);
        Assert.Equal(1, fake.SilentCalls);
    }

    [Fact]
    public async Task LoginRemembersTheDiscoveredTenantForSilentAuthentication()
    {
        using var data = new TemporaryDirectory();
        using var http = new HttpClient(new StubHttpHandler((request, _) =>
        {
            Assert.Equal(Fakes.Profile.OrganizationUrl, request.RequestUri);
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Headers.Authorization);
            return Task.FromResult(Redirect($"https://login.microsoftonline.com/{Tenant}/oauth2/authorize"));
        }));
        var cancellation = TestContext.Current.CancellationToken;
        var authentication = new FakeAuthentication();
        IEnvironmentAuthentication Create(Guid tenant)
        {
            Assert.Equal(Guid.Parse(Tenant), tenant);
            return authentication;
        }

        await new TenantDiscoveringAuthentication(http, data.Path, ClientId, Create)
            .SignInAsync(Fakes.Profile, InteractiveSignInMethod.Browser, _ => Task.CompletedTask, cancellation);

        using var offline = new HttpClient(new StubHttpHandler((_, _) => throw new InvalidOperationException("Unexpected HTTP call.")));
        var reopened = new TenantDiscoveringAuthentication(offline, data.Path, ClientId, Create);
        Assert.Equal("test-access-token", await reopened.GetAccessTokenAsync(Fakes.Profile, cancellation));
        Assert.Equal(1, authentication.InteractiveCalls);
        Assert.Equal(1, authentication.SilentCalls);

        var other = new EnvironmentProfile("Other", Fakes.Profile.OrganizationUrl);
        await Assert.ThrowsAsync<SignInRequiredException>(() => reopened.GetAccessTokenAsync(other, cancellation));
    }

    [Theory]
    [InlineData(HttpStatusCode.GatewayTimeout, "Timeout")]
    [InlineData(HttpStatusCode.Unauthorized, "TenantDiscovery")]
    public async Task DiscoveryFailurePreservesSafeHeadersWithoutClaimingATokenWasRejected(HttpStatusCode status, string kind)
    {
        var correlationId = Guid.NewGuid();
        var requests = 0;
        using var http = new HttpClient(new StubHttpHandler((request, _) =>
        {
            requests++;
            Assert.Null(request.Headers.Authorization);
            var response = new HttpResponseMessage(status) { Content = new StringContent("sensitive") };
            response.Headers.Add("REQ_ID", correlationId.ToString());
            return Task.FromResult(response);
        }));
        var error = await Assert.ThrowsAsync<AuthenticationFailureException>(() =>
            TenantDiscoveringAuthentication.DiscoverAsync(http, Fakes.Profile.OrganizationUrl, TestContext.Current.CancellationToken));
        Assert.Equal(1, requests);
        Assert.Equal(kind, error.Kind.ToString());
        Assert.Equal(correlationId, error.Provider?.CorrelationId);
        Assert.Equal((int)status, error.Provider?.HttpStatus);
        Assert.DoesNotContain("sensitive", error.ToString());
    }

    [Theory]
    [InlineData("https://example.com/11111111-1111-1111-1111-111111111111/oauth2/authorize")]
    [InlineData("https://login.microsoftonline.com/organizations/oauth2/authorize")]
    [InlineData("http://login.microsoftonline.com/11111111-1111-1111-1111-111111111111/oauth2/authorize")]
    [InlineData("/11111111-1111-1111-1111-111111111111/oauth2/authorize")]
    public async Task RejectsUntrustedOrNonTenantRedirects(string location)
    {
        using var data = new TemporaryDirectory();
        using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(Redirect(location))));
        var authentication = new TenantDiscoveringAuthentication(http, data.Path, ClientId,
            _ => throw new InvalidOperationException("Unexpected authentication call."));
        var failure = await Assert.ThrowsAsync<AuthenticationFailureException>(() => authentication.SignInAsync(
            Fakes.Profile, InteractiveSignInMethod.Browser, _ => Task.CompletedTask, TestContext.Current.CancellationToken));
        Assert.Equal(AuthenticationFailureKind.TenantDiscovery, failure.Kind);
        Assert.Contains("XRMTOOLS_TENANT_ID", failure.Message);
        Assert.Empty(Directory.GetFiles(data.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FollowsOnlyBoundedSameOriginRedirects(bool loop)
    {
        using var data = new TemporaryDirectory();
        var calls = 0;
        using var http = new HttpClient(new StubHttpHandler((request, _) =>
        {
            Assert.Equal(Fakes.Profile.OrganizationUrl.Host, request.RequestUri!.Host);
            Assert.Null(request.Headers.Authorization);
            calls++;
            if (calls == 1 || loop)
                return Task.FromResult(Redirect("/appportal/sg/notification.aspx"));
            Assert.Equal("/appportal/sg/notification.aspx", request.RequestUri.AbsolutePath);
            return Task.FromResult(Redirect($"https://login.microsoftonline.com/{Tenant}/oauth2/authorize"));
        }));
        var fake = new FakeAuthentication();
        var authentication = new TenantDiscoveringAuthentication(http, data.Path, ClientId, tenant =>
        {
            Assert.Equal(Guid.Parse(Tenant), tenant);
            return fake;
        });
        var token = TestContext.Current.CancellationToken;
        Task SignIn() => authentication.SignInAsync(Fakes.Profile, InteractiveSignInMethod.Browser,
            _ => Task.CompletedTask, token);

        if (loop)
        {
            var error = await Assert.ThrowsAsync<AuthenticationFailureException>(SignIn);
            Assert.Equal(AuthenticationFailureKind.TenantDiscovery, error.Kind);
            Assert.Contains("redirect limit", error.Message);
            Assert.Equal(4, calls);
            Assert.Equal(0, fake.InteractiveCalls);
        }
        else
        {
            await SignIn();
            Assert.Equal(2, calls);
            Assert.Equal(1, fake.InteractiveCalls);
        }
    }

    private static HttpResponseMessage Redirect(string location) => new(HttpStatusCode.Found)
    {
        Headers = { Location = new Uri(location, UriKind.RelativeOrAbsolute) }
    };
}
