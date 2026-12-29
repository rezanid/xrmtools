using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using XrmTools.Connections;

namespace XrmTools.Cli.Tests;

public sealed class AppTokenTests
{
    private static readonly Guid ClientId = new("11111111-2222-3333-4444-555555555555");
    private static readonly Guid TenantId = new("22222222-3333-4444-5555-666666666666");
    private const string Secret = "sample+client&secret";
    private const string Assertion = "sample.oidc.assertion";

    [Theory]
    [InlineData(AppSecretSource.WindowsCredentialManager)]
    [InlineData(AppSecretSource.EnvironmentVariable)]
    public async Task StoresAndResolvesClientSecretReferencesWithoutPersistingTheValue(AppSecretSource source)
    {
        var reference = new AppSecretReference(source, "existing xrmtools secret");
        var app = new AppAuthenticationProfile(AppCredentialKind.ClientSecret, ClientId, TenantId, "DEV", reference);
        var profile = new EnvironmentProfile(Fakes.Profile.Name, Fakes.Profile.OrganizationUrl, app);
        using var temp = new TemporaryDirectory();
        var store = new FileEnvironmentProfileStore(temp.Path);
        var cancellationToken = TestContext.Current.CancellationToken;
        await store.AddAsync(profile, cancellationToken);
        var stored = await store.FindAsync(profile.Name, cancellationToken);
        Assert.Equal(reference, stored!.AppAuthentication!.SecretReference);
        Assert.DoesNotContain(Secret, await File.ReadAllTextAsync(Path.Combine(temp.Path, "catalog.json"), cancellationToken));

        using var http = new HttpClient(new StubHttpHandler(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath == "/common/discovery/instance")
                return InstanceDiscovery();
            var form = await ReadFormAsync(request, token);
            Assert.Equal(Secret, form["client_secret"]);
            return JsonResponse(HttpStatusCode.OK, """{"access_token":"sample-access-token","token_type":"Bearer","expires_in":3600}""");
        }));

        string Resolve(string name, AppSecretSource actual)
        {
            Assert.Equal(source, actual);
            Assert.Equal(reference.Name, name);
            return Secret;
        }

        var provider = AppCredentialConfiguration.CreateTokenProvider(http, stored.AppAuthentication,
            name => Resolve(name, AppSecretSource.EnvironmentVariable),
            name => Resolve(name, AppSecretSource.WindowsCredentialManager));
        Assert.Equal("sample-access-token", await provider.GetAccessTokenAsync(stored, cancellationToken));
    }

    [Theory]
    [InlineData(AppCredentialKind.ClientSecret, false)]
    [InlineData(AppCredentialKind.Federated, false)]
    [InlineData(AppCredentialKind.Certificate, false)]
    [InlineData(AppCredentialKind.Certificate, true)]
    public async Task ExchangesSelectedCredentialAndSendsAccessTokenToDataverse(AppCredentialKind kind, bool usePasswordReference)
    {
        using var temp = new TemporaryDirectory();
        var credential = CreateCredential(temp.Path, kind);
        var tokenCalls = 0;
        var dataverseCalls = 0;
        using var http = new HttpClient(new StubHttpHandler(async (request, cancellationToken) =>
        {
            var url = request.RequestUri!;
            if (url.Host == Fakes.Profile.OrganizationUrl.Host)
            {
                dataverseCalls++;
                Assert.Equal("/api/data/v9.2/WhoAmI", url.AbsolutePath);
                Assert.Equal("Bearer sample-access-token", request.Headers.Authorization?.ToString());
                return Fakes.SuccessResponse();
            }

            Assert.Equal("login.microsoftonline.com", url.Host);
            if (url.AbsolutePath == "/common/discovery/instance")
                return InstanceDiscovery();
            tokenCalls++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal($"/{TenantId:D}/oauth2/v2.0/token", url.AbsolutePath);
            var form = await ReadFormAsync(request, cancellationToken);
            Assert.Equal(ClientId.ToString("D"), form["client_id"]);
            Assert.Equal("client_credentials", form["grant_type"]);
            Assert.Equal("https://contoso.crm.dynamics.com/.default", form["scope"]);
            if (kind == AppCredentialKind.ClientSecret)
            {
                Assert.Equal(Secret, form["client_secret"]);
                Assert.DoesNotContain("client_assertion", form.Keys);
            }
            else
            {
                Assert.DoesNotContain("client_secret", form.Keys);
                Assert.Equal("urn:ietf:params:oauth:client-assertion-type:jwt-bearer", form["client_assertion_type"]);
                if (kind == AppCredentialKind.Federated)
                    Assert.Equal(Assertion, form["client_assertion"]);
                else
                    Assert.Equal(3, form["client_assertion"].Split('.').Length);
            }

            return JsonResponse(HttpStatusCode.OK, """
                {"access_token":"sample-access-token","token_type":"Bearer","expires_in":3600}
                """);
        }));

        var reference = usePasswordReference ? new AppSecretReference(AppSecretSource.WindowsCredentialManager, "dev certificate password") : null;
        var app = new AppAuthenticationProfile(kind, ClientId, TenantId, "DEV", reference);
        var provider = AppCredentialConfiguration.CreateTokenProvider(http, app,
            name => name == "DEV_CLIENT_CERTIFICATE_PASSWORD" ? Secret : credential,
            target =>
            {
                Assert.Equal(reference!.Name, target);
                return Secret;
            });
        var result = await new DataverseClient(http, provider).WhoAmIAsync(Fakes.Profile, TestContext.Current.CancellationToken);
        Assert.Equal(Fakes.Identity, result);
        Assert.Equal(1, tokenCalls);
        Assert.Equal(1, dataverseCalls);
    }

    [Theory]
    [InlineData(AppCredentialKind.Federated, "federated token file")]
    [InlineData(AppCredentialKind.Certificate, "PKCS#12")]
    public async Task MissingCredentialFilesFailBeforeNetwork(AppCredentialKind kind, string diagnostic)
    {
        using var temp = new TemporaryDirectory();
        var path = Path.Combine(temp.Path, "credential");
        using var http = new HttpClient(new StubHttpHandler((_, _) => throw new InvalidOperationException("Unexpected network request.")));
        var provider = new MsalAppTokenProvider(http, ClientId, TenantId, kind, path);
        var error = await Assert.ThrowsAsync<InvalidAppCredentialException>(
            () => provider.GetAccessTokenAsync(Fakes.Profile, TestContext.Current.CancellationToken));
        Assert.Contains(diagnostic, error.Message);
        Assert.DoesNotContain(path, error.Message);
    }

    [Fact]
    public async Task EntraFailureDoesNotExposeCredentialOrCallDataverse()
    {
        using var http = new HttpClient(new StubHttpHandler((request, _) =>
        {
            Assert.Equal("login.microsoftonline.com", request.RequestUri!.Host);
            return Task.FromResult(request.Method == HttpMethod.Get
                ? InstanceDiscovery()
                : JsonResponse(HttpStatusCode.BadRequest, """{"error":"invalid_client","error_description":"sample+client&secret"}"""));
        }));
        var provider = new MsalAppTokenProvider(http, ClientId, TenantId, AppCredentialKind.ClientSecret, Secret);

        var error = await Assert.ThrowsAsync<AuthenticationFailureException>(() => new DataverseClient(http, provider)
            .WhoAmIAsync(Fakes.Profile, TestContext.Current.CancellationToken));
        Assert.Equal(AuthenticationFailureKind.CredentialRejected, error.Kind);
        Assert.Equal("invalid_client", error.Provider?.Code);
        Assert.Equal(400, error.Provider?.HttpStatus);
        Assert.DoesNotContain(Secret, error.ToString());
        Assert.DoesNotContain("sample+client", error.Message);
    }

    [Theory]
    [InlineData(@"Cert:\CurrentUser\My\too-short")]
    [InlineData(@"Cert:\CurrentUser\Root\0123456789abcdef0123456789abcdef01234567")]
    [InlineData(@"Cert:\OtherUser\My\0123456789abcdef0123456789abcdef01234567")]
    public async Task InvalidWindowsStorePathFailsBeforeNetwork(string path)
    {
        using var http = new HttpClient(new StubHttpHandler((_, _) => throw new InvalidOperationException("Unexpected network request.")));
        var provider = new MsalAppTokenProvider(http, ClientId, TenantId, AppCredentialKind.Certificate, path);
        var error = await Assert.ThrowsAsync<ConnectionConfigurationException>(
            () => provider.GetAccessTokenAsync(Fakes.Profile, TestContext.Current.CancellationToken));
        Assert.Contains("40-digit hexadecimal thumbprint", error.Message);
    }

    [Fact]
    public async Task CancelledAcquisitionDoesNotReachNetwork()
    {
        using var http = new HttpClient(new StubHttpHandler((_, _) => throw new InvalidOperationException("Unexpected network request.")));
        var provider = new MsalAppTokenProvider(http, ClientId, TenantId, AppCredentialKind.ClientSecret, Secret);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            provider.GetAccessTokenAsync(Fakes.Profile, new CancellationToken(canceled: true)));
    }

    private static string CreateCredential(string directory, AppCredentialKind kind)
    {
        if (kind == AppCredentialKind.ClientSecret)
            return Secret;
        var path = Path.Combine(directory, "credential");
        if (kind == AppCredentialKind.Federated)
        {
            File.WriteAllText(path, Assertion + "\n");
            return path;
        }

        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=Xrm Tools Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        File.WriteAllBytes(path, certificate.Export(X509ContentType.Pkcs12, Secret));
        return path;
    }

    private static async Task<Dictionary<string, string>> ReadFormAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = await request.Content!.ReadAsStringAsync(cancellationToken);
        return body.Split('&').Select(pair => pair.Split('=', 2))
            .ToDictionary(pair => WebUtility.UrlDecode(pair[0]), pair => WebUtility.UrlDecode(pair[1]));
    }

    private static HttpResponseMessage InstanceDiscovery() => JsonResponse(HttpStatusCode.OK, """
        {"tenant_discovery_endpoint":"https://login.microsoftonline.com/common/v2.0/.well-known/openid-configuration",
        "metadata":[{"preferred_network":"login.microsoftonline.com","preferred_cache":"login.microsoftonline.com","aliases":["login.microsoftonline.com"]}]}
        """);

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}
