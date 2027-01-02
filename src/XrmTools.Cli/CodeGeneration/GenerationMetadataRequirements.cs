namespace XrmTools.CodeGeneration;

using System.Collections.ObjectModel;
using XrmTools.Environments;
using XrmTools.Runtime.Metadata;

public sealed record GenerationEntityMetadataRequirement(
    string LogicalName,
    DataverseTableFields TableFields,
    DataverseAttributeFields AttributeFields,
    IReadOnlyCollection<string>? AttributeNames = null);

/// <summary>Generation-only metadata needs, kept out of the reusable Runtime contracts.</summary>
public sealed class GenerationMetadataRequirements
{
    public GenerationMetadataRequirements(
        IEnumerable<GenerationEntityMetadataRequirement>? entities = null,
        IEnumerable<string>? sdkMessages = null,
        IEnumerable<Guid>? customApiIds = null)
    {
        Entities = Array.AsReadOnly((entities ?? []).Select(entity => entity with
        {
            AttributeNames = entity.AttributeNames?.ToArray()
        }).ToArray());
        SdkMessages = Array.AsReadOnly((sdkMessages ?? []).ToArray());
        CustomApiIds = Array.AsReadOnly((customApiIds ?? []).ToArray());
    }

    public IReadOnlyList<GenerationEntityMetadataRequirement> Entities { get; }
    public IReadOnlyList<string> SdkMessages { get; }
    public IReadOnlyList<Guid> CustomApiIds { get; }

    public static GenerationMetadataRequirements Merge(IEnumerable<GenerationMetadataRequirements> requirements)
    {
        ArgumentNullException.ThrowIfNull(requirements);
        var entities = new Dictionary<string, EntityBuilder>(StringComparer.OrdinalIgnoreCase);
        var messages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var apiIds = new HashSet<Guid>();
        foreach (var requirement in requirements)
        {
            ArgumentNullException.ThrowIfNull(requirement);
            foreach (var entity in requirement.Entities)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(entity.LogicalName);
                if (!entities.TryGetValue(entity.LogicalName, out var existing))
                    entities.Add(entity.LogicalName, new EntityBuilder(entity));
                else
                    existing.Add(entity);
            }
            foreach (var message in requirement.SdkMessages)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(message);
                messages.Add(message);
            }
            foreach (var id in requirement.CustomApiIds)
            {
                if (id == Guid.Empty) throw new ArgumentException("Custom API identities must be nonempty.", nameof(requirements));
                apiIds.Add(id);
            }
        }

        return new(
            entities.Values.OrderBy(entity => entity.LogicalName, StringComparer.OrdinalIgnoreCase)
                .Select(entity => entity.Build()),
            messages.Order(StringComparer.OrdinalIgnoreCase),
            apiIds.Order());
    }

    private sealed class EntityBuilder
    {
        private HashSet<string>? attributeNames;
        private bool hasAttributeSelection;
        public EntityBuilder(GenerationEntityMetadataRequirement entity)
        {
            LogicalName = entity.LogicalName;
            TableFields = entity.TableFields;
            AttributeFields = entity.AttributeFields;
            if (entity.AttributeFields != DataverseAttributeFields.None)
                SetAttributeSelection(entity.AttributeNames);
        }

        public string LogicalName { get; }
        public DataverseTableFields TableFields { get; private set; }
        public DataverseAttributeFields AttributeFields { get; private set; }

        public void Add(GenerationEntityMetadataRequirement entity)
        {
            TableFields |= entity.TableFields;
            AttributeFields |= entity.AttributeFields;
            if (entity.AttributeFields == DataverseAttributeFields.None) return;
            if (!hasAttributeSelection)
            {
                SetAttributeSelection(entity.AttributeNames);
                return;
            }
            if (attributeNames is null) return;
            if (entity.AttributeNames is null) { attributeNames = null; return; }
            foreach (var name in entity.AttributeNames)
                if (!string.IsNullOrWhiteSpace(name)) attributeNames.Add(name);
        }

        public GenerationEntityMetadataRequirement Build() =>
            new(LogicalName, TableFields, AttributeFields, hasAttributeSelection
                ? attributeNames?.Order(StringComparer.OrdinalIgnoreCase).ToArray() : null);

        private void SetAttributeSelection(IReadOnlyCollection<string>? names)
        {
            hasAttributeSelection = true;
            if (names is null)
            {
                attributeNames = null;
                return;
            }
            attributeNames = new(StringComparer.OrdinalIgnoreCase);
            foreach (var name in names)
                if (!string.IsNullOrWhiteSpace(name)) attributeNames.Add(name);
        }
    }
}

