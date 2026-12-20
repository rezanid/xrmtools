namespace XrmTools.Cli.Tests;

public sealed class ODataFilterCompletionTests
{
    [Theory]
    [InlineData("/acc", "accounts")]
    [InlineData("/accounts?$select=attr", "attribute150")]
    [InlineData("/accounts?$filter=attr", "attribute150")]
    public async Task CompletesMetadataPastTheFirstHundredMatches(string target, string expected)
    {
        string fields = string.Concat(Enumerable.Range(0, 151).Select(i =>
            $"<Property Name=\"attribute{i:D3}\" Type=\"Edm.String\" />"));
        string sets = string.Concat(Enumerable.Range(0, 150).Select(i =>
            $"<EntitySet Name=\"account{i:D3}\" EntityType=\"Test.account\" />"));
        string xml = $"""
            <edmx:Edmx Version="4.0" xmlns:edmx="http://docs.oasis-open.org/odata/ns/edmx">
              <edmx:DataServices><Schema Namespace="Test" xmlns="http://docs.oasis-open.org/odata/ns/edm">
                <EntityType Name="account">{fields}</EntityType>
                <EntityContainer Name="Default">{sets}<EntitySet Name="accounts" EntityType="Test.account" /></EntityContainer>
              </Schema></edmx:DataServices>
            </edmx:Edmx>
            """;
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(xml));
        var schema = await DataverseODataSchema.ReadAsync(stream, TestContext.Current.CancellationToken);
        var items = ODataSemanticCompletion.FindContext(ODataUrlSyntax.Parse(target), target, target.Length,
            new Uri("https://example.invalid"))?.GetItems(schema, target, target.Length) ?? [];
        Assert.Equal(151, items.Length);
        Assert.Contains(items, item => item.Name == expected);
    }

    [Theory]
    [InlineData("/Categories?$filter=Cat|", "CategoryName")]
    [InlineData("/Categories?$filter=con|", "contains")]
    [InlineData("/Categories?$filter=contains(Cat|,'x')", "CategoryName")]
    [InlineData("/Categories?$filter=ID eq 0 and Cat|", "CategoryName")]
    [InlineData("/Categories?$filter=Address/Str|", "Street")]
    [InlineData("/Categories?$filter=Products/an|", "any")]
    [InlineData("/Categories?$filter=Active eq f|", "false")]
    [InlineData("/Categories?$filter=ID e|", "eq")]
    [InlineData("/Categories?$filter=ID |", "eq")]
    [InlineData("/Categories?$filter=ID eq 0 a|", "and")]
    [InlineData("/Categories?$expand=Products($filter=Pro|)", "ProductName")]
    public async Task CompletesOrdinaryFilterExpressions(string marked, string expected)
    {
        var (items, _) = await CompleteAsync(marked);
        Assert.Contains(items, item => item.Name == expected);
    }

    [Theory]
    [InlineData("/Categories?$filter=Products/an|", "any", "any(${1:p}:$1/$0)", "an")]
    [InlineData("/Categories?$filter=Products/a|l", "all", "all(${1:p}:$1/$0)", "al")]
    [InlineData("/Categories?$filter=Products/any(l:l/ReviewRequests/al|)", "all", "all(${1:l2}:$1/$0)", "al")]
    [InlineData("/Categories?$filter=Products/any(%6C:%6C/ReviewRequests/al|)", "all", "all(${1:l2}:$1/$0)", "al")]
    public async Task SuggestsLambdaSnippetsWithLinkedAliases(string marked, string name, string snippet, string replaced)
    {
        var (items, text) = await CompleteAsync(marked);
        var item = Assert.Single(items, item => item.Name == name);
        Assert.Equal(name + "(", item.NewText);
        Assert.Equal(snippet, item.SnippetText);
        Assert.Equal(replaced, item.Replacement.Slice(text).ToString());
    }

    [Fact]
    public async Task LoadsChoicesFromTheExpandedTable()
    {
        const string prefix = "/accounts?$expand=contact_customer_accounts($filter=statecode eq ";
        const string target = prefix + ")";
        var schema = await DataverseODataSchemaTests.ReadSchemaAsync("accounts");
        var completion = ODataFilterCompletion.Find(ODataUrlSyntax.Parse(target), target, 0, prefix.Length);
        Assert.NotNull(completion);
        await using var metadata = new MemoryStream("""{"OptionSet":{"Options":[{"Value":1}]}}"""u8.ToArray());
        var options = await DataverseChoiceOptions.ReadAsync(metadata, TestContext.Current.CancellationToken);
        var item = Assert.Single(completion.Value.GetItems(schema, target, prefix.Length, column =>
        {
            Assert.Equal(new DataverseChoiceColumn("contact", "statecode"), column);
            return options;
        }));
        Assert.Equal("1", item.NewText);
    }

    [Theory]
    [InlineData("/Categories?$filter=Products/any(p:p/Pro|)", "ProductName", "Pro")]
    [InlineData("/Categories?$filter=Products/all(p:p/Pro|ductNam)", "ProductName", "ProductNam")]
    [InlineData("/Categories?$filter=Products/any(p:p%2F%50ro|", "ProductName", "%50ro")]
    [InlineData("/Categories?$filter=Products/any(p:contains(p/Pro|,'test'))", "ProductName", "Pro")]
    [InlineData("/Categories?$filter=Products/any(p:p/ReviewRequests/all(r:r/Rev|))", "ReviewStatus", "Rev")]
    [InlineData("/Categories?$filter=Products/any(p:p/ReviewRequests/all(r:p/Pro|))", "ProductName", "Pro")]
    [InlineData("/Categories?$filter=Products/any(p:p/ReviewRequests/all(p:p/Rev|))", "ReviewStatus", "Rev")]
    [InlineData("/Categories?$filter=Products/any(p:p/Addr|)", "Address", "Addr")]
    [InlineData("/Categories?$filter=Products/any(p:p/Address/Str|)", "Street", "Str")]
    [InlineData("/Categories?$filter=Products/any(p:$it/Cat|)", "CategoryName", "Cat")]
    [InlineData("/Categories(1)/Products?$filter=ReviewRequests/any(r:r/Rev|)", "ReviewStatus", "Rev")]
    [InlineData("/Categories?$filter=Products/any(p:|)", "p", "")]
    [InlineData("/Categories?$filter=Products/any(p:|%20)", "p", "")]
    [InlineData("/Categories?$expand=Products($filter=ReviewRequests/any(r:r/Rev|))", "ReviewStatus", "Rev")]
    [InlineData("/Categories?$expand=Products($expand=ReviewRequests($filter=Products/any(p:p/Pro|)))", "ProductName", "Pro")]
    [InlineData("/LeaveRequests?$expand=Products($filter=ReviewRequests/any(r:$it/Rev|))", "ReviewStatus", "Rev")]
    [InlineData("/Categories?$filter=Products/any(p:p/Pro|ductName eq 'x') and p/Pro", "ProductName", "ProductName")]
    public async Task ResolvesLambdaAliasesAndReplacesOnlyTheActiveToken(string marked, string expected, string replacement)
    {
        var (items, text) = await CompleteAsync(marked);
        var candidate = Assert.Single(items, item => item.Name == expected);
        Assert.Equal(replacement, candidate.Replacement.Slice(text).ToString());
    }

    [Theory]
    [InlineData("/Categories?$filter=Products/any(p:q/Pro|)")]
    [InlineData("/Categories?$filter=Products/all(p:p/ReviewRequests/any(p:p/ProductN|))")]
    [InlineData("/Categories?$filter=Products/any(p:p/ReviewRequests/Rev|)")]
    [InlineData("/Categories?$filter=Address/any(p:p/Str|)")]
    [InlineData("/Categories?$filter=Products/any(p:p/ProductName eq 'p/Pro|')")]
    [InlineData("/Categories?$filter=Products/any(p:p/ProductName eq 'x') and p/Pro|")]
    public async Task AvoidsSuggestionsOutsideTheCurrentScope(string marked)
    {
        var (items, _) = await CompleteAsync(marked);
        Assert.Empty(items);
    }

    private static async Task<(QueryCompletion[] Items, string Text)> CompleteAsync(string marked)
    {
        int offset = marked.IndexOf('|');
        string target = marked.Remove(offset, 1);
        var schema = await ODataSchemaBindingTests.ReadCorpusSchemaAsync();
        return (ODataSemanticCompletion.FindContext(ODataUrlSyntax.Parse(target), target, offset,
            new Uri("https://example.invalid"))?.GetItems(schema, target, offset) ?? [], target);
    }
}
