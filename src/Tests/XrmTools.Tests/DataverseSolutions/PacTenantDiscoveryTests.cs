namespace XrmTools.Tests.DataverseSolutions;

using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using XrmTools.Authentication;

public class PacTenantDiscoveryTests
{
    [Fact]
    public async Task DiscoversTenantFromTheOrganizationRedirectWithoutFollowingIt()
    {
        var parameters = new AuthenticationParameters { Resource = "https://org.crm.dynamics.com" };
        using var client = new HttpClient(new RedirectHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(new Uri(parameters.Resource), request.RequestUri);
            Assert.Null(request.Headers.Authorization);
            return new HttpResponseMessage(HttpStatusCode.Found)
            {
                Headers = { Location = new Uri("https://login.microsoftonline.com/tenant-id/oauth2/authorize") }
            };
        }));

        var result = await AuthenticationParameterResolver.EnsureTenantAsync(parameters, client, TestContext.Current.CancellationToken);

        Assert.Equal("tenant-id", result.Tenant);
        Assert.Equal("https://login.microsoftonline.com/tenant-id", result.Authority);
    }

    [Fact]
    public async Task ExplicitTenantSkipsDiscovery()
    {
        var parameters = new AuthenticationParameters { Tenant = "configured" };
        using var client = new HttpClient(new RedirectHandler(_ => throw new InvalidOperationException("Unexpected HTTP request.")));

        Assert.Same(parameters,
            await AuthenticationParameterResolver.EnsureTenantAsync(parameters, client, TestContext.Current.CancellationToken));
    }

    private sealed class RedirectHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
