#nullable enable
namespace XrmTools.OData;

using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion.Data;
using Microsoft.VisualStudio.Core.Imaging;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Adornments;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Editor.Commanding.Commands;
using Microsoft.VisualStudio.Utilities;
using Microsoft.VisualStudio.Commanding;
using System;
using System.Collections.Immutable;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

[Export(typeof(IAsyncCompletionSourceProvider))]
[Name(nameof(ODataCompletionProvider))]
[ContentType(ODataContentType.Name)]
internal sealed class ODataCompletionProvider : IAsyncCompletionSourceProvider
{
    [Import] private ODataRunClient Execution { get; set; } = null!;

    public IAsyncCompletionSource GetOrCreate(ITextView textView)
        => textView.Properties.GetOrCreateSingletonProperty(() => new ODataCompletionSource(textView, Execution));
}

[Export(typeof(ICommandHandler))]
[Name(nameof(ODataResponseCompletionCommand))]
[Order(Before = PredefinedCompletionNames.CompletionCommandHandler)]
[ContentType(ODataContentType.Name)]
[TextViewRole(PredefinedTextViewRoles.Document)]
internal sealed class ODataResponseCompletionCommand : IChainedCommandHandler<TypeCharCommandArgs>
{
    [Import] internal IAsyncCompletionBroker Broker { get; set; } = null!;

    public string DisplayName => "Complete OData response references";

    public CommandState GetCommandState(TypeCharCommandArgs args, Func<CommandState> nextCommandHandler)
        => nextCommandHandler();

    public void ExecuteCommand(TypeCharCommandArgs args, Action nextCommandHandler, CommandExecutionContext executionContext)
    {
        if (args.TypedChar is not ('.' or '[') || args.TextView.TextBuffer != args.SubjectBuffer)
        {
            nextCommandHandler();
            return;
        }

        var view = args.TextView;
        var before = view.TextSnapshot;
        var previous = Broker.GetSession(view);
        nextCommandHandler();
        if (view.IsClosed || view.TextSnapshot == before) return;
        var caret = view.Caret.Position.BufferPosition;
        var line = caret.GetContainingLine();
        if (!ODataCompletion.StartsResponseSegment(line.GetText(), caret.Position - line.Start.Position, args.TypedChar)) return;

        var active = Broker.GetSession(view);
        // The previous list filters its own segment. A separator starts a new applicable span.
        if (active is not null && active != previous && !active.IsDismissed) return;
        active?.Dismiss();
        var trigger = new CompletionTrigger(CompletionTriggerReason.Insertion, before, args.TypedChar);
        var token = executionContext.OperationContext.UserCancellationToken;
        Broker.TriggerCompletion(view, trigger, caret, token)?.OpenOrUpdate(trigger, caret, token);
    }
}

internal sealed class ODataCompletionSource : IAsyncCompletionSource
{
    private readonly ITextView textView;

    private readonly ODataRunClient execution;

    public ODataCompletionSource(ITextView textView, ODataRunClient execution)
    {
        this.textView = textView;
        this.execution = execution;
    }

    private static readonly object DescriptionKey = new();
    private static readonly (ImageElement Icon, ImmutableArray<CompletionFilter> Filters) DocumentVariables =
        CreateCategory("Document variables", "V", KnownMonikers.LocalVariable);
    private static readonly (ImageElement Icon, ImmutableArray<CompletionFilter> Filters) EnvironmentVariables =
        CreateCategory("Environment variables", "E", KnownMonikers.Environment);
    private static readonly (ImageElement Icon, ImmutableArray<CompletionFilter> Filters) BuiltInVariables =
        CreateCategory("Built-in variables", "B", KnownMonikers.Constant);
    private static readonly (ImageElement Icon, ImmutableArray<CompletionFilter> Filters) NamedRequests =
        CreateCategory("Named requests", "N", KnownMonikers.Web);
    private static readonly (ImageElement Icon, ImmutableArray<CompletionFilter> Filters) ResponseMembers =
        (CreateIcon("Response member", KnownMonikers.Property), ImmutableArray<CompletionFilter>.Empty);

    private static (ImageElement Icon, ImmutableArray<CompletionFilter> Filters) CreateCategory(string label, string accessKey, ImageMoniker moniker)
    {
        var icon = CreateIcon(label, moniker);
        return (icon, [new CompletionFilter(label, accessKey, icon)]);
    }

    private static ImageElement CreateIcon(string label, ImageMoniker moniker)
        => new(new ImageId(moniker.Guid, moniker.Id), label);

    public CompletionStartData InitializeCompletion(CompletionTrigger trigger, SnapshotPoint triggerLocation, CancellationToken cancellationToken)
        => TryGetSpan(triggerLocation, out var span, out _)
            ? new CompletionStartData(CompletionParticipation.ExclusivelyProvidesItems, span)
            : CompletionStartData.DoesNotParticipateInCompletion;

    public async Task<CompletionContext> GetCompletionContextAsync(
        IAsyncCompletionSession session, CompletionTrigger trigger, SnapshotPoint triggerLocation,
        SnapshotSpan applicableToSpan, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var line = triggerLocation.GetContainingLine();
        int column = triggerLocation.Position - line.Start.Position;
        var buffer = triggerLocation.Snapshot.TextBuffer;
        var context = ODataBufferSession.Get(buffer);
        if (!TryGetSpan(triggerLocation, out _, out _) || context is null ||
            context.GetExecutionDocument(triggerLocation.Snapshot.GetText()) is not { } document)
            return CompletionContext.Empty;

        var entries = await context.GetRemoteExecution(execution)
            .CompleteAsync(document, line.GetText(), column, cancellationToken).ConfigureAwait(false);
        return context.IsExecutionDocumentCurrent(document) && ReferenceEquals(buffer.CurrentSnapshot, triggerLocation.Snapshot)
            ? MakeContext(entries) : CompletionContext.Empty;
    }

    private CompletionContext MakeContext(IEnumerable<ODataCompletionItem> entries)
    {
        var items = entries.Select(entry =>
        {
            var category = entry.Kind switch
            {
                ODataCompletionKind.DocumentVariable => DocumentVariables,
                ODataCompletionKind.EnvironmentVariable => EnvironmentVariables,
                ODataCompletionKind.BuiltInVariable => BuiltInVariables,
                ODataCompletionKind.NamedRequest => NamedRequests,
                _ => ResponseMembers
            };
            var item = new CompletionItem(entry.Text, this, category.Icon, category.Filters);
            item.Properties.AddProperty(DescriptionKey, entry.Description);
            return item;
        }).ToImmutableArray();
        return items.Length == 0 ? CompletionContext.Empty : new CompletionContext(items);
    }

    public Task<object> GetDescriptionAsync(IAsyncCompletionSession session, CompletionItem item, CancellationToken cancellationToken)
        => Task.FromResult<object>(item.Properties.GetProperty<string>(DescriptionKey));

    private static bool TryGetSpan(SnapshotPoint point, out SnapshotSpan span, out string qualifier)
    {
        var line = point.GetContainingLine();
        string text = line.GetText();
        int column = point.Position - line.Start.Position;
        qualifier = "";
        if (ODataCompletion.TryGetCapturedSpan(text, column, out int start, out int length, out _, out _) ||
            ODataCompletion.TryGetSpan(text, column, out start, out length, out qualifier))
        {
            span = new SnapshotSpan(point.Snapshot, line.Start.Position + start, length);
            return true;
        }
        span = default;
        return false;
    }
}
