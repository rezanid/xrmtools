#nullable enable
namespace XrmTools.Environments;

using System;
using System.Text.Json.Serialization;

internal sealed record ExplorerTable(Guid? MetadataId, string LogicalName, string? SchemaName, string? EntitySetName,
    string DisplayName, string Description, string? TableType, string? PrimaryIdAttribute, string? PrimaryNameAttribute,
    string? OwnershipType, DateTime? ModifiedOn);

internal sealed record ExplorerSolution(Guid SolutionId, string FriendlyName, string UniqueName);

internal sealed record ExplorerTableMetadata(ExplorerColumn[] Columns, ExplorerRelation[] Relations, ExplorerKey[] Keys,
    string? DisplayName = null, string? TableType = null, string? Description = null, string? PrimaryIdAttribute = null,
    string? EntitySetName = null);

internal sealed record ExplorerTableChildren(ExplorerTableMetadata Metadata, ExplorerForm[] Forms, ExplorerView[] Views);

internal sealed record ExplorerForm(Guid? FormId, string? Name, string? Description, int? Type,
    int? FormActivationState, int? FormPresentation, bool? IsDefault, DateTimeOffset? PublishedOn, string? UniqueName);

internal sealed record ExplorerView(Guid? SavedQueryId, string? Name, string? Description, int? QueryType,
    bool? IsQuickFindQuery, bool? IsDefault, DateTime? ModifiedOn);

internal sealed record ExplorerColumn(string? LogicalName, string? SchemaName, string DisplayName, string Description,
    string ColumnType, bool? IsPrimaryId, bool? IsPrimaryName, bool? IsCustom, DateTime? ModifiedOn,
    string? AttributeOf = null, bool? IsValidForRead = null);

internal enum ExplorerRelationKind { ManyToOne, OneToMany, ManyToMany }

internal sealed record ExplorerRelation(ExplorerRelationKind Kind, string? SchemaName,
    string? ReferencedEntity, string? ReferencedAttribute, string? ReferencingEntity, string? ReferencingAttribute,
    string? IntersectEntityName, string? ReferencedNavigationProperty = null, string? ReferencingNavigationProperty = null,
    string? Entity1IntersectAttribute = null, string? Entity2IntersectAttribute = null);

internal sealed record ExplorerKey(string? LogicalName, string? SchemaName, string DisplayName, string[]? KeyAttributes);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ExplorerTableMetadata))]
[JsonSerializable(typeof(ExplorerTable[]))]
[JsonSerializable(typeof(ExplorerSolution[]))]
[JsonSerializable(typeof(ExplorerTableChildren))]
internal sealed partial class ExplorerMetadataJson : JsonSerializerContext;
