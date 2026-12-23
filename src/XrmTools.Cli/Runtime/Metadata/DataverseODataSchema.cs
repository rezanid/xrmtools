using System.Collections.Frozen;
using System.Xml;

namespace XrmTools.Runtime.Metadata;

internal sealed class DataverseODataSchema
{
    private const string Edm = "http://docs.oasis-open.org/odata/ns/edm";
    private readonly FrozenDictionary<string, EntityShape> shapesByType;
    private readonly FrozenDictionary<string, Resource> resources;
    private readonly FrozenDictionary<string, string> aliases;
    private readonly FrozenDictionary<string, Operation[]> operations;
    private readonly FrozenDictionary<string, Operation[]> imports;
    private readonly FrozenDictionary<string, EnumType> enums;
    private readonly EntityShape[] concreteEntityTypes;
    public string[] EntitySets { get; }

    private DataverseODataSchema(Dictionary<string, Resource> resources, Dictionary<string, EntityShape> types,
        Dictionary<string, string> aliases, Dictionary<string, Operation[]> operations, Dictionary<string, Operation[]> imports,
        Dictionary<string, EnumType> enums)
    {
        shapesByType = types.ToFrozenDictionary(StringComparer.Ordinal);
        this.resources = resources.ToFrozenDictionary(StringComparer.Ordinal);
        this.aliases = aliases.ToFrozenDictionary(StringComparer.Ordinal);
        this.operations = operations.ToFrozenDictionary(StringComparer.Ordinal);
        this.imports = imports.ToFrozenDictionary(StringComparer.Ordinal);
        this.enums = enums.ToFrozenDictionary(StringComparer.Ordinal);
        concreteEntityTypes = types.Values.Where(static type => type.IsEntity && !type.IsAbstract)
            .OrderBy(static type => type.Name, StringComparer.Ordinal).ToArray();
        EntitySets = resources.Where(static pair => pair.Value.IsCollection)
            .Select(static pair => pair.Key).Order(StringComparer.Ordinal).ToArray();
    }

    public Column[] GetColumns(string entitySet) => TryGetResource(entitySet, out var resource) ? GetShape(resource.Type)?.Columns ?? [] : [];

    public NavigationProperty[] GetNavigationProperties(string entitySet) =>
        TryGetResource(entitySet, out var resource) ? GetShape(resource.Type)?.NavigationProperties ?? [] : [];

    public Column[] GetRelatedColumns(string entitySet, string navigation)
    {
        foreach (var property in GetNavigationProperties(entitySet))
            if (string.Equals(property.Name, navigation, StringComparison.Ordinal))
                return GetShape(property.TargetType)?.Columns ?? [];
        return [];
    }

    public bool TryGetResource(ReadOnlySpan<char> name, out Resource resource) =>
        resources.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(name, out resource);

    public EntityShape? GetShape(string name) => shapesByType.GetValueOrDefault(name);

    public IEnumerable<EntityShape> GetConcreteEntityTypes(string type) =>
        concreteEntityTypes.Where(candidate => IsAssignableTo(candidate.Name, type));

    public EnumType? GetEnum(string type) => enums.GetValueOrDefault(type);

    public EnumType? FindEnum(ReadOnlySpan<char> type) =>
        enums.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(ExpandAlias(type), out var definition) ? definition : null;

    public EntityShape? GetKeyShape(string entitySet) =>
        TryGetResource(entitySet, out var resource) && resource.IsCollection &&
        GetShape(resource.Type) is { IsEntity: true } shape ? shape : null;

    public bool TryGetShape(ReadOnlySpan<char> name, out EntityShape? shape)
    {
        var lookup = shapesByType.GetAlternateLookup<ReadOnlySpan<char>>();
        if (lookup.TryGetValue(name, out shape)) return true;
        return lookup.TryGetValue(ExpandAlias(name), out shape);
    }

