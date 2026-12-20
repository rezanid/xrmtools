namespace XrmTools.Cli.Tests;

public sealed class ODataSchemaBindingTests
{
    [Theory]
    [InlineData("/Categories(1)?$select=Address/Street&$expand=Products($select=ID)", null)]
    [InlineData("/Categories(1)?$expand=Products($select=Typo)", "Typo")]
    [InlineData("/Categories(1)?$expand=Address", "Address")]
    [InlineData("/Categories(1)?$filter=Address/Typo eq 'hello'", "Typo")]
    [InlineData("/Categories(1)?$filter=Address/Street eq 'hello'", null)]
    [InlineData("/Categories(1)?$filter=contains(Address/Typo,'hello')", "Typo")]
    [InlineData("/Categories?$orderby=Address/Typo", "Typo")]
    [InlineData("/Categories(%31)?$select=Address/%53treet", null)]
    [InlineData("/Categories('1')", "'1'")]
    [InlineData("/Categories(KeyID=1)", null)]
    [InlineData("/Categories(ExternalID='alternate')", null)]
    [InlineData("/Categories(@id)?@id=1", null)]
    [InlineData("/Categories({{id}})/Address", null)]
    [InlineData("/{{entitySet}}(1)", null)]
    [InlineData("/SingletonEntity", null)]
    [InlineData("/SingletonEntity(1)", "(1)")]
    [InlineData("/LeaveRequests/Model.Rejection", "Model.Rejection")]
    [InlineData("/LeaveRequests(4)/m.Rejection", null)]
    [InlineData("/LeaveRequests(4)/Model.Rejection()", "Model.Rejection")]
    [InlineData("/TheBestProduct/ID", null)]
    [InlineData("/TheBestProduct/Missing", "Missing")]
    [InlineData("/Products(1)/Model.Available", "Model.Available")]
    [InlineData("/TheBestProduct(Unknown=3)", "(Unknown=3)")]
    [InlineData("/TheBestProduct(Size=3)/ID", null)]
    [InlineData("/TheBestProduct(Size=3)/Missing", "Missing")]
    [InlineData("/Categories(1)?$filter=Model.QueryFunction(PropertyName='ID')", null)]
    [InlineData("/Categories(1)?$compute=ID as Alias&$select=Alias", null)]
    [InlineData("/OpenResources?$select=DynamicField", null)]
    [InlineData("/Categories?$filter=Created ge 2026-03-01T10:00:00Z", null)]
    [InlineData("/Categories?$filter=Created ge 2026-03-01T10:00%2B01:00", null)]
    [InlineData("/Categories?$filter=Created eq 2026-03-01T10:00:00", "2026-03-01T10:00:00")]
    [InlineData("/Categories?$filter=2026-02-30 eq Birthday", "2026-02-30")]
    [InlineData("/Categories?$filter=Birthday in (2024-02-29,2026-02-29)", "2026-02-29")]
    [InlineData("/Categories?$expand=Products($filter=Created eq @when)&@when='2026-03-01'", "'2026-03-01'")]
    [InlineData("/Categories?$filter=Birthday eq null", null)]
    [InlineData("/Categories?$filter=Birthday eq {{birthday}}", null)]
    public async Task BindsKnownResourcesWithoutRejectingDynamicInputs(string target, string? errorToken)
    {
        var schema = await ReadCorpusSchemaAsync();
        var syntax = ODataUrlSyntax.Parse(target);
        Assert.Empty(syntax.Errors);
        var diagnostic = new ODataSchemaBinding(schema, target).FindError(syntax, 0);
        if (errorToken is null)
            Assert.Null(diagnostic);
        else
            Assert.Equal(errorToken, Assert.IsType<ODataUrlError>(diagnostic).Span.Slice(target).ToString());
    }

