namespace XrmTools.Cli.Tests;

using System.Text;
using XrmTools.OData;

public sealed class ODataExplorerDropTests
{
    private static readonly Uri Organization = new("https://example.invalid");

    [Theory]
    [InlineData("/acc|ounts", "accounts", "name", "/accounts?$select=name")]
    [InlineData("/accounts?|", "accounts", "name", "/accounts?$select=name")]
    [InlineData("/accounts?$to|p=10", "accounts", "name", "/accounts?$top=10&$select=name")]
    [InlineData("/acc|ounts?$select=name", "accounts", "accountnumber", "/accounts?$select=name,accountnumber")]
    [InlineData("/contacts?$expand=parent|", "accounts", "name", "/contacts?$expand=parent($select=name)")]
    [InlineData("/contacts?$expand=parent(|)", "accounts", "name", "/contacts?$expand=parent($select=name)")]
    [InlineData("/contacts?$expand=parent($to|p=1)&$top=10", "accounts", "name",
        "/contacts?$expand=parent($top=1;$select=name)&$top=10")]
    [InlineData("/contacts?$expand=parent($expand=primary|Contact)", "contacts", "parentcustomerid",
        "/contacts?$expand=parent($expand=primaryContact($select=_parentcustomerid_value))")]
    [InlineData("/accounts?$sel|ect=name&$top=1", "accounts", "accountnumber", "/accounts?$select=name,accountnumber&$top=1")]
    [InlineData("/accounts?$select=name, |", "accounts", "accountnumber", "/accounts?$select=name,accountnumber ")]
    [InlineData("/accounts?$select|", "accounts", "accountnumber", "/accounts?$select=accountnumber")]
    [InlineData("/accounts?$orderby=name desc|", "accounts", "accountnumber", "/accounts?$orderby=name desc,accountnumber")]
    [InlineData("/accounts?$filter=|", "accounts", "name", "/accounts?$filter=name")]
    [InlineData("/accounts?$fil|ter=", "accounts", "name", "/accounts?$filter=name")]
    [InlineData("/accounts?$filter=name eq 'A' and |", "accounts", "accountnumber", "/accounts?$filter=name eq 'A' and accountnumber")]
    [InlineData("/contacts?$expand=parent($select=na|me)", "accounts", "accountnumber",
        "/contacts?$expand=parent($select=name,accountnumber)")]
    [InlineData("/contacts?$select=|", "contacts", "parentcustomerid", "/contacts?$select=_parentcustomerid_value")]
    public async Task DropsColumnsIntoTheActiveQueryOption(string marked, string entitySet, string column, string expected)
    {
        var (source, edits) = await PlanAsync(marked, entitySet, column);
        var edit = Assert.Single(edits!);
        Assert.Equal(expected, source.Insert(edit.Offset, edit.Text));
    }

    [Theory]
    [InlineData("/accounts?$select=na%6De|", "accounts", "name")]
    [InlineData("/accounts?$select=%4EAME|", "accounts", "name")]
    [InlineData("/accounts?$orderby=name desc|", "accounts", "name")]
    [InlineData("/contacts?$select=|", "accounts", "accountnumber")]
    [InlineData("/contacts?$expand=par|ent", "contacts", "parentcustomerid")]
    [InlineData("/accounts?$filter=name eq 'sp|ace'", "accounts", "accountnumber")]
    [InlineData("/accounts?$filter=na|me", "accounts", "accountnumber")]
    [InlineData("/contacts?$expand=parent|", "accounts", null)]
    public async Task KeepsExistingTextWhenTheDropIsDuplicateOrInapplicable(string marked, string entitySet, string? column)
    {
        var (_, edits) = await PlanAsync(marked, entitySet, column);
        Assert.Empty(edits!);
    }

