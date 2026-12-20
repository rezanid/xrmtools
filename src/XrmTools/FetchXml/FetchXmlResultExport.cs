#nullable enable
namespace XrmTools.FetchXml;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

internal enum FetchXmlExportFormat { Csv, Json, Markdown }

internal sealed class FetchXmlResultExport(
    IReadOnlyList<FetchXmlResultColumn> columns, IReadOnlyList<FetchXmlResultRow> rows)
{
    private static readonly char[] CsvSpecialCharacters = [',', '"', '\r', '\n'];

    internal string GetText(FetchXmlExportFormat format)
    {
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        Write(output, format);
        return output.ToString();
    }

    internal void Save(string path, FetchXmlExportFormat format)
        => SaveAtomicallyAsync(path, format, output =>
        {
            Write(output, format);
            return Task.CompletedTask;
        }, CancellationToken.None).GetAwaiter().GetResult();

    internal static Task SaveAllAsync(string path, FetchXmlExportFormat format, FetchXmlRun run, IProgress<long> progress,
        CancellationToken token) => SaveAllAsync(path, format, run, progress, token, null);

    internal static Task SaveAllAsync(string path, FetchXmlExportFormat format, FetchXmlRun run, IProgress<long>? progress,
        CancellationToken token, Action<long>? validateCount) => SaveAtomicallyAsync(path, format, async output =>
    {
        var count = await WriteAllAsync(output, format, run, progress, token).ConfigureAwait(false);
        validateCount?.Invoke(count);
    }, token);

    internal static Task<long> WriteAllAsync(TextWriter output, FetchXmlExportFormat format, FetchXmlRun run,
        IProgress<long>? progress, CancellationToken token) => format == FetchXmlExportFormat.Json
        ? WriteAllJsonAsync(output, run, progress, token)
        : WriteAllTableAsync(output, format, run, progress, token);

    private static async Task SaveAtomicallyAsync(string path, FetchXmlExportFormat format,
        Func<TextWriter, Task> write, CancellationToken token)
    {
        var directory = Path.GetDirectoryName(path) ?? throw new ArgumentException("Choose a destination file.", nameof(path));
        var temporary = Path.Combine(directory, $".xrmtools-{Guid.NewGuid():N}.tmp");
        bool overwrite = File.Exists(path);
        try
        {
            token.ThrowIfCancellationRequested();
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            using (var output = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: format == FetchXmlExportFormat.Csv), 65536))
                await write(output).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();
            if (overwrite) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<long> VisitRowsAsync(FetchXmlRun run, Action<JObject> writeRow, IProgress<long>? progress,
        CancellationToken token)
    {
        if (run.InitialWindow is { } window)
        {
            long written = 0;
            while (true)
            {
                var result = await run.FetchWindowAsync(window, token).ConfigureAwait(false);
                foreach (var row in result.Rows.OfType<JObject>())
                {
                    token.ThrowIfCancellationRequested();
                    writeRow(row);
                    written++;
                }
                progress?.Report(written);
                if (result.NextWindow is not { } next) return written;
                window = next;
            }
        }
        var (firstPage, cookie) = run.ExportStart;
        long count = 0;
        long read = 0;
        for (int page = firstPage; ; page = checked(page + 1))
        {
            var result = await run.FetchAsync(page, cookie, token).ConfigureAwait(false);
            read += result.CountBeforeFiltering;
            foreach (var row in result.Rows.OfType<JObject>())
            {
                token.ThrowIfCancellationRequested();
                writeRow(row);
                count++;
            }
            progress?.Report(count);
            if (run.IsLimitedByTop) return count;

            var next = FetchXmlRun.DecodeCookie(result.Cookie);
            if (next is null && (cookie is null || result.More) && read >= FetchXmlRun.SimplePagingLimit)
                throw new InvalidOperationException("Dataverse reached the 50,000-row simple paging limit without a paging cookie. Narrow the query or change its sort to support paging cookies.");
            if (!result.More) return count;
            if (result.CountBeforeFiltering == 0 || next is not null && next == cookie)
                throw new InvalidOperationException("Dataverse did not advance to the next page.");
            cookie = next;
        }
    }

    private static async Task<long> WriteAllJsonAsync(TextWriter output, FetchXmlRun run, IProgress<long>? progress, CancellationToken token)
    {
        using var json = new JsonTextWriter(output)
        {
            CloseOutput = false, AutoCompleteOnClose = false, Formatting = Formatting.Indented
        };
        json.WriteStartArray();
        var count = await VisitRowsAsync(run, row =>
        {
            json.WriteStartObject();
            foreach (var property in row.Properties())
            {
                if (FetchXmlResultSet.IsAnnotation(property.Name)) continue;
                property.WriteTo(json);
            }
            json.WriteEndObject();
        }, progress, token).ConfigureAwait(false);
        json.WriteEndArray();
        output.WriteLine();
        return count;
    }

    private static async Task<long> WriteAllTableAsync(TextWriter output, FetchXmlExportFormat format, FetchXmlRun run,
        IProgress<long>? progress, CancellationToken token)
    {
        var columns = new List<string>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        // Discover the union of columns before writing headers. Only one row is read back at a time.
        var spoolPath = Path.Combine(Path.GetTempPath(), $"xrmtools-fetchxml-{Guid.NewGuid():N}.tmp");
        using var spool = new FileStream(spoolPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536,
            FileOptions.DeleteOnClose | FileOptions.SequentialScan);
        long count;
        using (var staged = new StreamWriter(spool, new UTF8Encoding(false), 65536, leaveOpen: true))
        {
            count = await VisitRowsAsync(run, row =>
            {
                var display = new JObject();
                foreach (var property in row.Properties())
                {
                    if (FetchXmlResultSet.IsAnnotation(property.Name)) continue;
                    if (names.Add(property.Name)) columns.Add(property.Name);
                    display[property.Name] = FetchXmlResultSet.ToDisplayText(
                        row[property.Name + FetchXmlResultSet.FormattedValueSuffix] ?? property.Value);
                }
                staged.WriteLine(display.ToString(Formatting.None));
            }, progress, token).ConfigureAwait(false);
        }

        spool.Position = 0;
        using var reader = new StreamReader(spool);
        if (columns.Count == 0) return count;
        Action<TextWriter, IEnumerable<string>> writeRow = format == FetchXmlExportFormat.Csv ? WriteCsvRow : WriteMarkdownRow;
        writeRow(output, columns);
        if (format == FetchXmlExportFormat.Markdown) WriteMarkdownRow(output, columns.Select(_ => "---"));
        while (reader.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            using var json = new JsonTextReader(new StringReader(line)) { DateParseHandling = DateParseHandling.None };
            var row = JObject.Load(json);
            writeRow(output, columns.Select(column => (string?)row[column] ?? ""));
        }
        return count;
    }

    private void Write(TextWriter output, FetchXmlExportFormat format)
    {
        switch (format)
        {
            case FetchXmlExportFormat.Csv:
                WriteCsvRow(output, columns.Select(column => column.Name));
                foreach (var row in rows) WriteCsvRow(output, columns.Select(column => row[column.Index]));
                break;
            case FetchXmlExportFormat.Json:
                WriteJson(output);
                break;
            case FetchXmlExportFormat.Markdown:
                WriteMarkdownRow(output, columns.Select(column => column.Name));
                WriteMarkdownRow(output, columns.Select(_ => "---"));
                foreach (var row in rows) WriteMarkdownRow(output, columns.Select(column => row[column.Index]));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(format));
        }
    }

    private static void WriteCsvRow(TextWriter output, IEnumerable<string> values)
    {
        output.Write(string.Join(",", values.Select(value =>
            value.IndexOfAny(CsvSpecialCharacters) < 0 ? value : "\"" + value.Replace("\"", "\"\"") + "\"")));
        output.Write("\r\n");
    }

    private void WriteJson(TextWriter output)
    {
        using var json = new JsonTextWriter(output) { CloseOutput = false, Formatting = Formatting.Indented };
        json.WriteStartArray();
        foreach (var row in rows)
        {
            json.WriteStartObject();
            foreach (var column in columns)
            {
                json.WritePropertyName(column.Name);
                if (row.GetRawValue(column.Index) is { } value && value.Type != JTokenType.Undefined) value.WriteTo(json);
                else json.WriteNull();
            }
            json.WriteEndObject();
        }
        json.WriteEndArray();
        output.WriteLine();
    }

    private static void WriteMarkdownRow(TextWriter output, IEnumerable<string> values)
    {
        output.Write("|");
        foreach (var value in values)
        {
            output.Write(' ');
            for (int i = 0; i < value.Length; i++)
            {
                switch (value[i])
                {
                    case '\r':
                        if (i + 1 < value.Length && value[i + 1] == '\n') i++;
                        output.Write("<br>");
                        break;
                    case '\n': output.Write("<br>"); break;
                    case '<': output.Write("&lt;"); break;
                    case '>': output.Write("&gt;"); break;
                    case '&': output.Write("&amp;"); break;
                    case '\\' or '|' or '`' or '*' or '_' or '[' or ']' or '~':
                        output.Write('\\');
                        output.Write(value[i]);
                        break;
                    default: output.Write(value[i]); break;
                }
            }
            output.Write(" |");
        }
        output.WriteLine();
    }
}
