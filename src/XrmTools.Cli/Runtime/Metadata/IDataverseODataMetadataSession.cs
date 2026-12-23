namespace XrmTools.Runtime.Metadata;

internal interface IDataverseODataMetadataSession : IDataverseMetadataSession
{
    Task<DataverseODataSchema> GetODataSchemaAsync();
    Task<DataverseAlternateKeys> GetAlternateKeysAsync();
    Task<DataverseColumnDetails> GetColumnDetailsAsync(string table, string column);
    Task<IReadOnlyList<DataverseChoiceOption>> GetChoiceOptionsForColumnAsync(string table, string column);
}
