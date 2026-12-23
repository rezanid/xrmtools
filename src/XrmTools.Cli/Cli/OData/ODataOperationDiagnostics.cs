using System.Globalization;
using System.Text.Json;
using XrmTools.Runtime;
using static XrmTools.Runtime.Metadata.DataverseODataSchema;

namespace XrmTools.Cli;

internal static class ODataOperationDiagnostics
{
    public static ODataUrlError? CheckFunctions(DataverseODataSchema schema, ODataUrlSyntax syntax, string text, int rootIndex)
    {
        for (int i = rootIndex; i < syntax.Path.Count; i++)
        {
            var segment = syntax.Path[i];
            if (segment.Arguments is not { } span ||
                !(span.Slice(text).EndsWith(")") || span.Slice(text).EndsWith("%29")) ||
                i == rootIndex && schema.TryGetResource(segment.Name.Slice(text), out _) ||
                !ODataParameterValues.TryReceiver(schema, syntax, text, rootIndex, i, out var receiver)) continue;

            var signatures = ODataParameterValues.Signatures(schema, segment.Name.Slice(text).ToString(), receiver, function: true).ToArray();
            if (signatures.Length == 0) continue;

            var values = new Dictionary<string, ODataExpression>(StringComparer.Ordinal);
            foreach (var argument in segment.ArgumentExpressions ?? [])
            {
                if (argument is not { Kind: ODataExpressionKind.NamedArgument, Left: { } key, Right: { } value } ||
                    value.Kind == ODataExpressionKind.Missing) return null;
                string name = Decode(key.Head.Slice(text));
                if (!values.TryAdd(name, value)) return new(key.Head, $"Parameter '{name}' is specified more than once.");
            }
            if (CheckSignatures(signatures, values, (parameter, value) => UrlMismatch(schema, parameter, value, text)) is { } message)
                return new(span, message);
        }
        return null;
    }

