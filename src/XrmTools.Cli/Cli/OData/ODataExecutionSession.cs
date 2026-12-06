using XrmTools.Connections;
using XrmTools.OData;

namespace XrmTools.Cli;

// All session operations and progress notifications run on the RPC dispatcher.
internal sealed class ODataExecutionSession : IDisposable
{
    private readonly ODataCaptureSession captures = new();
    private readonly ODataExecutionCoordinator coordinator;
    private DataverseEnvironment? environment;
    private ODataRunDocument? context;
    private ODataDocument? document;
    private Guid runId;
    private readonly HashSet<Guid> acceptedRuns = [];
    private string? signInMethod;
    private long ownerWindow;
    private long revision;
    private TaskCompletionSource changed = NewChange();

    public ODataExecutionSession(Func<DataverseEnvironment, string?, long, CancellationToken, Task<string?>> authenticate,
        Func<DataverseEnvironment, HttpRequestMessage, CancellationToken, string?, Task<HttpResponseMessage>> send)
    {
        var execution = new ODataExecutionService(() => Task.FromResult(Volatile.Read(ref environment)),
            (selected, token) => authenticate(selected, signInMethod, ownerWindow, token), send);
        coordinator = new(execution, captures);
        coordinator.Changed += (_, _) => Signal();
    }

    public bool Update(ODataRunDocument next)
    {
        if (context is not null && next.Revision <= context.Revision) return next.Revision == context.Revision;
        var selected = next.Environment is { Length: > 0 } name && next.OrganizationUrl is { Length: > 0 } url
            ? new DataverseEnvironment { Name = name, ConnectionString = EnvironmentProfile.ParseOrganizationUrl(url).AbsoluteUri }
            : null;
        var parsed = ODataDocument.Parse(next.Source);
        parsed.SetEnvironmentVariables(next.Variables ?? ReadVariables(next, selected?.Name));

        Volatile.Write(ref environment, selected);
        coordinator.EnvironmentChanged(selected);
        captures.SetEnvironment(selected);
        if (next.Loading) captures.AdvanceEpoch();
        captures.Update(parsed);
        context = next;
        document = parsed;
        return true;
    }

    public bool Start(ODataStartRun request)
    {
        if (request.RunId == Guid.Empty || acceptedRuns.Contains(request.RunId) || coordinator.IsExecuting ||
            !Update(request.Document) || context is not { Loading: false } ||
            environment is not { IsValid: true } selected || document is null || document.Requests.Count == 0) return false;

        signInMethod = request.SignInMethod;
        ownerWindow = request.OwnerWindow;
        bool started = request.Line is int line
            ? document.FindRequestAtLine(line) is { } item && coordinator.TryStartManual(document, item, selected)
            : coordinator.TryStartDocument(document, selected);
        if (!started) return false;
        runId = request.RunId;
        acceptedRuns.Add(runId);
        Signal();
        return true;
    }

    public async Task<ODataRunProgress?> ProgressAsync(ODataRunQuery request, CancellationToken token)
    {
        while (runId == request.RunId && runId != Guid.Empty)
        {
            var pending = changed.Task;
            var progress = coordinator.ReadResult<ODataRunProgress?>((result, running) =>
                result is null || (running && revision == request.After) ? null : new(revision, running, result.StopReason,
                    result.Rows.Select(row => new ODataRunRow(row.Id, row.State, row.Message, row.ElapsedMilliseconds,
                        row.BodyAvailable, row.Response?.Status, row.Response?.StatusCode)).ToArray()));
            if (progress is not null) return progress;
            await pending.WaitAsync(token);
        }
        return null;
    }

    public ODataRunResponse? Response(ODataRunResponseQuery request) => request.RunId != runId ? null :
        coordinator.ReadResult<ODataRunResponse?>((result, _) =>
        {
            if (result is null || (uint)request.Row >= (uint)result.Rows.Count || result.Rows[request.Row].Response is not { } response)
                return null;
            return new(response.Status, response.Headers, response.Body, response.Request, response.Raw, response.StatusCode,
                response.ElapsedMilliseconds, response.ContentByteLength, response.MediaType, response.IsJson,
                response.IsTruncated, response.AssertionResultsEvicted, response.Assertions.ToArray());
        });

