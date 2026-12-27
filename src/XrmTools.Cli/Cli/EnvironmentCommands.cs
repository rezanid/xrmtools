using XrmTools.Connections;

namespace XrmTools.Cli;

internal sealed class EnvironmentCommands(Lazy<IEnvironmentProfileStore> profiles,
    Func<EnvironmentProfile, IEnvironmentAuthentication> authentication, Func<EnvironmentProfile, IDataverseConnection> dataverse,
    Func<AppAuthenticationProfile, IDataverseConnection> appDataverse,
    Func<EnvironmentProfile, Func<string, Task>, CancellationToken, Task<WhoAmIResult>> testProfile)
{
    private static readonly CliArgument Profile = new("profile", "Name of the Dataverse connection profile.");
    private static readonly CliOption Url = new("--url", "<url>", "HTTPS Dataverse organization root URL.", Required: true);
    private static readonly CliOption Auth = new("--auth", "<mode>", "Authentication method; defaults to interactive.",
        Choices: ["interactive", "federated", "certificate", "client-secret"]);
    private static readonly CliOption Credentials = new("--credentials", "<prefix>", "Environment variable prefix for app credentials.");
    private static readonly CliOutput[] IdentityOutputs = [CliOutput.Text, CliOutput.Identity];
    private static readonly CliOutput[] ProfileListOutputs = [CliOutput.Table, new("json", """
        {"type":"array","items":{"type":"object","properties":{"name":{"type":"string"},"url":{"type":"string","format":"uri"},"isCurrent":{"type":"boolean"}},"required":["name","url","isCurrent"],"additionalProperties":false}}
        """)];

    public CliGroup Group => new("env", "Manage Dataverse connections.",
    [
        new("add", "Save an environment.", [Profile],
            [Url, Auth, Credentials, new("--no-login", null, "Save without signing in.")], AddAsync, CliOutput.Status),
        new("test", "Test an unsaved environment and display its Dataverse identity.", [Profile],
            [Url, Auth, Credentials], TestAsync, IdentityOutputs),
        new("rename", "Rename a saved environment.", [Profile, new("new-name", "New name for the profile.")], [], RenameAsync, CliOutput.Status),
        new("use", "Select the current environment.", [Profile], [], UseAsync, CliOutput.Status),
        new("remove", "Remove a saved environment.", [Profile], [], RemoveAsync, CliOutput.Status),
        new("list", "List saved environments.", [], [], ListAsync, ProfileListOutputs),
        new("login", "Sign in with Microsoft Entra. Defaults to the system browser.", [],
            [CliOption.Environment, new("--method", "<method>", "Select the interactive sign-in method.",
                Choices: ["browser", "device-code", "wam"])], LoginAsync, CliOutput.Status),
        new("logout", "Clear this profile's local sign-in.", [],
            [CliOption.Environment], LogoutAsync, CliOutput.Status),
        new("whoami", "Show the Dataverse user, business unit, and organization IDs.", [],
            [CliOption.Environment], WhoAmIAsync, IdentityOutputs)
    ], Category: "Connections");

    private async Task AddAsync(CommandContext context)
    {
        var profile = CreateDraft(context);
        await profiles.Value.AddAsync(profile, context.CancellationToken);
        if (profile.AppAuthentication is null && !context.Options.ContainsKey("--no-login"))
        {
            await SignInAsync(context, profile, InteractiveSignInMethod.Automatic);
            await profiles.Value.SetCurrentAsync(profile, context.CancellationToken);
        }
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
        return new EnvironmentProfile(context.Argument!, url, app);
    }

    private async Task TestAsync(CommandContext context)
    {
        var profile = CreateDraft(context);
        var result = await testProfile(profile,
            message => context.Error.WriteLineAsync(message.AsMemory(), context.CancellationToken), context.CancellationToken);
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
        var entries = await profiles.Value.ListAsync(context.CancellationToken);
        var current = await profiles.Value.GetCurrentNameAsync(context.CancellationToken);
        bool IsCurrent(EnvironmentProfile profile) => string.Equals(current, profile.Name, StringComparison.OrdinalIgnoreCase);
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

    private async Task SignInAsync(CommandContext context, EnvironmentProfile profile, InteractiveSignInMethod method)
    {
        try
        {
            await authentication(profile).SignInAsync(profile, method,
                message => context.Error.WriteLineAsync(message.AsMemory(), context.CancellationToken), context.CancellationToken);
        }
        catch (ConnectionException)
        {
            throw new AuthenticationFailureException("Entra sign-in failed.");
        }
    }

    private async Task LogoutAsync(CommandContext context)
    {
        var profile = await FindProfileAsync(context);
        EnsureUserSignIn(profile);
        await authentication(profile).SignOutAsync(profile, context.CancellationToken);
        await context.WriteStatusAsync($"Signed out of {profile.Name}.", profile.Name);
    }

    private async Task WhoAmIAsync(CommandContext context)
    {
        var profile = await FindProfileAsync(context);
        var appAuthentication = profile.AppAuthentication;
        var connection = appAuthentication is null ? dataverse(profile) : appDataverse(appAuthentication);
        WhoAmIResult result;
        try
        {
            result = await connection.WhoAmIAsync(profile, context.CancellationToken);
        }
        catch (SignInRequiredException)
        {
            throw appAuthentication is null ? new CliFailure(3, "auth.sign_in_required", "Sign-in is required.",
                [$"Run 'xrmtools env login --env \"{profile.Name}\"' and retry."]) :
                new CliFailure(3, "auth.rejected_app", "Dataverse rejected the application token.",
                    ["Check the tenant and the application's Dataverse user and security roles."]);
        }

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
        IEnvironmentProfileStore profiles, CommandContext context, string? explicitName = null)
    {
        var selected = explicitName ?? context.Options.GetValueOrDefault("--env")
            ?? await profiles.GetCurrentNameAsync(context.CancellationToken);
        if (selected is null)
            throw new ConnectionConfigurationException("No current environment. Run 'xrmtools env use <profile>' or specify --env.");
        var name = EnvironmentProfile.ValidateName(selected);
        return await profiles.FindAsync(name, context.CancellationToken)
            ?? throw new ProfileNotFoundException($"Environment '{name}' does not exist. Run 'xrmtools env list'.");
    }
}
