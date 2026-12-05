namespace XrmTools.Cli.Tests;

public sealed class ODataOperationCompletionTests
{
    [Theory]
    [InlineData("GET", "/api/data/v9.2/TheB|", "TheBestProduct", "TheBestProduct()", "Size: Edm.Int32")]
    [InlineData("GET", "/TheB|()", "TheBestProduct", "TheBestProduct", "Size: Edm.Int32")]
    [InlineData("POST", "/Act|", "Activation", "Activation", "Activation()")]
    [InlineData("GET", "/Products(1)/Av|", "Model.Available", "Model.Available()", "Edm.Boolean")]
    [InlineData("GET", "/Products/Model.Av|()", "Model.Available", "Model.Available", "Edm.Boolean")]
    [InlineData("GET", "/Products(1)/Model.Calc|", "Model.Calculate", "Model.Calculate(", "Amount: Edm.Decimal")]
    [InlineData("POST", "/LeaveRequests(4)/|", "Model.Rejection", "Model.Rejection", "Model.Rejection()")]
    [InlineData("POST", "/LeaveRequests(4)/Rej|", "Model.Rejection", "Model.Rejection", "Model.Rejection()")]
    [InlineData("GET", "/TheBestProduct(Si|)", "Size", "Size=", "Edm.Int32")]
    [InlineData("GET", "/TheBestProduct(S|ize=3)", "Size", "Size", "Edm.Int32")]
    [InlineData("GET", "/TheBestProduct(Size=3,|)", "Format", "Format=", "Edm.String")]
    [InlineData("GET", "/Products(1)/m.Calculate(Am|", "Amount", "Amount=", "Edm.Decimal")]
    [InlineData("GET", "/Categories(1)/Products(2)/Calc|", "Model.Calculate", "Model.Calculate(", "Amount: Edm.Decimal")]
    public async Task CompletesOperationsAndFunctionParameters(string method, string marked, string label, string edit, string detail)
    {
        var matches = await CompleteAsync(method, marked);
        var item = Assert.Single(matches, item => item.Name == label);
        Assert.Equal(edit, item.NewText);
        Assert.Contains(detail, item.Detail);
        if (marked.Contains("/Rej|", StringComparison.Ordinal)) Assert.Equal("Rejection", item.FilterText);
        if (marked.Contains("(S|ize", StringComparison.Ordinal)) Assert.Equal("Size", item.Replacement.Slice(marked.Replace("|", "")).ToString());
    }

    [Theory]
    [InlineData("GET", "/Act|")]
    [InlineData("POST", "/TheB|")]
    [InlineData("PATCH", "/TheB|")]
    [InlineData("POST", "/LeaveRequests/Rej|")]
    [InlineData("POST", "/Products(1)/Rej|")]
    [InlineData("GET", "/Products/Calc|")]
    [InlineData("GET", "/TheBestProduct(Size=|3)")]
    [InlineData("GET", "/TheBestProduct(Unknown=3,|)")]
    [InlineData("GET", "https://other.invalid/api/data/v9.2/TheB|")]
    public async Task HidesInapplicableOperationsAndParameters(string method, string marked) =>
        Assert.Empty(await CompleteAsync(method, marked));

    private static async Task<QueryCompletion[]> CompleteAsync(string method, string marked)
    {
        int offset = marked.IndexOf('|');
        string target = marked.Remove(offset, 1);
        var schema = await ODataSchemaBindingTests.ReadCorpusSchemaAsync();
        return ODataSemanticCompletion.FindContext(ODataUrlSyntax.Parse(target), target, offset,
            new Uri("https://example.invalid"), method)?.GetItems(schema, target, offset, method: method) ?? [];
    }
}
