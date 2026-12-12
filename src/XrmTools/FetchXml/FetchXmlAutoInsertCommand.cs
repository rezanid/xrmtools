#nullable enable
namespace XrmTools.FetchXml;

using Microsoft.VisualStudio.Commanding;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion.Data;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Editor.Commanding.Commands;
using Microsoft.VisualStudio.Text.Operations;
using Microsoft.VisualStudio.Utilities;
using System;
using System.ComponentModel.Composition;

[Export(typeof(ICommandHandler))]
[Name(nameof(FetchXmlAutoInsertCommand))]
[Order(Before = PredefinedCompletionNames.CompletionCommandHandler)]
[ContentType(FetchXmlLspContentType.Name)]
[TextViewRole(PredefinedTextViewRoles.Document)]
internal sealed class FetchXmlAutoInsertCommand : IChainedCommandHandler<TypeCharCommandArgs>
{
    [Import] internal ITextBufferUndoManagerProvider UndoManagers { get; set; } = null!;
    [Import] internal IEditorOperationsFactoryService EditorOperations { get; set; } = null!;
    [Import] internal IAsyncCompletionBroker CompletionBroker { get; set; } = null!;

    public string DisplayName => "Complete FetchXML markup";

    public CommandState GetCommandState(TypeCharCommandArgs args, Func<CommandState> nextCommandHandler)
        => nextCommandHandler();

    public void ExecuteCommand(TypeCharCommandArgs args, Action nextCommandHandler, CommandExecutionContext executionContext)
    {
        var view = args.TextView;
        var typed = args.TypedChar;
        if (typed is not ('>' or '=') || view.TextBuffer != args.SubjectBuffer || view.IsClosed ||
            !view.Selection.IsEmpty || view.Caret.Position.VirtualBufferPosition.IsInVirtualSpace ||
            typed == '=' && view.GetMultiSelectionBroker().HasMultipleSelections ||
            view.Options.GetOptionValue(DefaultTextViewOptions.ViewProhibitUserInputId))
        {
            nextCommandHandler();
            return;
        }

        var before = view.TextSnapshot;
        var position = view.Caret.Position.BufferPosition.Position;
        if (typed == '>' && position > 0 && before[position - 1] == '/')
        {
            nextCommandHandler();
            return;
        }

        var history = UndoManagers.GetTextBufferUndoManager(args.SubjectBuffer).TextBufferUndoHistory;
        using var transaction = history.CreateTransaction(DisplayName);
        var insertionPoint = before.CreateTrackingPoint(position, PointTrackingMode.Positive);
        nextCommandHandler();

        var after = view.TextSnapshot;
        SnapshotPoint? completionCaret = null;
        position = insertionPoint.GetPosition(after);
        if (!view.IsClosed && after != before && position > 0 && after[position - 1] == typed &&
            view.Caret.Position.BufferPosition.Position == position)
        {
            var text = after.GetText();
            (string Text, int CaretOffset)? insertion = typed == '='
                ? FetchXmlAttributeQuotes.GetInsertion(text, position)
                : FetchXmlClosingTag.GetInsertion(text, position) is { } closingTag ? (closingTag, 0) : null;
            if (insertion is { } completion)
            {
                using var edit = args.SubjectBuffer.CreateEdit();
                if (edit.Insert(position, completion.Text))
                {
                    var operations = EditorOperations.GetEditorOperations(view);
                    operations.AddBeforeTextBufferChangePrimitive();
                    var updated = edit.Apply();
                    if (!edit.Canceled)
                    {
                        var caret = new SnapshotPoint(updated, position + completion.CaretOffset);
                        view.Caret.MoveTo(caret);
                        operations.AddAfterTextBufferChangePrimitive();
                        if (typed == '=')
                            completionCaret = caret;
                    }
                }
            }
        }

        transaction.Complete();
        if (completionCaret is { } location && !view.IsClosed && view.Caret.Position.BufferPosition == location)
        {
            if (CompletionBroker.GetSession(view) is { IsDismissed: false } previous)
                previous.Dismiss();

            // The quotes were inserted as a buffer edit, so the editor did not see a TypeChar trigger.
            var trigger = new CompletionTrigger(CompletionTriggerReason.Insertion, after, '"');
            var token = executionContext.OperationContext.UserCancellationToken;
            CompletionBroker.TriggerCompletion(view, trigger, location, token)?.OpenOrUpdate(trigger, location, token);
        }
    }
}
