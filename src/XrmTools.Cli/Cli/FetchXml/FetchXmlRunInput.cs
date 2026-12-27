using System.Globalization;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Language.Xml;
using XrmTools.Connections;
using XrmTools.FetchXml;

namespace XrmTools.Cli.FetchXml;

internal sealed record FetchXmlRunInput(string Xml, string EntityName)
{
    internal static async Task<FetchXmlRunInput> ReadAsync(string path, string? paramsFile,
        IReadOnlyList<string> overrides, CancellationToken token) =>
        await ParseAsync(await File.ReadAllTextAsync(path, token), paramsFile, overrides, token);

    internal static async Task<FetchXmlRunInput> ParseAsync(string source, string? paramsFile,
        IReadOnlyList<string> overrides, CancellationToken token)
    {
        var sourceRoot = ReadXml(source, "FetchXML");
        var syntax = Parser.ParseText(source);
        var (_, _, declarations) = FetchXmlParameterParser.ParseParameters(syntax, source);
        var types = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var declaration in declarations)
        {
            if (!types.TryAdd(declaration.Name, declaration.IsElementParameter) &&
                types[declaration.Name] != declaration.IsElementParameter)
                throw new ConnectionConfigurationException($"Parameter '{declaration.Name}' is declared as both a scalar and XML.");
        }

        var supplied = new Dictionary<(string Name, bool IsElementParameter), string>();
        if (paramsFile is not null)
            await ReadParameterFileAsync(paramsFile);
        var overridden = new HashSet<string>(StringComparer.Ordinal);
        foreach (var occurrence in overrides)
        {
            var equals = occurrence.IndexOf('=');
            if (equals <= 0)
                throw new ConnectionConfigurationException("Use --param name=value for each scalar parameter.");
            var name = occurrence[..equals];
            if (!overridden.Add(name))
                throw new ConnectionConfigurationException($"Parameter '{name}' was specified more than once with --param.");
            if (GetParameterKind(name))
                throw new ConnectionConfigurationException($"Supply XML parameter '{name}' in --params-file.");
            supplied[(name, false)] = occurrence[(equals + 1)..];
        }
        foreach (var declaration in declarations)
        {
            if (!declaration.IsElementParameter && !declaration.HasExplicitDefault &&
                !supplied.ContainsKey((declaration.Name, false)))
                throw new ConnectionConfigurationException($"Missing required FetchXML parameter '{declaration.Name}'.");
        }

        token.ThrowIfCancellationRequested();
        var xml = declarations.Count == 0 ? source : FetchXmlParameterParser
            .ParseParameters(syntax, source, supplied).defaultDocument;
        var root = declarations.Count == 0 ? sourceRoot : ReadXml(xml, "Resolved FetchXML");
        var entities = root.Elements("entity").Take(2).ToArray();
        if (root.Name != "fetch" || entities is not [{ } entity])
            throw new CliFailure(6, "query.invalid_fetchxml", "FetchXML must contain a <fetch> root and exactly one <entity>.");
        var nameValue = (string?)entity.Attribute("name");
        if (nameValue is not { Length: > 0 } || !nameValue.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            throw new CliFailure(6, "query.invalid_fetchxml", "The FetchXML entity must have a valid table logical name.");
        foreach (var attribute in new[] { "top", "page", "count" })
        {
            if (root.Attribute(attribute) is { } value &&
                (!int.TryParse(value.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) || number <= 0))
                throw new CliFailure(6, "query.invalid_fetchxml", $"The FetchXML '{attribute}' attribute must be a positive integer.");
        }
        return new(xml, nameValue);

        bool GetParameterKind(string name) => types.TryGetValue(name, out var isXml)
            ? isXml : throw new ConnectionConfigurationException($"Unknown FetchXML parameter '{name}'.");

        async Task ReadParameterFileAsync(string file)
        {
            await using var stream = File.OpenRead(file);
            try
            {
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    throw new ConnectionConfigurationException("The parameters file must contain one flat JSON object.");
                foreach (var entry in document.RootElement.EnumerateObject())
                {
                    var isXml = GetParameterKind(entry.Name);
                    var text = entry.Value.ValueKind switch
                    {
                        JsonValueKind.String => entry.Value.GetString()!,
                        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False when !isXml => entry.Value.GetRawText(),
                        _ => throw new ConnectionConfigurationException($"Invalid value for FetchXML parameter '{entry.Name}'.")
                    };
                    if (!supplied.TryAdd((entry.Name, isXml), text))
                        throw new ConnectionConfigurationException($"The parameters file repeats '{entry.Name}'.");
                    if (isXml)
                        _ = ReadXml("<fragment>" + text + "</fragment>", $"XML fragment for '{entry.Name}'");
                }
            }
            catch (JsonException)
            {
                throw new ConnectionConfigurationException("The parameters file is not valid JSON.");
            }
        }
    }

    private static XElement ReadXml(string source, string description)
    {
        try
        {
            using var text = new StringReader(source);
            using var reader = XmlReader.Create(text, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            return XDocument.Load(reader).Root!;
        }
        catch (XmlException exception)
        {
            throw new ConnectionConfigurationException($"{description} is invalid XML at line {exception.LineNumber}, column {exception.LinePosition}.");
        }
    }
}
