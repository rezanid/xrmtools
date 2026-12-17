#nullable enable
namespace XrmTools.Sql;

using Community.VisualStudio.Toolkit;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Editor.DragDrop;
using Microsoft.VisualStudio.Text.Editor.OptionsExtensionMethods;
using Microsoft.VisualStudio.Text.Operations;
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.Utilities;
using Newtonsoft.Json.Linq;
using StreamJsonRpc;
using System;
using System.ComponentModel.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls.Primitives;
using XrmTools.FetchXml;
using ContextMenu = XrmTools.Shell.Controls.ContextMenu;
using MenuItem = XrmTools.Shell.Controls.MenuItem;

[Export(typeof(IDropHandlerProvider))]
[Name(nameof(SqlExplorerDropHandler))]
[ContentType(SqlContentType.Name)]
[DropFormat(FetchXmlExplorerDragItem.Format)]
[Order(Before = "DefaultTextDropHandler")]
[method: ImportingConstructor]
internal sealed class SqlExplorerDropHandler(SqlLanguageClient languageClient, ITextBufferUndoManagerProvider undoManagers,
    IEditorOperationsFactoryService editorOperations)
    : IDropHandlerProvider
{
    public IDropHandler GetAssociatedDropHandler(IWpfTextView view) =>
        new Handler(view, languageClient, undoManagers, editorOperations.GetEditorOperations(view));

    private sealed class Handler(IWpfTextView view, SqlLanguageClient languageClient, ITextBufferUndoManagerProvider undoManagers,
        IEditorOperations operations)
        : IDropHandler
    {
        private readonly JoinableTaskFactory tasks =
            ThreadHelper.JoinableTaskContext.CreateFactory(ThreadHelper.JoinableTaskContext.CreateCollection());

        public bool IsDropEnabled(DragDropInfo info) => !view.IsClosed &&
            !view.Options.GetOptionValue(DefaultTextViewOptions.ViewProhibitUserInputId) &&
            info.Data.GetDataPresent(FetchXmlExplorerDragItem.Format, autoConvert: false);

        public DragDropPointerEffects HandleDragStarted(DragDropInfo info) => HandleDraggingOver(info);
        public void HandleDragCanceled() { }
        public DragDropPointerEffects HandleDraggingOver(DragDropInfo info) =>
            IsDropEnabled(info) ? DragDropPointerEffects.Copy : DragDropPointerEffects.None;

        public DragDropPointerEffects HandleDataDropped(DragDropInfo info)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!IsDropEnabled(info) || FetchXmlExplorerDragItem.Read(info.Data) is not { } item)
                return DragDropPointerEffects.None;
            var point = info.VirtualBufferPosition.Position;
            if (point.Snapshot != view.TextBuffer.CurrentSnapshot) return DragDropPointerEffects.None;
            var line = point.GetContainingLine();
            var newline = view.Options.GetReplicateNewLineCharacter() && line.LineBreakLength > 0
                ? line.GetLineBreakText() : view.Options.GetNewLineCharacter();
            tasks.RunAsync(() => ApplyAsync(point, item, newline))
                .FileAndForget("XrmTools/Sql/ExplorerDrop");
            return DragDropPointerEffects.Copy;
        }

        private async Task ApplyAsync(SnapshotPoint point, FetchXmlExplorerDragItem item, string newline)
        {
            if (languageClient.ReadyConnection is not { } connection)
            {
                await VS.StatusBar.ShowMessageAsync("Wait for the SQL language server to start, then drop again.");
                return;
            }
            JObject? response;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                response = await connection.InvokeWithParameterObjectAsync<JObject?>("xrmtools/sql/explorerDrop", new
                {
                    text = point.Snapshot.GetText(),
                    offset = point.Position,
                    table = item.Table,
                    column = item.Column,
                    primaryColumn = item.PrimaryColumn,
                    linkedTable = item.Join?.Table,
                    from = item.Join?.From,
                    to = item.Join?.To,
                    newLine = newline
                }, timeout.Token);
            }
            catch (Exception exception) when (exception is OperationCanceledException or ConnectionLostException or RemoteInvocationException)
            {
                await VS.StatusBar.ShowMessageAsync("The SQL language server could not process the drop.");
                return;
            }

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (!IsCurrent()) return;
            if (response?["edit"] is JObject change)
                Apply(change);
            else if (response?["choices"] is JArray choices)
            {
                var menu = new ContextMenu { PlacementTarget = view.VisualElement, Placement = PlacementMode.MousePoint };
                foreach (var choice in choices.OfType<JObject>())
                {
                    if (choice["edit"] is not JObject candidate || (string?)choice["label"] is not { } label) continue;
                    var option = new MenuItem { Header = label };
                    option.Click += (_, _) => Apply(candidate);
                    menu.Items.Add(option);
                }
                if (menu.Items.Count > 0) menu.IsOpen = true;
            }
            else
            {
                await VS.StatusBar.ShowMessageAsync((string?)response?["message"] ??
                    "This Explorer item does not fit the SQL at the drop position.");
            }

            bool IsCurrent() => !view.IsClosed && point.Snapshot == view.TextBuffer.CurrentSnapshot &&
                connection == languageClient.ReadyConnection;

            void Apply(JObject candidate)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (!IsCurrent()) return;
                var start = (int)candidate["start"]!;
                var length = (int)candidate["length"]!;
                var text = (string)candidate["text"]!;
                if (start < 0 || length < 0 || start > point.Snapshot.Length - length || view.TextBuffer.IsReadOnly(new Span(start, length))) return;
                using var transaction = undoManagers.GetTextBufferUndoManager(view.TextBuffer).TextBufferUndoHistory.CreateTransaction("Insert Dataverse SQL");
                using var edit = view.TextBuffer.CreateEdit();
                if (!edit.Replace(start, length, text) || !edit.HasEffectiveChanges) return;
                operations.AddBeforeTextBufferChangePrimitive();
                var changed = edit.Apply();
                if (edit.Canceled) return;
                view.Selection.Clear();
                if (item.Column is not null)
                    view.Caret.MoveTo(new SnapshotPoint(changed, start + text.Length));
                view.Caret.EnsureVisible();
                operations.AddAfterTextBufferChangePrimitive();
                transaction.Complete();
            }
        }
    }
}
