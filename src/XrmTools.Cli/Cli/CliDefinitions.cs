using System.Globalization;

namespace XrmTools.Cli;

internal sealed record CliGroup(string Name, string Description, CliCommand[] Commands, string? Category = null);

internal sealed record CliCommand
{
    public CliCommand(string Name, string Description, CliArgument[] Arguments, CliOption[] Options,
        Func<CommandContext, Task> Execute, CliOutput[]? Outputs = null, bool HasQuerySource = false)
    {
        this.Name = Name;
        this.Description = Description;
        this.Arguments = Arguments;
        this.Execute = Execute;
        this.Outputs = Outputs;
        this.HasQuerySource = HasQuerySource;
        this.Options = Outputs is null ? Options : Outputs.Any(output => output.Format == "json")
            ? [.. Options, CliOption.Format(Outputs), CliOption.Output, CliOption.IncludeMeta]
            : [.. Options, CliOption.Format(Outputs), CliOption.Output];
    }

    public string Name { get; }
    public string Description { get; }
    public CliArgument[] Arguments { get; }
    public CliOption[] Options { get; }
    public Func<CommandContext, Task> Execute { get; }
    public CliOutput[]? Outputs { get; }
    public bool HasQuerySource { get; }
}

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
    public static readonly CliOption Output = new("--output", "<path>", "Write results to a file; infer the format from its extension unless specified.", "-o");
    public static readonly CliOption IncludeMeta = new("--include-meta", null, "Wrap JSON results in data and execution metadata. Requires JSON.");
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
    public static readonly CliOutput Table = new("table", """{"type":"string"}""");
    public static readonly CliOutput[] Tabular =
    [
        Table, Rows,
        new("ndjson", """{"type":"string","contentMediaType":"application/x-ndjson","description":"One JSON object per line."}"""),
        new("csv", """{"type":"string","contentMediaType":"text/csv"}"""),
        new("markdown", """{"type":"string","contentMediaType":"text/markdown"}""")
    ];
    public static readonly CliOutput Message = new("json", """
        {"type":"object","properties":{"message":{"type":"string"}},"required":["message"],"additionalProperties":false}
        """);
    public static readonly CliOutput[] Status = [Text, Message];
    public static readonly CliOutput Identity = new("json", """
        {"type":"object","properties":{"userId":{"type":"string","format":"uuid"},"businessUnitId":{"type":"string","format":"uuid"},"organizationId":{"type":"string","format":"uuid"}},"required":["userId","businessUnitId","organizationId"],"additionalProperties":false}
        """);
}

internal sealed record CommandContext(string[] Arguments, IReadOnlyDictionary<string, string> Options,
    TextWriter Output, TextWriter Error, CancellationToken CancellationToken,
    IReadOnlyDictionary<string, List<string>>? RepeatedOptions = null)
{
    public string Format { get; init; } = "text";
    public long StartedAt { get; init; }
    /// <summary>Shared by every copy of this context, so error reporting sees what the command resolved.</summary>
    public CliInvocation Invocation { get; init; } = new();
    public bool IncludeMeta => Options.ContainsKey(CliOption.IncludeMeta.Name);
    public string? Argument => Arguments.Length == 0 ? null : Arguments[0];
    public Task WriteLineAsync(string value) => Output.WriteLineAsync(value.AsMemory(), CancellationToken);
    public Task WriteStatusAsync(string message, string? environment = null) =>
        CliResults.WriteAsync(this, new CliMessage(message), CliResultJson.Default.CliMessage, () => message, environment);
    public IReadOnlyList<string> GetRepeatedValues(string name) =>
        RepeatedOptions?.GetValueOrDefault(name) is { } values ? values : [];

    public Task<string> ReadQueryAsync() =>
        Options.GetValueOrDefault("--query") is { } query ? Task.FromResult(query) :
        Argument == "-" ? Console.In.ReadToEndAsync(CancellationToken) :
        File.ReadAllTextAsync(Argument!, CancellationToken);
}

internal sealed class CliInvocation
{
    /// <summary>The environment the command resolved, including an unsaved draft.</summary>
    public Connections.EnvironmentProfile? Target { get; private set; }
    public bool TargetSaved { get; private set; }
    public bool ProfileAdded { get; set; }
    public bool AuthenticationMayChange { get; set; }
    public bool HasStreamedRows { get; set; }
    /// <summary>Dataverse handoffs made by this command, reported as the error outcome.</summary>
    public Connections.DispatchEvidence Dispatch { get; } = new();

    public void SetTarget(Connections.EnvironmentProfile profile, bool saved)
    {
        Target = profile;
        TargetSaved = saved;
    }
}
