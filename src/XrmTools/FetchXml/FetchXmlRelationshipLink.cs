#nullable enable
namespace XrmTools.FetchXml;

using System.Text.Json.Serialization;

internal sealed record FetchXmlRelationshipLink(
    [property: JsonPropertyName("table")] string Table,
    [property: JsonPropertyName("from")] string From,
    [property: JsonPropertyName("to")] string To,
    [property: JsonPropertyName("child")] FetchXmlRelationshipLink? Child = null);

internal sealed record FetchXmlRelationshipChoice(
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("link")] FetchXmlRelationshipLink Link);
