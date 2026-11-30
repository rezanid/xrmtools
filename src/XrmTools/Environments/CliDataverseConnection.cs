#nullable enable
namespace XrmTools.Environments;

using Community.VisualStudio.Toolkit;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using System;
using System.Collections.Concurrent;
using System.ComponentModel.Composition;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using XrmTools.Options;
using XrmTools.WebApi;

internal interface IDataverseConnection
{
    Task<string?> GetPrincipalAsync(DataverseEnvironment environment, bool allowInteraction, CancellationToken token);
    Task<HttpResponseMessage> SendAsync(DataverseEnvironment environment, HttpRequestMessage request,
        bool allowInteraction, CancellationToken token, string? expectedPrincipal = null);
}

[Export]
[Export(typeof(IDataverseConnection))]
[method: ImportingConstructor]
internal sealed class CliDataverseConnection(CliBackendClient backend, CliWebApiTransport transport) : IDataverseConnection
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> signInLocks = new(StringComparer.OrdinalIgnoreCase);

    public async Task<string?> GetPrincipalAsync(DataverseEnvironment environment, bool allowInteraction, CancellationToken token)
    {
        try { return await ReadPrincipalAsync(environment, token).ConfigureAwait(false); }
        catch (CliBackendException error) when (allowInteraction && error.Code == "signInRequired")
        {
            var gate = signInLocks.GetOrAdd(environment.Name!, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                try { return await ReadPrincipalAsync(environment, token).ConfigureAwait(false); }
                catch (CliBackendException retry) when (retry.Code == "signInRequired")
                {
                    var options = await GeneralOptions.GetLiveInstanceAsync();
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                    var shell = await VS.GetServiceAsync<SVsUIShell, IVsUIShell>();
                    var owner = shell is not null && shell.GetDialogOwnerHwnd(out var handle) == 0 ? handle : IntPtr.Zero;
                    Task SignInAsync(string method) => backend.CallAsync("auth.signIn", new
                    {
                        environment = environment.Name, organizationUrl = environment.Url,
                        signInMethod = method, ownerWindow = owner.ToInt64()
                    }, token);
                    try { await SignInAsync(options.UseWindowsAccountManager && owner != IntPtr.Zero ? "wam" : "browser").ConfigureAwait(false); }
                    catch (CliBackendException failure) when (failure.Code == "wamUnavailable")
                    {
                        await SignInAsync("browser").ConfigureAwait(false);
                    }
                    return await ReadPrincipalAsync(environment, token).ConfigureAwait(false);
                }
            }
            finally { gate.Release(); }
        }
    }

    private async Task<string?> ReadPrincipalAsync(DataverseEnvironment environment, CancellationToken token)
    {
        var reply = await backend.CallAsync("auth.identity", new
        {
            environment = environment.Name, organizationUrl = environment.Url
        }, token).ConfigureAwait(false);
        return reply.TryGetProperty("principal", out var principal) ? principal.GetString() : null;
    }

    public async Task<HttpResponseMessage> SendAsync(DataverseEnvironment environment, HttpRequestMessage request,
        bool allowInteraction, CancellationToken token, string? expectedPrincipal = null)
    {
        try { return await transport.SendAsync(environment, request, token, expectedPrincipal).ConfigureAwait(false); }
        catch (CliBackendException error) when (allowInteraction && expectedPrincipal is null && error.Code == "signInRequired")
        {
            // The backend requests authentication before opening the upload pipe or sending HTTP.
            await GetPrincipalAsync(environment, true, token).ConfigureAwait(false);
            return await transport.SendAsync(environment, request, token).ConfigureAwait(false);
        }
    }
}
