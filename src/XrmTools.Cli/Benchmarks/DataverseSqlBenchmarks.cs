using BenchmarkDotNet.Attributes;
using XrmTools.Sql;

namespace XrmTools.Cli.Benchmarks;

[MemoryDiagnoser]
public class DataverseSqlBenchmarks
{
    private string query = null!;
    private string[] edits = null!;

    [Params(4, 40)]
    public int Conditions { get; set; }

    [GlobalSetup]
    public void SetUp()
    {
        var conditions = Enumerable.Range(0, Conditions).Select(index => $"column{index} = N'Contoso & Sons'");
        query = "SELECT TOP (25) name, accountnumber FROM dbo.account WHERE " +
            string.Join(" AND ", conditions) + " ORDER BY name";
        edits = [query[..^4], query[..^3], query[..^2], query[..^1], query];
    }

    [Benchmark]
    public int CompileSelect() => DataverseSqlCompiler.Compile(query).FetchXml.Length;

    [Benchmark(OperationsPerInvoke = 5)]
    public int AnalyzeEditTrace()
    {
        int valid = 0;
        foreach (var edit in edits)
            if (DataverseSqlCompiler.Analyze(edit).Query is not null) valid++;
        return valid;
    }
}
