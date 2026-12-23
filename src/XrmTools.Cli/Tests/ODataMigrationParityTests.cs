namespace XrmTools.Cli.Tests;

using System.Net;
using System.Text;
using XrmTools.Connections;
using XrmTools.Runtime.Metadata;

public sealed class ODataMigrationParityTests
{
    private static readonly EnvironmentProfile Profile =
        new("Parity", new Uri("https://parity.crm.dynamics.com/"));

    [Fact]
    public async Task RuntimeLoaderPreservesNestedNavigationKeyOperationParameterAndChoiceEditorOutput()
    {
        const string csdl = """
            <edmx:Edmx Version="4.0" xmlns:edmx="http://docs.oasis-open.org/odata/ns/edmx">
              <edmx:DataServices><Schema Namespace="Parity" Alias="p"
                xmlns="http://docs.oasis-open.org/odata/ns/edm">
                <EnumType Name="Status" IsFlags="true">
                  <Member Name="Active"/><Member Name="Inactive"/>
                </EnumType>
                <EntityType Name="account">
                  <Key><PropertyRef Name="accountid"/></Key>
                  <Property Name="accountid" Type="Edm.Guid"/>
                  <Property Name="name" Type="Edm.String"/>
                  <Property Name="statecode" Type="Edm.Int32"/>
                  <NavigationProperty Name="primarycontactid" Type="p.Contact"/>
                </EntityType>
                <EntityType Name="Contact">
                  <Property Name="fullname" Type="Edm.String"/>
                </EntityType>
                <Function Name="GetBySize">
                  <Parameter Name="Size" Type="Edm.Int32"/>
                  <ReturnType Type="Edm.Guid"/>
                </Function>
                <Function Name="CheckBound" IsBound="true">
                  <Parameter Name="binding" Type="p.account"/>
                  <Parameter Name="Mode" Type="p.Status"/>
                </Function>
                <Action Name="ApplyBound" IsBound="true">
                  <Parameter Name="binding" Type="p.account"/>
                  <Parameter Name="Reason" Type="Edm.String"/>
                </Action>
                <EntityContainer Name="Default">
                  <EntitySet Name="accounts" EntityType="p.account"/>
                  <FunctionImport Name="GetBySize" Function="p.GetBySize"/>
                  <ActionImport Name="Apply" Action="p.ApplyBound"/>
                </EntityContainer>
              </Schema></edmx:DataServices>
            </edmx:Edmx>
            """;

        await using var directStream = new MemoryStream(Encoding.UTF8.GetBytes(csdl));
        var direct = await DataverseODataSchema.ReadAsync(directStream, TestContext.Current.CancellationToken);

        const string choiceJson = """{"OptionSet":{"Options":[{"Value":0,"Label":{"UserLocalizedLabel":{"Label":"Inactive"}}},{"Value":1,"Label":{"UserLocalizedLabel":{"Label":"Active"}}}]}}""";
        var sender = new ParityRequestSender(csdl, choiceJson);
        var session = new DataverseMetadataSession(Profile, sender, CancellationToken.None);
        var runtime = await session.GetODataSchemaAsync();

        Assert.Equal(Fingerprint(direct, "nested"), Fingerprint(runtime, "nested"));
        Assert.Equal(Fingerprint(direct, "alternate"), Fingerprint(runtime, "alternate"));
        Assert.Equal(Fingerprint(direct, "navigation"), Fingerprint(runtime, "navigation"));
        Assert.Equal(Fingerprint(direct, "bound"), Fingerprint(runtime, "bound"));
        Assert.Equal(Fingerprint(direct, "unbound"), Fingerprint(runtime, "unbound"));
        Assert.Equal(Fingerprint(direct, "parameter"), Fingerprint(runtime, "parameter"));
        Assert.Equal(Fingerprint(direct, "choice"), Fingerprint(runtime, "choice"));

        Assert.Equal("/api/data/v9.2/$metadata", sender.LastPath);

        var alternateKeys = new DataverseAlternateKeys(new()
        {
            ["accounts"] = [["accountid"], ["name", "statecode"]]
        });
        var directKeys = Capture(direct, "alternate", alternateKeys);
        var runtimeKeys = Capture(runtime, "alternate", alternateKeys);
        Assert.Equal(directKeys, runtimeKeys);
        await using var choiceStream = new MemoryStream(Encoding.UTF8.GetBytes(choiceJson));
        var choices = await DataverseChoiceOptions.ReadAsync(choiceStream, TestContext.Current.CancellationToken);
        var runtimeChoices = DataverseChoiceOptions.From(
            await session.GetChoiceOptionsForColumnAsync("account", "statecode"));
        Assert.Equal(
            choices.Complete("A", new UrlSpan(0, 1)).Select(Fingerprint),
            runtimeChoices.Complete("A", new UrlSpan(0, 1)).Select(Fingerprint));
        Assert.Equal(3, sender.RequestCount);
    }

