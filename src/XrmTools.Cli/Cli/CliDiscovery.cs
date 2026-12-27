using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace XrmTools.Cli;

internal static class CliDiscovery
{
    private const string SchemaDraft = "https://json-schema.org/draft/2020-12/schema";

    internal static string Help(string path, CliGroup[] groups, CliGroup? group, CliCommand? command)
    {
        var text = new StringBuilder();
        if (group is null)
            text.AppendLine("Xrm Tools CLI").AppendLine();
        text.Append("Usage: ").Append(path);
        if (command is null)
            text.Append(group is null ? " <resource> <action>" : " <action>");
        else
        {
            foreach (var argument in command.Arguments)
                text.Append(' ').Append(argument.Usage);
            if (command.Options.Length != 0)
                text.Append(" [options]");
        }
        text.AppendLine().AppendLine();
        if (group is null)
        {
            foreach (var category in groups.Where(resource => resource.Category is not null).GroupBy(resource => resource.Category))
            {
                text.Append(category.Key).AppendLine(":");
                foreach (var resource in category)
                    text.Append("  ").Append(resource.Name.PadRight(14)).AppendLine(resource.Description);
                text.AppendLine();
            }
        }
        else if (command is null)
        {
            text.AppendLine(group.Description).AppendLine().AppendLine("Actions:");
            foreach (var action in group.Commands)
                if (action.Outputs is not null)
                    text.Append("  ").Append(action.Name.PadRight(14)).AppendLine(action.Description);
            text.AppendLine();
        }
        else
        {
            text.AppendLine(command.Description).AppendLine();
            if (command.Arguments.Length != 0)
            {
                text.AppendLine("Arguments:");
                foreach (var argument in command.Arguments)
                {
                    text.Append("  ").Append(argument.Usage.PadRight(24)).Append(argument.Description);
                    if (argument.Pattern is not null)
                        text.Append(" Pattern: ").Append(argument.Pattern);
                    text.AppendLine();
                }
                if (command.HasQuerySource)
                    text.Append("  ").AppendLine(CliParser.QuerySourceError);
                text.AppendLine();
            }
            if (command.Outputs is { Length: > 0 } outputs)
                text.Append("Output formats: ").AppendJoin(", ", outputs.Select(output => output.Format)).AppendLine().AppendLine();
            if (command.Options.Length != 0)
            {
                text.AppendLine("Options:");
                foreach (var option in command.Options)
                    AppendOption(text, option);
                text.AppendLine();
            }
        }
        text.AppendLine("Discovery:");
        AppendOption(text, CliOption.Help);
        AppendOption(text, CliOption.Version);
        if (command?.Outputs is not null)
            AppendOption(text, CliOption.Schema);
        text.AppendLine("  --help -f json          Show machine-readable help.");
        return text.ToString();
    }

    private static void AppendOption(StringBuilder text, CliOption option)
    {
        text.Append("  ").Append(option.Syntax.PadRight(24)).Append(' ').Append(option.Description);
        if (option.Required)
            text.Append(" Required.");
        if (option.Repeatable)
            text.Append(" Repeatable.");
        if (option.Choices is not null)
            text.Append(" Values: ").AppendJoin(", ", option.Choices).Append('.');
        if (option.NonnegativeInteger)
            text.Append(" Must be a nonnegative integer.");
        text.AppendLine();
    }

