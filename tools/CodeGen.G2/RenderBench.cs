using System.Diagnostics;
using System.Text.Json;
using XrmTools.CodeGeneration;

internal static class RenderBench
{
    public static async Task<int> RunAsync(int iterations)
    {
        if (iterations < 1) throw new ArgumentOutOfRangeException(nameof(iterations));
        const string input = "<!-- fx.return_mode: single --><fetch><entity name='account'><filter><condition attribute='name' operator='eq' value='{{company:Contoso}}'/></filter></entity></fetch>";
        var fetch = (await FetchGeneration.AnalyzeAsync(input)).Value ?? throw new InvalidOperationException("Fetch analysis failed.");
        var template = FetchTemplateResolver.Resolve(new EmptySource(), "Accounts.fetch", null, null, null, null).Value
            ?? throw new InvalidOperationException("Template resolution failed.");
        var sqlInput = SqlGeneration.Analyze("SELECT TOP (1) name FROM account", SqlGenerationMode.Local).Value
            ?? throw new InvalidOperationException("SQL analysis failed.");
        var sql = (await SqlGeneration.PrepareAsync(sqlInput)).Value ?? throw new InvalidOperationException("SQL preparation failed.");
        var options = new FetchRenderOptions("SdkPluginsCS10", "Accounts", "");
        (double Ms, long Bytes) Measure(Func<GenerationResult<string>> action)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            var result = action();
            double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            if (result.Value is null) throw new InvalidOperationException(string.Join("; ", result.Diagnostics));
            return (elapsed, bytes);
        }
        var fetchCold = Measure(() => FetchGeneration.Render(fetch, template, options));
        var sqlCold = Measure(() => SqlGeneration.Render(sql, "Accounts", options.DefaultNamespace));
        var fetchWarm = new List<(double Ms, long Bytes)>();
        var sqlWarm = new List<(double Ms, long Bytes)>();
        for (int i = 0; i < iterations + 5; i++)
        {
            var f = Measure(() => FetchGeneration.Render(fetch, template, options));
            var s = Measure(() => SqlGeneration.Render(sql, "Accounts", options.DefaultNamespace));
            if (i >= 5) { fetchWarm.Add(f); sqlWarm.Add(s); }
        }
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            fetchColdMs = fetchCold.Ms, fetchColdBytes = fetchCold.Bytes,
            sqlColdMs = sqlCold.Ms, sqlColdBytes = sqlCold.Bytes,
            fetchWarmMs = fetchWarm.Select(x => x.Ms), fetchWarmBytes = fetchWarm.Select(x => x.Bytes),
            sqlWarmMs = sqlWarm.Select(x => x.Ms), sqlWarmBytes = sqlWarm.Select(x => x.Bytes)
        }));
        return 0;
    }

    private sealed class EmptySource : ITemplateContentSource
    {
        public bool TryRead(string path, out string content) { content = ""; return false; }
    }
}
