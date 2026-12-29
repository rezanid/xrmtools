using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Identity.Client;
using XrmTools.Connections;

namespace XrmTools.Cli.Tests;

public sealed class AuthenticationDiagnosticsTests
{
    private const string Sentinel = "sentinel-provider-detail";
    private const string Secret = "sample+client&secret";
    private static readonly Guid TenantId = new("22222222-3333-4444-5555-666666666666");
    private static readonly Guid Correlation = new("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0");
    private static readonly EnvironmentProfile Spaced = new("Contoso Dev", new Uri("https://contoso.crm.dynamics.com"));
    private static readonly EnvironmentProfile App = new("ci", new Uri("https://ci.crm.dynamics.com"),
        new(AppCredentialKind.ClientSecret, Guid.NewGuid(), TenantId, "CI"));

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, """
        {"error":"invalid_client","error_description":"AADSTS7000215: sentinel-provider-detail","error_codes":[7000215],
         "correlation_id":"0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0"}
        """, "CredentialRejected", "invalid_client", 3, "auth.credential_rejected")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":"access_denied","error_description":"sentinel-provider-detail"}""",
        "PolicyDenied", "access_denied", 4, "auth.policy_denied")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":"invalid_scope","error_description":"sentinel-provider-detail"}""",
        "InvalidConfiguration", "invalid_scope", 2, "cli.invalid_configuration")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":"temporarily_unavailable","error_description":"sentinel-provider-detail"}""",
        "ProviderUnavailable", "temporarily_unavailable", 7, "auth.provider_unavailable")]
    [InlineData(HttpStatusCode.BadRequest, "<html>sentinel-provider-detail</html>",
        "Unknown", "non_parsable_oauth_error", 3, "auth.failed")]
    public async Task EntraApplicationFailuresAreClassifiedWithoutProviderText(HttpStatusCode status, string body,
        string kindName, string providerCode, int exit, string code)
    {
        var kind = Enum.Parse<AuthenticationFailureKind>(kindName);
        var (errors, requests) = await AcquireAppTokenAsync(() => Response(status, body));
        var error = Assert.Single(errors);
        Assert.Equal(1, requests);
        Assert.Equal(kind, error.Kind);
        Assert.Equal(ProviderDiagnostics.Entra, error.Provider?.Provider);
        Assert.Equal(providerCode, error.Provider?.Code);
        Assert.Equal((int)status, error.Provider?.HttpStatus);
        Assert.DoesNotContain(Sentinel, error.ToString());
        Assert.DoesNotContain(Secret, error.ToString());
        if (kind == AuthenticationFailureKind.CredentialRejected)
        {
            Assert.Equal([7000215], error.Provider?.EntraCodes);
            Assert.Equal(Correlation, error.Provider?.CorrelationId);
        }

        var (actualExit, json, text) = await RenderAsync(error, Target(App, saved: true));
        Assert.Equal(exit, actualExit);
        Assert.Equal(code, json.GetProperty("code").GetString());
        Assert.Equal(providerCode, json.GetProperty("providerCode").GetString());
        Assert.DoesNotContain(Sentinel, text);
        Assert.DoesNotContain("sign in again", text, StringComparison.OrdinalIgnoreCase);
        var (_, _, human) = await RenderAsync(error, Target(App, saved: true), machine: false);
        Assert.Contains($"Entra {providerCode}", human);
        Assert.DoesNotContain(Sentinel, human);
    }

    [Fact]
    public async Task UnknownOAuthFieldsCannotSmuggleIdentifierLikeSecretsIntoDiagnostics()
    {
        var (errors, requests) = await AcquireAppTokenAsync(() => Response(HttpStatusCode.BadRequest,
            """{"error":"sentinel-provider-detail","error_description":"sample+client&secret","correlation_id":"not-a-guid"}"""));
        Assert.Equal(1, requests);
        var failure = Assert.Single(errors);
        var (exit, json, text) = await RenderAsync(failure, Target(App, saved: true));
        Assert.Equal(3, exit);
        Assert.Equal("auth.failed", json.GetProperty("code").GetString());
        Assert.False(json.TryGetProperty("providerCode", out _));
        Assert.False(json.TryGetProperty("correlationId", out _));
        Assert.DoesNotContain(Sentinel, text);
        Assert.DoesNotContain(Secret, text);
        var (_, _, human) = await RenderAsync(failure, Target(App, saved: true), machine: false);
        Assert.DoesNotContain(Sentinel, human);
        Assert.DoesNotContain("env login", human);
    }

    [Fact]
    public async Task BrokerKeepsPolicyDenialDistinctFromUnavailableSignIn()
    {
        var failure = MsalFailures.Classify(new MsalServiceException("access_denied", Sentinel),
            WamSignInException.FailureMessage, application: false);
        var (exit, json, text) = await RenderAsync(new WamSignInException(failure), Target(Spaced, saved: true));
        Assert.Equal(4, exit);
        Assert.Equal("auth.policy_denied", json.GetProperty("code").GetString());
        Assert.Equal("brokerFailed", json.GetProperty("reason").GetString());
        Assert.Equal("access_denied", json.GetProperty("providerCode").GetString());
        Assert.DoesNotContain(Sentinel, text);
        Assert.DoesNotContain("--method browser", text);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task ThrottledEntraRequestsReportRetryAfterWithoutRepeatingTheRequest(HttpStatusCode status)
    {
        var (errors, requests) = await AcquireAppTokenAsync(() =>
        {
            var response = Response(status, """{"error":"temporarily_unavailable"}""");
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(120));
            return response;
        }, attempts: 2);

        // MSAL remembers Retry-After per client and request and fails the second attempt without a network call.
        Assert.Equal(1, requests);
        Assert.All(errors, error => Assert.Equal(AuthenticationFailureKind.ProviderUnavailable, error.Kind));
        Assert.InRange(errors[0].Provider?.RetryAfterSeconds ?? -1, 1, 120);
        var (exit, json, _) = await RenderAsync(errors[0]);
        Assert.Equal(7, exit);
        Assert.Equal("auth.provider_unavailable", json.GetProperty("code").GetString());
        Assert.True(json.GetProperty("retryable").GetBoolean());
        Assert.InRange(json.GetProperty("retryAfterSeconds").GetInt32(), 1, 120);
    }

    [Fact]
    public async Task EntraServerErrorsAreRetriedOnceByMsalAndReportedAsUnavailable()
    {
        var (errors, requests) = await AcquireAppTokenAsync(() => Response(HttpStatusCode.InternalServerError, Sentinel));
        Assert.Equal(2, requests);
        Assert.Equal(AuthenticationFailureKind.ProviderUnavailable, Assert.Single(errors).Kind);
        Assert.DoesNotContain(Sentinel, errors[0].ToString());
    }

    [Fact]
    public async Task EntraTransportFailuresAreNetworkFailuresWithoutHostDetails()
    {
        var (errors, _) = await AcquireAppTokenAsync(() => throw new HttpRequestException("proxy.contoso.internal " + Sentinel));
        var error = Assert.Single(errors);
        Assert.Equal(AuthenticationFailureKind.Network, error.Kind);
        Assert.DoesNotContain(Sentinel, error.ToString());
        var (exit, json, text) = await RenderAsync(error);
        Assert.Equal(8, exit);
        Assert.Equal("network.failed", json.GetProperty("code").GetString());
        Assert.True(json.GetProperty("retryable").GetBoolean());
        Assert.DoesNotContain("proxy.contoso", text);
    }

    [Theory]
    [InlineData(UiRequiredExceptionClassification.None, "InteractionRequired", "interactionRequired")]
    [InlineData(UiRequiredExceptionClassification.ConsentRequired, "ConsentRequired", "consentRequired")]
    [InlineData(UiRequiredExceptionClassification.UserPasswordExpired, "PasswordExpired", "passwordExpired")]
    [InlineData(UiRequiredExceptionClassification.BasicAction, "AdditionalAction", "additionalAction")]
    [InlineData(UiRequiredExceptionClassification.AdditionalAction, "AdditionalAction", "additionalAction")]
    public async Task InteractionRequirementsKeepTheReasonButNotTheProviderMessage(UiRequiredExceptionClassification classification,
        string reasonName, string wireReason)
    {
        var reason = Enum.Parse<SignInRequirement>(reasonName);
        var required = MsalFailures.SignInRequired(new MsalUiRequiredException("invalid_grant", "AADSTS65001: " + Sentinel, null, classification));
        Assert.Equal(reason, required.Reason);
        Assert.Equal("invalid_grant", required.Provider?.Code);
        Assert.DoesNotContain(Sentinel, required.ToString());
        var (exit, json, text) = await RenderAsync(required, Target(Spaced, saved: true));
        Assert.Equal(3, exit);
        Assert.Equal("auth.sign_in_required", json.GetProperty("code").GetString());
        Assert.Equal(wireReason, json.GetProperty("reason").GetString());
        Assert.Equal("entra", json.GetProperty("provider").GetString());
        Assert.DoesNotContain(Sentinel, text);
    }

    [Fact]
    public async Task SignInRequiredSuggestsAPasteableLoginForTheResolvedTarget()
    {
        var required = new SignInRequiredException(SignInRequirement.ConsentRequired,
            new(ProviderDiagnostics.Entra, "invalid_grant", [65001], CorrelationId: Correlation));

        var (_, saved, _) = await RenderAsync(required, Target(Spaced, saved: true));
        Assert.Equal("Sign-in is required for environment 'Contoso Dev'.", saved.GetProperty("message").GetString());
        var suggestions = saved.GetProperty("suggestions").EnumerateArray().Select(value => value.GetString()).ToArray();
        Assert.Equal("Run 'xrmtools env login --env \"Contoso Dev\"' and retry.", suggestions[0]);
        Assert.Contains("consent", suggestions[1]);
        Assert.Equal([65001], saved.GetProperty("entraCodes").EnumerateArray().Select(value => value.GetInt32()));
        Assert.Equal(Correlation, saved.GetProperty("correlationId").GetGuid());

        var (_, draft, _) = await RenderAsync(required, Target(Spaced, saved: false));
        Assert.DoesNotContain("env login", draft.GetProperty("suggestions")[0].GetString());
        var (_, unresolved, _) = await RenderAsync(new SignInRequiredException());
        Assert.Equal("noSession", unresolved.GetProperty("reason").GetString());
        Assert.Contains("--env <environment>", unresolved.GetProperty("suggestions")[0].GetString());

        var (_, _, human) = await RenderAsync(required, Target(Spaced, saved: true), machine: false);
        Assert.EndsWith($"(Entra invalid_grant; AADSTS65001; correlation ID {Correlation:D}){Environment.NewLine}", human);
    }

    [Theory]
    [InlineData(AppSecretSource.EnvironmentVariable, "environmentVariable")]
    [InlineData(AppSecretSource.WindowsCredentialManager, "windowsCredential")]
    public async Task MissingCredentialReferenceIsNamedOnlyForPeople(AppSecretSource source, string reason)
    {
        var missing = new MissingAppCredentialException(new AppSecretReference(source, "CONTOSO_CLIENT_SECRET"));
        var (exit, json, text) = await RenderAsync(missing);
        Assert.Equal(3, exit);
        Assert.Equal("auth.credential_missing", json.GetProperty("code").GetString());
        Assert.Equal(reason, json.GetProperty("reason").GetString());
        Assert.DoesNotContain("CONTOSO_CLIENT_SECRET", text);
        var (_, _, redirected) = await RenderAsync(missing, machine: false);
        Assert.DoesNotContain("CONTOSO_CLIENT_SECRET", redirected);
        var (_, _, human) = await RenderAsync(missing, machine: false, allowReferenceNames: true);
        Assert.Contains("CONTOSO_CLIENT_SECRET", human);
        var unsafeReference = new MissingAppCredentialException(new AppSecretReference(source, @"C:\private\secret"));
        var (_, _, sanitized) = await RenderAsync(unsafeReference, machine: false, allowReferenceNames: true);
        Assert.DoesNotContain("private", sanitized);
    }

    [Theory]
    [InlineData("Unknown", 3, "auth.failed", false)]
    [InlineData("InvalidConfiguration", 2, "cli.invalid_configuration", false)]
    [InlineData("CredentialRejected", 3, "auth.credential_rejected", false)]
    [InlineData("PolicyDenied", 4, "auth.policy_denied", false)]
    [InlineData("ProviderUnavailable", 7, "auth.provider_unavailable", true)]
    [InlineData("Network", 8, "network.failed", true)]
    [InlineData("Timeout", 8, "network.timeout", true)]
    [InlineData("StorageUnavailable", 3, "auth.storage_unavailable", false)]
    [InlineData("SignInInProgress", 10, "auth.sign_in_in_progress", false)]
    [InlineData("TenantDiscovery", 7, "auth.tenant_discovery_failed", false)]
    [InlineData("IdentityUnavailable", 3, "auth.failed", false)]
    public async Task AuthenticationFailureKindsMapToStableExitCodes(string kindName, int exit, string code, bool retryable)
    {
        var kind = Enum.Parse<AuthenticationFailureKind>(kindName);
        var (actual, json, _) = await RenderAsync(new AuthenticationFailureException(kind, "Local message."));
        Assert.Equal(exit, actual);
        Assert.Equal(code, json.GetProperty("code").GetString());
        Assert.Equal("Local message.", json.GetProperty("message").GetString());
        Assert.Equal(retryable, json.GetProperty("retryable").GetBoolean());
        Assert.Equal(kind == AuthenticationFailureKind.IdentityUnavailable, json.TryGetProperty("reason", out _));
    }

    [Fact]
    public async Task ChangedBindingIsAConflictThatIsNotRetriedAutomatically()
    {
        var (exit, json, _) = await RenderAsync(new AuthenticationChangedException("The environment authentication changed."));
        Assert.Equal(10, exit);
        Assert.Equal("auth.binding_changed", json.GetProperty("code").GetString());
        Assert.False(json.GetProperty("retryable").GetBoolean());
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "0x80041103", 6, "query.validation_failed", false)]
    [InlineData(HttpStatusCode.BadRequest, "0x80041120", 6, "query.validation_failed", false)]
    [InlineData(HttpStatusCode.BadRequest, "0x80040c05", 6, "query.validation_failed", false)]
    [InlineData(HttpStatusCode.BadRequest, "0x80041101", 7, "dataverse.failed", false)]
    [InlineData(HttpStatusCode.BadRequest, "0x8004113f", 7, "dataverse.failed", false)]
    [InlineData(HttpStatusCode.Unauthorized, "0x80041103", 3, "auth.token_rejected", false)]
    [InlineData(HttpStatusCode.Forbidden, "0x80041103", 4, "dataverse.forbidden", false)]
    [InlineData(HttpStatusCode.TooManyRequests, "0x80041103", 7, "dataverse.throttled", true)]
    [InlineData(HttpStatusCode.InternalServerError, "0x80041103", 7, "dataverse.failed", false)]
    [InlineData(HttpStatusCode.BadRequest, "0X8004E023", 7, "dataverse.aggregate_limit", false)]
    [InlineData(HttpStatusCode.NotFound, "0x8004A104", 7, "dataverse.environment_disabled", false)]
    [InlineData(HttpStatusCode.Forbidden, "0x80040220", 4, "dataverse.forbidden", false)]
    [InlineData(HttpStatusCode.TooManyRequests, "0x80072322", 7, "dataverse.throttled", true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, null, 7, "dataverse.failed", true)]
    public async Task DataverseFailuresUseTheErrorCodeButNeverTheRemoteMessage(HttpStatusCode status, string? code, int exit,
        string cliCode, bool retryable)
    {
        using var response = Response(status, code is null ? Sentinel
            : $$$"""{"error":{"code":"{{{code}}}","message":"{{{Sentinel}}}"}}""");
        response.Headers.Add("x-ms-service-request-id", Correlation.ToString());
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
        var error = await DataverseResponseException.CreateAsync(response, "Dataverse rejected the request.", TestContext.Current.CancellationToken);

        var (actual, json, text) = await RenderAsync(error, Target(Spaced, saved: true));
        Assert.Equal(exit, actual);
        Assert.Equal(cliCode, json.GetProperty("code").GetString());
        Assert.Equal(retryable, json.GetProperty("retryable").GetBoolean());
        Assert.Equal("dataverse", json.GetProperty("provider").GetString());
        Assert.Equal(code?.ToLowerInvariant(),
            json.TryGetProperty("providerCode", out var providerCode) ? providerCode.GetString() : null);
        Assert.Equal((int)status, json.GetProperty("httpStatus").GetInt32());
        Assert.Equal(Correlation, json.GetProperty("correlationId").GetGuid());
        Assert.Equal(30, json.GetProperty("retryAfterSeconds").GetInt32());
        Assert.DoesNotContain(Sentinel, text);
    }

    [Fact]
    public async Task RejectedTokensAreReportedForTheResolvedTarget()
    {
        using var response = Response(HttpStatusCode.Unauthorized, "");
        var error = await DataverseResponseException.CreateAsync(response, "Rejected.", TestContext.Current.CancellationToken);

        var (exit, app, _) = await RenderAsync(error, Target(App, saved: true));
        Assert.Equal(3, exit);
        Assert.Equal("auth.rejected_app", app.GetProperty("code").GetString());
        var (_, user, _) = await RenderAsync(error, Target(Spaced, saved: true));
        Assert.Equal("auth.token_rejected", user.GetProperty("code").GetString());
        Assert.Equal("Run 'xrmtools env login --env \"Contoso Dev\"' and retry.", user.GetProperty("suggestions")[0].GetString());
        var (_, unresolved, _) = await RenderAsync(error);
        Assert.Equal("auth.token_rejected", unresolved.GetProperty("code").GetString());
    }

    [Fact]
    public async Task ErrorEnvelopeReadingIsBoundedAndAllowlisted()
    {
        var padding = new string('x', 5000);
        Assert.Equal("0x80041103", await ReadCodeAsync("""{"error":{"code":"0x80041103","message":"m"}}"""));
        Assert.Equal("0x8004e023", await ReadCodeAsync("""{"other":{"code":"0x1"},"error":{"message":"m","code":"8004E023"}}"""));
        Assert.Equal("0x80041103", await ReadCodeAsync($$$"""{"error":{"code":"0x80041103"},"pad":"{{{padding}}}"}"""));
        Assert.Null(await ReadCodeAsync($$$"""{"pad":"{{{padding}}}","error":{"code":"0x80041103"}}"""));
        Assert.Null(await ReadCodeAsync("""{"error":{"code":"0x8004<script>"}}"""));
        Assert.Null(await ReadCodeAsync("""{"error":{"code":"0x800411030000000000"}}"""));
        Assert.Null(await ReadCodeAsync("""{"error":{"code":2147746051}}"""));
        Assert.Null(await ReadCodeAsync("""{"error":"0x80041103"}"""));
        Assert.Null(await ReadCodeAsync("<html>0x80041103</html>"));
        Assert.Null(await ReadCodeAsync(""));
        Assert.Null(await DataverseResponseException.ReadErrorCodeAsync(null, TestContext.Current.CancellationToken));

        static Task<string?> ReadCodeAsync(string body) =>
            DataverseResponseException.ReadErrorCodeAsync(new StringContent(body), TestContext.Current.CancellationToken);
    }

    [Fact]
    public void ProviderFactsAreAllowlisted()
    {
        Assert.Equal("invalid_client", ProviderDiagnostics.SafeCode("invalid_client"));
        foreach (var unsafeCode in new[] { null, "", Sentinel, "has space", "<script>", "1starts_with_digit", "a\nb", new string('a', 65) })
            Assert.Null(ProviderDiagnostics.SafeCode(unsafeCode));

        var now = DateTimeOffset.UtcNow;
        using var response = new HttpResponseMessage();
        Assert.Null(ProviderDiagnostics.RetryAfter(response.Headers, now));
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromHours(2));
        Assert.Equal(3600, ProviderDiagnostics.RetryAfter(response.Headers, now));
        response.Headers.RetryAfter = new RetryConditionHeaderValue(now.AddMinutes(-1));
        Assert.Equal(0, ProviderDiagnostics.RetryAfter(response.Headers, now));
    }

    [Fact]
    public void ErrorSchemaDeclaresEverySerializedField()
    {
        using var schema = JsonDocument.Parse(CliErrors.Schema);
        var error = schema.RootElement.GetProperty("properties").GetProperty("error");
        Assert.False(error.GetProperty("additionalProperties").GetBoolean());
        var declared = error.GetProperty("properties").EnumerateObject().Select(property => property.Name).ToHashSet();

        var populated = new CliError("auth.failed", "m", ["s"], true, 401, new(1, 2), Correlation)
        {
            Reason = "noSession", Provider = "entra", ProviderCode = "invalid_grant", EntraCodes = [50076], RetryAfterSeconds = 5
        };
        using var serialized = JsonDocument.Parse(JsonSerializer.Serialize(new CliErrorEnvelope(populated), CliResultJson.Default.CliErrorEnvelope));
        Assert.All(serialized.RootElement.GetProperty("error").EnumerateObject(), property => Assert.Contains(property.Name, declared));

        var reasons = error.GetProperty("properties").GetProperty("reason").GetProperty("enum").EnumerateArray()
            .Select(value => value.GetString()).ToHashSet();
        foreach (var requirement in Enum.GetNames<SignInRequirement>())
            Assert.Contains(char.ToLowerInvariant(requirement[0]) + requirement[1..], reasons);
    }

    [Fact]
    public async Task ErrorsReportWhetherAResolvedCommandReachedDataverse()
    {
        var invocation = Target(Spaced, saved: true);
        var (_, before, _) = await RenderAsync(new SignInRequiredException(), invocation);
        Assert.Equal("notDispatched", before.GetProperty("outcome").GetString());
        var (_, unsent, _) = await RenderAsync(new DataverseNetworkException("The connection was reset."), invocation);
        Assert.True(unsent.GetProperty("retryable").GetBoolean());

        invocation.Dispatch.Dispatching();
        var (_, inFlight, _) = await RenderAsync(new DataverseNetworkException("The connection was reset."), invocation);
        Assert.Equal("unknown", inFlight.GetProperty("outcome").GetString());
        Assert.False(inFlight.GetProperty("retryable").GetBoolean());
        var (_, _, human) = await RenderAsync(new DataverseNetworkException("The connection was reset."), invocation, machine: false);
        Assert.Contains("a request may have reached Dataverse", human);

        invocation.Dispatch.Responded();
        var (_, answered, _) = await RenderAsync(new AuthenticationChangedException("Changed."), invocation);
        Assert.Equal("responded", answered.GetProperty("outcome").GetString());
        var (_, answeredNetwork, _) = await RenderAsync(new DataverseNetworkException("The connection was reset."), invocation);
        Assert.True(answeredNetwork.GetProperty("retryable").GetBoolean());
        var (_, unresolved, _) = await RenderAsync(new SignInRequiredException());
        Assert.False(unresolved.TryGetProperty("outcome", out _));
    }

    [Theory]
    [InlineData(false, DispatchOutcome.Unknown)]
    [InlineData(true, DispatchOutcome.Responded)]
    public async Task DataverseHandoffIsRecordedForTheAmbientOperation(bool respond, DispatchOutcome expected)
    {
        var evidence = new DispatchEvidence();
        using var http = new HttpClient(new StubHttpHandler((_, _) => respond
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent))
            : throw new HttpRequestException("Connection reset.")));
        var api = new DataverseWebApi(http, new FakeAuthentication());
        // Run in a child flow so the ambient evidence does not leak into the test.
        await Task.Run(async () =>
        {
            evidence.Track();
            using var request = new HttpRequestMessage(HttpMethod.Post, DataverseWebApi.ApiRoot + "accounts");
            try { (await api.SendAsync(Fakes.Profile, request, TestContext.Current.CancellationToken)).Dispose(); }
            catch (HttpRequestException) when (!respond) { }
        }, TestContext.Current.CancellationToken);
        Assert.Equal(expected, evidence.Outcome);

        var untracked = new DispatchEvidence();
        using var rejected = new HttpRequestMessage(HttpMethod.Post, "https://other.example/api/data/v9.2/accounts");
        await Task.Run(async () =>
        {
            untracked.Track();
            await Assert.ThrowsAsync<ConnectionConfigurationException>(() =>
                api.SendAsync(Fakes.Profile, rejected, TestContext.Current.CancellationToken));
        }, TestContext.Current.CancellationToken);
        Assert.Equal(DispatchOutcome.NotDispatched, untracked.Outcome);
    }

    private static CliInvocation Target(EnvironmentProfile profile, bool saved)
    {
        var invocation = new CliInvocation();
        invocation.SetTarget(profile, saved);
        return invocation;
    }

    private static async Task<(int Exit, JsonElement Error, string Text)> RenderAsync(Exception exception,
        CliInvocation? invocation = null, bool machine = true, bool allowReferenceNames = false)
    {
        using var writer = new StringWriter();
        var exit = await CliErrors.WriteAsync(writer, exception, "xrmtools test", machine, cancelled: false, isOutputFile: false,
            invocation, allowReferenceNames);
        var text = writer.ToString();
        if (!machine)
            return (exit, default, text);
        using var json = JsonDocument.Parse(text);
        return (exit, json.RootElement.GetProperty("error").Clone(), text);
    }

    // MSAL keeps a process-wide throttling cache per client and request, so every call uses a new client ID.
    private static async Task<(AuthenticationFailureException[] Errors, int TokenRequests)> AcquireAppTokenAsync(
        Func<HttpResponseMessage> respond, int attempts = 1)
    {
        var tokenRequests = 0;
        using var http = new HttpClient(new StubHttpHandler((request, _) =>
        {
            Assert.Equal("login.microsoftonline.com", request.RequestUri!.Host);
            if (request.Method == HttpMethod.Get)
                return Task.FromResult(Response(HttpStatusCode.OK, """
                    {"tenant_discovery_endpoint":"https://login.microsoftonline.com/common/v2.0/.well-known/openid-configuration",
                    "metadata":[{"preferred_network":"login.microsoftonline.com","preferred_cache":"login.microsoftonline.com","aliases":["login.microsoftonline.com"]}]}
                    """));
            tokenRequests++;
            return Task.FromResult(respond());
        }));
        var provider = new MsalAppTokenProvider(http, Guid.NewGuid(), TenantId, AppCredentialKind.ClientSecret, Secret);
        var errors = new AuthenticationFailureException[attempts];
        for (var attempt = 0; attempt < attempts; attempt++)
            errors[attempt] = await Assert.ThrowsAsync<AuthenticationFailureException>(
                () => provider.GetAccessTokenAsync(Fakes.Profile, TestContext.Current.CancellationToken));
        return (errors, tokenRequests);
    }

    private static HttpResponseMessage Response(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}
