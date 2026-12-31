namespace XrmTools.Runtime.Metadata;

using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Serialization;
using XrmTools.Connections;
using XrmTools.Environments;

internal sealed partial class DataverseMetadataSession
{
    private static readonly string[] SdkMessageFieldNames =
        ["name", "isprivate", "executeprivilegename", "isvalidforexecuteasync", "autotransact",
            "introducedversion", "customizationlevel"];
    private static readonly string[] SdkMessagePairFieldNames =
        ["namespace", "endpoint", "sdkmessagebindinginformation", "customizationlevel"];
    private static readonly string[] SdkMessageRequestFieldNames =
        ["name", "primaryobjecttypecode", "customizationlevel"];
    private static readonly string[] SdkMessageRequestParameterFieldNames =
        ["name", "optional", "position", "publicname", "clrparser", "parser",
            "parameterbindinginformation", "fieldmask", "customizationlevel"];
    private static readonly string[] SdkMessageResponseFieldNames = ["customizationlevel"];
    private static readonly string[] SdkMessageResponseParameterFieldNames =
        ["name", "publicname", "value", "clrformatter", "formatter", "position",
            "parameterbindinginformation", "fieldmask", "customizationlevel"];

    private ConcurrentDictionary<MetadataKey, Lazy<Task<DataverseSdkMessageMetadata?>>>? sdkMessages;
    private ConcurrentDictionary<MetadataKey, Lazy<Task<DataverseCustomApiMetadata?>>>? customApis;

    public Task<DataverseSdkMessageMetadata?> GetSdkMessageAsync(
        string name, DataverseSdkMessageProjection projection)
    {
        if (lifetime.IsCancellationRequested)
            return Task.FromCanceled<DataverseSdkMessageMetadata?>(lifetime);
        CheckRevision();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(projection);
        return GetOrLoadAsync(GetCache(ref sdkMessages), new(name, projection.CacheKey),
            () => ReadSdkMessageAsync(name, projection));
    }

    public Task<DataverseCustomApiMetadata?> GetCustomApiAsync(Guid id)
    {
        if (lifetime.IsCancellationRequested)
            return Task.FromCanceled<DataverseCustomApiMetadata?>(lifetime);
        CheckRevision();
        if (id == Guid.Empty) throw new ArgumentException("A Custom API ID is required.", nameof(id));
        return GetOrLoadAsync(GetCache(ref customApis), new(id.ToString("D"), "custom-api-v1"),
            () => ReadCustomApiAsync(id));
    }

