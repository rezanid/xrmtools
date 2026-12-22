using XrmTools.Connections;

namespace XrmTools.Cli;

internal sealed record CliGroup(string Name, string Description, CliCommand[] Commands, string? Alias = null)
{
    public string HelpName => Alias is null ? Name : $"{Name}|{Alias}";
}
internal sealed record CliCommand(string Name, string Description, string? Argument, CliOption[] Options,
    Func<CommandContext, Task> Execute);
internal sealed record CliOption(string Name, string? ValueLabel, bool Required = true, bool Repeatable = false)
{
    public static CliOption RepeatedParameter { get; } =
        new("--param", "<name=value>", Required: false, Repeatable: true);

    public override string ToString()
    {
        var syntax = ValueLabel is null ? Name : $"{Name} {ValueLabel}";
        return Required ? syntax : Repeatable ? $"[{syntax}]..." : $"[{syntax}]";
    }
}
internal sealed record CommandContext(string? Argument, IReadOnlyDictionary<string, string> Options,
    TextWriter Output, TextWriter Error, CancellationToken CancellationToken,
    IReadOnlyDictionary<string, List<string>>? RepeatedOptions = null)
{
    public Task WriteLineAsync(string value) => Output.WriteLineAsync(value.AsMemory(), CancellationToken);
    public IReadOnlyList<string> GetRepeatedValues(string name) =>
        RepeatedOptions?.GetValueOrDefault(name) is { } values ? values : [];
}

internal sealed class CliApplication(string version, CliGroup[] groups)
{
    public async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (args is ["--version"])
                await output.WriteLineAsync(version.AsMemory(), cancellationToken);
            else if (args.Length == 0 || args.Length == 1 && IsHelp(args[0]))
                await output.WriteLineAsync(RootHelp().AsMemory(), cancellationToken);
            else
                await RunGroupAsync(args, output, error, cancellationToken);
            return 0;
        }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested || exception is SignInCancelledException)
        {
            return await FailAsync(error, "Cancelled.", 130);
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

    private async Task RunGroupAsync(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var group = Array.Find(groups, group => group.Name == args[0] || group.Alias == args[0])
            ?? throw new ConnectionConfigurationException("Unknown command. Run 'xrmtools --help'.");
        if (args.Length == 1 || args.Length == 2 && IsHelp(args[1]))
        {
            var actions = string.Join('\n', group.Commands.Select(command => $"  {command.Name,-10} {command.Description}"));
            await output.WriteLineAsync($"Usage: xrmtools {group.Name} <action>\n\nActions:\n{actions}".AsMemory(), cancellationToken);
            return;
        }

        var command = Array.Find(group.Commands, command => command.Name == args[1])
            ?? throw new ConnectionConfigurationException($"Unknown {group.Name} action. Run 'xrmtools {group.Name} --help'.");
        if (args.Length == 3 && IsHelp(args[2]))
        {
            var syntax = string.Join(' ', command.Options.Select(option => option.ToString()));
            var argumentLabel = command.Argument is null ? "" : $" <{command.Argument}>";
            var options = syntax.Length == 0 ? "" : $" {syntax}";
            await output.WriteLineAsync(
                $"Usage: xrmtools {group.Name} {command.Name}{argumentLabel}{options}\n\n{command.Description}".AsMemory(),
                cancellationToken);
            return;
        }

        var context = Parse(command, args.AsSpan(2), output, error, cancellationToken);
        await command.Execute(context);
    }

    private static CommandContext Parse(CliCommand command, ReadOnlySpan<string> args,
        TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        Dictionary<string, List<string>>? repeated = null;
        string? argument = null;
        for (var index = 0; index < args.Length; index++)
        {
            var token = args[index];
            if (!token.StartsWith('-'))
            {
                if (command.Argument is null || argument is not null)
                    throw new ConnectionConfigurationException("Unexpected positional argument. See command --help.");
                argument = token;
                continue;
            }

            var option = Array.Find(command.Options, option => option.Name == token)
                ?? throw new ConnectionConfigurationException("Unknown option. See command --help.");
            var value = "";
            if (option.ValueLabel is not null)
            {
                if (++index == args.Length || args[index].StartsWith('-') || string.IsNullOrWhiteSpace(args[index]))
                    throw new ConnectionConfigurationException($"Provide a value for {option.Name}.");
                value = args[index];
            }
            if (option.Repeatable)
            {
                repeated ??= new(StringComparer.Ordinal);
                if (!repeated.TryGetValue(option.Name, out var occurrences))
                    repeated.Add(option.Name, occurrences = []);
                occurrences.Add(value);
            }
            else if (!values.TryAdd(option.Name, value))
                throw new ConnectionConfigurationException($"Specify {option.Name} once.");
        }

        if (command.Argument is not null && argument is null)
            throw new ConnectionConfigurationException($"Provide <{command.Argument}>.");
        foreach (var option in command.Options)
        {
            if (option.Required && !values.ContainsKey(option.Name) && repeated?.ContainsKey(option.Name) != true)
                throw new ConnectionConfigurationException($"Specify {option.Name}.");
        }

        return new CommandContext(argument, values, output, error, cancellationToken, repeated);
    }

    private string RootHelp()
    {
        var commands = string.Join('\n', groups.Select(group => $"  {group.HelpName,-17} {group.Description}"));
        return $"Xrm Tools CLI\n\nUsage: xrmtools <area> <action>\n\nAreas:\n{commands}\n\nOptions:\n  -h, --help\n  --version";
    }

    private static bool IsHelp(string value) => value is "--help" or "-h";

    private static async Task<int> FailAsync(TextWriter error, string message, int code)
    {
        await error.WriteLineAsync(message);
        return code;
    }
}
