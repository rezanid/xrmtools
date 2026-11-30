using System.Net;
using XrmTools.Connections;

namespace XrmTools.Cli.Tests;

internal static class Fakes
{
    internal static readonly EnvironmentProfile Profile = new("Dev", new Uri("https://contoso.crm.dynamics.com"));
    internal static readonly WhoAmIResult Identity = new(
        Guid.Parse("11111111-1111-1111-1111-111111111111"),
        Guid.Parse("22222222-2222-2222-2222-222222222222"),
        Guid.Parse("33333333-3333-3333-3333-333333333333"));
    private const string ResponseBody = """
        {"@odata.context":"context","UserId":"11111111-1111-1111-1111-111111111111","BusinessUnitId":"22222222-2222-2222-2222-222222222222","OrganizationId":"33333333-3333-3333-3333-333333333333"}
        """;

    internal static HttpResponseMessage SuccessResponse() => new(HttpStatusCode.OK) { Content = new StringContent(ResponseBody) };

    internal static CliApplication CreateApplication(IEnvironmentProfileStore profiles,
        Func<IEnvironmentAuthentication> authentication, Func<IDataverseConnection> dataverse,
        Func<AppAuthenticationProfile, IDataverseConnection>? appDataverse = null) =>
        new("1.0.0", [new EnvironmentCommands(new(() => profiles), _ => authentication(), _ => dataverse(),
            appDataverse ?? (_ => throw new InvalidOperationException("Unexpected app-only authentication.")),
            (_, _, _) => throw new InvalidOperationException("Unexpected profile test.")).Group]);
}

internal sealed class TemporaryDirectory : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("xrmtools-cli-").FullName;
    public void Dispose() => Directory.Delete(Path, recursive: true);
}

internal sealed class FakeAuthentication : IEnvironmentAuthentication
{
    public ConnectionException? Failure { get; init; }
    public InteractiveSignInMethod? LastSignInMethod { get; private set; }
    public int InteractiveCalls { get; private set; }
    public int SilentCalls { get; private set; }

    public async Task SignInAsync(EnvironmentProfile profile, InteractiveSignInMethod method, Func<string, Task> showInstructions, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        InteractiveCalls++;
        LastSignInMethod = method;
        if (Failure is not null)
            throw Failure;
        if (method == InteractiveSignInMethod.DeviceCode)
            await showInstructions("Interactive sign-in instructions");
    }

    public int SignOutCalls { get; private set; }

    public Task SignOutAsync(EnvironmentProfile profile, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SignOutCalls++;
        return Task.CompletedTask;
    }

    public Task<string> GetAccessTokenAsync(EnvironmentProfile profile, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SilentCalls++;
        return Failure is null ? Task.FromResult("test-access-token") : Task.FromException<string>(Failure);
    }
}

internal sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        send(request, cancellationToken);
}
