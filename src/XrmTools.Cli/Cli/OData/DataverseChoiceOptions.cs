using System.Globalization;
using System.Text.Json;
using XrmTools.Connections;
using XrmTools.Environments;
using XrmTools.Runtime.Metadata;

namespace XrmTools.Cli;

internal readonly record struct DataverseChoiceColumn(string Table, string Column)
{
    public static DataverseChoiceColumn? FromWireName(string type, string name)
    {
        const string prefix = "Microsoft.Dynamics.CRM.";
        if (!type.StartsWith(prefix, StringComparison.Ordinal)) return null;
        if (name.StartsWith('_') && name.EndsWith("_value", StringComparison.Ordinal) && name.Length > 7)
            name = name[1..^6];
        return new(type[prefix.Length..], name);
    }

    public string MetadataPath =>
        $"EntityDefinitions(LogicalName='{Escape(Table)}')/Attributes(LogicalName='{Escape(Column)}')";

    private static string Escape(string identifier) =>
        Uri.EscapeDataString(identifier.Replace("'", "''", StringComparison.Ordinal));
}

internal sealed class DataverseChoiceOptions
{
    private readonly Option[] options;
    private DataverseChoiceOptions(Option[] options) => this.options = options;

    public static DataverseChoiceOptions Empty { get; } = new([]);

    internal Dictionary<string, string> Labels() =>
        options.ToDictionary(option => option.Number, option => option.Label, StringComparer.Ordinal);

    public QueryCompletion[] Complete(ReadOnlySpan<char> prefix, UrlSpan replacement)
    {
        var items = new List<QueryCompletion>();
        foreach (var option in options)
        {
            bool matchesNumber = option.Number.AsSpan().StartsWith(prefix, StringComparison.Ordinal);
            if (!matchesNumber && !option.Label.AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            items.Add(new(option.Label, option.Number, replacement, option.Number, "number", Kind: 12,
                FilterText: matchesNumber && !prefix.IsEmpty ? option.Number : option.Label));
        }
        return items.ToArray();
    }

    public static async Task<string?> ReadMetadataTypeAsync(Stream stream, CancellationToken token)
    {
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);
        return MetadataTypeForColumn(StringProperty(document.RootElement, "AttributeType"));
    }

    internal static string? MetadataTypeForColumn(string? type) => type switch
    {
        "Picklist" or "PicklistType" => "PicklistAttributeMetadata",
        "State" or "StateType" => "StateAttributeMetadata",
        "Status" or "StatusType" => "StatusAttributeMetadata",
        "MultiSelectPicklist" or "MultiSelectPicklistType" => "MultiSelectPicklistAttributeMetadata",
        _ => null
    };

    internal static async Task<DataverseChoiceOptions> LoadAsync(BackendConnections connections, EnvironmentProfile profile,
        DataverseChoiceColumn column, string metadataType, CancellationToken token)
    {
        var session = new DataverseMetadataSession(profile, connections, token);
        return From(await session.GetChoiceOptionsAsync(column.Table, column.Column, metadataType));
    }

    public static async Task<DataverseChoiceOptions> ReadAsync(Stream stream, CancellationToken token)
    {
        var options = await DataverseMetadataSession.ReadChoiceOptionsAsync(stream, token);
        return From(options);
    }

    private static DataverseChoiceOptions From(IReadOnlyList<DataverseChoiceOption> options)
    {
        if (options.Count == 0) return Empty;
        var result = new Option[options.Count];
        for (int i = 0; i < options.Count; i++)
            result[i] = new(options[i].Label, options[i].Value.ToString(CultureInfo.InvariantCulture));
        return new(result);
    }

    internal static string? ReadLabel(JsonElement labels)
    {
        string? label = StringProperty(Property(labels, "UserLocalizedLabel"), "Label");
        if (string.IsNullOrEmpty(label) && Property(labels, "LocalizedLabels") is { ValueKind: JsonValueKind.Array } localized &&
            localized.GetArrayLength() > 0)
            return StringProperty(localized[0], "Label");
        return label;
    }

    private static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    private static string? StringProperty(JsonElement element, string name) =>
        Property(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private sealed record Option(string Label, string Number);
}

internal sealed record DataverseColumnDetails(string? DisplayName, string? Description, string? SchemaName = null,
    string? AttributeType = null, string? RequiredLevel = null, bool? ValidForCreate = null, bool? ValidForUpdate = null)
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
            ? DataverseChoiceOptions.ReadLabel(value) : null;
        bool? ReadBoolean(string property) =>
            root.TryGetProperty(property, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? value.GetBoolean() : null;
        static string? ReadString(JsonElement element, string property) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }
}
