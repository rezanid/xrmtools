namespace XrmTools.Cli.Sql;

using System.Text.Json;
using XrmTools.Connections;
using XrmTools.FetchXml;
using XrmTools.Sql;

internal sealed class SqlCommands(Lazy<IEnvironmentProfileStore> profiles, Lazy<BackendConnections> connections)
{
    private static readonly JsonSerializerOptions PlanJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };
    private static readonly CliOption Environment = new("--env", "<name>", Required: false);
    private static readonly CliOption Parameter = new("--param", "<name=value>", Required: false, Repeatable: true);

    internal CliGroup Group(Func<CommandContext, Task> serve) => new("sql", "Work with Dataverse SQL queries.",
        [new("validate", "Validate a Dataverse SQL file.", "file", [Environment, Parameter], context => RunAsync(context, "validate")),
         new("explain", "Describe the planned Dataverse request without retrieving rows.", "file",
             [Environment, new("--output", "json", Required: false), Parameter], context => RunAsync(context, "explain")),
         new("translate", "Print the planned FetchXML without retrieving rows.", "file",
             [Environment, new("--to", "fetchxml"), Parameter], context => RunAsync(context, "translate")),
         new("execute", "Execute one read-only Dataverse SQL query and stream JSON results.", "file",
             [Environment, Parameter], context => RunAsync(context, "execute")),
         new("lsp", "Run the Dataverse SQL language server over standard I/O.", null, [new("--stdio", null)], serve)]);

    private async Task RunAsync(CommandContext context, string action)
    {
        if (context.Options.GetValueOrDefault("--output") is { } format && format != "json")
            throw new ConnectionConfigurationException("Use --output json.");
        if (context.Options.GetValueOrDefault("--to") is { } target && target != "fetchxml")
            throw new ConnectionConfigurationException("Use --to fetchxml.");

        var token = context.CancellationToken;
        var source = await File.ReadAllTextAsync(context.Argument!, token);
        EnvironmentProfile? profile = null;
        try
        {
            var query = DataverseSqlCompiler.Parse(source);
            DataverseSqlCompiler.ValidateQualifiers(query);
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
            Task<XrmTools.Environments.ExplorerTableMetadata> LoadAsync(string name, CancellationToken ct) =>
                ExplorerTableMetadataReader.ReadAsync(connections.Value, selected, name, ct, includeAttributeTypeName: true);
            Task<IReadOnlyDictionary<string, string?>> LoadDatesAsync(string name, CancellationToken ct) =>
                ExplorerTableMetadataReader.ReadDateBehaviorsAsync(connections.Value, selected, name, ct);
            Task<IReadOnlyDictionary<string, int?>> LoadLengthsAsync(string name, CancellationToken ct) =>
                ExplorerTableMetadataReader.ReadStringLengthsAsync(connections.Value, selected, name, ct);
            if (action == "validate" && parameters is null)
            {
                await SqlQueryService.ValidateAsync(query, LoadAsync, token, LoadDatesAsync, LoadLengthsAsync);
                await context.WriteLineAsync("Dataverse SQL is valid.");
                return;
            }
            var prepared = await SqlQueryService.PrepareAsync(source, query, LoadAsync, token, parameters, LoadDatesAsync, LoadLengthsAsync);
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
                case "execute":
                    await FetchXmlResultExport.WriteAllAsync(context.Output, FetchXmlExportFormat.Json,
                        SqlQueryService.Start(prepared, connections.Value, profile), null, token);
                    break;
            }
        }
        catch (DataverseSqlException error)
        {
            var (line, character) = SqlTextPosition.Get(source, error.Offset);
            throw new ConnectionConfigurationException($"{context.Argument}({line + 1},{character + 1}): {error.Message}");
        }
        catch (SignInRequiredException)
        {
            throw new ConnectionException(profile?.AppAuthentication is null
                ? $"Sign in to '{profile?.Name}' with xrmtools env login --environment and retry."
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