    [Theory]
    [InlineData("/cont|acts", "accounts", "/contacts?$expand=parent")]
    [InlineData("/contacts?$top=1&|", "accounts", "/contacts?$top=1&$expand=parent")]
    [InlineData("/contacts?$expand=|", "accounts", "/contacts?$expand=parent")]
    [InlineData("/contacts?$expand=par|ent", "contacts", "/contacts?$expand=parent($expand=primaryContact)")]
    [InlineData("/contacts?$expand=parent($select=na|me)", "contacts", "/contacts?$expand=parent($select=name;$expand=primaryContact)")]
    public async Task ExpandsThroughTheNavigationPropertyOfTheActiveScope(string marked, string entitySet, string expected)
    {
        var (source, edits) = await PlanAsync(marked, entitySet, null);
        var edit = Assert.Single(edits!);
        Assert.Equal(expected, source.Insert(edit.Offset, edit.Text));
    }

    [Fact]
    public async Task OffersEachApplicableRelationshipWhenTheTargetIsAmbiguous()
    {
        var (_, edits) = await PlanAsync("/acc|ounts", "accounts", null);
        Assert.Equal(["billingAccount", "parentAccount"], edits!.Select(edit => edit.Label));
    }

    [Fact]
    public async Task DefersToPlainTextWhenImplicitSelectionIsDisabled()
    {
        var (_, edits) = await PlanAsync("/accounts?$to|p=10", "accounts", "name", useImplicitSelect: false);
        Assert.Null(edits);
    }

    [Theory]
    [InlineData("/acc|ounts", false, "/accounts?$expand=primaryContact")]
    [InlineData("/acc|ounts?$expand=contacts", false, "/accounts?$expand=contacts,primaryContact")]
    [InlineData("/contacts?$expand=par|ent", false, "/contacts?$expand=parent($expand=primaryContact)")]
    [InlineData("/contacts?$expand=parent($select=na|me)", false, "/contacts?$expand=parent($select=name;$expand=primaryContact)")]
    [InlineData("/acc|ounts({{id}})?$select=fullname", true, "/accounts({{id}})/primaryContact?$select=fullname")]
    [InlineData("/accounts(accountnumber='A')|", true, "/accounts(accountnumber='A')/primaryContact")]
    [InlineData("/accounts({{id}})/contacts({{contactId}})|", true, "/accounts({{id}})/contacts({{contactId}})/parent")]
    [InlineData("/con|tacts", false, "/contacts?$expand=parent")]
    public async Task DropsTheNamedRelationship(string marked, bool navigate, string expected)
    {
        var (source, edits) = await PlanAsync(marked, "accounts", null,
            relationship: new("primaryContact", "contact", "parent"), navigate: navigate);
        var edit = Assert.Single(edits!);
        Assert.Equal(expected, source.Insert(edit.Offset, edit.Text));
    }

    [Theory]
    [InlineData("/accounts|")]
    [InlineData("/accounts(|")]
    [InlineData("/accounts()|")]
    [InlineData("/accounts({{id}})/|")]
    [InlineData("/accounts({{id}})?$select=na|me")]
    [InlineData("/accounts({{id}})?$expand=contacts($select=full|name)")]
    public async Task NavigationRequiresADropOnAKeyedRowPath(string marked)
    {
        var (_, edits) = await PlanAsync(marked, "accounts", null,
            relationship: new("primaryContact", "contact", "parent"), navigate: true);
        Assert.Empty(edits!);
    }

    [Fact]
    public async Task ReturnsTheLocationOfAnExistingExpansionWithoutDuplicatingIt()
    {
        var (source, edits) = await PlanAsync("/acc|ounts?$expand=primaryContact($select=fullname)", "accounts", null,
            relationship: new("primaryContact", "contact", "parent"));
        var edit = Assert.Single(edits!);
        Assert.Empty(edit.Text);
        Assert.Equal(source.IndexOf('('), edit.Offset);
    }

    [Fact]
    public async Task PreservesTheDirectionOfASelfReferencingManyToOneRelationship()
    {
        var (_, edits) = await PlanAsync("/acc|ounts", "accounts", null, relationship: new("parentAccount", "account", null));
        Assert.Equal("?$expand=parentAccount", Assert.Single(edits!).Text);
    }

