#nullable enable
namespace XrmTools.Environments;

using Community.VisualStudio.Toolkit;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Settings;
using Microsoft.VisualStudio.Settings;
using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using XrmTools.Authentication;
using XrmTools.Options;
using XrmTools.Tokens;

internal sealed record CliProfileCatalog(Guid Revision, Guid? CurrentId, CliEnvironmentProfile[] Profiles, string[]? VsixImports)
{
    public CliEnvironmentProfile? Current => CurrentId is { } id ? Profiles.FirstOrDefault(profile => profile.Id == id) : null;
}

internal sealed record CliEnvironmentProfile(string Name, string OrganizationUrl, CliAppAuthentication? AppAuthentication, CliUserAuthentication? UserAuthentication)
{
    /// <summary>The saved profile identity. Null for a new or draft profile; the backend assigns it on save.</summary>
    public Guid? Id { get; init; }

    public DataverseEnvironment ToEnvironment()
    {
        var app = AppAuthentication;
        var client = app?.ClientId ?? UserAuthentication?.ClientId;
        var tenant = app?.TenantId ?? UserAuthentication?.TenantId;
        var certificate = app?.CertificateStorePath;
        var secret = app?.Kind == 3
            ? (app.SecretReference ?? new CliCredentialReference(1, app.Credentials + "_CLIENT_SECRET")).ToToken()
            : null;
        var auth = new AuthenticationParameters
        {
            Resource = OrganizationUrl, ClientId = client?.ToString("D"),
            Tenant = tenant?.ToString("D"), ClientSecret = secret,
            CertificateThumbprint = certificate?.Substring(certificate.LastIndexOf('\\') + 1)
        };
        return new DataverseEnvironment { Name = Name, ConnectionString = auth.Build(), ProfileId = Id };
    }
}
internal sealed record CliUserAuthentication(Guid? ClientId, Guid? TenantId);
internal sealed record CliAppAuthentication(int Kind, Guid ClientId, Guid? TenantId, string Credentials,
    CliCredentialReference? SecretReference, string? CertificateStorePath);
internal sealed record CliCredentialReference(int Source, string Name)
{
    public string ToToken() => Source == 1 ? $"{{env:{Name}}}" : $"{{cred:{Name}:password}}";
}

internal interface IEnvironmentProfileEditor
{
    Task<CliProfileCatalog> ReadAsync(CancellationToken token = default);
    Task SaveAsync(Guid revision, CliEnvironmentProfile[] profiles, int? currentIndex, CancellationToken token = default);
    Task TestAsync(string? name, string? connectionString, CliEnvironmentProfile? original, IntPtr owner, bool useWam, CancellationToken token);
    Task SignOutAsync(Guid profileId, CancellationToken token = default);
    CliEnvironmentProfile CreateDraft(string? name, string? connectionString, CliEnvironmentProfile? original = null,
        string? temporaryCredential = null);
}

