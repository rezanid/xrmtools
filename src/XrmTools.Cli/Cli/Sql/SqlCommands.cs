namespace XrmTools.Cli.Sql;

using System.Text.Json;
using XrmTools.Connections;
using XrmTools.FetchXml;
using XrmTools.Runtime.Metadata;
using XrmTools.Sql;

internal sealed class SqlCommands(Lazy<IEnvironmentProfileStore> profiles, Lazy<BackendConnections> connections)
{
    private static readonly JsonSerializerOptions PlanJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };
    private static readonly CliArgument[] QuerySource = [CliArgument.QueryFile];
    private static readonly CliOutput Explanation = new("json", """
        {"type":"object","properties":{"schemaVersion":{"type":"integer"},"kind":{"type":"string"},"rootId":{"type":"integer"},"operators":{"type":"array","items":{"type":"object"}},"columns":{"type":"array","items":{"type":"object"}},"environment":{"type":"string"}},"required":["schemaVersion","kind","rootId","operators","columns","environment"]}
        """);

    internal CliGroup Group(Func<CommandContext, Task> serve) => new("sql", "Work with Dataverse SQL queries.",
        [new("validate", "Validate a Dataverse SQL query.", QuerySource, [CliOption.Environment, CliOption.Query, CliOption.RepeatedParameter],
             context => RunAsync(context, "validate"), [CliOutput.Text], HasQuerySource: true),
         new("explain", "Describe the planned Dataverse request without retrieving rows.", QuerySource,
             [CliOption.Environment, CliOption.Query, CliOption.Format(Explanation), CliOption.RepeatedParameter],
             context => RunAsync(context, "explain"), [Explanation], HasQuerySource: true),
         new("translate", "Print the planned FetchXML without retrieving rows.", QuerySource,
             [CliOption.Environment, CliOption.Query, new("--to", "<language>", "Select the translation language.", Required: true, Choices: ["fetchxml"]),
                 CliOption.RepeatedParameter], context => RunAsync(context, "translate"), [CliOutput.Xml], HasQuerySource: true),
         new("run", "Run one read-only Dataverse SQL query and stream JSON results.", QuerySource,
             [CliOption.Environment, CliOption.Query, CliOption.Format(CliOutput.Rows), CliOption.RepeatedParameter],
             context => RunAsync(context, "run"), [CliOutput.Rows], HasQuerySource: true),
         new("lsp", "Run the Dataverse SQL language server over standard I/O.", [], [CliOption.Stdio], serve)], Category: "Queries");

    private async Task RunAsync(CommandContext context, string action)
    {
        var token = context.CancellationToken;
        var source = await context.ReadQueryAsync();
        EnvironmentProfile? profile = null;
        try
        {
            var query = SqlQueryService.ParseAndValidate(source);
            if (action == "translate" && query.Having is { } having)
                throw new DataverseSqlException("HAVING runs after the FetchXML request. Use sql explain to see the full plan.", having.Alias.Offset);
            var parameters = ReadParameters(context.GetRepeatedValues("--param"));
            var explicitProfile = context.Options.GetValueOrDefault("--env");
            if (action == "validate" && parameters is null && explicitProfile is null &&
                await profiles.Value.GetCurrentNameAsync(token) is null)
            {
                await context.WriteLineAsync("SQL syntax is valid. Dataverse metadata is unavailable without an environment.");
                return;
            }
            profile = await EnvironmentCommands.FindProfileAsync(profiles.Value, context, explicitProfile);
            var selected = profile;
            var metadataSession = connections.Value.OpenMetadataSession(selected, token);
            if (action == "validate" && parameters is null)
            {
                await SqlQueryService.ValidateValidatedAsync(query, metadataSession, token);
                await context.WriteLineAsync("Dataverse SQL is valid.");
                return;
            }
            var prepared = await SqlQueryService.PrepareValidatedAsync(source, query, metadataSession, token, parameters);
            switch (action)
            {
                case "validate":
                    await context.WriteLineAsync("Dataverse SQL is valid.");
                    break;
                case "explain":
                    await context.WriteLineAsync(JsonSerializer.Serialize(prepared.Explain(profile.Name), PlanJson));
                    break;
                case "translate":
                    await context.WriteLineAsync(prepared.Translation.FetchXml);
                    break;
                case "run":
                    await FetchXmlResultExport.WriteAllAsync(context.Output, FetchXmlExportFormat.Json,
                        SqlQueryService.Start(prepared, connections.Value, profile), null, token);
                    break;
            }
        }
        catch (DataverseSqlException error)
        {
            var (line, character) = SqlTextPosition.Get(source, error.Offset);
            var sourceName = context.Argument switch { null => "<query>", "-" => "<stdin>", var file => file };
            throw new ConnectionConfigurationException($"{sourceName}({line + 1},{character + 1}): {error.Message}");
        }
        catch (SignInRequiredException)
        {
            throw new ConnectionException(profile?.AppAuthentication is null
                ? $"Run 'xrmtools env login --env {profile?.Name}' and retry."
                : "Dataverse rejected the application token.");
        }
        catch (HttpRequestException)
        {
            throw new ConnectionException("The Dataverse HTTP request failed while processing SQL.");
        }
    }

    private static Dictionary<string, string>? ReadParameters(IReadOnlyList<string> arguments)
    {
        if (arguments.Count == 0) return null;
        var values = new Dictionary<string, string>(arguments.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var argument in arguments)
        {
            var separator = argument.IndexOf('=');
            if (separator <= 0) throw new ConnectionConfigurationException("Use --param name=value for each SQL parameter.");
            var name = argument[..separator];
            if (!values.TryAdd(name, argument[(separator + 1)..]))
                throw new ConnectionConfigurationException($"SQL parameter @{name} was supplied more than once.");
        }
        return values;
    }
}
