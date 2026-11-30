using XrmTools.Connections;

namespace XrmTools.Cli;

internal static class AppCredentialConfiguration
{
    public static AppAuthenticationProfile CreateProfile(AppCredentialKind kind, string? prefix)
    {
        if (prefix is null)
            throw new ConnectionConfigurationException("Specify --credentials <prefix> with --auth.");
        prefix = AppAuthenticationProfile.ValidateCredentials(prefix);

        var clientId = RequireId(prefix + "_CLIENT_ID");
        var tenantId = ReadId(prefix + "_TENANT_ID") ?? RequireId("XRMTOOLS_TENANT_ID");
        return new AppAuthenticationProfile(kind, clientId, tenantId, prefix);
    }

    public static IEnvironmentAccessTokenProvider CreateTokenProvider(HttpClient http, AppAuthenticationProfile profile,
        Func<string, string?>? readEnvironment = null, Func<string, string?>? readWindowsCredential = null)
    {
        readEnvironment ??= ReadCredentialVariable;
        readWindowsCredential ??= WindowsCredentialReader.ReadPassword;
        var prefix = profile.Credentials;
        var variable = prefix + (profile.Kind switch
        {
            AppCredentialKind.Federated => "_FEDERATED_TOKEN_FILE",
            AppCredentialKind.Certificate => "_CLIENT_CERTIFICATE_PATH",
            AppCredentialKind.ClientSecret => "_CLIENT_SECRET",
            _ => throw new ArgumentOutOfRangeException(nameof(profile))
        });
        var secretReference = profile.SecretReference;
        var credential = profile.Kind == AppCredentialKind.ClientSecret && secretReference is not null
            ? ReadSecret(secretReference, readEnvironment, readWindowsCredential)
            : profile.CertificateStorePath ?? readEnvironment(variable);
        if (string.IsNullOrWhiteSpace(credential))
            throw new MissingAppCredentialException(new(AppSecretSource.EnvironmentVariable, variable));

        var password = profile.Kind != AppCredentialKind.Certificate ? null
            : secretReference is null ? readEnvironment(prefix + "_CLIENT_CERTIFICATE_PASSWORD")
            : ReadSecret(secretReference, readEnvironment, readWindowsCredential);
        return new MsalAppTokenProvider(http, profile.ClientId, profile.TenantId, profile.Kind, credential, password);
    }

    private static string? ReadCredentialVariable(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (value is not null || !OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("XRMTOOLS_VS_HOST") != "1")
            return value;
        try { return Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User); }
        catch (System.Security.SecurityException) { return null; }
    }

    private static string ReadSecret(AppSecretReference reference, Func<string, string?> readEnvironment,
        Func<string, string?> readWindowsCredential)
    {
        if (reference.Source == AppSecretSource.EnvironmentVariable)
        {
            var value = readEnvironment(reference.Name);
            return !string.IsNullOrWhiteSpace(value) ? value
                : throw new MissingAppCredentialException(reference);
        }

        var password = readWindowsCredential(reference.Name);
        return !string.IsNullOrWhiteSpace(password) ? password
            : throw new MissingAppCredentialException(reference);
    }

    private static Guid RequireId(string variable) => ReadId(variable)
        ?? throw new ConnectionConfigurationException($"Set {variable} explicitly for app-only authentication.");

    public static Guid? ReadId(string variable)
    {
        var value = Environment.GetEnvironmentVariable(variable);
        if (value is null)
            return null;
        if (Guid.TryParse(value, out var id) && id != Guid.Empty)
            return id;
        throw new ConnectionConfigurationException($"Set {variable} to its Microsoft Entra GUID. See the CLI README for registration steps.");
    }
}
