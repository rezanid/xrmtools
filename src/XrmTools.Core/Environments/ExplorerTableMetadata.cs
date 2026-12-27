#nullable enable
namespace XrmTools.Environments;

using System;
using System.Text.Json.Serialization;

internal sealed record ExplorerTable(Guid? MetadataId, string LogicalName, string? SchemaName, string? EntitySetName,
    string DisplayName, string Description, string? TableType, string? PrimaryIdAttribute, string? PrimaryNameAttribute,
    string? OwnershipType, DateTime? ModifiedOn);

internal sealed record ExplorerSolution(Guid SolutionId, string FriendlyName, string UniqueName);

// Runtime exports the linked metadata types; the .NET Framework copy remains internal.
/// <summary>Projected table data. DisplayLabel and DescriptionText contain nullable metadata;
/// DisplayName and Description retain presentation fallbacks.</summary>
#if NETFRAMEWORK
internal
#else
public
#endif
sealed record DataverseTableMetadata(DataverseColumnMetadata[] Columns, DataverseRelationshipMetadata[] Relations, DataverseKeyMetadata[] Keys,
    string? DisplayName = null, string? TableType = null, string? Description = null, string? PrimaryIdAttribute = null,
    string? EntitySetName = null, string? LogicalName = null, string? DisplayLabel = null, string? DescriptionText = null);

internal sealed record ExplorerTableChildren(DataverseTableMetadata Metadata, ExplorerForm[] Forms, ExplorerView[] Views);

internal sealed record ExplorerForm(Guid? FormId, string? Name, string? Description, int? Type,
    int? FormActivationState, int? FormPresentation, bool? IsDefault, DateTimeOffset? PublishedOn, string? UniqueName);

internal sealed record ExplorerView(Guid? SavedQueryId, string? Name, string? Description, int? QueryType,
    bool? IsQuickFindQuery, bool? IsDefault, DateTime? ModifiedOn);

/// <summary>Projected column data. AttributeType, AttributeTypeName, DisplayLabel and DescriptionText
/// are nullable metadata values; ColumnType, DisplayName and Description retain presentation fallbacks.</summary>
#if NETFRAMEWORK
internal
#else
public
#endif
sealed record DataverseColumnMetadata(string? LogicalName, string? SchemaName, string DisplayName, string Description,
    string ColumnType, bool? IsPrimaryId, bool? IsPrimaryName, bool? IsCustom, DateTime? ModifiedOn,
    string? AttributeOf = null, bool? IsValidForRead = null, string? AttributeType = null, string? AttributeTypeName = null,
    string? DisplayLabel = null, string? DescriptionText = null);

#if NETFRAMEWORK
internal
#else
public
#endif
enum DataverseRelationshipKind { ManyToOne, OneToMany, ManyToMany }

#if NETFRAMEWORK
internal
#else
public
#endif
sealed record DataverseRelationshipMetadata(DataverseRelationshipKind Kind, string? SchemaName,
    string? ReferencedEntity, string? ReferencedAttribute, string? ReferencingEntity, string? ReferencingAttribute,
    string? IntersectEntityName, string? ReferencedNavigationProperty = null, string? ReferencingNavigationProperty = null,
    string? Entity1IntersectAttribute = null, string? Entity2IntersectAttribute = null);

/// <summary>Projected alternate-key data. DisplayLabel is nullable metadata; DisplayName retains a presentation fallback.</summary>
#if NETFRAMEWORK
internal
#else
public
#endif
sealed record DataverseKeyMetadata(string? LogicalName, string? SchemaName, string DisplayName, string[]? KeyAttributes,
    string? EntityLogicalName = null, string? DisplayLabel = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DataverseTableMetadata))]
[JsonSerializable(typeof(ExplorerTable[]))]
[JsonSerializable(typeof(ExplorerSolution[]))]
[JsonSerializable(typeof(ExplorerTableChildren))]
internal sealed partial class ExplorerMetadataJson : JsonSerializerContext;
