#nullable enable
namespace XrmTools.FetchXml;

using Microsoft.VisualStudio.Commanding;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Editor.Commanding.Commands;
using Microsoft.VisualStudio.Text.Editor.OptionsExtensionMethods;
using Microsoft.VisualStudio.Text.Operations;
using Microsoft.VisualStudio.Utilities;
using System;
using System.ComponentModel.Composition;

[Export(typeof(ICommandHandler))]
[Name(nameof(FetchXmlBetweenTagsReturnCommand))]
[Order(After = PredefinedCompletionNames.CompletionCommandHandler)]
[ContentType(FetchXmlLspContentType.Name)]
[TextViewRole(PredefinedTextViewRoles.Document)]
internal sealed class FetchXmlBetweenTagsReturnCommand : ICommandHandler<ReturnKeyCommandArgs>
{
    [Import] internal ITextBufferUndoManagerProvider UndoManagers { get; set; } = null!;
    [Import] internal IEditorOperationsFactoryService EditorOperations { get; set; } = null!;

    public string DisplayName => "Insert FetchXML element body";

    public CommandState GetCommandState(ReturnKeyCommandArgs args) => CommandState.Unspecified;

    public bool ExecuteCommand(ReturnKeyCommandArgs args, CommandExecutionContext executionContext)
    {
        var view = args.TextView;
        if (view.IsClosed || view.TextBuffer != args.SubjectBuffer || !view.Selection.IsEmpty ||
            view.Caret.Position.VirtualBufferPosition.IsInVirtualSpace || view.GetMultiSelectionBroker().HasMultipleSelections ||
            view.Options.GetOptionValue(DefaultTextViewOptions.ViewProhibitUserInputId))
            return false;

        var caret = view.Caret.Position.BufferPosition;
        var snapshot = caret.Snapshot;
        var position = caret.Position;
        if (position == 0 || position == snapshot.Length || snapshot[position - 1] != '>' || snapshot[position] != '<')
            return false;

        var options = view.Options;
        var newline = GetNewLine(caret.GetContainingLine(), options);
        var insertion = FetchXmlClosingTag.GetLineBreak(snapshot.GetText(), position, newline,
            Math.Max(1, options.GetIndentSize()), Math.Max(1, options.GetTabSize()), options.IsConvertTabsToSpacesEnabled());
        if (insertion is not { } body)
            return false;

        using var edit = args.SubjectBuffer.CreateEdit();
        if (!edit.Insert(position, body.Text))
            return false;

        var history = UndoManagers.GetTextBufferUndoManager(args.SubjectBuffer).TextBufferUndoHistory;
        using var transaction = history.CreateTransaction(DisplayName);
        var operations = EditorOperations.GetEditorOperations(view);
        operations.AddBeforeTextBufferChangePrimitive();
        var updated = edit.Apply();
        if (edit.Canceled)
            return false;

        view.Caret.MoveTo(new SnapshotPoint(updated, position + body.CaretOffset));
        operations.AddAfterTextBufferChangePrimitive();
        transaction.Complete();
        return true;
    }

    private static string GetNewLine(ITextSnapshotLine line, IEditorOptions options)
    {
        if (options.GetReplicateNewLineCharacter())
        {
            if (line.LineBreakLength > 0)
                return line.GetLineBreakText();
            if (line.LineNumber > 0)
                return line.Snapshot.GetLineFromLineNumber(line.LineNumber - 1).GetLineBreakText();
        }

        return options.GetNewLineCharacter();
    }
}