    public Operation[] GetOperations(ReadOnlySpan<char> name, bool serviceRoot)
    {
        var lookup = (serviceRoot ? imports : operations).GetAlternateLookup<ReadOnlySpan<char>>();
        if (lookup.TryGetValue(name, out var matches)) return matches;
        return !serviceRoot && lookup.TryGetValue(ExpandAlias(name), out matches) ? matches : [];
    }

    public IEnumerable<KeyValuePair<string, Operation[]>> GetOperationGroups(bool serviceRoot) =>
        serviceRoot ? imports : operations;

    public bool MatchesReceiver(Operation operation, Resource? receiver) => receiver is { } actual
        ? operation.Binding is { } declared && actual.IsCollection == declared.IsCollection && IsAssignableTo(actual.Type, declared.Type)
        : operation.Binding is null;

    public bool IsAssignableTo(string type, string expected)
    {
        // A bound operation declared on a base type is available on derived types.
        string? current = type;
        for (int depth = 0; depth <= shapesByType.Count && current is not null; depth++)
        {
            if (current == expected) return true;
            current = GetShape(current)?.BaseType;
        }
        return false;
    }

    private ReadOnlySpan<char> ExpandAlias(ReadOnlySpan<char> name)
    {
        int dot = name.IndexOf('.');
        return dot > 0 && aliases.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(name[..dot], out var ns)
            ? string.Concat(ns, name[dot..]) : name;
    }