    // The ABNF suite gives name constraints, not a CSDL model. This fixture represents the
    // relationships and types needed by the selected URL cases and their valid counterparts.
    internal static async Task<DataverseODataSchema> ReadCorpusSchemaAsync()
    {
        const string xml = """
            <Schema Namespace="Model" Alias="m" xmlns="http://docs.oasis-open.org/odata/ns/edm">
              <ComplexType Name="Address">
                <Property Name="Street" Type="Edm.String" />
              </ComplexType>
              <ComplexType Name="AddressWithLocation" BaseType="m.Address"/>
              <EntityType Name="Category">
                <Key><PropertyRef Name="ID" Alias="KeyID"/></Key>
                <Property Name="ID" Type="Edm.Int32" />
                <Property Name="CategoryName" Type="Edm.String" />
                <Property Name="Active" Type="Edm.Boolean" />
                <Property Name="ExternalID" Type="Edm.String" />
                <Property Name="Created" Type="Edm.DateTimeOffset" />
                <Property Name="Birthday" Type="Edm.Date" />
                <Property Name="Address" Type="m.Address" />
                <Property Name="Thumbnail" Type="Edm.Stream" />
                <NavigationProperty Name="Products" Type="Collection(m.Product)"/>
              </EntityType>
              <EntityType Name="Product" BaseType="m.Category">
                <Property Name="ProductName" Type="Edm.String" />
                <NavigationProperty Name="ReviewRequests" Type="Collection(m.LeaveRequest)" />
              </EntityType>
              <EntityType Name="BestSellingProduct" BaseType="m.Product"/>
              <EntityType Name="LeaveRequest" BaseType="m.Category">
                <Property Name="ReviewStatus" Type="Edm.Int32" />
              </EntityType>
              <EntityType Name="OpenResource" OpenType="true"/>
              <Function Name="BestProduct"><ReturnType Type="m.Product"/></Function>
              <Function Name="BestProduct">
                <Parameter Name="Size" Type="Edm.Int32"/>
                <ReturnType Type="m.Product"/>
              </Function>
              <Function Name="BestProduct">
                <Parameter Name="Size" Type="Edm.Int32"/>
                <Parameter Name="Format" Type="Edm.String"/>
                <ReturnType Type="m.Product"/>
              </Function>
              <Function Name="Calculate" IsBound="true">
                <Parameter Name="binding" Type="m.Product"/>
                <Parameter Name="Amount" Type="Edm.Decimal"/>
                <ReturnType Type="Edm.Decimal"/>
              </Function>
              <Function Name="Available" IsBound="true">
                <Parameter Name="binding" Type="m.Product"/>
                <ReturnType Type="Edm.Boolean"/>
              </Function>
              <Function Name="Available" IsBound="true">
                <Parameter Name="binding" Type="Collection(m.Product)"/>
                <ReturnType Type="Edm.Boolean"/>
              </Function>
              <Function Name="QueryFunction">
                <Parameter Name="PropertyName" Type="Edm.String"/>
                <ReturnType Type="Edm.Boolean"/>
              </Function>
              <Action Name="Rejection" IsBound="true">
                <Parameter Name="binding" Type="m.LeaveRequest"/>
              </Action>
              <Action Name="Activation"/>
              <EntityContainer Name="Default">
                <EntitySet Name="Categories" EntityType="m.Category"/>
                <EntitySet Name="Products" EntityType="m.Product"/>
                <EntitySet Name="LeaveRequests" EntityType="m.LeaveRequest"/>
                <EntitySet Name="OpenResources" EntityType="m.OpenResource"/>
                <EntitySet Name="Oasis" EntityType="m.Product"/>
                <Singleton Name="SingletonEntity" Type="m.Product"/>
                <FunctionImport Name="TheBestProduct" Function="m.BestProduct"/>
                <ActionImport Name="Activation" Action="m.Activation"/>
              </EntityContainer>
            </Schema>
            """;
        await using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(xml));
        return await DataverseODataSchema.ReadAsync(stream, TestContext.Current.CancellationToken);
    }
}
