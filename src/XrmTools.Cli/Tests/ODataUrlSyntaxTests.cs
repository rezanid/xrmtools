namespace XrmTools.Cli.Tests;

public sealed class ODataUrlSyntaxTests
{
    [Fact]
    public void SeparatesKeyedSegmentsAndQueryOptionsInSampleRequests()
    {
        const string target = "https://example.invalid/api/data/v9.2/contacts({{createContact.response.body.$.contactid}})/parentcustomerid_account?$select=accountid,name";
        var syntax = ODataUrlSyntax.Parse(target);

        Assert.Equal(new[] { "api", "data", "v9.2", "contacts", "parentcustomerid_account" },
            syntax.Path.Select(segment => segment.Name.Slice(target).ToString()));
        Assert.Equal("({{createContact.response.body.$.contactid}})", syntax.Path[3].Arguments!.Value.Slice(target).ToString());
        var option = Assert.Single(syntax.Query);
        Assert.Equal("$select", option.Name.Slice(target).ToString());
        Assert.Equal("accountid,name", option.Value!.Value.Slice(target).ToString());
    }

    [Fact]
    public void DoesNotSplitEscapedOrNestedContent()
    {
        const string target = "/accounts(name='A/B?C''D')?$filter=contains(name,'A&B')&$expand=contacts($select=name;$filter=name eq 'a&b')&@alias={{parts[?(@.name=='a&b')]}}&custom=a%26b&$s";
        var syntax = ODataUrlSyntax.Parse(target);

        Assert.Single(syntax.Path);
        Assert.Equal(new[] { "$filter", "$expand", "@alias", "custom", "$s" },
            syntax.Query.Select(option => option.Name.Slice(target).ToString()));
        Assert.Equal("a%26b", syntax.Query[3].Value!.Value.Slice(target).ToString());
        var item = Assert.Single(ODataQueryCompletion.GetItems(target, target.Length));
        Assert.Equal("$select=", item.NewText);
        Assert.Equal("$s", item.Replacement.Slice(target).ToString());
    }

    [Theory]
    [InlineData("/accounts({{unfinished?&$s")]
    [InlineData("/accounts?$filter=contains(name,'&$s")]
    [InlineData("/accounts?$expand=contacts($select=name&$s")]
    [InlineData("/accounts?$select=name#fragment&$s")]
    [InlineData("/accounts?$select=name&@alias")]
    [InlineData("/accounts")]
    public void SuppressesCompletionOutsideTopLevelOptions(string target)
        => Assert.Empty(ODataQueryCompletion.GetItems(target, target.Length));

    [Fact]
    public void ReplacingOptionPreservesValueAndExcludesExistingOptions()
    {
        const string target = "/contacts?$select=name&$filt=statecode eq 0";
        var item = Assert.Single(ODataQueryCompletion.GetItems(target, target.IndexOf("$filt", StringComparison.Ordinal) + 2));
        Assert.Equal("$filter", item.NewText);
        Assert.Equal("$filt", item.Replacement.Slice(target).ToString());

        const string trailingOption = "/contacts?$select=name&";
        var items = ODataQueryCompletion.GetItems(trailingOption, trailingOption.Length);
        Assert.DoesNotContain(items, candidate => candidate.Name == "$select");
        Assert.Contains(items, candidate => candidate.Name == "$expand");
    }
}
