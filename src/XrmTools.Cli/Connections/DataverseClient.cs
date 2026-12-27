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
    public async Task<WhoAmIResult> WhoAmIAsync(EnvironmentProfile profile, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, DataverseWebApi.ApiRoot + "WhoAmI");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

        try
        {
            using var response = await new DataverseWebApi(http, authentication).SendAsync(profile, request, timeout.Token)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                throw new SignInRequiredException();
            if (response.StatusCode == HttpStatusCode.NotFound &&
                await IsDisabledOrganizationAsync(response.Content, timeout.Token).ConfigureAwait(false))
            {
                throw new DataverseResponseException(response,
                    "Dataverse reports that this environment is disabled (0x8004a104). Re-enable it in the Power Platform admin center or choose an active environment.", "0x8004a104");
            }
            if (!response.IsSuccessStatusCode)
                throw new DataverseResponseException(response, $"Dataverse WhoAmI failed (HTTP {(int)response.StatusCode}).");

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
            throw new DataverseNetworkException("The Dataverse WhoAmI request timed out.");
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            throw new DataverseNetworkException("The Dataverse WhoAmI request failed. Check the organization URL and connectivity.");
        }
    }
    private static async Task<bool> IsDisabledOrganizationAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (!string.Equals(content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            return false;

        // Read only a small error envelope. Keep arbitrary server text out of CLI output.
        var buffer = new byte[4096];
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var bytes = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(buffer.AsMemory(0, bytes));
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("error", out var error) &&
                error.ValueKind == JsonValueKind.Object &&
                error.TryGetProperty("code", out var code) &&
                code.ValueKind == JsonValueKind.String &&
                string.Equals(code.GetString(), "0x8004a104", StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException) { return false; }
    }

}

[JsonSerializable(typeof(WhoAmIResult))]
internal sealed partial class DataverseJson : JsonSerializerContext;