    private async Task<DataverseSdkMessageMetadata?> ReadSdkMessageAsync(
        string name, DataverseSdkMessageProjection projection)
    {
        bool pairsRequested = projection.PairFields != DataverseSdkMessagePairFields.None ||
            projection.RequestFields != DataverseSdkMessageRequestFields.None ||
            projection.RequestParameterFields != DataverseSdkMessageRequestParameterFields.None ||
            projection.ResponseFields != DataverseSdkMessageResponseFields.None ||
            projection.ResponseParameterFields != DataverseSdkMessageResponseParameterFields.None;
        bool requestsRequested = projection.RequestFields != DataverseSdkMessageRequestFields.None ||
            projection.RequestParameterFields != DataverseSdkMessageRequestParameterFields.None ||
            projection.ResponseFields != DataverseSdkMessageResponseFields.None ||
            projection.ResponseParameterFields != DataverseSdkMessageResponseParameterFields.None;
        bool requestParametersRequested = projection.RequestParameterFields != DataverseSdkMessageRequestParameterFields.None;
        bool responsesRequested = projection.ResponseFields != DataverseSdkMessageResponseFields.None ||
            projection.ResponseParameterFields != DataverseSdkMessageResponseParameterFields.None;
        bool responseParametersRequested = projection.ResponseParameterFields != DataverseSdkMessageResponseParameterFields.None;

        var path = new StringBuilder("sdkmessages?$filter=name eq '")
            .Append(name.Replace("'", "''", StringComparison.Ordinal))
            .Append("'&$select=").Append(SelectFields((int)projection.MessageFields, SdkMessageFieldNames, "sdkmessageid"));
        if (pairsRequested)
        {
            path.Append("&$expand=message_sdkmessagepair($select=")
                .Append(SelectFields((int)projection.PairFields, SdkMessagePairFieldNames, "sdkmessagepairid"));
            if (requestsRequested)
            {
                path.Append(";$expand=messagepair_sdkmessagerequest($select=")
                    .Append(SelectFields((int)projection.RequestFields, SdkMessageRequestFieldNames, "sdkmessagerequestid"));
                bool expandedRequest = false;
                if (requestParametersRequested)
                {
                    path.Append(";$expand=messagerequest_sdkmessagerequestfield($select=")
                        .Append(SelectFields((int)projection.RequestParameterFields, SdkMessageRequestParameterFieldNames,
                            "sdkmessagerequestfieldid"))
                        .Append(')');
                    expandedRequest = true;
                }
                if (responsesRequested)
                {
                    path.Append(expandedRequest ? "," : ";$expand=")
                        .Append("messagerequest_sdkmessageresponse($select=")
                        .Append(SelectFields((int)projection.ResponseFields, SdkMessageResponseFieldNames, "sdkmessageresponseid"));
                    if (responseParametersRequested)
                        path.Append(";$expand=messageresponse_sdkmessageresponsefield($select=")
                            .Append(SelectFields((int)projection.ResponseParameterFields, SdkMessageResponseParameterFieldNames,
                                "sdkmessageresponsefieldid"))
                            .Append(')');
                    path.Append(')');
                }
                path.Append(')');
            }
            path.Append(')');
        }

        var messages = await ReadPagesAsync(DataverseWebApi.ApiRoot + path, "SDK message metadata",
            DataverseMetadataJson.Default.PageOfSdkMessage).ConfigureAwait(false);
        if (messages.Count == 0) return null;
        var message = messages[0];
        var pairs = pairsRequested ? (message.Pairs ?? []).Select(pair =>
        {
            DataverseSdkMessageRequestMetadata[]? requests = null;
            if (requestsRequested)
                requests = (pair.Requests ?? []).Select(request =>
                {
                    DataverseSdkMessageRequestParameterMetadata[]? parameters = requestParametersRequested
                        ? (request.Parameters ?? []).Select(ToRequestParameter).ToArray() : null;
                    DataverseSdkMessageResponseMetadata[]? responses = responsesRequested
                        ? (request.Responses ?? []).Select(response => new DataverseSdkMessageResponseMetadata(
                            Has(projection.ResponseFields, DataverseSdkMessageResponseFields.CustomizationLevel)
                                ? response.CustomizationLevel : null,
                            responseParametersRequested
                                ? (response.Parameters ?? []).Select(ToResponseParameter).ToArray() : null,
                            responseParametersRequested
                                ? State(response.Parameters) : DataverseMetadataCollectionState.Unrequested)).ToArray()
                        : null;
                    return new DataverseSdkMessageRequestMetadata(
                        Has(projection.RequestFields, DataverseSdkMessageRequestFields.Name) ? request.Name : null,
                        Has(projection.RequestFields, DataverseSdkMessageRequestFields.PrimaryObjectTypeCode)
                            ? request.PrimaryObjectTypeCode : null,
                        Has(projection.RequestFields, DataverseSdkMessageRequestFields.CustomizationLevel)
                            ? request.CustomizationLevel : null,
                        parameters, responses,
                        requestParametersRequested ? State(request.Parameters) : DataverseMetadataCollectionState.Unrequested,
                        responsesRequested ? State(request.Responses) : DataverseMetadataCollectionState.Unrequested);
                }).ToArray();
            return new DataverseSdkMessagePairMetadata(
                Has(projection.PairFields, DataverseSdkMessagePairFields.Namespace) ? pair.Namespace : null,
                Has(projection.PairFields, DataverseSdkMessagePairFields.Endpoint) ? pair.Endpoint : null,
                Has(projection.PairFields, DataverseSdkMessagePairFields.SdkMessageBindingInformation)
                    ? pair.SdkMessageBindingInformation : null,
                Has(projection.PairFields, DataverseSdkMessagePairFields.CustomizationLevel) ? pair.CustomizationLevel : null,
                requests, requestsRequested ? State(pair.Requests) : DataverseMetadataCollectionState.Unrequested);
        }).ToArray() : null;

        return new(message.Id,
            Has(projection.MessageFields, DataverseSdkMessageFields.Name) ? message.Name : null,
            Has(projection.MessageFields, DataverseSdkMessageFields.IsPrivate) ? message.IsPrivate : null,
            Has(projection.MessageFields, DataverseSdkMessageFields.ExecutePrivilegeName) ? message.ExecutePrivilegeName : null,
            Has(projection.MessageFields, DataverseSdkMessageFields.IsValidForExecuteAsync) ? message.IsValidForExecuteAsync : null,
            Has(projection.MessageFields, DataverseSdkMessageFields.AutoTransact) ? message.AutoTransact : null,
            Has(projection.MessageFields, DataverseSdkMessageFields.IntroducedVersion) ? message.IntroducedVersion : null,
            Has(projection.MessageFields, DataverseSdkMessageFields.CustomizationLevel) ? message.CustomizationLevel : null,
            pairs, pairsRequested ? State(message.Pairs) : DataverseMetadataCollectionState.Unrequested);

        static bool Has<T>(T selected, T field) where T : struct, Enum =>
            (Convert.ToUInt64(selected) & Convert.ToUInt64(field)) != 0;
        static DataverseMetadataCollectionState State<T>(T[]? items) => items is null
            ? DataverseMetadataCollectionState.Missing : DataverseMetadataCollectionState.Present;
    }

    private static DataverseSdkMessageRequestParameterMetadata ToRequestParameter(WireSdkMessageRequestParameter parameter) =>
        new(parameter.Name, parameter.Optional, parameter.Position, parameter.PublicName, parameter.ClrParser,
            parameter.Parser, parameter.ParameterBindingInformation, parameter.FieldMask, parameter.CustomizationLevel);

