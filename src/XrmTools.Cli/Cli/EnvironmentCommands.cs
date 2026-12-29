using XrmTools.Connections;

namespace XrmTools.Cli;

internal sealed class EnvironmentCommands(Lazy<IEnvironmentProfileStore> profiles,
    Func<EnvironmentProfile, IEnvironmentAuthentication> authentication, Func<EnvironmentProfile, IDataverseConnection> dataverse,
    Func<AppAuthenticationProfile, IDataverseConnection> appDataverse, Func<TextReader?> confirmationInput)
{
    private static readonly CliArgument Profile = new("profile", "Name of the Dataverse connection profile.");
    private static readonly CliOption Url = new("--url", "<url>", "HTTPS Dataverse organization root URL.", Required: true);
    private static readonly CliOption Auth = new("--auth", "<mode>", "Authentication method; defaults to a delegated user profile.",
        Choices: ["interactive", "federated", "certificate", "client-secret"]);
    private static readonly CliOption Credentials = new("--credentials", "<prefix>", "Environment variable prefix for app credentials.");
    private static readonly CliOutput[] IdentityOutputs = [CliOutput.Text, CliOutput.Identity];
    private static readonly CliOutput[] ProfileListOutputs = [CliOutput.Table, new("json", """
        {"type":"array","items":{"type":"object","properties":{"name":{"type":"string"},"url":{"type":"string","format":"uri"},"isCurrent":{"type":"boolean"}},"required":["name","url","isCurrent"],"additionalProperties":false}}
        """)];

    public CliGroup Group => new("env", "Manage Dataverse connections.",
    [
        new("add", "Save an environment. Only the first profile is selected automatically.", [Profile],
            [Url, Auth, Credentials, new("--login", null, "Sign in to a user profile after saving."),
             new("--use", null, "Select this profile when saving.")], AddAsync, CliOutput.Status),
        new("test", "Verify a saved profile silently, or use --url to test an isolated application draft.",
            [Profile with { Required = false }], [Url with { Required = false }, Auth, Credentials], TestAsync, IdentityOutputs),
        new("rename", "Rename a saved environment.", [Profile, new("new-name", "New name for the profile.")], [], RenameAsync, CliOutput.Status),
        new("use", "Select the current environment.", [Profile], [], UseAsync, CliOutput.Status),
        new("remove", "Remove a saved environment and its local sign-in.", [Profile],
            [new("--yes", null, "Confirm removal without prompting.", "-y")], RemoveAsync, CliOutput.Status),
        new("list", "List saved environments.", [], [], ListAsync, ProfileListOutputs),
        new("login", "Sign in with Microsoft Entra. Defaults to the system browser.", [],
            [CliOption.Environment, new("--method", "<method>", "Select the interactive sign-in method.",
                Choices: ["browser", "device-code", "wam"])], LoginAsync, CliOutput.Status),
        new("logout", "Clear this profile's local sign-in.", [],
            [CliOption.Environment], LogoutAsync, CliOutput.Status),
        new("whoami", "Show the Dataverse user, business unit, and organization IDs using silent authentication.", [],
            [CliOption.Environment], WhoAmIAsync, IdentityOutputs)
    ], Category: "Connections");

    private async Task AddAsync(CommandContext context)
    {
        var draft = CreateDraft(context);
        var login = context.Options.ContainsKey("--login");
        if (login)
            EnsureUserSignIn(draft);
        var profile = await profiles.Value.AddAsync(draft, context.CancellationToken, context.Options.ContainsKey("--use"));
        context.Invocation.SetTarget(profile, saved: true);
        context.Invocation.ProfileAdded = true;
        if (login)
            await SignInAsync(context, profile, InteractiveSignInMethod.Automatic);
        await context.WriteStatusAsync($"Added {profile.Name} ({profile.OrganizationUrl}).", profile.Name);
    }

    private static EnvironmentProfile CreateDraft(CommandContext context)
    {
        var url = EnvironmentProfile.ParseOrganizationUrl(context.Options["--url"]);
        var kind = ParseAppAuth(context.Options.GetValueOrDefault("--auth"));
        var prefix = context.Options.GetValueOrDefault("--credentials");
        if (kind is null && prefix is not null)
            throw new ConnectionConfigurationException("Use --auth with --credentials to select an app-only authentication method.");
        var app = kind is { } appKind ? AppCredentialConfiguration.CreateProfile(appKind, prefix) : null;
        return new EnvironmentProfile(context.Argument ?? "Draft", url, app);
    }

    private async Task TestAsync(CommandContext context)
    {
        if (!context.Options.ContainsKey("--url"))
        {
            if (context.Argument is null || context.Options.ContainsKey("--auth") || context.Options.ContainsKey("--credentials"))
                throw new CliUsageException("Specify a saved profile or supply --url for an isolated draft.");
            await WhoAmIAsync(context);
            return;
        }
        var profile = CreateDraft(context);
        context.Invocation.SetTarget(profile, saved: false);
        if (profile.AppAuthentication is not { } app)
            throw new SignInRequiredException();
        var result = await appDataverse(app).WhoAmIAsync(profile, context.CancellationToken);
        await WriteIdentityAsync(context, result, profile.Name);
    }

    private async Task RenameAsync(CommandContext context)
    {
        var newName = context.Arguments[1];
        await profiles.Value.RenameAsync(context.Argument!, newName, context.CancellationToken);
        await context.WriteStatusAsync($"Renamed {context.Argument} to {newName}.", newName);
    }

    private async Task RemoveAsync(CommandContext context)
    {
        var profile = await FindProfileAsync(context, context.Argument);
        if (!context.Options.ContainsKey("--yes"))
        {
            if (context.Format == "json" || context.Options.ContainsKey("--output") || confirmationInput() is not { } input)
                throw new CliFailure(2, "cli.confirmation_required", "Removing an environment requires confirmation.",
                    ["Run again with --yes (-y) to confirm removal."]);
            await context.Error.WriteAsync($"Remove '{profile.Name}' ({profile.OrganizationUrl}) and its local sign-in? [y/N] ");
            await context.Error.FlushAsync(context.CancellationToken);
            var answer = (await input.ReadLineAsync(context.CancellationToken))?.Trim();
            if (!string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase))
                throw new CliFailure(130, "cli.cancelled", "Removal cancelled.");
        }
        await profiles.Value.RemoveAsync(profile, context.CancellationToken);
        await context.WriteStatusAsync($"Removed {profile.Name}.", profile.Name);
    }

    private async Task UseAsync(CommandContext context)
    {
        var profile = await FindProfileAsync(context, context.Argument);
        await SelectAsync(context, profile);
    }

    private async Task SelectAsync(CommandContext context, EnvironmentProfile profile)
    {
        await profiles.Value.SetCurrentAsync(profile, context.CancellationToken);
        await context.WriteStatusAsync($"Current environment: {profile.Name}", profile.Name);
    }

    private async Task ListAsync(CommandContext context)
    {
        var catalog = await profiles.Value.ReadCatalogAsync(context.CancellationToken);
        var entries = catalog.Profiles.OrderBy(profile => profile.Name, StringComparer.OrdinalIgnoreCase);
        bool IsCurrent(EnvironmentProfile profile) => string.Equals(catalog.Current, profile.Name, StringComparison.OrdinalIgnoreCase);
        if (context.Format == "json")
        {
            var summaries = entries.Select(profile => new CliProfileSummary(profile.Name, profile.OrganizationUrl.AbsoluteUri, IsCurrent(profile))).ToArray();
            await CliResults.WriteAsync(context, summaries, CliResultJson.Default.CliProfileSummaryArray,
                static () => "", count: summaries.Length);
            return;
        }
        foreach (var profile in entries)
            await context.WriteLineAsync($"{(IsCurrent(profile) ? "* " : "")}{profile.Name}\t{profile.OrganizationUrl}");
    }

    private async Task LoginAsync(CommandContext context)
    {
        var profile = await FindProfileAsync(context);
        EnsureUserSignIn(profile);
        var method = context.Options.GetValueOrDefault("--method") switch
        {
            null => InteractiveSignInMethod.Automatic,
            "browser" => InteractiveSignInMethod.Browser,
            "wam" when OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063) => InteractiveSignInMethod.Wam,
            "wam" => throw new ConnectionConfigurationException("WAM requires a supported Windows version. Use --method browser here."),
            "device-code" => InteractiveSignInMethod.DeviceCode,
            _ => throw new InvalidOperationException("Unexpected sign-in method.")
        };
        await SignInAsync(context, profile, method);
        await context.WriteStatusAsync($"Signed in to {profile.Name}.", profile.Name);
    }

    // Provider failures keep their classification; cancellation and storage failures are not reported as rejected sign-in.
    private Task SignInAsync(CommandContext context, EnvironmentProfile profile, InteractiveSignInMethod method)
    {
        context.Invocation.AuthenticationMayChange = true;
        return authentication(profile).SignInAsync(profile, method,
            message => context.Error.WriteLineAsync(message.AsMemory(), context.CancellationToken), context.CancellationToken);
    }

    private async Task LogoutAsync(CommandContext context)
    {
        var profile = await FindProfileAsync(context);
        EnsureUserSignIn(profile);
        context.Invocation.AuthenticationMayChange = true;
        await authentication(profile).SignOutAsync(profile, context.CancellationToken);
        await context.WriteStatusAsync($"Signed out of {profile.Name}.", profile.Name);
    }

    private async Task WhoAmIAsync(CommandContext context)
    {
        var profile = await FindProfileAsync(context, context.Argument);
        var appAuthentication = profile.AppAuthentication;
        var connection = appAuthentication is null ? dataverse(profile) : appDataverse(appAuthentication);
        var result = await connection.WhoAmIAsync(profile, context.CancellationToken);
        await WriteIdentityAsync(context, result, profile.Name);
    }

    private static Task WriteIdentityAsync(CommandContext context, WhoAmIResult result, string environment) =>
        CliResults.WriteAsync(context, result, CliResultJson.Default.WhoAmIResult,
            () => $"User ID: {result.UserId:D}\nBusiness unit ID: {result.BusinessUnitId:D}\nOrganization ID: {result.OrganizationId:D}",
            environment);

    private static AppCredentialKind? ParseAppAuth(string? auth) => auth switch
    {
        null or "interactive" => null,
        "federated" => AppCredentialKind.Federated,
        "certificate" => AppCredentialKind.Certificate,
        "client-secret" => AppCredentialKind.ClientSecret,
        _ => throw new InvalidOperationException("Unexpected authentication method.")
    };

    private static void EnsureUserSignIn(EnvironmentProfile profile)
    {
        if (profile.AppAuthentication is not null)
            throw new ConnectionConfigurationException("This profile uses app-only authentication. Run env whoami to test its credentials.");
    }

    private Task<EnvironmentProfile> FindProfileAsync(CommandContext context, string? explicitName = null) =>
        FindProfileAsync(profiles.Value, context, explicitName);

    internal static async Task<EnvironmentProfile> FindProfileAsync(
        IEnvironmentProfileStore profiles, CommandContext context, string? explicitName = null) =>
        ResolveProfile(await profiles.ReadCatalogAsync(context.CancellationToken), context, explicitName);

    internal static EnvironmentProfile ResolveProfile(ProfileCatalog catalog, CommandContext context, string? explicitName = null)
    {
        var selected = explicitName ?? context.Options.GetValueOrDefault("--env") ?? catalog.Current;
        if (selected is null)
            throw new ConnectionConfigurationException("No current environment. Run 'xrmtools env use <profile>' or specify --env.");
        var name = EnvironmentProfile.ValidateName(selected);
        var profile = catalog.Find(name) ?? throw new ProfileNotFoundException(name);
        context.Invocation.SetTarget(profile, saved: true);
        return profile;
    }
}
