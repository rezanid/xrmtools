namespace XrmTools.Cli.Tests;

public sealed class ODataOrderByCompletionTests
{
    [Theory]
    [InlineData("/accounts?$orderby=|", "_ownerid_value,accountid,accountnumber,fax,name,statecode", "")]
    [InlineData("/accounts?$orderby=name desc,  |", "_ownerid_value,accountid,accountnumber,fax,statecode", "")]
    [InlineData("/accounts?$orderby=|,NAME", "_ownerid_value,accountid,accountnumber,fax,statecode", "")]
    [InlineData("/accounts?$select=name&$orderby=na|", "name", "na")]
    [InlineData("/accounts?$orderby=name desc,AC|xx&$top=1", "accountid,accountnumber", "ACxx")]
    [InlineData("/accounts?$orderby=name|xx asc,fax", "name", "namexx")]
    [InlineData("/accounts?$orderby=ownerid/|", "name", "")]
    [InlineData("/accounts?$orderby=name,ownerid/|", "name", "")]
    [InlineData("/accounts?$orderby=ownerid/name desc,ownerid/|", "", "")]
    [InlineData("/accounts?$orderby=contact_customer_accounts/|", "", "")]
    [InlineData("/accounts(name='1',_ownerid_value='{{ownerId}}')?$select=name&$expand=ownerid($select=name)&$orderby=|", "", "")]
    [InlineData("/accounts(00000000-0000-0000-0000-000000000001)/contact_customer_accounts?$orderby=full|", "fullname", "full")]
    [InlineData("/accounts?$expand=contact_customer_accounts($orderby=|;$select=fullname)", "fullname,statecode", "")]
    [InlineData("/accounts?$expand=contact_customer_accounts($orderby=fullname asc,st|)", "statecode", "st")]
    [InlineData("/accounts?$expand=contact_customer_accounts($orderby=fullname asc,|)", "statecode", "")]
    [InlineData("/accounts?$expand=ownerid($orderby=|)", "", "")]
    [InlineData("/accounts?$expand=contact_customer_accounts/$count($orderby=|)", "", "")]
    [InlineData("/accounts?$expand=contact_customer_accounts($expand=anything;$orderby=|)", "", "")]
    [InlineData("/accounts?$orderby=contains(name,'a|'),", "", "")]
    public async Task CompletesColumnsForTheCollectionBeingSorted(string marked, string expected, string replacement)
    {
        var schema = await DataverseODataSchemaTests.ReadSchemaAsync("accounts");
        int offset = marked.IndexOf('|');
        var url = marked.Remove(offset, 1);
        var syntax = ODataUrlSyntax.Parse(url);
        var context = ODataSemanticCompletion.FindContext(syntax, url, offset, new Uri("https://example.invalid"));
        var items = context?.GetItems(schema, url, offset) ?? [];
        Assert.Equal(expected.Split(',', StringSplitOptions.RemoveEmptyEntries), items.Select(item => item.NewText));
        Assert.All(items, item => Assert.Equal(replacement, item.Replacement.Slice(url).ToString()));
    }

    [Theory]
    [InlineData("/accounts?$ord|", "$orderby=", "$ord")]
    [InlineData("/accounts?$expand=contacts($ord|)", "$orderby=", "$ord")]
    [InlineData("/accounts?$orderby=name |", "asc,desc", "")]
    [InlineData("/accounts?$orderby=name%20d|&$top=2", "desc", "d")]
    [InlineData("/accounts?$orderby=ownerid/name de|sc,fax", "desc", "desc")]
    [InlineData("/accounts?$expand=contacts($orderby=fullname |;$select=fullname)", "asc,desc", "")]
    [InlineData("/accounts?$orderby=name asc |", "", "")]
    [InlineData("/accounts?$orderby=name asc, |", "", "")]
    [InlineData("/accounts?$expand=contacts/$count($ord|)", "", "")]
    [InlineData("/accounts?$expand=contacts($expand=owner($ord|))", "", "")]
    public void CompletesSortOptionAndDirections(string marked, string expected, string replacement)
    {
        int offset = marked.IndexOf('|');
        var url = marked.Remove(offset, 1);
        var items = ODataQueryCompletion.GetItems(url, offset);
        Assert.Equal(expected.Split(',', StringSplitOptions.RemoveEmptyEntries), items.Select(item => item.NewText));
        Assert.All(items, item => Assert.Equal(replacement, item.Replacement.Slice(url).ToString()));
    }
}
