#nullable enable
namespace XrmTools.OData;

using Microsoft.VisualStudio.Commanding;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Editor.Commanding;
using Microsoft.VisualStudio.Text.Editor.Commanding.Commands;
using Microsoft.VisualStudio.Text.Operations;
using Microsoft.VisualStudio.Utilities;
using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Linq;

[Export(typeof(ICommandHandler))]
[Name(nameof(ODataCommentCommands))]
[ContentType(ODataContentType.Name)]
[TextViewRole(PredefinedTextViewRoles.Document)]
internal sealed class ODataCommentCommands : ICommandHandler<CommentSelectionCommandArgs>,
    ICommandHandler<UncommentSelectionCommandArgs>, ICommandHandler<ToggleLineCommentCommandArgs>
{
    [Import] internal ITextBufferUndoManagerProvider UndoManagers { get; set; } = null!;
    [Import] internal IEditorOperationsFactoryService EditorOperations { get; set; } = null!;

    public string DisplayName => "Comment OData lines";

    public CommandState GetCommandState(CommentSelectionCommandArgs args) => State(args);
    public CommandState GetCommandState(UncommentSelectionCommandArgs args) => State(args);
    public CommandState GetCommandState(ToggleLineCommentCommandArgs args) => State(args);

    public bool ExecuteCommand(CommentSelectionCommandArgs args, CommandExecutionContext context) => Edit(args, uncomment: false);
    public bool ExecuteCommand(UncommentSelectionCommandArgs args, CommandExecutionContext context) => Edit(args, uncomment: true);
    public bool ExecuteCommand(ToggleLineCommentCommandArgs args, CommandExecutionContext context) => Edit(args, uncomment: null);

    private static CommandState State(EditorCommandArgs args) =>
        CanEdit(args) ? CommandState.Available : CommandState.Unspecified;

    private static bool CanEdit(EditorCommandArgs args) =>
        args.SubjectBuffer == args.TextView.TextBuffer && !args.TextView.IsClosed &&
        !args.TextView.Options.GetOptionValue(DefaultTextViewOptions.ViewProhibitUserInputId);

    private bool Edit(EditorCommandArgs args, bool? uncomment)
    {
        if (!CanEdit(args)) return false;
        var view = args.TextView;
        var lines = GetLines(view).Select(line => (Line: line, Text: line.GetText()))
            .Where(item => !string.IsNullOrWhiteSpace(item.Text)).ToArray();
        bool remove = uncomment ?? lines.All(item => CommentPrefixLength(item.Text.TrimStart()) > 0);
        using var edit = args.SubjectBuffer.CreateEdit();
        foreach (var (line, text) in lines)
        {
            string content = text.TrimStart();
            int position = line.Start.Position + text.Length - content.Length;
            int length = CommentPrefixLength(content);
            if (remove)
            {
                if (length > 0 && !edit.Delete(position, length)) return true;
            }
            else if (!edit.Insert(line.Start.Position, "// ")) return true;
        }
        if (!edit.HasEffectiveChanges) return true;

        var history = UndoManagers.GetTextBufferUndoManager(args.SubjectBuffer).TextBufferUndoHistory;
        using var transaction = history.CreateTransaction(remove ? "Uncomment OData lines" : "Comment OData lines");
        var operations = EditorOperations.GetEditorOperations(view);
        operations.AddBeforeTextBufferChangePrimitive();
        edit.Apply();
        if (!edit.Canceled)
        {
            operations.AddAfterTextBufferChangePrimitive();
            transaction.Complete();
        }
        return true;
    }

    private static IEnumerable<ITextSnapshotLine> GetLines(ITextView view)
    {
        if (view.Selection.IsEmpty)
        {
            yield return view.Caret.Position.BufferPosition.GetContainingLine();
            yield break;
        }
        var seen = new HashSet<int>();
        foreach (var span in view.Selection.SelectedSpans)
        {
            int start = span.Start.GetContainingLine().LineNumber;
            // A stream selection ending at column zero excludes that final line.
            int end = (span.IsEmpty ? span.Start : span.End - 1).GetContainingLine().LineNumber;
            for (int line = start; line <= end; line++)
                if (seen.Add(line)) yield return span.Snapshot.GetLineFromLineNumber(line);
        }
    }

    internal static int CommentPrefixLength(string content)
    {
        if (!content.StartsWith("//", StringComparison.Ordinal)) return 0;
        string payload = content.Substring(2).TrimStart();
        if (ODataSyntax.IsNameDirective(payload) || ODataSyntax.IsIfDirective(payload) || ODataSyntax.IsAssertDirective(payload))
            return 0;
        return content.Length > 2 && content[2] == ' ' ? 3 : 2;
    }
}
