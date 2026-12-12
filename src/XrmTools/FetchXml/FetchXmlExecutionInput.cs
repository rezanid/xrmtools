#nullable enable
namespace XrmTools.FetchXml;

using Microsoft.Language.Xml;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using XrmTools.FetchXml.Model;

/// <summary>Parses one captured editor snapshot, independent of background completion parsing.</summary>
internal sealed record FetchXmlExecutionInput(string Xml, string EntityName)
{
    internal static async Task<FetchXmlExecutionInput> ParseAsync(
        string text, CancellationToken token,
        Func<IReadOnlyList<FetchParameter>, CancellationToken,
            Task<IReadOnlyDictionary<(string Name, bool IsElementParameter), string>?>>? prompt = null)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(text)) throw new FormatException("Enter a FetchXML query before executing.");
        var source = Parser.ParseText(text);
        if (source.Root?.Name != "fetch") throw new FormatException("Root element must be <fetch>.");
        var (defaultXml, _, parameters) = FetchXmlParameterParser.ParseParameters(source, text);
        var xml = parameters.Count == 0 ? text : defaultXml;
        if (parameters.Count > 0 && prompt is not null)
        {
            var values = await prompt(parameters, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (values is null) throw new OperationCanceledException();
            if (values.Count > 0)
                (xml, _, _) = FetchXmlParameterParser.ParseParameters(source, text, values);
        }

        using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
        var root = XDocument.Load(reader).Root;
        if (root?.Name != "fetch") throw new FormatException("Root element must be <fetch>.");
        var entity = root.Element("entity") ?? throw new FormatException("<entity> element is required under <fetch>.");
        var name = (string?)entity.Attribute("name");
        if (name is null || string.IsNullOrWhiteSpace(name)) throw new FormatException("The query must specify an entity name.");
        return new FetchXmlExecutionInput(xml, name);
    }

    internal static int? FindActionPosition(string text)
    {
        var root = Parser.ParseText(text).Root;
        if (root?.Name != "fetch") return null;
        // Syntax positions include leading whitespace, which may belong to the preceding line.
        int position = root.Start;
        while (position < text.Length && char.IsWhiteSpace(text[position])) position++;
        return position;
    }
}
