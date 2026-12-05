using System.Text;

namespace XrmTools.Cli.Tests;

public sealed class ODataExpandCompletionTests
{
    [Theory]
    [InlineData("/contacts?$expand=parentcustomerid_account(|)", "$select=", "")]
    [InlineData("/contacts?$expand=parentcustomerid_account($se|)", "$select=", "$se")]
    [InlineData("/contacts?$expand=parentcustomerid_account($se|lect=name)", "$select", "$select")]
    [InlineData("/contacts?$expand=parentcustomerid_account($filter=contains(name,';'); $se|", "$select=", "$se")]
    [InlineData("/contacts?$expand=parentcustomerid_account($select=name),parentcustomerid_contact($se|)", "$select=", "$se")]
    [InlineData("/contacts?$expand=childContacts($expand=parentcustomerid_account($se|))", "$select=", "$se")]
    [InlineData("/contacts?$expand=childContacts($expand=parentcustomerid_contact($fi|))", "$filter=", "$fi")]
    [InlineData("/contacts?$expand=childContacts($ex|)", "$expand=", "$ex")]
    public void CompletesSelectInsideAnExpansion(string markedTarget, string expected, string replacement)
    {
        int cursor = markedTarget.IndexOf('|');
        var target = markedTarget.Remove(cursor, 1);
        var item = Assert.Single(ODataQueryCompletion.GetItems(target, cursor), item => item.NewText == expected);
        Assert.Equal(expected, item.NewText);
        Assert.Equal(replacement, item.Replacement.Slice(target).ToString());
    }

    [Theory]
    [InlineData("/contacts?$expand=parentcustomerid_account($select=name;$se|)")]
    [InlineData("/contacts?$expand=parentcustomerid_account($se|;$select=name)")]
    [InlineData("/contacts?$expand=parentcustomerid_account($select=na|)")]
    [InlineData("/contacts?$expand=parentcustomerid_account($filter=contains(name,';$se|'))")]
    [InlineData("/contacts?$expand=childContacts/$count($se|)")]
    public void DoesNotSuggestSelectWhereItDoesNotBelong(string markedTarget)
    {
        int cursor = markedTarget.IndexOf('|');
        var target = markedTarget.Remove(cursor, 1);
        Assert.Empty(ODataQueryCompletion.GetItems(target, cursor));
    }

    [Theory]
    [InlineData("/contacts?$expand=parent|", "parentcustomerid_account,parentcustomerid_contact", "parent")]
    [InlineData("/contacts?$expand=par|tent($select=name)", "parentcustomerid_account,parentcustomerid_contact", "partent")]
    [InlineData("/contacts?$expand=parentcustomerid_account($select=na|)", "name", "na")]
    [InlineData("/contacts?$expand=parentcustomerid_account($select=NA|)", "name", "NA")]
    [InlineData("/contacts({{contactId}})?$expand=parentcustomerid_account($select=ot,name|xx", "name", "namexx")]
    [InlineData("/contacts?$expand=parentcustomerid_account($filter=contains(name,'a;,)');$select=na|)", "name", "na")]
    [InlineData("/contacts?$expand=parentcustomerid_account($filter=name eq {{value;,}};$select=na|)", "name", "na")]
    [InlineData("/contacts?$expand=parentcustomerid_account($select=name),parentcustomerid_contact($select=full|)", "fullname", "full")]
    [InlineData("/contacts?$expand=childContacts($select=full|)&$top=1", "fullname", "full")]
    [InlineData("/contacts?$select=FULLNAME,|", "", "")]
    [InlineData("/contacts?$expand=parentcustomerid_account($select=|,name)", "", "")]
    [InlineData("/contacts?$expand=childContacts($expand=parent|)", "parentcustomerid_account,parentcustomerid_contact", "parent")]
    [InlineData("/contacts?$expand=childContacts($expand=parentcustomerid_account($select=|))", "name", "")]
    [InlineData("/contacts?$expand=parentcustomerid_account($expand=anything($select=na|))", "", "")]
    [InlineData("/contacts?$expand=unknown($select=na|)", "", "")]
    [InlineData("/contacts?$expand=parentcustomerid_account($filter=name eq 'na|')", "", "")]
    public async Task ResolvesOnlyTheNavigationAndOptionAtTheCursor(string markedTarget, string expected, string replacement)
    {
        await using var metadata = new MemoryStream(Encoding.UTF8.GetBytes("""
            <Schema Namespace="Microsoft.Dynamics.CRM" Alias="mscrm" xmlns="http://docs.oasis-open.org/odata/ns/edm">
              <EntityType Name="customerBase">
                <NavigationProperty Name="parentcustomerid_account" Type="mscrm.account" />
                <NavigationProperty Name="parentcustomerid_contact" Type="mscrm.contact" />
              </EntityType>
              <EntityType Name="contact" BaseType="mscrm.customerBase">
                <Property Name="fullname" Type="Edm.String" />
                <NavigationProperty Name="childContacts" Type="Collection(mscrm.contact)" />
              </EntityType>
              <EntityType Name="account">
                <Property Name="name" Type="Edm.String" />
              </EntityType>
              <EntityContainer Name="Default">
                <EntitySet Name="contacts" EntityType="mscrm.contact" />
              </EntityContainer>
            </Schema>
            """));
        var schema = await DataverseODataSchema.ReadAsync(metadata, TestContext.Current.CancellationToken);
        int cursor = markedTarget.IndexOf('|');
        var target = markedTarget.Remove(cursor, 1);
        var context = ODataSemanticCompletion.FindContext(ODataUrlSyntax.Parse(target), target, cursor,
            new Uri("https://example.invalid"));
        var items = context?.GetItems(schema, target, cursor) ?? [];
        Assert.Equal(expected.Split(',', StringSplitOptions.RemoveEmptyEntries), items.Select(item => item.NewText));
        Assert.All(items, item => Assert.Equal(replacement, item.Replacement.Slice(target).ToString()));
    }
}
