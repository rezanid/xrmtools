#nullable enable
namespace XrmTools.OData;

using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;

internal static class ODataRequestBuilder
{
    public static HttpRequestMessage Build(ODataRequest request, Uri serviceRoot, string? token = null)
    {
        ValidateTarget(request.Target);
        Uri target = ResolveUri(EncodeQuery(request.Target), serviceRoot);
        var message = new HttpRequestMessage(new HttpMethod(request.Method), target);
        try
        {
            if (request.Body.Length > 0) message.Content = new StringContent(request.Body, Encoding.UTF8, "application/json");
            foreach (var header in request.Headers)
            {
                if (header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase) || header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                    header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) || header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) ||
                    header.Key.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase))
                    throw new FormatException($"Header '{header.Key}' is managed by Xrm Tools and cannot be overridden.");
                if (header.Value.Contains("\r") || header.Value.Contains("\n")) throw new FormatException("Header values cannot contain newlines.");
                if (header.Key.StartsWith("Content-", StringComparison.OrdinalIgnoreCase))
                {
                    message.Content ??= new ByteArrayContent([]);
                    message.Content.Headers.Remove(header.Key);
                    message.Content.Headers.Add(header.Key, header.Value);
                }
                else message.Headers.Add(header.Key, header.Value);
            }
            if (token is not null)
                message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (message.Headers.Accept.Count == 0) message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (!message.Headers.Contains("OData-Version")) message.Headers.Add("OData-Version", "4.0");
            if (!message.Headers.Contains("OData-MaxVersion")) message.Headers.Add("OData-MaxVersion", "4.0");
            return message;
        }
        catch { message.Dispose(); throw; }
    }

    internal static string FormatUrlForCopy(string target, bool absolute, Uri? serviceRoot)
    {
        target = target.Trim();
        if (target.Length == 0) throw new FormatException("The request URL is empty.");
        ValidateTarget(target);
        string encoded = EncodeQuery(Regex.Replace(target, @"\s", match => Uri.EscapeDataString(match.Value)));

        if (!encoded.StartsWith("/", StringComparison.Ordinal) && Uri.TryCreate(encoded, UriKind.Absolute, out var url))
        {
            if (url.Scheme != Uri.UriSchemeHttps || url.UserInfo.Length != 0 || url.Fragment.Length != 0)
                throw new FormatException("Use an HTTPS request URL without credentials or a fragment.");
            return absolute ? url.AbsoluteUri : url.PathAndQuery;
        }

        if (!absolute) return encoded;
        if (serviceRoot == null)
            throw new InvalidOperationException("Select an Xrm Tools environment to copy the absolute URL.");
        return ResolveUri(encoded, serviceRoot).AbsoluteUri;
    }

    private static void ValidateTarget(string target)
    {
        if (target.StartsWith("//", StringComparison.Ordinal) || target.Contains("\\"))
            throw new FormatException("Network-path URLs and backslashes are not supported.");
    }

    private static Uri ResolveUri(string encodedTarget, Uri serviceRoot)
    {
        if (serviceRoot.Scheme != Uri.UriSchemeHttps) throw new InvalidOperationException("The environment must use HTTPS.");
        // A leading slash is relative to the Dataverse Web API root, except for explicit /api/ paths.
        Uri target;
        if (encodedTarget.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
            target = new Uri(new Uri(serviceRoot.GetLeftPart(UriPartial.Authority)), encodedTarget);
        else if (encodedTarget.StartsWith("/", StringComparison.Ordinal))
            target = new Uri(serviceRoot, encodedTarget.TrimStart('/'));
        else if (!Uri.TryCreate(encodedTarget, UriKind.Absolute, out target!))
            target = new Uri(serviceRoot, encodedTarget);

        if (!string.Equals(target.Scheme, serviceRoot.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(target.Host, serviceRoot.Host, StringComparison.OrdinalIgnoreCase) || target.Port != serviceRoot.Port ||
            target.UserInfo.Length != 0 || target.Fragment.Length != 0 ||
            !target.AbsolutePath.StartsWith(serviceRoot.AbsolutePath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Requests must target the selected environment's Web API root.");
        return target;
    }

    // Uri escapes spaces and Unicode in paths, but leaves query characters such as +
    // untouched and interprets # as a fragment. Encode query data before constructing it.
    private static string EncodeQuery(string target)
    {
        if (target.IndexOfAny(['\r', '\n', '\t']) >= 0)
            throw new FormatException("Request URLs cannot contain tabs or newlines.");
        int query = target.IndexOf('?');
        if (query < 0) return target;
        var result = new StringBuilder(target.Substring(0, query + 1));
        char quote = '\0';
        for (int i = query + 1; i < target.Length; i++)
        {
            char c = target[i];
            // Already encoded input must retain its meaning, including encoded delimiters.
            if (c == '%' && i + 2 < target.Length && Uri.IsHexDigit(target[i + 1]) && Uri.IsHexDigit(target[i + 2]))
            {
                result.Append(target, i, 3);
                i += 2;
                continue;
            }
            bool quoted = quote != '\0';
            if (c == quote) quote = '\0';
            else if (!quoted && (c == '\'' || c == '"')) quote = c;
            // Keep OData syntax readable. Ampersands inside string literals are data;
            // outside literals they separate query options. Doubled OData quotes work
            // naturally because closing and reopening leaves the same quoting state.
            if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') ||
                "-._~$=(),;/:?@'!".IndexOf(c) >= 0 || (c == '&' && !quoted))
                result.Append(c);
            else
            {
                int length = char.IsHighSurrogate(c) && i + 1 < target.Length && char.IsLowSurrogate(target[i + 1]) ? 2 : 1;
                result.Append(Uri.EscapeDataString(target.Substring(i, length)));
                i += length - 1;
            }
        }
        return result.ToString();
    }
}
