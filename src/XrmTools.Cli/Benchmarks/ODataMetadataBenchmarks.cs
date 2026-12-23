using System.Text;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using XrmTools.Runtime.Metadata;

namespace XrmTools.Cli.Benchmarks;

[MemoryDiagnoser]
[Config(typeof(TailLatency))]
public class ODataMetadataBenchmarks
{
    private const string Target = "/table0({{account1_id}})?$select=name,col";
    private const string BindingTarget = "/table0({{account1_id}})?$select=column0,column1&$expand=related($select=column2)&$filter=column3%20eq%20'example'";
    private const string NestedExpansionTarget = "/table0?$expand=related($select=column)";
    private const string OperationTarget = "/GetBySize(Si)";
    private static readonly Uri Organization = new("https://benchmark.example.invalid");
    private byte[] metadata = null!;
    private DataverseODataSchema schema = null!;
    private ODataUrlSyntax syntax = null!;
    private ODataUrlSyntax bindingSyntax = null!;
    private ODataUrlSyntax nestedExpansionSyntax = null!;
    private ODataUrlSyntax operationSyntax = null!;

    [Params(100, 1000)]
    public int EntitySets { get; set; }

    [GlobalSetup]
    public async Task SetUp()
    {
        var xml = new StringBuilder("""<Schema Namespace="Benchmark" xmlns="http://docs.oasis-open.org/odata/ns/edm">""");
        for (int entity = 0; entity < EntitySets; entity++)
        {
            xml.Append($"""<EntityType Name="type{entity}">""");
            for (int column = 0; column < 50; column++)
                xml.Append($"""<Property Name="column{column}" Type="Edm.String" />""");
            if (entity == 0)
                xml.Append("""<NavigationProperty Name="related" Type="Collection(Benchmark.type1)" />""");
            xml.Append("</EntityType>");
        }
        xml.Append("""
            <Function Name="GetBySize">
              <Parameter Name="Size" Type="Edm.Int32" />
              <ReturnType Type="Edm.Int32" />
            </Function>
            """);
        xml.Append("""<EntityContainer Name="Default">""");
        for (int entity = 0; entity < EntitySets; entity++)
            xml.Append($"""<EntitySet Name="table{entity}" EntityType="Benchmark.type{entity}" />""");
        xml.Append("""
            <FunctionImport Name="GetBySize" Function="Benchmark.GetBySize" />
            </EntityContainer></Schema>
            """);
        metadata = Encoding.UTF8.GetBytes(xml.ToString());
        using var stream = new MemoryStream(metadata);
        schema = await DataverseODataSchema.ReadAsync(stream, CancellationToken.None);
        syntax = ODataUrlSyntax.Parse(Target);
        bindingSyntax = ODataUrlSyntax.Parse(BindingTarget);
        nestedExpansionSyntax = ODataUrlSyntax.Parse(NestedExpansionTarget);
        operationSyntax = ODataUrlSyntax.Parse(OperationTarget);
        if (BindCachedRequest()) throw new InvalidOperationException("The benchmark target must bind against the fixture.");
        if (CompleteNestedExpansion() != 50 || CompleteOperationParameter() != 1)
            throw new InvalidOperationException("The nested expansion or operation fixture did not bind.");
    }

    [Benchmark]
    public async Task<int> ParseAndIndexCsdl()
    {
        using var stream = new MemoryStream(metadata);
        var index = await DataverseODataSchema.ReadAsync(stream, CancellationToken.None);
        return index.EntitySets.Length;
    }

    [Benchmark]
    public int CompleteWarmSelect()
    {
        var syntax = ODataUrlSyntax.Parse(Target);
        return CompleteSelect(syntax);
    }

    [Benchmark]
    public int CompleteCachedSelect() => CompleteSelect(syntax);

    [Benchmark]
    public bool BindCachedRequest() => new ODataSchemaBinding(schema, BindingTarget).FindError(bindingSyntax, 0).HasValue;

    [Benchmark]
    public int CompleteValidatedSelect()
    {
        var parsed = ODataUrlSyntax.Parse(Target);
        if (ODataUrlValidation.FindError(Target, parsed) is not null)
            throw new InvalidOperationException("The benchmark target must be valid.");
        return CompleteSelect(parsed);
    }

    [Benchmark]
    public int CompleteNestedExpansion() =>
        Complete(NestedExpansionTarget, nestedExpansionSyntax, NestedExpansionTarget.Length - 6);

    [Benchmark]
    public int CompleteOperationParameter() =>
        Complete(OperationTarget, operationSyntax, OperationTarget.Length - 1);

    [Benchmark]
    public int CompleteRepeatedEdits()
    {
        int count = 0;
        for (int edit = 0; edit < 5; edit++)
        {
            string target = $"/table0?$expand=related($select=column{edit})";
            count += Complete(target, ODataUrlSyntax.Parse(target), target.Length);
        }
        return count;
    }

    private int CompleteSelect(ODataUrlSyntax parsed)
    {
        return Complete(Target, parsed, Target.Length);
    }

    private int Complete(string target, ODataUrlSyntax parsed, int offset)
    {
        var context = ODataSemanticCompletion.FindContext(parsed, target, offset, Organization);
        return context?.GetItems(schema, target, offset).Length ?? 0;
    }

    private sealed class TailLatency : ManualConfig
    {
        public TailLatency() => AddColumn(StatisticColumn.P95);
    }
}
