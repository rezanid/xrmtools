using XrmTools.Connections;
using XrmTools.Cli.FetchXml;
using XrmTools.Cli.Sql;
using XrmTools.Runtime.Metadata;
using System.Net;

namespace XrmTools.Cli;

internal sealed class CliComposition : IDisposable
{
    // Matches the VSIX's interim Microsoft Dataverse sample registration.
    private static readonly Guid DefaultClientId = new("51f81489-12ee-4a9e-aaae-a2591f45987d");

    private readonly Lazy<string> dataDirectory = new(ResolveDataDirectory);
    private readonly Lazy<HttpClient> http = new(CreateHttpClient);
    private readonly Lazy<AuthenticationRevisionStore> revisions;

    public CliComposition() =>
        revisions = new(() => new AuthenticationRevisionStore(Path.Combine(dataDirectory.Value, "auth-revisions")));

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

    private FileEnvironmentProfileStore CreateProfileStore() =>
        new(Path.Combine(dataDirectory.Value, "profiles"), revisions.Value, Path.Combine(dataDirectory.Value, "auth"));

    public CliApplication CreateApplication()
    {
        var profiles = new Lazy<IEnvironmentProfileStore>(CreateProfileStore);
        return new CliApplication(typeof(CliComposition).Assembly.GetName().Version!.ToString(3),
            [new EnvironmentCommands(profiles, profile => CreateAuthentication(profile, profiles.Value),
                profile => new DataverseClient(http.Value, CreateAuthentication(profile, profiles.Value)), CreateAppConnection,
                static () => Console.IsInputRedirected || Console.IsOutputRedirected || Console.IsErrorRedirected ? null : Console.In).Group,
             new CliGroup("odata", "Work with OData request documents.",
                 [new("lsp", "Run the OData language server over standard I/O.", [], [CliOption.Stdio],
                     ServeODataAsync)]),
             new CliGroup("fetchxml", "Work with FetchXML queries.",
                 [new("lsp", "Run the FetchXML language server over standard I/O.", [], [CliOption.Stdio],
                     ServeFetchXmlAsync),
                  new FetchXmlRunCommand(profiles, new(() => CreateConnections(profiles.Value))).Command], "Queries"),
                  new SqlCommands(profiles, new(() => CreateConnections(profiles.Value))).Group(ServeSqlAsync),
             new CliGroup("backend", "Host the local editor backend.",
                 [new("serve", "Run the versioned standard-I/O backend protocol.", [], [],
                     ServeAsync)])]);
    }

