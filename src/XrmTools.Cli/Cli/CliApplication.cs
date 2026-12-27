using XrmTools.Connections;

namespace XrmTools.Cli;

internal sealed class CliApplication(string version, CliGroup[] groups)
{
    public async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        CliGroup? group = null;
        CliCommand? command = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var consumed = 0;
            if (args.Length > 0 && !args[0].StartsWith('-'))
            {
                group = FindGroup(args[0]);
                consumed++;
                if (args.Length > 1 && !args[1].StartsWith('-'))
                {
                    command = FindCommand(group, args[1]);
                    consumed++;
                }
            }

            var mode = CliParser.ParseDiscovery(args.AsSpan(consumed), command is not null);
            switch (mode)
            {
                case CliParser.Discovery.Version:
                    await output.WriteLineAsync(version.AsMemory(), cancellationToken);
                    break;
                case CliParser.Discovery.Help:
                    await output.WriteAsync(CliDiscovery.Help(GetPath(group, command), groups, group, command).AsMemory(), cancellationToken);
                    break;
                case CliParser.Discovery.JsonHelp:
                    await output.WriteLineAsync(CliDiscovery.JsonHelp(groups, group, command).AsMemory(), cancellationToken);
                    break;
                case CliParser.Discovery.Schema:
                    if (command!.Outputs is null)
                        throw new CliUsageException("The private transport does not have a public CLI schema.");
                    await output.WriteLineAsync(CliDiscovery.Schema(command).AsMemory(), cancellationToken);
                    break;
                default:
                    if (command is null)
                        throw new CliUsageException("Select a resource and action.");
                    var context = CliParser.Parse(command, args.AsSpan(consumed), output, error, cancellationToken);
                    await command.Execute(context);
                    break;
            }
            return 0;
        }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested || exception is SignInCancelledException)
        {
            return await FailAsync(error, "Cancelled.", 130);
        }
        catch (CliUsageException exception)
        {
            return await FailAsync(error, $"{exception.Message} See '{GetPath(group, command)} --help'.", 2);
        }
        catch (ConnectionConfigurationException exception)
        {
            return await FailAsync(error, exception.Message, 2);
        }
        catch (ConnectionException exception)
        {
            return await FailAsync(error, exception.Message, 1);
        }
        catch (FetchXml.FetchXmlRowCountException exception)
        {
            return await FailAsync(error, exception.Message, 3);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return await FailAsync(error, "Could not access local CLI data or output. Check the configured path and permissions.", 2);
        }
    }

    private CliGroup FindGroup(string name)
    {
        foreach (var group in groups)
            if (group.Name == name)
                return group;
        throw new CliUsageException("Unknown command resource.");
    }

    private static CliCommand FindCommand(CliGroup group, string name)
    {
        foreach (var command in group.Commands)
            if (command.Name == name)
                return command;
        throw new CliUsageException($"Unknown {group.Name} action.");
    }

    private static string GetPath(CliGroup? group, CliCommand? command) =>
        group is null ? "xrmtools" : command is null ? $"xrmtools {group.Name}" : $"xrmtools {group.Name} {command.Name}";

    private static async Task<int> FailAsync(TextWriter error, string message, int code)
    {
        await error.WriteLineAsync(message);
        return code;
    }
}
