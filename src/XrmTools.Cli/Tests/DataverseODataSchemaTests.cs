using System.Text;
using System.Xml;
using XrmTools.Connections;

namespace XrmTools.Cli.Tests;

public sealed class DataverseODataSchemaTests
{
    [Fact]
    public async Task MapsWireNamesAcrossAliasesAndInheritedProperties()
    {
        var schema = await ReadSchemaAsync("accounts");
        Assert.Equal(new[] { "accounts" }, schema.EntitySets);
        Assert.Equal(new[] { "_ownerid_value", "accountid", "accountnumber", "fax", "name", "statecode" },
            schema.GetColumns("accounts").Select(column => column.Name));
        Assert.Equal("Edm.Guid", schema.GetColumns("accounts")[0].Type);
        Assert.Empty(schema.GetColumns("account"));
    }

    [Fact]
    public async Task OmitsClassesFromEntitySetCompletion()
    {
        var schema = await ReadSchemaAsync("Classes", "Customers", "activityRecords", "elasticRecords", "virtualRecords");
        var catalog = new Dictionary<string, DataverseTableSuggestion>(StringComparer.Ordinal)
        {
            ["Customers"] = new("customer", Type: "Standard", EntitySetName: "Customers"),
            ["activityRecords"] = new("activityrecord", IsActivity: true, EntitySetName: "activityRecords"),
            ["elasticRecords"] = new("elasticrecord", Type: "Elastic", EntitySetName: "elasticRecords"),
            ["virtualRecords"] = new("virtualrecord", Type: "Virtual", EntitySetName: "virtualRecords")
        };
        var items = new ODataCompletionContext(default, null).GetItems(schema, "", 0, tableCatalog: catalog);

        Assert.Equal("standardTable", Assert.Single(items.Where(item => item.Name == "Customers")).Symbol);
        Assert.Equal("activityTable", Assert.Single(items.Where(item => item.Name == "activityRecords")).Symbol);
        Assert.Equal("elasticTable", Assert.Single(items.Where(item => item.Name == "elasticRecords")).Symbol);
        Assert.Equal("virtualTable", Assert.Single(items.Where(item => item.Name == "virtualRecords")).Symbol);
        Assert.DoesNotContain(items, item => item.Name.Equals("Classes", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RejectsDtd()
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes("""<!DOCTYPE root [<!ENTITY x "x">]><root>&x;</root>"""));
        await Assert.ThrowsAsync<XmlException>(() => DataverseODataSchema.ReadAsync(stream, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SignInFailureIsRetriedWhenTheEditorResendsSelection()
    {
        var token = TestContext.Current.CancellationToken;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var profile = new ODataEnvironment("a", new Uri("https://a.example.invalid"));
        var schema = await ReadSchemaAsync("accounts");
        int loads = 0;
        var cache = new ODataMetadataCache<ODataEnvironment, DataverseODataSchema>((_, _) => Interlocked.Increment(ref loads) == 1
            ? Task.FromException<DataverseODataSchema>(new SignInRequiredException())
            : Task.FromResult(schema), timeout.Token);

        while (!cache.GetOrLoad(profile).SignInRequired)
            await Task.Delay(1, timeout.Token);
        Assert.Equal(1, loads);
        Assert.True(cache.GetOrLoad(profile, retryFailure: true).Loading);
        while (cache.GetOrLoad(profile).Value is null)
            await Task.Delay(1, timeout.Token);
        Assert.Same(schema, cache.GetOrLoad(profile).Value);
        Assert.Equal(2, loads);
    }

    [Fact]
    public async Task LateOldRevisionLoadCannotPopulateTheNewRevision()
    {
        var token = TestContext.Current.CancellationToken;
        var oldStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldResult = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldEnvironment = new ODataEnvironment("Dev", new Uri("https://a.example.invalid"), 2);
        var newEnvironment = oldEnvironment with { AuthenticationRevision = 4 };
        var cache = new ODataMetadataCache<ODataEnvironment, string>((environment, _) =>
        {
            if (environment == newEnvironment) return Task.FromResult("new identity");
            oldStarted.TrySetResult();
            return oldResult.Task;
        }, token);
        var old = cache.GetOrLoad(oldEnvironment);
        await oldStarted.Task.WaitAsync(token);
        var current = cache.GetOrLoad(newEnvironment);
        Assert.Null(current.Value);
        await current.Pending!.WaitAsync(token);
        Assert.Equal("new identity", cache.GetOrLoad(newEnvironment).Value);
        oldResult.SetResult("old identity");
        await old.Pending!.WaitAsync(token);
        Assert.Equal("old identity", cache.GetOrLoad(oldEnvironment).Value);
        Assert.Equal("new identity", cache.GetOrLoad(newEnvironment).Value);
    }

    internal static async Task<DataverseODataSchema> ReadSchemaAsync(string set, params string[] additionalSets)
    {
        var extraEntitySets = string.Concat(additionalSets.Select(additionalSet =>
            $"""<EntitySet Name="{additionalSet}" EntityType="mscrm.account" />"""));
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes($"""
            <edmx:Edmx Version="4.0" xmlns:edmx="http://docs.oasis-open.org/odata/ns/edmx">
              <edmx:DataServices>
                <Schema Namespace="Microsoft.Dynamics.CRM" Alias="mscrm" xmlns="http://docs.oasis-open.org/odata/ns/edm">
                  <EntityType Name="base"><Property Name="name" Type="Edm.String" /></EntityType>
                  <EntityType Name="account" BaseType="mscrm.base">
                    <Key><PropertyRef Name="accountid" /></Key>
                    <Property Name="accountid" Type="Edm.Guid" />
                    <Property Name="accountnumber" Type="Edm.String" />
                    <Property Name="fax" Type="Edm.String" />
                    <Property Name="_ownerid_value" Type="Edm.Guid" />
                    <Property Name="statecode" Type="Edm.Int32" />
                    <NavigationProperty Name="ownerid" Type="mscrm.base" />
                    <NavigationProperty Name="contact_customer_accounts" Type="Collection(mscrm.contact)" />
                  </EntityType>
                  <EntityType Name="contact">
                    <Property Name="fullname" Type="Edm.String" />
                    <Property Name="statecode" Type="Edm.Int32" />
                  </EntityType>
                  <Function Name="WhoAmI"><ReturnType Type="Edm.Guid" /></Function>
                  <Function Name="GetBySize">
                    <Parameter Name="Size" Type="Edm.Int32" />
                    <ReturnType Type="Edm.Guid" />
                  </Function>
                  <Action Name="SetStatus" IsBound="true">
                    <Parameter Name="entity" Type="mscrm.account" />
                    <Parameter Name="Status" Type="Edm.Int32" />
                    <Parameter Name="Reason" Type="Edm.String" />
                  </Action>
                  <EntityContainer Name="Default">
                    <EntitySet Name="{set}" EntityType="mscrm.account" />
                    {extraEntitySets}
                    <FunctionImport Name="WhoAmI" Function="mscrm.WhoAmI" />
                    <FunctionImport Name="GetBySize" Function="mscrm.GetBySize" />
                  </EntityContainer>
                </Schema>
              </edmx:DataServices>
            </edmx:Edmx>
            """));
        return await DataverseODataSchema.ReadAsync(stream, TestContext.Current.CancellationToken);
    }
}
