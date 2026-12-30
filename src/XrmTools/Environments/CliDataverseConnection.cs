#nullable enable
namespace XrmTools.Environments;

using System;
using System.ComponentModel.Composition;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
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
internal sealed class CliDataverseConnection(AuthenticationCoordinator coordinator, CliWebApiTransport transport) : IDataverseConnection
{
    internal static Guid RequireProfileId(DataverseEnvironment environment) => environment.ProfileId
        ?? throw new CliBackendException("profileNotFound", "The environment was removed or replaced. Select an environment and retry.");

    public Task<string> PrepareAsync(DataverseEnvironment environment, bool allowInteraction, CancellationToken token) =>
        coordinator.PrepareAsync(environment, allowInteraction, token);

    public async Task<HttpResponseMessage> SendAsync(DataverseEnvironment environment, HttpRequestMessage request,
        bool allowInteraction, CancellationToken token, string? binding = null)
    {
        // Anything but a read may change Dataverse. Once one is sent, this gesture never starts another sign-in.
        var gesture = request.Method == HttpMethod.Get || request.Method == HttpMethod.Head ? null : AuthenticationGesture.Current;
        try
        {
            var response = await transport.SendAsync(environment, request, token, binding).ConfigureAwait(false);
            gesture?.MarkWritesStarted();
            return response;
        }
        catch (CliBackendException error) when (error.Code == "signInRequired" && error.IsReplayable && binding is null)
        {
            // Only a deliberate user action may recover. Automatic work reports the requirement without prompting.
            if (!allowInteraction || AuthenticationGesture.Current is null)
                throw coordinator.ReportSignInRequired(environment, error);
            // Nothing reached Dataverse and no request content was read, so the same request can be sent again.
            await coordinator.PrepareAsync(environment, true, token).ConfigureAwait(false);
            try { return await transport.SendAsync(environment, request, token).ConfigureAwait(false); }
            finally { gesture?.MarkWritesStarted(); }
        }
        catch (CliBackendException error) when (error.Code == "signInRequired" && binding is not null)
        {
            if (error.Outcome != "notDispatched")
                gesture?.MarkWritesStarted();
            var reported = coordinator.ReportSignInRequired(environment, error);
            if (gesture?.WritesStarted == true)
                throw AuthenticationCoordinator.RequiredAfterWrites(error);
            throw reported;
        }
        catch (CliBackendException error) when (error.Code != "signInRequired" && AuthenticationCoordinator.IsApplication(environment) &&
            AuthenticationCoordinator.IsAuthenticationFailure(error))
        {
            // Application credentials cannot be fixed by signing in. Record it so the environment's status can say so.
            coordinator.Report(environment, error);
            if (error.Outcome != "notDispatched")
                gesture?.MarkWritesStarted();
            throw;
        }
        catch (Exception error) when (gesture is not null && !(error is CliBackendException { Outcome: "notDispatched" }))
        {
            gesture.MarkWritesStarted();
            throw;
        }
    }
}