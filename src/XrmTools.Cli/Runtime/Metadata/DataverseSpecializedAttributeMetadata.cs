namespace XrmTools.Runtime.Metadata;

using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using XrmTools.Connections;
using XrmTools.Environments;

internal sealed partial class DataverseMetadataSession
{
    private static readonly HashSet<string> KnownAttributeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "BigIntType", "BooleanType", "CalendarRulesType", "CustomerType", "DateTimeType", "DecimalType",
        "DoubleType", "EntityNameType", "FileType", "ImageType", "IntegerType", "LookupType", "MemoType",
        "MoneyType", "MultiSelectPicklistType", "OwnerType", "PicklistType", "StateType", "StatusType",
        "StringType", "UniqueidentifierType", "VirtualType"
    };

    private const DataverseAttributeFields SpecializedAttributeFields =
        DataverseAttributeFields.MaxLength | DataverseAttributeFields.Targets |
        DataverseAttributeFields.AutoNumberFormat | DataverseAttributeFields.OptionSet;

    private ConcurrentDictionary<MetadataKey, Lazy<Task<IReadOnlyDictionary<string, JsonElement>>>>? specializedAttributes;

    private async Task<IReadOnlyDictionary<string, SpecializedAttributeMetadata>> GetSpecializedAttributeMetadataAsync(
        string table, Column[] columns, DataverseTableProjection projection)
    {
        var fields = projection.AttributeFields & SpecializedAttributeFields;
        if (fields == DataverseAttributeFields.None || columns.Length == 0)
            return EmptySpecializedAttributes;

        var grouped = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var column in columns)
        {
            if (string.IsNullOrWhiteSpace(column.LogicalName)) continue;
            string? type = SpecializedMetadataType(column.AttributeType, column.AttributeTypeName?.Value, fields);
            if (type is null) continue;
            if (!grouped.TryGetValue(type, out var names)) grouped[type] = names = [];
            names.Add(column.LogicalName);
        }

        var metadataReads = grouped.OrderBy(item => item.Key, StringComparer.Ordinal).Select(async group =>
        {
            string metadataType = group.Key;
            var attributeNames = group.Value;
            attributeNames.Sort(StringComparer.OrdinalIgnoreCase);
            var selection = SpecializedSelection(metadataType, fields);
            IReadOnlyList<string> filterNames = projection.AttributeNames is null ? [] : attributeNames;
            string selectionKey = projection.AttributeNames is null ? "*" : string.Join("\0", attributeNames);
            string cacheSelection = $"special:{metadataType}:{selection}:{selectionKey}";
            return await GetOrLoadAsync(GetCache(ref specializedAttributes),
                new(table, cacheSelection), () => ReadSpecializedAttributesAsync(table, metadataType, selection, filterNames))
                .ConfigureAwait(false);
        });
        var metadata = await Task.WhenAll(metadataReads).ConfigureAwait(false);
        var result = new Dictionary<string, SpecializedAttributeMetadata>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in metadata)
            foreach (var (name, value) in raw)
                result[name] = ParseSpecializedAttribute(value);
        return result;
    }

    private static string? SpecializedMetadataType(string? attributeType, string? typeName, DataverseAttributeFields fields)
    {
        string type = string.IsNullOrWhiteSpace(typeName) ? attributeType ?? "" : typeName;
        bool Is(string candidate) => type.Equals(candidate, StringComparison.OrdinalIgnoreCase) ||
            type.Equals(candidate + "Type", StringComparison.OrdinalIgnoreCase);
        if ((fields & (DataverseAttributeFields.MaxLength | DataverseAttributeFields.AutoNumberFormat)) != 0 &&
            (Is("String") || Is("Memo")))
            return Is("String") ? "StringAttributeMetadata" : "MemoAttributeMetadata";
        if ((fields & DataverseAttributeFields.Targets) != 0)
        {
            if (Is("Lookup") || Is("Customer") || Is("Owner"))
                return "LookupAttributeMetadata";
        }
        if ((fields & DataverseAttributeFields.OptionSet) != 0)
        {
            if (Is("Picklist")) return "PicklistAttributeMetadata";
            if (Is("State")) return "StateAttributeMetadata";
            if (Is("Status")) return "StatusAttributeMetadata";
            if (Is("MultiSelectPicklist")) return "MultiSelectPicklistAttributeMetadata";
        }
        return null;
    }

    private static bool SupportsSpecializedField(Column column, DataverseAttributeFields field)
    {
        string type = string.IsNullOrWhiteSpace(column.AttributeTypeName?.Value)
            ? column.AttributeType ?? "" : column.AttributeTypeName.Value;
        bool Is(string candidate) => type.Equals(candidate, StringComparison.OrdinalIgnoreCase) ||
            type.Equals(candidate + "Type", StringComparison.OrdinalIgnoreCase);
        return field switch
        {
            DataverseAttributeFields.MaxLength => Is("String") || Is("Memo"),
            DataverseAttributeFields.AutoNumberFormat => Is("String"),
            DataverseAttributeFields.Targets =>
                Is("Lookup") || Is("Customer") || Is("Owner"),
            DataverseAttributeFields.OptionSet =>
                Is("Picklist") || Is("State") || Is("Status") || Is("MultiSelectPicklist"),
            _ => false
        };
    }

    private static DataverseMetadataCollectionState UnavailableSpecializedFieldState(
        Column column, DataverseAttributeFields field) =>
        SupportsSpecializedField(column, field) || !KnownAttributeTypes.Contains(
            string.IsNullOrWhiteSpace(column.AttributeTypeName?.Value)
                ? column.AttributeType ?? "" : column.AttributeTypeName.Value)
            ? DataverseMetadataCollectionState.Missing : DataverseMetadataCollectionState.NotApplicable;

    private static string SpecializedSelection(string metadataType, DataverseAttributeFields fields)
    {
        var select = new StringBuilder("LogicalName");
        if ((fields & DataverseAttributeFields.MaxLength) != 0 &&
            metadataType is "StringAttributeMetadata" or "MemoAttributeMetadata")
            select.Append(",MaxLength");
        if ((fields & DataverseAttributeFields.AutoNumberFormat) != 0 &&
            metadataType == "StringAttributeMetadata")
            select.Append(",AutoNumberFormat");
        if ((fields & DataverseAttributeFields.Targets) != 0 && metadataType == "LookupAttributeMetadata")
            select.Append(",Targets");
        if ((fields & DataverseAttributeFields.OptionSet) != 0 &&
            metadataType is "PicklistAttributeMetadata" or "StateAttributeMetadata" or "StatusAttributeMetadata" or
                "MultiSelectPicklistAttributeMetadata")
            select.Append("&$expand=OptionSet($select=Name,IsGlobal,OptionSetType,DisplayName,Description,Options)," +
                "GlobalOptionSet($select=Name,IsGlobal,OptionSetType,DisplayName,Description,Options)");
        return select.ToString();
    }

    private async Task<IReadOnlyDictionary<string, JsonElement>> ReadSpecializedAttributesAsync(
        string table, string metadataType, string selection, IReadOnlyList<string> attributeNames)
    {
        string query = $"EntityDefinitions(LogicalName='{Escape(table)}')/Attributes/Microsoft.Dynamics.CRM.{metadataType}" +
            "?$select=" + selection;
        if (attributeNames.Count > 0)
            query += "&$filter=" + BuildAttributeFilter(attributeNames);

        var results = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        string? path = DataverseWebApi.ApiRoot + query;
        while (path is not null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
            using var response = await SendAsync(request).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw await DataverseResponseException.CreateAsync(response,
                    $"Dataverse could not load {metadataType} for table '{table}' (HTTP {(int)response.StatusCode}).",
                    lifetime).ConfigureAwait(false);
            await using var body = await response.Content.ReadAsStreamAsync(lifetime).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(body, cancellationToken: lifetime).ConfigureAwait(false);
            var root = document.RootElement;
            var value = Property(root, "value");
            if (value.ValueKind != JsonValueKind.Array)
                throw new ConnectionException($"Dataverse returned invalid {metadataType} for table '{table}'.");
            foreach (var item in value.EnumerateArray())
            {
                lifetime.ThrowIfCancellationRequested();
                if (StringProperty(item, "LogicalName") is { } name)
                    results[name] = item.Clone();
            }
            string? nextLink = StringProperty(root, "@odata.nextLink");
            path = null;
            if (!string.IsNullOrEmpty(nextLink))
            {
                if (!Uri.TryCreate(profile.OrganizationUrl, nextLink, out var next) ||
                    next.GetLeftPart(UriPartial.Authority) != profile.OrganizationUrl.GetLeftPart(UriPartial.Authority) ||
                    next.Fragment.Length != 0)
                    throw new ConnectionException($"Dataverse returned invalid {metadataType} paging metadata for table '{table}'.");
                path = next.PathAndQuery;
            }
        }
        CheckRevision();
        return results;
    }

    private static SpecializedAttributeMetadata ParseSpecializedAttribute(JsonElement item)
    {
        var targets = Property(item, "Targets");
        string[]? targetNames = targets.ValueKind == JsonValueKind.Array
            ? targets.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String)
                .Select(value => value.GetString()!).ToArray()
            : null;
        var set = Property(item, "OptionSet");
        bool globalOptionSet = false;
        if (set.ValueKind != JsonValueKind.Object)
        {
            set = Property(item, "GlobalOptionSet");
            globalOptionSet = set.ValueKind == JsonValueKind.Object;
        }
        DataverseOptionSetMetadata? optionSet = set.ValueKind == JsonValueKind.Object
            ? new(StringProperty(set, "Name"), BooleanProperty(set, "IsGlobal") ?? (globalOptionSet ? (bool?)true : null),
                StringProperty(set, "OptionSetType"),
                ReadLabel(set, "DisplayName"), ReadLabel(set, "Description"),
                ReadOptions(Property(set, "Options")),
                Property(set, "Options").ValueKind == JsonValueKind.Array
                    ? DataverseMetadataCollectionState.Present : DataverseMetadataCollectionState.Missing)
            : null;
        return new(IntegerProperty(item, "MaxLength"), targetNames, StringProperty(item, "AutoNumberFormat"),
            BooleanProperty(item, "IsEntityReferenceStored"), optionSet,
            targets.ValueKind == JsonValueKind.Array ? DataverseMetadataCollectionState.Present : DataverseMetadataCollectionState.Missing,
            set.ValueKind == JsonValueKind.Object ? DataverseMetadataCollectionState.Present : DataverseMetadataCollectionState.Missing);
    }

    private static DataverseOptionMetadata[]? ReadOptions(JsonElement options)
    {
        if (options.ValueKind != JsonValueKind.Array) return null;
        return options.EnumerateArray().Select(option => new DataverseOptionMetadata(
            IntegerProperty(option, "Value"), ReadLabel(option, "Label"), ReadLabel(option, "Description"))).ToArray();
    }

    private static DataverseLabelMetadata? ReadLabel(JsonElement parent, string name)
    {
        var value = Property(parent, name);
        if (value.ValueKind != JsonValueKind.Object) return null;
        var user = Property(value, "UserLocalizedLabel");
        var localized = Property(value, "LocalizedLabels");
        return new(StringProperty(user, "Label"),
            localized.ValueKind == JsonValueKind.Array
                ? localized.EnumerateArray().Select(item => new DataverseLocalizedLabel(
                    IntegerProperty(item, "LanguageCode"), StringProperty(item, "Label"))).ToArray()
                : null);
    }

    private static int? IntegerProperty(JsonElement element, string name) =>
        Property(element, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out int number)
            ? number : null;

    private static bool? BooleanProperty(JsonElement element, string name) =>
        Property(element, name) is { ValueKind: JsonValueKind.True or JsonValueKind.False } value
            ? value.GetBoolean() : null;

    private static readonly IReadOnlyDictionary<string, SpecializedAttributeMetadata> EmptySpecializedAttributes =
        new Dictionary<string, SpecializedAttributeMetadata>(StringComparer.OrdinalIgnoreCase);

    private sealed record SpecializedAttributeMetadata(int? MaxLength, string[]? Targets, string? AutoNumberFormat,
        bool? IsEntityReferenceStored, DataverseOptionSetMetadata? OptionSet,
        DataverseMetadataCollectionState TargetsState, DataverseMetadataCollectionState OptionSetState);
}
