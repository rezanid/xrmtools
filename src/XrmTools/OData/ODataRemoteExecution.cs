#nullable enable
namespace XrmTools.OData;

using Community.VisualStudio.Toolkit;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Threading;
using StreamJsonRpc;
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using XrmTools.Options;

internal sealed class ODataRemoteExecution(ODataRunClient client, string session) : IDisposable
{
    private JsonRpc? sessionConnection;
    private JsonRpc? runConnection;
    private Guid runId;
    private volatile bool disposed;
    private bool cancelRequested;
    private bool accepted;
    private readonly CancellationTokenSource lifetime = new();
    public event EventHandler? Changed;
    public ODataExecutionResult? Result { get; private set; }
    public bool IsExecuting { get; private set; }
    public bool IsDocumentRun => IsExecuting && Result?.IsDocument == true;
    public Guid? ActiveId => IsExecuting ? runId : null;

    internal bool TryStart(ODataRunDocument snapshot, ODataDocument document, ODataRequest? single, DataverseEnvironment environment)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (disposed || IsExecuting) return false;

        Result?.Dispose();
        ODataRequest[] requests = single is null ? document.Requests.ToArray() : [single];
        Result = new ODataExecutionResult
        {
            IsDocument = single is null,
            Environment = environment,
            Rows = requests.Select((request, index) => new ODataExecutionRow { Id = index, Request = request }).ToArray()
        };
        runId = Guid.NewGuid();
        IsExecuting = true;
        accepted = false;
        cancelRequested = false;
        runConnection = UseConnection();
        ThreadHelper.JoinableTaskFactory.RunAsync(() => MonitorAsync(runConnection, snapshot, runId, single?.Line))
            .FileAndForget("XrmTools/OData/Run");
        return true;
    }

    private async Task MonitorAsync(JsonRpc? rpc, ODataRunDocument snapshot, Guid id, int? line)
    {
        var token = lifetime.Token;
        try
        {
            if (rpc is null) throw new InvalidOperationException("The OData language server is starting or is unavailable. Try again.");
            long owner = 0;
            if (GeneralOptions.Instance.UseWindowsAccountManager)
            {
                var shell = await VS.GetServiceAsync<SVsUIShell, IVsUIShell>();
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                if (shell?.GetDialogOwnerHwnd(out var handle) == 0) owner = handle.ToInt64();
            }

            token.ThrowIfCancellationRequested();
            if (cancelRequested) throw new OperationCanceledException();
            var start = new ODataStartRun(snapshot, id, line, owner != 0 ? "wam" : "browser", owner);
            bool started = await ODataRunClient.CallAsync<bool>(rpc, "startRun", start, token);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            if (!started) throw new InvalidOperationException("The document or environment changed before the request was sent. Review it and try again.");
            accepted = true;
            if (cancelRequested) await NotifyAsync(rpc, "cancelRun", new ODataRunQuery(session, id));

            long revision = -1;
            while (true)
            {
                var progress = await ODataRunClient.CallAsync<ODataRunProgress?>(rpc, "runProgress", new ODataRunQuery(session, id, revision), token);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                if (progress is null) throw new InvalidOperationException("The OData execution session ended.");
                Apply(progress);
                if (!progress.Running) break;
                revision = progress.Revision;
            }
        }
        catch (Exception error)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (disposed) return;
            var result = Result!;
            var row = result.Rows.FirstOrDefault(item => item.State is "Running" or "Pending");
            string message = error is OperationCanceledException && cancelRequested ? "Canceled." : error.Message;
            if (row is not null)
            {
                row.State = cancelRequested ? "Canceled" : "Failed";
                row.Message = message;
            }
            result.StopReason = message;
            foreach (var item in result.Rows.Where(item => item.State == "Pending")) item.State = "Skipped";
        }
        finally
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (!disposed)
            {
                IsExecuting = false;
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    private void Apply(ODataRunProgress progress)
    {
        var result = Result!;
        if (progress.Rows is not { } rows ||
            rows.Any(row => row is null || (uint)row.Id >= (uint)result.Rows.Count || string.IsNullOrEmpty(row.State)))
            throw new InvalidOperationException("The OData language server returned invalid execution progress.");

        result.StopReason = progress.StopReason;
        foreach (var item in rows)
        {
            var row = result.Rows[item.Id];
            row.State = item.State;
            row.Message = item.Message;
            row.ElapsedMilliseconds = item.ElapsedMilliseconds;
            if (row.BodyAvailable && !item.BodyAvailable && row.Response is { } before)
            {
                row.Response = new ODataResponse
                {
                    StatusCode = before.StatusCode, ElapsedMilliseconds = before.ElapsedMilliseconds,
                    ContentByteLength = before.ContentByteLength, AssertionResultsEvicted = before.Assertions.Count > 0
                };
                before.Dispose();
                row.DetailsLoaded = false;
            }
            row.BodyAvailable = item.BodyAvailable;
            if (item.StatusCode is int code)
            {
                row.Response ??= new ODataResponse();
                row.Response.Status = item.Status ?? "";
                row.Response.StatusCode = code;
            }
        }
        IsExecuting = progress.Running;
        if (progress.Running) Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Cancel(Guid? id)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (!IsExecuting || (id.HasValue && id.Value != runId)) return;
        cancelRequested = true;
        if (accepted && runConnection is { } rpc)
            NotifyAsync(rpc, "cancelRun", new ODataRunQuery(session, runId)).Forget();
    }

    internal async Task LoadDetailsAsync(ODataExecutionResult result, ODataExecutionRow row)
    {
        if (row.DetailsLoading || row.DetailsLoaded || row.Response is null || runConnection is not { } rpc ||
            disposed || !ReferenceEquals(result, Result)) return;
        row.DetailsLoading = true;
        try
        {
            var response = await ODataRunClient.CallAsync<ODataRunResponse?>(rpc, "runResponse",
                new ODataRunResponseQuery(session, runId, row.Id), lifetime.Token);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(lifetime.Token);
            if (response is null || !ReferenceEquals(result, Result) || !row.BodyAvailable) return;
            if (response.Assertions is null || response.Assertions.Any(assertion => assertion is null))
                throw new InvalidOperationException("The OData language server returned incomplete response details.");
            row.Response = new ODataResponse
            {
                Status = response.Status, StatusCode = response.StatusCode, Headers = response.Headers,
                Body = response.Body, Request = response.Request, Raw = response.Raw, ElapsedMilliseconds = response.ElapsedMilliseconds,
                ContentByteLength = response.ContentByteLength, MediaType = response.MediaType, IsJson = response.IsJson,
                PreviewTruncated = response.Truncated, AssertionResultsEvicted = response.AssertionResultsEvicted,
                Assertions = response.Assertions
            };
            row.DetailsLoaded = true;
        }
        finally
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            row.DetailsLoading = false;
        }
    }

    internal Task<int> ExportAsync(ODataExecutionResult result, ODataExecutionRow? row, ODataExportTab tab, string destination) =>
        ReferenceEquals(result, Result) && runConnection is { } rpc
            ? ODataRunClient.CallAsync<int>(rpc, "exportRun", new ODataRunExport(session, runId, row?.Id, (int)tab, destination), lifetime.Token)
            : Task.FromResult(0);

    internal Task<ODataCompletionItem[]> CompleteAsync(ODataRunDocument document, string line, int column, CancellationToken token) =>
        ReadAsync("completeReference", new ODataRunCompleteReference(document, line, column), Array.Empty<ODataCompletionItem>(), token);

    internal Task<ODataInspectionPreview?> InspectAsync(ODataRunDocument document, string expression, CancellationToken token) =>
        ReadAsync<ODataInspectionPreview?>("inspectReference", new ODataRunInspect(document, expression), null, token);

    internal Task<ODataDiagnostic[]> DiagnosticsAsync(ODataRunDocument document, CancellationToken token) =>
        ReadAsync("referenceDiagnostics", document, Array.Empty<ODataDiagnostic>(), token, trackSession: false);

    private async Task<T> ReadAsync<T>(string method, object request, T fallback, CancellationToken token, bool trackSession = true)
    {
        var rpc = await client.WaitForConnectionAsync(token).ConfigureAwait(false);
        if (rpc is null || disposed) return fallback;
        if (trackSession) Volatile.Write(ref sessionConnection, rpc);
        try { return await ODataRunClient.CallAsync<T>(rpc, method, request, token).ConfigureAwait(false); }
        catch (Exception error) when (error is ConnectionLostException or InvalidOperationException) { return fallback; }
    }

    internal void UpdateDocument(ODataRunDocument snapshot)
    {
        if (Volatile.Read(ref sessionConnection) is { } rpc && ReferenceEquals(rpc, client.Connection))
            NotifyAsync(rpc, "updateExecutionDocument", snapshot).Forget();
    }

    private JsonRpc? UseConnection()
    {
        if (disposed) return null;
        var rpc = client.Connection;
        if (rpc is not null) Volatile.Write(ref sessionConnection, rpc);
        return rpc;
    }

    private static async Task NotifyAsync(JsonRpc rpc, string method, object request)
    {
        try { await ODataRunClient.NotifyAsync(rpc, method, request).ConfigureAwait(false); }
        catch (Exception error) when (error is ConnectionLostException or InvalidOperationException)
        {
            Trace.WriteLine(error.Message, "Xrm Tools OData");
        }
    }

    public void Dispose()
    {
        disposed = true;
        lifetime.Cancel();
        lifetime.Dispose();
        if (Volatile.Read(ref sessionConnection) is { } rpc)
            NotifyAsync(rpc, "closeExecutionDocument", new ODataSessionKey(session)).Forget();
        Result?.Dispose();
        Result = null;
    }
}
