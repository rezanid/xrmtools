namespace XrmTools.CodeGeneration;

using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis.CSharp;
using XrmTools.Environments;

public sealed record EntityPrefixReplacement(ImmutableArray<string> Prefixes, string? ReplaceWith);

public sealed record EntityNamedAttribute(DataverseColumnMetadata Metadata, string Name);

public sealed record EntityNamedTable(
    GenerationEntityDeclaration Declaration,
    DataverseTableMetadata Metadata,
    string Name,
    ImmutableArray<EntityNamedAttribute> Attributes);

public sealed record EntityNamedProject(ImmutableArray<EntityNamedTable> Entities);

/// <summary>Resolves metadata schema names without mutating the session's cached metadata.</summary>
public static class EntityGenerationNaming
{
    public static GenerationResult<EntityNamedProject> ResolveProject(
        IEnumerable<(GenerationEntityDeclaration Declaration, DataverseTableMetadata Metadata)> entities,
        IReadOnlyList<EntityPrefixReplacement> replacements,
        string? enclosingCollisionSuffix = null)
    {
        ArgumentNullException.ThrowIfNull(entities);
        ArgumentNullException.ThrowIfNull(replacements);
        var result = ImmutableArray.CreateBuilder<EntityNamedTable>();
        var names = new Dictionary<string, EntityNamedTable>(StringComparer.Ordinal);
        foreach (var (declaration, metadata) in entities)
        {
            var resolved = Resolve(declaration, metadata, replacements, enclosingCollisionSuffix);
            if (resolved.Value is not { } table)
                return new(null, resolved.Diagnostics);
            if (names.TryGetValue(table.Name, out var previous))
                return GenerationResult<EntityNamedProject>.Failure("entity.naming_invalid",
                    $"Table '{previous.Declaration.LogicalName}' (schema '{previous.Metadata.SchemaName}', " +
                    $"source '{previous.Declaration.SourcePath}') and table '{declaration.LogicalName}' " +
                    $"(schema '{metadata.SchemaName}', source '{declaration.SourcePath}') normalize to '{table.Name}' " +
                    $"({FormatConfiguration(replacements, enclosingCollisionSuffix)}).");
            names.Add(table.Name, table);
            result.Add(table);
        }
        return GenerationResult<EntityNamedProject>.Success(new(result.ToImmutable()));
    }

    public static GenerationResult<EntityNamedTable> Resolve(
        GenerationEntityDeclaration declaration,
        DataverseTableMetadata metadata,
        IReadOnlyList<EntityPrefixReplacement> replacements,
        string? enclosingCollisionSuffix = null)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(replacements);
        if (metadata.ColumnsState != DataverseMetadataCollectionState.Present)
            return Failure($"Table '{declaration.LogicalName}' has no complete attribute projection.");
        if (!string.Equals(declaration.LogicalName, metadata.LogicalName, StringComparison.OrdinalIgnoreCase))
            return Failure($"Table metadata does not match declaration '{declaration.LogicalName}'.");
        if (string.IsNullOrEmpty(metadata.SchemaName))
            return Failure($"Table '{declaration.LogicalName}' has no schema name.");

        string configuration = FormatConfiguration(replacements, enclosingCollisionSuffix);
        string typeName = Format(metadata.SchemaName, replacements);
        if (!SyntaxFacts.IsValidIdentifier(typeName))
            return Failure($"Table '{declaration.LogicalName}' schema '{metadata.SchemaName}' normalizes to invalid identifier '{typeName}' ({configuration}).");
        if (typeName == "Meta")
            return Failure($"Table '{declaration.LogicalName}' schema '{metadata.SchemaName}' and generated nested type 'Meta' " +
                $"both use identifier 'Meta' ({configuration}).");

