using System.Globalization;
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

    internal static string? MetadataTypeForColumn(string? type) => DataverseChoiceMetadata.MetadataTypeForColumn(type);

    internal static async Task<DataverseChoiceOptions> LoadAsync(BackendConnections connections, EnvironmentProfile profile,
        DataverseChoiceColumn column, string metadataType, CancellationToken token)
    {
        var kind = metadataType switch
        {
            "PicklistAttributeMetadata" => DataverseChoiceKind.Picklist,
            "StateAttributeMetadata" => DataverseChoiceKind.State,
            "StatusAttributeMetadata" => DataverseChoiceKind.Status,
            "MultiSelectPicklistAttributeMetadata" => DataverseChoiceKind.MultiSelectPicklist,
            _ => throw new ConnectionConfigurationException("Expected a Dataverse choice metadata type.")
        };
        var session = connections.OpenMetadataSession(profile, token);
        return From(await session.GetChoiceOptionsAsync(column.Table, column.Column, kind));
    }

    public static async Task<DataverseChoiceOptions> ReadAsync(Stream stream, CancellationToken token)
    {
        var options = await DataverseMetadataSession.ReadChoiceOptionsAsync(stream, token);
        return From(options);
    }

    internal static DataverseChoiceOptions From(IReadOnlyList<DataverseChoiceOption> options)
    {
        if (options.Count == 0) return Empty;
        var result = new Option[options.Count];
        for (int i = 0; i < options.Count; i++)
            result[i] = new(options[i].Label, options[i].Value.ToString(CultureInfo.InvariantCulture));
        return new(result);
    }

    private sealed record Option(string Label, string Number);
}
