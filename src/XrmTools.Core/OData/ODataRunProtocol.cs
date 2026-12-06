#nullable enable
namespace XrmTools.OData;

using System;
using System.Collections.Generic;

internal sealed record ODataRunDocument(string Session, long Revision, string Source, string? Path,
    string? Environment, string? OrganizationUrl, Dictionary<string, string>? Variables = null, bool Loading = false,
    string? ConfigurationError = null);
internal sealed record ODataStartRun(ODataRunDocument Document, Guid RunId, int? Line, string? SignInMethod, long OwnerWindow);
internal sealed record ODataRunQuery(string Session, Guid RunId, long After = -1);
internal sealed record ODataSessionKey(string Session);
internal sealed record ODataRunProgress(long Revision, bool Running, string? StopReason, ODataRunRow[] Rows);
internal sealed record ODataRunRow(int Id, string State, string? Message, double ElapsedMilliseconds, bool BodyAvailable, string? Status, int? StatusCode);
internal sealed record ODataRunResponseQuery(string Session, Guid RunId, int Row);
internal sealed record ODataRunResponse(string Status, string Headers, string Body, string Request, string Raw,
    int StatusCode, double ElapsedMilliseconds, long ContentByteLength, string? MediaType, bool IsJson, bool Truncated,
    bool AssertionResultsEvicted, ODataAssertionResult[] Assertions);
internal sealed record ODataRunExport(string Session, Guid RunId, int? Row, int Tab, string Destination);
internal sealed record ODataRunCompleteReference(ODataRunDocument Document, string Line, int Column);
internal sealed record ODataRunInspect(ODataRunDocument Document, string Expression);
internal sealed record ODataInspectionPreview(string Source, string Preview, string? Description, bool IsValue);
