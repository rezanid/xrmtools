using System.Collections.ObjectModel;
using System.Text.RegularExpressions;

namespace XrmTools.Cli;

internal sealed class CliUsageException(string message) : Exception(message);

internal static partial class CliParser
{
    internal const string QuerySourceError = "Use exactly one query source: a file, '-' for stdin, or --query <text>.";
    internal const string QualifiedIdentifierPattern = @"^[A-Za-z0-9_]+\.[A-Za-z0-9_]+(?![\s\S])";
    internal const string QueryParameterPattern = @"^[^=\s][^=]*=[\s\S]*$";
    private const RegexOptions PatternOptions = RegexOptions.CultureInvariant | RegexOptions.ECMAScript;
    private static readonly CliOption[] DiscoveryOptions =
        [CliOption.Help, CliOption.Version, CliOption.Schema, CliOption.DiscoveryFormat];

    internal enum Discovery { None, Help, JsonHelp, Schema, Version }

    internal static bool WantsMachineErrors(string[] args, bool redirected, CliCommand? command)
    {
        string? requested = null;
        string? destination = null;
        var includeMeta = false;
        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (token == "--")
                break;
            if (token == "--schema")
                return true;
            if (token == CliOption.IncludeMeta.Name)
                includeMeta = true;
            var name = OptionName(token);
            var isFormat = CliOption.DiscoveryFormat.Matches(name);
            var isDestination = CliOption.Output.Matches(name);
            if (isFormat || isDestination)
            {
                var value = name.Length != token.Length ? token[(name.Length + 1)..] :
                    i + 1 < args.Length && !LooksLikeOption(args[i + 1]) ? args[++i] : null;
                if (isFormat)
                    requested ??= value;
                else
                    destination ??= value;
            }
        }
        if (requested is not null)
            return requested is "json" or "ndjson";
        if (destination is not null)
            return Path.GetExtension(destination).Equals(".json", StringComparison.OrdinalIgnoreCase) ||
                Path.GetExtension(destination).Equals(".ndjson", StringComparison.OrdinalIgnoreCase) ||
                Path.GetExtension(destination).Equals(".jsonl", StringComparison.OrdinalIgnoreCase);
        return (redirected || includeMeta) && (command?.Outputs is { } outputs
            ? outputs.Any(output => output.Format == "json") : command is null);
    }

    internal static Discovery ParseDiscovery(ReadOnlySpan<string> args, bool hasCommand)
    {
        if (args.IsEmpty)
            return hasCommand ? Discovery.None : Discovery.Help;

        var mode = Discovery.None;
        var json = false;
        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (token == "--")
                break;
            if (token is "--help" or "-h" or "--version" or "--schema")
            {
                var next = token switch
                {
                    "--version" => Discovery.Version,
                    "--schema" => Discovery.Schema,
                    _ => Discovery.Help
                };
                if (mode != Discovery.None)
                    throw new CliUsageException("Use only one of --help, --schema, or --version.");
                mode = next;
            }
        }
        if (mode == Discovery.None)
            return mode;
        if (mode == Discovery.Schema && !hasCommand)
            throw new CliUsageException("Select an action before using --schema.");
        for (var i = 0; i < args.Length; i++)
        {
            var option = ReadOption(DiscoveryOptions, args[i], out var inline);
            if (option is null)
                throw new CliUsageException("Run discovery without command arguments or execution options.");
            if (option == CliOption.DiscoveryFormat)
            {
                if (mode != Discovery.Help || json)
                    throw new CliUsageException("Use --format json once, with --help.");
                var value = ReadValue(option, args, ref i, inline);
                json = value == "json";
            }
            else if (inline is not null)
                throw new CliUsageException($"{option.Name} does not take a value.");
        }
        return json ? Discovery.JsonHelp : mode;
    }

    internal static CommandContext Parse(CliCommand command, ReadOnlySpan<string> args, TextWriter output,
        TextWriter error, CancellationToken cancellationToken)
    {
        Dictionary<string, string>? values = null;
        Dictionary<string, List<string>>? repeated = null;
        var positionals = command.Arguments.Length == 0 ? [] : new string[command.Arguments.Length];
        var count = 0;
        var endOptions = false;
        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (!endOptions && token == "--")
            {
                endOptions = true;
                continue;
            }
            if (endOptions || !LooksLikeOption(token))
            {
                if (count == positionals.Length)
                    throw new CliUsageException("Unexpected positional argument.");
                var argument = command.Arguments[count];
                if (string.IsNullOrWhiteSpace(token))
                    throw new CliUsageException($"Provide a nonempty <{argument.Name}>.");
                if (argument.Pattern is { } pattern && !MatchesPattern(token, pattern))
                    throw new CliUsageException($"Use a qualified <{argument.Name}> such as contact.firstname.");
                positionals[count++] = token;
                continue;
            }

            var option = ReadOption(command.Options, token, out var inline)
                ?? throw new CliUsageException("Unknown option.");
            var value = ReadValue(option, args, ref i, inline);
            if (option.Repeatable)
            {
                repeated ??= new(StringComparer.Ordinal);
                if (!repeated.TryGetValue(option.Name, out var occurrences))
                    repeated.Add(option.Name, occurrences = []);
                occurrences.Add(value);
            }
            else if (!(values ??= new(StringComparer.Ordinal)).TryAdd(option.Name, value))
                throw new CliUsageException($"Specify {option.Name} once.");
        }

        for (var i = count; i < command.Arguments.Length; i++)
            if (command.Arguments[i].Required)
                throw new CliUsageException($"Provide <{command.Arguments[i].Name}>.");
        foreach (var option in command.Options)
            if (option.Required && values?.ContainsKey(option.Name) != true && repeated?.ContainsKey(option.Name) != true)
                throw new CliUsageException($"Specify {option.Name}.");
        if (command.HasQuerySource && (count != 0) == (values?.ContainsKey(CliOption.Query.Name) == true))
            throw new CliUsageException(QuerySourceError);

        if (count != positionals.Length)
            Array.Resize(ref positionals, count);
        return new CommandContext(positionals, values is null ? ReadOnlyDictionary<string, string>.Empty : values,
            output, error, cancellationToken, repeated);
    }

    internal static bool MatchesPattern(string value, string pattern) => pattern switch
    {
        QualifiedIdentifierPattern => QualifiedIdentifier().IsMatch(value),
        QueryParameterPattern => QueryParameter().IsMatch(value),
        _ => Regex.IsMatch(value, pattern, PatternOptions)
    };

    [GeneratedRegex(QualifiedIdentifierPattern, PatternOptions)]
    private static partial Regex QualifiedIdentifier();

    [GeneratedRegex(QueryParameterPattern, PatternOptions)]
    private static partial Regex QueryParameter();

    private static CliOption? ReadOption(CliOption[] options, string token, out string? inline)
    {
        var name = OptionName(token);
        foreach (var option in options)
        {
            if (!option.Matches(name))
                continue;
            inline = name.Length == token.Length ? null : token[(name.Length + 1)..];
            return option;
        }
        inline = null;
        return null;
    }

    private static ReadOnlySpan<char> OptionName(string token)
    {
        var equals = token.IndexOf('=');
        return equals < 0 ? token : token.AsSpan(0, equals);
    }

    private static bool LooksLikeOption(string value) => value.Length > 1 && value[0] == '-';

    private static string ReadValue(CliOption option, ReadOnlySpan<string> args, ref int index, string? inline)
    {
        if (option.ValueLabel is null)
            return inline is null ? "" : throw new CliUsageException($"{option.Name} does not take a value.");
        if (inline is null && (index + 1 == args.Length || LooksLikeOption(args[index + 1])))
            throw new CliUsageException($"Provide a value for {option.Name}.");
        var value = inline ?? args[++index];
        if (string.IsNullOrWhiteSpace(value))
            throw new CliUsageException($"Provide a value for {option.Name}.");
        if (option.Validate(value) is { } diagnostic)
            throw new CliUsageException(diagnostic);
        return value;
    }
}
