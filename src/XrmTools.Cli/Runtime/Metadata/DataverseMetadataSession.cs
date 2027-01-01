namespace XrmTools.Runtime.Metadata;

using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using XrmTools.Connections;
using XrmTools.Environments;

internal sealed partial class DataverseMetadataSession(
    EnvironmentProfile profile, IDataverseRequestSender sender, CancellationToken lifetime,
    AuthenticationRevision? revision = null) :
    IDataverseMetadataSession
{
    private readonly long expectedRevision = CaptureRevision(revision);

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
        CheckRevision();
        ValidateLogicalName(table);
        ValidateLogicalName(column);
        string path = $"EntityDefinitions(LogicalName='{Escape(table)}')/Attributes(LogicalName='{Escape(column)}')" +
            DataverseColumnDetailsReader.Select;
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(DataverseWebApi.ApiRoot + path, UriKind.Relative));
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendAsync(request).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(lifetime).ConfigureAwait(false);
        var result = await DataverseColumnDetailsReader.ReadAsync(body, lifetime).ConfigureAwait(false);
        CheckRevision();
        return result;
    }

    private static readonly string[] TableFieldNames =
        ["LogicalName", "DisplayName", "TableType", "Description", "PrimaryIdAttribute", "EntitySetName",
            "SchemaName", "PrimaryNameAttribute", "LogicalCollectionName"];
    private static readonly string[] AttributeFieldNames =
        ["LogicalName", "SchemaName", "AttributeType", "AttributeTypeName", "AttributeOf", "DisplayName",
            "Description", "IsPrimaryId", "IsPrimaryName", "IsCustomAttribute", "ModifiedOn", "IsValidForRead",
            "IsValidForCreate", "IsValidForUpdate", "IsLogical", "RequiredLevel", "MaxLength", "Targets",
            "AutoNumberFormat", "IsEntityReferenceStored", "OptionSet"];
    private static readonly string[] RelationshipFieldNames =
        ["SchemaName", "ReferencedEntity", "ReferencedAttribute", "ReferencingEntity", "ReferencingAttribute",
            "ReferencedEntityNavigationPropertyName", "ReferencingEntityNavigationPropertyName"];
    private static readonly string[] ManyToManyFieldNames =
        ["SchemaName", "Entity1LogicalName", "Entity2LogicalName", "IntersectEntityName",
            "Entity1NavigationPropertyName", "Entity2NavigationPropertyName", "Entity1IntersectAttribute", "Entity2IntersectAttribute"];
    private static readonly string[] KeyFieldNames =
        ["LogicalName", "SchemaName", "EntityLogicalName", "KeyAttributes", "DisplayName"];
    private const DataverseAttributeFields BaseAttributeFields =
        DataverseAttributeFields.LogicalName | DataverseAttributeFields.SchemaName |
        DataverseAttributeFields.AttributeType | DataverseAttributeFields.AttributeTypeName |
        DataverseAttributeFields.AttributeOf | DataverseAttributeFields.DisplayName |
        DataverseAttributeFields.Description | DataverseAttributeFields.IsPrimaryId |
        DataverseAttributeFields.IsPrimaryName | DataverseAttributeFields.IsCustomAttribute |
        DataverseAttributeFields.ModifiedOn | DataverseAttributeFields.IsValidForRead |
        DataverseAttributeFields.IsValidForCreate | DataverseAttributeFields.IsValidForUpdate |
        DataverseAttributeFields.IsLogical | DataverseAttributeFields.RequiredLevel;

    private ConcurrentDictionary<TableMetadataKey, Lazy<Task<DataverseTableMetadata>>>? tables;
    private ConcurrentDictionary<MetadataKey, Lazy<Task<IReadOnlyDictionary<string, string?>>>>? dateBehaviors;
    private ConcurrentDictionary<MetadataKey, Lazy<Task<IReadOnlyDictionary<string, int?>>>>? stringLengths;
    private ConcurrentDictionary<MetadataKey, Lazy<Task<IReadOnlyList<DataverseChoiceOption>>>>? choices;
    private readonly SemaphoreSlim principalGate = new(1, 1);
    private readonly AsyncLocal<DataverseRequestConcurrencyScope?> requestConcurrencyScope = new();
    private string? principal;
    private int principalResolved;

    internal IDisposable BeginRequestConcurrencyScope(int maximumConcurrency, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumConcurrency);
        var previous = requestConcurrencyScope.Value;
        var current = previous ?? new DataverseRequestConcurrencyScope(maximumConcurrency, cancellationToken);
        requestConcurrencyScope.Value = current;
        return new RequestConcurrencyScopeLease(this, previous, current, previous is null);
    }

    public async Task<DataverseTableCatalogItem[]> GetTableCatalogAsync(bool includeDisplayNames = true)
    {
        CheckRevision();
        const string fields = "LogicalName,TableType,IsActivity,EntitySetName,DataProviderId";
        string select = includeDisplayNames ? fields + ",DisplayName" : fields;
        var tables = await ReadPagesAsync(DataverseWebApi.ApiRoot + "EntityDefinitions?$select=" + select,
            "table names", DataverseMetadataJson.Default.PageOfTableCatalog).ConfigureAwait(false);
        var result = tables.Where(table => !string.IsNullOrWhiteSpace(table.LogicalName))
            .Select(table => new DataverseTableCatalogItem(table.LogicalName!, LabelText(table.DisplayName),
                table.TableType, table.IsActivity == true, table.EntitySetName, table.DataProviderId))
            .ToArray();
        CheckRevision();
        return result;
    }

    public Task<DataverseTableMetadata> GetTableAsync(string logicalName, DataverseTableProjection projection)
    {
        if (lifetime.IsCancellationRequested) return Task.FromCanceled<DataverseTableMetadata>(lifetime);
        CheckRevision();
        ValidateLogicalName(logicalName);
        ArgumentNullException.ThrowIfNull(projection);
        return GetOrLoadAsync(GetTableCache(), new(logicalName, projection), () => ReadTableAsync(logicalName, projection));
    }

    public Task<IReadOnlyDictionary<string, string?>> GetDateTimeBehaviorsAsync(
        string logicalName, IReadOnlyCollection<string>? attributeNames = null)
    {
        if (lifetime.IsCancellationRequested) return Task.FromCanceled<IReadOnlyDictionary<string, string?>>(lifetime);
        CheckRevision();
        ValidateLogicalName(logicalName);
        var names = DataverseTableProjection.Normalize(attributeNames);
        if (names is { Length: 0 }) return Task.FromResult<IReadOnlyDictionary<string, string?>>(EmptyDateBehaviors);
        return GetOrLoadAsync(GetCache(ref dateBehaviors), new(logicalName, "date:" + SelectionKey(names)),
            () => ReadDateTimeBehaviorsAsync(logicalName, names));
    }

    public Task<IReadOnlyDictionary<string, int?>> GetStringMaxLengthsAsync(
        string logicalName, IReadOnlyCollection<string>? attributeNames = null)
    {
        if (lifetime.IsCancellationRequested) return Task.FromCanceled<IReadOnlyDictionary<string, int?>>(lifetime);
        CheckRevision();
        ValidateLogicalName(logicalName);
        var names = DataverseTableProjection.Normalize(attributeNames);
        if (names is { Length: 0 }) return Task.FromResult<IReadOnlyDictionary<string, int?>>(EmptyStringLengths);
        return GetOrLoadAsync(GetCache(ref stringLengths), new(logicalName, "string:" + SelectionKey(names)),
            () => ReadStringMaxLengthsAsync(logicalName, names));
    }

    public Task<IReadOnlyList<DataverseChoiceOption>> GetChoiceOptionsAsync(string table, string column, DataverseChoiceKind kind) =>
        GetChoiceOptionsCoreAsync(table, column, kind switch
        {
            DataverseChoiceKind.Picklist => "PicklistAttributeMetadata",
            DataverseChoiceKind.State => "StateAttributeMetadata",
            DataverseChoiceKind.Status => "StatusAttributeMetadata",
            DataverseChoiceKind.MultiSelectPicklist => "MultiSelectPicklistAttributeMetadata",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        });

    internal Task<IReadOnlyList<DataverseChoiceOption>> GetChoiceOptionsCoreAsync(string table, string column, string metadataType)
    {
        if (lifetime.IsCancellationRequested) return Task.FromCanceled<IReadOnlyList<DataverseChoiceOption>>(lifetime);
        CheckRevision();
        ValidateLogicalName(table);
        ValidateLogicalName(column);
        if (metadataType.Length == 0 || !metadataType.All(character => char.IsAsciiLetterOrDigit(character) || character == '_'))
            throw new ConnectionConfigurationException("Expected a Dataverse attribute metadata type.");
        return GetOrLoadAsync(GetCache(ref choices), new(table, $"choice:{column}\0{metadataType}"),
            () => ReadChoiceOptionsAsync(table, column, metadataType));
    }

    public async Task<IReadOnlyList<DataverseChoiceOption>> GetChoiceOptionsForColumnAsync(string table, string column)
    {
        CheckRevision();
        ValidateLogicalName(table);
        ValidateLogicalName(column);
        string path = $"EntityDefinitions(LogicalName='{Escape(table)}')/Attributes(LogicalName='{Escape(column)}')?$select=AttributeType";
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(DataverseWebApi.ApiRoot + path, UriKind.Relative));
        request.Headers.Accept.ParseAdd("application/json");
        string? attributeType;
        using (var response = await SendAsync(request).ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            await using var body = await response.Content.ReadAsStreamAsync(lifetime).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(body, cancellationToken: lifetime).ConfigureAwait(false);
            attributeType = StringProperty(document.RootElement, "AttributeType");
        }
        string? metadataType = DataverseChoiceMetadata.MetadataTypeForColumn(attributeType);
        var result = metadataType is null ? [] : await GetChoiceOptionsCoreAsync(table, column, metadataType).ConfigureAwait(false);
        CheckRevision();
        return result;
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

    private async Task<DataverseTableMetadata> ReadTableAsync(string logicalName, DataverseTableProjection projection)
    {
        string query = $"EntityDefinitions(LogicalName='{logicalName}')" + projection.Query;
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(DataverseWebApi.ApiRoot + query, UriKind.Relative));
        TableMetadata metadata;
        using (var response = await SendAsync(request).ConfigureAwait(false))
        {
            if (!response.IsSuccessStatusCode)
                throw await DataverseResponseException.CreateAsync(response,
                    $"Dataverse could not load metadata for table '{logicalName}' (HTTP {(int)response.StatusCode}).", lifetime).ConfigureAwait(false);

            await using var body = await response.Content.ReadAsStreamAsync(lifetime).ConfigureAwait(false);
            try
            {
                metadata = await JsonSerializer.DeserializeAsync(body, DataverseMetadataJson.Default.TableMetadata, lifetime)
                    .ConfigureAwait(false) ?? throw new JsonException();
            }
            catch (JsonException)
            {
                throw new ConnectionException($"Dataverse returned invalid metadata for table '{logicalName}'.");
            }
        }
        lifetime.ThrowIfCancellationRequested();

        var sourceColumns = projection.AttributeFields == DataverseAttributeFields.None ? [] : metadata.Attributes ?? [];
        var specializedColumns = await GetSpecializedAttributeMetadataAsync(logicalName, sourceColumns, projection)
            .ConfigureAwait(false);
        var columns = sourceColumns.Select(column =>
        {
            bool Has(DataverseAttributeFields field) => (projection.AttributeFields & field) != 0;
            specializedColumns.TryGetValue(column.LogicalName ?? "", out var specialized);
            string? name = Has(DataverseAttributeFields.LogicalName) ? column.LogicalName : null;
            string? type = Has(DataverseAttributeFields.AttributeType) ? column.AttributeType : null;
            string? typeName = Has(DataverseAttributeFields.AttributeTypeName) ? column.AttributeTypeName?.Value : null;
            var label = Has(DataverseAttributeFields.DisplayName) ? column.DisplayName : null;
            var description = Has(DataverseAttributeFields.Description) ? column.Description : null;
            return new DataverseColumnMetadata(name, Has(DataverseAttributeFields.SchemaName) ? column.SchemaName : null,
                DisplayName(label, name ?? "Column"), LabelText(description), typeName ?? type ?? "Unknown",
                Has(DataverseAttributeFields.IsPrimaryId) ? column.IsPrimaryId : null,
                Has(DataverseAttributeFields.IsPrimaryName) ? column.IsPrimaryName : null,
                Has(DataverseAttributeFields.IsCustomAttribute) ? column.IsCustomAttribute : null,
                Has(DataverseAttributeFields.ModifiedOn) ? column.ModifiedOn : null,
                Has(DataverseAttributeFields.AttributeOf) ? column.AttributeOf : null,
                Has(DataverseAttributeFields.IsValidForRead) ? column.IsValidForRead : null,
                type, typeName, LabelValue(label), LabelValue(description),
                Has(DataverseAttributeFields.IsValidForCreate) ? column.IsValidForCreate : null,
                Has(DataverseAttributeFields.IsValidForUpdate) ? column.IsValidForUpdate : null,
                Has(DataverseAttributeFields.IsLogical) ? column.IsLogical : null,
                Has(DataverseAttributeFields.RequiredLevel) ? column.RequiredLevel?.Value : null,
                Has(DataverseAttributeFields.MaxLength) ? specialized?.MaxLength : null,
                Has(DataverseAttributeFields.Targets) ? specialized?.Targets : null,
                Has(DataverseAttributeFields.AutoNumberFormat) ? specialized?.AutoNumberFormat : null,
                null,
                Has(DataverseAttributeFields.OptionSet) ? specialized?.OptionSet : null,
                Has(DataverseAttributeFields.DisplayName) ? ToLabel(label) : null,
                Has(DataverseAttributeFields.Description) ? ToLabel(description) : null,
                Has(DataverseAttributeFields.Targets) ? specialized?.TargetsState ??
                    UnavailableSpecializedFieldState(column, DataverseAttributeFields.Targets)
                    : DataverseMetadataCollectionState.Unrequested,
                Has(DataverseAttributeFields.OptionSet) ? specialized?.OptionSetState ??
                    UnavailableSpecializedFieldState(column, DataverseAttributeFields.OptionSet)
                    : DataverseMetadataCollectionState.Unrequested);
        }).OrderBy(column => column.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray();

        var relationArray = ReadRelations(metadata, projection);
        var keys = projection.KeyFields == DataverseKeyFields.None ? [] : (metadata.Keys ?? [])
            .OrderBy(key => key.LogicalName ?? "", StringComparer.OrdinalIgnoreCase)
            .Select(key =>
            {
                bool Has(DataverseKeyFields field) => (projection.KeyFields & field) != 0;
                string? name = Has(DataverseKeyFields.LogicalName) ? key.LogicalName : null;
                var label = Has(DataverseKeyFields.DisplayName) ? key.DisplayName : null;
                return new DataverseKeyMetadata(name, Has(DataverseKeyFields.SchemaName) ? key.SchemaName : null,
                    DisplayName(label, name ?? "Key"), Has(DataverseKeyFields.KeyAttributes) ? key.KeyAttributes : null,
                    Has(DataverseKeyFields.EntityLogicalName) ? key.EntityLogicalName : null, LabelValue(label));
            }).ToArray();
        bool HasTable(DataverseTableFields field) => (projection.TableFields & field) != 0;
        var tableLabel = HasTable(DataverseTableFields.DisplayName) ? metadata.DisplayName : null;
        var tableDescription = HasTable(DataverseTableFields.Description) ? metadata.Description : null;
        return new(columns, relationArray, keys, DisplayName(tableLabel, logicalName),
            HasTable(DataverseTableFields.TableType) ? metadata.TableType : null,
            LabelText(tableDescription), HasTable(DataverseTableFields.PrimaryIdAttribute) ? metadata.PrimaryIdAttribute : null,
            HasTable(DataverseTableFields.EntitySetName) ? metadata.EntitySetName : null,
            HasTable(DataverseTableFields.LogicalName) ? metadata.LogicalName : null, LabelValue(tableLabel), LabelValue(tableDescription),
            HasTable(DataverseTableFields.SchemaName) ? metadata.SchemaName : null,
            HasTable(DataverseTableFields.PrimaryNameAttribute) ? metadata.PrimaryNameAttribute : null,
            HasTable(DataverseTableFields.LogicalCollectionName) ? metadata.LogicalCollectionName : null,
            projection.AttributeFields == DataverseAttributeFields.None ? DataverseMetadataCollectionState.Unrequested :
                metadata.Attributes is null ? DataverseMetadataCollectionState.Missing : DataverseMetadataCollectionState.Present,
            ToLabel(tableLabel), ToLabel(tableDescription));
    }

    private static DataverseLabelMetadata? ToLabel(Label? label) => label is null ? null :
        new(label.UserLocalizedLabel?.Label,
            label.LocalizedLabels?.Select(localized => new DataverseLocalizedLabel(localized.LanguageCode, localized.Label)).ToArray());

    private static DataverseRelationshipMetadata[] ReadRelations(TableMetadata metadata, DataverseTableProjection projection)
    {
        var manyToOne = projection.ManyToOneFields == DataverseRelationshipFields.None ? [] : metadata.ManyToOneRelationships ?? [];
        var oneToMany = projection.OneToManyFields == DataverseRelationshipFields.None ? [] : metadata.OneToManyRelationships ?? [];
        var manyToMany = projection.ManyToManyFields == DataverseManyToManyFields.None ? [] : metadata.ManyToManyRelationships ?? [];
        int count = manyToOne.Length + oneToMany.Length + manyToMany.Length;
        if (count == 0) return [];
        var result = new DataverseRelationshipMetadata[count];
        int index = 0;
        foreach (var relation in manyToOne)
            result[index++] = ToRelation(relation, DataverseRelationshipKind.ManyToOne, projection.ManyToOneFields);
        foreach (var relation in oneToMany)
            result[index++] = ToRelation(relation, DataverseRelationshipKind.OneToMany, projection.OneToManyFields);
        foreach (var relation in manyToMany)
        {
            bool Has(DataverseManyToManyFields field) => (projection.ManyToManyFields & field) != 0;
            result[index++] = new(DataverseRelationshipKind.ManyToMany,
                Has(DataverseManyToManyFields.SchemaName) ? relation.SchemaName : null,
                Has(DataverseManyToManyFields.Entity1LogicalName) ? relation.Entity1LogicalName : null, null,
                Has(DataverseManyToManyFields.Entity2LogicalName) ? relation.Entity2LogicalName : null, null,
                Has(DataverseManyToManyFields.IntersectEntityName) ? relation.IntersectEntityName : null,
                Has(DataverseManyToManyFields.Entity1NavigationPropertyName) ? relation.Entity1NavigationPropertyName : null,
                Has(DataverseManyToManyFields.Entity2NavigationPropertyName) ? relation.Entity2NavigationPropertyName : null,
                Has(DataverseManyToManyFields.Entity1IntersectAttribute) ? relation.Entity1IntersectAttribute : null,
                Has(DataverseManyToManyFields.Entity2IntersectAttribute) ? relation.Entity2IntersectAttribute : null);
        }
        return count == 1 ? result : result.OrderBy(relation => relation.Kind)
            .ThenBy(relation => relation.SchemaName ?? "", StringComparer.OrdinalIgnoreCase).ToArray();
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
                throw await DataverseResponseException.CreateAsync(response, $"Dataverse could not load {description}" +
                    (table is null ? "" : $" for '{table}'") + $" (HTTP {(int)response.StatusCode}).", lifetime).ConfigureAwait(false);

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
        var scope = requestConcurrencyScope.Value;
        CancellationTokenSource? linkedCancellation = null;
        CancellationToken requestToken = lifetime;
        if (scope is { } activeScope)
        {
            var operationToken = activeScope.CancellationToken;
            if (lifetime.CanBeCanceled && operationToken.CanBeCanceled && lifetime != operationToken)
            {
                linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime, operationToken);
                requestToken = linkedCancellation.Token;
            }
            else if (operationToken.CanBeCanceled)
            {
                requestToken = operationToken;
            }
        }

        IDisposable? permit = null;
        try
        {
            requestToken.ThrowIfCancellationRequested();
            CheckRevision();
            var expectedPrincipal = await GetPrincipalAsync(requestToken).ConfigureAwait(false);
            CheckRevision();

            async Task BeforeSendAsync()
            {
                requestToken.ThrowIfCancellationRequested();
                CheckRevision();
                if (scope is not null)
                    permit = await scope.AcquireAsync(requestToken).ConfigureAwait(false);
            }

            var response = await sender.SendAsync(profile, request, requestToken, expectedPrincipal,
                revision is null && scope is null ? null : BeforeSendAsync).ConfigureAwait(false);
            try
            {
                CheckRevision();
                if (scope is not null)
                {
                    if (permit is null)
                        throw new InvalidOperationException("The Dataverse request sender did not invoke its pre-send callback.");
                    scope.ObserveDopHint(response.Headers);
                    response.Content = new DataverseRequestLeaseContent(response.Content, permit, requestToken,
                        linkedCancellation);
                    permit = null;
                    linkedCancellation = null;
                }
                return response;
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }
        finally
        {
            permit?.Dispose();
            linkedCancellation?.Dispose();
        }
    }

    private async Task<string?> GetPrincipalAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref principalResolved) != 0) return principal;
        await principalGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (principalResolved == 0)
            {
                var lease = await sender.GetTokenLeaseAsync(profile, cancellationToken).ConfigureAwait(false);
                CheckRevision();
                if (revision is not null && string.IsNullOrEmpty(lease.Principal))
                    throw new AuthenticationFailureException(AuthenticationFailureKind.IdentityUnavailable,
                        "The authenticated identity could not be determined.");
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

    private sealed class RequestConcurrencyScopeLease(
        DataverseMetadataSession owner,
        DataverseRequestConcurrencyScope? previous,
        DataverseRequestConcurrencyScope current,
        bool ownsScope) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;
            owner.requestConcurrencyScope.Value = previous;
            if (ownsScope)
                current.Dispose();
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

        if (task.IsCompletedSuccessfully)
        {
            CheckRevision();
            return task;
        }
        return AwaitAndRemoveFailedAsync(cache, key, lazy, task);
    }

    private async Task<T> AwaitAndRemoveFailedAsync<TKey, T>(
        ConcurrentDictionary<TKey, Lazy<Task<T>>> cache,
        TKey key,
        Lazy<Task<T>> lazy,
        Task<T> task)
        where TKey : notnull
    {
        try
        {
            var result = await task.ConfigureAwait(false);
            CheckRevision();
            return result;
        }
        catch
        {
            ((ICollection<KeyValuePair<TKey, Lazy<Task<T>>>>)cache).Remove(new(key, lazy));
            throw;
        }
    }

    private static long CaptureRevision(AuthenticationRevision? revision)
    {
        long value = revision?.Value ?? 0;
        if (revision is not null && !AuthenticationRevision.IsStable(value) && revision.TryRecover())
            value = revision.Value;
        if (!AuthenticationRevision.IsStable(value))
            throw new AuthenticationChangedException("The environment authentication changed. Retry the request.");
        return value;
    }

    private void CheckRevision()
    {
        lifetime.ThrowIfCancellationRequested();
        if (revision is not null && revision.Value != expectedRevision)
            throw new AuthenticationChangedException("The environment authentication changed. Retry the request.");
    }

    private static ConcurrentDictionary<MetadataKey, Lazy<Task<T>>> GetCache<T>(
        ref ConcurrentDictionary<MetadataKey, Lazy<Task<T>>>? cache)
    {
        var existing = Volatile.Read(ref cache);
        if (existing is not null) return existing;
        var created = new ConcurrentDictionary<MetadataKey, Lazy<Task<T>>>(MetadataKeyComparer.Instance);
        return Interlocked.CompareExchange(ref cache, created, null) ?? created;
    }

    private ConcurrentDictionary<TableMetadataKey, Lazy<Task<DataverseTableMetadata>>> GetTableCache()
    {
        var existing = Volatile.Read(ref tables);
        if (existing is not null) return existing;
        var created = new ConcurrentDictionary<TableMetadataKey, Lazy<Task<DataverseTableMetadata>>>(TableMetadataKeyComparer.Instance);
        return Interlocked.CompareExchange(ref tables, created, null) ?? created;
    }

    internal static string BuildTableQuery(DataverseTableProjection projection)
    {
        var query = new StringBuilder(256).Append("?$select=");
        if (projection.TableFields == DataverseTableFields.None)
            query.Append("MetadataId"); // An explicit minimal selection avoids Dataverse's default full metadata response.
        else
            AppendFields(query, (int)projection.TableFields, TableFieldNames);
        bool expanded = false;
        var attributeFields = projection.AttributeFields & BaseAttributeFields;
        if ((projection.AttributeFields & SpecializedAttributeFields) != 0)
            attributeFields |= DataverseAttributeFields.LogicalName | DataverseAttributeFields.AttributeType |
                DataverseAttributeFields.AttributeTypeName;
        else if (projection.AttributeFields != DataverseAttributeFields.None && attributeFields == DataverseAttributeFields.None)
            attributeFields = DataverseAttributeFields.LogicalName;
        AppendExpansion("Attributes", (int)attributeFields, AttributeFieldNames, projection.AttributeNames);
        AppendExpansion("ManyToOneRelationships", (int)projection.ManyToOneFields, RelationshipFieldNames);
        AppendExpansion("OneToManyRelationships", (int)projection.OneToManyFields, RelationshipFieldNames);
        AppendExpansion("ManyToManyRelationships", (int)projection.ManyToManyFields, ManyToManyFieldNames);
        AppendExpansion("Keys", (int)projection.KeyFields, KeyFieldNames);
        return query.ToString();

        void AppendExpansion(string name, int fields, string[] fieldNames, IReadOnlyList<string>? attributes = null)
        {
            if (fields == 0) return;
            query.Append(expanded ? "," : "&$expand=").Append(name).Append("($select=");
            expanded = true;
            AppendFields(query, fields, fieldNames);
            if (attributes is not null)
            {
                query.Append(";$filter=");
                for (int index = 0; index < attributes.Count; index++)
                {
                    if (index != 0) query.Append(" or ");
                    query.Append("LogicalName eq '").Append(attributes[index]).Append('\'');
                }
            }
            query.Append(')');
        }
    }

    private static void AppendFields(StringBuilder query, int fields, string[] names)
    {
        bool first = true;
        for (int index = 0; index < names.Length; index++)
        {
            if ((fields & (1 << index)) == 0) continue;
            if (!first) query.Append(',');
            query.Append(names[index]);
            first = false;
        }
    }

    private static string BuildAttributeFilter(IReadOnlyList<string> names)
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

    private static string? LabelValue(Label? label) => label?.UserLocalizedLabel?.Label ??
        label?.LocalizedLabels?.FirstOrDefault(localized => !string.IsNullOrWhiteSpace(localized.Label))?.Label ??
        label?.LocalizedLabels?.FirstOrDefault()?.Label;

    private static string DisplayName(Label? label, string fallback)
    {
        var display = LabelText(label);
        return string.IsNullOrWhiteSpace(display) ? fallback : display;
    }

    private static DataverseRelationshipMetadata ToRelation(Relationship relation, DataverseRelationshipKind kind,
        DataverseRelationshipFields fields)
    {
        bool Has(DataverseRelationshipFields field) => (fields & field) != 0;
        return new(kind, Has(DataverseRelationshipFields.SchemaName) ? relation.SchemaName : null,
            Has(DataverseRelationshipFields.ReferencedEntity) ? relation.ReferencedEntity : null,
            Has(DataverseRelationshipFields.ReferencedAttribute) ? relation.ReferencedAttribute : null,
            Has(DataverseRelationshipFields.ReferencingEntity) ? relation.ReferencingEntity : null,
            Has(DataverseRelationshipFields.ReferencingAttribute) ? relation.ReferencingAttribute : null, null,
            Has(DataverseRelationshipFields.ReferencedEntityNavigationPropertyName) ? relation.ReferencedEntityNavigationPropertyName : null,
            Has(DataverseRelationshipFields.ReferencingEntityNavigationPropertyName) ? relation.ReferencingEntityNavigationPropertyName : null);
    }

    private static void ValidateLogicalName(string logicalName)
    {
        ArgumentNullException.ThrowIfNull(logicalName);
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
    private readonly record struct TableMetadataKey(string Table, DataverseTableProjection Projection);
    private sealed class TableMetadataKeyComparer : IEqualityComparer<TableMetadataKey>
    {
        public static TableMetadataKeyComparer Instance { get; } = new();
        public bool Equals(TableMetadataKey left, TableMetadataKey right) =>
            StringComparer.OrdinalIgnoreCase.Equals(left.Table, right.Table) && left.Projection.Equals(right.Projection);
        public int GetHashCode(TableMetadataKey key) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(key.Table), key.Projection.GetHashCode());
    }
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
        Label? DisplayName, string? TableType, Label? Description, string? PrimaryIdAttribute, string? EntitySetName,
        string? LogicalName, string? SchemaName, string? PrimaryNameAttribute, string? LogicalCollectionName);
    private sealed record TableCatalogEntry(string? LogicalName, Label? DisplayName, string? TableType,
        bool? IsActivity, string? EntitySetName, Guid? DataProviderId);
    private sealed record Page<T>(T[]? Value, [property: JsonPropertyName("@odata.nextLink")] string? NextLink);
    private sealed record Column(string? LogicalName, string? SchemaName, string? AttributeType, TypeName? AttributeTypeName,
        Label? DisplayName, Label? Description, bool? IsPrimaryId, bool? IsPrimaryName, bool? IsCustomAttribute,
        DateTime? ModifiedOn, string? AttributeOf, bool? IsValidForRead, bool? IsValidForCreate,
        bool? IsValidForUpdate, bool? IsLogical, RequiredLevel? RequiredLevel);
    private sealed record RequiredLevel(string? Value);
    private sealed record TypeName(string? Value);
    private sealed record DateAttribute(string? LogicalName, TypeName? DateTimeBehavior);
    private sealed record StringAttribute(string? LogicalName, int? MaxLength);
    private sealed record Label(LocalizedLabel? UserLocalizedLabel, LocalizedLabel[]? LocalizedLabels);
    private sealed record LocalizedLabel(int? LanguageCode, string? Label);
    private sealed record Relationship(string? SchemaName, string? ReferencedEntity, string? ReferencedAttribute,
        string? ReferencingEntity, string? ReferencingAttribute, string? ReferencedEntityNavigationPropertyName,
        string? ReferencingEntityNavigationPropertyName);
    private sealed record ManyToManyRelationship(string? SchemaName, string? Entity1LogicalName, string? Entity2LogicalName,
        string? IntersectEntityName, string? Entity1NavigationPropertyName, string? Entity2NavigationPropertyName,
        string? Entity1IntersectAttribute, string? Entity2IntersectAttribute);
    private sealed record Key(string? LogicalName, string? SchemaName, Label? DisplayName, string[]? KeyAttributes, string? EntityLogicalName);

    [JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
    [JsonSerializable(typeof(TableMetadata))]
    [JsonSerializable(typeof(Page<TableCatalogEntry>), TypeInfoPropertyName = "PageOfTableCatalog")]
    [JsonSerializable(typeof(Page<DateAttribute>), TypeInfoPropertyName = "PageOfDateAttribute")]
    [JsonSerializable(typeof(Page<StringAttribute>), TypeInfoPropertyName = "PageOfStringAttribute")]
    [JsonSerializable(typeof(Page<WireSdkMessage>), TypeInfoPropertyName = "PageOfSdkMessage")]
    [JsonSerializable(typeof(Page<WireCustomApi>), TypeInfoPropertyName = "PageOfCustomApi")]
    [JsonSerializable(typeof(Page<WireCustomApiParameter>), TypeInfoPropertyName = "PageOfCustomApiParameter")]
    private sealed partial class DataverseMetadataJson : JsonSerializerContext;
}
