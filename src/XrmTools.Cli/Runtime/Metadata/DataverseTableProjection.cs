namespace XrmTools.Runtime.Metadata;

[Flags]
public enum DataverseTableFields
{
    None = 0, LogicalName = 1, DisplayName = 2, TableType = 4, Description = 8,
    PrimaryIdAttribute = 16, EntitySetName = 32, SchemaName = 64, PrimaryNameAttribute = 128,
    LogicalCollectionName = 256,
    All = LogicalName | DisplayName | TableType | Description | PrimaryIdAttribute | EntitySetName |
        SchemaName | PrimaryNameAttribute | LogicalCollectionName
}

[Flags]
public enum DataverseAttributeFields
{
    None = 0, LogicalName = 1, SchemaName = 2, AttributeType = 4, AttributeTypeName = 8,
    AttributeOf = 16, DisplayName = 32, Description = 64, IsPrimaryId = 128,
    IsPrimaryName = 256, IsCustomAttribute = 512, ModifiedOn = 1024, IsValidForRead = 2048,
    IsValidForCreate = 4096, IsValidForUpdate = 8192, IsLogical = 16384, RequiredLevel = 32768,
    MaxLength = 65536, Targets = 131072, AutoNumberFormat = 262144,
    IsEntityReferenceStored = 524288, OptionSet = 1048576,
    All = LogicalName | SchemaName | AttributeType | AttributeTypeName | AttributeOf | DisplayName |
        Description | IsPrimaryId | IsPrimaryName | IsCustomAttribute | ModifiedOn | IsValidForRead |
        IsValidForCreate | IsValidForUpdate | IsLogical | RequiredLevel | MaxLength | Targets |
        AutoNumberFormat | OptionSet
}

[Flags]
public enum DataverseRelationshipFields
{
    None = 0, SchemaName = 1, ReferencedEntity = 2, ReferencedAttribute = 4,
    ReferencingEntity = 8, ReferencingAttribute = 16,
    ReferencedEntityNavigationPropertyName = 32, ReferencingEntityNavigationPropertyName = 64,
    Endpoints = ReferencedEntity | ReferencedAttribute | ReferencingEntity | ReferencingAttribute,
    All = SchemaName | Endpoints | ReferencedEntityNavigationPropertyName | ReferencingEntityNavigationPropertyName
}

[Flags]
public enum DataverseManyToManyFields
{
    None = 0, SchemaName = 1, Entity1LogicalName = 2, Entity2LogicalName = 4, IntersectEntityName = 8,
    Entity1NavigationPropertyName = 16, Entity2NavigationPropertyName = 32,
    Entity1IntersectAttribute = 64, Entity2IntersectAttribute = 128,
    Endpoints = Entity1LogicalName | Entity2LogicalName | IntersectEntityName |
        Entity1IntersectAttribute | Entity2IntersectAttribute,
    All = SchemaName | Endpoints | Entity1NavigationPropertyName | Entity2NavigationPropertyName
}

[Flags]
public enum DataverseKeyFields
{
    None = 0, LogicalName = 1, SchemaName = 2, EntityLogicalName = 4, KeyAttributes = 8, DisplayName = 16,
    All = LogicalName | SchemaName | EntityLogicalName | KeyAttributes | DisplayName
}

/// <summary>Immutable metadata requirements. Null attribute names select all attributes; empty names select none.</summary>
public sealed class DataverseTableProjection : IEquatable<DataverseTableProjection>
{
    private readonly string selection;
    private readonly int hashCode;
    private string? query;

