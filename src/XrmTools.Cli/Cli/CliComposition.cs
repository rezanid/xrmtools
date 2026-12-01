using XrmTools.Connections;
using System.Net;

namespace XrmTools.Cli;

internal sealed class CliComposition : IDisposable
{
    // Matches the VSIX's interim Microsoft Dataverse sample registration.
    private static readonly Guid DefaultClientId = new("51f81489-12ee-4a9e-aaae-a2591f45987d");

    private readonly Lazy<string> dataDirectory = new(ResolveDataDirectory);
    private readonly Lazy<HttpClient> http = new(CreateHttpClient);

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        };
        if (Environment.GetEnvironmentVariable("XRMTOOLS_VS_HOST") == "1")
        {
            var proxy = Environment.GetEnvironmentVariable("XRMTOOLS_VS_PROXY");
            handler.UseProxy = !string.IsNullOrWhiteSpace(proxy);
            if (handler.UseProxy)
                handler.Proxy = new WebProxy(proxy);
        }
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private FileEnvironmentProfileStore CreateProfileStore() => new(Path.Combine(dataDirectory.Value, "profiles"));

    public CliApplication CreateApplication()
    {
        var profiles = new Lazy<IEnvironmentProfileStore>(CreateProfileStore);
        return new CliApplication(typeof(CliComposition).Assembly.GetName().Version!.ToString(3),
            [new EnvironmentCommands(profiles, profile => CreateAuthentication(profile),
                profile => new DataverseClient(http.Value, CreateAuthentication(profile)), CreateAppConnection,
                (profile, showInstructions, token) => TestProfileAsync(profile, InteractiveSignInMethod.Automatic, 0, showInstructions, token)).Group,
             new CliGroup("backend", "Host the local editor backend.",
                 [new("serve", "Run the versioned standard-I/O backend protocol.", null, [],
                     ServeAsync)])]);
    }

    private async Task ServeAsync(CommandContext context)
    {
        using var input = new StreamReader(Console.OpenStandardInput());
        await using var output = new StreamWriter(Console.OpenStandardOutput());
        var server = new BackendServer(CreateProfileStore(), new BackendConnections(http.Value, profile => CreateAuthentication(profile)), TestProfileAsync);
        await server.RunAsync(input, output, context.CancellationToken);
    }

    private IDataverseConnection CreateAppConnection(AppAuthenticationProfile profile)
    {
        var client = http.Value;
        return new DataverseClient(client, AppCredentialConfiguration.CreateTokenProvider(client, profile));
    }

    private IEnvironmentAuthentication CreateAuthentication(EnvironmentProfile profile, string? cacheDirectory = null)
    {
        var clientId = profile.UserAuthentication?.ClientId ?? AppCredentialConfiguration.ReadId("XRMTOOLS_CLIENT_ID") ?? DefaultClientId;
        var tenantId = profile.UserAuthentication?.TenantId ?? AppCredentialConfiguration.ReadId("XRMTOOLS_TENANT_ID");
        var authDirectory = cacheDirectory ?? Path.Combine(dataDirectory.Value, "auth");
        IEnvironmentAuthentication CreateMsal(Guid id) =>
            new MsalEnvironmentAuthentication(new EntraPublicClientSettings(clientId, id), authDirectory);

        return tenantId is Guid configured
            ? CreateMsal(configured)
            : new TenantDiscoveringAuthentication(http.Value, authDirectory, clientId, CreateMsal);
    }

    private async Task<WhoAmIResult> TestProfileAsync(EnvironmentProfile profile, InteractiveSignInMethod? method, nint owner,
        Func<string, Task> showInstructions, CancellationToken cancellationToken)
    {
        if (profile.AppAuthentication is { } app)
            return await CreateAppConnection(app).WhoAmIAsync(profile, cancellationToken);

        if (method is null)
            return await new DataverseClient(http.Value, CreateAuthentication(profile)).WhoAmIAsync(profile, cancellationToken);

        var directory = Path.Combine(dataDirectory.Value, "auth", "draft-" + Guid.NewGuid().ToString("N"));
        try
        {
            var authentication = CreateAuthentication(profile, directory);
            await authentication.SignInAsync(profile, method.Value, showInstructions, cancellationToken, owner);
            return await new DataverseClient(http.Value, authentication).WhoAmIAsync(profile, cancellationToken);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static string ResolveDataDirectory()
    {
        var configured = Environment.GetEnvironmentVariable("XRMTOOLS_HOME");
        if (!string.IsNullOrEmpty(configured))
        {
            if (!Path.IsPathFullyQualified(configured))
                throw new ConnectionConfigurationException("XRMTOOLS_HOME must be an absolute directory path.");
            return Path.GetFullPath(configured);
        }

        var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify);
        if (!Path.IsPathFullyQualified(localData))
            throw new ConnectionConfigurationException("The user data directory is unavailable. Set XRMTOOLS_HOME to a private absolute directory.");
        return Path.Combine(localData, "XrmTools", "Cli");
    }

    public void Dispose()
    {
        if (http.IsValueCreated)
            http.Value.Dispose();
    }
}