    public static async Task<DataverseODataSchema> ReadAsync(Stream stream, CancellationToken token)
    {
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            Async = true,
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 64 * 1024 * 1024
        });
        var types = new Dictionary<string, EntityType>(StringComparer.Ordinal);
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var sets = new Dictionary<string, Resource>(StringComparer.Ordinal);
        var operationDefinitions = new List<OperationDefinition>();
        var importNames = new Dictionary<string, (string Target, bool IsFunction)>(StringComparer.Ordinal);
        var enums = new Dictionary<string, EnumType>(StringComparer.Ordinal);
        List<string>? enumMembers = null;
        string? enumType = null;
        bool flags = false;
        string? schema = null;
        EntityType? entity = null;
        OperationDefinition? operation = null;
        int entityDepth = -1;
        int operationDepth = -1;
        int enumDepth = -1;
        int parameterDepth = -1;
        while (await reader.ReadAsync().WaitAsync(token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            if (entity is not null && reader.Depth <= entityDepth) entity = null;
            if (operation is not null && reader.Depth <= operationDepth) operation = null;
            if (reader.Depth <= parameterDepth) parameterDepth = -1;
            if (enumMembers is not null && reader.Depth <= enumDepth)
            {
                enums[enumType!] = new(enumMembers.ToArray(), flags);
                enumMembers = null;
            }
            if (reader.NodeType != XmlNodeType.Element || reader.NamespaceURI != Edm)
                continue;
            switch (reader.LocalName)
            {
                case "Schema":
                    schema = reader.GetAttribute("Namespace");
                    if (schema is not null && reader.GetAttribute("Alias") is { } alias)
                        aliases[alias] = schema;
                    break;
                case "EntityType" or "ComplexType" when schema is not null && reader.GetAttribute("Name") is { } entityName:
                    entity = new(reader.GetAttribute("BaseType"), reader.LocalName == "EntityType", reader.GetAttribute("Abstract") == "true",
                        reader.GetAttribute("OpenType") == "true", reader.GetAttribute("HasStream") == "true", [], [], []);
                    types[schema + "." + entityName] = entity;
                    entityDepth = reader.Depth;
                    break;
                case "Property" when entity is not null && reader.Depth == entityDepth + 1 &&
                    reader.GetAttribute("Name") is { } propertyName && reader.GetAttribute("Type") is { } type:
                    entity.Columns.Add(new(propertyName, type));
                    break;
                case "NavigationProperty" when entity is not null && reader.Depth == entityDepth + 1 &&
                    reader.GetAttribute("Name") is { } navigationName && reader.GetAttribute("Type") is { } navigationType:
                    entity.NavigationProperties.Add((navigationName, navigationType));
                    break;
                case "EntitySet" when reader.GetAttribute("Name") is { } setName && reader.GetAttribute("EntityType") is { } setType:
                    sets[setName] = new(setType, true);
                    break;
                case "Singleton" when reader.GetAttribute("Name") is { } singleton && reader.GetAttribute("Type") is { } singletonType:
                    sets[singleton] = new(singletonType, false);
                    break;
                case "PropertyRef" when entity is not null && reader.Depth == entityDepth + 2 && reader.GetAttribute("Name") is { } key:
                    entity.Keys.Add(new(key, reader.GetAttribute("Alias")));
                    break;
                case "Action" or "Function" when schema is not null && reader.GetAttribute("Name") is { } operationName:
                    operation = new(schema + "." + operationName, reader.LocalName == "Function", reader.GetAttribute("IsBound") == "true");
                    operationDefinitions.Add(operation);
                    operationDepth = reader.Depth;
                    break;
                case "EnumType" when schema is not null && reader.GetAttribute("Name") is { } enumName:
                    flags = reader.GetAttribute("IsFlags") == "true";
                    enumType = schema + "." + enumName;
                    enumMembers = [];
                    enumDepth = reader.Depth;
                    break;
                case "Member" when enumMembers is not null && reader.Depth == enumDepth + 1 &&
                    reader.GetAttribute("Name") is { } memberName:
                    enumMembers.Add(memberName);
                    break;
                case "Parameter" when operation is not null && reader.Depth == operationDepth + 1 &&
                    reader.GetAttribute("Name") is { } parameter && reader.GetAttribute("Type") is { } parameterType:
                    operation.Parameters.Add(new(parameter, parameterType, reader.GetAttribute("Nullable") != "false"));
                    parameterDepth = reader.Depth;
                    break;
                case "Annotation" when operation is not null && parameterDepth >= 0 && reader.Depth == parameterDepth + 1 &&
                    reader.GetAttribute("Term") is "Core.OptionalParameter" or "Org.OData.Core.V1.OptionalParameter":
                    operation.Parameters[^1] = operation.Parameters[^1] with { Optional = true };
                    break;
                case "ReturnType" when operation is not null && reader.Depth == operationDepth + 1:
                    operation.ReturnType = reader.GetAttribute("Type");
                    break;
                case "ActionImport" or "FunctionImport" when reader.GetAttribute("Name") is { } import &&
                    reader.GetAttribute(reader.LocalName == "ActionImport" ? "Action" : "Function") is { } qualified:
                    importNames[import] = (qualified, reader.LocalName == "FunctionImport");
                    break;
            }
        }

        if (sets.Count == 0) throw new XmlException("The CSDL contains no entity sets.");
        var result = new Dictionary<string, Resource>(sets.Count, StringComparer.Ordinal);
        var resolved = new Dictionary<string, EntityShape>(types.Count, StringComparer.Ordinal);
        foreach (var (name, resource) in sets)
            result.Add(name, resource with { Type = Qualify(resource.Type)! });
        foreach (var typeName in types.Keys)
            Resolve(typeName);

        var operations = operationDefinitions.GroupBy(static definition => definition.Name, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, group => group.Select(ResolveOperation).ToArray(), StringComparer.Ordinal);
        var imports = new Dictionary<string, Operation[]>(StringComparer.Ordinal);
        foreach (var (name, (target, isFunction)) in importNames)
            if (operations.TryGetValue(Qualify(target)!, out var overloads))
                imports[name] = overloads.Where(overload => overload.Binding is null && overload.IsFunction == isFunction).ToArray();

        return new(result, resolved, aliases, operations, imports, enums);

        Operation ResolveOperation(OperationDefinition definition) =>
            new(definition.IsFunction,
                definition.IsBound ? GetResource(definition.Parameters.Count == 0 ? "" : definition.Parameters[0].Type) : null,
                definition.ReturnType is { } returnType ? GetResource(returnType) : null,
                definition.Parameters.Skip(definition.IsBound ? 1 : 0)
                    .Select(parameter => parameter with { Type = GetResource(parameter.Type).DisplayType }).ToArray());

        EntityShape Resolve(string typeName)
        {
            token.ThrowIfCancellationRequested();
            if (!resolved.TryGetValue(typeName, out var shape))
            {
                var seenTypes = new HashSet<string>(StringComparer.Ordinal);
                var properties = new Dictionary<string, Column>(StringComparer.Ordinal);
                var navigation = new Dictionary<string, NavigationProperty>(StringComparer.Ordinal);
                var keys = new List<Key>();
                bool open = false;
                bool stream = false;
                for (string? current = typeName; current is not null && seenTypes.Add(current) &&
                     types.TryGetValue(current, out var definition); current = Qualify(definition.BaseType))
                {
                    foreach (var property in definition.Columns)
                        properties.TryAdd(property.Name, property with { Type = GetResource(property.Type).DisplayType });
                    if (keys.Count == 0) keys.AddRange(definition.Keys);
                    open |= definition.Open;
                    stream |= definition.HasStream;
                    foreach (var property in definition.NavigationProperties)
                    {
                        var target = GetResource(property.Type);
                        navigation.TryAdd(property.Name, new(property.Name, target.Type, target.IsCollection));
                    }
                }
                shape = new(properties.Values.OrderBy(static property => property.Name, StringComparer.Ordinal).ToArray(),
                    navigation.Values.OrderBy(static property => property.Name, StringComparer.Ordinal).ToArray(),
                    typeName, Qualify(types[typeName].BaseType), types[typeName].IsEntity, types[typeName].IsAbstract,
                    open, stream, keys.ToArray());
                resolved.Add(typeName, shape);
            }
            return shape;
        }

        Resource GetResource(string name)
        {
            const string collection = "Collection(";
            bool isCollection = name.StartsWith(collection, StringComparison.Ordinal) && name.EndsWith(')');
            return new(Qualify(isCollection ? name[collection.Length..^1] : name)!, isCollection);
        }

        string? Qualify(string? name)
        {
            if (name is null) return null;
            int dot = name.IndexOf('.');
            return dot > 0 && aliases.TryGetValue(name[..dot], out var ns) ? ns + name[dot..] : name;
        }
    }

    internal readonly record struct Column(string Name, string Type);
    internal readonly record struct NavigationProperty(string Name, string TargetType, bool IsCollection);
    internal readonly record struct Resource(string Type, bool IsCollection)
    {
        public string DisplayType => IsCollection ? $"Collection({Type})" : Type;
    }
    internal readonly record struct Key(string Name, string? Alias);
    internal sealed record Operation(bool IsFunction, Resource? Binding, Resource? Result, Parameter[] Parameters);
    internal readonly record struct Parameter(string Name, string Type, bool Nullable = true, bool Optional = false);
    internal sealed record EnumType(string[] Members, bool IsFlags);
    private sealed record EntityType(string? BaseType, bool IsEntity, bool IsAbstract, bool Open, bool HasStream, List<Column> Columns,
        List<(string Name, string Type)> NavigationProperties, List<Key> Keys);
    private sealed record OperationDefinition(string Name, bool IsFunction, bool IsBound)
    {
        public string? ReturnType { get; set; }
        public List<Parameter> Parameters { get; } = [];
    }
    internal sealed record EntityShape(Column[] Columns, NavigationProperty[] NavigationProperties, string Name,
        string? BaseType, bool IsEntity, bool IsAbstract, bool Open, bool HasStream, Key[] Keys);
}