    private async Task ServeSqlAsync(CommandContext context)
    {
        using var input = Console.OpenStandardInput();
        await using var output = Console.OpenStandardOutput();
        var profiles = new Lazy<IEnvironmentProfileStore>(CreateProfileStore);
        var connections = new Lazy<BackendConnections>(() => CreateConnections(profiles.Value));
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
                await FindProfileAsync(environment, token), table, token),
            environment => ResolveEditorRevisionAsync(profiles.Value, environment, context.CancellationToken));

        Task<EnvironmentProfile> FindProfileAsync(ODataEnvironment environment, CancellationToken token) =>
            FindEditorProfileAsync(profiles.Value, environment, token);
    }

    private async Task ServeFetchXmlAsync(CommandContext context)
    {
        using var input = Console.OpenStandardInput();
        await using var output = Console.OpenStandardOutput();
        var profiles = new Lazy<IEnvironmentProfileStore>(CreateProfileStore);
        var connections = new Lazy<BackendConnections>(() => CreateConnections(profiles.Value));
        await FetchXmlLanguageServer.RunAsync(input, output, context.CancellationToken,
            async (environment, token) => await ExplorerTableMetadataReader.ListTableSuggestionsFromRuntimeAsync(
                connections.Value, await FindProfileAsync(environment, token), token, includeDisplayNames: false),
            async (environment, table, token) => await ExplorerTableMetadataReader.ReadFetchXmlAsync(
                connections.Value, await FindProfileAsync(environment, token), table, token),
            async (environment, column, metadataType, token) => await DataverseChoiceOptions.LoadAsync(
                connections.Value, await FindProfileAsync(environment, token), column, metadataType, token),
            async (environment, table, token) => await ExplorerTableMetadataReader.ReadDateBehaviorsAsync(connections.Value,
                await FindProfileAsync(environment, token), table, token),
            environment => ResolveEditorRevisionAsync(profiles.Value, environment, context.CancellationToken));

        Task<EnvironmentProfile> FindProfileAsync(ODataEnvironment environment, CancellationToken token) =>
            FindEditorProfileAsync(profiles.Value, environment, token);
    }

    private async Task ServeODataAsync(CommandContext context)
    {
        using var input = Console.OpenStandardInput();
        await using var output = Console.OpenStandardOutput();
        var profiles = new Lazy<IEnvironmentProfileStore>(CreateProfileStore);
        var connections = new Lazy<BackendConnections>(() => CreateConnections(profiles.Value));
        await ODataLanguageServer.RunAsync(input, output, context.CancellationToken,
            async (environment, token) => await (await CreateMetadataSessionAsync(environment, token))
                .GetODataSchemaAsync(),
            async (environment, token) => await (await CreateMetadataSessionAsync(environment, token))
                .GetAlternateKeysAsync(),
            LoadChoiceOptionsAsync,
            async (environment, column, token) => await (await CreatePublicMetadataSessionAsync(environment, token))
                .GetColumnDetailsAsync(column.Table, column.Column),
            () => new ODataExecutionSession(AuthenticateAsync, SendRequestAsync), LoadDateBehaviorsAsync, LoadTablesAsync,
            environment => ResolveEditorRevisionAsync(profiles.Value, environment, context.CancellationToken));

        async Task<DataverseMetadataSession> CreateMetadataSessionAsync(ODataEnvironment environment, CancellationToken token) =>
            new DataverseMetadataSession(await FindProfileAsync(environment, token), connections.Value, token);

        async Task<IDataverseMetadataSession> CreatePublicMetadataSessionAsync(ODataEnvironment environment, CancellationToken token) =>
            connections.Value.OpenMetadataSession(await FindProfileAsync(environment, token), token);

        async Task<DataverseTableSuggestion[]> LoadTablesAsync(ODataEnvironment environment, CancellationToken token)
        {
            var catalog = await (await CreatePublicMetadataSessionAsync(environment, token)).GetTableCatalogAsync(includeDisplayNames: false);
            return catalog.Select(table => new DataverseTableSuggestion(table.LogicalName, table.DisplayName, table.TableType,
                table.IsActivity, table.EntitySetName, table.DataProviderId)).ToArray();
        }

        async Task<IReadOnlyDictionary<string, string?>> LoadDateBehaviorsAsync(ODataEnvironment environment, string table,
            CancellationToken token)
        {
            return await (await CreatePublicMetadataSessionAsync(environment, token)).GetDateTimeBehaviorsAsync(table);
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
            var options = await (await CreatePublicMetadataSessionAsync(environment, token))
                .GetChoiceOptionsForColumnAsync(column.Table, column.Column);
            return DataverseChoiceOptions.From(options);
        }

        Task<EnvironmentProfile> FindProfileAsync(ODataEnvironment environment, CancellationToken token) =>
            FindEditorProfileAsync(profiles.Value, environment, token);
    }

    // The name resolves once on selection. Later loads follow the captured ID, so a rename does not break them.
    private static async Task<EnvironmentProfile> FindEditorProfileAsync(IEnvironmentProfileStore profiles,
        ODataEnvironment environment, CancellationToken token)
    {
        var profile = await profiles.FindAsync(environment.ProfileId, token).ConfigureAwait(false);
        return profile is not null && profile.OrganizationUrl == environment.OrganizationUrl
            ? profile : throw new ConnectionConfigurationException("The selected Dataverse profile changed.");
    }

    private async Task<AuthenticationRevision?> ResolveEditorRevisionAsync(IEnvironmentProfileStore profiles,
        ODataEnvironment environment, CancellationToken token)
    {
        var profile = await profiles.FindAsync(environment.Name, token).ConfigureAwait(false);
        return profile is not null && profile.OrganizationUrl == environment.OrganizationUrl
            ? revisions.Value.ForProfile(profile) : null;
    }

    private async Task ServeAsync(CommandContext context)
    {
        using var input = new StreamReader(Console.OpenStandardInput());
        await using var output = new StreamWriter(Console.OpenStandardOutput());
        var profiles = CreateProfileStore();
        var server = new BackendServer(profiles, CreateConnections(profiles), TestProfileAsync);
        await server.RunAsync(input, output, context.CancellationToken);
    }

    private BackendConnections CreateConnections(IEnvironmentProfileStore profiles) =>
        new(http.Value, profile => CreateAuthentication(profile, profiles), revisions.Value,
            async (profile, token) => RevisionedEnvironmentAuthentication.IsSameIdentity(profile,
                await profiles.FindAsync(profile.Id, token).ConfigureAwait(false)));

    private IDataverseConnection CreateAppConnection(AppAuthenticationProfile profile)
    {
        var client = http.Value;
        return new DataverseClient(client, AppCredentialConfiguration.CreateTokenProvider(client, profile));
    }

    private IEnvironmentAuthentication CreateAuthentication(EnvironmentProfile profile, IEnvironmentProfileStore profiles) =>
        new RevisionedEnvironmentAuthentication(CreateUserAuthentication(profile, Path.Combine(dataDirectory.Value, "auth")),
            revisions.Value, profiles);

    private IEnvironmentAuthentication CreateUserAuthentication(EnvironmentProfile profile, string authDirectory)
    {
        var clientId = profile.UserAuthentication?.ClientId ?? AppCredentialConfiguration.ReadId("XRMTOOLS_CLIENT_ID") ?? DefaultClientId;
        var tenantId = profile.UserAuthentication?.TenantId ?? AppCredentialConfiguration.ReadId("XRMTOOLS_TENANT_ID");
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
            throw new SignInRequiredException();

        var directory = Path.Combine(dataDirectory.Value, "auth", "draft-" + Guid.NewGuid().ToString("N"));
        try
        {
            var authentication = CreateUserAuthentication(profile, directory);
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
        if (revisions.IsValueCreated)
            revisions.Value.Dispose();
    }
}