        var selectedNames = declaration.AttributeNames.IsEmpty ? null :
            declaration.AttributeNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (selectedNames is null && metadata.Columns.Any(column => column.IsValidForRead is null))
            return Failure($"Table '{declaration.LogicalName}' contains attributes without read-validity metadata; the default selection cannot be determined.");
        var columns = metadata.Columns.Where(column => selectedNames is null
                ? column.IsValidForRead == true && column.AttributeOf is null
                : column.LogicalName is not null && selectedNames.Contains(column.LogicalName))
            .ToArray();
        if (selectedNames is not null)
        {
            var present = columns.Where(column => column.LogicalName is not null)
                .Select(column => column.LogicalName!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var missing = selectedNames.Except(present, StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase).ToArray();
            if (missing.Length != 0)
                return Failure($"Table '{declaration.LogicalName}' did not return selected attributes: {string.Join(", ", missing)}.");
        }

        var entries = new List<(DataverseColumnMetadata Metadata, string Name)>(columns.Length);
        foreach (var column in columns)
        {
            if (string.IsNullOrEmpty(column.LogicalName) || string.IsNullOrEmpty(column.SchemaName))
                return Failure($"Table '{declaration.LogicalName}' contains an attribute without a logical or schema name.");
            string name = Format(column.SchemaName, replacements);
            if (!SyntaxFacts.IsValidIdentifier(name))
                return Failure($"Attribute '{column.LogicalName}' schema '{column.SchemaName}' normalizes to invalid identifier '{name}' ({configuration}).");
            entries.Add((column, name));
        }

        var originalNames = new Dictionary<string, DataverseColumnMetadata>(StringComparer.Ordinal);
        foreach (var entry in entries.Where(item => IsEmitted(item.Metadata))
            .OrderBy(item => item.Metadata.LogicalName, StringComparer.Ordinal))
        {
            if (originalNames.TryGetValue(entry.Name, out var previous))
                return Failure($"Attribute '{previous.LogicalName}' (schema '{previous.SchemaName}') and " +
                    $"attribute '{entry.Metadata.LogicalName}' (schema '{entry.Metadata.SchemaName}') " +
                    $"normalize to '{entry.Name}' ({configuration}).");
            originalNames.Add(entry.Name, entry.Metadata);
        }

        var used = entries.Select(entry => entry.Name).ToHashSet(StringComparer.Ordinal);
        used.Add(typeName);
        string suffix = string.IsNullOrWhiteSpace(enclosingCollisionSuffix) ? "Value" : enclosingCollisionSuffix.Trim();
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (!string.Equals(entry.Name, typeName, StringComparison.Ordinal))
                continue;
            string candidate = typeName + suffix;
            int index = 1;
            while (used.Contains(candidate))
                candidate = typeName + suffix + (index++).ToString(CultureInfo.InvariantCulture);
            if (!SyntaxFacts.IsValidIdentifier(candidate))
                return Failure($"Attribute '{entry.Metadata.LogicalName}' collision suffix produces invalid identifier '{candidate}' ({configuration}).");
            entries[i] = (entry.Metadata, candidate);
            used.Add(candidate);
        }

        var names = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Meta"] = $"generated nested type '{typeName}.Meta'"
        };
        foreach (var entry in entries.Where(item => IsEmitted(item.Metadata))
            .OrderBy(item => item.Metadata.LogicalName, StringComparer.Ordinal))
        {
            var source = $"attribute '{entry.Metadata.LogicalName}' (schema '{entry.Metadata.SchemaName}')";
            if (names.TryGetValue(entry.Name, out var previous))
                return Failure($"{previous} and {source} normalize to '{entry.Name}' ({configuration}).");
            names.Add(entry.Name, source);
        }
        var fieldNames = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Fields"] = "generated enclosing type 'Fields'",
            ["Get"] = "generated method 'Get'",
            ["GetAll"] = "generated method 'GetAll'",
            ["TryGet"] = "generated method 'TryGet'"
        };
        if (entries.Count >= 32)
            fieldNames.Add("_fieldMap", "generated field '_fieldMap'");
        foreach (var entry in entries.Where(item => IsEmitted(item.Metadata))
            .OrderBy(item => item.Metadata.LogicalName, StringComparer.Ordinal))
        {
            string source = $"attribute '{entry.Metadata.LogicalName}' (schema '{entry.Metadata.SchemaName}')";
            if (fieldNames.TryGetValue(entry.Name, out var existing))
                return Failure($"{existing} and {source} normalize to '{entry.Name}' ({configuration}).");
            fieldNames.Add(entry.Name, source);
            if (entry.Metadata.AttributeType is "Lookup" or "Customer")
            {
                string targetsName = entry.Name + "Targets";
                string targetsSource = $"lookup targets for {source}";
                if (fieldNames.TryGetValue(targetsName, out existing))
                    return Failure($"{existing} and {targetsSource} normalize to '{targetsName}' ({configuration}).");
                fieldNames.Add(targetsName, targetsSource);
            }
        }
        return GenerationResult<EntityNamedTable>.Success(new(declaration, metadata, typeName,
            entries.OrderBy(entry => entry.Metadata.LogicalName, StringComparer.Ordinal)
                .Select(entry => new EntityNamedAttribute(entry.Metadata, entry.Name)).ToImmutableArray()));
    }

    internal static string Format(string schemaName, IReadOnlyList<EntityPrefixReplacement> replacements)
    {
        string result = schemaName;
        foreach (var replacement in replacements)
            foreach (var prefix in replacement.Prefixes)
                if (!string.IsNullOrEmpty(prefix) && result.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    result = (string.IsNullOrWhiteSpace(replacement.ReplaceWith) ? "" : replacement.ReplaceWith) + result[prefix.Length..];
                    break;
                }
        return result.Length != 0 && char.IsLower(result[0])
            ? char.ToUpperInvariant(result[0]) + result[1..] : result;
    }

    private static bool IsEmitted(DataverseColumnMetadata column) =>
        column.IsPrimaryId != true && column.AttributeType != "EntityName" &&
        (column.IsValidForCreate == true || column.IsValidForUpdate == true || column.IsValidForRead == true);

    private static string FormatConfiguration(IReadOnlyList<EntityPrefixReplacement> replacements, string? suffix) =>
        $"prefix replacements [{string.Join("; ", replacements.Select(item =>
            $"'{string.Join(",", item.Prefixes)}' -> '{item.ReplaceWith ?? ""}'"))}], " +
        $"enclosing suffix '{(string.IsNullOrWhiteSpace(suffix) ? "Value" : suffix.Trim())}'";

    private static GenerationResult<EntityNamedTable> Failure(string message) =>
        GenerationResult<EntityNamedTable>.Failure("entity.naming_invalid", message);
}