public sealed class GenerationMetadataSnapshot
{
    internal GenerationMetadataSnapshot(
        IReadOnlyDictionary<string, DataverseTableMetadata> entities,
        IReadOnlyDictionary<string, DataverseOptionSetMetadata> sharedGlobalChoices,
        IReadOnlyDictionary<string, DataverseSdkMessageMetadata> sdkMessages,
        IReadOnlyDictionary<Guid, DataverseCustomApiMetadata> customApis)
    {
        Entities = new ReadOnlyDictionary<string, DataverseTableMetadata>(new Dictionary<string, DataverseTableMetadata>(
            entities, StringComparer.OrdinalIgnoreCase));
        SharedGlobalChoices = new ReadOnlyDictionary<string, DataverseOptionSetMetadata>(
            new Dictionary<string, DataverseOptionSetMetadata>(sharedGlobalChoices, StringComparer.OrdinalIgnoreCase));
        SdkMessages = new ReadOnlyDictionary<string, DataverseSdkMessageMetadata>(
            new Dictionary<string, DataverseSdkMessageMetadata>(sdkMessages, StringComparer.OrdinalIgnoreCase));
        CustomApis = new ReadOnlyDictionary<Guid, DataverseCustomApiMetadata>(
            new Dictionary<Guid, DataverseCustomApiMetadata>(customApis));
    }

    public IReadOnlyDictionary<string, DataverseTableMetadata> Entities { get; }
    public IReadOnlyDictionary<string, DataverseOptionSetMetadata> SharedGlobalChoices { get; }
    public IReadOnlyDictionary<string, DataverseSdkMessageMetadata> SdkMessages { get; }
    public IReadOnlyDictionary<Guid, DataverseCustomApiMetadata> CustomApis { get; }
}

public static class GenerationMetadataLoader
{
    internal const int MaxConcurrentMetadataRequests = 16;

    private const DataverseTableFields EntityTableFields = DataverseTableFields.LogicalName |
        DataverseTableFields.SchemaName | DataverseTableFields.DisplayName | DataverseTableFields.Description |
        DataverseTableFields.PrimaryIdAttribute |
        DataverseTableFields.PrimaryNameAttribute | DataverseTableFields.EntitySetName |
        DataverseTableFields.LogicalCollectionName;
    private const DataverseAttributeFields EntityAttributeFields = DataverseAttributeFields.LogicalName |
        DataverseAttributeFields.SchemaName | DataverseAttributeFields.AttributeType |
        DataverseAttributeFields.AttributeTypeName | DataverseAttributeFields.AttributeOf |
        DataverseAttributeFields.DisplayName | DataverseAttributeFields.Description |
        DataverseAttributeFields.IsPrimaryId | DataverseAttributeFields.IsPrimaryName |
        DataverseAttributeFields.IsValidForRead | DataverseAttributeFields.IsValidForCreate |
        DataverseAttributeFields.IsValidForUpdate | DataverseAttributeFields.IsLogical |
        DataverseAttributeFields.RequiredLevel | DataverseAttributeFields.MaxLength |
        DataverseAttributeFields.Targets | DataverseAttributeFields.AutoNumberFormat |
        DataverseAttributeFields.OptionSet;

    private static readonly DataverseSdkMessageProjection PluginMessageProjection = new(
        DataverseSdkMessageFields.Name | DataverseSdkMessageFields.IsPrivate |
        DataverseSdkMessageFields.CustomizationLevel,
        DataverseSdkMessagePairFields.Namespace | DataverseSdkMessagePairFields.Endpoint,
        DataverseSdkMessageRequestFields.Name | DataverseSdkMessageRequestFields.PrimaryObjectTypeCode,
        DataverseSdkMessageRequestParameterFields.Name | DataverseSdkMessageRequestParameterFields.Optional |
        DataverseSdkMessageRequestParameterFields.Position | DataverseSdkMessageRequestParameterFields.PublicName |
        DataverseSdkMessageRequestParameterFields.ClrParser | DataverseSdkMessageRequestParameterFields.Parser);

