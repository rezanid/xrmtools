using StreamJsonRpc;
using XrmTools.OData;

namespace XrmTools.Cli;

internal sealed partial class ODataLanguageServer
{
    private readonly Dictionary<string, ODataExecutionSession> executionSessions = new(StringComparer.Ordinal);
    private Func<ODataExecutionSession>? createExecutionSession;

    private ODataExecutionSession GetExecutionSession(string id)
    {
        if (!initialized || shutdown || createExecutionSession is null || string.IsNullOrEmpty(id))
            throw new LocalRpcException("OData execution is unavailable.") { ErrorCode = -32600 };
        if (!executionSessions.TryGetValue(id, out var session))
            executionSessions.Add(id, session = createExecutionSession());
        return session;
    }

    [JsonRpcMethod("xrmtools/odata/updateExecutionDocument", UseSingleObjectParameterDeserialization = true)]
    public void UpdateExecutionDocument(ODataRunDocument document) => GetExecutionSession(document.Session).Update(document);

    [JsonRpcMethod("xrmtools/odata/startRun", UseSingleObjectParameterDeserialization = true)]
    public bool StartRun(ODataStartRun request) => GetExecutionSession(request.Document.Session).Start(request);

    [JsonRpcMethod("xrmtools/odata/runProgress", UseSingleObjectParameterDeserialization = true)]
    public Task<ODataRunProgress?> RunProgress(ODataRunQuery request, CancellationToken cancellationToken) =>
        executionSessions.TryGetValue(request.Session, out var session)
            ? session.ProgressAsync(request, cancellationToken) : Task.FromResult<ODataRunProgress?>(null);

    [JsonRpcMethod("xrmtools/odata/runResponse", UseSingleObjectParameterDeserialization = true)]
    public ODataRunResponse? RunResponse(ODataRunResponseQuery request) =>
        executionSessions.TryGetValue(request.Session, out var session) ? session.Response(request) : null;

    [JsonRpcMethod("xrmtools/odata/exportRun", UseSingleObjectParameterDeserialization = true)]
    public Task<int> ExportRun(ODataRunExport request) =>
        executionSessions.TryGetValue(request.Session, out var session) ? session.ExportAsync(request) : Task.FromResult(0);

    [JsonRpcMethod("xrmtools/odata/cancelRun", UseSingleObjectParameterDeserialization = true)]
    public void CancelRun(ODataRunQuery request)
    {
        if (executionSessions.TryGetValue(request.Session, out var session)) session.Cancel(request.RunId);
    }

    [JsonRpcMethod("xrmtools/odata/closeExecutionDocument", UseSingleObjectParameterDeserialization = true)]
    public void CloseExecutionDocument(ODataSessionKey request)
    {
        if (executionSessions.Remove(request.Session, out var session)) session.Dispose();
    }

    [JsonRpcMethod("xrmtools/odata/completeReference", UseSingleObjectParameterDeserialization = true)]
    public Task<ODataCompletionItem[]> CompleteReference(ODataRunCompleteReference request, CancellationToken cancellationToken) =>
        GetExecutionSession(request.Document.Session).CompleteAsync(request, cancellationToken);

    [JsonRpcMethod("xrmtools/odata/inspectReference", UseSingleObjectParameterDeserialization = true)]
    public Task<ODataInspectionPreview?> InspectReference(ODataRunInspect request, CancellationToken cancellationToken) =>
        GetExecutionSession(request.Document.Session).InspectAsync(request, cancellationToken);

    [JsonRpcMethod("xrmtools/odata/referenceDiagnostics", UseSingleObjectParameterDeserialization = true)]
    public ODataDiagnostic[] ReferenceDiagnostics(ODataRunDocument document) =>
        ODataExecutionSession.Diagnose(document);

    private void CloseExecutionSessions()
    {
        foreach (var session in executionSessions.Values) session.Dispose();
        executionSessions.Clear();
    }
}
