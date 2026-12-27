using BenchmarkDotNet.Attributes;
using XrmTools.Cli.FetchXml;
using XrmTools.Environments;

namespace XrmTools.Cli.Benchmarks;

[MemoryDiagnoser]
public class FetchXmlEditorBenchmarks
{
    private FetchXmlMetadataBinding metadata = null!;
    private string query = null!;
    private FetchXmlEditorDocument editing = null!;
    private FetchXmlLanguageServer.Position caret;

    [Params(8, 80)]
    public int Conditions { get; set; }

    [GlobalSetup]
    public void SetUp()
    {
        var columns = Enumerable.Range(0, 100).Select(index =>
        {
            var name = $"column{index:D3}";
            return new DataverseColumnMetadata(name, null, name, "", "StringType", null, null, null, null);
        }).ToArray();
        var account = new DataverseTableMetadata(columns, [], []);
        var names = Enumerable.Range(0, 1000).Select(index => $"table{index:D4}")
            .ToDictionary(name => name, name => new DataverseTableSuggestion(name, name, "Standard"), StringComparer.Ordinal);
        names.Add("account", new("account", "Account", "Standard"));
        metadata = new(names, name => name == "account" ? account : null);
        var conditions = string.Join("\n", Enumerable.Range(0, Conditions).Select(index =>
            $"    <condition attribute='column{index:D3}' operator='eq' value='active' />"));
        string prefix = $"<fetch>\n  <entity name='account'>\n  <filter>\n{conditions}\n";
        const string suffix = "  </filter>\n  </entity>\n</fetch>";
        query = prefix + suffix;
        const string edit = "    <condition attribute='column0";
        editing = new(1, prefix + edit + "' operator='eq' value='active' />\n" + suffix);
        caret = editing.PositionAt(prefix.Length + edit.Length);
        if (ParseAndValidate() != 0 || CompleteWarmColumn() != columns.Length)
            throw new InvalidOperationException("The benchmark fixture must validate and complete against its metadata.");
    }

    [Benchmark]
    public int ParseAndValidate()
    {
        var document = new FetchXmlEditorDocument(1, query);
        var diagnostics = new List<FetchXmlDiagnostic>();
        metadata.Validate(document.Document.Root, diagnostics);
        return document.Document.Diagnostics.Count + diagnostics.Count;
    }

    [Benchmark]
    public int CompleteWarmColumn() => editing.Complete(caret, metadata).Length;
}