    [Theory]
    [InlineData("/accounts|", "accounts", "accountnumber", "/accounts(accountnumber='{{accountnumber}}')")]
    [InlineData("acc|ounts?$select=name", "accounts", "accountnumber,rank",
        "accounts(accountnumber='{{accountnumber}}',rank={{rank}})?$select=name")]
    [InlineData("/accounts(|)", "accounts", "accountnumber", "/accounts(accountnumber='{{accountnumber}}')")]
    [InlineData("/contacts|", "contacts", "parentcustomerid", "/contacts(_parentcustomerid_value={{parentcustomerid}})")]
    [InlineData("/contacts({{id}})/relatedAccounts|", "accounts", "accountnumber",
        "/contacts({{id}})/relatedAccounts(accountnumber='{{accountnumber}}')")]
    public async Task InsertsAKeyPredicateWithTypedPlaceholders(string marked, string set, string keys, string expected)
    {
        var (source, edits) = await PlanAsync(marked, set, null, keyColumns: keys.Split(','));
        var edit = Assert.Single(edits!);
        Assert.Equal(expected, source.Insert(edit.Offset, edit.Text));
    }

    [Theory]
    [InlineData("/contacts|", "accountnumber")]
    [InlineData("/accounts({{id}})|", "accountnumber")]
    [InlineData("/accounts(accountnumber='existing')|", "accountnumber")]
    [InlineData("/accounts?$select=na|me", "accountnumber")]
    [InlineData("/accounts|", "unknown")]
    public async Task KeyDropLeavesAnInapplicablePathAlone(string marked, string key)
    {
        var (_, edits) = await PlanAsync(marked, "accounts", null, keyColumns: [key]);
        Assert.Empty(edits!);
    }

    private static async Task<(string Source, ODataExplorerDropEdit[]? Edits)> PlanAsync(
        string marked, string entitySet, string? column, bool useImplicitSelect = true,
        ODataExplorerRelationship? relationship = null, bool navigate = false, string[]? keyColumns = null)
    {
        string additionalNavigation = relationship is null ? "" : """<NavigationProperty Name="contacts" Type="Collection(mscrm.contact)" />""";
        using var metadata = new MemoryStream(Encoding.UTF8.GetBytes($$"""
            <Schema Namespace="Microsoft.Dynamics.CRM" Alias="mscrm" xmlns="http://docs.oasis-open.org/odata/ns/edm">
              <EntityType Name="account">
                <Property Name="name" Type="Edm.String" />
                <Property Name="accountnumber" Type="Edm.String" />
                <Property Name="rank" Type="Edm.Int32" />
                <NavigationProperty Name="primaryContact" Type="mscrm.contact" />
                {{additionalNavigation}}
                <NavigationProperty Name="billingAccount" Type="mscrm.account" />
                <NavigationProperty Name="parentAccount" Type="mscrm.account" />
              </EntityType>
              <EntityType Name="contact">
                <Property Name="_parentcustomerid_value" Type="Edm.Guid" />
                <NavigationProperty Name="parent" Type="mscrm.account" />
                {{(keyColumns is null ? "" : """<NavigationProperty Name="relatedAccounts" Type="Collection(mscrm.account)" />""")}}
              </EntityType>
              <EntityContainer Name="Default">
                <EntitySet Name="accounts" EntityType="mscrm.account" />
                <EntitySet Name="contacts" EntityType="mscrm.contact" />
              </EntityContainer>
            </Schema>
            """));
        var schema = await DataverseODataSchema.ReadAsync(metadata, TestContext.Current.CancellationToken);
        int offset = marked.IndexOf('|');
        string source = marked.Remove(offset, 1);
        return (source, ODataExplorerDropPlanner.Plan(new ODataExplorerDrop(source, offset, entitySet, column,
            Organization.AbsoluteUri, useImplicitSelect, relationship, navigate, keyColumns), schema, Organization));
    }
}
