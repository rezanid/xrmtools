#nullable enable
namespace XrmTools.FetchXml;

using Community.VisualStudio.Toolkit;
using Microsoft.Language.Xml;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Editor.DragDrop;
using Microsoft.VisualStudio.Text.Editor.OptionsExtensionMethods;
using Microsoft.VisualStudio.Text.Operations;
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.Utilities;
using StreamJsonRpc;
using System;
using System.ComponentModel.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls.Primitives;
using ContextMenu = XrmTools.Shell.Controls.ContextMenu;
using MenuItem = XrmTools.Shell.Controls.MenuItem;
using TextBlock = XrmTools.Shell.Controls.TextBlock;

[Export(typeof(IDropHandlerProvider))]
[Name(nameof(FetchXmlExplorerDropHandlerProvider))]
[ContentType(FetchXmlLspContentType.Name)]
[DropFormat(FetchXmlExplorerDragItem.Format)]
[Order(Before = "DefaultTextDropHandler")]
internal sealed class FetchXmlExplorerDropHandlerProvider : IDropHandlerProvider
{
    [Import] internal ITextBufferUndoManagerProvider UndoManagers { get; set; } = null!;
    [Import] internal IEditorOperationsFactoryService EditorOperations { get; set; } = null!;
    [Import] internal FetchXmlLanguageClient LanguageClient { get; set; } = null!;

    public IDropHandler GetAssociatedDropHandler(IWpfTextView view) =>
        new Handler(view, UndoManagers, EditorOperations.GetEditorOperations(view), LanguageClient);

    private sealed class Handler(IWpfTextView view, ITextBufferUndoManagerProvider undoManagers, IEditorOperations operations,
        FetchXmlLanguageClient languageClient)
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

            var options = view.Options;
            var line = point.GetContainingLine();
            var newline = options.GetReplicateNewLineCharacter() && line.LineBreakLength > 0
                ? line.GetLineBreakText() : options.GetNewLineCharacter();
            var indent = options.IsConvertTabsToSpacesEnabled() ? new string(' ', Math.Max(1, options.GetIndentSize())) : "\t";
            var source = point.Snapshot.GetText();
            var planned = FetchXmlExplorerDropEdit.Plan(source, point.Position, item, newline, indent, out var target);
            if (target?.GetAttribute("name")?.Value is { } parent && target is not null)
            {
                tasks.RunAsync(() => DropRelatedTableAsync(point.Snapshot, source, target, parent, item.Table, newline, indent, planned))
                    .FileAndForget("XrmTools/FetchXml/ExplorerDrop");
                return DragDropPointerEffects.Copy;
            }
            return planned is not null && Apply(point.Snapshot, planned)
                ? DragDropPointerEffects.Copy : DragDropPointerEffects.None;
        }

        private async Task DropRelatedTableAsync(ITextSnapshot snapshot, string source, IXmlElementSyntax target,
            string parent, string linked, string newline, string indent, FetchXmlExplorerDropEdit? fallback)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (languageClient.ReadyConnection is not { } session)
            {
                await VS.StatusBar.ShowMessageAsync("Wait for the FetchXML language server to start, then drop again.");
                return;
            }

            FetchXmlRelationshipChoice[]? choices;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                choices = await session.Connection.InvokeWithParameterObjectAsync<FetchXmlRelationshipChoice[]?>(
                    "xrmtools/fetchxml/relationships", new { parent, linked }, timeout.Token);
            }
            catch (Exception ex) when (ex is RemoteInvocationException or ConnectionLostException or OperationCanceledException)
            {
                if (IsCurrent(snapshot))
                    await VS.StatusBar.ShowMessageAsync("Could not load FetchXML relationships. Try the drop again.");
                return;
            }

            if (!IsCurrentDrop()) return;
            if (choices is null)
            {
                await VS.StatusBar.ShowMessageAsync("FetchXML relationship metadata is unavailable for the selected environment.");
                return;
            }
            if (choices.Any(choice => choice is null || string.IsNullOrWhiteSpace(choice.Label) ||
                !FetchXmlExplorerDropEdit.IsValidRelationship(choice.Link)))
            {
                await VS.StatusBar.ShowMessageAsync("The FetchXML language server returned incomplete relationship data.");
                return;
            }
            if (choices.Length == 0)
            {
                if (fallback is not null)
                    Apply(snapshot, fallback);
                else
                    await VS.StatusBar.ShowMessageAsync($"No relationship found between {parent} and {linked}.");
                return;
            }

            var edits = choices.Select(choice => (choice.Label,
                    Edit: FetchXmlExplorerDropEdit.PlanRelationship(source, target, choice.Link, newline, indent)))
                .Where(choice => choice.Edit is not null).ToArray();
            if (edits is [{ Edit: { } single }])
                Apply(snapshot, single);
            else if (edits.Length > 1)
            {
                var menu = new ContextMenu { PlacementTarget = view.VisualElement, Placement = PlacementMode.MousePoint };
                foreach (var choice in edits)
                {
                    var item = new MenuItem { Header = new TextBlock { Text = choice.Label } };
                    item.Click += (_, _) =>
                    {
                        if (IsCurrentDrop())
                            Apply(snapshot, choice.Edit!);
                    };
                    menu.Items.Add(item);
                }
                menu.IsOpen = true;
            }

            bool IsCurrentDrop() => IsCurrent(snapshot) && languageClient.ReadyConnection == session;
        }

        private bool Apply(ITextSnapshot original, FetchXmlExplorerDropEdit planned)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!IsCurrent(original)) return false;
            using var transaction = undoManagers.GetTextBufferUndoManager(view.TextBuffer).TextBufferUndoHistory
                .CreateTransaction("Insert Dataverse item");
            using var edit = view.TextBuffer.CreateEdit();
            if (!edit.Replace(planned.Start, planned.Length, planned.Text) || !edit.HasEffectiveChanges)
                return false;

            operations.AddBeforeTextBufferChangePrimitive();
            var snapshot = edit.Apply();
            if (edit.Canceled) return false;

            view.Selection.Clear();
            view.Caret.MoveTo(new SnapshotPoint(snapshot, planned.Start + planned.CaretOffset));
            view.Caret.EnsureVisible();
            operations.AddAfterTextBufferChangePrimitive();
            transaction.Complete();
            return true;
        }

        private bool IsCurrent(ITextSnapshot snapshot) => !view.IsClosed && view.TextBuffer.CurrentSnapshot == snapshot &&
            !view.Options.GetOptionValue(DefaultTextViewOptions.ViewProhibitUserInputId);
    }
}
