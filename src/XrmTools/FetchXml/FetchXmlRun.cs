#nullable enable
namespace XrmTools.FetchXml;

using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using XrmTools.Sql;

internal sealed record SqlWindowCursor(int Page, string? Cookie, long RowsRead, int Skip, int Remaining);
internal sealed record FetchXmlQueryPage(JArray Rows, bool More, string? Cookie, int? UnfilteredCount = null,
    SqlWindowCursor? NextWindow = null)
{
    internal int CountBeforeFiltering => UnfilteredCount ?? Rows.Count;
}

internal sealed class FetchXmlPagingException(string message) : InvalidOperationException(message);

internal sealed class FetchXmlRun
{
    internal const int DefaultPageSize = 500;
    internal const int SimplePagingLimit = 50_000;
    private const int CachePageLimit = 5;
    private const long CacheSizeLimit = 32 * 1024 * 1024;
    private readonly XElement query;
    private readonly Func<string, CancellationToken, Task<FetchXmlQueryPage>> fetch;
    private readonly Dictionary<int, (string? Cookie, long RowsBefore)> bookmarks = [];
    private readonly List<(int Number, FetchXmlResultSet Rows, long Size)> cache = [];
    private readonly bool hasTop;
    private readonly SqlHavingPlan? having;
    private readonly SqlWindow? window;
    private readonly Dictionary<int, SqlWindowCursor> windowBookmarks = [];

    internal FetchXmlRun(string xml, int pageSize, Func<string, CancellationToken, Task<FetchXmlQueryPage>> fetch,
        bool exportFromQueryPage = false, string? environmentName = null, SqlHavingPlan? having = null, SqlWindow? window = null)
    {
        this.fetch = fetch;
        this.having = having;
        this.window = window;
        EnvironmentName = environmentName;
        query = XElement.Parse(xml, LoadOptions.PreserveWhitespace);
        hasTop = query.Attribute("top") is not null;
        if (!hasTop && query.Attribute("count") is null)
            query.SetAttributeValue("count", pageSize > 0 ? pageSize : DefaultPageSize);
        FirstPage = hasTop ? 1 : (int?)query.Attribute("page") ?? 1;
        var initialCookie = (string?)query.Attribute("paging-cookie");
        bookmarks.Add(FirstPage, (initialCookie, 0));
        if (window is not null) windowBookmarks.Add(FirstPage, new(FirstPage, initialCookie, 0, window.Offset, window.Fetch));
        ExportStart = exportFromQueryPage ? (FirstPage, initialCookie) : (1, null);
    }

    internal int FirstPage { get; }
    internal string? EnvironmentName { get; }
    internal (int Page, string? Cookie) ExportStart { get; }
    internal int CurrentPage { get; private set; }
    internal bool HasNext => !hasTop && CurrentPage < int.MaxValue &&
        (window is null ? bookmarks.ContainsKey(CurrentPage + 1) : windowBookmarks.ContainsKey(CurrentPage + 1));
    internal bool HasPrevious => CurrentPage > FirstPage;
    internal bool IsLimitedByTop => hasTop;
    internal SqlWindowCursor? InitialWindow => window is null ? null : new(FirstPage, null, 0, window.Offset, window.Fetch);

