using System.Globalization;

namespace XrmTools.Cli;

internal sealed record CliGroup(string Name, string Description, CliCommand[] Commands, string? Category = null);

internal sealed record CliCommand(string Name, string Description, CliArgument[] Arguments, CliOption[] Options,
    Func<CommandContext, Task> Execute, CliOutput[]? Outputs = null, bool HasQuerySource = false);

internal sealed record CliArgument(string Name, string Description, bool Required = true, string? Pattern = null)
{
    public static readonly CliArgument QueryFile = new("file", "Query file path, or '-' to read stdin.", Required: false);

    public static CliArgument Qualified(string name, string description) =>
        new(name, description, Pattern: CliParser.QualifiedIdentifierPattern);

    public string Usage => Required ? $"<{Name}>" : $"[<{Name}>]";
}

internal sealed record CliOption(string Name, string? ValueLabel, string Description, string? ShortName = null,
    bool Required = false, bool Repeatable = false, string[]? Choices = null, string? Pattern = null,
    bool NonnegativeInteger = false)
{
    public static readonly CliOption Help = new("--help", null, "Show help for this resource or command.", "-h");
    public static readonly CliOption Version = new("--version", null, "Show the CLI version.");
    public static readonly CliOption Schema = new("--schema", null, "Show command input and output JSON Schemas.");
    public static readonly CliOption DiscoveryFormat = new("--format", "<format>", "Select JSON for --help.", "-f", Choices: ["json"]);
    public static readonly CliOption Environment = new("--env", "<profile>", "Select a saved environment for this invocation.", "-e");
    public static readonly CliOption Query = new("--query", "<text>", "Read inline query text instead of a file or stdin.", "-q");
    public static readonly CliOption Output = new("--output", "<path>", "Write results to this file.", "-o");
    public static readonly CliOption RepeatedParameter = new("--param", "<name=value>", "Supply a named query parameter.", "-p",
        Repeatable: true, Pattern: CliParser.QueryParameterPattern);
    public static readonly CliOption Stdio = new("--stdio", null, "Use the standard I/O transport.", Required: true);

    public static CliOption Format(params CliOutput[] outputs) =>
        new("--format", "<format>", "Select the output format.", "-f", Choices: Array.ConvertAll(outputs, output => output.Format));

    public string Syntax => (ShortName is null ? Name : $"{ShortName}, {Name}") +
        (ValueLabel is null ? "" : $" {ValueLabel}");

    public bool Matches(ReadOnlySpan<char> name) => name.SequenceEqual(Name) ||
        ShortName is not null && name.SequenceEqual(ShortName);

    public string? Validate(string value)
    {
        if (Choices is not null && !Choices.Contains(value, StringComparer.Ordinal))
            return $"Use {Name} with one of: {string.Join(", ", Choices)}.";
        if (NonnegativeInteger && !long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            return $"{Name} requires a nonnegative integer.";
        if (Pattern is not null && !CliParser.MatchesPattern(value, Pattern))
            return $"Use {Name} {ValueLabel}.";
        return null;
    }
}

internal sealed record CliOutput(string Format, string Schema)
{
    public static readonly CliOutput Text = new("text", """{"type":"string"}""");
    public static readonly CliOutput Xml = new("xml", """{"type":"string","contentMediaType":"application/xml"}""");
    public static readonly CliOutput Rows = new("json", """{"type":"array","items":{"type":"object"}}""");
    public static readonly CliOutput Identity = new("json", """
        {"type":"object","properties":{"userId":{"type":"string","format":"uuid"},"businessUnitId":{"type":"string","format":"uuid"},"organizationId":{"type":"string","format":"uuid"}},"required":["userId","businessUnitId","organizationId"],"additionalProperties":false}
        """);
}

internal sealed record CommandContext(string[] Arguments, IReadOnlyDictionary<string, string> Options,
    TextWriter Output, TextWriter Error, CancellationToken CancellationToken,
    IReadOnlyDictionary<string, List<string>>? RepeatedOptions = null)
{
    public string? Argument => Arguments.Length == 0 ? null : Arguments[0];
    public Task WriteLineAsync(string value) => Output.WriteLineAsync(value.AsMemory(), CancellationToken);
    public IReadOnlyList<string> GetRepeatedValues(string name) =>
        RepeatedOptions?.GetValueOrDefault(name) is { } values ? values : [];

    public Task<string> ReadQueryAsync() =>
        Options.GetValueOrDefault("--query") is { } query ? Task.FromResult(query) :
        Argument == "-" ? Console.In.ReadToEndAsync(CancellationToken) :
        File.ReadAllTextAsync(Argument!, CancellationToken);
}
