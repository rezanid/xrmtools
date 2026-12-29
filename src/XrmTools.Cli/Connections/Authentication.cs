using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Broker;
using Microsoft.Identity.Client.Extensions.Msal;

namespace XrmTools.Connections;

public enum InteractiveSignInMethod
{
    Browser,
    DeviceCode,
    Wam,
    Automatic
}

public sealed record AccessTokenLease(string Value, DateTimeOffset ExpiresOn)
{
    public string? Principal { get; init; }

    /// <summary>The signed-in account's display name for a delegated token, when safe to show. Never a token or object ID.</summary>
    public string? Account { get; init; }

    public override string ToString() => nameof(AccessTokenLease);
}

public interface IEnvironmentAccessTokenProvider
{
    Task<string> GetAccessTokenAsync(EnvironmentProfile profile, CancellationToken cancellationToken);

    async Task<AccessTokenLease> GetTokenLeaseAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
        new(await GetAccessTokenAsync(profile, cancellationToken).ConfigureAwait(false), DateTimeOffset.MinValue);
}

public interface IDataverseRequestSender : IEnvironmentAccessTokenProvider
{
    Task<HttpResponseMessage> SendAsync(EnvironmentProfile profile, HttpRequestMessage request,
        CancellationToken cancellationToken, string? expectedPrincipal = null, Func<Task>? readyToSend = null);
}

public interface IEnvironmentAuthentication : IEnvironmentAccessTokenProvider
{
    Task SignInAsync(EnvironmentProfile profile, InteractiveSignInMethod method, Func<string, Task> showInstructions, CancellationToken cancellationToken);
    Task SignInAsync(EnvironmentProfile profile, InteractiveSignInMethod method, Func<string, Task> showInstructions,
        CancellationToken cancellationToken, nint ownerWindow) => SignInAsync(profile, method, showInstructions, cancellationToken);

    Task SignOutAsync(EnvironmentProfile profile, CancellationToken cancellationToken);
}

public sealed record EntraPublicClientSettings(Guid ClientId, Guid TenantId, bool WamEnabled = false);

