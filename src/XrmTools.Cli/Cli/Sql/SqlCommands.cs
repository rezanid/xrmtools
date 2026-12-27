namespace XrmTools.Cli.Sql;

using XrmTools.Connections;
using XrmTools.FetchXml;
using XrmTools.Runtime.Metadata;
using XrmTools.Sql;

internal sealed class SqlCommands(Lazy<IEnvironmentProfileStore> profiles, Lazy<BackendConnections> connections)
{
    private static readonly CliArgument[] QuerySource = [CliArgument.QueryFile];
    private static readonly CliOutput Explanation = new("json", """
        {"type":"object","properties":{"schemaVersion":{"type":"integer"},"kind":{"type":"string"},"rootId":{"type":"integer"},"operators":{"type":"array","items":{"type":"object"}},"columns":{"type":"array","items":{"type":"object"}},"environment":{"type":"string"}},"required":["schemaVersion","kind","rootId","operators","columns","environment"]}
        """);
    private static readonly CliOutput Translation = new("json", """
        {"type":"object","properties":{"fetchXml":{"type":"string","contentMediaType":"application/xml"}},"required":["fetchXml"],"additionalProperties":false}
        """);

    internal CliGroup Group(Func<CommandContext, Task> serve) => new("sql", "Work with Dataverse SQL queries.",
        [new("validate", "Validate a Dataverse SQL query.", QuerySource, [CliOption.Environment, CliOption.Query, CliOption.RepeatedParameter],
             context => RunAsync(context, "validate"), CliOutput.Status, HasQuerySource: true),
         new("explain", "Describe the planned Dataverse request without retrieving rows.", QuerySource,
             [CliOption.Environment, CliOption.Query, CliOption.RepeatedParameter],
             context => RunAsync(context, "explain"), [CliOutput.Text, Explanation], HasQuerySource: true),
         new("translate", "Print the planned FetchXML without retrieving rows.", QuerySource,
             [CliOption.Environment, CliOption.Query, new("--to", "<language>", "Select the translation language.", Required: true, Choices: ["fetchxml"]),
                 CliOption.RepeatedParameter], context => RunAsync(context, "translate"), [CliOutput.Xml, Translation], HasQuerySource: true),
         new("run", "Run one read-only Dataverse SQL query and stream JSON results.", QuerySource,
             [CliOption.Environment, CliOption.Query, CliOption.RepeatedParameter],
             context => RunAsync(context, "run"), CliOutput.Tabular, HasQuerySource: true),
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
                await context.WriteStatusAsync("SQL syntax is valid. Dataverse metadata is unavailable without an environment.");
                return;
            }
            profile = await EnvironmentCommands.FindProfileAsync(profiles.Value, context, explicitProfile);
            var selected = profile;
            var metadataSession = connections.Value.OpenMetadataSession(selected, token);
            if (action == "validate" && parameters is null)
            {
                await SqlQueryService.ValidateValidatedAsync(query, metadataSession, token);
                await context.WriteStatusAsync("Dataverse SQL is valid.", profile.Name);
                return;
            }
            var prepared = await SqlQueryService.PrepareValidatedAsync(source, query, metadataSession, token, parameters);
            switch (action)
            {
                case "validate":
                    await context.WriteStatusAsync("Dataverse SQL is valid.", profile.Name);
                    break;
                case "explain":
                    var plan = prepared.Explain(profile.Name);
                    await CliResults.WriteAsync(context, plan, CliResultJson.Default.SqlExplanation,
                        () => "Dataverse SQL plan:\n" + string.Join('\n', plan.Operators.Select(op => $"  {op.Id}. {op.Kind} ({op.Location})")),
                        profile.Name);
                    break;
                case "translate":
                    var xml = prepared.Translation.FetchXml;
                    await CliResults.WriteAsync(context, new CliQueryTranslation(xml), CliResultJson.Default.CliQueryTranslation,
                        () => xml, profile.Name);
                    break;
                case "run":
                    await CliResults.WriteRowsAsync(context, SqlQueryService.Start(prepared, connections.Value, profile),
                        profile.Name, context.Format is "json" or "ndjson" ? null :
                            Array.ConvertAll(prepared.Columns, static column => column.Name));
                    break;
            }
        }
        catch (DataverseSqlException error)
        {
            var (line, character) = SqlTextPosition.Get(source, error.Offset);
            var location = new CliSourceLocation(line + 1, character + 1);
            throw new CliFailure(2, "query.invalid_sql", error.Message, location: location);
        }
        catch (SignInRequiredException)
        {
            throw profile?.AppAuthentication is null ? new SignInRequiredException() :
                new AuthenticationFailureException("Dataverse rejected the application token.");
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