    public static async Task<GenerationMetadataSnapshot> LoadAsync(
        IDataverseMetadataSession session,
        GenerationMetadataRequirements requirements,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(requirements);
        cancellationToken.ThrowIfCancellationRequested();
        using var requestScope = (session as DataverseMetadataSession)?
            .BeginRequestConcurrencyScope(MaxConcurrentMetadataRequests, cancellationToken);

        var apiPairs = await LoadAllAsync(requirements.CustomApiIds.Distinct().Order().ToArray(),
            cancellationToken, async (id, token) =>
        {
            token.ThrowIfCancellationRequested();
            var api = await session.GetCustomApiAsync(id).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Custom API '{id:D}' was not found.");
            if (api.Id != id)
                throw new InvalidOperationException($"Dataverse returned the wrong identity for Custom API '{id:D}'.");
            if (api.RequestParametersState != DataverseMetadataCollectionState.Present ||
                api.ResponsePropertiesState != DataverseMetadataCollectionState.Present)
                throw new InvalidOperationException($"Dataverse returned incomplete parameter metadata for Custom API '{id:D}'.");
            return (id, api);
        }).ConfigureAwait(false);
        var apis = apiPairs.ToDictionary(pair => pair.id, pair => pair.api);
        foreach (var api in apis.Values)
        {
            foreach (var parameter in api.RequestParameters ?? [])
                if (parameter.Type is null)
                    throw new InvalidOperationException($"Dataverse omitted the type for Custom API request parameter '{parameter.UniqueName}'.");
            foreach (var property in api.ResponseProperties ?? [])
                if (property.Type is null)
                    throw new InvalidOperationException($"Dataverse omitted the type for Custom API response property '{property.UniqueName}'.");
        }

        var entityRequirements = requirements.Entities.ToList();
        var apiReferencedEntities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var api in apis.Values)
        {
            AddReferencedEntity(api.BoundEntityLogicalName);
            foreach (var parameter in api.RequestParameters ?? [])
                AddReferencedEntity(parameter.LogicalEntityName);
            foreach (var property in api.ResponseProperties ?? [])
                AddReferencedEntity(property.LogicalEntityName);
        }

