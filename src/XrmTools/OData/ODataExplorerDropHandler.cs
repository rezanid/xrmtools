#nullable enable
namespace XrmTools.OData;

using Community.VisualStudio.Toolkit;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Editor.DragDrop;
using Microsoft.VisualStudio.Text.Operations;
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.Utilities;
using StreamJsonRpc;
using System;
using System.ComponentModel.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls.Primitives;
using ContextMenu = XrmTools.Shell.Controls.ContextMenu;
using MenuItem = XrmTools.Shell.Controls.MenuItem;

internal sealed record ExplorerODataDragItem(string EntitySet, string? Column, ODataExplorerRelationship? Relationship = null,
    string[]? KeyColumns = null)
{
    public const string Format = "XrmTools.DataverseExplorer.OData";
    public string PlainText => Relationship?.NavigationProperty ?? Column ?? EntitySet;

    public DataObject CreateDataObject()
    {
        var data = new DataObject(DataFormats.UnicodeText, PlainText);
        string payload = EntitySet + "\t" + Column;
        if (Relationship is { } relationship)
            payload += $"\t{relationship.NavigationProperty}\t{relationship.PartnerTable}\t{relationship.PartnerNavigationProperty}";
        else if (KeyColumns is { } keys)
            payload += "\t" + string.Join(",", keys);
        data.SetData(Format, payload, autoConvert: false);
        return data;
    }

    public static ExplorerODataDragItem? Read(IDataObject data)
    {
        if (data.GetData(Format, autoConvert: false) is not string value) return null;
        string[] fields = value.Split('\t');
        if (fields.Length is not (2 or 3 or 5) || fields[0].Length == 0 || !IsIdentifier(fields[0])) return null;
        if (fields.Length == 3)
        {
            string[] keys = fields[2].Split(',');
            return fields[1].Length == 0 && keys.All(key => key.Length > 0 && IsIdentifier(key))
                ? new(fields[0], null, KeyColumns: keys) : null;
        }
        if (!fields.All(IsIdentifier)) return null;
        if (fields.Length == 2) return new(fields[0], Optional(fields[1]));
        return fields[1].Length == 0 && fields[2].Length > 0
            ? new(fields[0], null, new(fields[2], Optional(fields[3]), Optional(fields[4])))
            : null;

        static string? Optional(string field) => field.Length > 0 ? field : null;
        static bool IsIdentifier(string field) => field.All(character => char.IsLetterOrDigit(character) || character == '_');
    }
}

[Export(typeof(IDropHandlerProvider))]
[Name(nameof(ODataExplorerDropHandlerProvider))]
[ContentType(ODataContentType.Name)]
[DropFormat(ExplorerODataDragItem.Format)]
[Order(Before = "DefaultTextDropHandler")]
internal sealed class ODataExplorerDropHandlerProvider : IDropHandlerProvider
{
    [Import] internal ODataRunClient Client { get; set; } = null!;
    [Import] internal ITextBufferUndoManagerProvider UndoManagers { get; set; } = null!;
    [Import] internal IEditorOperationsFactoryService EditorOperations { get; set; } = null!;

    public IDropHandler GetAssociatedDropHandler(IWpfTextView view) =>
        new Handler(view, Client, UndoManagers, EditorOperations.GetEditorOperations(view));

    internal static SnapshotPoint? MapTargetOffset(ITextSnapshot snapshot, ODataTargetPart[] parts, int offset)
    {
        foreach (var part in parts)
        {
            if (offset < part.Offset || offset > part.Offset + part.Length) continue;
            var line = snapshot.GetLineFromLineNumber(part.Line);
            // Convert the offset in the joined URL to a line-relative column before creating a snapshot point.
            int column = part.Column + (offset - part.Offset);
            if ((uint)column <= (uint)line.Length) return line.Start + column;
        }
        return null;
    }