public sealed class MsalEnvironmentAuthentication(EntraPublicClientSettings settings, string cacheDirectory)
    : IEnvironmentAuthentication
{
    public Task SignInAsync(EnvironmentProfile profile, InteractiveSignInMethod method, Func<string, Task> showInstructions,
        CancellationToken cancellationToken) => SignInAsync(profile, method, showInstructions, cancellationToken, 0);

    public async Task SignInAsync(EnvironmentProfile profile, InteractiveSignInMethod method, Func<string, Task> showInstructions,
        CancellationToken cancellationToken, nint ownerWindow)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var window = method == InteractiveSignInMethod.Wam ||
                (method == InteractiveSignInMethod.Automatic && settings.WamEnabled)
                ? (ownerWindow != 0 ? ValidateOwnerWindow(ownerWindow) : GetBrokerWindow())
                : IntPtr.Zero;
            if (method == InteractiveSignInMethod.Automatic)
                method = window != IntPtr.Zero ? InteractiveSignInMethod.Wam : InteractiveSignInMethod.Browser;
            if (method == InteractiveSignInMethod.Wam && window == IntPtr.Zero)
                throw new AuthenticationMethodUnavailableException("WAM requires an interactive Windows owner window. Use browser sign-in if a window is unavailable.");

            Directory.CreateDirectory(cacheDirectory);
            var cacheKey = CacheKey(profile);

            // Serialize interactive account changes across processes for the same profile.
            using var loginLock = OpenLoginLock(cacheKey);
            var app = await CreateClientAsync(cacheKey, verifyPersistence: true, method == InteractiveSignInMethod.Wam, window, cancellationToken).ConfigureAwait(false);
            var scopes = Scopes(profile);
            var result = method switch
            {
                InteractiveSignInMethod.Browser => await app.AcquireTokenInteractive(scopes)
                    .WithUseEmbeddedWebView(false)
                    .WithSystemWebViewOptions(new SystemWebViewOptions { HtmlMessageSuccess = BrowserSignInPage.Html })
                    .WithPrompt(Prompt.SelectAccount)
                    .ExecuteAsync(cancellationToken).ConfigureAwait(false),
                InteractiveSignInMethod.Wam => await app.AcquireTokenInteractive(scopes)
                    .WithPrompt(Prompt.SelectAccount)
                    .ExecuteAsync(cancellationToken).ConfigureAwait(false),
                InteractiveSignInMethod.DeviceCode => await app.AcquireTokenWithDeviceCode(scopes, code => showInstructions(code.Message))
                    .ExecuteAsync(cancellationToken).ConfigureAwait(false),
                _ => throw new ArgumentOutOfRangeException(nameof(method))
            };

            var brokerAccountPath = BrokerAccountPath(cacheKey);
            if (method == InteractiveSignInMethod.Wam)
            {
                await RememberBrokerAccountAsync(brokerAccountPath, result.Account.HomeAccountId.Identifier, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            foreach (var account in await app.GetAccountsAsync().ConfigureAwait(false))
            {
                if (account.HomeAccountId.Identifier != result.Account.HomeAccountId.Identifier)
                    await app.RemoveAsync(account).ConfigureAwait(false);
            }
            File.Delete(brokerAccountPath);
        }
        catch (MsalCachePersistenceException)
        {
            throw CacheUnavailable();
        }
        catch (MsalException exception) when (exception.ErrorCode == MsalError.AuthenticationCanceledError)
        {
            throw new SignInCancelledException();
        }
        catch (MsalException exception) when (method == InteractiveSignInMethod.Wam)
        {
            throw new WamSignInException(MsalFailures.Classify(exception, WamSignInException.FailureMessage, application: false));
        }
        catch (MsalException exception)
        {
            throw MsalFailures.Classify(exception, method switch
            {
                InteractiveSignInMethod.Browser => "Entra browser sign-in failed. Check the desktop browser, localhost redirect URI, and consent.",
                _ => "Entra sign-in failed. Check the app registration, consent, and device-code policy."
            }, application: false);
        }
    }

    public async Task<string> GetAccessTokenAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
        (await GetTokenLeaseAsync(profile, cancellationToken).ConfigureAwait(false)).Value;

    public async Task<AccessTokenLease> GetTokenLeaseAsync(EnvironmentProfile profile, CancellationToken cancellationToken)
    {
        string? knownAccount = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(cacheDirectory))
                throw new SignInRequiredException(SignInRequirement.NoSession);

            var cacheKey = CacheKey(profile);
            var brokerAccountPath = BrokerAccountPath(cacheKey);
            if (File.Exists(brokerAccountPath))
            {
                if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063))
                    throw new SignInRequiredException(SignInRequirement.AccountUnavailable);

                var accountId = await File.ReadAllTextAsync(brokerAccountPath, cancellationToken).ConfigureAwait(false);
                var broker = await CreateClientAsync(cacheKey, verifyPersistence: false, useWam: true, IntPtr.Zero, cancellationToken)
                    .ConfigureAwait(false);
                var account = await broker.GetAccountAsync(accountId).ConfigureAwait(false)
                    ?? throw new SignInRequiredException(SignInRequirement.AccountUnavailable);
                knownAccount = account.Username;
                var brokerResult = await broker.AcquireTokenSilent(Scopes(profile), account).ExecuteAsync(cancellationToken)
                    .ConfigureAwait(false);
                return CreateLease(brokerResult);
            }

            var app = await CreateClientAsync(cacheKey, verifyPersistence: false, useWam: false, IntPtr.Zero, cancellationToken)
                .ConfigureAwait(false);
            // Each profile has its own cache. Never pick an arbitrary account if a previous login was interrupted.
            var accounts = (await app.GetAccountsAsync().ConfigureAwait(false)).Take(2).ToArray();
            cancellationToken.ThrowIfCancellationRequested();
            if (accounts.Length != 1)
                throw new SignInRequiredException(accounts.Length == 0 ? SignInRequirement.NoSession : SignInRequirement.AccountAmbiguous);

            knownAccount = accounts[0].Username;
            var result = await app.AcquireTokenSilent(Scopes(profile), accounts[0])
                .ExecuteAsync(cancellationToken).ConfigureAwait(false);
            return CreateLease(result);
        }
        catch (MsalUiRequiredException exception)
        {
            throw MsalFailures.SignInRequired(exception, knownAccount);
        }
        catch (MsalCachePersistenceException)
        {
            throw CacheUnavailable();
        }
        catch (MsalException exception)
        {
            throw MsalFailures.Classify(exception, "Silent Entra token acquisition failed. Check connectivity or sign in again.",
                application: false);
        }
    }

    private static AccessTokenLease CreateLease(AuthenticationResult result)
    {
        var account = result.Account?.HomeAccountId?.Identifier;
        var principal = string.IsNullOrWhiteSpace(account) || string.IsNullOrWhiteSpace(result.TenantId)
            ? null
            : $"user:{result.TenantId.ToLowerInvariant()}:{account.ToLowerInvariant()}";
        return new AccessTokenLease(result.AccessToken, result.ExpiresOn)
        {
            Principal = principal, Account = SignInRequiredException.DisplayAccount(result.Account?.Username)
        };
    }

    public async Task SignOutAsync(EnvironmentProfile profile, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Directory.Exists(cacheDirectory))
            return;

        var key = CacheKey(profile);
        using var loginLock = OpenLoginLock(key);
        try
        {
            var app = await CreateClientAsync(key, verifyPersistence: false, useWam: false, IntPtr.Zero, cancellationToken)
                .ConfigureAwait(false);
            foreach (var account in await app.GetAccountsAsync().ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                await app.RemoveAsync(account).ConfigureAwait(false);
            }
            File.Delete(BrokerAccountPath(key));
        }
        catch (MsalCachePersistenceException) { throw CacheUnavailable(); }
        catch (MsalException exception)
        {
            throw MsalFailures.Classify(exception, "Could not clear the local sign-in cache.", application: false);
        }
    }

    private FileStream OpenLoginLock(string cacheKey)
    {
        try
        {
            return new FileStream(Path.Combine(cacheDirectory, cacheKey + ".login.lock"),
                FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        }
        catch (IOException)
        {
            throw new AuthenticationFailureException(AuthenticationFailureKind.SignInInProgress,
                "Could not lock this sign-in cache. Finish any other login for this environment and try again.");
        }
    }

    private async Task<IPublicClientApplication> CreateClientAsync(string key, bool verifyPersistence, bool useWam,
        IntPtr window, CancellationToken cancellationToken)
    {
        var builder = PublicClientApplicationBuilder.Create(settings.ClientId.ToString("D"))
            .WithAuthority(AzureCloudInstance.AzurePublic, settings.TenantId.ToString("D"));

        if (useWam)
        {
            builder.WithDefaultRedirectUri().WithBroker(new BrokerOptions(BrokerOptions.OperatingSystems.Windows) { Title = "Xrm Tools" });
            if (window != IntPtr.Zero)
                builder.WithParentActivityOrWindow(() => window);
        }
        else
            builder.WithRedirectUri("http://localhost");

        var app = builder.Build();

        var helper = await CreateCacheHelperAsync(key).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (verifyPersistence)
            helper.VerifyPersistence();
        helper.RegisterCache(app.UserTokenCache);
        return app;
    }

    private Task<MsalCacheHelper> CreateCacheHelperAsync(string key)
    {
        var storage = new StorageCreationPropertiesBuilder(key + ".msal", cacheDirectory)
            .WithLinuxKeyring("com.xrmtools.cli", MsalCacheHelper.LinuxKeyRingDefaultCollection, "Xrm Tools CLI sign-in",
                new("CacheKey", key), new("Product", "XrmTools.Cli"))
            .WithMacKeyChain("com.xrmtools.cli", key)
            .Build();

        return MsalCacheHelper.CreateAsync(storage);
    }

    private string BrokerAccountPath(string cacheKey) => Path.Combine(cacheDirectory, cacheKey + ".wam-account");

    private static async Task RememberBrokerAccountAsync(string path, string accountId, CancellationToken cancellationToken)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temp, accountId, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private static nint ValidateOwnerWindow(nint window) =>
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063) && Environment.UserInteractive && IsWindow(window)
            ? window
            : throw new AuthenticationMethodUnavailableException("The WAM owner window is unavailable.");

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint window);

    private static IntPtr GetBrokerWindow()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063) || !Environment.UserInteractive)
            return IntPtr.Zero;

        var console = GetConsoleWindow();
        return console == IntPtr.Zero ? IntPtr.Zero : GetAncestor(console, 3 /* GA_ROOTOWNER */);
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetConsoleWindow();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);

    internal string CacheKey(EnvironmentProfile profile)
    {
        var identity = $"{Path.GetFullPath(cacheDirectory)}\n{settings.ClientId:D}\n{settings.TenantId:D}\n{profile.OrganizationUrl}";
        return profile.AuthenticationPartition + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    private static string[] Scopes(EnvironmentProfile profile) =>
        [profile.OrganizationUrl.GetLeftPart(UriPartial.Authority) + "/user_impersonation"];

    private static AuthenticationFailureException CacheUnavailable() =>
        new(AuthenticationFailureKind.StorageUnavailable, "Secure token storage is unavailable. Unlock your OS credential store and try again.");
}