[Export]
[Export(typeof(IEnvironmentProfileEditor))]
[method: ImportingConstructor]
internal sealed class CliEnvironmentProfiles(ICliBackend backend, ICredentialManager credentials, ITokenExpanderService tokens) : IEnvironmentProfileEditor
{
    private static readonly JsonSerializerOptions Wire = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly Regex NamePattern = new(@"\A[\p{L}\p{Nd}][\p{L}\p{Nd} _-]{0,63}(?<! )\z", RegexOptions.CultureInvariant);
    private static readonly Regex UrlPattern = new(@"\Ahttps://[A-Za-z0-9.-]+\.[A-Za-z0-9.-]+(?::443)?/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private readonly SemaphoreSlim import = new(1, 1);
    private bool imported;

    private Task<JsonElement> Call(string operation, object arguments, CancellationToken token) =>
        backend.CallAsync(operation, arguments, null, token);

    public async Task<CliProfileCatalog> ReadAsync(CancellationToken token = default)
    {
        var catalog = await ReadCatalogAsync(token).ConfigureAwait(false);
        if (Volatile.Read(ref imported))
            return catalog;

        await import.WaitAsync(token).ConfigureAwait(false);
        try
        {
            catalog = await ReadCatalogAsync(token).ConfigureAwait(false);
            if (Volatile.Read(ref imported))
                return catalog;
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            var storage = new ShellSettingsManager(ServiceProvider.GlobalProvider)
                .GetApplicationDataFolder(ApplicationDataFolder.LocalSettings);
            using var sha = SHA256.Create();
            var source = new Guid(sha.ComputeHash(Encoding.UTF8.GetBytes(storage.ToUpperInvariant())).Take(16).ToArray()).ToString("N");
            if (catalog.VsixImports?.Contains(source, StringComparer.Ordinal) == true)
            {
                Volatile.Write(ref imported, true);
                return catalog;
            }
            var options = await GeneralOptions.GetLiveInstanceAsync().ConfigureAwait(false);
            var profiles = new List<CliEnvironmentProfile>();
            var skipped = new List<string>();
            foreach (var entry in options.Environments)
            {
                try { profiles.Add(CreateDraft(entry.Name, entry.ConnectionString)); }
                catch (ArgumentException)
                {
                    skipped.Add(entry.Name is { Length: > 0 } name && NamePattern.IsMatch(name) ? name : "(unnamed or invalid name)");
                }
            }
            var current = options.CurrentEnvironment;
            var currentProfile = profiles.FirstOrDefault(p => string.Equals(p.Name, current?.Name, StringComparison.OrdinalIgnoreCase))
                ?? DataverseEnvironmentProvider.MatchByUrl(profiles, current?.Url);
            var reply = await Call("profiles.importVsix", new
            {
                importSource = source, profiles = JsonSerializer.SerializeToElement(profiles, Wire),
                currentIndex = currentProfile is null ? (int?)null : profiles.IndexOf(currentProfile)
            }, token).ConfigureAwait(false);
            Volatile.Write(ref imported, true);
            var renamed = reply.GetProperty("renamedProfiles").EnumerateArray().Select(value => value.GetString()).ToArray();
            if (renamed.Length > 0 || skipped.Count > 0)
            {
                var message = (renamed.Length == 0 ? "" : $"Xrm Tools kept profiles with conflicting names under new names: {string.Join(", ", renamed)}. ") +
                    (skipped.Count == 0 ? "" : $"Some legacy profiles could not be imported: {string.Join(", ", skipped)}. Add them in Manage Environments if needed.");
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                var bar = await VS.InfoBar.CreateAsync(new InfoBarModel([new InfoBarTextSpan(message)], KnownMonikers.StatusWarning, true));
                if (bar is not null)
                    await bar.TryShowInfoBarUIAsync();
            }
            return reply.GetProperty("catalog").Deserialize<CliProfileCatalog>(Wire)!;
        }
        finally { import.Release(); }
    }

    private async Task<CliProfileCatalog> ReadCatalogAsync(CancellationToken token)
    {
        var reply = await Call("profiles.list", new { }, token).ConfigureAwait(false);
        return reply.GetProperty("catalog").Deserialize<CliProfileCatalog>(Wire)!;
    }

    public Task UseAsync(Guid profileId, CancellationToken token = default) =>
        Call("profiles.use", new { profileId }, token);

    /// <summary>
    /// Replaces the catalog. Rows keep their <see cref="CliEnvironmentProfile.Id"/> when edited or renamed; rows without an ID
    /// are new profiles, and saved profiles missing from <paramref name="profiles"/> are removed.
    /// </summary>
    public Task SaveAsync(Guid revision, CliEnvironmentProfile[] profiles, int? currentIndex, CancellationToken token = default) =>
        Call("profiles.save", new { revision, profiles = JsonSerializer.SerializeToElement(profiles, Wire), currentIndex }, token);

    public async Task TestAsync(string? name, string? connectionString, CliEnvironmentProfile? original, IntPtr owner, bool useWam,
        CancellationToken token)
    {
        var temporaryCredential = "XrmTools Dataverse Test " + Guid.NewGuid().ToString("N");
        var draft = CreateDraft(name, connectionString, original, temporaryCredential);
        Task SendTestAsync(string method) => Call("profiles.test", new
        {
            profile = JsonSerializer.SerializeToElement(draft, Wire), ownerWindow = owner.ToInt64(), signInMethod = method
        }, token);
        try { await SendTestAsync(useWam ? "wam" : "browser").ConfigureAwait(false); }
        catch (CliBackendException failure) when (failure.Code == "wamUnavailable")
        {
            await SendTestAsync("browser").ConfigureAwait(false);
        }
        finally
        {
            if (draft.AppAuthentication?.SecretReference?.Name == temporaryCredential)
                credentials.DeleteCredentials(temporaryCredential);
        }
    }

    public Task SignOutAsync(Guid profileId, CancellationToken token = default) =>
        Call("auth.signOut", new { profileId }, token);

    /// <summary>Validates an edited row. It keeps the original's ID, so the backend treats it as an edit, not a new profile.</summary>
    public CliEnvironmentProfile CreateDraft(string? name, string? connectionString, CliEnvironmentProfile? original = null,
        string? temporaryCredential = null) =>
        CreateProfile(name, connectionString, original, temporaryCredential) with { Id = original?.Id };

    private CliEnvironmentProfile CreateProfile(string? name, string? connectionString, CliEnvironmentProfile? original,
        string? temporaryCredential)
    {
        if (name is null || !NamePattern.IsMatch(name))
            throw new ArgumentException("Use 1 to 64 letters, digits, spaces, hyphens or underscores for the environment name. Start with a letter or digit.");
        if (!AuthenticationParameters.TryParse(connectionString, out var settings) ||
            !TryNormalizeUrl(tokens.ExpandTokens(settings.Resource), out var url))
            throw new ArgumentException("Use an HTTPS Dataverse organization root URL.");
        if (original is not null && AuthenticationParameters.TryParse(original.ToEnvironment().ConnectionString, out var old) &&
            settings.ClientId == old.ClientId && settings.Tenant == old.Tenant &&
            settings.ClientSecret == old.ClientSecret && settings.CertificateThumbprint == old.CertificateThumbprint)
            return original with { Name = name, OrganizationUrl = url };

        ValidateLegacyAuthentication(settings, url);
        var client = ParseGuid(tokens.ExpandTokens(settings.ClientId), "client ID");
        var tenant = string.IsNullOrWhiteSpace(settings.Tenant) ? null : ParseGuid(tokens.ExpandTokens(settings.Tenant), "tenant ID");
        if (!string.IsNullOrWhiteSpace(settings.ClientSecret))
        {
            var reference = ParseReference(settings.ClientSecret);
            if (reference is null)
            {
                if (settings.ClientSecret.IndexOf('{') >= 0)
                    throw new ArgumentException("Use a single environment-variable or Windows credential password reference.");
                var target = temporaryCredential ?? $"XrmTools Dataverse {client:D} {new Uri(url).Host} {name}";
                var existing = credentials.ReadCredentials(target).password;
                if (existing != settings.ClientSecret)
                {
                    if (!string.IsNullOrEmpty(existing))
                        target += " " + Guid.NewGuid().ToString("N");
                    credentials.SaveCredentials(target, client?.ToString("D") ?? "", settings.ClientSecret);
                }
                reference = new CliCredentialReference(2, target);
            }
            return new(name, url, new(3, client ?? throw new ArgumentException("Enter the Entra client ID."), tenant, "XRMTOOLS", reference, null), null);
        }
        if (!string.IsNullOrWhiteSpace(settings.CertificateThumbprint))
        {
            var thumbprint = tokens.ExpandTokens(settings.CertificateThumbprint).Replace(" ", "");
            if (!Regex.IsMatch(thumbprint, @"\A[0-9a-fA-F]{40}\z"))
                throw new ArgumentException("Use a 40-digit Windows certificate thumbprint.");
            return new(name, url, new(2, client ?? throw new ArgumentException("Enter the Entra client ID."), tenant, "XRMTOOLS", null,
                @"Cert:\CurrentUserOrLocalMachine\My\" + thumbprint), null);
        }
        if (client?.ToString("D") == AuthenticationParameters.DefaultClientId)
            client = null;
        return new(name, url, null, client is null && tenant is null ? null : new(client, tenant));
    }

    private static void ValidateLegacyAuthentication(AuthenticationParameters settings, string url)
    {
        if (settings.UseDeviceFlow ||
            !string.IsNullOrEmpty(settings.Authority) &&
                !string.Equals(settings.Authority.TrimEnd('/'), $"https://login.microsoftonline.com/{settings.Tenant}",
                    StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(settings.RedirectUri) &&
                !string.Equals(settings.RedirectUri, AuthenticationParameters.DefaultRedirectUrl, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(settings.RedirectUri.TrimEnd('/'), "http://localhost", StringComparison.OrdinalIgnoreCase) ||
            !settings.Scopes.SequenceEqual(new[] { url + ".default" }, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("This environment uses custom sign-in settings that cannot be represented by a Visual Studio profile.");
    }

    private static Guid? ParseGuid(string? text, string label)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        if (Guid.TryParse(text, out var value) && value != Guid.Empty)
            return value;
        throw new ArgumentException($"Use a valid Entra {label}.");
    }

    internal static CliCredentialReference? ParseReference(string value)
    {
        if (value.StartsWith("{env:", StringComparison.Ordinal) && value.EndsWith("}", StringComparison.Ordinal))
        {
            var name = value.Substring(5, value.Length - 6);
            if (!string.IsNullOrWhiteSpace(name) && name.IndexOfAny(['{', '}', '=']) < 0 && !name.Any(char.IsControl))
                return new(1, name);
        }
        if (value.StartsWith("{cred:", StringComparison.Ordinal) && value.EndsWith(":password}", StringComparison.Ordinal))
        {
            var name = value.Substring(6, value.Length - 16);
            if (!string.IsNullOrWhiteSpace(name) && name.IndexOfAny(['{', '}']) < 0 && !name.Any(char.IsControl))
                return new(2, name);
        }
        return null;
    }

    internal static bool TryNormalizeUrl(string? value, out string url)
    {
        if (value is not null && UrlPattern.IsMatch(value) && Uri.TryCreate(value, UriKind.Absolute, out var link) &&
            link.HostNameType == UriHostNameType.Dns && !link.IsLoopback && !link.Host.EndsWith(".", StringComparison.Ordinal))
        {
            url = link.GetLeftPart(UriPartial.Authority) + "/";
            return true;
        }
        url = "";
        return false;
    }
}
