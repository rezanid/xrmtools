namespace XrmTools.Cli.Tests;

public sealed class ODataParameterValuesTests
{
    [Theory]
    [InlineData("/Check(Enabled=|)", "true", "false")]
    [InlineData("/Check(Enabled=fa|)", "false")]
    [InlineData("/Check(Mode=Mo|)", "Model.Mode'Modify'")]
    [InlineData("/Check(Mode=m.Mode'Mo|)", "Model.Mode'Modify'")]
    [InlineData("/Check(Mode=Model.Mode'Mo|dify')", "Model.Mode'Modify'")]
    [InlineData("/accounts({{id}})/Model.CheckBound(Enabled=tr|)", "true")]
    [InlineData("/Check(Enabled=@flag|)?@flag=true")]
    [InlineData("/accounts(Enabled=|)")]
    public async Task CompletesFunctionValues(string marked, params string[] expected)
    {
        var (target, caret) = Unmark(marked);
        var schema = await ReadSchemaAsync();
        var items = ODataSemanticCompletion.FindContext(ODataUrlSyntax.Parse(target), target, caret, new("https://example.invalid"))
            ?.GetItems(schema, target, caret) ?? [];
        Assert.Equal(expected, items.Select(item => item.NewText));
        if (marked.Contains("'Mo|dify", StringComparison.Ordinal))
            Assert.Equal("Model.Mode'Modify'", Assert.Single(items).Replacement.Slice(target).ToString());
    }

    [Theory]
    [InlineData("{\"Enabled\": |}", "true", "false")]
    [InlineData("{\"Mode\": \"Mo|dify\"}", "\"Modify\"")]
    [InlineData("{\"Target\":{\"@odata.type\":\"#m.Account\", \"Act|\": true}}", "\"Active\"")]
    [InlineData("{\"Target\":{\"Active\":fa|,\"@odata.type\":\"#m.Account\"}}", "false")]
    [InlineData("{\"Options\":[{\"Mod|\":\"Read\"}]}", "\"Mode\"")]
    [InlineData("{\"Options\":[{\"Mode\": |}]}", "\"Read\"", "\"Modify\"")]
    [InlineData("{\"Flags\":[true, |]}", "true", "false")]
    [InlineData("{\"Target\":{\"NoSuchProperty\": |}}")]
    [InlineData("{\"Target\":{\"@odata.t|\": \"\"}}", "\"@odata.type\"")]
    [InlineData("{\"Target\":{\"@odata.type\": \"Con|\"}}", "\"Model.Contact\"")]
    [InlineData("{\"Target\":{\"@odata.type\": \"#Model.Con|\"}}", "\"#Model.Contact\"")]
    [InlineData("{\"Target\":{\"@odata.type\": \"Abst|\"}}")]
    [InlineData("{\"Target\":{\"@odata.type\": \"Unrelated|\"}}")]
    public async Task CompletesActionValuesAndNestedProperties(string marked, params string[] expected)
    {
        const string target = "/Apply";
        var (body, caret) = Unmark(marked);
        var schema = await ReadSchemaAsync();
        var context = ODataActionBodyCompletion.Find(body, caret);
        Assert.Equal(expected, (context?.GetItems(schema, ODataUrlSyntax.Parse(target), target, 0) ?? []).Select(item => item.NewText));
    }

    [Theory]
    [InlineData("/Check()", "Required parameter 'Enabled'")]
    [InlineData("/Check(Enabled='true')", "Edm.Boolean")]
    [InlineData("/Check(Enabled=true,Mode=m.Mode'Read')", null)]
    [InlineData("/Check(Enabled=true,Mode=Model.Mode'Invalid')", "Model.Mode")]
    [InlineData("/Check(Enabled=@flag)?@flag=true", null)]
    [InlineData("/Check(Enabled=true,Enabled=false)", "more than once")]
    [InlineData("/Check(Enabled=)", null)]
    [InlineData("/Choose(Value=1)", null)]
    [InlineData("/Choose(Value='x')", null)]
    [InlineData("/Choose(Value=true)", "No overload")]
    public async Task ChecksCompletedFunctionSignatures(string target, string? expected)
    {
        var schema = await ReadSchemaAsync();
        var error = ODataOperationDiagnostics.CheckFunctions(schema, ODataUrlSyntax.Parse(target), target, 0);
        Assert.Equal(expected is not null, error.HasValue);
        if (expected is not null) Assert.Contains(expected, error!.Value.Message);
    }

