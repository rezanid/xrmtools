using System.Text;

namespace XrmTools.Cli.Tests;

public sealed class ODataKeyCompletionTests
{
    [Theory]
    [InlineData("/accounts(|)", "accountid,accountnumber,name,fax,_ownerid_value")]
    [InlineData("/accounts(na|)", "name")]
    [InlineData("/accounts(na|me='Ada')", "name")]
    [InlineData("/accounts(name='A,=B',|)", "fax")]
    [InlineData("/accounts(fa|,name='Ada')", "fax")]
    [InlineData("/accounts(name='Ada'%2Cfa|", "fax")]
    [InlineData("/accounts(name='Ada', |)", "fax")]
    [InlineData("/accounts(accountnumber='A',|)", "")]
    [InlineData("/accounts(name=|'Ada')", "")]
    [InlineData("/accounts(name='A,|B')", "")]
    [InlineData("/accounts({{account|Id}})", "")]
    [InlineData("/accounts(00000000-|0000-0000-0000-000000000000)", "")]
    [InlineData("/accounts()|", "")]
    public async Task CompletesOnlyKeyNamesInCompatibleGroups(string marked, string expected)
    {
        var (context, target, offset) = GetContext(marked);
        var schema = await DataverseODataSchemaTests.ReadSchemaAsync("accounts");
        var keys = await ReadKeysAsync();
        var items = context?.GetItems(schema, target, offset, keys) ?? [];
        Assert.Equal(expected, string.Join(',', items.Select(item => item.Name)));
        foreach (var item in items)
            Assert.Equal(item.Name == "name" && target.Contains("name=", StringComparison.Ordinal) ? item.Name : item.Name + "=",
                item.NewText);
        if (marked.Contains("na|me", StringComparison.Ordinal))
            Assert.Equal("name", Assert.Single(items).Replacement.Slice(target).ToString());
    }

    [Fact]
    public async Task ReadsOnlyUsableAlternateKeysAndOffersPrimaryKeyWithoutThem()
    {
        var keys = await ReadKeysAsync();
        Assert.Collection(keys.GetGroups("accounts"),
            key => Assert.Equal(["accountnumber"], key),
            key => Assert.Equal(["name", "fax"], key),
            key => Assert.Equal(["ownerid"], key));
        Assert.Empty(keys.GetGroups("contacts"));
        var schema = await DataverseODataSchemaTests.ReadSchemaAsync("accounts");
        var (context, target, offset) = GetContext("/accounts(|)");
        Assert.Equal("accountid=", Assert.Single(context!.Value.GetItems(schema, target, offset)).NewText);
    }

    private static (ODataCompletionContext? Context, string Target, int Offset) GetContext(string marked)
    {
        int offset = marked.IndexOf('|');
        string target = marked.Remove(offset, 1);
        return (ODataSemanticCompletion.FindContext(ODataUrlSyntax.Parse(target), target, offset,
            new Uri("https://example.invalid")), target, offset);
    }

    private static async Task<DataverseAlternateKeys> ReadKeysAsync()
    {
        const string json = """
            {"value":[
              {"EntitySetName":"accounts","Keys":[
                 {"KeyAttributes":["accountnumber"],"EntityKeyIndexStatus":"Active"},
                 {"KeyAttributes":["name","fax"],"EntityKeyIndexStatus":"Active"},
                 {"KeyAttributes":["ownerid"],"EntityKeyIndexStatus":"Active"},
                 {"KeyAttributes":["pending"],"EntityKeyIndexStatus":"InProgress"},
                 {"KeyAttributes":["bad",null],"EntityKeyIndexStatus":"Active"}]},
              {"EntitySetName":"contacts","Keys":[]},
              {"EntitySetName":null,"Keys":[]}]}
            """;
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return await DataverseAlternateKeys.ReadAsync(stream, TestContext.Current.CancellationToken);
    }
}
