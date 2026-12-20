#nullable enable
namespace XrmTools.CodeCompletion;

using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion.Data;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.ComponentModel.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using XrmTools.FetchXml;
using XrmTools.OData;
using XrmTools.Sql;

[Export(typeof(IAsyncCompletionItemManagerProvider))]
[Name(nameof(DataverseCompletionItemManagerProvider))]
[ContentType(ODataContentType.Name)]
[ContentType(FetchXmlLspContentType.Name)]
[ContentType(SqlContentType.Name)]
[Order(Before = PredefinedCompletionNames.DefaultCompletionItemManager)]
internal sealed class DataverseCompletionItemManagerProvider : IAsyncCompletionItemManagerProvider
{
    [ImportMany]
    internal IEnumerable<Lazy<IAsyncCompletionItemManagerProvider, IDictionary<string, object>>> Providers { get; set; } = [];

    public IAsyncCompletionItemManager? GetOrCreate(ITextView textView)
    {
        var provider = Providers.FirstOrDefault(export => export.Metadata.TryGetValue("Name", out var name) &&
            name is PredefinedCompletionNames.DefaultCompletionItemManager);
        return provider?.Value.GetOrCreate(textView) is { } manager ? new DataverseCompletionItemManager(manager) : null;
    }
}

internal sealed class DataverseCompletionItemManager(IAsyncCompletionItemManager inner) : IAsyncCompletionItemManager2
{
    public Task<ImmutableArray<CompletionItem>> SortCompletionListAsync(IAsyncCompletionSession session,
        AsyncCompletionSessionInitialDataSnapshot data, CancellationToken token) => inner.SortCompletionListAsync(session, data, token);

    public async Task<CompletionList<CompletionItem>> SortCompletionItemListAsync(IAsyncCompletionSession session,
        AsyncCompletionSessionInitialDataSnapshot data, CancellationToken token) => inner is IAsyncCompletionItemManager2 manager
        ? await manager.SortCompletionItemListAsync(session, data, token).ConfigureAwait(false)
        : session.CreateCompletionList(await inner.SortCompletionListAsync(session, data, token).ConfigureAwait(false));

    public async Task<FilteredCompletionModel> UpdateCompletionListAsync(IAsyncCompletionSession session,
        AsyncCompletionSessionDataSnapshot data, CancellationToken token)
    {
        HashSet<CompletionFilter>? categories = null;
        foreach (var item in data.InitialSortedItemList)
        {
            token.ThrowIfCancellationRequested();
            if (GetCategory(item) is { } category)
                (categories ??= []).Add(category);
        }
        if (categories is null)
            return await inner.UpdateCompletionListAsync(session, data, token).ConfigureAwait(false);

        var selected = data.SelectedFilters.Where(state => state.IsSelected && categories.Contains(state.Filter))
            .Select(state => state.Filter).ToHashSet();
        // Keep the original LSP items so Visual Studio retains their commit edits and documentation.
        using var filteredCandidates = selected.Count == 0 ? null : session.CreateCompletionList(
            data.InitialSortedItemList.Where(item => GetCategory(item) is { } category && selected.Contains(category)));
        var nativeFilters = data.SelectedFilters.Where(state => !categories.Contains(state.Filter)).ToImmutableArray();
        var input = new AsyncCompletionSessionDataSnapshot(filteredCandidates ?? data.InitialSortedItemList, data.Snapshot, data.Trigger, data.InitialTrigger,
            nativeFilters, data.IsSoftSelected, data.DisplaySuggestionItem, data.Defaults);
        var result = await inner.UpdateCompletionListAsync(session, input, token).ConfigureAwait(false);
        if (result is null)
            return result!;

        var filters = result.Filters.AddRange(categories.OrderBy(category => category.DisplayText, StringComparer.Ordinal)
            .Select(category => new CompletionFilterWithState(category, isAvailable: true, isSelected: selected.Contains(category))));
        return new FilteredCompletionModel(result.Items, result.SelectedItemIndex, filters, result.SelectionHint,
            result.CenterSelection, result.UniqueItem);
    }

    private static CompletionFilter? GetCategory(CompletionItem item) =>
        DataverseCompletionMiddleLayer.GetFilter(item.Icon?.AutomationName);
}
