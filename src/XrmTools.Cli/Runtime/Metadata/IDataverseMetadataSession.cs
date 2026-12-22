namespace XrmTools.Runtime.Metadata;

using XrmTools.Environments;

internal interface IDataverseMetadataSession
{
    Task<DataverseTableCatalogItem[]> GetTableCatalogAsync(bool includeDisplayNames = true);
    Task<ExplorerTableMetadata> GetTableAsync(string logicalName, DataverseTableProjection projection);
    Task<IReadOnlyDictionary<string, string?>> GetDateTimeBehaviorsAsync(
        string logicalName, IReadOnlyCollection<string>? attributeNames = null);
    Task<IReadOnlyDictionary<string, int?>> GetStringMaxLengthsAsync(
        string logicalName, IReadOnlyCollection<string>? attributeNames = null);
    Task<IReadOnlyList<DataverseChoiceOption>> GetChoiceOptionsAsync(
        string table, string column, string metadataType);
}

internal sealed record DataverseTableCatalogItem(string LogicalName, string? DisplayName, string? TableType,
    bool IsActivity, string? EntitySetName, Guid? DataProviderId);

internal sealed class DataverseTableProjection
{
    private DataverseTableProjection(bool isSql, bool isSqlEditor, bool isFetchXml, bool includeAttributeTypeName,
        bool includeRelationships, string[]? attributeNames)
    {
        IsSql = isSql;
        IsSqlEditor = isSqlEditor;
        IsFetchXml = isFetchXml;
        IncludeAttributeTypeName = includeAttributeTypeName;
        IncludeRelationships = includeRelationships;
        AttributeNames = attributeNames;
        CacheKey = isSql
            ? $"sql:{includeRelationships}:{(attributeNames is null ? "*" : string.Join('\0', attributeNames))}"
            : isSqlEditor ? "sql-editor" : isFetchXml ? "fetchxml" : $"explorer:{includeAttributeTypeName}";
    }

    internal bool IsSql { get; }
    internal bool IsSqlEditor { get; }
    internal bool IsFetchXml { get; }
    internal bool IncludeAttributeTypeName { get; }
    internal bool IncludeRelationships { get; }
    internal string[]? AttributeNames { get; }
    internal string CacheKey { get; }

    internal static DataverseTableProjection Explorer(bool includeAttributeTypeName) =>
        new(false, false, false, includeAttributeTypeName, true, null);

    internal static DataverseTableProjection Sql(IEnumerable<string>? attributeNames, bool includeRelationships) =>
        new(true, false, false, true, includeRelationships, Normalize(attributeNames));

    internal static DataverseTableProjection SqlEditor() =>
        new(false, true, false, true, true, null);

    internal static DataverseTableProjection FetchXml() =>
        new(false, false, true, true, true, null);

    internal static string[]? Normalize(IEnumerable<string>? names)
    {
        if (names is null) return null;
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
            if (!string.IsNullOrEmpty(name)) unique.Add(name);
        var result = unique.ToArray();
        Array.Sort(result, StringComparer.OrdinalIgnoreCase);
        return result;
    }
}

internal readonly record struct DataverseChoiceOption(int Value, string Label);
