using System.Text.Json;
using static XrmTools.Runtime.Metadata.DataverseODataSchema;

namespace XrmTools.Cli;

internal static class ODataParameterValues
{
    public static QueryCompletion[] Complete(DataverseODataSchema schema, IEnumerable<string> types,
        string prefix, UrlSpan replacement, bool json)
    {
        var items = new List<QueryCompletion>();
        var edits = new HashSet<string>(StringComparer.Ordinal);
        foreach (string type in types.Distinct(StringComparer.Ordinal))
        {
            if (type == "Edm.Boolean")
            {
                Add("true", "true", "true", type);
                Add("false", "false", "false", type);
            }
            else if (schema.GetEnum(type) is { } definition)
            {
                bool matchMember = definition.Members.Any(member => member.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
                int quote = json ? -1 : prefix.IndexOf('\'');
                string? qualifier = quote > 0 && ReferenceEquals(schema.FindEnum(prefix.AsSpan(0, quote)), definition)
                    ? prefix[..quote] : null;
                foreach (string member in definition.Members)
                {
                    string edit = json ? JsonSerializer.Serialize(member, ODataLanguageServer.ProtocolJson.Default.String) : $"{type}'{member}'";
                    string filter = matchMember ? member : qualifier is not null ? $"{qualifier}'{member}'"
                        : quote == 0 ? $"'{member}'" : edit;
                    Add(member, edit, filter, type);
                    if (items.Count == ODataCompletionContext.Limit) break;
                }
            }
            if (items.Count == ODataCompletionContext.Limit) break;
        }
        return items.ToArray();

        void Add(string name, string edit, string filter, string type)
        {
            if (items.Count == ODataCompletionContext.Limit || !filter.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                !edits.Add(edit)) return;
            items.Add(new(name, type, replacement, edit, Kind: 12, FilterText: filter));
        }
    }

    public static IEnumerable<Operation> Signatures(DataverseODataSchema schema, string name, Resource? receiver, bool function) =>
        schema.GetOperations(Uri.UnescapeDataString(name), serviceRoot: receiver is null)
            .Where(operation => operation.IsFunction == function && schema.MatchesReceiver(operation, receiver));

    public static bool AcceptsNames(Operation operation, IEnumerable<string> names) =>
        names.All(name => Array.Exists(operation.Parameters, parameter => parameter.Name == name));

    public static bool TryReceiver(DataverseODataSchema schema, ODataUrlSyntax syntax, string text, int rootIndex,
        int segmentIndex, out Resource? receiver)
    {
        receiver = null;
        return segmentIndex == rootIndex ||
            (new ODataSchemaBinding(schema, text).BindPath(syntax, rootIndex, segmentIndex, out receiver) is null && receiver.HasValue);
    }

    public static bool TryCollectionElement(string type, out string element)
    {
        bool collection = type.StartsWith("Collection(", StringComparison.Ordinal) && type.EndsWith(')');
        element = collection ? type[11..^1] : "";
        return collection;
    }

    public static EntityShape? ResolveShape(DataverseODataSchema schema, string type, string? declaredType)
    {
        if (declaredType is not null && schema.TryGetShape(declaredType.TrimStart('#'), out var actual) && actual is not null &&
            schema.IsAssignableTo(actual.Name, type))
            return actual;
        return schema.GetShape(type);
    }
}
