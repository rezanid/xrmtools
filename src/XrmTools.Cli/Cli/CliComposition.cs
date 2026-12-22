using XrmTools.Connections;
using XrmTools.Cli.FetchXml;
using XrmTools.Cli.Sql;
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
             new CliGroup("odata", "Work with OData request documents.",
                 [new("lsp", "Run the OData language server over standard I/O.", null, [new("--stdio", null)],
                     ServeODataAsync)]),
             new CliGroup("fetchxml", "Work with FetchXML queries.",
                 [new("lsp", "Run the FetchXML language server over standard I/O.", null, [new("--stdio", null, Required: true)],
                     ServeFetchXmlAsync),
                  new FetchXmlRunCommand(profiles, new(() => new(http.Value, profile => CreateAuthentication(profile)))).Command]),
             new SqlCommands(profiles, new(() => new(http.Value, profile => CreateAuthentication(profile)))).Group(ServeSqlAsync),
             new CliGroup("backend", "Host the local editor backend.",
                 [new("serve", "Run the versioned standard-I/O backend protocol.", null, [],
                     ServeAsync)])]);
    }

    private async Task ServeSqlAsync(CommandContext context)
    {
        using var input = Console.OpenStandardInput();
        await using var output = Console.OpenStandardOutput();
        var profiles = new Lazy<IEnvironmentProfileStore>(CreateProfileStore);
        var connections = new Lazy<BackendConnections>(() => new(http.Value, profile => CreateAuthentication(profile)));
        await SqlLanguageServer.RunAsync(input, output,
            async (environment, token) => await ExplorerTableMetadataReader.ListTableSuggestionsFromRuntimeAsync(
                connections.Value, await FindProfileAsync(environment, token), token),
            async (environment, table, token) => await ExplorerTableMetadataReader.ReadAsync(
                connections.Value, await FindProfileAsync(environment, token), table, token,
                includeAttributeTypeName: true, sqlEditor: true),
            context.CancellationToken,
            async (environment, column, metadataType, token) => await DataverseChoiceOptions.LoadAsync(connections.Value,
                await FindProfileAsync(environment, token), column, metadataType, token),
            async (environment, table, token) => await ExplorerTableMetadataReader.ReadDateBehaviorsAsync(connections.Value,
                await FindProfileAsync(environment, token), table, token),
            async (environment, table, token) => await ExplorerTableMetadataReader.ReadStringLengthsAsync(connections.Value,
                await FindProfileAsync(environment, token), table, token));

        async Task<EnvironmentProfile> FindProfileAsync(ODataEnvironment environment, CancellationToken token)
        {
            var profile = await profiles.Value.FindAsync(environment.Name, token);
            return profile is not null && profile.OrganizationUrl == environment.OrganizationUrl
                ? profile : throw new ConnectionConfigurationException("The selected Dataverse profile changed.");
        }
    }

    private async Task ServeFetchXmlAsync(CommandContext context)
    {
        using var input = Console.OpenStandardInput();
        await using var output = Console.OpenStandardOutput();
        var profiles = new Lazy<IEnvironmentProfileStore>(CreateProfileStore);
        var connections = new Lazy<BackendConnections>(() => new(http.Value, profile => CreateAuthentication(profile)));
        await FetchXmlLanguageServer.RunAsync(input, output, context.CancellationToken,
            async (environment, token) => await ExplorerTableMetadataReader.ListTableSuggestionsAsync(
                connections.Value, await FindProfileAsync(environment, token), token, includeDisplayNames: false),
            async (environment, table, token) => await ExplorerTableMetadataReader.ReadAsync(
                connections.Value, await FindProfileAsync(environment, token), table, token, includeAttributeTypeName: true),
            async (environment, column, metadataType, token) => await DataverseChoiceOptions.LoadAsync(
                connections.Value, await FindProfileAsync(environment, token), column, metadataType, token),
            async (environment, table, token) => await ExplorerTableMetadataReader.ReadDateBehaviorsAsync(connections.Value,
                await FindProfileAsync(environment, token), table, token));

        async Task<EnvironmentProfile> FindProfileAsync(ODataEnvironment environment, CancellationToken token)
        {
            var profile = await profiles.Value.FindAsync(environment.Name, token);
            return profile is not null && profile.OrganizationUrl == environment.OrganizationUrl
                ? profile : throw new ConnectionConfigurationException("The selected Dataverse profile changed.");
        }
    }

    private async Task ServeODataAsync(CommandContext context)
    {
        using var input = Console.OpenStandardInput();
        await using var output = Console.OpenStandardOutput();
        var profiles = new Lazy<IEnvironmentProfileStore>(CreateProfileStore);
        var connections = new Lazy<BackendConnections>(() => new(http.Value, profile => CreateAuthentication(profile)));
        await ODataLanguageServer.RunAsync(input, output, context.CancellationToken,
            (environment, token) => ReadMetadataAsync(environment, "$metadata", "application/xml", DataverseODataSchema.ReadAsync, token),
            (environment, token) => ReadMetadataAsync(environment, DataverseAlternateKeys.MetadataQuery, "application/json", DataverseAlternateKeys.ReadAsync, token),
            LoadChoiceOptionsAsync,
            (environment, column, token) => ReadMetadataAsync(environment,
                column.MetadataPath + DataverseColumnDetails.Select, "application/json", DataverseColumnDetails.ReadAsync, token),
            () => new ODataExecutionSession(AuthenticateAsync, SendRequestAsync), LoadDateBehaviorsAsync, LoadTablesAsync);

        async Task<DataverseTableSuggestion[]> LoadTablesAsync(ODataEnvironment environment, CancellationToken token)
        {
            var profile = await profiles.Value.FindAsync(environment.Name, token);
            if (profile is null || profile.OrganizationUrl != environment.OrganizationUrl)
                throw new ConnectionConfigurationException("The selected Dataverse profile changed.");
            return await ExplorerTableMetadataReader.ListTableSuggestionsAsync(connections.Value, profile, token, includeDisplayNames: false);
        }

        async Task<IReadOnlyDictionary<string, string?>> LoadDateBehaviorsAsync(ODataEnvironment environment, string table,
            CancellationToken token)
        {
            var profile = await profiles.Value.FindAsync(environment.Name, token);
            if (profile is null || profile.OrganizationUrl != environment.OrganizationUrl)
                throw new ConnectionConfigurationException("The selected Dataverse profile changed.");
            return await ExplorerTableMetadataReader.ReadDateBehaviorsAsync(connections.Value, profile, table, token);
        }

        async Task<EnvironmentProfile> FindExecutionProfileAsync(DataverseEnvironment selected, CancellationToken token)
        {
            var profile = await profiles.Value.FindAsync(selected.Name!, token);
            return profile is not null && profile.OrganizationUrl == new Uri(selected.Url!)
                ? profile : throw new ConnectionConfigurationException("The selected Dataverse profile changed.");
        }

        async Task<string?> AuthenticateAsync(DataverseEnvironment selected, string? method, long owner, CancellationToken token)
        {
            var profile = await FindExecutionProfileAsync(selected, token);
            try { return (await connections.Value.GetTokenLeaseAsync(profile, token)).Principal; }
            catch (SignInRequiredException) when (method is not null)
            {
                Task InstructionsAsync(string message) => context.Error.WriteLineAsync(message);
                try { await connections.Value.SignInAsync(profile, BackendServer.ParseMethod(method), (nint)owner, InstructionsAsync, token); }
                catch (WamSignInException) when (method == "wam")
                {
                    await connections.Value.SignInAsync(profile, InteractiveSignInMethod.Browser, 0, InstructionsAsync, token);
                }
                return (await connections.Value.GetTokenLeaseAsync(profile, token)).Principal;
            }
        }

        async Task<HttpResponseMessage> SendRequestAsync(DataverseEnvironment selected, HttpRequestMessage request,
            CancellationToken token, string? principal)
        {
            var profile = await FindExecutionProfileAsync(selected, token);
            request.RequestUri = new Uri(request.RequestUri!.PathAndQuery, UriKind.Relative);
            return await connections.Value.SendAsync(profile, request, token, principal, null);
        }

        async Task<DataverseChoiceOptions> LoadChoiceOptionsAsync(ODataEnvironment environment, DataverseChoiceColumn column,
            CancellationToken token)
        {
            string path = column.MetadataPath;
            string? type = await ReadMetadataAsync(environment, path + "?$select=AttributeType",
                "application/json", DataverseChoiceOptions.ReadMetadataTypeAsync, token);
            if (type is null) return DataverseChoiceOptions.Empty;
            var profile = await profiles.Value.FindAsync(environment.Name, token);
            if (profile is null || profile.OrganizationUrl != environment.OrganizationUrl)
                throw new ConnectionConfigurationException("The selected Dataverse profile changed.");
            return await DataverseChoiceOptions.LoadAsync(connections.Value, profile, column, type, token);
        }

        async Task<T> ReadMetadataAsync<T>(ODataEnvironment environment, string path, string mediaType,
            Func<Stream, CancellationToken, Task<T>> read, CancellationToken token)
        {
            var profile = await profiles.Value.FindAsync(environment.Name, token);
            if (profile is null || profile.OrganizationUrl != environment.OrganizationUrl)
                throw new ConnectionConfigurationException("The selected Dataverse profile changed.");

            using var request = new HttpRequestMessage(HttpMethod.Get, DataverseWebApi.ApiRoot + path);
            request.Headers.Accept.ParseAdd(mediaType);
            using var response = await connections.Value.SendAsync(profile, request, token, null, null);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            return await read(stream, token);
        }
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
