using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using XrmTools.Connections;
using XrmTools.Environments;

namespace XrmTools.Cli;

internal static class ExplorerTableMetadataReader
{
    private const string TableList = "EntityDefinitions?$select=MetadataId,LogicalName,SchemaName,EntitySetName,DisplayName,Description,TableType,PrimaryIdAttribute,PrimaryNameAttribute,OwnershipType,ModifiedOn";
    private const string SolutionList = "solutions?$select=solutionid,friendlyname,uniquename&$filter=isvisible eq true";
    private const string SolutionTables = "solutioncomponents?$select=objectid&$filter=componenttype eq 1 and _solutionid_value eq ";
    private const string Forms = "systemforms?$select=formid,name,description,type,formactivationstate,formpresentation,isdefault,publishedon,uniquename&$filter=objecttypecode eq ";
    private const string Views = "savedqueries?$select=savedqueryid,name,description,querytype,isquickfindquery,isdefault,modifiedon&$filter=returnedtypecode eq ";
    private const string ColumnFields = "LogicalName,SchemaName,AttributeType,AttributeOf,DisplayName,Description,IsPrimaryId,IsPrimaryName,IsCustomAttribute,ModifiedOn";
    private const string RelationAndKeyExpansions =
        "ManyToOneRelationships($select=SchemaName,ReferencedEntity,ReferencedAttribute,ReferencingEntity,ReferencingAttribute,ReferencedEntityNavigationPropertyName,ReferencingEntityNavigationPropertyName)," +
        "OneToManyRelationships($select=SchemaName,ReferencedEntity,ReferencedAttribute,ReferencingEntity,ReferencingAttribute,ReferencedEntityNavigationPropertyName,ReferencingEntityNavigationPropertyName)," +
        "ManyToManyRelationships($select=SchemaName,Entity1LogicalName,Entity2LogicalName,IntersectEntityName,Entity1NavigationPropertyName,Entity2NavigationPropertyName,Entity1IntersectAttribute,Entity2IntersectAttribute)," +
        "Keys($select=LogicalName,SchemaName,EntityLogicalName,KeyAttributes)";

    public static async Task<ExplorerTableChildren> ReadChildrenAsync(BackendConnections connections, EnvironmentProfile profile,
        string table, CancellationToken token)
    {
        ValidateLogicalName(table);
        var metadata = ReadAsync(connections, profile, table, token);
        var forms = ReadSummariesAsync(Forms, "forms", DataverseMetadataJson.Default.SummaryListExplorerForm);
        var views = ReadSummariesAsync(Views, "views", DataverseMetadataJson.Default.SummaryListExplorerView);
        await Task.WhenAll(metadata, forms, views);
        return new(await metadata, await forms, await views);

        async Task<T[]> ReadSummariesAsync<T>(string query, string kind, JsonTypeInfo<SummaryList<T>> type)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, DataverseWebApi.ApiRoot + query + $"'{table}'");
            using var response = await connections.SendAsync(profile, request, token, expectedPrincipal: null, readyToSend: null);
            if (!response.IsSuccessStatusCode)
                throw new ConnectionException($"Dataverse could not load {kind} for table '{table}' (HTTP {(int)response.StatusCode}).");

