using System.Globalization;
using System.Xml;
using XrmTools.Connections;
using XrmTools.FetchXml;

namespace XrmTools.Cli.FetchXml;

internal sealed class FetchXmlRunCommand(Lazy<IEnvironmentProfileStore> profiles, Lazy<BackendConnections> connections)
{
    internal CliCommand Command => new("run", "Run a FetchXML query and stream the results.",
        [CliArgument.QueryFile],
        [CliOption.Environment, CliOption.Query,
            CliOption.RepeatedParameter,
            new("--params-file", "<file.json>", "Read named parameters from a JSON file."),
            new("--expect-rows", "<count>", "Assert the exact number of rows returned.", NonnegativeInteger: true)],
        RunAsync, CliOutput.Tabular, HasQuerySource: true);

    private async Task RunAsync(CommandContext context)
    {
        var token = context.CancellationToken;
        var options = context.Options;
        long? expectedRows = null;
        if (options.GetValueOrDefault("--expect-rows") is { } count)
            expectedRows = long.Parse(count, NumberStyles.None, CultureInfo.InvariantCulture);

        var paramsFile = options.GetValueOrDefault("--params-file");

        var input = await FetchXmlRunInput.ParseAsync(await context.ReadQueryAsync(), paramsFile, context.GetRepeatedValues("--param"), token);
        var profile = await EnvironmentCommands.FindProfileAsync(profiles.Value, context);
        try
        {
            var run = await new FetchXmlQueryClient(connections.Value, profile).StartAsync(input, token);
            await CliResults.WriteRowsAsync(context, run, profile.Name, assertCount: ValidateCount);
        }
        catch (SignInRequiredException)
        {
            throw profile.AppAuthentication is null ? new SignInRequiredException() :
                new AuthenticationFailureException("Dataverse rejected the application token.");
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
