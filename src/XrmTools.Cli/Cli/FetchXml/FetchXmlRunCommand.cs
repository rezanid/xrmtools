using System.Globalization;
using System.Xml;
using XrmTools.Connections;
using XrmTools.FetchXml;

namespace XrmTools.Cli.FetchXml;

internal sealed class FetchXmlRunCommand(Lazy<IEnvironmentProfileStore> profiles, Lazy<BackendConnections> connections)
{
    private static readonly CliOutput[] Outputs = [CliOutput.Rows,
        new("csv", """{"type":"string","contentMediaType":"text/csv"}"""),
        new("markdown", """{"type":"string","contentMediaType":"text/markdown"}""")];

    internal CliCommand Command => new("run", "Run a FetchXML query and stream the results.",
        [CliArgument.QueryFile],
        [CliOption.Environment, CliOption.Query,
            CliOption.RepeatedParameter,
            new("--params-file", "<file.json>", "Read named parameters from a JSON file."),
            CliOption.Format(Outputs),
            CliOption.Output,
            new("--expect-rows", "<count>", "Assert the exact number of rows returned.", NonnegativeInteger: true)],
        RunAsync, Outputs, HasQuerySource: true);

    private async Task RunAsync(CommandContext context)
    {
        var token = context.CancellationToken;
        var options = context.Options;
        var format = options.GetValueOrDefault("--format") switch
        {
            null or "json" => FetchXmlExportFormat.Json,
            "csv" => FetchXmlExportFormat.Csv,
            "markdown" => FetchXmlExportFormat.Markdown,
            _ => throw new InvalidOperationException("Unexpected FetchXML output format.")
        };
        long? expectedRows = null;
        if (options.GetValueOrDefault("--expect-rows") is { } count)
            expectedRows = long.Parse(count, NumberStyles.None, CultureInfo.InvariantCulture);

        var path = context.Argument is { } file and not "-" ? Path.GetFullPath(file) : null;
        var paramsFile = options.GetValueOrDefault("--params-file");
        var destination = options.GetValueOrDefault("--output");
        if (destination is not null)
        {
            destination = Path.GetFullPath(destination);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (string.Equals(destination, path, comparison) ||
                paramsFile is not null && string.Equals(destination, Path.GetFullPath(paramsFile), comparison))
                throw new ConnectionConfigurationException("Choose an output file different from the query and parameters files.");
        }

        var input = await FetchXmlRunInput.ParseAsync(await context.ReadQueryAsync(), paramsFile, context.GetRepeatedValues("--param"), token);
        var profile = await EnvironmentCommands.FindProfileAsync(profiles.Value, context);
        try
        {
            var run = await new FetchXmlQueryClient(connections.Value, profile).StartAsync(input, token);
            if (destination is null)
                ValidateCount(await FetchXmlResultExport.WriteAllAsync(context.Output, format, run, null, token));
            else
                await FetchXmlResultExport.SaveAllAsync(destination, format, run, null, token, ValidateCount);
        }
        catch (SignInRequiredException)
        {
            throw new ConnectionException(profile.AppAuthentication is null
                ? $"Run 'xrmtools env login --env {profile.Name}' and retry."
                : "Dataverse rejected the application token. Check the tenant and the Dataverse application user.");
        }
        catch (HttpRequestException)
        {
            throw new ConnectionException("The Dataverse HTTP request failed while executing FetchXML.");
        }
        catch (InvalidOperationException exception)
        {
            throw new ConnectionException(exception.Message);
        }
        catch (Exception exception) when (exception is FormatException or XmlException or OverflowException)
        {
            throw new ConnectionException("Could not read the Dataverse FetchXML paging metadata.");
        }

        void ValidateCount(long actual)
        {
            if (expectedRows is long expected && actual != expected)
                throw new FetchXmlRowCountException(expected, actual);
        }
    }
}

internal sealed class FetchXmlRowCountException(long expected, long actual)
    : Exception(FormattableString.Invariant($"Expected {expected} FetchXML rows, but received {actual}."));