    public static ODataUrlError? CheckAction(DataverseODataSchema schema, ODataUrlSyntax syntax, string text, int rootIndex, string body)
    {
        int index = syntax.Path.Count - 1;
        if (index < rootIndex || syntax.Path[index].Arguments.HasValue || !body.AsSpan().Trim().StartsWith("{") ||
            !body.AsSpan().TrimEnd().EndsWith("}") ||
            !ODataParameterValues.TryReceiver(schema, syntax, text, rootIndex, index, out var receiver)) return null;

        var target = syntax.Path[index].Name;
        var signatures = ODataParameterValues.Signatures(schema, target.Slice(text).ToString(), receiver, function: false).ToArray();
        if (signatures.Length == 0) return null;
        try
        {
            using var json = JsonDocument.Parse(body);
            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in json.RootElement.EnumerateObject())
                if (!values.TryAdd(property.Name, property.Value))
                    return new(target, $"Parameter '{property.Name}' is specified more than once.");
            var message = CheckSignatures(signatures, values, (parameter, value) =>
                JsonMismatch(schema, parameter.Type, value, parameter.Nullable, parameter.Name));
            return message is null ? null : new(target, message);
        }
        catch (JsonException)
        {
            return null; // The body may still be under construction or contain editor substitutions.
        }
    }

    private static string? CheckSignatures<T>(Operation[] signatures, Dictionary<string, T> values,
        Func<Parameter, T, string?> checkValue)
    {
        var errors = new List<string>();
        foreach (var signature in signatures)
        {
            if (!ODataParameterValues.AcceptsNames(signature, values.Keys)) continue;
            string? error = null;
            foreach (var parameter in signature.Parameters)
            {
                if (values.TryGetValue(parameter.Name, out var value))
                    error = checkValue(parameter, value);
                else if (!parameter.Nullable && !parameter.Optional)
                    error = $"Required parameter '{parameter.Name}' is missing.";
                if (error is not null) break;
            }
            if (error is null) return null;
            errors.Add(error);
        }
        if (errors.Count == 0)
        {
            string? unknown = values.Keys.FirstOrDefault(name => signatures.All(signature =>
                !Array.Exists(signature.Parameters, parameter => parameter.Name == name)));
            return unknown is null ? "The supplied parameters do not match any overload."
                : $"Unknown parameter '{unknown}'.";
        }
        return errors.All(error => error == errors[0]) ? errors[0] : "No overload accepts the supplied parameter values.";
    }

    private static string? UrlMismatch(DataverseODataSchema schema, Parameter parameter, ODataExpression expression, string text)
    {
        string value = Decode(expression.Span.Slice(text));
        if (expression.Kind == ODataExpressionKind.Placeholder || value.StartsWith('@') || value.Contains("{{", StringComparison.Ordinal))
            return null;
        if (value == "null") return parameter.Nullable ? null : Expected(parameter.Name, parameter.Type);
        if (schema.GetEnum(parameter.Type) is { } definition)
        {
            int quote = value.IndexOf('\'');
            if (quote > 0 && value.EndsWith('\'') && quote < value.Length - 1 &&
                ReferenceEquals(schema.FindEnum(value.AsSpan(0, quote)), definition) &&
                IsEnumValue(definition, value[(quote + 1)..^1]))
                return null;
            return Expected(parameter.Name, parameter.Type);
        }
        bool valid = parameter.Type switch
        {
            "Edm.Boolean" => value is "true" or "false",
            "Edm.Guid" => Guid.TryParseExact(value, "D", out _),
            "Edm.String" => value.Length >= 2 && value[0] == '\'' && value[^1] == '\'',
            "Edm.Int32" => int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _),
            "Edm.Date" or "Edm.DateTimeOffset" => DataverseDateTime.MatchesEdmLiteral(value, parameter.Type),
            _ => true
        };
        return valid ? null : Expected(parameter.Name, parameter.Type);
    }

    private static string? JsonMismatch(DataverseODataSchema schema, string type, JsonElement value, bool nullable, string path)
    {
        if (value.ValueKind == JsonValueKind.String && value.GetString()!.Contains("{{", StringComparison.Ordinal))
            return null;
        if (ODataParameterValues.TryCollectionElement(type, out string element))
        {
            if (value.ValueKind != JsonValueKind.Array) return Expected(path, type);
            foreach (var item in value.EnumerateArray())
                if (JsonMismatch(schema, element, item, nullable, path + "[]") is { } error) return error;
            return null;
        }
        if (value.ValueKind == JsonValueKind.Null) return nullable ? null : Expected(path, type);
        if (schema.GetEnum(type) is { } definition)
            return value.ValueKind == JsonValueKind.String && IsEnumValue(definition, value.GetString()!) ? null : Expected(path, type);
        if (schema.GetShape(type) is not null)
        {
            if (value.ValueKind != JsonValueKind.Object) return Expected(path, type);
            string? declared = value.TryGetProperty("@odata.type", out var tag) && tag.ValueKind == JsonValueKind.String ? tag.GetString() : null;
            var shape = ODataParameterValues.ResolveShape(schema, type, declared)!;
            foreach (var property in value.EnumerateObject())
                foreach (var column in shape.Columns)
                    if (column.Name == property.Name &&
                        JsonMismatch(schema, column.Type, property.Value, nullable: true, path + "." + property.Name) is { } error)
                        return error;
            return null;
        }
        bool valid = type switch
        {
            "Edm.Boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "Edm.String" => value.ValueKind == JsonValueKind.String,
            "Edm.Guid" => value.ValueKind == JsonValueKind.String && value.TryGetGuid(out _),
            "Edm.Int32" => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _),
            "Edm.Date" or "Edm.DateTimeOffset" => value.ValueKind == JsonValueKind.String &&
                DataverseDateTime.MatchesEdmLiteral(value.GetString(), type),
            _ => true
        };
        return valid ? null : Expected(path, type);
    }

    private static bool IsEnumValue(EnumType definition, string value) =>
        definition.Members.Contains(value, StringComparer.Ordinal) || definition.IsFlags && value.Contains(',') &&
        value.Split(',', StringSplitOptions.TrimEntries).All(member => definition.Members.Contains(member, StringComparer.Ordinal));

    private static string Expected(string name, string type) => $"Parameter '{name}' expects a value of type '{type}'.";

    private static string Decode(ReadOnlySpan<char> text) => Uri.UnescapeDataString(text.ToString());
}