    private static string Fingerprint(DataverseODataSchema schema, string scenario) =>
        string.Join('\n', Capture(schema, scenario).Select(static item => item));

    private static string[] Capture(DataverseODataSchema schema, string scenario,
        DataverseAlternateKeys? alternateKeys = null)
    {
        return scenario switch
        {
            "nested" => Complete(schema, "/accounts?$expand=primarycontactid($select=fu", "nested"),
            "alternate" => Complete(schema, "/accounts(name='Ada',|", "alternate", alternateKeys),
            "navigation" => Complete(schema, "/accounts?$expand=pri", "navigation"),
            "bound" => Complete(schema, "/accounts({{accountid}})/Check", "bound"),
            "unbound" => Complete(schema, "/Get", "unbound"),
            "parameter" => Complete(schema, "/GetBySize(Si", "parameter"),
            "choice" => Complete(schema, "/accounts?$filter=statecode eq ", "choice"),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
    }

    private static string[] Complete(DataverseODataSchema schema, string target, string scenario,
        DataverseAlternateKeys? alternateKeys = null)
    {
        var syntax = ODataUrlSyntax.Parse(target);
        var context = ODataSemanticCompletion.FindContext(syntax, target, target.Length,
            new Uri("https://parity.crm.dynamics.com"));
        if (context is not { } available) return [];
        var items = scenario switch
        {
            "alternate" => available.GetItems(schema, target, target.Length, alternateKeys),
            "choice" => available.GetItems(schema, target, target.Length),
            _ => available.GetItems(schema, target, target.Length)
        };
        return items.Select(item => $"{item.Name}|{item.Detail}|{item.NewText}|{item.Symbol}|{item.Kind}|{item.FilterText}|{item.SnippetText}|{item.Replacement.Slice(target)}")
            .Order(StringComparer.Ordinal).ToArray();
    }

    private static string Fingerprint(QueryCompletion item) =>
        $"{item.Name}|{item.Detail}|{item.NewText}|{item.Symbol}|{item.Kind}|{item.FilterText}|{item.SnippetText}|{item.AllowCommitCharacters}";

    private sealed class ParityRequestSender(string csdl, string choiceJson) : IDataverseRequestSender
    {
        private int requestCount;
        public int RequestCount => Volatile.Read(ref requestCount);
        public string? LastPath { get; private set; }

        public Task<string> GetAccessTokenAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
            Task.FromResult("token");

        public Task<AccessTokenLease> GetTokenLeaseAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
            Task.FromResult(new AccessTokenLease("token", DateTimeOffset.UtcNow.AddHours(1)) { Principal = "identity" });

        public Task<HttpResponseMessage> SendAsync(EnvironmentProfile profile, HttpRequestMessage request,
            CancellationToken cancellationToken, string? expectedPrincipal = null, Func<Task>? readyToSend = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref requestCount);
            LastPath = request.RequestUri!.OriginalString;
            string path = request.RequestUri!.OriginalString;
            if (path.Contains("?$select=AttributeType", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse("""{"AttributeType":"State"}"""));
            if (path.Contains("StateAttributeMetadata", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse(choiceJson));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(csdl, Encoding.UTF8, "application/xml")
            });
        }

        private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }
}
