namespace XrmTools.Connections;

internal static class BrowserSignInPage
{
    internal static string Html { get; } = LoadHtml();

    private static string LoadHtml()
    {
        var assembly = typeof(BrowserSignInPage).Assembly;
        using var page = new StreamReader(assembly.GetManifestResourceStream("XrmTools.SignInComplete.html")!);
        using var icon = assembly.GetManifestResourceStream("XrmTools.SignInIcon.png")!;
        using var buffer = new MemoryStream();
        icon.CopyTo(buffer);
        var iconUri = "data:image/png;base64," + Convert.ToBase64String(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        return page.ReadToEnd().Replace("__ICON__", iconUri, StringComparison.Ordinal);
    }
}
