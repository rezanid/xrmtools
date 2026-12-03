namespace XrmTools.Cli;

internal static class ODataServiceRoot
{
    public static bool TryLocate(ODataUrlSyntax syntax, string target, Uri organizationUrl, out int index, out int start)
    {
        start = syntax.PathStart;
        index = 0;
        var root = target.AsSpan(start);
        const string apiRoot = Connections.DataverseWebApi.ApiRoot;
        if (start > 0 && !target.AsSpan(0, start).Equals(organizationUrl.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
            return false;
        if (root.StartsWith("/api/data/", StringComparison.Ordinal))
        {
            if (!root.StartsWith(apiRoot, StringComparison.Ordinal)) return false;
            start += apiRoot.Length;
            index = 3;
        }
        else if (root.StartsWith("/"))
        {
            start++;
        }
        else if (start > 0) return false;
        return true;
    }
}