    internal static string JsonHelp(CliGroup[] groups, CliGroup? group, CliCommand? command)
    {
        var buffer = new ArrayBufferWriter<byte>(command is not null ? 2048 : group is null ? 16384 : 4096);
        using var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        if (command is not null)
            WriteCommand(json, group!.Name, command);
        else if (group is not null)
            WriteGroup(json, group);
        else
        {
            json.WriteStartObject();
            json.WriteString("name", "xrmtools");
            json.WriteString("description", "Xrm Tools CLI");
            WriteDiscoveryOptions(json, schema: false);
            json.WriteStartArray("resources");
            foreach (var resource in groups)
                if (resource.Category is not null)
                    WriteGroup(json, resource);
            json.WriteEndArray();
            json.WriteEndObject();
        }
        json.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteGroup(Utf8JsonWriter json, CliGroup group)
    {
        json.WriteStartObject();
        json.WriteString("name", group.Name);
        json.WriteString("description", group.Description);
        if (group.Category is not null)
            json.WriteString("category", group.Category);
        WriteDiscoveryOptions(json, schema: false);
        json.WriteStartArray("commands");
        foreach (var command in group.Commands)
            if (command.Outputs is not null)
                WriteCommand(json, group.Name, command);
        json.WriteEndArray();
        json.WriteEndObject();
    }

    private static void WriteCommand(Utf8JsonWriter json, string resource, CliCommand command)
    {
        json.WriteStartObject();
        json.WriteString("name", command.Name);
        json.WriteString("resource", resource);
        json.WriteString("description", command.Description);
        WriteDiscoveryOptions(json, command.Outputs is not null);
        json.WriteStartArray("arguments");
        foreach (var argument in command.Arguments)
        {
            json.WriteStartObject();
            json.WriteString("name", argument.Name);
            json.WriteBoolean("required", argument.Required);
            json.WritePropertyName("schema");
            WriteValueSchema(json, argument.Description, argument.Pattern);
            json.WriteEndObject();
        }
        json.WriteEndArray();
        json.WriteStartArray("options");
        foreach (var option in command.Options)
            WriteOption(json, option);
        json.WriteEndArray();
        if (command.HasQuerySource)
        {
            json.WriteStartArray("constraints");
            json.WriteStringValue(CliParser.QuerySourceError);
            json.WriteEndArray();
        }
        json.WriteStartArray("formats");
        foreach (var output in command.Outputs ?? [])
            json.WriteStringValue(output.Format);
        json.WriteEndArray();
        if (command.Outputs is { Length: > 0 } outputs)
        {
            json.WriteStartObject("defaults");
            json.WriteString("terminal", outputs[0].Format);
            json.WriteString("redirected", CliResults.SelectFormat(outputs, null, null, redirected: true));
            json.WriteEndObject();
        }
        json.WriteEndObject();
    }

    private static void WriteDiscoveryOptions(Utf8JsonWriter json, bool schema)
    {
        json.WriteStartArray("discoveryOptions");
        WriteOption(json, CliOption.Help);
        WriteOption(json, CliOption.Version);
        if (schema)
            WriteOption(json, CliOption.Schema);
        WriteOption(json, CliOption.DiscoveryFormat);
        json.WriteEndArray();
    }

    private static void WriteOption(Utf8JsonWriter json, CliOption option)
    {
        json.WriteStartObject();
        json.WriteString("name", option.Name);
        if (option.ShortName is not null)
            json.WriteString("shortName", option.ShortName);
        if (option.ValueLabel is not null)
            json.WriteString("valueLabel", option.ValueLabel);
        json.WriteBoolean("required", option.Required);
        json.WriteBoolean("repeatable", option.Repeatable);
        json.WritePropertyName("schema");
        WriteOptionSchema(json, option);
        json.WriteEndObject();
    }

    internal static string Schema(CliCommand command)
    {
        var buffer = new ArrayBufferWriter<byte>(2048);
        using var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        json.WriteStartObject();
        json.WriteStartObject("input");
        json.WriteString("$schema", SchemaDraft);
        json.WriteString("type", "object");
        json.WriteBoolean("additionalProperties", false);
        json.WriteStartObject("properties");
        foreach (var argument in command.Arguments)
        {
            json.WritePropertyName(argument.Name);
            WriteValueSchema(json, argument.Description, argument.Pattern);
        }
        foreach (var option in command.Options)
        {
            json.WritePropertyName(option.Name.AsSpan(2));
            WriteOptionSchema(json, option);
        }
        json.WriteEndObject();
        json.WriteStartArray("required");
        foreach (var argument in command.Arguments)
            if (argument.Required)
                json.WriteStringValue(argument.Name);
        foreach (var option in command.Options)
            if (option.Required)
                json.WriteStringValue(option.Name.AsSpan(2));
        json.WriteEndArray();
        if (command.HasQuerySource)
        {
            json.WriteStartArray("oneOf");
            WriteRequiredProperty(json, command.Arguments[0].Name);
            WriteRequiredProperty(json, CliOption.Query.Name[2..]);
            json.WriteEndArray();
        }
        if (command.Options.Contains(CliOption.IncludeMeta))
        {
            json.WritePropertyName("allOf");
            json.WriteRawValue("""[{"if":{"required":["include-meta","format"]},"then":{"properties":{"format":{"const":"json"}}}}]""");
        }
        json.WriteEndObject();
        json.WriteStartObject("output");
        json.WriteString("$schema", SchemaDraft);
        json.WriteStartObject("$defs");
        foreach (var result in command.Outputs!)
        {
            json.WritePropertyName(result.Format);
            json.WriteRawValue(result.Schema);
        }
        var hasMeta = command.Options.Contains(CliOption.IncludeMeta);
        if (hasMeta)
        {
            json.WriteStartObject("jsonEnvelope");
            json.WriteString("type", "object");
            json.WriteStartObject("properties");
            json.WritePropertyName("data");
            json.WriteRawValue("""{"$ref":"#/$defs/json"}""");
            json.WritePropertyName("meta");
            json.WriteRawValue(CliResults.MetaSchema);
            json.WriteEndObject();
            json.WritePropertyName("required");
            json.WriteRawValue("""["data","meta"]""");
            json.WriteBoolean("additionalProperties", false);
            json.WriteEndObject();
        }
        json.WriteEndObject();
        json.WriteStartArray("anyOf");
        foreach (var result in command.Outputs!)
        {
            json.WriteStartObject();
            json.WriteString("$ref", $"#/$defs/{result.Format}");
            json.WriteEndObject();
        }
        if (hasMeta)
            json.WriteRawValue("""{"$ref":"#/$defs/jsonEnvelope"}""");
        json.WriteEndArray();
        json.WriteEndObject();
        json.WriteStartObject("error");
        json.WriteString("$schema", SchemaDraft);
        json.WriteStartArray("allOf");
        json.WriteRawValue(CliErrors.Schema);
        json.WriteEndArray();
        json.WriteEndObject();
        json.WriteEndObject();
        json.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteRequiredProperty(Utf8JsonWriter json, string name)
    {
        json.WriteStartObject();
        json.WriteStartArray("required");
        json.WriteStringValue(name);
        json.WriteEndArray();
        json.WriteEndObject();
    }

    private static void WriteOptionSchema(Utf8JsonWriter json, CliOption option)
    {
        if (option.Repeatable)
        {
            json.WriteStartObject();
            json.WriteString("type", "array");
            json.WriteNumber("minItems", 1);
            json.WritePropertyName("items");
        }
        WriteValueSchema(json, option.Description, option.Pattern, option.Choices,
            option.ValueLabel is null, option.NonnegativeInteger);
        if (option.Repeatable)
            json.WriteEndObject();
    }

    private static void WriteValueSchema(Utf8JsonWriter json, string description, string? pattern,
        string[]? choices = null, bool flag = false, bool number = false)
    {
        json.WriteStartObject();
        json.WriteString("type", flag ? "boolean" : number ? "integer" : "string");
        json.WriteString("description", description);
        if (flag)
            json.WriteBoolean("const", true);
        else if (number)
        {
            json.WriteNumber("minimum", 0L);
            json.WriteNumber("maximum", long.MaxValue);
        }
        else
        {
            json.WriteString("pattern", pattern ?? @"\S");
            if (choices is not null)
            {
                json.WriteStartArray("enum");
                foreach (var choice in choices)
                    json.WriteStringValue(choice);
                json.WriteEndArray();
            }
        }
        json.WriteEndObject();
    }
}