        var merged = GenerationMetadataRequirements.Merge([new(entityRequirements)]);
        var entityPairs = await LoadAllAsync(merged.Entities, cancellationToken, async (entity, token) =>
        {
            token.ThrowIfCancellationRequested();
            bool needsEntityGeneration = entity.AttributeFields != DataverseAttributeFields.None;
            var projection = new DataverseTableProjection(
                entity.TableFields | (needsEntityGeneration ? EntityTableFields : DataverseTableFields.None),
                entity.AttributeFields | (needsEntityGeneration ? EntityAttributeFields : DataverseAttributeFields.None),
                entity.AttributeNames);
            var metadata = await session.GetTableAsync(entity.LogicalName, projection).ConfigureAwait(false);
            if (metadata.LogicalName is null ||
                !metadata.LogicalName.Equals(entity.LogicalName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Dataverse returned incomplete or mismatched table metadata for '{entity.LogicalName}'.");
            if (needsEntityGeneration)
            {
                if (projection.AttributeFields != DataverseAttributeFields.None &&
                    metadata.ColumnsState != DataverseMetadataCollectionState.Present)
                    throw new InvalidOperationException($"Dataverse did not return the requested attributes for '{entity.LogicalName}'.");
                if (string.IsNullOrWhiteSpace(metadata.SchemaName) || string.IsNullOrWhiteSpace(metadata.PrimaryIdAttribute))
                    throw new InvalidOperationException($"Dataverse omitted required identity metadata for '{entity.LogicalName}'.");
                foreach (var column in metadata.Columns)
                {
                    if (string.IsNullOrWhiteSpace(column.LogicalName) || string.IsNullOrWhiteSpace(column.SchemaName) ||
                        (column.AttributeType is null && column.AttributeTypeName is null))
                        throw new InvalidOperationException($"Dataverse returned incomplete type or identity metadata for a column on '{entity.LogicalName}'.");
                    if (RequiresSpecializedField(column.AttributeType, column.AttributeTypeName,
                            DataverseAttributeFields.Targets) &&
                        column.TargetsState != DataverseMetadataCollectionState.Present)
                        throw new InvalidOperationException($"Dataverse omitted lookup targets for '{entity.LogicalName}.{column.LogicalName}'.");
                    if (RequiresSpecializedField(column.AttributeType, column.AttributeTypeName,
                            DataverseAttributeFields.OptionSet) &&
                        column.OptionSetState != DataverseMetadataCollectionState.Present)
                        throw new InvalidOperationException($"Dataverse omitted choice metadata for '{entity.LogicalName}.{column.LogicalName}'.");
                }
            }
            if (apiReferencedEntities.Contains(entity.LogicalName) &&
                (string.IsNullOrWhiteSpace(metadata.EntitySetName) || string.IsNullOrWhiteSpace(metadata.PrimaryIdAttribute)))
                throw new InvalidOperationException($"Dataverse omitted the entity set or primary ID for API-referenced table '{entity.LogicalName}'.");
            return (entity.LogicalName, metadata);
        }).ConfigureAwait(false);
        var entities = entityPairs.ToDictionary(pair => pair.LogicalName, pair => pair.metadata,
            StringComparer.OrdinalIgnoreCase);

        var messagePairs = await LoadAllAsync(requirements.SdkMessages.Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase).ToArray(), cancellationToken, async (name, token) =>
        {
            token.ThrowIfCancellationRequested();
            var message = await session.GetSdkMessageAsync(name, PluginMessageProjection).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"SDK message '{name}' was not found.");
            if (!string.Equals(message.Name, name, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Dataverse returned incomplete or mismatched SDK message metadata for '{name}'.");
            if (message.PairsState != DataverseMetadataCollectionState.Present)
                throw new InvalidOperationException($"Dataverse did not return SDK message pairs for '{name}'.");
            foreach (var pair in message.Pairs ?? [])
            {
                if (pair.RequestsState != DataverseMetadataCollectionState.Present)
                    throw new InvalidOperationException($"Dataverse did not return SDK message requests for '{name}'.");
                foreach (var request in pair.Requests ?? [])
                    if (request.ParametersState != DataverseMetadataCollectionState.Present)
                        throw new InvalidOperationException($"Dataverse did not return SDK message request parameters for '{name}'.");
            }
            return (name, message);
        }).ConfigureAwait(false);
        var messages = messagePairs.ToDictionary(pair => pair.name, pair => pair.message,
            StringComparer.OrdinalIgnoreCase);

        var globalChoices = new Dictionary<string, DataverseOptionSetMetadata>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in entities.Values.SelectMany(entity => entity.Columns))
        {
            var optionSet = column.OptionSet;
            if (optionSet is not { IsGlobal: true }) continue;
            if (string.IsNullOrWhiteSpace(optionSet.Name))
                throw new InvalidOperationException($"Dataverse omitted the name for a global choice on '{column.LogicalName}'.");
            if (optionSet.OptionsState != DataverseMetadataCollectionState.Present || optionSet.Options is null)
                throw new InvalidOperationException($"Dataverse omitted options for global choice '{optionSet.Name}'.");
            if (globalChoices.TryGetValue(optionSet.Name, out var existing) && !Equivalent(existing, optionSet))
                throw new InvalidOperationException($"Dataverse returned conflicting metadata for global choice '{optionSet.Name}'.");
            globalChoices[optionSet.Name] = optionSet;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new(entities, globalChoices, messages, apis);

        static bool Equivalent(DataverseOptionSetMetadata left, DataverseOptionSetMetadata right)
        {
            if (left.Name != right.Name || left.IsGlobal != right.IsGlobal || left.OptionSetType != right.OptionSetType ||
                left.OptionsState != right.OptionsState ||
                !EquivalentLabel(left.DisplayName, right.DisplayName) ||
                !EquivalentLabel(left.Description, right.Description))
                return false;
            if (left.Options is null || right.Options is null)
                return left.Options is null && right.Options is null;
            return left.Options.Length == right.Options.Length && left.Options.Zip(right.Options).All(pair =>
                pair.First.Value == pair.Second.Value &&
                EquivalentLabel(pair.First.Label, pair.Second.Label) &&
                EquivalentLabel(pair.First.Description, pair.Second.Description));
        }

        static bool EquivalentLabel(DataverseLabelMetadata? left, DataverseLabelMetadata? right)
        {
            if (left is null || right is null)
                return left is null && right is null;
            if (!string.Equals(left.UserLocalizedText, right.UserLocalizedText, StringComparison.Ordinal))
                return false;
            if (left.LocalizedLabels is null || right.LocalizedLabels is null)
                return left.LocalizedLabels is null && right.LocalizedLabels is null;
            return left.LocalizedLabels.SequenceEqual(right.LocalizedLabels);
        }

        void AddReferencedEntity(string? logicalName)
        {
            if (string.IsNullOrWhiteSpace(logicalName)) return;
            apiReferencedEntities.Add(logicalName);
            entityRequirements.Add(new(logicalName, DataverseTableFields.EntitySetName |
                DataverseTableFields.PrimaryIdAttribute, DataverseAttributeFields.None));
        }
    }

    private static async Task<TResult[]> LoadAllAsync<TSource, TResult>(
        IReadOnlyList<TSource> items,
        CancellationToken cancellationToken,
        Func<TSource, CancellationToken, Task<TResult>> load)
    {
        var tasks = new Task<TResult>[items.Count];
        for (int index = 0; index < items.Count; index++)
        {
            TSource item = items[index];
            tasks[index] = LoadAsync(item);
        }
        return await Task.WhenAll(tasks).ConfigureAwait(false);

        async Task<TResult> LoadAsync(TSource item)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await load(item, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool RequiresSpecializedField(
        string? attributeType, string? attributeTypeName, DataverseAttributeFields field)
    {
        string type = string.IsNullOrWhiteSpace(attributeTypeName) ? attributeType ?? "" : attributeTypeName;
        bool Is(string name) => type.Equals(name, StringComparison.OrdinalIgnoreCase) ||
            type.Equals(name + "Type", StringComparison.OrdinalIgnoreCase);
        return field switch
        {
            DataverseAttributeFields.Targets => Is("Lookup") || Is("Customer") || Is("Owner"),
            DataverseAttributeFields.OptionSet => Is("Picklist") || Is("State") || Is("Status") || Is("MultiSelectPicklist"),
            _ => false
        };
    }
}