            await using var body = await response.Content.ReadAsStreamAsync(token);
            try
            {
                return (await JsonSerializer.DeserializeAsync(body, type, token))?.Value ?? throw new JsonException();
            }
            catch (JsonException)
            {
                throw new ConnectionException($"Dataverse returned invalid {kind} for table '{table}'.");
            }
        }
    }

    public static async Task<ExplorerTable[]> ListAsync(BackendConnections connections, EnvironmentProfile profile,
        string? table, Guid? solutionId, CancellationToken token)
    {
        if (table is not null) ValidateLogicalName(table);
        string query = TableList + (table is null ? "" : $"&$filter=LogicalName eq '{table}'");
        HashSet<Guid?>? memberIds = null;
        if (solutionId is { } id)
        {
            var members = await ListPagesAsync(connections, profile, SolutionTables + id.ToString("D"), "solution tables",
                DataverseMetadataJson.Default.PageOfSolutionComponent, token);
            memberIds = members.Select(member => member.ObjectId).Where(id => id.HasValue).ToHashSet();
            if (memberIds.Count == 0) return [];
        }

        var tables = await ListPagesAsync(connections, profile, query, "table list", DataverseMetadataJson.Default.PageOfTableSummary, token);
        return tables.Where(table => !string.IsNullOrWhiteSpace(table.LogicalName) &&
                (memberIds == null || memberIds.Contains(table.MetadataId)))
            .Select(table =>
            {
                token.ThrowIfCancellationRequested();
                return new ExplorerTable(table.MetadataId, table.LogicalName!, table.SchemaName, table.EntitySetName,
                    DisplayName(table.DisplayName, table.LogicalName!), LabelText(table.Description), table.TableType,
                    table.PrimaryIdAttribute, table.PrimaryNameAttribute, table.OwnershipType, table.ModifiedOn);
            })
            .OrderBy(table => table.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    internal static async Task<DataverseTableSuggestion[]> ListTableSuggestionsAsync(BackendConnections connections, EnvironmentProfile profile,
        CancellationToken token, bool includeDisplayNames = true)
    {
        const string fields = "LogicalName,TableType,IsActivity,EntitySetName,DataProviderId";
        var tables = await ListPagesAsync(connections, profile,
            "EntityDefinitions?$select=" + fields + (includeDisplayNames ? ",DisplayName" : ""), "table names",
            DataverseMetadataJson.Default.PageOfTableSummary, token);
        return tables.Where(table => !string.IsNullOrWhiteSpace(table.LogicalName))
            .Select(table => new DataverseTableSuggestion(table.LogicalName!, LabelText(table.DisplayName), table.TableType,
                table.IsActivity == true, table.EntitySetName, table.DataProviderId)).ToArray();
    }

    public static async Task<ExplorerSolution[]> ListSolutionsAsync(BackendConnections connections, EnvironmentProfile profile,
        CancellationToken token)
    {
        var solutions = await ListPagesAsync(connections, profile, SolutionList, "solutions",
            DataverseMetadataJson.Default.PageOfExplorerSolution, token);
        return solutions.OrderBy(solution => solution.FriendlyName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(solution => solution.UniqueName, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static async Task<List<T>> ListPagesAsync<T>(BackendConnections connections, EnvironmentProfile profile, string query,
        string description, JsonTypeInfo<Page<T>> type, CancellationToken token)
    {
        var results = new List<T>();
        string? path = DataverseWebApi.ApiRoot + query;
        while (path != null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
            using var response = await connections.SendAsync(profile, request, token, expectedPrincipal: null, readyToSend: null);
            if (!response.IsSuccessStatusCode)
                throw new ConnectionException($"Dataverse could not load {description} (HTTP {(int)response.StatusCode}).");

            await using var body = await response.Content.ReadAsStreamAsync(token);
            try
            {
                var page = await JsonSerializer.DeserializeAsync(body, type, token);
                results.AddRange(page?.Value ?? throw new JsonException());
                path = null;
                if (!string.IsNullOrEmpty(page!.NextLink))
                {
                    if (!Uri.TryCreate(profile.OrganizationUrl, page.NextLink, out var next) ||
                        next.GetLeftPart(UriPartial.Authority) != profile.OrganizationUrl.GetLeftPart(UriPartial.Authority) || next.Fragment.Length != 0)
                        throw new JsonException();
                    path = next.PathAndQuery;
                }
            }
            catch (JsonException)
            {
                throw new ConnectionException($"Dataverse returned invalid {description}.");
            }
        }
        return results;
    }

    public static async Task<ExplorerTableMetadata> ReadAsync(BackendConnections connections, EnvironmentProfile profile,
        string table, CancellationToken token, bool includeAttributeTypeName = false)
    {
        ValidateLogicalName(table);

        var typeNameField = includeAttributeTypeName ? ",AttributeTypeName,IsValidForRead" : "";
        var expansion = $"Attributes($select={ColumnFields}{typeNameField}),{RelationAndKeyExpansions}";
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(
            DataverseWebApi.ApiRoot + $"EntityDefinitions(LogicalName='{table}')?$select=LogicalName,DisplayName,TableType,Description,PrimaryIdAttribute,EntitySetName&$expand=" + expansion, UriKind.Relative));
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
            return new ExplorerColumn(column.LogicalName, column.SchemaName,
                DisplayName(column.DisplayName, column.LogicalName ?? "Column"),
                LabelText(column.Description), column.AttributeTypeName?.Value ?? column.AttributeType ?? "Unknown",
                column.IsPrimaryId, column.IsPrimaryName, column.IsCustomAttribute, column.ModifiedOn, column.AttributeOf,
                column.IsValidForRead);
        }).OrderBy(column => column.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray();

        var relations = (metadata.ManyToOneRelationships ?? []).Select(relation => ToRelation(relation, ExplorerRelationKind.ManyToOne))
            .Concat((metadata.OneToManyRelationships ?? []).Select(relation => ToRelation(relation, ExplorerRelationKind.OneToMany)))
            .Concat((metadata.ManyToManyRelationships ?? []).Select(relation => new ExplorerRelation(ExplorerRelationKind.ManyToMany,
                relation.SchemaName, relation.Entity1LogicalName, null, relation.Entity2LogicalName, null, relation.IntersectEntityName,
                relation.Entity1NavigationPropertyName, relation.Entity2NavigationPropertyName,
                relation.Entity1IntersectAttribute, relation.Entity2IntersectAttribute)))
            .OrderBy(relation => relation.Kind).ThenBy(relation => relation.SchemaName ?? "", StringComparer.OrdinalIgnoreCase).ToArray();

        var keys = (metadata.Keys ?? []).OrderBy(key => key.LogicalName ?? "", StringComparer.OrdinalIgnoreCase)
            .Select(key => new ExplorerKey(key.LogicalName, key.SchemaName,
                key.DisplayName?.UserLocalizedLabel?.Label ?? key.LogicalName ?? "Key", key.KeyAttributes)).ToArray();
        return new(columns, relations, keys, DisplayName(metadata.DisplayName, table), metadata.TableType,
            LabelText(metadata.Description), metadata.PrimaryIdAttribute, metadata.EntitySetName);
    }

    internal static async Task<IReadOnlyDictionary<string, string?>> ReadDateBehaviorsAsync(
        BackendConnections connections, EnvironmentProfile profile, string table, CancellationToken token)
    {
        ValidateLogicalName(table);
        var attributes = await ListPagesAsync(connections, profile,
            $"EntityDefinitions(LogicalName='{table}')/Attributes/Microsoft.Dynamics.CRM.DateTimeAttributeMetadata?$select=LogicalName,DateTimeBehavior",
            $"date and time metadata for '{table}'", DataverseMetadataJson.Default.PageOfDateAttribute, token);
        var behaviors = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var attribute in attributes)
            if (attribute.LogicalName is { } name) behaviors[name] = attribute.DateTimeBehavior?.Value;
        return behaviors;
    }

    internal static async Task<IReadOnlyDictionary<string, int?>> ReadStringLengthsAsync(
        BackendConnections connections, EnvironmentProfile profile, string table, CancellationToken token)
    {
        ValidateLogicalName(table);
        var attributes = await ListPagesAsync(connections, profile,
            $"EntityDefinitions(LogicalName='{table}')/Attributes/Microsoft.Dynamics.CRM.StringAttributeMetadata?$select=LogicalName,MaxLength",
            $"string metadata for '{table}'", DataverseMetadataJson.Default.PageOfStringAttribute, token);
        var lengths = new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase);
        foreach (var attribute in attributes)
            if (attribute.LogicalName is { } name) lengths[name] = attribute.MaxLength;
        return lengths;
    }

    private static ExplorerRelation ToRelation(Relationship relation, ExplorerRelationKind kind) =>
        new(kind, relation.SchemaName, relation.ReferencedEntity, relation.ReferencedAttribute,
            relation.ReferencingEntity, relation.ReferencingAttribute, null,
            relation.ReferencedEntityNavigationPropertyName, relation.ReferencingEntityNavigationPropertyName);

    private static string LabelText(Label? label) => label?.UserLocalizedLabel?.Label ??
        label?.LocalizedLabels?.FirstOrDefault(localized => !string.IsNullOrWhiteSpace(localized.Label))?.Label ?? "";

    private static string DisplayName(Label? label, string fallback)
    {
        var display = LabelText(label);
        return string.IsNullOrWhiteSpace(display) ? fallback : display;
    }

    private static void ValidateLogicalName(string table)
    {
        if (table.Length == 0 || table.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '_'))
            throw new ConnectionConfigurationException("Expected a Dataverse table logical name.");
    }

    internal sealed record Page<T>(T[]? Value, [property: JsonPropertyName("@odata.nextLink")] string? NextLink);
    internal sealed record SolutionComponent(Guid? ObjectId);
    internal sealed record SummaryList<T>(T[]? Value);
    internal sealed record TableSummary(Guid? MetadataId, string? LogicalName, string? SchemaName, string? EntitySetName,
        Label? DisplayName, Label? Description, string? TableType, string? PrimaryIdAttribute,
        string? PrimaryNameAttribute, string? OwnershipType, DateTime? ModifiedOn, bool? IsActivity = null, Guid? DataProviderId = null);
    internal sealed record TableMetadata(Column[]? Attributes, Relationship[]? ManyToOneRelationships,
        Relationship[]? OneToManyRelationships, ManyToManyRelationship[]? ManyToManyRelationships, Key[]? Keys,
        Label? DisplayName, string? TableType, Label? Description, string? PrimaryIdAttribute, string? EntitySetName);
    internal sealed record Column(string? LogicalName, string? SchemaName, string? AttributeType, TypeName? AttributeTypeName,
        Label? DisplayName, Label? Description, bool? IsPrimaryId, bool? IsPrimaryName, bool? IsCustomAttribute,
        DateTime? ModifiedOn, string? AttributeOf, bool? IsValidForRead);
    internal sealed record TypeName(string? Value);
    internal sealed record DateAttribute(string? LogicalName, TypeName? DateTimeBehavior);
    internal sealed record StringAttribute(string? LogicalName, int? MaxLength);
    internal sealed record Label(LocalizedLabel? UserLocalizedLabel, LocalizedLabel[]? LocalizedLabels);
    internal sealed record LocalizedLabel(string? Label);
    internal sealed record Relationship(string? SchemaName, string? ReferencedEntity, string? ReferencedAttribute,
        string? ReferencingEntity, string? ReferencingAttribute, string? ReferencedEntityNavigationPropertyName,
        string? ReferencingEntityNavigationPropertyName);
    internal sealed record ManyToManyRelationship(string? SchemaName, string? Entity1LogicalName, string? Entity2LogicalName,
        string? IntersectEntityName, string? Entity1NavigationPropertyName, string? Entity2NavigationPropertyName,
        string? Entity1IntersectAttribute, string? Entity2IntersectAttribute);
    internal sealed record Key(string? LogicalName, string? SchemaName, Label? DisplayName, string[]? KeyAttributes);
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ExplorerTableMetadataReader.TableMetadata))]
[JsonSerializable(typeof(ExplorerTableMetadataReader.Page<ExplorerTableMetadataReader.DateAttribute>), TypeInfoPropertyName = "PageOfDateAttribute")]
[JsonSerializable(typeof(ExplorerTableMetadataReader.Page<ExplorerTableMetadataReader.StringAttribute>), TypeInfoPropertyName = "PageOfStringAttribute")]
[JsonSerializable(typeof(ExplorerTableMetadataReader.Page<ExplorerTableMetadataReader.TableSummary>), TypeInfoPropertyName = "PageOfTableSummary")]
[JsonSerializable(typeof(ExplorerTableMetadataReader.Page<ExplorerTableMetadataReader.SolutionComponent>), TypeInfoPropertyName = "PageOfSolutionComponent")]
[JsonSerializable(typeof(ExplorerTableMetadataReader.Page<ExplorerSolution>), TypeInfoPropertyName = "PageOfExplorerSolution")]
[JsonSerializable(typeof(ExplorerTableMetadataReader.SummaryList<ExplorerForm>))]
[JsonSerializable(typeof(ExplorerTableMetadataReader.SummaryList<ExplorerView>))]
internal sealed partial class DataverseMetadataJson : JsonSerializerContext;
