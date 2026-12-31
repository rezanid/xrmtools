namespace XrmTools.Runtime.Metadata;

using XrmTools.Environments;

[Flags]
public enum DataverseSdkMessageFields
{
    None = 0,
    Name = 1,
    IsPrivate = 2,
    ExecutePrivilegeName = 4,
    IsValidForExecuteAsync = 8,
    AutoTransact = 16,
    IntroducedVersion = 32,
    CustomizationLevel = 64,
    All = Name | IsPrivate | ExecutePrivilegeName | IsValidForExecuteAsync | AutoTransact |
        IntroducedVersion | CustomizationLevel
}

[Flags]
public enum DataverseSdkMessagePairFields
{
    None = 0,
    Namespace = 1,
    Endpoint = 2,
    SdkMessageBindingInformation = 4,
    CustomizationLevel = 8,
    All = Namespace | Endpoint | SdkMessageBindingInformation | CustomizationLevel
}

[Flags]
public enum DataverseSdkMessageRequestFields
{
    None = 0,
    Name = 1,
    PrimaryObjectTypeCode = 2,
    CustomizationLevel = 4,
    All = Name | PrimaryObjectTypeCode | CustomizationLevel
}

[Flags]
public enum DataverseSdkMessageRequestParameterFields
{
    None = 0,
    Name = 1,
    Optional = 2,
    Position = 4,
    PublicName = 8,
    ClrParser = 16,
    Parser = 32,
    ParameterBindingInformation = 64,
    FieldMask = 128,
    CustomizationLevel = 256,
    All = Name | Optional | Position | PublicName | ClrParser | Parser |
        ParameterBindingInformation | FieldMask | CustomizationLevel
}

[Flags]
public enum DataverseSdkMessageResponseFields
{
    None = 0,
    CustomizationLevel = 1,
    All = CustomizationLevel
}

[Flags]
public enum DataverseSdkMessageResponseParameterFields
{
    None = 0,
    Name = 1,
    PublicName = 2,
    Value = 4,
    ClrFormatter = 8,
    Formatter = 16,
    Position = 32,
    ParameterBindingInformation = 64,
    FieldMask = 128,
    CustomizationLevel = 256,
    All = Name | PublicName | Value | ClrFormatter | Formatter | Position |
        ParameterBindingInformation | CustomizationLevel
}

/// <summary>Immutable field selection for SDK message descendants.</summary>
public sealed class DataverseSdkMessageProjection : IEquatable<DataverseSdkMessageProjection>
{
    public DataverseSdkMessageProjection(
        DataverseSdkMessageFields messageFields,
        DataverseSdkMessagePairFields pairFields = DataverseSdkMessagePairFields.None,
        DataverseSdkMessageRequestFields requestFields = DataverseSdkMessageRequestFields.None,
        DataverseSdkMessageRequestParameterFields requestParameterFields = DataverseSdkMessageRequestParameterFields.None,
        DataverseSdkMessageResponseFields responseFields = DataverseSdkMessageResponseFields.None,
        DataverseSdkMessageResponseParameterFields responseParameterFields = DataverseSdkMessageResponseParameterFields.None)
    {
        if ((responseParameterFields & DataverseSdkMessageResponseParameterFields.FieldMask) != 0)
            throw new NotSupportedException(
                "The Dataverse Web API does not expose FieldMask on SDK message response fields.");
        Validate(messageFields, DataverseSdkMessageFields.All, nameof(messageFields));
        Validate(pairFields, DataverseSdkMessagePairFields.All, nameof(pairFields));
        Validate(requestFields, DataverseSdkMessageRequestFields.All, nameof(requestFields));
        Validate(requestParameterFields, DataverseSdkMessageRequestParameterFields.All, nameof(requestParameterFields));
        Validate(responseFields, DataverseSdkMessageResponseFields.All, nameof(responseFields));
        Validate(responseParameterFields, DataverseSdkMessageResponseParameterFields.All, nameof(responseParameterFields));
        MessageFields = messageFields;
        PairFields = pairFields;
        RequestFields = requestFields;
        RequestParameterFields = requestParameterFields;
        ResponseFields = responseFields;
        ResponseParameterFields = responseParameterFields;
        CacheKey = $"{(int)messageFields}:{(int)pairFields}:{(int)requestFields}:" +
            $"{(int)requestParameterFields}:{(int)responseFields}:{(int)responseParameterFields}";
    }

