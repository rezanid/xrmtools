namespace XrmTools.Runtime.Metadata;

internal static class DataverseChoiceMetadata
{
    public static string? MetadataTypeForColumn(string? type) => type switch
    {
        "Picklist" or "PicklistType" => "PicklistAttributeMetadata",
        "State" or "StateType" => "StateAttributeMetadata",
        "Status" or "StatusType" => "StatusAttributeMetadata",
        "MultiSelectPicklist" or "MultiSelectPicklistType" => "MultiSelectPicklistAttributeMetadata",
        _ => null
    };
}
