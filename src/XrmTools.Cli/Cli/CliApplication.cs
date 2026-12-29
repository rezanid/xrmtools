using System.Diagnostics;

namespace XrmTools.Cli;

internal sealed class CliApplication(string version, CliGroup[] groups)
{
    public Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken) =>
        RunAsync(args, output, error, cancellationToken, redirected: !ReferenceEquals(output, Console.Out) || Console.IsOutputRedirected);

    internal async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken,
        bool redirected)
    {
        CliGroup? group = null;
        CliCommand? command = null;
        CommandContext? context = null;
        string? format = null;
        string? path = null;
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
                    output.WriteLine(version);
                    break;
                case CliParser.Discovery.Help:
                    output.Write(CliDiscovery.Help(GetPath(group, command), groups, group, command));
                    break;
                case CliParser.Discovery.JsonHelp:
                    output.WriteLine(CliDiscovery.JsonHelp(groups, group, command));
                    break;
                case CliParser.Discovery.Schema:
                    if (command!.Outputs is null)
                        throw new CliUsageException("The private transport does not have a public CLI schema.");
                    output.WriteLine(CliDiscovery.Schema(command));
                    break;
                default:
                    if (command is null)
                        throw new CliUsageException("Select a resource and action.");
                    context = CliParser.Parse(command, args.AsSpan(consumed), output, error, cancellationToken);
                    context.Invocation.Dispatch.Track();
                    if (command.Outputs is null)
                        await command.Execute(context);
                    else
                    {
                        path = context.Options.GetValueOrDefault("--output");
                        format = CliResults.SelectFormat(command.Outputs, context.Options.GetValueOrDefault("--format"), path,
                            redirected || context.IncludeMeta);
                        if (context.IncludeMeta && format != "json")
                            throw new CliUsageException("--include-meta requires JSON. Use --format json.");
                        await ExecutePublicAsync(command, context, format, path);
                    }
                    break;
            }
            if ((command?.Outputs is not null && path is null) || mode != CliParser.Discovery.None)
                output.Flush();
            return 0;
        }
        catch (Exception exception)
        {
            var machine = format is not null ? format is "json" or "ndjson" :
                CliParser.WantsMachineErrors(args, redirected, command);
            return await CliErrors.WriteAsync(error, exception, GetPath(group, command), machine,
                cancellationToken.IsCancellationRequested, path is not null, context?.Invocation,
                allowReferenceNames: !redirected && ReferenceEquals(error, Console.Error) && !Console.IsErrorRedirected);
        }
    }

    private static Task ExecutePublicAsync(CliCommand command, CommandContext context, string format, string? path)
    {
        context = context with { Format = format, StartedAt = Stopwatch.GetTimestamp() };
        if (path is null)
            return command.Execute(context);
        try { path = Path.GetFullPath(path); }
        catch (ArgumentException) { throw new CliUsageException("Specify a valid output file path."); }
        if (command.HasQuerySource &&
            (context.Argument is { } file and not "-" && SamePath(file, path) ||
             context.Options.GetValueOrDefault("--params-file") is { } parameters && SamePath(parameters, path)))
            throw new CliUsageException("Choose an output file different from the query and parameters files.");
        return CliResults.WriteFileAsync(path, writer => command.Execute(context with { Output = writer }), context.CancellationToken);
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

    private static bool SamePath(string input, string output) => string.Equals(Path.GetFullPath(input), output,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