    public DataverseSdkMessageFields MessageFields { get; }
    public DataverseSdkMessagePairFields PairFields { get; }
    public DataverseSdkMessageRequestFields RequestFields { get; }
    public DataverseSdkMessageRequestParameterFields RequestParameterFields { get; }
    public DataverseSdkMessageResponseFields ResponseFields { get; }
    public DataverseSdkMessageResponseParameterFields ResponseParameterFields { get; }

    internal string CacheKey { get; }

    public bool Equals(DataverseSdkMessageProjection? other) =>
        ReferenceEquals(this, other) || other is not null &&
        MessageFields == other.MessageFields && PairFields == other.PairFields &&
        RequestFields == other.RequestFields && RequestParameterFields == other.RequestParameterFields &&
        ResponseFields == other.ResponseFields && ResponseParameterFields == other.ResponseParameterFields;

    public override bool Equals(object? obj) => obj is DataverseSdkMessageProjection other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(MessageFields, PairFields, RequestFields,
        RequestParameterFields, ResponseFields, ResponseParameterFields);

    private static void Validate<T>(T value, T allowed, string parameter)
        where T : struct, Enum
    {
        if ((Convert.ToInt64(value) & ~Convert.ToInt64(allowed)) != 0)
            throw new ArgumentOutOfRangeException(parameter);
    }
}

public sealed record DataverseSdkMessageMetadata(
    Guid? Id,
    string? Name,
    bool? IsPrivate,
    string? ExecutePrivilegeName,
    bool? IsValidForExecuteAsync,
    bool? AutoTransact,
    string? IntroducedVersion,
    int? CustomizationLevel,
    DataverseSdkMessagePairMetadata[]? Pairs,
    DataverseMetadataCollectionState PairsState = DataverseMetadataCollectionState.Unrequested);

public sealed record DataverseSdkMessagePairMetadata(
    string? Namespace,
    string? Endpoint,
    string? SdkMessageBindingInformation,
    int? CustomizationLevel,
    DataverseSdkMessageRequestMetadata[]? Requests,
    DataverseMetadataCollectionState RequestsState = DataverseMetadataCollectionState.Unrequested);

public sealed record DataverseSdkMessageRequestMetadata(
    string? Name,
    string? PrimaryObjectTypeCode,
    int? CustomizationLevel,
    DataverseSdkMessageRequestParameterMetadata[]? Parameters,
    DataverseSdkMessageResponseMetadata[]? Responses,
    DataverseMetadataCollectionState ParametersState = DataverseMetadataCollectionState.Unrequested,
    DataverseMetadataCollectionState ResponsesState = DataverseMetadataCollectionState.Unrequested);

public sealed record DataverseSdkMessageRequestParameterMetadata(
    string? Name,
    bool? Optional,
    int? Position,
    string? PublicName,
    string? ClrParser,
    string? Parser,
    string? ParameterBindingInformation,
    int? FieldMask,
    int? CustomizationLevel);

public sealed record DataverseSdkMessageResponseMetadata(
    int? CustomizationLevel,
    DataverseSdkMessageResponseParameterMetadata[]? Parameters,
    DataverseMetadataCollectionState ParametersState = DataverseMetadataCollectionState.Unrequested);

public sealed record DataverseSdkMessageResponseParameterMetadata(
    string? Name,
    string? PublicName,
    string? Value,
    string? ClrFormatter,
    string? Formatter,
    int? Position,
    string? ParameterBindingInformation,
    int? FieldMask,
    int? CustomizationLevel);

public sealed record DataverseCustomApiMetadata(
    Guid? Id,
    string? UniqueName,
    string? Name,
    string? DisplayName,
    string? Description,
    bool? IsFunction,
    int? BindingType,
    string? BoundEntityLogicalName,
    bool? IsPrivate,
    string? ExecutePrivilegeName,
    DataverseCustomApiParameterMetadata[]? RequestParameters,
    DataverseCustomApiParameterMetadata[]? ResponseProperties,
    DataverseMetadataCollectionState RequestParametersState = DataverseMetadataCollectionState.Unrequested,
    DataverseMetadataCollectionState ResponsePropertiesState = DataverseMetadataCollectionState.Unrequested);

public sealed record DataverseCustomApiParameterMetadata(
    string? UniqueName,
    string? DisplayName,
    string? Description,
    int? Type,
    string? LogicalEntityName,
    bool? IsOptional);
