#nullable enable
namespace XrmTools.FetchXml;

using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

internal sealed record FetchXmlQueryPage(JArray Rows, bool More, string? Cookie);

internal sealed class FetchXmlRun
{
    internal const int DefaultPageSize = 500;
    internal const int SimplePagingLimit = 50_000;
    private const int CachePageLimit = 5;
    private const long CacheSizeLimit = 32 * 1024 * 1024;
    private readonly XElement query;
    private readonly Func<string, CancellationToken, Task<FetchXmlQueryPage>> fetch;
    private readonly Dictionary<int, string?> bookmarks = [];
    private readonly List<(int Number, FetchXmlResultSet Rows, long Size)> cache = [];
    private readonly bool hasTop;

    internal FetchXmlRun(string xml, int pageSize, Func<string, CancellationToken, Task<FetchXmlQueryPage>> fetch,
        bool exportFromQueryPage = false)
    {
        this.fetch = fetch;
        query = XElement.Parse(xml, LoadOptions.PreserveWhitespace);
        hasTop = query.Attribute("top") is not null;
        if (!hasTop && query.Attribute("count") is null)
            query.SetAttributeValue("count", pageSize > 0 ? pageSize : DefaultPageSize);
        FirstPage = hasTop ? 1 : (int?)query.Attribute("page") ?? 1;
        var initialCookie = (string?)query.Attribute("paging-cookie");
        bookmarks.Add(FirstPage, initialCookie);
        ExportStart = exportFromQueryPage ? (FirstPage, initialCookie) : (1, null);
    }

    internal int FirstPage { get; }
    internal (int Page, string? Cookie) ExportStart { get; }
    internal int CurrentPage { get; private set; }
    internal bool HasNext => !hasTop && CurrentPage < int.MaxValue && bookmarks.ContainsKey(CurrentPage + 1);
    internal bool HasPrevious => CurrentPage > FirstPage;
    internal bool IsLimitedByTop => hasTop;

    internal async Task<(FetchXmlResultSet Rows, FetchXmlQueryPage? Response, long Size)> ReadAsync(int page, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int cached = cache.FindIndex(entry => entry.Number == page);
        if (cached >= 0)
        {
            var entry = cache[cached];
            return (entry.Rows, null, entry.Size);
        }

        var response = await FetchAsync(page, bookmarks[page], token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var rows = FetchXmlResultSet.Create(response.Rows);
        return (rows, response, EstimateSize(response.Rows) + 16L * rows.Rows.Count * rows.Columns.Count);
    }

    internal void Show(int page, (FetchXmlResultSet Rows, FetchXmlQueryPage? Response, long Size) result)
    {
        var response = result.Response;
        if (!hasTop && response is { More: true } && page < int.MaxValue)
        {
            if (response.Rows.Count == 0) throw new InvalidOperationException("Dataverse reported more rows after returning an empty page.");
            var cookie = DecodeCookie(response.Cookie);
            if (cookie is not null && string.Equals(cookie, bookmarks[page], StringComparison.Ordinal))
                throw new InvalidOperationException("Dataverse returned the same paging cookie twice.");
            if (!bookmarks.ContainsKey(page + 1)) bookmarks.Add(page + 1, cookie);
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
        return fetch(request.ToString(SaveOptions.DisableFormatting), token);
    }

    internal static string? DecodeCookie(string? annotation)
    {
        if (string.IsNullOrWhiteSpace(annotation)) return null;
        var wrapper = XElement.Parse(annotation!);
        var encoded = (string?)wrapper.Attribute("pagingcookie");
        if (wrapper.Name == "cookie" && encoded is null) return annotation;
        if (string.IsNullOrWhiteSpace(encoded)) throw new FormatException("Dataverse returned an invalid paging cookie.");
        return WebUtility.UrlDecode(WebUtility.UrlDecode(encoded));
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
