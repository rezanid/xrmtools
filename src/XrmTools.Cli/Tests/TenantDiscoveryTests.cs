using System.Net;
using XrmTools.Connections;

namespace XrmTools.Cli.Tests;

public sealed class TenantDiscoveryTests
{
    private const string Tenant = "11111111-1111-1111-1111-111111111111";
    private static readonly Guid ClientId = Guid.Parse("22222222-2222-2222-2222-222222222222");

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
