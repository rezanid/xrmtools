#nullable enable
namespace XrmTools.Environments;

using System;
using System.Text.Json.Serialization;

internal sealed record ExplorerTableMetadata(ExplorerColumn[] Columns, ExplorerRelation[] Relations, ExplorerKey[] Keys);

internal sealed record ExplorerColumn(string? LogicalName, string? SchemaName, string DisplayName, string Description,
    string ColumnType, bool? IsPrimaryId, bool? IsPrimaryName, bool? IsCustom, DateTime? ModifiedOn);

internal enum ExplorerRelationKind { ManyToOne, OneToMany, ManyToMany }

internal sealed record ExplorerRelation(ExplorerRelationKind Kind, string? SchemaName,
    string? ReferencedEntity, string? ReferencedAttribute, string? ReferencingEntity, string? ReferencingAttribute,
    string? IntersectEntityName);

internal sealed record ExplorerKey(string? LogicalName, string? SchemaName, string DisplayName, string[]? KeyAttributes);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ExplorerTableMetadata))]
internal sealed partial class ExplorerMetadataJson : JsonSerializerContext;
