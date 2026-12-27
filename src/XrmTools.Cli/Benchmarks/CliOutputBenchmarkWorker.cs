using System.Diagnostics;
using System.Text;
using Newtonsoft.Json.Linq;
using XrmTools.FetchXml;

namespace XrmTools.Cli.Benchmarks;

internal static class CliOutputBenchmarkWorker
{
    internal static async Task MeasureStartupAsync(string executable, string[] command)
    {
        var info = new ProcessStartInfo(Path.GetFullPath(executable))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in command)
            info.ArgumentList.Add(argument);
        info.Environment["XRMTOOLS_HOME"] = "unusable-relative-data-directory";
        var samples = new double[25];
        for (var i = -3; i < samples.Length; i++)
        {
            var start = Stopwatch.GetTimestamp();
            using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start CLI.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            try { await process.WaitForExitAsync(timeout.Token); }
            finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            if ((await output).Length == 0 || (await error).Length != 0 || process.ExitCode != 0)
                throw new InvalidOperationException("Discovery invocation failed.");
            if (i >= 0)
                samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        Array.Sort(samples);
        Console.WriteLine(FormattableString.Invariant(
            $"{string.Join(' ', command)}: median {samples[12]:F3} ms, p95 {samples[23]:F3} ms"));
    }

    internal static async Task RunAsync(string implementation, string format, int rows)
    {
        for (var i = 0; i < 4; i++)
            await ExportAsync(new MeasuringWriter(), Math.Min(rows, 5000));

        var output = new MeasuringWriter();
        using var process = Process.GetCurrentProcess();
        var before = GC.GetTotalAllocatedBytes(precise: true);
        output.Start = Stopwatch.GetTimestamp();
        var count = await ExportAsync(output, rows);
        var elapsed = Stopwatch.GetElapsedTime(output.Start).TotalMilliseconds;
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        if (count != rows || output.Characters < rows)
            throw new InvalidOperationException("The formatter did not consume the fixture.");
        Console.WriteLine(FormattableString.Invariant(
            $"{implementation} {format} {rows}: {elapsed:F2} ms; {rows * 1000 / elapsed:F0} rows/s; {allocated} B; peak {process.PeakWorkingSet64} B; first {output.FirstMilliseconds:F3} ms; chars {output.Characters}"));

        Task<long> ExportAsync(MeasuringWriter writer, int size)
        {
            var position = 0;
            var run = new FetchXmlRun("<fetch><entity name='contact'/></fetch>", 500, (_, _) =>
            {
                var page = new JArray();
                var end = Math.Min(size, position + 500);
                for (; position < end; position++)
                    page.Add(new JObject { ["id"] = position, ["name"] = "Jos\u00e9, Example", ["flag"] = true, ["note"] = JValue.CreateNull() });
                return Task.FromResult(new FetchXmlQueryPage(page, position < size,
                    position < size ? FormattableString.Invariant($"<cookie page='{position}'/>") : null));
            });
            if (implementation == "before")
                return FetchXmlResultExport.WriteAllAsync(writer,
                    format == "csv" ? FetchXmlExportFormat.Csv : FetchXmlExportFormat.Json, run, null, default);

            var context = new CommandContext([], new Dictionary<string, string>(), writer, TextWriter.Null, default)
            {
                StartedAt = Stopwatch.GetTimestamp(), Format = format
            };
            return CliResults.WriteRowsAsync(context, run, "fixture");
        }
    }

    private sealed class MeasuringWriter : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
        internal long Start;
        internal long Characters;
        internal double FirstMilliseconds;
        public override void Write(char value) => Count(1);
        public override void Write(string? value) => Count(value?.Length ?? 0);
        public override void Write(char[] buffer, int index, int count) => Count(count);
        public override void Write(ReadOnlySpan<char> buffer) => Count(buffer.Length);

        private void Count(int count)
        {
            if (count == 0)
                return;
            if (Characters == 0)
                FirstMilliseconds = Stopwatch.GetElapsedTime(Start).TotalMilliseconds;
            Characters += count;
        }
    }
}
