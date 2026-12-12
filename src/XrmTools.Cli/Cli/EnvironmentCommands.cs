using System.Text.Json;
using System.Text.Json.Serialization;
using XrmTools.Connections;

namespace XrmTools.Cli;

internal sealed class EnvironmentCommands(Lazy<IEnvironmentProfileStore> profiles,
    Func<EnvironmentProfile, IEnvironmentAuthentication> authentication, Func<EnvironmentProfile, IDataverseConnection> dataverse,
    Func<AppAuthenticationProfile, IDataverseConnection> appDataverse,
    Func<EnvironmentProfile, Func<string, Task>, CancellationToken, Task<WhoAmIResult>> testProfile)
{
    private const string AppAuthModes = "<federated|certificate|client-secret>";

    public CliGroup Group => new("env", "Manage Dataverse connections.",
    [
        new("add", "Save an environment. For user sign-in, use --no-login to skip signing in now.", "name",
            [new("--url", "<url>"), new("--auth", AppAuthModes, Required: false),
                new("--credentials", "<prefix>", Required: false), new("--no-login", null, Required: false)], AddAsync),
        new("test", "Test an unsaved environment and display its Dataverse identity.", "name",
            [new("--url", "<url>"), new("--auth", AppAuthModes, Required: false),
                new("--credentials", "<prefix>", Required: false)], TestAsync),
        new("rename", "Rename a saved environment.", "name", [new("--to", "<name>")], RenameAsync),
        new("use", "Select the current environment.", "name", [], UseAsync),
        new("remove", "Remove a saved environment.", "name", [], RemoveAsync),
        new("list", "List saved environments.", null, [], ListAsync),
        new("login", "Sign in with Microsoft Entra. Defaults to the system browser.", null,
            [new("--environment", "<name>", Required: false), new("--method", "<browser|device-code|wam>", Required: false)], LoginAsync),
        new("logout", "Clear this profile's local sign-in.", null,
            [new("--environment", "<name>", Required: false)], LogoutAsync),
        new("whoami", "Show the Dataverse user, business unit, and organization IDs.", null,
            [new("--environment", "<name>", Required: false), new("--output", "<text|json>", Required: false)], WhoAmIAsync)
    ], Alias: "environment");

    private async Task AddAsync(CommandContext context)
    {
        var profile = CreateDraft(context);
        await profiles.Value.AddAsync(profile, context.CancellationToken);
        await context.WriteLineAsync($"Added {profile.Name}\t{profile.OrganizationUrl}");
        if (profile.AppAuthentication is null && !context.Options.ContainsKey("--no-login"))
        {
            await SignInAsync(context, profile, InteractiveSignInMethod.Automatic);
            await SelectAsync(context, profile);
        }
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
        var result = await testProfile(CreateDraft(context),
            message => context.Error.WriteLineAsync(message.AsMemory(), context.CancellationToken), context.CancellationToken);
        await context.WriteLineAsync(JsonSerializer.Serialize(result, OutputJson.Default.WhoAmIResult));
    }

    private async Task RenameAsync(CommandContext context)
    {
        var newName = context.Options["--to"];
        await profiles.Value.RenameAsync(context.Argument!, newName, context.CancellationToken);
        await context.WriteLineAsync($"Renamed {context.Argument} to {newName}.");
    }

    private async Task RemoveAsync(CommandContext context)
    {
        var profile = await FindProfileAsync(context, context.Argument);
        await profiles.Value.RemoveAsync(profile, context.CancellationToken);
        await context.WriteLineAsync($"Removed {profile.Name}.");
    }

    private async Task UseAsync(CommandContext context)
    {
        var profile = await FindProfileAsync(context, context.Argument);
        await SelectAsync(context, profile);
    }

    private async Task SelectAsync(CommandContext context, EnvironmentProfile profile)
    {
        await profiles.Value.SetCurrentAsync(profile, context.CancellationToken);
        await context.WriteLineAsync($"Current environment: {profile.Name}");
    }

    private async Task ListAsync(CommandContext context)
    {
        var entries = await profiles.Value.ListAsync(context.CancellationToken);
        var current = await profiles.Value.GetCurrentNameAsync(context.CancellationToken);
        foreach (var profile in entries)
        {
            var marker = string.Equals(current, profile.Name, StringComparison.OrdinalIgnoreCase) ? "* " : "";
            await context.WriteLineAsync($"{marker}{profile.Name}\t{profile.OrganizationUrl}");
        }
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
            _ => throw new ConnectionConfigurationException("Use --method browser, --method device-code, or --method wam.")
        };
        await SignInAsync(context, profile, method);
    }

    private async Task SignInAsync(CommandContext context, EnvironmentProfile profile, InteractiveSignInMethod method)
    {
        await authentication(profile).SignInAsync(profile, method,
            message => context.Error.WriteLineAsync(message.AsMemory(), context.CancellationToken), context.CancellationToken);
        await context.WriteLineAsync($"Signed in to {profile.Name}.");
    }

    private async Task LogoutAsync(CommandContext context)
    {
        var profile = await FindProfileAsync(context);
        EnsureUserSignIn(profile);
        await authentication(profile).SignOutAsync(profile, context.CancellationToken);
        await context.WriteLineAsync($"Signed out of {profile.Name}.");
    }

    private async Task WhoAmIAsync(CommandContext context)
    {
        var format = context.Options.GetValueOrDefault("--output", "text");
        if (format is not ("text" or "json"))
            throw new ConnectionConfigurationException("Use --output text or --output json.");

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
            throw new ConnectionException(appAuthentication is null
                ? $"Run 'xrmtools env login --environment {profile.Name}' and retry."
                : "Dataverse rejected the application token. Check the tenant and the application's Dataverse user and security roles.");
        }

        var rendered = format == "json"
            ? JsonSerializer.Serialize(result, OutputJson.Default.WhoAmIResult)
            : $"User ID: {result.UserId:D}\nBusiness unit ID: {result.BusinessUnitId:D}\nOrganization ID: {result.OrganizationId:D}";
        await context.WriteLineAsync(rendered);
    }

    private static AppCredentialKind? ParseAppAuth(string? auth) => auth switch
    {
        null => null,
        "federated" => AppCredentialKind.Federated,
        "certificate" => AppCredentialKind.Certificate,
        "client-secret" => AppCredentialKind.ClientSecret,
        _ => throw new ConnectionConfigurationException("Use --auth federated, --auth certificate, or --auth client-secret.")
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
        var selected = explicitName ?? context.Options.GetValueOrDefault("--environment")
            ?? await profiles.GetCurrentNameAsync(context.CancellationToken);
        if (selected is null)
            throw new ConnectionConfigurationException("No current environment. Run 'xrmtools env use <name>' or specify --environment.");
        var name = EnvironmentProfile.ValidateName(selected);
        return await profiles.FindAsync(name, context.CancellationToken)
            ?? throw new ConnectionConfigurationException($"Environment '{name}' does not exist. Run 'xrmtools env list'.");
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(WhoAmIResult))]
internal sealed partial class OutputJson : JsonSerializerContext;