    [Theory]
    [InlineData("{}", "Required parameter 'Enabled'")]
    [InlineData("{\"Enabled\":\"true\"}", "Edm.Boolean")]
    [InlineData("{\"Enabled\":true,\"Mode\":\"Invalid\"}", "Model.Mode")]
    [InlineData("{\"Enabled\":true,\"Flags\":[false,1]}", "Flags[]")]
    [InlineData("{\"Enabled\":true,\"Options\":[{\"Mode\": true}]}", "Options[].Mode")]
    [InlineData("{\"Enabled\":true,\"Target\":{\"@odata.type\":\"#m.Account\",\"Active\":1}}", "Target.Active")]
    [InlineData("{\"Enabled\":true,\"Target\":{\"@odata.type\":\"#m.Account\",\"Active\":true}}", null)]
    [InlineData("{\"Enabled\":true,\"Mode\":", null)]
    [InlineData("{\"Enabled\":{{enabled}}}", null)]
    [InlineData("{\"Enabled\":true,\"Enabled\":true}", "more than once")]
    public async Task ChecksCompletedActionBodies(string body, string? expected)
    {
        const string target = "/Apply";
        var schema = await ReadSchemaAsync();
        var error = ODataOperationDiagnostics.CheckAction(schema, ODataUrlSyntax.Parse(target), target, 0, body);
        Assert.Equal(expected is not null, error.HasValue);
        if (expected is not null) Assert.Contains(expected, error!.Value.Message);
    }

    private static (string Text, int Caret) Unmark(string marked)
    {
        int caret = marked.IndexOf('|');
        return (marked.Remove(caret, 1), caret);
    }

    private static async Task<DataverseODataSchema> ReadSchemaAsync()
    {
        const string metadata = """
            <Schema Namespace="Model" Alias="m" xmlns="http://docs.oasis-open.org/odata/ns/edm">
              <EnumType Name="Mode"><Member Name="Read"/><Member Name="Modify"/></EnumType>
              <EntityType Name="Entity"/>
              <EntityType Name="Account" BaseType="m.Entity"><Property Name="Active" Type="Edm.Boolean"/></EntityType>
              <EntityType Name="Contact" BaseType="m.Entity"><Property Name="ContactId" Type="Edm.Guid"/></EntityType>
              <EntityType Name="AbstractContact" BaseType="m.Entity" Abstract="true"/>
              <EntityType Name="Unrelated"/>
              <ComplexType Name="Options"><Property Name="Mode" Type="m.Mode"/></ComplexType>
              <Action Name="Apply">
                <Parameter Name="Enabled" Type="Edm.Boolean" Nullable="false"/>
                <Parameter Name="Mode" Type="m.Mode"/>
                <Parameter Name="Target" Type="m.Entity"/>
                <Parameter Name="Flags" Type="Collection(Edm.Boolean)"/>
                <Parameter Name="Options" Type="Collection(m.Options)"/>
              </Action>
              <Function Name="Check">
                <Parameter Name="Enabled" Type="Edm.Boolean" Nullable="false"/>
                <Parameter Name="Mode" Type="m.Mode" Nullable="false">
                  <Annotation Term="Core.OptionalParameter"/>
                </Parameter>
              </Function>
              <Function Name="CheckBound" IsBound="true">
                <Parameter Name="entity" Type="m.Account"/>
                <Parameter Name="Enabled" Type="Edm.Boolean"/>
              </Function>
              <Function Name="Choose"><Parameter Name="Value" Type="Edm.String"/></Function>
              <Function Name="Choose"><Parameter Name="Value" Type="Edm.Int32"/></Function>
              <EntityContainer Name="Default">
                <EntitySet Name="accounts" EntityType="m.Account"/>
                <ActionImport Name="Apply" Action="m.Apply"/>
                <FunctionImport Name="Check" Function="m.Check"/>
                <FunctionImport Name="Choose" Function="m.Choose"/>
              </EntityContainer>
            </Schema>
            """;
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(metadata));
        return await DataverseODataSchema.ReadAsync(stream, TestContext.Current.CancellationToken);
    }
}
