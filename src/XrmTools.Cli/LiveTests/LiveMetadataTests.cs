using XrmTools.Connections;
using XrmTools.Environments;

namespace XrmTools.Cli.LiveTests;

/// <summary>Runtime metadata services against standard tables. Assertions avoid environment-specific customizations.</summary>
public sealed class LiveMetadataTests(LiveSandbox sandbox)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private IDataverseMetadataSession OpenSession() => sandbox.Connections.OpenMetadataSession(sandbox.Profile, Token);

    [LiveFact]
    public async Task TableCatalogListsStandardTablesWithUniqueNames()
    {
        DataverseTableCatalogItem[] catalog;
        using (sandbox.Measure("table catalog (with display names)"))
            catalog = await OpenSession().GetTableCatalogAsync();

        Assert.Equal(catalog.Length, catalog.Select(table => table.LogicalName).Distinct(StringComparer.Ordinal).Count());
        var byName = catalog.ToDictionary(table => table.LogicalName, StringComparer.Ordinal);
        Assert.Equal("accounts", byName["account"].EntitySetName);
        Assert.Equal("contacts", byName["contact"].EntitySetName);
        Assert.Equal("solutions", byName["solution"].EntitySetName);
        Assert.True(byName["task"].IsActivity);
        Assert.False(string.IsNullOrWhiteSpace(byName["account"].DisplayName));

        using (sandbox.Measure("table catalog (without display names)"))
            Assert.Equal(catalog.Length, (await OpenSession().GetTableCatalogAsync(includeDisplayNames: false)).Length);
    }

    [LiveFact]
    public async Task FullTableProjectionReturnsColumnsRelationshipsAndKeysInOneRequest()
    {
        var session = OpenSession();
        DataverseTableMetadata account;
        using (var operation = sandbox.Measure("table account (full projection)"))
        {
            account = await session.GetTableAsync("account", DataverseTableProjection.Full(includeAttributeTypeName: true));
            Assert.Equal(1, operation.DataverseRequests);
        }
        using (var operation = sandbox.Measure("table account (cached)"))
        {
            Assert.Same(account, await session.GetTableAsync("account", DataverseTableProjection.Full(includeAttributeTypeName: true)));
            Assert.Equal(0, operation.DataverseRequests);
        }

        Assert.Equal("account", account.LogicalName);
        Assert.Equal("accountid", account.PrimaryIdAttribute);
        Assert.Equal("accounts", account.EntitySetName);
        Assert.Equal(account.Columns.Length, account.Columns.Select(column => column.LogicalName).Distinct().Count());
        var columns = account.Columns.ToDictionary(column => column.LogicalName!, StringComparer.Ordinal);
        Assert.True(columns["accountid"].IsPrimaryId);
        Assert.True(columns["name"].IsPrimaryName);
        Assert.Equal("String", columns["name"].AttributeType);
        Assert.Equal("Picklist", columns["industrycode"].AttributeType);
        Assert.Equal("StringType", columns["name"].AttributeTypeName);

        Assert.Contains(account.Relations, relation => relation is
            { Kind: DataverseRelationshipKind.ManyToOne, ReferencingAttribute: "primarycontactid", ReferencedEntity: "contact" });
        Assert.Contains(account.Relations, relation => relation is
            { Kind: DataverseRelationshipKind.OneToMany, ReferencingEntity: "contact", ReferencingAttribute: "parentcustomerid" });
        Assert.All(account.Relations.Where(relation => relation.Kind == DataverseRelationshipKind.ManyToMany),
            relation => Assert.False(string.IsNullOrEmpty(relation.IntersectEntityName)));
        Assert.All(account.Keys, key => Assert.NotEmpty(key.KeyAttributes!));
    }

    [LiveFact]
    public async Task SelectedColumnProjectionRequestCountDoesNotGrowWithColumns()
    {
        string[] many = ["name", "accountnumber", "telephone1", "emailaddress1", "websiteurl", "industrycode",
            "statecode", "statuscode", "createdon", "modifiedon", "ownerid", "primarycontactid"];
        DataverseTableMetadata one, twelve;
        using (var operation = sandbox.Measure("table account (1 column)"))
        {
            one = await OpenSession().GetTableAsync("account", DataverseTableProjection.SelectedColumns(["name"]));
            Assert.Equal(1, operation.DataverseRequests);
        }
        using (var operation = sandbox.Measure("table account (12 columns + relationships)"))
        {
            twelve = await OpenSession().GetTableAsync("account", DataverseTableProjection.SelectedColumns(many, includeRelationships: true));
            Assert.Equal(1, operation.DataverseRequests);
        }
        Assert.Equal("name", Assert.Single(one.Columns).LogicalName);
        Assert.Equal(many.Order(StringComparer.Ordinal), twelve.Columns.Select(column => column.LogicalName!).Order(StringComparer.Ordinal));
        Assert.NotEmpty(twelve.Relations);
    }

    [LiveFact]
    public async Task ChoiceColumnDetailsDateBehaviorsAndLengthsAreAvailable()
    {
        var session = OpenSession();
        using (sandbox.Measure("choice options account.statecode"))
        {
            var states = await session.GetChoiceOptionsForColumnAsync("account", "statecode");
            Assert.Equal([0, 1], states.Select(option => option.Value).Order());
            Assert.All(states, option => Assert.False(string.IsNullOrWhiteSpace(option.Label)));
        }
        var statuses = await session.GetChoiceOptionsAsync("account", "statuscode", DataverseChoiceKind.Status);
        Assert.NotEmpty(statuses);
        var industries = await session.GetChoiceOptionsAsync("account", "industrycode", DataverseChoiceKind.Picklist);
        Assert.NotEmpty(industries);
        Assert.Equal(industries.Count, industries.Select(option => option.Value).Distinct().Count());
        Assert.Empty(await session.GetChoiceOptionsForColumnAsync("account", "name"));

        var details = await session.GetColumnDetailsAsync("account", "name");
        Assert.Equal("Name", details.SchemaName);
        Assert.Equal("String", details.AttributeType);
        Assert.False(string.IsNullOrWhiteSpace(details.DisplayName));

        var dates = await session.GetDateTimeBehaviorsAsync("account", ["createdon", "modifiedon"]);
        Assert.Equal(["createdon", "modifiedon"], dates.Keys.Order(StringComparer.Ordinal));
        Assert.All(dates.Values, behavior => Assert.Contains(behavior, new[] { "UserLocal", "DateOnly", "TimeZoneIndependent" }));

        var lengths = await session.GetStringMaxLengthsAsync("account", ["name"]);
        Assert.True(lengths["name"] > 0);
    }

    [LiveFact]
    public async Task AlternateKeysAgreeWithTableProjectionWhereAvailable()
    {
        var session = new DataverseMetadataSession(sandbox.Profile, sandbox.Connections, Token);
        DataverseAlternateKeys keys;
        using (sandbox.Measure("alternate keys (all tables)"))
            keys = await session.GetAlternateKeysAsync();
        var catalog = await session.GetTableCatalogAsync(includeDisplayNames: false);
        var withKeys = catalog.Where(table => table.EntitySetName is not null && keys.GetGroups(table.EntitySetName).Length > 0)
            .OrderBy(table => table.LogicalName, StringComparer.Ordinal).ToArray();
        TestContext.Current.TestOutputHelper?.WriteLine($"[live] {withKeys.Length} tables expose alternate keys.");
        Assert.All(withKeys, table => Assert.All(keys.GetGroups(table.EntitySetName!), group => Assert.NotEmpty(group)));
        if (withKeys.Length == 0)
            return;

        var sample = withKeys[0];
        var table = await session.GetTableAsync(sample.LogicalName, DataverseTableProjection.Full());
        Assert.Equal(
            keys.GetGroups(sample.EntitySetName!).Select(group => string.Join(',', group.Order(StringComparer.Ordinal))).Order(StringComparer.Ordinal),
            table.Keys.Select(key => string.Join(',', key.KeyAttributes!.Order(StringComparer.Ordinal))).Order(StringComparer.Ordinal));
    }

    [LiveFact]
    public async Task ODataCsdlParsesStandardResourcesAndOperations()
    {
        var session = new DataverseMetadataSession(sandbox.Profile, sandbox.Connections, Token);
        DataverseODataSchema schema;
        using (var operation = sandbox.Measure("OData $metadata (CSDL)"))
        {
            schema = await session.GetODataSchemaAsync();
            Assert.Equal(1, operation.DataverseRequests);
        }

        Assert.True(schema.TryGetResource("accounts", out var accounts));
        Assert.True(accounts.IsCollection);
        Assert.Equal("Microsoft.Dynamics.CRM.account", accounts.Type);
        var columns = schema.GetColumns("accounts").Select(column => column.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("accountid", columns);
        Assert.Contains("name", columns);
        Assert.Contains("_primarycontactid_value", columns);
        Assert.Contains(schema.GetNavigationProperties("accounts"), navigation =>
            navigation is { Name: "primarycontactid", IsCollection: false, TargetType: "Microsoft.Dynamics.CRM.contact" });
        Assert.NotNull(schema.GetKeyShape("accounts"));
        Assert.Contains(schema.GetOperations("WhoAmI", serviceRoot: true), operation => operation.IsFunction);
        Assert.Contains("solutions", schema.EntitySets);
        TestContext.Current.TestOutputHelper?.WriteLine($"[live] CSDL exposes {schema.EntitySets.Length} entity sets.");

        var catalog = await session.GetTableCatalogAsync(includeDisplayNames: false);
        foreach (var name in new[] { "account", "contact", "solution", "publisher" })
            Assert.Contains(catalog.Single(table => table.LogicalName == name).EntitySetName!, schema.EntitySets);
    }

    [LiveFact]
    public async Task IntegrationSolutionIsDiscoverable()
    {
        ExplorerSolution[] solutions;
        using (sandbox.Measure("solutions (explorer)"))
            solutions = await ExplorerTableMetadataReader.ListSolutionsAsync(sandbox.Connections, sandbox.Profile, Token);
        var solution = Assert.Single(solutions, candidate =>
            string.Equals(candidate.UniqueName, LiveSettings.SolutionUniqueName, StringComparison.OrdinalIgnoreCase));
        Assert.NotEqual(Guid.Empty, solution.SolutionId);
        Assert.Equal(solutions.OrderBy(item => item.FriendlyName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.UniqueName, StringComparer.OrdinalIgnoreCase), solutions);
    }
}
