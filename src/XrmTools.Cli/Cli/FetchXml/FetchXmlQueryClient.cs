using System.Net;
using System.Net.Http.Headers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using XrmTools.Connections;
using XrmTools.FetchXml;
using XrmTools.Sql;

namespace XrmTools.Cli.FetchXml;

internal sealed class FetchXmlQueryClient(BackendConnections connections, EnvironmentProfile profile)
{
    private const string Annotations =
        "odata.include-annotations=\"Microsoft.Dynamics.CRM.fetchxmlpagingcookie,Microsoft.Dynamics.CRM.morerecords,Microsoft.Dynamics.CRM.lookuplogicalname,OData.Community.Display.V1.FormattedValue\"";

    internal async Task<FetchXmlRun> StartAsync(FetchXmlRunInput input, CancellationToken token)
    {
        var target = DataverseWebApi.ApiRoot + $"EntityDefinitions(LogicalName='{input.EntityName}')?$select=EntitySetName";
        using var request = new HttpRequestMessage(HttpMethod.Get, target);
        using var response = await SendAsync(request, token);
        var metadata = await ReadJsonAsync(response, "table metadata", token);
        return CreateRun(input.Xml, metadata["EntitySetName"] is JValue { Value: string entitySet } ? entitySet : null);
    }

    internal FetchXmlRun CreateRun(string xml, string? entitySet, Func<JArray, JArray>? project = null, int pageSize = FetchXmlRun.DefaultPageSize,
        SqlHavingPlan? having = null, SqlWindow? window = null)
    {
        if (string.IsNullOrEmpty(entitySet) || !entitySet.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            throw new ConnectionException("Dataverse returned no valid entity set for the FetchXML table.");

        return new(xml, pageSize, async (query, ct) =>
        {
            var result = await FetchPageAsync(entitySet, query, ct, project is not null);
            return project is null ? result : result with { Rows = project(result.Rows) };
        }, exportFromQueryPage: true, having: having, window: window);
    }

    internal async Task<FetchXmlQueryPage> FetchPageAsync(string entitySet, string xml, CancellationToken token, bool preserveDecimals)
    {
        if (string.IsNullOrEmpty(entitySet) || !entitySet.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            throw new ConnectionException("Dataverse returned no valid entity set for the FetchXML table.");
        var path = DataverseWebApi.ApiRoot + entitySet + "?fetchXml=" + WebUtility.UrlEncode(xml);
        var targetLength = profile.OrganizationUrl.GetLeftPart(UriPartial.Authority).Length + path.Length;
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("Prefer", Annotations);
        JObject payload;
        if (targetLength <= 32_768)
        {
            using var response = await SendAsync(request, token);
            payload = await ReadJsonAsync(response, "FetchXML results", token, preserveDecimals);
        }
        else
        {
            if (targetLength > 65_536)
                throw new ConnectionException("The encoded FetchXML URL exceeds the Dataverse batch limit. Shorten the query.");
            request.RequestUri = new Uri(profile.OrganizationUrl, path);
            payload = await ReadBatchAsync(request, token, preserveDecimals);
        }

        if (payload["value"] is not JArray rows || rows.Any(row => row is not JObject))
            throw new ConnectionException("Dataverse returned an invalid FetchXML row collection.");
        var more = payload["@Microsoft.Dynamics.CRM.morerecords"];
        var cookie = payload["@Microsoft.Dynamics.CRM.fetchxmlpagingcookie"];
        if (more is not (null or { Type: JTokenType.Boolean }) ||
            cookie is not (null or { Type: JTokenType.String or JTokenType.Null }))
            throw new ConnectionException("Dataverse returned invalid FetchXML paging metadata.");
        return new(rows, (bool?)more ?? false, (string?)cookie);
    }

    private async Task<JObject> ReadBatchAsync(HttpRequestMessage request, CancellationToken token, bool preserveDecimals)
    {
        using var batch = new HttpRequestMessage(HttpMethod.Post, DataverseWebApi.ApiRoot + "$batch");
        var content = new MultipartContent("mixed", $"batch_{Guid.NewGuid():N}");
        batch.Content = content;
        var part = new HttpMessageContent(request);
        part.Headers.ContentType = new("application/http");
        part.Headers.Add("Content-Transfer-Encoding", "binary");
        content.Add(part);

        using var response = await SendAsync(batch, token);
        EnsureSuccess(response, "FetchXML batch");
        try
        {
            var parts = (await response.Content.ReadAsMultipartAsync(token)).Contents;
            try
            {
                if (parts.Count != 1)
                    throw new ConnectionException("Dataverse returned an unexpected number of FetchXML batch results.");
                parts[0].Headers.ContentType = new MediaTypeHeaderValue("application/http")
                {
                    Parameters = { new("msgtype", "response") }
                };
                using var result = await parts[0].ReadAsHttpResponseMessageAsync(token);
                return await ReadJsonAsync(result, "FetchXML results", token, preserveDecimals);
            }
            finally
            {
                foreach (var item in parts)
                    item.Dispose();
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidOperationException or ArgumentException)
        {
            throw new ConnectionException("Dataverse returned an invalid FetchXML batch response.");
        }
    }

    private Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
        connections.SendAsync(profile, request, token, expectedPrincipal: null, readyToSend: null);

    private static async Task<JObject> ReadJsonAsync(HttpResponseMessage response, string description, CancellationToken token,
        bool preserveDecimals = false)
    {
        if (preserveDecimals && response.StatusCode == HttpStatusCode.BadRequest)
        {
            try
            {
                await using var errorBody = await response.Content.ReadAsStreamAsync(token);
                using var errorText = new StreamReader(errorBody);
                using var errorReader = new JsonTextReader(errorText) { MaxDepth = 16 };
                var error = await JObject.LoadAsync(errorReader, token);
                if (error["error"] is JObject detail && detail["code"] is JValue { Value: string code } &&
                    (code.Equals("0x8004E023", StringComparison.OrdinalIgnoreCase) || code == "8004E023"))
                    throw new DataverseResponseException(response,
                        "Dataverse reached the 50,000-row aggregate input limit. Narrow the query with WHERE.", "0x8004E023");
            }
            catch (Exception exception) when (exception is JsonException or IOException) { }
        }
        EnsureSuccess(response, description);
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var reader = new StreamReader(stream);
            using var json = new JsonTextReader(reader)
            {
                DateParseHandling = DateParseHandling.None,
                FloatParseHandling = preserveDecimals ? FloatParseHandling.Decimal : FloatParseHandling.Double
            };
            var result = await JObject.LoadAsync(json, token);
            if (await json.ReadAsync(token))
                throw new JsonReaderException();
            return result;
        }
        catch (JsonException)
        {
            throw new ConnectionException($"Dataverse returned invalid JSON for {description}.");
        }
        catch (IOException)
        {
            throw new DataverseNetworkException($"The connection closed while reading Dataverse {description}.");
        }
    }

    private static void EnsureSuccess(HttpResponseMessage response, string description)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new SignInRequiredException();
        if (!response.IsSuccessStatusCode)
            throw new DataverseResponseException(response, $"Dataverse could not retrieve {description} (HTTP {(int)response.StatusCode}).");
    }
}
