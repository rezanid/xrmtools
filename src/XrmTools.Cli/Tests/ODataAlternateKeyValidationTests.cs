namespace XrmTools.Cli.Tests;

public sealed class ODataAlternateKeyValidationTests
{
    [Theory]
    [InlineData("/accounts(name='Ada')", "Add fax")]
    [InlineData("/accounts(name='Ada',name='Bea')", "more than once")]
    [InlineData("/accounts(name='Ada',%6Eame='Bea')", "more than once")]
    [InlineData("/accounts(name='Ada',accountnumber='A')", "do not match")]
    [InlineData("/accounts(name='Ada',fax='')", null)]
    [InlineData("/accounts%28fax='',name='Ada'%29", null)]
    [InlineData("/accounts(name={{name}},fax=@fax)?@fax='123'", null)]
    [InlineData("/accounts(_ownerid_value=00000000-0000-0000-0000-000000000001)", null)]
    [InlineData("/accounts(accountid=00000000-0000-0000-0000-000000000001)", null)]
    [InlineData("/accounts(name='Ada',fax=)", null)]
    [InlineData("/accounts(name='Ada',)", null)]
    [InlineData("/accounts(name='Ada'", null)]
    [InlineData("/accounts(00000000-0000-0000-0000-000000000001)", null)]
    [InlineData("/GetBySize(Size=1)", null)]
    public async Task ValidatesOnlyCompleteNamedKeys(string target, string? expected)
    {
        var metadata = new DataverseAlternateKeys(new() { ["accounts"] = [["name", "fax"], ["accountnumber"], ["ownerid"]] });
        var warning = await FindWarningAsync(target, metadata);
        if (expected is null) Assert.Null(warning);
        else Assert.Contains(expected, Assert.IsType<ODataUrlError>(warning).Message);
    }

    [Fact]
    public async Task DistinguishesAbsentMetadataFromATableWithNoAlternateKeys()
    {
        const string target = "/accounts(name='Ada')";
        Assert.Null(await FindWarningAsync(target, new(new())));
        Assert.Null(await FindWarningAsync(target, new(new() { ["accounts"] = [] }, ["accounts"])));
        Assert.Contains("do not match", Assert.IsType<ODataUrlError>(
            await FindWarningAsync(target, new(new() { ["accounts"] = [] }))).Message);
    }

    private static async Task<ODataUrlError?> FindWarningAsync(string target, DataverseAlternateKeys metadata)
    {
        var schema = await DataverseODataSchemaTests.ReadSchemaAsync("accounts");
        var key = ODataAlternateKeyValidation.Find(ODataUrlSyntax.Parse(target), target, 0, schema);
        return key?.Check(schema.GetKeyShape("accounts")!, metadata, target);
    }
}
