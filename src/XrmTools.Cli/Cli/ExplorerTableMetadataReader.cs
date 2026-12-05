using System.Text.Json;
using System.Text.Json.Serialization;
using XrmTools.Connections;
using XrmTools.Environments;

namespace XrmTools.Cli;

internal static class ExplorerTableMetadataReader
{
    private const string Expansion =
        "Attributes($select=LogicalName,SchemaName,AttributeType,DisplayName,Description,IsPrimaryId,IsPrimaryName,IsCustomAttribute,ModifiedOn)," +
        "ManyToOneRelationships($select=SchemaName,ReferencedEntity,ReferencedAttribute,ReferencingEntity,ReferencingAttribute)," +
        "OneToManyRelationships($select=SchemaName,ReferencedEntity,ReferencedAttribute,ReferencingEntity,ReferencingAttribute)," +
        "ManyToManyRelationships($select=SchemaName,Entity1LogicalName,Entity2LogicalName,IntersectEntityName)," +
        "Keys($select=LogicalName,SchemaName,EntityLogicalName,KeyAttributes)";

    public static async Task<ExplorerTableMetadata> ReadAsync(BackendConnections connections, EnvironmentProfile profile,
        string table, CancellationToken token)
    {
        if (table.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '_'))
            throw new ConnectionConfigurationException("Expected a Dataverse table logical name.");

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(
            DataverseWebApi.ApiRoot + $"EntityDefinitions(LogicalName='{table}')?$select=LogicalName&$expand=" + Expansion, UriKind.Relative));
        using var response = await connections.SendAsync(profile, request, token, expectedPrincipal: null, readyToSend: null);
        if (!response.IsSuccessStatusCode)
            throw new ConnectionException($"Dataverse could not load metadata for table '{table}' (HTTP {(int)response.StatusCode}).");

        await using var body = await response.Content.ReadAsStreamAsync(token);
        TableMetadata metadata;
        try
        {
            metadata = await JsonSerializer.DeserializeAsync(body, DataverseMetadataJson.Default.TableMetadata, token)
                ?? throw new JsonException();
        }
        catch (JsonException)
        {
            throw new ConnectionException($"Dataverse returned invalid metadata for table '{table}'.");
        }
        token.ThrowIfCancellationRequested();

        var columns = (metadata.Attributes ?? []).Select(column =>
        {
            var display = LabelText(column.DisplayName);
            return new ExplorerColumn(column.LogicalName, column.SchemaName,
                string.IsNullOrWhiteSpace(display) ? column.LogicalName ?? "Column" : display,
                LabelText(column.Description), column.AttributeTypeName?.Value ?? column.AttributeType ?? "Boolean",
                column.IsPrimaryId, column.IsPrimaryName, column.IsCustomAttribute, column.ModifiedOn);
        }).OrderBy(column => column.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray();

        var relations = (metadata.ManyToOneRelationships ?? []).Select(relation => ToRelation(relation, ExplorerRelationKind.ManyToOne))
            .Concat((metadata.OneToManyRelationships ?? []).Select(relation => ToRelation(relation, ExplorerRelationKind.OneToMany)))
            .Concat((metadata.ManyToManyRelationships ?? []).Select(relation => new ExplorerRelation(ExplorerRelationKind.ManyToMany,
                relation.SchemaName, relation.Entity1LogicalName, null, relation.Entity2LogicalName, null, relation.IntersectEntityName)))
            .OrderBy(relation => relation.Kind).ThenBy(relation => relation.SchemaName ?? "", StringComparer.OrdinalIgnoreCase).ToArray();

        var keys = (metadata.Keys ?? []).OrderBy(key => key.LogicalName ?? "", StringComparer.OrdinalIgnoreCase)
            .Select(key => new ExplorerKey(key.LogicalName, key.SchemaName,
                key.DisplayName?.UserLocalizedLabel?.Label ?? key.LogicalName ?? "Key", key.KeyAttributes)).ToArray();
        return new(columns, relations, keys);
    }

    private static ExplorerRelation ToRelation(Relationship relation, ExplorerRelationKind kind) =>
        new(kind, relation.SchemaName, relation.ReferencedEntity, relation.ReferencedAttribute,
            relation.ReferencingEntity, relation.ReferencingAttribute, null);

    private static string LabelText(Label? label) => label?.UserLocalizedLabel?.Label ??
        label?.LocalizedLabels?.FirstOrDefault(localized => !string.IsNullOrWhiteSpace(localized.Label))?.Label ?? "";

    internal sealed record TableMetadata(Column[]? Attributes, Relationship[]? ManyToOneRelationships,
        Relationship[]? OneToManyRelationships, ManyToManyRelationship[]? ManyToManyRelationships, Key[]? Keys);
    internal sealed record Column(string? LogicalName, string? SchemaName, string? AttributeType, TypeName? AttributeTypeName,
        Label? DisplayName, Label? Description, bool? IsPrimaryId, bool? IsPrimaryName, bool? IsCustomAttribute, DateTime? ModifiedOn);
    internal sealed record TypeName(string? Value);
    internal sealed record Label(LocalizedLabel? UserLocalizedLabel, LocalizedLabel[]? LocalizedLabels);
    internal sealed record LocalizedLabel(string? Label);
    internal sealed record Relationship(string? SchemaName, string? ReferencedEntity, string? ReferencedAttribute,
        string? ReferencingEntity, string? ReferencingAttribute);
    internal sealed record ManyToManyRelationship(string? SchemaName, string? Entity1LogicalName, string? Entity2LogicalName,
        string? IntersectEntityName);
    internal sealed record Key(string? LogicalName, string? SchemaName, Label? DisplayName, string[]? KeyAttributes);
}

[JsonSerializable(typeof(ExplorerTableMetadataReader.TableMetadata))]
internal sealed partial class DataverseMetadataJson : JsonSerializerContext;
