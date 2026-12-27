namespace XrmTools.Cli;

using XrmTools.Environments;
using XrmTools.Runtime;

internal sealed record DataverseTableSuggestion(string Name, string? DisplayName = null, string? Type = null,
    bool IsActivity = false, string? EntitySetName = null, Guid? DataProviderId = null)
{
    public string Symbol => IsActivity ? "activityTable" : Type switch
    {
        "Elastic" => "elasticTable",
        "Virtual" => "virtualTable",
        _ when DataProviderId is { } provider && provider != Guid.Empty => "virtualTable",
        "Standard" => "standardTable",
        _ => "table"
    };
}

internal static class DataverseEditorMetadata
{
    internal static bool MatchesName(string name, ReadOnlySpan<char> filter) =>
        name.AsSpan().Contains(filter, StringComparison.OrdinalIgnoreCase);

    internal static string NormalizeType(string type) =>
        type.EndsWith("Type", StringComparison.Ordinal) ? type[..^4] : type;

    internal static string ColumnSymbol(string type) => NormalizeType(type) switch
    {
        "String" or "Memo" => "text",
        "Boolean" => "boolean",
        "DateTime" => "dateTime",
        "Integer" or "BigInt" or "Decimal" or "Double" or "Money" or "Picklist" or "State" or "Status" or "MultiSelectPicklist" => "number",
        "Lookup" or "Customer" or "Owner" => "lookup",
        _ => "column"
    };

    internal static string? Detail(string name, string? displayName, string? type)
    {
        if (string.IsNullOrWhiteSpace(displayName) || displayName == name) return type;
        return string.IsNullOrWhiteSpace(type) ? displayName : $"{displayName} · {type}";
    }

    internal static string DescribeTable(string name, DataverseTableMetadata table) =>
        Describe(name, name, table.DisplayName, table.TableType, table.Description);

    internal static string DescribeColumn(string table, string name, DataverseColumnMetadata column, string? dateBehavior = null) =>
        Describe(name, $"{table}.{name}", column.DisplayName, NormalizeType(column.ColumnType), column.Description, dateBehavior);

    internal static string? DateBehaviorLine(string? behavior) => DataverseDateTime.BehaviorLabel(behavior) is { } label
        ? $"Date/time behavior: {label}" : null;

    private static string Describe(string name, string qualified, string? label, string? type, string? description, string? dateBehavior = null) =>
        (string.IsNullOrWhiteSpace(label) || label == name ? qualified : $"{label} ({qualified})") +
        (string.IsNullOrWhiteSpace(type) ? "" : $"\nType: {type}") +
        (DateBehaviorLine(dateBehavior) is { } line ? "\n" + line : "") +
        (string.IsNullOrWhiteSpace(description) ? "" : "\n\n" + description);
}
