namespace XrmTools.Runtime.Metadata;

using System.Text.Json;

public sealed record DataverseColumnDetails(string? DisplayName, string? Description, string? SchemaName = null,
    string? AttributeType = null, string? RequiredLevel = null, bool? ValidForCreate = null, bool? ValidForUpdate = null);

internal static class DataverseColumnDetailsReader
{
    public const string Select = "?$select=DisplayName,Description,SchemaName,AttributeType,RequiredLevel,IsValidForCreate,IsValidForUpdate";

    public static async Task<DataverseColumnDetails> ReadAsync(Stream stream, CancellationToken token)
    {
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new JsonException("Dataverse column metadata must be an object.");
        var root = document.RootElement;
        var requiredLevel = root.TryGetProperty("RequiredLevel", out var required) ? ReadString(required, "Value") : null;
        return new(ReadLabel("DisplayName"), ReadLabel("Description"), ReadString(root, "SchemaName"),
            ReadString(root, "AttributeType"), requiredLevel, ReadBoolean("IsValidForCreate"), ReadBoolean("IsValidForUpdate"));

        string? ReadLabel(string property) => root.TryGetProperty(property, out var value)
            ? ReadLabelValue(value) : null;
        bool? ReadBoolean(string property) =>
            root.TryGetProperty(property, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? value.GetBoolean() : null;
        static string? ReadString(JsonElement element, string property) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static JsonElement Property(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) ? value : default;

    private static string? StringProperty(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? ReadLabelValue(JsonElement labels)
    {
        string? label = StringProperty(Property(labels, "UserLocalizedLabel"), "Label");
        if (string.IsNullOrEmpty(label) && Property(labels, "LocalizedLabels") is { ValueKind: JsonValueKind.Array } localized &&
            localized.GetArrayLength() > 0)
            label = StringProperty(localized[0], "Label");
        return label;
    }
}
