#nullable enable
namespace XrmTools.OData;

using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

internal sealed record ODataRunDocument(string Session, long Revision, string Source, string? Path,
    string? Environment, string? OrganizationUrl, Dictionary<string, string>? Variables = null, bool Loading = false,
    string? ConfigurationError = null);
internal sealed record ODataStartRun(ODataRunDocument Document, Guid RunId, int? Line, string? SignInMethod, long OwnerWindow);
internal sealed record ODataRunQuery(string Session, Guid RunId, long After = -1);
internal sealed record ODataSessionKey(string Session);
internal sealed record ODataRunProgress(
    [property: JsonPropertyName("revision")] long Revision,
    [property: JsonPropertyName("running")] bool Running,
    [property: JsonPropertyName("stopReason")] string? StopReason,
    [property: JsonPropertyName("rows")] ODataRunRow[] Rows);
internal sealed record ODataRunRow(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("elapsedMilliseconds")] double ElapsedMilliseconds,
    [property: JsonPropertyName("bodyAvailable")] bool BodyAvailable,
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("statusCode")] int? StatusCode);
internal sealed record ODataRunResponseQuery(string Session, Guid RunId, int Row);
internal sealed record ODataRunResponse(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("headers")] string Headers,
    [property: JsonPropertyName("body")] string Body,
    [property: JsonPropertyName("request")] string Request,
    [property: JsonPropertyName("raw")] string Raw,
    [property: JsonPropertyName("statusCode")] int StatusCode,
    [property: JsonPropertyName("elapsedMilliseconds")] double ElapsedMilliseconds,
    [property: JsonPropertyName("contentByteLength")] long ContentByteLength,
    [property: JsonPropertyName("mediaType")] string? MediaType,
    [property: JsonPropertyName("isJson")] bool IsJson,
    [property: JsonPropertyName("truncated")] bool Truncated,
    [property: JsonPropertyName("assertionResultsEvicted")] bool AssertionResultsEvicted,
    [property: JsonPropertyName("assertions")] ODataAssertionResult[] Assertions);
internal sealed record ODataRunExport(string Session, Guid RunId, int? Row, int Tab, string Destination);
internal sealed record ODataRunCompleteReference(ODataRunDocument Document, string Line, int Column);
internal sealed record ODataRunInspect(ODataRunDocument Document, string Expression);
internal sealed record ODataInspectionPreview(string Source, string Preview, string? Description, bool IsValue);
internal sealed record ODataExplorerDrop(string Target, int Offset, string EntitySet, string? Column, string? OrganizationUrl,
    bool UseImplicitSelect = true, ODataExplorerRelationship? Relationship = null, bool Navigate = false,
    string[]? KeyColumns = null);
internal sealed record ODataExplorerRelationship(string NavigationProperty, string? PartnerTable, string? PartnerNavigationProperty);
internal sealed record ODataExplorerDropEdit(
    [property: JsonPropertyName("offset")] int Offset,
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("label")] string Label);
