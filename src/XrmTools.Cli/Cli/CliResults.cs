using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using XrmTools.FetchXml;

namespace XrmTools.Cli;

internal static class CliResults
{
    internal const string MetaSchema = """
        {"type":"object","properties":{"environment":{"type":"string"},"count":{"type":"integer","minimum":0},"durationMs":{"type":"integer","minimum":0}},"required":["durationMs"],"additionalProperties":false}
        """;

    internal static string SelectFormat(CliOutput[] outputs, string? requested, string? path, bool redirected)
    {
        if (requested is not null)
            return requested;
        if (path is not null)
        {
            var inferred = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".json" => "json",
                ".ndjson" or ".jsonl" => "ndjson",
                ".csv" => "csv",
                ".md" or ".markdown" => "markdown",
                ".xml" or ".fetchxml" => "xml",
                ".txt" => "text",
                _ => null
            };
            if (inferred is null || !outputs.Any(output => output.Format == inferred))
                throw new CliUsageException("Cannot infer a supported format from the output file extension. Specify --format.");
            return inferred;
        }
        if (redirected)
            foreach (var output in outputs)
                if (output.Format == "json")
                    return "json";
        return outputs[0].Format;
    }

    internal static async Task WriteAsync<T>(CommandContext context, T data, JsonTypeInfo<T> json,
        Func<string> human, string? environment = null, long? count = null)
    {
        if (context.Format != "json")
        {
            await context.WriteLineAsync(human());
            return;
        }
        var value = System.Text.Json.JsonSerializer.Serialize(data, json);
        if (context.IncludeMeta)
            value = "{\"data\":" + value + ",\"meta\":" + MetadataJson(context, environment, count) + "}";
        await context.WriteLineAsync(value);
    }

    internal static async Task WriteFileAsync(string path, Func<TextWriter, Task> write, CancellationToken token)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".xrmtools-{Guid.NewGuid():N}.tmp");
        var overwrite = File.Exists(path);
        var owned = false;
        try
        {
            token.ThrowIfCancellationRequested();
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            {
                owned = true;
                await using var writer = new StreamWriter(stream, new UTF8Encoding(false), 65536, leaveOpen: true);
                await write(writer);
                await writer.FlushAsync(token);
            }
            token.ThrowIfCancellationRequested();
            if (overwrite)
                File.Replace(temporary, path, destinationBackupFileName: null);
            else
                File.Move(temporary, path);
            owned = false;
        }
        finally
        {
            if (owned)
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    internal static Task<long> WriteRowsAsync(CommandContext context, FetchXmlRun run, string environment,
        IReadOnlyList<string>? columns = null, Action<long>? assertCount = null) =>
        context.Format is "json" or "ndjson"
            ? WriteJsonRowsAsync(context, run, environment, assertCount)
            : WriteTableRowsAsync(context, run, columns, assertCount);

    private static async Task<long> WriteJsonRowsAsync(CommandContext context, FetchXmlRun run, string environment,
        Action<long>? assertCount)
    {
        var output = context.Output;
        var ndjson = context.Format == "ndjson";
        using var json = new JsonTextWriter(output)
        {
            CloseOutput = false, AutoCompleteOnClose = false
        };
        var started = false;
        var count = await FetchXmlResultExport.VisitRowsAsync(run, row =>
        {
            if (!started && !ndjson)
            {
                StartArray();
                started = true;
            }
            json.WriteStartObject();
            foreach (var property in row.Properties())
                if (!FetchXmlResultSet.IsAnnotation(property.Name))
                    property.WriteTo(json);
            json.WriteEndObject();
            if (ndjson)
                output.WriteLine();
        }, new FlushFirstPage(context), context.CancellationToken);
        context.CancellationToken.ThrowIfCancellationRequested();
        assertCount?.Invoke(count);
        if (!ndjson)
        {
            if (!started)
                StartArray();
            json.WriteEndArray();
            if (context.IncludeMeta)
            {
                json.WritePropertyName("meta");
                json.WriteRawValue(MetadataJson(context, environment, count));
                json.WriteEndObject();
            }
            output.WriteLine();
        }
        return count;

        void StartArray()
        {
            if (context.IncludeMeta)
            {
                json.WriteStartObject();
                json.WritePropertyName("data");
            }
            json.WriteStartArray();
        }
    }

    private static async Task<long> WriteTableRowsAsync(CommandContext context, FetchXmlRun run,
        IReadOnlyList<string>? knownColumns, Action<long>? assertCount)
    {
        var output = context.Output;
        var token = context.CancellationToken;
        Action<TextWriter, IEnumerable<string>> write = context.Format switch
        {
            "csv" => FetchXmlResultExport.WriteCsvRow,
            "markdown" => FetchXmlResultExport.WriteMarkdownRow,
            _ => WriteHumanRow
        };
        if (knownColumns is not null)
        {
            var started = false;
            var count = await FetchXmlResultExport.VisitRowsAsync(run, row =>
            {
                if (!started)
                {
                    WriteHeader(knownColumns);
                    started = true;
                }
                write(output, knownColumns.Select(name => Display(row, name)));
            }, new FlushFirstPage(context), token);
            assertCount?.Invoke(count);
            if (!started)
                WriteHeader(knownColumns);
            return count;
        }

        // FetchXML can omit columns on any page. Spool sparse display cells until the full header is known.
        var names = new Dictionary<string, int>(StringComparer.Ordinal);
        var path = Path.Combine(Path.GetTempPath(), $"xrmtools-{Guid.NewGuid():N}.tmp");
        using var spool = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536,
            FileOptions.DeleteOnClose | FileOptions.SequentialScan);
        long visited;
        using (var binary = new BinaryWriter(spool, Encoding.UTF8, leaveOpen: true))
        {
            visited = await FetchXmlResultExport.VisitRowsAsync(run, row =>
            {
                foreach (var property in row.Properties())
                {
                    if (FetchXmlResultSet.IsAnnotation(property.Name))
                        continue;
                    if (!names.TryGetValue(property.Name, out var index))
                        names.Add(property.Name, index = names.Count);
                    binary.Write(index);
                    binary.Write(Display(row, property.Name));
                }
                binary.Write(-1);
            }, null, token);
        }
        assertCount?.Invoke(visited);
        if (names.Count == 0)
            return visited;
        var columns = new string[names.Count];
        foreach (var entry in names)
            columns[entry.Value] = entry.Key;
        WriteHeader(columns);
        spool.Position = 0;
        using var reader = new BinaryReader(spool, Encoding.UTF8, leaveOpen: true);
        var values = new string[names.Count];
        for (long row = 0; row < visited; row++)
        {
            token.ThrowIfCancellationRequested();
            Array.Fill(values, "");
            for (var index = reader.ReadInt32(); index >= 0; index = reader.ReadInt32())
                values[index] = reader.ReadString();
            write(output, values);
        }
        return visited;

        void WriteHeader(IReadOnlyList<string> columns)
        {
            if (columns.Count == 0)
                return;
            write(output, columns);
            if (context.Format == "markdown")
                write(output, columns.Select(_ => "---"));
        }
    }

    internal static void WriteHumanRow(TextWriter output, IEnumerable<string> cells)
    {
        var first = true;
        foreach (var value in cells)
        {
            if (!first)
                output.Write('\t');
            first = false;
            foreach (var ch in value)
            {
                if (ch == '\r') output.Write("\\r");
                else if (ch == '\n') output.Write("\\n");
                else if (ch == '\t') output.Write("\\t");
                else if (char.IsControl(ch)) output.Write('?');
                else output.Write(ch);
            }
        }
        output.WriteLine();
    }

    private static string Display(JObject row, string name) =>
        FetchXmlResultSet.ToDisplayText(row[name + FetchXmlResultSet.FormattedValueSuffix] ?? row[name]);

    private static string MetadataJson(CommandContext context, string? environment, long? count) =>
        System.Text.Json.JsonSerializer.Serialize(
            new CliExecutionMeta(environment, count, (long)Stopwatch.GetElapsedTime(context.StartedAt).TotalMilliseconds),
            CliResultJson.Default.CliExecutionMeta);

    private sealed class FlushFirstPage(CommandContext context) : IProgress<long>
    {
        private bool flushed;

        public void Report(long count)
        {
            if (flushed || count == 0)
                return;
            context.Invocation.HasStreamedRows = true;
            context.Output.Flush();
            flushed = true;
        }
    }
}

internal sealed record CliMessage(string Message);
internal sealed record CliQueryTranslation(string FetchXml);
internal sealed record CliProfileSummary(string Name, string Url, bool IsCurrent);
internal sealed record CliExecutionMeta(string? Environment, long? Count, long DurationMs);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CliMessage))]
[JsonSerializable(typeof(CliQueryTranslation))]
[JsonSerializable(typeof(CliProfileSummary[]))]
[JsonSerializable(typeof(CliExecutionMeta))]
[JsonSerializable(typeof(CliErrorEnvelope))]
[JsonSerializable(typeof(Connections.WhoAmIResult))]
[JsonSerializable(typeof(Sql.SqlExplanation))]
internal sealed partial class CliResultJson : JsonSerializerContext;
