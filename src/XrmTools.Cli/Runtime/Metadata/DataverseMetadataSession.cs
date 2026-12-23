namespace XrmTools.Runtime.Metadata;

using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using XrmTools.Connections;
using XrmTools.Environments;

internal sealed partial class DataverseMetadataSession(
    EnvironmentProfile profile, IDataverseRequestSender sender, CancellationToken lifetime) :
    IDataverseMetadataSession, IDataverseODataMetadataSession
{
    public async Task<DataverseODataSchema> GetODataSchemaAsync()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(DataverseWebApi.ApiRoot + "$metadata", UriKind.Relative));
        request.Headers.Accept.ParseAdd("application/xml");
        using var response = await SendAsync(request).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(lifetime).ConfigureAwait(false);
        return await DataverseODataSchema.ReadAsync(body, lifetime).ConfigureAwait(false);
    }

    public async Task<DataverseAlternateKeys> GetAlternateKeysAsync()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            new Uri(DataverseWebApi.ApiRoot + DataverseAlternateKeys.MetadataQuery, UriKind.Relative));
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendAsync(request).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(lifetime).ConfigureAwait(false);
        return await DataverseAlternateKeys.ReadAsync(body, lifetime).ConfigureAwait(false);
    }

    public async Task<DataverseColumnDetails> GetColumnDetailsAsync(string table, string column)
    {
        ValidateLogicalName(table);
        ValidateLogicalName(column);
        string path = $"EntityDefinitions(LogicalName='{Escape(table)}')/Attributes(LogicalName='{Escape(column)}')" +
            DataverseColumnDetails.Select;
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(DataverseWebApi.ApiRoot + path, UriKind.Relative));
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendAsync(request).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(lifetime).ConfigureAwait(false);
        return await DataverseColumnDetails.ReadAsync(body, lifetime).ConfigureAwait(false);
    }

    private const string TableFields = "LogicalName,DisplayName,TableType,Description,PrimaryIdAttribute,EntitySetName";
    private const string ExplorerColumnFields =
        "LogicalName,SchemaName,AttributeType,AttributeOf,DisplayName,Description,IsPrimaryId,IsPrimaryName,IsCustomAttribute,ModifiedOn";
    private const string SqlColumnFields = "LogicalName,AttributeType,AttributeTypeName,AttributeOf,IsValidForRead";
    private const string SqlEditorTableFields = "DisplayName,TableType,Description,PrimaryIdAttribute";
    private const string SqlEditorColumnFields =
        "LogicalName,AttributeType,AttributeTypeName,AttributeOf,DisplayName,Description,IsValidForRead";
    private const string FetchXmlTableFields = "DisplayName,TableType,Description,PrimaryIdAttribute";
    private const string FetchXmlColumnFields = "LogicalName,AttributeType,AttributeTypeName,DisplayName,Description";
    private const string ExplorerRelationshipFields =
        "SchemaName,ReferencedEntity,ReferencedAttribute,ReferencingEntity,ReferencingAttribute,ReferencedEntityNavigationPropertyName,ReferencingEntityNavigationPropertyName";
    private const string FetchXmlRelationshipFields =
        "SchemaName,ReferencedEntity,ReferencedAttribute,ReferencingEntity,ReferencingAttribute";
    private const string FetchXmlManyToManyFields =
        "SchemaName,Entity1LogicalName,Entity2LogicalName,IntersectEntityName,Entity1IntersectAttribute,Entity2IntersectAttribute";
    private const string SqlRelationshipFields = "ReferencedEntity,ReferencedAttribute,ReferencingEntity,ReferencingAttribute";
    private const string SqlEditorRelationshipFields =
        "SchemaName,ReferencedEntity,ReferencedAttribute,ReferencingEntity,ReferencingAttribute";
    private const string ExplorerManyToManyFields =
        "SchemaName,Entity1LogicalName,Entity2LogicalName,IntersectEntityName,Entity1NavigationPropertyName,Entity2NavigationPropertyName,Entity1IntersectAttribute,Entity2IntersectAttribute";
    private const string ExplorerKeyFields = "LogicalName,SchemaName,EntityLogicalName,KeyAttributes";

    private ConcurrentDictionary<MetadataKey, Lazy<Task<ExplorerTableMetadata>>>? tables;
    private ConcurrentDictionary<MetadataKey, Lazy<Task<IReadOnlyDictionary<string, string?>>>>? dateBehaviors;
    private ConcurrentDictionary<MetadataKey, Lazy<Task<IReadOnlyDictionary<string, int?>>>>? stringLengths;
    private ConcurrentDictionary<MetadataKey, Lazy<Task<IReadOnlyList<DataverseChoiceOption>>>>? choices;
    private readonly SemaphoreSlim principalGate = new(1, 1);
    private string? principal;
    private int principalResolved;

    public async Task<DataverseTableCatalogItem[]> GetTableCatalogAsync(bool includeDisplayNames = true)
    {
        const string fields = "LogicalName,TableType,IsActivity,EntitySetName,DataProviderId";
        string select = includeDisplayNames ? fields + ",DisplayName" : fields;
        var tables = await ReadPagesAsync(DataverseWebApi.ApiRoot + "EntityDefinitions?$select=" + select,
            "table names", DataverseMetadataJson.Default.PageOfTableCatalog).ConfigureAwait(false);
        return tables.Where(table => !string.IsNullOrWhiteSpace(table.LogicalName))
            .Select(table => new DataverseTableCatalogItem(table.LogicalName!, LabelText(table.DisplayName),
                table.TableType, table.IsActivity == true, table.EntitySetName, table.DataProviderId))
            .ToArray();
    }

    public Task<ExplorerTableMetadata> GetTableAsync(string logicalName, DataverseTableProjection projection)
    {
        ValidateLogicalName(logicalName);
        ArgumentNullException.ThrowIfNull(projection);
        return GetOrLoadAsync(GetCache(ref tables), new(logicalName, projection.CacheKey), () => ReadTableAsync(logicalName, projection));
    }

    public Task<IReadOnlyDictionary<string, string?>> GetDateTimeBehaviorsAsync(
        string logicalName, IReadOnlyCollection<string>? attributeNames = null)
    {
        ValidateLogicalName(logicalName);
        var names = DataverseTableProjection.Normalize(attributeNames);
        if (names is { Length: 0 }) return Task.FromResult<IReadOnlyDictionary<string, string?>>(EmptyDateBehaviors);
        return GetOrLoadAsync(GetCache(ref dateBehaviors), new(logicalName, "date:" + SelectionKey(names)),
            () => ReadDateTimeBehaviorsAsync(logicalName, names));
    }

    public Task<IReadOnlyDictionary<string, int?>> GetStringMaxLengthsAsync(
        string logicalName, IReadOnlyCollection<string>? attributeNames = null)
    {
        ValidateLogicalName(logicalName);
        var names = DataverseTableProjection.Normalize(attributeNames);
        if (names is { Length: 0 }) return Task.FromResult<IReadOnlyDictionary<string, int?>>(EmptyStringLengths);
        return GetOrLoadAsync(GetCache(ref stringLengths), new(logicalName, "string:" + SelectionKey(names)),
            () => ReadStringMaxLengthsAsync(logicalName, names));
    }

    public Task<IReadOnlyList<DataverseChoiceOption>> GetChoiceOptionsAsync(string table, string column, string metadataType)
    {
        ValidateLogicalName(table);
        ValidateLogicalName(column);
        if (metadataType.Length == 0 || !metadataType.All(character => char.IsAsciiLetterOrDigit(character) || character == '_'))
            throw new ConnectionConfigurationException("Expected a Dataverse attribute metadata type.");
        return GetOrLoadAsync(GetCache(ref choices), new(table, $"choice:{column}\0{metadataType}"),
            () => ReadChoiceOptionsAsync(table, column, metadataType));
    }

    public async Task<IReadOnlyList<DataverseChoiceOption>> GetChoiceOptionsForColumnAsync(string table, string column)
    {
        ValidateLogicalName(table);
        ValidateLogicalName(column);
        string path = $"EntityDefinitions(LogicalName='{Escape(table)}')/Attributes(LogicalName='{Escape(column)}')?$select=AttributeType";
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(DataverseWebApi.ApiRoot + path, UriKind.Relative));
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendAsync(request).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(lifetime).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(body, cancellationToken: lifetime).ConfigureAwait(false);
        string? attributeType = StringProperty(document.RootElement, "AttributeType");
        string? metadataType = DataverseChoiceMetadata.MetadataTypeForColumn(attributeType);
        return metadataType is null ? [] : await GetChoiceOptionsAsync(table, column, metadataType).ConfigureAwait(false);
    }

    internal static async Task<DataverseChoiceOption[]> ReadChoiceOptionsAsync(Stream stream, CancellationToken token)
    {
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
        var root = document.RootElement;
        var values = new Dictionary<int, DataverseChoiceOption>();
        AddOptions(Property(root, "OptionSet"));
        AddOptions(Property(root, "GlobalOptionSet"));
        return values.Count == 0 ? [] : [.. values.Values];

        void AddOptions(JsonElement set)
        {
            var options = Property(set, "Options");
            if (options.ValueKind != JsonValueKind.Array) return;
            foreach (var option in options.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                var number = Property(option, "Value");
                if (number.ValueKind != JsonValueKind.Number || !number.TryGetInt32(out int value)) continue;
                string text = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var label = Property(option, "Label");
                string? valueLabel = StringProperty(Property(label, "UserLocalizedLabel"), "Label");
                if (string.IsNullOrEmpty(valueLabel) &&
                    Property(label, "LocalizedLabels") is { ValueKind: JsonValueKind.Array } localized && localized.GetArrayLength() > 0)
                    valueLabel = StringProperty(localized[0], "Label");
                values.TryAdd(value, new(value, string.IsNullOrEmpty(valueLabel) ? text : valueLabel));
            }
        }
    }

    private async Task<ExplorerTableMetadata> ReadTableAsync(string logicalName, DataverseTableProjection projection)
    {
        var expansions = new List<string>(4);
        if (projection.AttributeNames is null || projection.AttributeNames.Length != 0)
        {
            var fields = projection.IsSql ? SqlColumnFields : projection.IsSqlEditor ? SqlEditorColumnFields :
                projection.IsFetchXml ? FetchXmlColumnFields : ExplorerColumnFields +
                (projection.IncludeAttributeTypeName ? ",AttributeTypeName,IsValidForRead" : "");
            var attributes = new StringBuilder("Attributes($select=").Append(fields);
            if (projection.AttributeNames is { } names)
                attributes.Append(";$filter=").Append(BuildAttributeFilter(names));
            expansions.Add(attributes.Append(')').ToString());
        }

        if (projection.IncludeRelationships)
        {
            if (projection.IsSql || projection.IsSqlEditor)
            {
                var fields = projection.IsSqlEditor ? SqlEditorRelationshipFields : SqlRelationshipFields;
                expansions.Add($"ManyToOneRelationships($select={fields})");
                expansions.Add($"OneToManyRelationships($select={fields})");
            }
            else if (projection.IsFetchXml)
            {
                expansions.Add($"ManyToOneRelationships($select={FetchXmlRelationshipFields})");
                expansions.Add($"OneToManyRelationships($select={FetchXmlRelationshipFields})");
                expansions.Add($"ManyToManyRelationships($select={FetchXmlManyToManyFields})");
            }
            else
            {
                expansions.Add($"ManyToOneRelationships($select={ExplorerRelationshipFields})");
                expansions.Add($"OneToManyRelationships($select={ExplorerRelationshipFields})");
                expansions.Add($"ManyToManyRelationships($select={ExplorerManyToManyFields})");
                expansions.Add($"Keys($select={ExplorerKeyFields})");
            }
        }

        string select = projection.IsSql ? "PrimaryIdAttribute,EntitySetName" :
            projection.IsSqlEditor ? SqlEditorTableFields : projection.IsFetchXml ? FetchXmlTableFields : TableFields;
        string query = $"EntityDefinitions(LogicalName='{logicalName}')?$select={select}";
        if (expansions.Count != 0) query += "&$expand=" + string.Join(',', expansions);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(DataverseWebApi.ApiRoot + query, UriKind.Relative));
        using var response = await SendAsync(request).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new ConnectionException($"Dataverse could not load metadata for table '{logicalName}' (HTTP {(int)response.StatusCode}).");

        await using var body = await response.Content.ReadAsStreamAsync(lifetime).ConfigureAwait(false);
        TableMetadata metadata;
        try
        {
            metadata = await JsonSerializer.DeserializeAsync(body, DataverseMetadataJson.Default.TableMetadata, lifetime)
                .ConfigureAwait(false) ?? throw new JsonException();
        }
        catch (JsonException)
        {
            throw new ConnectionException($"Dataverse returned invalid metadata for table '{logicalName}'.");
        }
        lifetime.ThrowIfCancellationRequested();

        var columns = (metadata.Attributes ?? []).Select(column =>
        {
            string name = column.LogicalName ?? "Column";
            return new ExplorerColumn(column.LogicalName, column.SchemaName, DisplayName(column.DisplayName, name),
                LabelText(column.Description), column.AttributeTypeName?.Value ?? column.AttributeType ?? "Unknown",
                column.IsPrimaryId, column.IsPrimaryName, column.IsCustomAttribute, column.ModifiedOn, column.AttributeOf,
                column.IsValidForRead);
        }).OrderBy(column => column.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray();

        var relations = (metadata.ManyToOneRelationships ?? [])
            .Select(relation => ToRelation(relation, ExplorerRelationKind.ManyToOne))
            .Concat((metadata.OneToManyRelationships ?? []).Select(relation => ToRelation(relation, ExplorerRelationKind.OneToMany)));
        ExplorerRelation[] relationArray;
        if (projection.IsSql || projection.IsSqlEditor)
            relationArray = projection.IncludeRelationships
                ? relations.ToArray()
                : [];
        else
            relationArray = relations
                .Concat((metadata.ManyToManyRelationships ?? []).Select(relation => new ExplorerRelation(
                    ExplorerRelationKind.ManyToMany, relation.SchemaName, relation.Entity1LogicalName, null,
                    relation.Entity2LogicalName, null, relation.IntersectEntityName, relation.Entity1NavigationPropertyName,
                    relation.Entity2NavigationPropertyName, relation.Entity1IntersectAttribute, relation.Entity2IntersectAttribute)))
                .OrderBy(relation => relation.Kind)
                .ThenBy(relation => relation.SchemaName ?? "", StringComparer.OrdinalIgnoreCase)
                .ToArray();

        var keys = projection.IsSql || projection.IsSqlEditor || projection.IsFetchXml ? [] : (metadata.Keys ?? [])
            .OrderBy(key => key.LogicalName ?? "", StringComparer.OrdinalIgnoreCase)
            .Select(key => new ExplorerKey(key.LogicalName, key.SchemaName,
                key.DisplayName?.UserLocalizedLabel?.Label ?? key.LogicalName ?? "Key", key.KeyAttributes)).ToArray();
        return new(columns, relationArray, keys, DisplayName(metadata.DisplayName, logicalName), metadata.TableType,
            LabelText(metadata.Description), metadata.PrimaryIdAttribute, metadata.EntitySetName);
    }

    private async Task<IReadOnlyDictionary<string, string?>> ReadDateTimeBehaviorsAsync(string table, string[]? names)
    {
        const string endpoint = "DateTimeAttributeMetadata?$select=LogicalName,DateTimeBehavior";
        var attributes = await ReadAttributePagesAsync(table, endpoint, "date and time metadata", names,
            DataverseMetadataJson.Default.PageOfDateAttribute).ConfigureAwait(false);
        var result = new Dictionary<string, string?>(attributes.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var attribute in attributes)
            if (attribute.LogicalName is { } name) result[name] = attribute.DateTimeBehavior?.Value;
        return result;
    }

    private async Task<IReadOnlyDictionary<string, int?>> ReadStringMaxLengthsAsync(string table, string[]? names)
    {
        const string endpoint = "StringAttributeMetadata?$select=LogicalName,MaxLength";
        var attributes = await ReadAttributePagesAsync(table, endpoint, "string metadata", names,
            DataverseMetadataJson.Default.PageOfStringAttribute).ConfigureAwait(false);
        var result = new Dictionary<string, int?>(attributes.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var attribute in attributes)
            if (attribute.LogicalName is { } name) result[name] = attribute.MaxLength;
        return result;
    }

    private async Task<List<T>> ReadAttributePagesAsync<T>(string table, string endpoint, string description, string[]? names,
        JsonTypeInfo<Page<T>> type)
    {
        string path = DataverseWebApi.ApiRoot + $"EntityDefinitions(LogicalName='{table}')/Attributes/Microsoft.Dynamics.CRM.{endpoint}";
        if (names is { Length: > 0 }) path += "&$filter=" + BuildAttributeFilter(names);
        return await ReadPagesAsync(path, description, type, table).ConfigureAwait(false);
    }

    private async Task<List<T>> ReadPagesAsync<T>(string path, string description, JsonTypeInfo<Page<T>> type,
        string? table = null)
    {
        var results = new List<T>();
        string? nextPath = path;
        while (nextPath is not null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(nextPath, UriKind.Relative));
            using var response = await SendAsync(request).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new ConnectionException($"Dataverse could not load {description}" +
                    (table is null ? "" : $" for '{table}'") + $" (HTTP {(int)response.StatusCode}).");

            await using var body = await response.Content.ReadAsStreamAsync(lifetime).ConfigureAwait(false);
            try
            {
                var page = await JsonSerializer.DeserializeAsync(body, type, lifetime).ConfigureAwait(false)
                    ?? throw new JsonException();
                results.AddRange(page.Value ?? throw new JsonException());
                nextPath = null;
                if (!string.IsNullOrEmpty(page.NextLink))
                {
                    if (!Uri.TryCreate(profile.OrganizationUrl, page.NextLink, out var next) ||
                        next.GetLeftPart(UriPartial.Authority) != profile.OrganizationUrl.GetLeftPart(UriPartial.Authority) ||
                        next.Fragment.Length != 0)
                        throw new JsonException();
                    nextPath = next.PathAndQuery;
                }
            }
            catch (JsonException)
            {
                throw new ConnectionException($"Dataverse returned invalid {description}" +
                    (table is null ? "." : $" for '{table}'."));
            }
        }
        return results;
    }

    private async Task<IReadOnlyList<DataverseChoiceOption>> ReadChoiceOptionsAsync(string table, string column, string metadataType)
    {
        string path = $"EntityDefinitions(LogicalName='{Escape(table)}')/Attributes(LogicalName='{Escape(column)}')" +
            $"/Microsoft.Dynamics.CRM.{metadataType}?$select=LogicalName&$expand=OptionSet($select=Options),GlobalOptionSet($select=Options)";
        using var request = new HttpRequestMessage(HttpMethod.Get, DataverseWebApi.ApiRoot + path);
        using var response = await SendAsync(request).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(lifetime).ConfigureAwait(false);
        return await ReadChoiceOptionsAsync(body, lifetime).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
    {
        var expectedPrincipal = await GetPrincipalAsync().ConfigureAwait(false);
        return await sender.SendAsync(profile, request, lifetime, expectedPrincipal, readyToSend: null).ConfigureAwait(false);
    }

    private async Task<string?> GetPrincipalAsync()
    {
        if (Volatile.Read(ref principalResolved) != 0) return principal;
        await principalGate.WaitAsync(lifetime).ConfigureAwait(false);
        try
        {
            if (principalResolved == 0)
            {
                var lease = await sender.GetTokenLeaseAsync(profile, lifetime).ConfigureAwait(false);
                principal = lease.Principal;
                Volatile.Write(ref principalResolved, 1);
            }
            return principal;
        }
        finally
        {
            principalGate.Release();
        }
    }

    private Task<T> GetOrLoadAsync<TKey, T>(ConcurrentDictionary<TKey, Lazy<Task<T>>> cache, TKey key, Func<Task<T>> load)
        where TKey : notnull
    {
        if (lifetime.IsCancellationRequested) return Task.FromCanceled<T>(lifetime);
        if (!cache.TryGetValue(key, out var lazy))
            lazy = cache.GetOrAdd(key, new Lazy<Task<T>>(load, LazyThreadSafetyMode.ExecutionAndPublication));

        Task<T> task;
        try
        {
            task = lazy.Value;
        }
        catch (Exception exception)
        {
            ((ICollection<KeyValuePair<TKey, Lazy<Task<T>>>>)cache).Remove(new(key, lazy));
            return Task.FromException<T>(exception);
        }

        return task.IsCompletedSuccessfully ? task : AwaitAndRemoveFailedAsync(cache, key, lazy, task);
    }

    private static async Task<T> AwaitAndRemoveFailedAsync<TKey, T>(
        ConcurrentDictionary<TKey, Lazy<Task<T>>> cache,
        TKey key,
        Lazy<Task<T>> lazy,
        Task<T> task)
        where TKey : notnull
    {
        try
        {
            return await task.ConfigureAwait(false);
        }
        catch
        {
            ((ICollection<KeyValuePair<TKey, Lazy<Task<T>>>>)cache).Remove(new(key, lazy));
            throw;
        }
    }

    private static ConcurrentDictionary<MetadataKey, Lazy<Task<T>>> GetCache<T>(
        ref ConcurrentDictionary<MetadataKey, Lazy<Task<T>>>? cache)
    {
        var existing = Volatile.Read(ref cache);
        if (existing is not null) return existing;
        var created = new ConcurrentDictionary<MetadataKey, Lazy<Task<T>>>(MetadataKeyComparer.Instance);
        return Interlocked.CompareExchange(ref cache, created, null) ?? created;
    }

    private static string BuildAttributeFilter(string[] names)
    {
        var filter = new StringBuilder();
        foreach (var name in names)
        {
            ValidateLogicalName(name);
            if (filter.Length != 0) filter.Append(" or ");
            filter.Append("LogicalName eq '").Append(name.Replace("'", "''", StringComparison.Ordinal)).Append('\'');
        }
        return filter.ToString();
    }

    private static string SelectionKey(string[]? names) => names is null ? "*" : string.Join('\0', names);

    private static string Escape(string identifier) =>
        Uri.EscapeDataString(identifier.Replace("'", "''", StringComparison.Ordinal));

    private static string LabelText(Label? label) => label?.UserLocalizedLabel?.Label ??
        label?.LocalizedLabels?.FirstOrDefault(localized => !string.IsNullOrWhiteSpace(localized.Label))?.Label ?? "";

    private static string DisplayName(Label? label, string fallback)
    {
        var display = LabelText(label);
        return string.IsNullOrWhiteSpace(display) ? fallback : display;
    }

    private static ExplorerRelation ToRelation(Relationship relation, ExplorerRelationKind kind) =>
        new(kind, relation.SchemaName, relation.ReferencedEntity, relation.ReferencedAttribute,
            relation.ReferencingEntity, relation.ReferencingAttribute, null,
            relation.ReferencedEntityNavigationPropertyName, relation.ReferencingEntityNavigationPropertyName);

    private static void ValidateLogicalName(string logicalName)
    {
        if (logicalName.Length == 0 || logicalName.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '_'))
            throw new ConnectionConfigurationException("Expected a Dataverse logical name.");
    }

    private static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    private static string? StringProperty(JsonElement element, string name) =>
        Property(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static readonly IReadOnlyDictionary<string, string?> EmptyDateBehaviors =
        new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
    private static readonly IReadOnlyDictionary<string, int?> EmptyStringLengths =
        new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase);

    private readonly record struct MetadataKey(string Table, string Projection);
    private sealed class MetadataKeyComparer : IEqualityComparer<MetadataKey>
    {
        public static MetadataKeyComparer Instance { get; } = new();
        public bool Equals(MetadataKey left, MetadataKey right) =>
            StringComparer.OrdinalIgnoreCase.Equals(left.Table, right.Table) &&
            StringComparer.OrdinalIgnoreCase.Equals(left.Projection, right.Projection);
        public int GetHashCode(MetadataKey key) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(key.Table),
                StringComparer.OrdinalIgnoreCase.GetHashCode(key.Projection));
    }

    private sealed record TableMetadata(Column[]? Attributes, Relationship[]? ManyToOneRelationships,
        Relationship[]? OneToManyRelationships, ManyToManyRelationship[]? ManyToManyRelationships, Key[]? Keys,
        Label? DisplayName, string? TableType, Label? Description, string? PrimaryIdAttribute, string? EntitySetName);
    private sealed record TableCatalogEntry(string? LogicalName, Label? DisplayName, string? TableType,
        bool? IsActivity, string? EntitySetName, Guid? DataProviderId);
    private sealed record Page<T>(T[]? Value, [property: JsonPropertyName("@odata.nextLink")] string? NextLink);
    private sealed record Column(string? LogicalName, string? SchemaName, string? AttributeType, TypeName? AttributeTypeName,
        Label? DisplayName, Label? Description, bool? IsPrimaryId, bool? IsPrimaryName, bool? IsCustomAttribute,
        DateTime? ModifiedOn, string? AttributeOf, bool? IsValidForRead);
    private sealed record TypeName(string? Value);
    private sealed record DateAttribute(string? LogicalName, TypeName? DateTimeBehavior);
    private sealed record StringAttribute(string? LogicalName, int? MaxLength);
    private sealed record Label(LocalizedLabel? UserLocalizedLabel, LocalizedLabel[]? LocalizedLabels);
    private sealed record LocalizedLabel(string? Label);
    private sealed record Relationship(string? SchemaName, string? ReferencedEntity, string? ReferencedAttribute,
        string? ReferencingEntity, string? ReferencingAttribute, string? ReferencedEntityNavigationPropertyName,
        string? ReferencingEntityNavigationPropertyName);
    private sealed record ManyToManyRelationship(string? SchemaName, string? Entity1LogicalName, string? Entity2LogicalName,
        string? IntersectEntityName, string? Entity1NavigationPropertyName, string? Entity2NavigationPropertyName,
        string? Entity1IntersectAttribute, string? Entity2IntersectAttribute);
    private sealed record Key(string? LogicalName, string? SchemaName, Label? DisplayName, string[]? KeyAttributes);

    [JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
    [JsonSerializable(typeof(TableMetadata))]
    [JsonSerializable(typeof(Page<TableCatalogEntry>), TypeInfoPropertyName = "PageOfTableCatalog")]
    [JsonSerializable(typeof(Page<DateAttribute>), TypeInfoPropertyName = "PageOfDateAttribute")]
    [JsonSerializable(typeof(Page<StringAttribute>), TypeInfoPropertyName = "PageOfStringAttribute")]
    private sealed partial class DataverseMetadataJson : JsonSerializerContext;
}
