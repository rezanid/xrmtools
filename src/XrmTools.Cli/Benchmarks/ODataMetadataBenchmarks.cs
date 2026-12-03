using System.Text;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;

namespace XrmTools.Cli.Benchmarks;

[MemoryDiagnoser]
public class ODataMetadataBenchmarks
{
    private const string Target = "/table0({{account1_id}})?$select=name,col";
    private const string BindingTarget = "/table0({{account1_id}})?$select=column0,column1&$expand=related($select=column2)&$filter=column3%20eq%20'example'";
    private static readonly Uri Organization = new("https://benchmark.example.invalid");
    private byte[] metadata = null!;
    private DataverseODataSchema schema = null!;
    private ODataUrlSyntax syntax = null!;
    private ODataUrlSyntax bindingSyntax = null!;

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
        xml.Append("""<EntityContainer Name="Default">""");
        for (int entity = 0; entity < EntitySets; entity++)
            xml.Append($"""<EntitySet Name="table{entity}" EntityType="Benchmark.type{entity}" />""");
        xml.Append("</EntityContainer></Schema>");
        metadata = Encoding.UTF8.GetBytes(xml.ToString());
        using var stream = new MemoryStream(metadata);
        schema = await DataverseODataSchema.ReadAsync(stream, CancellationToken.None);
        syntax = ODataUrlSyntax.Parse(Target);
        bindingSyntax = ODataUrlSyntax.Parse(BindingTarget);
        if (BindCachedRequest()) throw new InvalidOperationException("The benchmark target must bind against the fixture.");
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

    private int CompleteSelect(ODataUrlSyntax parsed)
    {
        var context = ODataSemanticCompletion.FindContext(parsed, Target, Target.Length, Organization);
        return context?.GetItems(schema, Target, Target.Length).Length ?? 0;
    }
}
