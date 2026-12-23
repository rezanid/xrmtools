using System.Text.Json;

namespace XrmTools.Runtime.Metadata;

internal sealed class DataverseAlternateKeys(Dictionary<string, string[][]> byEntitySet, HashSet<string>? incomplete = null)
{
    public const string MetadataQuery = "EntityDefinitions?$select=EntitySetName&$expand=Keys($select=KeyAttributes,EntityKeyIndexStatus)";

    public string[][] GetGroups(string entitySet) => byEntitySet.GetValueOrDefault(entitySet) ?? [];

    public bool TryGetCompleteGroups(string entitySet, out string[][] groups) =>
        byEntitySet.TryGetValue(entitySet, out groups!) && incomplete?.Contains(entitySet) != true;

    public static string WireName(DataverseODataSchema.EntityShape shape, string logicalName)
    {
        foreach (var column in shape.Columns)
        {
            var name = column.Name.AsSpan();
            if (column.Type == "Edm.Guid" && name.Length == logicalName.Length + 7 &&
                name[0] == '_' && name.EndsWith("_value", StringComparison.Ordinal) && name[1..^6].SequenceEqual(logicalName))
                return column.Name;
        }
        return logicalName;
    }

    public static async Task<DataverseAlternateKeys> ReadAsync(Stream stream, CancellationToken token)
    {
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("value", out var rows) || rows.ValueKind != JsonValueKind.Array)
            throw new JsonException("Dataverse alternate key metadata must contain a table list.");

        var result = new Dictionary<string, string[][]>(StringComparer.Ordinal);
        var incomplete = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (row.ValueKind != JsonValueKind.Object ||
                !row.TryGetProperty("EntitySetName", out var set) || set.ValueKind != JsonValueKind.String ||
                !row.TryGetProperty("Keys", out var keys) || keys.ValueKind != JsonValueKind.Array)
                continue;

            var groups = new List<string[]>();
            bool complete = true;
            foreach (var key in keys.EnumerateArray())
            {
                if (key.ValueKind == JsonValueKind.Object &&
                    key.TryGetProperty("EntityKeyIndexStatus", out var status) && !IsActive(status))
                    continue;
                if (key.ValueKind != JsonValueKind.Object ||
                    !key.TryGetProperty("KeyAttributes", out var attributes) || attributes.ValueKind != JsonValueKind.Array ||
                    attributes.GetArrayLength() == 0)
                {
                    complete = false;
                    continue;
                }

                var names = new List<string>(attributes.GetArrayLength());
                foreach (var attribute in attributes.EnumerateArray())
                    if (attribute.ValueKind == JsonValueKind.String && attribute.GetString() is { Length: > 0 } name)
                        names.Add(name);
                if (names.Count == attributes.GetArrayLength()) groups.Add(names.ToArray());
                else complete = false;
            }
            string setName = set.GetString()!;
            result[setName] = groups.ToArray();
            if (!complete) incomplete.Add(setName);
        }
        return new(result, incomplete);
    }

    private static bool IsActive(JsonElement status) => status.ValueKind == JsonValueKind.String && status.ValueEquals("Active");
}
