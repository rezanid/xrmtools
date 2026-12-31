namespace XrmTools.Runtime.Metadata;

using XrmTools.Environments;

/// <summary>Metadata for one operation, environment and authentication revision.</summary>
public interface IDataverseMetadataSession
{
    Task<DataverseTableCatalogItem[]> GetTableCatalogAsync(bool includeDisplayNames = true);
    Task<DataverseTableMetadata> GetTableAsync(string logicalName, DataverseTableProjection projection);
    Task<IReadOnlyDictionary<string, string?>> GetDateTimeBehaviorsAsync(
        string logicalName, IReadOnlyCollection<string>? attributeNames = null);
    Task<IReadOnlyDictionary<string, int?>> GetStringMaxLengthsAsync(
        string logicalName, IReadOnlyCollection<string>? attributeNames = null);
    Task<IReadOnlyList<DataverseChoiceOption>> GetChoiceOptionsAsync(
        string table, string column, DataverseChoiceKind kind);
    Task<IReadOnlyList<DataverseChoiceOption>> GetChoiceOptionsForColumnAsync(string table, string column);
    Task<DataverseColumnDetails> GetColumnDetailsAsync(string table, string column);
    Task<DataverseSdkMessageMetadata?> GetSdkMessageAsync(string name, DataverseSdkMessageProjection projection);
    Task<DataverseCustomApiMetadata?> GetCustomApiAsync(Guid id);
}

public sealed record DataverseTableCatalogItem(string LogicalName, string? DisplayName, string? TableType,
    bool IsActivity, string? EntitySetName, Guid? DataProviderId);

public enum DataverseChoiceKind { Picklist, State, Status, MultiSelectPicklist }

public readonly record struct DataverseChoiceOption(int Value, string Label);
