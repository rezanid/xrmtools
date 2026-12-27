using Microsoft.Language.Xml;
using XrmTools.Environments;
using XrmTools.FetchXml;
using XrmTools.Runtime;
using XrmTools.Runtime.Metadata;

namespace XrmTools.Cli.FetchXml;

internal sealed class FetchXmlMetadataBinding(
    IReadOnlyDictionary<string, DataverseTableSuggestion>? tableNames, Func<string, DataverseTableMetadata?> getTable, Action? requestCatalog = null,
    Func<DataverseChoiceColumn, string, DataverseChoiceOptions?>? getChoices = null,
    Func<string, string, string?>? getDateBehavior = null)
{
    internal static readonly DataverseTableProjection MetadataProjection = new(
        DataverseTableFields.DisplayName | DataverseTableFields.TableType | DataverseTableFields.Description |
        DataverseTableFields.PrimaryIdAttribute,
        DataverseAttributeFields.LogicalName | DataverseAttributeFields.AttributeType | DataverseAttributeFields.AttributeTypeName |
        DataverseAttributeFields.DisplayName | DataverseAttributeFields.Description,
        manyToOneFields: DataverseRelationshipFields.SchemaName | DataverseRelationshipFields.Endpoints,
        oneToManyFields: DataverseRelationshipFields.SchemaName | DataverseRelationshipFields.Endpoints,
        manyToManyFields: DataverseManyToManyFields.SchemaName | DataverseManyToManyFields.Endpoints);

    internal readonly record struct Suggestion(string Name, string? Detail = null, bool Preferred = false, string? Symbol = null,
        string? Label = null, string? LinkAttributes = null);

    internal string? DescribeTable(IXmlElementSyntax element)
    {
        var name = ReadName(element);
        if (GetTable(name) is not { } table)
            return null;
        return DataverseEditorMetadata.DescribeTable(name!, table);
    }

    internal FetchXmlRelationshipChoice[]? RelationshipChoices(string parent, string linked)
    {
        if (GetTable(parent) is not { } table)
            return null;

        var result = new List<FetchXmlRelationshipChoice>();
        var seen = new HashSet<FetchXmlRelationshipLink>();
        foreach (var relation in table.Relations)
        {
            bool forward = relation.ReferencedEntity == parent && relation.ReferencingEntity == linked;
            bool reverse = relation.ReferencingEntity == parent && relation.ReferencedEntity == linked;
            if (forward)
                Add(relation, relation.ReferencingAttribute, relation.ReferencedAttribute,
                    relation.Entity1IntersectAttribute, relation.Entity2IntersectAttribute);
            if (reverse)
                Add(relation, relation.ReferencedAttribute, relation.ReferencingAttribute,
                    relation.Entity2IntersectAttribute, relation.Entity1IntersectAttribute);
        }

        return result.OrderBy(choice => choice.Label, StringComparer.OrdinalIgnoreCase).ToArray();

        void Add(DataverseRelationshipMetadata relation, string? from, string? to, string? parentIntersect, string? linkedIntersect)
        {
            FetchXmlRelationshipLink? link;
            if (relation.Kind == DataverseRelationshipKind.ManyToMany)
            {
                var child = MakeLink(linked, GetTable(linked)?.PrimaryIdAttribute, linkedIntersect);
                link = child is null ? null : MakeLink(relation.IntersectEntityName, parentIntersect, table.PrimaryIdAttribute, child);
            }
            else
                link = MakeLink(linked, from, to);
            if (link is not null && seen.Add(link))
                result.Add(new($"{relation.SchemaName ?? linked} ({link.From} → {link.To})", link));
        }

        static FetchXmlRelationshipLink? MakeLink(string? name, string? from, string? to, FetchXmlRelationshipLink? child = null) =>
            IsIdentifier(name) && IsIdentifier(from) && IsIdentifier(to)
                ? new(name!, from!, to!, child) : null;

        static bool IsIdentifier(string? value) =>
            value is { Length: > 0 } && value.All(character => char.IsAsciiLetterOrDigit(character) || character == '_');
    }

    internal string? DescribeColumn(XmlDocumentSyntax document, FetchXmlCompletionContext context)
    {
        var element = context.Element;
        var attribute = context.AttributeName!;
        var name = ReadValue(element, attribute);
        var table = (element.Name, attribute) switch
        {
            ("link-entity", "from") => ReadName(element),
            ("link-entity", "to") => ReadName(TableOf(element.Parent)),
            _ when IsColumnAttribute(element.Name, attribute) => ColumnTable(document, element),
            _ => null
        };
        if (table is null || name is null || FindColumn(table, name) is not { } column) return null;

        var behavior = DataverseEditorMetadata.NormalizeType(column.ColumnType) == "DateTime"
            ? getDateBehavior?.Invoke(table, name) : null;
        return DataverseEditorMetadata.DescribeColumn(table, name, column, behavior);
    }

    internal DataverseChoiceOptions? GetConditionChoices(XmlDocumentSyntax document, FetchXmlCompletionContext context)
    {
        if (getChoices is null) return null;
        IXmlElementSyntax condition;
        if (context.Kind == FetchXmlCompletionKind.ConditionValue && context.Element.Parent is { } parent &&
            ReadValue(parent, "operator") is "in" or "not-in" or "contain-values" or "not-contain-values")
            condition = parent;
        else if (context is { Kind: FetchXmlCompletionKind.AttributeValue, AttributeName: "value", Element.Name: "condition" } &&
            ReadValue(context.Element, "operator") is "eq" or "ne" or "gt" or "ge" or "lt" or "le")
            condition = context.Element;
        else
            return null;

        var table = ColumnTable(document, condition);
        var column = FindColumn(table, ReadValue(condition, "attribute"));
        return table is not null && column?.LogicalName is { } name &&
            DataverseChoiceOptions.MetadataTypeForColumn(column.ColumnType) is { } metadataType
            ? getChoices(new(table, name), metadataType) : null;
    }

    internal IEnumerable<Suggestion>? CompleteValue(XmlDocumentSyntax document, FetchXmlCompletionContext context, string valuePrefix,
        bool completeLink = false)
    {
        var element = context.Element;
        var attribute = context.AttributeName!;
        var kind = element.Name;
        if (attribute == "name" && kind is "entity" or "link-entity")
        {
            if (tableNames is null)
            {
                requestCatalog?.Invoke();
                return null;
            }
            var parent = ReadName(TableOf(element.Parent));
            var related = kind == "link-entity" ? RelatedTables(parent) : [];
            return completeLink && parent is not null ? CompleteLinks(parent, related, valuePrefix) : tableNames.Values.Select(table =>
                new Suggestion(table.Name, DataverseEditorMetadata.Detail(table.Name, table.DisplayName, table.Type), related.Contains(table.Name), table.Symbol));
        }

        if (attribute == "entityname" && kind is "condition" or "order")
            return ScopeNames(document).Select(entry => new Suggestion(entry.Key, Symbol: "navigation"));

        if (kind == "link-entity" && attribute is "from" or "to")
        {
            var linked = ReadName(element);
            var parent = ReadName(TableOf(element.Parent));
            var otherSide = ReadValue(element, attribute == "from" ? "to" : "from");
            var joins = Joins(parent, linked);
            var preferred = attribute == "from"
                ? joins.Where(join => otherSide is null || join.To == otherSide).Select(join => join.From)
                : joins.Where(join => otherSide is null || join.From == otherSide).Select(join => join.To);
            return Columns(attribute == "from" ? linked : parent, preferred.ToHashSet(StringComparer.Ordinal));
        }

        if (kind == "condition" && attribute == "operator")
        {
            var column = FindColumn(ColumnTable(document, element), ReadValue(element, "attribute"));
            if (column is null)
                return null;
            return FetchXmlGrammar.GetAttributeValues(element, attribute)
                .Where(operation => SupportsOperator(column.ColumnType, operation)).Select(operation => new Suggestion(operation));
        }

        if (kind == "condition" && attribute == "valueof")
        {
            int dot = valuePrefix.IndexOf('.');
            if (dot >= 0)
            {
                var qualifier = valuePrefix[..dot];
                return Columns(ResolveScope(document, qualifier))
                    .Select(column => column with { Name = qualifier + "." + column.Name });
            }

            return Columns(ColumnTable(document, element)).Concat(
                ScopeNames(document).Select(entry => new Suggestion(entry.Key + ".", "Table or link alias", Symbol: "navigation")));
        }

        return IsColumnAttribute(kind, attribute) ? Columns(ColumnTable(document, element)) : null;
    }

    private IEnumerable<Suggestion> CompleteLinks(string parent, HashSet<string> related, string prefix)
    {
        var choices = new Dictionary<string, List<(string From, string To, string? Schema)>>(StringComparer.Ordinal);
        foreach (var relation in GetTable(parent)?.Relations ?? [])
        {
            if (relation.Kind == DataverseRelationshipKind.ManyToMany) continue;
            if (relation.ReferencedEntity == parent)
                Add(relation.ReferencingEntity, relation.ReferencingAttribute, relation.ReferencedAttribute, relation.SchemaName);
            if (relation.ReferencingEntity == parent)
                Add(relation.ReferencedEntity, relation.ReferencedAttribute, relation.ReferencingAttribute, relation.SchemaName);
        }
        foreach (var table in tableNames!.Values)
        {
            if (!DataverseEditorMetadata.MatchesName(table.Name, prefix)) continue;
            if (!choices.TryGetValue(table.Name, out var links))
            {
                yield return new(table.Name, DataverseEditorMetadata.Detail(table.Name, table.DisplayName, table.Type),
                    related.Contains(table.Name), table.Symbol);
                continue;
            }
            var distinct = links.DistinctBy(link => (link.From, link.To)).ToArray();
            foreach (var (from, to, schema) in distinct)
            {
                var label = distinct.Length == 1 ? null : $"{table.Name} via {from} = {to}";
                yield return new(table.Name, schema, true, table.Symbol, label, $" from=\"{from}\" to=\"{to}\"");
            }
        }

        void Add(string? table, string? from, string? to, string? schema)
        {
            if (table is null || !DataverseEditorMetadata.MatchesName(table, prefix) || !IsName(from) || !IsName(to)) return;
            if (!choices.TryGetValue(table, out var links)) choices.Add(table, links = []);
            links.Add((from!, to!, schema));
        }

        static bool IsName(string? name) => name is { Length: > 0 } && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
    }

    internal void Validate(XmlDocumentSyntax document, List<FetchXmlDiagnostic> diagnostics)
    {
        if (document.RootSyntax?.AsNode is not { } root)
            return;

        foreach (var node in root.DescendantNodesAndSelf(node => node is not IXmlElementSyntax { Name: "param" }))
        {
            if (node is not IXmlElementSyntax element)
                continue;

            var kind = element.Name;
            if (kind is "entity" or "link-entity")
            {
                if (ReadName(element) is { } name && tableNames?.ContainsKey(name) == false)
                    Add(element, "name", "FX101", $"Table '{name}' does not exist in the selected environment.");

                if (kind == "link-entity")
                {
                    CheckColumn(element, "from", ReadName(element));
                    CheckColumn(element, "to", ReadName(TableOf(element.Parent)));
                }
            }

            var table = ColumnTable(document, element);
            if (kind == "attribute")
                CheckColumn(element, "name", table);
            else if (kind is "condition" or "order")
                CheckColumn(element, "attribute", table);

            if (kind != "condition")
                continue;

            if (ReadValue(element, "valueof") is { } valueOf)
            {
                int dot = valueOf.IndexOf('.');
                CheckColumn(element, "valueof", dot < 0 ? table : ResolveScope(document, valueOf[..dot]),
                    dot < 0 ? valueOf : valueOf[(dot + 1)..]);
            }

            if (FindColumn(table, ReadValue(element, "attribute")) is not { } column ||
                ReadValue(element, "operator") is not { } operation) continue;
            if (!SupportsOperator(column.ColumnType, operation))
                Add(element, "operator", "FX103", $"Operator '{operation}' is not supported for the '{column.LogicalName}' column.");
            else if (DataverseEditorMetadata.NormalizeType(column.ColumnType) == "DateTime")
                ValidateDateCondition(element, operation, diagnostics);
        }

        void CheckColumn(IXmlElementSyntax element, string attribute, string? table, string? name = null)
        {
            name ??= ReadValue(element, attribute);
            if (name is null || table is null || GetTable(table) is not { Columns.Length: > 0 } metadata)
                return;
            if (!metadata.Columns.Any(column => column.LogicalName == name))
                Add(element, attribute, "FX102", $"Column '{name}' does not exist on table '{table}'.");
        }

        void Add(IXmlElementSyntax element, string attribute, string code, string message) =>
            FetchXmlDocument.AddDiagnostic(diagnostics, element.GetAttribute(attribute)!.ValueNode, code, message);
    }

    private static void ValidateDateCondition(IXmlElementSyntax condition, string operation, List<FetchXmlDiagnostic> diagnostics)
    {
        if (operation is "eq" or "ne" or "lt" or "le" or "gt" or "ge" or "on" or "on-or-before" or "on-or-after")
        {
            if (condition.GetAttribute("value") is { } value) Check(value.Value, value.ValueNode);
        }
        else if (operation is "between" or "not-between" or "in" or "not-in")
        {
            foreach (var child in condition.Elements)
                if (child is XmlElementSyntax { Name: "value" } element && element.Content.Count == 1 &&
                    element.Content[0] is XmlTextSyntax text)
                    Check(text.Value, text);
        }

        void Check(string value, SyntaxNode node)
        {
            if (!value.Contains("{{", StringComparison.Ordinal) && !DataverseDateTime.IsFetchXmlDate(value))
                FetchXmlDocument.AddDiagnostic(diagnostics, node, "FX104",
                    "Expected a date or timestamp, for example 2026-03-01 or 2026-03-01T00:00:00Z.");
        }
    }

    private IEnumerable<Suggestion> Columns(string? table, HashSet<string>? preferred = null) =>
        GetTable(table)?.Columns.Where(column => !string.IsNullOrEmpty(column.LogicalName))
            .Select(column => new Suggestion(column.LogicalName!, column.DisplayName,
                preferred?.Contains(column.LogicalName!) == true, DataverseEditorMetadata.ColumnSymbol(column.ColumnType))) ?? [];

    private DataverseColumnMetadata? FindColumn(string? table, string? name) =>
        name is null ? null : GetTable(table)?.Columns.FirstOrDefault(column => column.LogicalName == name);

    private DataverseTableMetadata? GetTable(string? name) =>
        name is not null && tableNames?.ContainsKey(name) != false ? getTable(name) : null;

    private HashSet<string> RelatedTables(string? parent)
    {
        var related = new HashSet<string>(StringComparer.Ordinal);
        foreach (var relation in GetTable(parent)?.Relations ?? [])
        {
            if (relation.ReferencedEntity == parent && relation.ReferencingEntity is { } referencing)
                related.Add(referencing);
            if (relation.ReferencingEntity == parent && relation.ReferencedEntity is { } referenced)
                related.Add(referenced);
            if (relation.IntersectEntityName is { } intersect)
                related.Add(intersect);
        }
        return related;
    }

    private IEnumerable<(string From, string To)> Joins(string? parent, string? linked)
    {
        if (parent is null || linked is null)
            yield break;

        // FetchXML 'from' names a column on the linked table and 'to' a column on the immediate parent.
        foreach (var relation in GetTable(parent)?.Relations ?? [])
        {
            if (relation.ReferencedAttribute is not { } referenced || relation.ReferencingAttribute is not { } referencing)
                continue;
            if (relation.ReferencedEntity == parent && relation.ReferencingEntity == linked)
                yield return (referencing, referenced);
            if (relation.ReferencingEntity == parent && relation.ReferencedEntity == linked)
                yield return (referenced, referencing);
        }
    }

    private static bool IsColumnAttribute(string element, string attribute) =>
        (element, attribute) is ("attribute", "name") or ("condition" or "order", "attribute");

    private static string? ColumnTable(XmlDocumentSyntax document, IXmlElementSyntax element) =>
        ReadValue(element, "entityname") is { } alias ? ResolveScope(document, alias) : ReadName(TableOf(element.Parent));

    private static string? ResolveScope(XmlDocumentSyntax document, string alias) =>
        ScopeNames(document).FirstOrDefault(entry => entry.Key == alias).Value;

    private static IEnumerable<KeyValuePair<string, string>> ScopeNames(XmlDocumentSyntax document)
    {
        if (document.RootSyntax?.AsNode is not { } root)
            return [];

        return root.DescendantNodes(node => node is not IXmlElementSyntax { Name: "param" }).OfType<IXmlElementSyntax>()
            .Where(element => element.Name is "entity" or "link-entity")
            .Select(element => (Name: ReadName(element), Alias: ReadValue(element, "alias")))
            .Where(entry => entry.Name is not null)
            .GroupBy(entry => entry.Alias ?? entry.Name!, StringComparer.Ordinal)
            .Where(group => group.Take(2).Count() == 1)
            .Select(group => new KeyValuePair<string, string>(group.Key, group.First().Name!));
    }

    private static IXmlElementSyntax? TableOf(IXmlElementSyntax? element)
    {
        while (element is not null && element.Name is not ("entity" or "link-entity"))
            element = element.Parent;
        return element;
    }

    private static string? ReadName(IXmlElementSyntax? element) => element is null ? null : ReadValue(element, "name");

    private static string? ReadValue(IXmlElementSyntax element, string attribute)
    {
        var value = element.GetAttribute(attribute)?.Value;
        return string.IsNullOrWhiteSpace(value) || value.Contains("{{", StringComparison.Ordinal) ? null : value;
    }

    private static bool SupportsOperator(string columnType, string operation)
    {
        var type = DataverseEditorMetadata.NormalizeType(columnType);
        // Restrict only families with a known column type and a specific Dataverse operand requirement.
        if (type is not ("String" or "Memo" or "DateTime" or "Integer" or "BigInt" or "Decimal" or "Double" or "Money" or
            "Picklist" or "State" or "Status" or "Boolean" or "Lookup" or "Customer" or "Owner" or "Uniqueidentifier" or "MultiSelectPicklist"))
            return true;

        if (operation.StartsWith("last-", StringComparison.Ordinal) || operation.StartsWith("this-", StringComparison.Ordinal) ||
            operation.StartsWith("next-", StringComparison.Ordinal) || operation.StartsWith("olderthan-", StringComparison.Ordinal) ||
            operation.Contains("fiscal-", StringComparison.Ordinal))
            return type == "DateTime";

        return operation switch
        {
            "today" or "yesterday" or "tomorrow" or "on" or "on-or-before" or "on-or-after" => type == "DateTime",
            "like" or "not-like" or "begins-with" or "not-begin-with" or "ends-with" or "not-end-with" => type is "String" or "Memo",
            "contain-values" or "not-contain-values" => type == "MultiSelectPicklist",
            "eq-userteams" or "eq-useroruserteams" or "eq-useroruserhierarchy" or "eq-useroruserhierarchyandteams" => type == "Owner",
            _ => true
        };
    }
}