    private static DataverseSdkMessageResponseParameterMetadata ToResponseParameter(WireSdkMessageResponseParameter parameter) =>
        new(parameter.Name, parameter.PublicName, parameter.Value, parameter.ClrFormatter, parameter.Formatter,
            parameter.Position, parameter.ParameterBindingInformation, parameter.FieldMask, parameter.CustomizationLevel);

    private async Task<DataverseCustomApiMetadata?> ReadCustomApiAsync(Guid id)
    {
        string key = id.ToString("D");
        var apis = await ReadPagesAsync(DataverseWebApi.ApiRoot +
            $"customapis?$filter=customapiid eq {key}&$select=customapiid,uniquename,name,displayname,description,isfunction,bindingtype,boundentitylogicalname,isprivate,executeprivilegename",
            "Custom API metadata", DataverseMetadataJson.Default.PageOfCustomApi).ConfigureAwait(false);
        if (apis.Count == 0) return null;

        var requests = await ReadPagesAsync(DataverseWebApi.ApiRoot +
            $"customapirequestparameters?$filter=_customapiid_value eq {key}&$select=uniquename,displayname,description,type,logicalentityname,isoptional",
            "Custom API request parameter metadata", DataverseMetadataJson.Default.PageOfCustomApiParameter).ConfigureAwait(false);
        var responses = await ReadPagesAsync(DataverseWebApi.ApiRoot +
            $"customapiresponseproperties?$filter=_customapiid_value eq {key}&$select=uniquename,displayname,description,type,logicalentityname",
            "Custom API response property metadata", DataverseMetadataJson.Default.PageOfCustomApiParameter).ConfigureAwait(false);
        var api = apis[0];
        return new(api.Id, api.UniqueName, api.Name, api.DisplayName, api.Description, api.IsFunction, api.BindingType,
            api.BoundEntityLogicalName, api.IsPrivate, api.ExecutePrivilegeName,
            requests.Select(ToCustomApiParameter).ToArray(), responses.Select(ToCustomApiParameter).ToArray(),
            DataverseMetadataCollectionState.Present, DataverseMetadataCollectionState.Present);
    }

    private static DataverseCustomApiParameterMetadata ToCustomApiParameter(WireCustomApiParameter parameter) =>
        new(parameter.UniqueName, parameter.DisplayName, parameter.Description, parameter.Type,
            parameter.LogicalEntityName, parameter.IsOptional);

    private static string SelectFields(int mask, string[] fields, string fallback)
    {
        var selected = new StringBuilder();
        for (int index = 0; index < fields.Length; index++)
        {
            if ((mask & (1 << index)) == 0) continue;
            if (selected.Length > 0) selected.Append(',');
            selected.Append(fields[index]);
        }
        return selected.Length == 0 ? fallback : selected.ToString();
    }

    private sealed record WireSdkMessage([property: JsonPropertyName("sdkmessageid")] Guid? Id,
        string? Name, bool? IsPrivate, string? ExecutePrivilegeName,
        bool? IsValidForExecuteAsync, bool? AutoTransact, string? IntroducedVersion, int? CustomizationLevel,
        [property: JsonPropertyName("message_sdkmessagepair")] WireSdkMessagePair[]? Pairs);
    private sealed record WireSdkMessagePair(string? Namespace, string? Endpoint, string? SdkMessageBindingInformation,
        int? CustomizationLevel,
        [property: JsonPropertyName("messagepair_sdkmessagerequest")] WireSdkMessageRequest[]? Requests);
    private sealed record WireSdkMessageRequest(string? Name, string? PrimaryObjectTypeCode, int? CustomizationLevel,
        [property: JsonPropertyName("messagerequest_sdkmessagerequestfield")] WireSdkMessageRequestParameter[]? Parameters,
        [property: JsonPropertyName("messagerequest_sdkmessageresponse")] WireSdkMessageResponse[]? Responses);
    private sealed record WireSdkMessageRequestParameter(string? Name, bool? Optional, int? Position,
        string? PublicName, string? ClrParser, string? Parser, string? ParameterBindingInformation, int? FieldMask,
        int? CustomizationLevel);
    private sealed record WireSdkMessageResponse(int? CustomizationLevel,
        [property: JsonPropertyName("messageresponse_sdkmessageresponsefield")] WireSdkMessageResponseParameter[]? Parameters);
    private sealed record WireSdkMessageResponseParameter(string? Name, string? PublicName, string? Value,
        string? ClrFormatter, string? Formatter, int? Position, string? ParameterBindingInformation, int? FieldMask,
        int? CustomizationLevel);
    private sealed record WireCustomApi([property: JsonPropertyName("customapiid")] Guid? Id,
        string? UniqueName, string? Name, string? DisplayName, string? Description,
        bool? IsFunction, int? BindingType, string? BoundEntityLogicalName, bool? IsPrivate, string? ExecutePrivilegeName);
    private sealed record WireCustomApiParameter(string? UniqueName, string? DisplayName, string? Description, int? Type,
        string? LogicalEntityName, bool? IsOptional);
}
