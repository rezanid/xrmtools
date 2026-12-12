#nullable enable
namespace XrmTools.FetchXml;

using Microsoft.Language.Xml;
using Microsoft.VisualStudio.Commanding;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Editor.Commanding;
using Microsoft.VisualStudio.Text.Editor.Commanding.Commands;
using Microsoft.VisualStudio.Utilities;
using System;
using System.ComponentModel.Composition;

[Export(typeof(IWpfTextViewCreationListener))]
[Export(typeof(ICommandHandler))]
[Name(nameof(FetchXmlCompletionSessionGuard))]
[Order(Before = PredefinedCompletionNames.CompletionCommandHandler)]
[ContentType(FetchXmlLspContentType.Name)]
[TextViewRole(PredefinedTextViewRoles.Document)]
internal sealed class FetchXmlCompletionSessionGuard : IWpfTextViewCreationListener,
    IChainedCommandHandler<TypeCharCommandArgs>, IChainedCommandHandler<ReturnKeyCommandArgs>,
    IChainedCommandHandler<TabKeyCommandArgs>
{
    [Import] internal IAsyncCompletionBroker Broker { get; set; } = null!;

    public string DisplayName => "Dismiss stale FetchXML completion";

    public void TextViewCreated(IWpfTextView view)
    {
        view.Caret.PositionChanged += CaretMoved;
        view.TextBuffer.PostChanged += BufferChanged;
        view.Closed += Closed;

        void CaretMoved(object sender, CaretPositionChangedEventArgs args) => DismissIfStale(view);
        void BufferChanged(object sender, EventArgs args)
        {
            if (ThreadHelper.CheckAccess())
                DismissIfStale(view);
        }
        void Closed(object sender, EventArgs args)
        {
            view.Caret.PositionChanged -= CaretMoved;
            view.TextBuffer.PostChanged -= BufferChanged;
            view.Closed -= Closed;
        }
    }

    public CommandState GetCommandState(TypeCharCommandArgs args, Func<CommandState> next) => next();
    public CommandState GetCommandState(ReturnKeyCommandArgs args, Func<CommandState> next) => next();
    public CommandState GetCommandState(TabKeyCommandArgs args, Func<CommandState> next) => next();

    public void ExecuteCommand(TypeCharCommandArgs args, Action next, CommandExecutionContext executionContext)
    {
        if (args.SubjectBuffer == args.TextView.TextBuffer)
            DismissIfStale(args.TextView, args.TypedChar);
        next();
    }

    public void ExecuteCommand(ReturnKeyCommandArgs args, Action next, CommandExecutionContext executionContext) =>
        BeforeCommit(args, next);

    public void ExecuteCommand(TabKeyCommandArgs args, Action next, CommandExecutionContext executionContext) =>
        BeforeCommit(args, next);

    private void BeforeCommit(EditorCommandArgs args, Action next)
    {
        if (args.SubjectBuffer == args.TextView.TextBuffer)
            DismissIfStale(args.TextView);
        next();
    }

    private void DismissIfStale(ITextView view, char? typed = null)
    {
        if (view.IsClosed || !view.TextBuffer.ContentType.IsOfType(FetchXmlLspContentType.Name) ||
            Broker.GetSession(view) is not { IsDismissed: false } session)
            return;

        var caret = view.Caret.Position.BufferPosition;
        var syntax = view.Properties.GetOrCreateSingletonProperty(() => new CompletionSnapshot());
        var scope = syntax.Find(caret);
        if (view.Caret.Position.VirtualBufferPosition.IsInVirtualSpace || scope is not { } context ||
            session.ApplicableToSpan is { } span && span.TextBuffer == caret.Snapshot.TextBuffer &&
                !context.ContainsSessionStart(syntax.Text, span.GetStartPoint(caret.Snapshot).Position, caret.Position) ||
            typed is { } character && LeavesContext(context, syntax.Text, character))
            session.Dismiss();
    }

    private static bool LeavesContext(FetchXmlCompletionContext context, string text, char typed) =>
        typed is '<' or '>' || (context.Kind switch
        {
            FetchXmlCompletionKind.AttributeValue => typed == text[context.Span.Start - 1],
            FetchXmlCompletionKind.ConditionValue => typed is '\r' or '\n',
            _ => typed is '=' or '/' || char.IsWhiteSpace(typed)
        });

    private sealed class CompletionSnapshot
    {
        private ITextSnapshot? snapshot;
        private XmlDocumentSyntax? document;
        internal string Text { get; private set; } = "";

        internal FetchXmlCompletionContext? Find(SnapshotPoint caret)
        {
            if (snapshot != caret.Snapshot)
            {
                Text = caret.Snapshot.GetText();
                document = Parser.ParseText(Text);
                snapshot = caret.Snapshot;
            }

            return FetchXmlCompletionContext.Find(document!, Text, caret.Position);
        }
    }
}