    internal async Task<(FetchXmlResultSet Rows, FetchXmlQueryPage? Response, long Size)> ReadAsync(int page, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int cached = cache.FindIndex(entry => entry.Number == page);
        if (cached >= 0)
        {
            var entry = cache[cached];
            return (entry.Rows, null, entry.Size);
        }

        var response = window is null
            ? await FetchAsync(page, bookmarks[page].Cookie, token).ConfigureAwait(false)
            : await FetchWindowAsync(windowBookmarks[page], token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var rows = FetchXmlResultSet.Create(response.Rows);
        return (rows, response, EstimateSize(response.Rows) + 16L * rows.Rows.Count * rows.Columns.Count);
    }

    internal void Show(int page, (FetchXmlResultSet Rows, FetchXmlQueryPage? Response, long Size) result)
    {
        var response = result.Response;
        if (window is not null && response is not null)
        {
            if (response.NextWindow is { } next && page < int.MaxValue)
                windowBookmarks[page + 1] = next;
        }
        else if (!hasTop && response is not null)
        {
            var (previousCookie, rowsBefore) = bookmarks[page];
            var rowsThrough = rowsBefore + response.CountBeforeFiltering;
            var cookie = DecodeCookie(response.Cookie);
            if (cookie is null && (previousCookie is null || response.More) && rowsThrough >= SimplePagingLimit)
                throw new InvalidOperationException("Dataverse reached the 50,000-row simple paging limit without a paging cookie. Narrow the query or change its sort to support paging cookies.");
            if (response.More)
            {
                if (response.CountBeforeFiltering == 0) throw new InvalidOperationException("Dataverse reported more rows after returning an empty page.");
                if (cookie is not null && string.Equals(cookie, previousCookie, StringComparison.Ordinal))
                    throw new InvalidOperationException("Dataverse returned the same paging cookie twice.");
                if (page < int.MaxValue && !bookmarks.ContainsKey(page + 1)) bookmarks.Add(page + 1, (cookie, rowsThrough));
            }
        }

        cache.RemoveAll(entry => entry.Number == page);
        if (result.Size <= CacheSizeLimit) cache.Add((page, result.Rows, result.Size));
        long bytes = 0;
        for (int i = cache.Count - 1; i >= 0; i--)
        {
            bytes += cache[i].Size;
            if (cache.Count - i <= CachePageLimit && bytes <= CacheSizeLimit) continue;
            cache.RemoveRange(0, i + 1);
            break;
        }
        CurrentPage = page;
    }

    internal Task<FetchXmlQueryPage> FetchAsync(int page, string? cookie, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var request = new XElement(query);
        if (!hasTop)
        {
            request.SetAttributeValue("page", page.ToString(CultureInfo.InvariantCulture));
            request.SetAttributeValue("paging-cookie", cookie);
        }
        var response = fetch(Serialize(request), token);
        return having is null ? response : ApplyHavingAsync(response, having, token);
    }

    internal async Task<FetchXmlQueryPage> FetchWindowAsync(SqlWindowCursor cursor, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var response = await FetchAsync(cursor.Page, cursor.Cookie, token).ConfigureAwait(false);
            int rawCount = response.CountBeforeFiltering;
            long rowsRead = cursor.RowsRead + rawCount;
            int skip = Math.Min(cursor.Skip, response.Rows.Count);
            int take = Math.Min(cursor.Remaining, response.Rows.Count - skip);
            var selected = new JArray();
            for (int i = skip; i < skip + take; i++)
            {
                token.ThrowIfCancellationRequested();
                selected.Add(response.Rows[i]);
            }
            int remaining = cursor.Remaining - take;
            var next = DecodeCookie(response.Cookie);
            if (next is null && (cursor.Cookie is null || response.More) && rowsRead >= SimplePagingLimit)
                throw new FetchXmlPagingException("Dataverse reached the 50,000-row simple paging limit without a paging cookie. Narrow the query or change its sort to support paging cookies.");
            if (remaining == 0) return new(selected, false, null);
            if (!response.More) return new(selected, false, null);
            if (rawCount == 0 || next is not null && next == cursor.Cookie)
                throw new FetchXmlPagingException("Dataverse did not advance to the next page.");
            cursor = new(checked(cursor.Page + 1), next, rowsRead, cursor.Skip - skip, remaining);
            if (selected.Count != 0) return new(selected, true, null, NextWindow: cursor);
        }
    }

    private static async Task<FetchXmlQueryPage> ApplyHavingAsync(Task<FetchXmlQueryPage> pending, SqlHavingPlan filter, CancellationToken token)
    {
        var page = await pending.ConfigureAwait(false);
        var rows = new JArray();
        foreach (JObject row in page.Rows)
        {
            token.ThrowIfCancellationRequested();
            if (filter.Matches(row, static (item, alias) => (item[alias] as JValue)?.Value)) rows.Add(row);
        }
        return page with { Rows = rows, UnfilteredCount = page.CountBeforeFiltering };
    }

    internal static string Serialize(XElement root, bool indent = false)
    {
        var text = new StringBuilder();
        using (var writer = XmlWriter.Create(text, new XmlWriterSettings
        {
            Indent = indent, OmitXmlDeclaration = true, NewLineHandling = NewLineHandling.Entitize
        }))
            root.WriteTo(writer);
        return text.ToString();
    }

    internal static string? DecodeCookie(string? annotation)
    {
        if (string.IsNullOrWhiteSpace(annotation)) return null;
        XElement wrapper;
        try { wrapper = XElement.Parse(annotation!); }
        catch (XmlException exception) { throw new FormatException("Dataverse returned an invalid paging cookie.", exception); }
        if (wrapper.Name != "cookie") throw new FormatException("Dataverse returned an invalid paging cookie.");

        var encoded = (string?)wrapper.Attribute("pagingcookie");
        if (encoded is null && wrapper.Attribute("page") is not null) return annotation;
        // A Web API wrapper can be present without a continuation token. Page by number in that case.
        if (string.IsNullOrWhiteSpace(encoded)) return null;
        var decoded = WebUtility.UrlDecode(WebUtility.UrlDecode(encoded));
        return string.IsNullOrWhiteSpace(decoded) ? null : decoded;
    }

    // Include token overhead and allow for formatted strings materialized by the grid.
    private static long EstimateSize(JArray rows)
    {
        long bytes = 0;
        foreach (var token in rows.Descendants())
        {
            bytes += 192;
            if (token is JValue { Value: string text }) bytes += 4L * text.Length;
        }
        return bytes;
    }
}