    public async Task<int> ExportAsync(ODataRunExport request)
    {
        if (request.RunId != runId || !Enum.IsDefined((ODataExportTab)request.Tab) || !Path.IsPathFullyQualified(request.Destination))
            return 0;
        var exports = coordinator.ReadResult((result, _) =>
        {
            if (result is null || request.Row is int index && (uint)index >= (uint)result.Rows.Count)
                return Array.Empty<ODataResponseExport>();
            return coordinator.CaptureExports(result, request.Row is int row ? result.Rows[row] : null, (ODataExportTab)request.Tab);
        });
        try
        {
            if (exports.Length > 0)
                await ODataResponseExport.SaveAsync(request.Destination, exports, archive: request.Row is null);
            return exports.Length;
        }
        finally
        {
            foreach (var export in exports) export.Dispose();
        }
    }

    public void Cancel(Guid id)
    {
        if (id == runId) coordinator.Cancel(coordinator.ActiveId);
    }

    public async Task<ODataCompletionItem[]> CompleteAsync(ODataRunCompleteReference request, CancellationToken token)
    {
        if (!Update(request.Document) || document is null || (uint)request.Column > (uint)request.Line.Length) return [];
        if (ODataCompletion.TryGetCapturedSpan(request.Line, request.Column, out _, out _, out string name, out string path))
        {
            var capture = captures.Get(name);
            if (capture is null) return [];
            var entries = await Task.Run(() => path.Length == 0
                ? capture.Headers.Keys.OrderBy(key => key, StringComparer.OrdinalIgnoreCase).Take(128)
                    .Select(key => new ODataResponseCompletion("." + key, "Response header")).ToArray()
                : capture.GetBodyCompletion(path, token), token);
            return context?.Revision == request.Document.Revision && ReferenceEquals(captures.Get(name), capture)
                ? entries.Select(item => new ODataCompletionItem(item.Text, item.Type, ODataCompletionKind.ResponseMember)).ToArray() : [];
        }
        return ODataCompletion.TryGetSpan(request.Line, request.Column, out _, out _, out string qualifier)
            ? ODataCompletion.GetItems(document, qualifier).ToArray() : [];
    }

    public async Task<ODataInspectionPreview?> InspectAsync(ODataRunInspect request, CancellationToken token)
    {
        if (!Update(request.Document) || document is null) return null;
        if (context!.Loading && !ODataBuiltInVariables.All.ContainsKey(request.Expression))
            return new("Environment variables", "Environment variables are still loading. Hover again when loading completes.", null, false);
        var inspected = new Dictionary<string, ODataCapturedResponse?>(StringComparer.Ordinal);
        long epoch = captures.Epoch;
        var inspection = await ODataInspector.InspectAsync(document, request.Expression, environment?.Name, name =>
        {
            var capture = captures.Get(name);
            inspected[name] = capture;
            return capture;
        }, _ => { }, token);
        return inspection is not null && context?.Revision == request.Document.Revision && captures.AreInspectionsCurrent(inspected, epoch)
            ? new(inspection.Source, inspection.Preview, inspection.Description, inspection.IsValue) : null;
    }

    internal static ODataDiagnostic[] Diagnose(ODataRunDocument document)
    {
        if (document.Variables is not null)
            return ODataDiagnostics.Analyze(document.Source, document.Variables, document.ConfigurationError).ToArray();

        var profile = ReadProfile(document, document.Environment);
        return ODataDiagnostics.Analyze(document.Source, profile.Variables, profile.Error).ToArray();
    }

    private static IReadOnlyDictionary<string, string> ReadVariables(ODataRunDocument next, string? name)
    {
        var profile = ReadProfile(next, name);
        if (profile.Error is not null) throw new FormatException(profile.Error);
        return profile.Variables;
    }

    private static ODataEnvironmentProfile ReadProfile(ODataRunDocument next, string? name)
    {
        if (next.Path is null || name is null) return ODataEnvironmentVariables.Missing();
        try
        {
            string? path = ODataEnvironmentFile.FindNearest(next.Path);
            return path is null ? ODataEnvironmentVariables.Missing()
                : ODataEnvironmentVariables.Parse(File.ReadAllText(path), name);
        }
        catch (FileNotFoundException) { return ODataEnvironmentVariables.Missing(); }
        catch (DirectoryNotFoundException) { return ODataEnvironmentVariables.Missing(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return ODataEnvironmentVariables.Invalid("The file could not be read.");
        }
    }

    public void Dispose()
    {
        runId = Guid.Empty;
        coordinator.Dispose();
        captures.Close();
        Signal();
    }

    private void Signal()
    {
        revision++;
        var previous = changed;
        changed = NewChange();
        previous.TrySetResult();
    }

    private static TaskCompletionSource NewChange() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
