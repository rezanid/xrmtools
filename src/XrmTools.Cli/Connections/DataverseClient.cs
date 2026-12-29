using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace XrmTools.Connections;

public sealed record WhoAmIResult(Guid UserId, Guid BusinessUnitId, Guid OrganizationId);

public interface IDataverseConnection
{
    Task<WhoAmIResult> WhoAmIAsync(EnvironmentProfile profile, CancellationToken cancellationToken);
}

public sealed class DataverseClient(HttpClient http, IEnvironmentAccessTokenProvider authentication) : IDataverseConnection
{
    public Task<WhoAmIResult> WhoAmIAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
        WhoAmIAsync((request, token) => new DataverseWebApi(http, authentication).SendAsync(profile, request, token), cancellationToken);

    /// <summary>Runs WhoAmI through a caller-supplied sender, for example one that enforces an operation binding.</summary>
    internal static async Task<WhoAmIResult> WhoAmIAsync(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, DataverseWebApi.ApiRoot + "WhoAmI");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

        try
        {
            using var response = await send(request, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                // A post-dispatch rejection keeps its status, request ID and service code; it is not a sign-in challenge.
                var code = await DataverseResponseException.ReadErrorCodeAsync(response.Content, timeout.Token).ConfigureAwait(false);
                throw new DataverseResponseException(response, code == DisabledOrganization
                    ? "Dataverse reports that this environment is disabled (0x8004a104). Re-enable it in the Power Platform admin center or choose an active environment."
                    : response.StatusCode == HttpStatusCode.Unauthorized
                        ? "Dataverse rejected the access token (HTTP 401)."
                        : $"Dataverse WhoAmI failed (HTTP {(int)response.StatusCode}).", code);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var result = await JsonSerializer.DeserializeAsync(stream, DataverseJson.Default.WhoAmIResult, timeout.Token)
                .ConfigureAwait(false);
            if (result is null || result.UserId == Guid.Empty || result.BusinessUnitId == Guid.Empty || result.OrganizationId == Guid.Empty)
                throw new JsonException();
            return result;
        }
        catch (JsonException)
        {
            throw new ConnectionException("Dataverse returned an invalid WhoAmI response.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new DataverseNetworkException("The Dataverse WhoAmI request timed out.", timedOut: true);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            throw new DataverseNetworkException("The Dataverse WhoAmI request failed. Check the organization URL and connectivity.");
        }
    }

    private const string DisabledOrganization = "0x8004a104";
}

[JsonSerializable(typeof(WhoAmIResult))]
internal sealed partial class DataverseJson : JsonSerializerContext;