    private sealed class Handler(IWpfTextView view, ODataRunClient client,
        ITextBufferUndoManagerProvider undoManagers, IEditorOperations operations) : IDropHandler
    {
        private readonly JoinableTaskFactory tasks =
            ThreadHelper.JoinableTaskContext.CreateFactory(ThreadHelper.JoinableTaskContext.CreateCollection());

        public bool IsDropEnabled(DragDropInfo info) => !view.IsClosed &&
            !view.Options.GetOptionValue(DefaultTextViewOptions.ViewProhibitUserInputId) &&
            info.Data.GetDataPresent(ExplorerODataDragItem.Format, autoConvert: false);

        public DragDropPointerEffects HandleDragStarted(DragDropInfo info) => HandleDraggingOver(info);
        public void HandleDragCanceled() { }
        public DragDropPointerEffects HandleDraggingOver(DragDropInfo info) =>
            IsDropEnabled(info) ? DragDropPointerEffects.Copy : DragDropPointerEffects.None;

        public DragDropPointerEffects HandleDataDropped(DragDropInfo info)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!IsDropEnabled(info) || ExplorerODataDragItem.Read(info.Data) is not { } item)
                return DragDropPointerEffects.None;
            var point = info.VirtualBufferPosition.Position;
            if (point.Snapshot != view.TextSnapshot) return DragDropPointerEffects.None;
            bool navigate = item.Relationship is not null && (info.KeyStates & DragDropKeyStates.ShiftKey) != 0;
            tasks.RunAsync(() => DropAsync(point, item, navigate))
                .FileAndForget("XrmTools/OData/ExplorerDrop");
            return DragDropPointerEffects.Copy;
        }

        private async Task DropAsync(SnapshotPoint point, ExplorerODataDragItem item, bool navigate)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var snapshot = point.Snapshot;
            var line = point.GetContainingLine();
            string source = snapshot.GetText();
            int column = point.Position - line.Start.Position;
            string? target = null;
            string? method = null;
            ODataTargetPart[] parts = [];
            ODataTargetPart part = default;
            var document = ODataDocument.Parse(source, requestTarget: (_, requestMethod, text, targetParts) =>
            {
                foreach (var candidate in targetParts)
                {
                    if (candidate.Line != line.LineNumber || column < candidate.Column ||
                        column > candidate.Column + candidate.Length + candidate.TrailingWhitespace) continue;
                    target = text;
                    method = requestMethod;
                    parts = targetParts;
                    part = candidate;
                    break;
                }
            });

            if (item.Relationship is not null && (target is null || target == "/" || method != "GET")) return;
            bool newKeyRequest = item.KeyColumns is not null && target is null;
            if (newKeyRequest)
            {
                if (!string.IsNullOrWhiteSpace(line.GetText())) return;
                target = "/" + item.EntitySet;
            }
            if (item.KeyColumns is not null && !newKeyRequest && method is not ("GET" or "PATCH" or "DELETE" or "PUT" or "HEAD"))
                return;
            if (target is null)
            {
                if (item.Column is null && string.IsNullOrWhiteSpace(line.GetText()))
                {
                    if (TryCreateRequest(document, line, item.EntitySet, out string text))
                        ApplyEdit(line.Start, line.Length, text);
                    return;
                }
                ApplyEdit(point, 0, item.PlainText);
                return;
            }

            if (target == "/" && item.Column is null && item.KeyColumns is null)
            {
                ApplyEdit(line.Start + part.Column + part.Length, 0, item.EntitySet);
                return;
            }
            if (item.Column is not null && method != "GET" && target.IndexOf('?') < 0)
            {
                ApplyEdit(point, 0, item.PlainText);
                return;
            }
            if (item.Column is null && item.KeyColumns is null && method != "GET") return;

            var session = ODataBufferSession.Get(view.TextBuffer);
            var context = session?.GetExecutionDocument(source);
            if (client.Connection is not { } rpc)
            {
                await VS.StatusBar.ShowMessageAsync("Wait for the OData language server to start, then drop again.");
                return;
            }
            int offset = newKeyRequest ? target.Length : part.Offset + Math.Min(part.Length, column - part.Column);
            var request = new ODataExplorerDrop(target, offset,
                item.EntitySet, item.Column, context?.OrganizationUrl, UseImplicitSelect: method == "GET",
                Relationship: item.Relationship, Navigate: navigate, KeyColumns: item.KeyColumns);
            ODataExplorerDropEdit[]? edits;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                edits = await ODataRunClient.CallAsync<ODataExplorerDropEdit[]?>(rpc, "explorerDrop", request, timeout.Token);
            }
            catch (Exception ex) when (ex is RemoteInvocationException or ConnectionLostException or OperationCanceledException)
            {
                await VS.StatusBar.ShowMessageAsync("The OData language server could not process the drop. Try again.");
                return;
            }

            if (!IsCurrent()) return;
            // An empty string is a caret-only result. A missing string is an incomplete reply.
            if (edits is not null)
                edits = Array.FindAll(edits, candidate => candidate is { Text: not null, Label: not null });
            if (edits is null && item.Relationship is null && item.KeyColumns is null) ApplyEdit(point, 0, item.PlainText);
            else if (edits is [{ } edit]) Apply(edit);
            else if (edits is { Length: > 1 })
            {
                var menu = new ContextMenu { PlacementTarget = view.VisualElement, Placement = PlacementMode.MousePoint };
                foreach (var candidate in edits)
                {
                    var choice = new MenuItem { Header = candidate.Label };
                    choice.Click += (_, _) => Apply(candidate);
                    menu.Items.Add(choice);
                }
                menu.IsOpen = true;
            }
            else if (context?.OrganizationUrl is null)
                await VS.StatusBar.ShowMessageAsync("Select a Dataverse environment to drop into this query.");
            else if (navigate)
                await VS.StatusBar.ShowMessageAsync("Drop the relationship onto the URL path of a keyed row on either side of the relationship.");

            bool IsCurrent() => !view.IsClosed && view.TextSnapshot == snapshot &&
                (context is null || session?.IsExecutionDocumentCurrent(context) == true);

            void Apply(ODataExplorerDropEdit edit)
            {
                if (!IsCurrent()) return;
                if (newKeyRequest)
                {
                    if (edit.Offset == request.Target.Length && edit.Text.Length > 0 &&
                        TryCreateRequest(document, line, request.Target.TrimStart('/') + edit.Text, out string text))
                        ApplyEdit(line.Start, line.Length, text);
                    return;
                }
                if (MapTargetOffset(snapshot, parts, edit.Offset) is { } insertionPoint)
                {
                    if (edit.Text.Length > 0) ApplyEdit(insertionPoint, 0, edit.Text);
                    else
                    {
                        view.Selection.Clear();
                        view.Caret.MoveTo(insertionPoint);
                        view.Caret.EnsureVisible();
                    }
                }
            }
        }

        private void ApplyEdit(SnapshotPoint point, int length, string text)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (view.IsClosed || view.TextSnapshot != point.Snapshot ||
                view.Options.GetOptionValue(DefaultTextViewOptions.ViewProhibitUserInputId)) return;
            using var transaction = undoManagers.GetTextBufferUndoManager(view.TextBuffer).TextBufferUndoHistory
                .CreateTransaction("Insert Dataverse item");
            using var edit = view.TextBuffer.CreateEdit();
            if (!edit.Replace(point.Position, length, text) || !edit.HasEffectiveChanges) return;
            operations.AddBeforeTextBufferChangePrimitive();
            var snapshot = edit.Apply();
            if (edit.Canceled) return;
            view.Selection.Clear();
            view.Caret.MoveTo(new SnapshotPoint(snapshot, point.Position + text.Length));
            operations.AddAfterTextBufferChangePrimitive();
            transaction.Complete();
        }

        private static bool TryCreateRequest(ODataDocument document, ITextSnapshotLine line, string entitySet, out string text)
        {
            var snapshot = line.Snapshot;
            string newLine = line.GetLineBreakText();
            if (newLine.Length == 0) newLine = Environment.NewLine;
            text = "GET /" + entitySet;
            var request = document.FindRequestAtLine(line.LineNumber);
            if (request is null) return true;

            if (request.Line > line.LineNumber)
            {
                // Keep names and guards immediately above the request they already describe.
                for (int i = request.StartLine; i < line.LineNumber; i++)
                {
                    string above = snapshot.GetLineFromLineNumber(i).GetText().Trim();
                    if (ODataSyntax.IsComment(above) && !ODataSyntax.IsHeading(above)) return false;
                }
                text += newLine + "###";
                return true;
            }

            for (int i = line.LineNumber + 1; i < request.EndLine; i++)
                if (!string.IsNullOrWhiteSpace(snapshot.GetLineFromLineNumber(i).GetText())) return false;
            text = "###" + newLine + text;
            return true;
        }
    }
}
