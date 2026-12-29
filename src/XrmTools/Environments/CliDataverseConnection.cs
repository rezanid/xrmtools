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
    /// <summary>
    /// Authenticates silently, or interactively when allowed, and returns an opaque binding to the environment's current
    /// profile, identity and sign-in revision. It sends no Dataverse request.
    /// </summary>
    Task<string> PrepareAsync(DataverseEnvironment environment, bool allowInteraction, CancellationToken token);

    /// <summary>
    /// Sends one Dataverse request. With a <paramref name="binding"/>, the backend refuses to send it if the environment,
    /// identity or sign-in changed since <see cref="PrepareAsync"/>; the request is never retried.
    /// </summary>
    Task<HttpResponseMessage> SendAsync(DataverseEnvironment environment, HttpRequestMessage request,
        bool allowInteraction, CancellationToken token, string? binding = null);
}

[Export]
[Export(typeof(IDataverseConnection))]
[method: ImportingConstructor]
internal sealed class CliDataverseConnection(CliBackendClient backend, CliWebApiTransport transport) : IDataverseConnection
{
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> signInLocks = new();

    internal static Guid RequireProfileId(DataverseEnvironment environment) => environment.ProfileId
        ?? throw new CliBackendException("profileNotFound", "The environment was removed or replaced. Select an environment and retry.");

    public async Task<string> PrepareAsync(DataverseEnvironment environment, bool allowInteraction, CancellationToken token)
    {
        var id = RequireProfileId(environment);
        try { return await ReadBindingAsync(environment, id, token).ConfigureAwait(false); }
        catch (CliBackendException error) when (allowInteraction && error.Code == "signInRequired")
        {
            var gate = signInLocks.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                try { return await ReadBindingAsync(environment, id, token).ConfigureAwait(false); }
                catch (CliBackendException retry) when (retry.Code == "signInRequired")
                {
                    var options = await GeneralOptions.GetLiveInstanceAsync();
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                    var shell = await VS.GetServiceAsync<SVsUIShell, IVsUIShell>();
                    var owner = shell is not null && shell.GetDialogOwnerHwnd(out var handle) == 0 ? handle : IntPtr.Zero;
                    // The sign-in reply carries the new binding, so no separate identity request follows.
                    async Task<string> SignInAsync(string method) => (await backend.CallAsync("auth.signIn", new
                    {
                        profileId = id, organizationUrl = environment.Url,
                        signInMethod = method, ownerWindow = owner.ToInt64()
                    }, token).ConfigureAwait(false)).GetProperty("binding").GetString()!;
                    try { return await SignInAsync(options.UseWindowsAccountManager && owner != IntPtr.Zero ? "wam" : "browser").ConfigureAwait(false); }
                    catch (CliBackendException failure) when (failure.Code == "wamUnavailable")
                    {
                        return await SignInAsync("browser").ConfigureAwait(false);
                    }
                }
            }
            finally { gate.Release(); }
        }
    }

    private async Task<string> ReadBindingAsync(DataverseEnvironment environment, Guid id, CancellationToken token)
    {
        var reply = await backend.CallAsync("auth.prepare", new
        {
            profileId = id, organizationUrl = environment.Url
        }, token).ConfigureAwait(false);
        return reply.GetProperty("binding").GetString()!;
    }

    public async Task<HttpResponseMessage> SendAsync(DataverseEnvironment environment, HttpRequestMessage request,
        bool allowInteraction, CancellationToken token, string? binding = null)
    {
        try { return await transport.SendAsync(environment, request, token, binding).ConfigureAwait(false); }
        catch (CliBackendException error) when (allowInteraction && binding is null && error.Code == "signInRequired" && error.IsReplayable)
        {
            // Nothing reached Dataverse and no request content was read, so the same request can be sent again.
            await PrepareAsync(environment, true, token).ConfigureAwait(false);
            return await transport.SendAsync(environment, request, token).ConfigureAwait(false);
        }
    }
}