    public DataverseTableProjection(
        DataverseTableFields tableFields,
        DataverseAttributeFields attributeFields = DataverseAttributeFields.None,
        IEnumerable<string>? attributeNames = null,
        DataverseRelationshipFields manyToOneFields = DataverseRelationshipFields.None,
        DataverseRelationshipFields oneToManyFields = DataverseRelationshipFields.None,
        DataverseManyToManyFields manyToManyFields = DataverseManyToManyFields.None,
        DataverseKeyFields keyFields = DataverseKeyFields.None)
    {
        if ((attributeFields & DataverseAttributeFields.IsEntityReferenceStored) != 0)
            throw new NotSupportedException(
                "The Dataverse Web API does not expose IsEntityReferenceStored in lookup attribute metadata.");
        ValidateFlags((int)tableFields, (int)DataverseTableFields.All, nameof(tableFields));
        ValidateFlags((int)attributeFields, (int)DataverseAttributeFields.All, nameof(attributeFields));
        ValidateFlags((int)manyToOneFields, (int)DataverseRelationshipFields.All, nameof(manyToOneFields));
        ValidateFlags((int)oneToManyFields, (int)DataverseRelationshipFields.All, nameof(oneToManyFields));
        ValidateFlags((int)manyToManyFields, (int)DataverseManyToManyFields.All, nameof(manyToManyFields));
        ValidateFlags((int)keyFields, (int)DataverseKeyFields.All, nameof(keyFields));

        var names = attributeFields == DataverseAttributeFields.None ? [] : Normalize(attributeNames);
        if (names is not null)
            foreach (var name in names)
                if (name.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '_'))
                    throw new ArgumentException("Expected a Dataverse attribute logical name.", nameof(attributeNames));
        // No attribute expansion has one identity, regardless of its unused fields or names.
        AttributeFields = names is { Length: 0 } ? DataverseAttributeFields.None : attributeFields;
        AttributeNames = names is null ? null : Array.AsReadOnly(names);
        selection = names is null ? "*" : string.Join('\0', names);
        TableFields = tableFields;
        ManyToOneFields = manyToOneFields;
        OneToManyFields = oneToManyFields;
        ManyToManyFields = manyToManyFields;
        KeyFields = keyFields;
        hashCode = HashCode.Combine(TableFields, AttributeFields, ManyToOneFields, OneToManyFields,
            ManyToManyFields, KeyFields, StringComparer.OrdinalIgnoreCase.GetHashCode(selection));
    }

    public DataverseTableFields TableFields { get; }
    public DataverseAttributeFields AttributeFields { get; }
    public IReadOnlyList<string>? AttributeNames { get; }
    public DataverseRelationshipFields ManyToOneFields { get; }
    public DataverseRelationshipFields OneToManyFields { get; }
    public DataverseManyToManyFields ManyToManyFields { get; }
    public DataverseKeyFields KeyFields { get; }

    public bool Equals(DataverseTableProjection? other) =>
        ReferenceEquals(this, other) || other is not null && hashCode == other.hashCode &&
        TableFields == other.TableFields && AttributeFields == other.AttributeFields &&
        ManyToOneFields == other.ManyToOneFields && OneToManyFields == other.OneToManyFields &&
        ManyToManyFields == other.ManyToManyFields && KeyFields == other.KeyFields &&
        StringComparer.OrdinalIgnoreCase.Equals(selection, other.selection);

    public override bool Equals(object? obj) => obj is DataverseTableProjection other && Equals(other);
    public override int GetHashCode() => hashCode;

    internal string Query => Volatile.Read(ref query) ?? InitializeQuery();

    private string InitializeQuery()
    {
        string prepared = DataverseMetadataSession.BuildTableQuery(this);
        return Interlocked.CompareExchange(ref query, prepared, null) ?? prepared;
    }

    /// <summary>Selects column types, derivation and readability, optionally with relationship endpoints.</summary>
    public static DataverseTableProjection SelectedColumns(IEnumerable<string>? attributeNames, bool includeRelationships = false) =>
        new(DataverseTableFields.PrimaryIdAttribute | DataverseTableFields.EntitySetName,
            DataverseAttributeFields.LogicalName | DataverseAttributeFields.AttributeType |
            DataverseAttributeFields.AttributeTypeName | DataverseAttributeFields.AttributeOf | DataverseAttributeFields.IsValidForRead,
            attributeNames, includeRelationships ? DataverseRelationshipFields.Endpoints : DataverseRelationshipFields.None,
            includeRelationships ? DataverseRelationshipFields.Endpoints : DataverseRelationshipFields.None);

    /// <summary>Selects labels, descriptions, types and relationship endpoints without keys.</summary>
    public static DataverseTableProjection Descriptive(bool includeManyToMany = false) =>
        includeManyToMany ? DescriptiveWithManyToMany : DescriptiveWithoutManyToMany;

    /// <summary>Selects detailed columns, relationships and alternate keys.</summary>
    public static DataverseTableProjection Full(bool includeAttributeTypeName = false) =>
        includeAttributeTypeName ? FullWithExtendedType : FullWithoutExtendedType;

    private static readonly DataverseTableProjection DescriptiveWithoutManyToMany = CreateDescriptive(false);
    private static readonly DataverseTableProjection DescriptiveWithManyToMany = CreateDescriptive(true);
    private static readonly DataverseTableProjection FullWithoutExtendedType = CreateFull(false);
    private static readonly DataverseTableProjection FullWithExtendedType = CreateFull(true);

    private static DataverseTableProjection CreateDescriptive(bool manyToMany) =>
        new(DataverseTableFields.DisplayName | DataverseTableFields.TableType | DataverseTableFields.Description |
            DataverseTableFields.PrimaryIdAttribute,
            DataverseAttributeFields.LogicalName | DataverseAttributeFields.AttributeType |
            DataverseAttributeFields.AttributeTypeName | DataverseAttributeFields.DisplayName | DataverseAttributeFields.Description,
            manyToOneFields: DataverseRelationshipFields.SchemaName | DataverseRelationshipFields.Endpoints,
            oneToManyFields: DataverseRelationshipFields.SchemaName | DataverseRelationshipFields.Endpoints,
            manyToManyFields: manyToMany ? DataverseManyToManyFields.SchemaName | DataverseManyToManyFields.Endpoints :
                DataverseManyToManyFields.None);

    private static DataverseTableProjection CreateFull(bool extendedType) =>
        new(DataverseTableFields.LogicalName | DataverseTableFields.DisplayName | DataverseTableFields.TableType |
            DataverseTableFields.Description | DataverseTableFields.PrimaryIdAttribute | DataverseTableFields.EntitySetName,
            DataverseAttributeFields.LogicalName | DataverseAttributeFields.SchemaName | DataverseAttributeFields.AttributeType |
            (extendedType ? DataverseAttributeFields.AttributeTypeName : DataverseAttributeFields.None) |
            DataverseAttributeFields.AttributeOf | DataverseAttributeFields.DisplayName | DataverseAttributeFields.Description |
            DataverseAttributeFields.IsPrimaryId | DataverseAttributeFields.IsPrimaryName |
            DataverseAttributeFields.IsCustomAttribute | DataverseAttributeFields.ModifiedOn |
            (extendedType ? DataverseAttributeFields.IsValidForRead : DataverseAttributeFields.None),
            manyToOneFields: DataverseRelationshipFields.All, oneToManyFields: DataverseRelationshipFields.All,
            manyToManyFields: DataverseManyToManyFields.All, keyFields: DataverseKeyFields.All & ~DataverseKeyFields.DisplayName);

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

    private static void ValidateFlags(int value, int allowed, string parameter)
    {
        if ((value & ~allowed) != 0) throw new ArgumentOutOfRangeException(parameter);
    }
}
