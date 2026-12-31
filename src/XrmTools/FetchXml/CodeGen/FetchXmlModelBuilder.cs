#nullable enable
namespace XrmTools.FetchXml.CodeGen;

using Microsoft.Language.Xml;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

internal static class FetchXmlModelBuilder
{
    internal static async Task<Model.FetchQuery> CreateAsync(
        XmlDocumentSyntax document, CancellationToken cancellationToken = default)
    {
        var cleanDocument = CleanupFetchXmlDocument(document);
        var fetchXml = cleanDocument.ToFullString();
        var model = await new FetchXmlParser().ParseAsync(cleanDocument, fetchXml, cancellationToken).ConfigureAwait(false);
        FetchXmlParser.CollectFxSettings(document, model.Settings);
        model.Raw = fetchXml;
        return model;
    }

    private static XmlDocumentSyntax CleanupFetchXmlDocument(XmlDocumentSyntax document)
    {
        var nodeToRemove = new List<SyntaxNode>();
        foreach (var node in document.ChildNodes)
        {
            if (node.Kind is SyntaxKind.XmlComment or SyntaxKind.XmlProcessingInstruction or SyntaxKind.XmlDeclaration)
            {
                nodeToRemove.Add(node);
            }
        }
        foreach (var node in document.Root.AsSyntaxElement.AttributesNode)
        {
            if (node.Name.IndexOf(':') > -1)
            {
                nodeToRemove.Add(node);
            }
        }
        return document.RemoveNodes(nodeToRemove, SyntaxRemoveOptions.KeepNoTrivia);
    }

}
