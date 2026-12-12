using Microsoft.Language.Xml;

namespace XrmTools.Cli.FetchXml;

internal sealed record FetchXmlDiagnostic(string Code, int Start, int Length, string Message);

internal sealed record FetchXmlDocument(XmlDocumentSyntax Root, IReadOnlyList<FetchXmlDiagnostic> Diagnostics)
{
    internal static FetchXmlDocument Parse(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var root = Parser.ParseText(source);
        var diagnostics = new List<FetchXmlDiagnostic>();
        // GuiLabs stores diagnostics on individual nodes, tokens, and trivia.
        foreach (var node in root.DescendantNodesAndTokensAndSelf(descendIntoTrivia: true))
        {
            foreach (var diagnostic in node.GetDiagnostics())
            {
                AddDiagnostic(diagnostics, node, "XML:" + diagnostic.ErrorID, diagnostic.GetDescription());
            }
        }

        if (diagnostics.Count == 0 && root.SkippedTokens is { FullWidth: > 0 } trailing)
            AddDiagnostic(diagnostics, trailing, "XML:UnexpectedContent", "Unexpected content after the root element.");

        // Keep the recovered tree available to editor features and avoid cascading grammar errors.
        if (diagnostics.Count == 0)
            FetchXmlGrammar.Validate(root, diagnostics);

        return new(root, diagnostics.ToArray());
    }

    internal static void AddDiagnostic(List<FetchXmlDiagnostic> diagnostics, SyntaxNode node, string code, string message)
    {
        var span = node.Span;
        diagnostics.Add(new(code, span.Start, span.Length, message));
    }
}
