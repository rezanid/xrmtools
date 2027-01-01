using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Scriban;
using XrmTools.CodeGeneration;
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

    [LiveFact]
    public async Task GenerationProjectionCoversStandardAndEquipmentRentalTables()
    {
        var tableNames = new[]
        {
            "account", "contact", "xrmt_equipmentcategory", "xrmt_location",
            "xrmt_equipment", "xrmt_tag", "xrmt_rental", "xrmt_rentalline"
        };
        var session = new DataverseMetadataSession(sandbox.Profile, sandbox.Connections, Token);
        var requirements = new GenerationMetadataRequirements(tableNames.Select(name =>
            new GenerationEntityMetadataRequirement(name, DataverseTableFields.None, DataverseAttributeFields.LogicalName)));
        GenerationMetadataSnapshot snapshot;

        using (session.BeginRequestConcurrencyScope(4, Token))
        {
            using var operation = sandbox.Measure("generation metadata (8 complete tables)");
            snapshot = await GenerationMetadataLoader.LoadAsync(session, requirements, Token);
            Assert.InRange(operation.PeakConcurrentDataverseRequests, 1, 4);
            var sharedChoiceReads = operation.Requests.Where(request =>
                request.Kind == LiveRequestKind.Dataverse &&
                request.Path.Contains("PicklistAttributeMetadata", StringComparison.OrdinalIgnoreCase) &&
                (request.Path.Contains("xrmt_equipment", StringComparison.OrdinalIgnoreCase) ||
                 request.Path.Contains("xrmt_rentalline", StringComparison.OrdinalIgnoreCase))).ToArray();
            Assert.Equal(3, sharedChoiceReads.Length);
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"[live] xrmt_conditiongrade was expanded in {sharedChoiceReads.Length} table requests " +
                $"({sharedChoiceReads.Sum(request => request.BodyBytes):N0} response bytes combined).");
        }

        Assert.Equal(tableNames.Order(StringComparer.Ordinal), snapshot.Entities.Keys.Order(StringComparer.Ordinal));
        var expectedTables = new Dictionary<string, (string EntitySet, string PrimaryId)>(StringComparer.Ordinal)
        {
            ["account"] = ("accounts", "accountid"),
            ["contact"] = ("contacts", "contactid"),
            ["xrmt_equipmentcategory"] = ("xrmt_equipmentcategories", "xrmt_equipmentcategoryid"),
            ["xrmt_location"] = ("xrmt_locations", "xrmt_locationid"),
            ["xrmt_equipment"] = ("xrmt_equipments", "xrmt_equipmentid"),
            ["xrmt_tag"] = ("xrmt_tags", "xrmt_tagid"),
            ["xrmt_rental"] = ("xrmt_rentals", "xrmt_rentalid"),
            ["xrmt_rentalline"] = ("xrmt_rentallines", "xrmt_rentallineid")
        };
        foreach (var (logicalName, expected) in expectedTables)
        {
            var table = snapshot.Entities[logicalName];
            Assert.Equal(logicalName, table.LogicalName);
            Assert.Equal(expected.EntitySet, table.EntitySetName);
            Assert.Equal(expected.PrimaryId, table.PrimaryIdAttribute);
            Assert.False(string.IsNullOrWhiteSpace(table.SchemaName));
            Assert.Equal(DataverseMetadataCollectionState.Present, table.ColumnsState);
            Assert.NotEmpty(table.Columns);
            Assert.All(table.Columns, column =>
            {
                Assert.False(string.IsNullOrWhiteSpace(column.LogicalName));
                Assert.False(string.IsNullOrWhiteSpace(column.SchemaName));
                Assert.True(column.AttributeType is not null || column.AttributeTypeName is not null);
            });
        }

        var equipment = snapshot.Entities["xrmt_equipment"];
        var condition = Column(equipment, "xrmt_condition");
        Assert.Equal("Picklist", condition.AttributeType);
        Assert.Equal(DataverseMetadataCollectionState.Present, condition.OptionSetState);
        Assert.Equal("xrmt_conditiongrade", condition.OptionSet?.Name);
        Assert.True(condition.OptionSet?.IsGlobal);
        Assert.Equal(
            [128810000, 128810001, 128810002, 128810003, 128810009],
            condition.OptionSet?.Options?.Select(option => option.Value).Order().ToArray());
        Assert.Equal(
            ["New", "Excellent", "Good", "Fair", "Damaged"],
            condition.OptionSet?.Options?.OrderBy(option => option.Value)
                .Select(option => option.Label?.UserLocalizedText).ToArray());
        Assert.False(string.IsNullOrWhiteSpace(condition.OptionSet?.DisplayName?.UserLocalizedText));
        Assert.False(string.IsNullOrWhiteSpace(condition.OptionSet?.Description?.UserLocalizedText));
        int optionDescriptions = condition.OptionSet?.Options?.Count(option =>
            !string.IsNullOrWhiteSpace(option.Description?.UserLocalizedText)) ?? 0;
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"[live] Global choice xrmt_conditiongrade: {condition.OptionSet?.Options?.Length} values, " +
            $"description present={condition.OptionSet?.Description?.UserLocalizedText is not null}, " +
            $"option descriptions={optionDescriptions}.");

        var localChoiceMetadata = Column(snapshot.Entities["xrmt_location"], "xrmt_locationtype").OptionSet;
        Assert.NotNull(localChoiceMetadata);
        Assert.False(localChoiceMetadata.IsGlobal);
        Assert.NotNull(localChoiceMetadata.Description);
        Assert.False(string.IsNullOrWhiteSpace(localChoiceMetadata.Description.UserLocalizedText));
        Assert.Equal(
            [128810000, 128810001, 128810005],
            localChoiceMetadata.Options?.Select(option => option.Value).Order().ToArray());
        Assert.Equal(["Depot", "Warehouse", "Partner yard"],
            localChoiceMetadata.Options?.OrderBy(option => option.Value)
                .Select(option => option.Label?.UserLocalizedText).ToArray());
        int localOptionDescriptions = localChoiceMetadata.Options?.Count(option =>
            !string.IsNullOrWhiteSpace(option.Description?.UserLocalizedText)) ?? 0;
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"[live] Local choice xrmt_locationtype: set description present=" +
            $"{!string.IsNullOrWhiteSpace(localChoiceMetadata.Description?.UserLocalizedText)}, " +
            $"option descriptions={localOptionDescriptions}.");
        var requirementsChoice = Column(equipment, "xrmt_requirements");
        Assert.Equal(DataverseMetadataCollectionState.Present, requirementsChoice.OptionSetState);
        Assert.False(requirementsChoice.OptionSet?.IsGlobal);
        Assert.Equal(4, requirementsChoice.OptionSet?.Options?.Length);
        Assert.Equal(["Operator licence", "Outdoor only", "Requires power", "Heavy transport"],
            requirementsChoice.OptionSet?.Options?.OrderBy(option => option.Value)
                .Select(option => option.Label?.UserLocalizedText).ToArray());
        Assert.Equal(["Web", "Phone", "Walk-in", "Partner"],
            Column(snapshot.Entities["xrmt_rental"], "xrmt_channel").OptionSet?.Options?
                .OrderBy(option => option.Value).Select(option => option.Label?.UserLocalizedText).ToArray());
        Assert.Equal(["Bronze", "Silver", "Gold"],
            Column(snapshot.Entities["account"], "xrmt_customertier").OptionSet?.Options?
                .OrderBy(option => option.Value).Select(option => option.Label?.UserLocalizedText).ToArray());
        var customer = Column(snapshot.Entities["xrmt_rental"], "xrmt_customerid");
        Assert.Equal(["account", "contact"], customer.Targets?.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(DataverseMetadataCollectionState.Present, customer.TargetsState);
        Assert.Equal(["xrmt_equipmentcategory"], Column(equipment, "xrmt_categoryid")
            .Targets?.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(["systemuser", "team"], Column(equipment, "ownerid")
            .Targets?.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("xrmt_conditiongrade", Column(snapshot.Entities["xrmt_rentalline"], "xrmt_returncondition")
            .OptionSet?.Name);
        Assert.Contains("xrmt_conditiongrade", snapshot.SharedGlobalChoices.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(200, (await session.GetStringMaxLengthsAsync("xrmt_equipment", ["xrmt_name"]))["xrmt_name"]);
        Assert.Equal(10000, Column(snapshot.Entities["xrmt_rental"], "xrmt_notes").MaxLength);

        using (var operation = sandbox.Measure("table xrmt_equipment (relationships)"))
        {
            var table = await session.GetTableAsync("xrmt_equipment",
                DataverseTableProjection.Full(includeAttributeTypeName: true));
            Assert.Contains(table.Relations, relation => relation is
                { Kind: DataverseRelationshipKind.ManyToOne, ReferencingAttribute: "xrmt_categoryid",
                    ReferencedEntity: "xrmt_equipmentcategory" });
            Assert.Equal(1, operation.DataverseRequests);
        }
    }

    [LiveFact]
    public async Task EntityGenerationCompilesAllEquipmentRentalTablesWithReaderIdentity()
    {
        string[] tableNames =
        [
            "account", "contact", "xrmt_equipmentcategory", "xrmt_location",
            "xrmt_equipment", "xrmt_rental", "xrmt_rentalline", "xrmt_tag"
        ];
        string root = FindRepositoryRoot();
        string directory = Path.Combine(root, "src", "Testbed", "SdkStyle", "SdkPluginsCS10");
        var opened = await ProjectContextLoader.OpenAsync(
            new(Path.Combine(directory, "SdkPluginsCS10.csproj"), "Release", "AnyCPU"), Token);
        Assert.True(opened.Context is not null, string.Join(Environment.NewLine, opened.Diagnostics));
        using var project = opened.Context!;
        string existingOutput = Path.Combine(directory, "Entities.g.cs");
        string diskOutput = await File.ReadAllTextAsync(existingOutput);
        project.RemoveDocument(existingOutput);

        var sources = new List<EntityGenerationSource>(tableNames.Length);
        EntityTemplate? customTemplate = null;
        CountingTemplateContentSource? countingIncludes = null;
        var globalTemplateResult = EntityTemplateResolver.ResolveGlobalChoices(new FileTemplateContentSource());
        Assert.NotNull(globalTemplateResult.Value);
        for (int index = 0; index < tableNames.Length; index++)
        {
            string path = Path.Combine(directory, $"LiveEntity{index}.cs");
            string configuration = index == 0
                ? "[assembly: CodeGenGlobalOptionSet(GlobalOptionSetGenerationMode.GlobalOptionSetFile)]\n" +
                  "[assembly: CodeGenReplacePrefixes(\"xrmt_\", \"\")]\n"
                : "";
            project.AddDocument(path,
                "using XrmTools.Meta.Attributes;\n" +
                $"[assembly: Entity(\"{tableNames[index]}\")]\n{configuration}");
            var resolved = EntityTemplateResolver.Resolve(new FileTemplateContentSource(), path,
                projectDirectory: directory);
            Assert.NotNull(resolved.Value);
            if (customTemplate is null)
            {
                countingIncludes = new(resolved.Value.Includes);
                customTemplate = resolved.Value with
                {
                    Path = Path.ChangeExtension(path, ".custom.sbncs"),
                    Content = "// Live template customization probe\n" + resolved.Value.Content,
                    Includes = countingIncludes
                };
            }
            sources.Add(new(path, null, customTemplate,
                new("SdkPluginsCS10", Path.GetFileName(path),
                    "[GeneratedCode(\"TemplatedCodeGenerator\", \"2.10.0.0\")]")));
        }

        const int parseSamples = 8;
        var parseAllocatedBefore = GC.GetTotalAllocatedBytes(true);
        var parseTimer = Stopwatch.StartNew();
        for (int sample = 0; sample < parseSamples; sample++)
        {
            var parsed = Template.Parse(customTemplate!.Content, customTemplate.Path);
            Assert.False(parsed.HasErrors, string.Join(Environment.NewLine, parsed.Messages));
        }
        parseTimer.Stop();
        long parseAllocated = GC.GetTotalAllocatedBytes(true) - parseAllocatedBefore;
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"[live-generation] Main entity template parse: {parseTimer.Elapsed.TotalMilliseconds / parseSamples:F2} ms " +
            $"and {parseAllocated / parseSamples:N0} allocated bytes per parse over {parseSamples} samples.");

        var baselineCompilation = Assert.IsAssignableFrom<Microsoft.CodeAnalysis.CSharp.CSharpCompilation>(
            await project.GetCompilationAsync(Token));
        var baselineWarnings = WarningKeys(baselineCompilation.GetDiagnostics());
        var session = new DataverseMetadataSession(sandbox.Profile, sandbox.Connections, Token);
        using (session.BeginRequestConcurrencyScope(4, Token))
        {
            var allocatedBefore = GC.GetTotalAllocatedBytes(true);
            var timer = Stopwatch.StartNew();
            EntityGenerationBootstrapResult cold;
            using (var operation = sandbox.Measure("entity generation (cold, 8 Equipment Rental tables)"))
            {
                var result = await EntityGeneration.GenerateAndStageProjectAsync(project, sources, session,
                    globalTemplateResult.Value, Token);
                Assert.NotNull(result.Value);
                cold = result.Value;
                Assert.InRange(operation.PeakConcurrentDataverseRequests, 1, 4);
                foreach (var (tableName, index) in tableNames.Select((name, index) => (name, index)))
                    Assert.Equal(tableName, Assert.Single(cold.Declarations.ForInput($"LiveEntity{index}.cs").Entities).LogicalName);
                Assert.Equal(tableNames.Length, cold.Generated.Entities.Length);
                Assert.Equal(tableNames.Length, cold.Generated.Entities.Sum(output =>
                    Count(output.Content, Environment.NewLine + "\tpublic partial class ")));
                Assert.NotNull(cold.Generated.GlobalOptionSets);
                Assert.Equal(1, Count(cold.Generated.GlobalOptionSets!.Content, "public enum ConditionGrade"));
                Assert.All(cold.Generated.Entities, artifact =>
                    Assert.Contains("// Live template customization probe", artifact.Content, StringComparison.Ordinal));
            }
            timer.Stop();
            long coldAllocated = GC.GetTotalAllocatedBytes(true) - allocatedBefore;

            var compilation = Assert.IsAssignableFrom<Microsoft.CodeAnalysis.CSharp.CSharpCompilation>(
                await project.GetCompilationAsync(Token));
            var errors = compilation.GetDiagnostics()
                .Where(diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).ToArray();
            Assert.Empty(errors);
            using var image = new MemoryStream();
            var emitted = compilation.Emit(image, cancellationToken: Token);
            Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
            Assert.Contains("public EntityReference CategoryId", cold.Generated.Entities.Single(output =>
                Path.GetFileName(output.Path) == "LiveEntity4.g.cs").Content, StringComparison.Ordinal);
            Assert.Equal(1, Count(cold.Generated.GlobalOptionSets!.Content, "public enum ConditionGrade"));

            var generatedPaths = cold.Generated.Entities.Select(output => output.Path)
                .Append(cold.Generated.GlobalOptionSets!.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var warnings = compilation.GetDiagnostics()
                .Where(diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Warning).ToArray();
            var generatedWarnings = warnings.Where(diagnostic =>
                diagnostic.Location.SourceTree?.FilePath is { } path && generatedPaths.Contains(path)).ToArray();
            var existingWarnings = WarningKeys(warnings.Where(diagnostic =>
                diagnostic.Location.SourceTree?.FilePath is not { } path || !generatedPaths.Contains(path)));
            long generatedSourceBytes = cold.Generated.Entities.Sum(output =>
                (long)Encoding.UTF8.GetByteCount(output.Content)) +
                Encoding.UTF8.GetByteCount(cold.Generated.GlobalOptionSets!.Content);
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"[live-generation] Cold wall {timer.Elapsed.TotalMilliseconds:F0} ms, " +
                $"{coldAllocated:N0} allocated bytes, {generatedSourceBytes:N0} generated-source bytes, " +
                $"{image.Length:N0} emitted PE bytes, {countingIncludes!.ReadCount} include reads, " +
                $"{generatedWarnings.Length} generated-source warnings; " +
                $"existing-source warning set unchanged={baselineWarnings.SetEquals(existingWarnings)}. " +
                $"Entity template parses per operation: 1 reused for {tableNames.Length} artifacts; global template: 1.");
            foreach (var warning in generatedWarnings)
                TestContext.Current.TestOutputHelper?.WriteLine($"[live-generation] generated warning: {warning}");

            var renderAllocatedBefore = GC.GetTotalAllocatedBytes(true);
            var renderTimer = Stopwatch.StartNew();
            using (var operation = sandbox.Measure("entity generation (cached metadata, render-only)"))
            {
                var renderOnly = await EntityGeneration.GenerateProjectAsync(project, sources, session,
                    globalTemplateResult.Value, Token);
                Assert.NotNull(renderOnly.Value);
                Assert.Equal(cold.Generated.Entities, renderOnly.Value.Entities);
                Assert.Equal(cold.Generated.GlobalOptionSets, renderOnly.Value.GlobalOptionSets);
                Assert.Equal(0, operation.DataverseRequests);
            }
            renderTimer.Stop();
            long renderAllocated = GC.GetTotalAllocatedBytes(true) - renderAllocatedBefore;
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"[live-generation] Cached-metadata render-only: {renderTimer.Elapsed.TotalMilliseconds:F0} ms, " +
                $"{renderAllocated:N0} allocated bytes.");

            int includeReadsBeforeWarm = countingIncludes!.ReadCount;
            var warmAllocatedBefore = GC.GetTotalAllocatedBytes(true);
            var warmTimer = Stopwatch.StartNew();
            using (var operation = sandbox.Measure("entity generation (warm, 8 Equipment Rental tables)"))
            {
                var warm = await EntityGeneration.GenerateAndStageProjectAsync(project, sources, session,
                    globalTemplateResult.Value, Token);
                Assert.NotNull(warm.Value);
                Assert.Equal(cold.Generated.Entities, warm.Value.Generated.Entities);
                Assert.Equal(cold.Generated.GlobalOptionSets, warm.Value.Generated.GlobalOptionSets);
                Assert.Same(cold.Declarations, warm.Value.Declarations);
                Assert.Equal(0, operation.DataverseRequests);
            }
            warmTimer.Stop();
            long warmAllocated = GC.GetTotalAllocatedBytes(true) - warmAllocatedBefore;
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"[live-generation] Warm wall {warmTimer.Elapsed.TotalMilliseconds:F0} ms, " +
                $"{warmAllocated:N0} allocated bytes, {countingIncludes.ReadCount - includeReadsBeforeWarm} " +
                $"template include reads; Runtime metadata cache made zero Dataverse requests.");
        }

        Assert.Empty(sandbox.Recorder.Violations);
        Assert.Equal(diskOutput, await File.ReadAllTextAsync(existingOutput));

        static HashSet<string> WarningKeys(IEnumerable<Microsoft.CodeAnalysis.Diagnostic> diagnostics) =>
            diagnostics.Where(diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Warning)
                .Select(diagnostic => $"{diagnostic.Id}:{diagnostic.GetMessage()}:{diagnostic.Location.SourceTree?.FilePath}")
                .ToHashSet(StringComparer.Ordinal);

        static int Count(string text, string value) =>
            (text.Length - text.Replace(value, "", StringComparison.Ordinal).Length) / value.Length;
    }

    [LiveFact]
    public async Task NamedProjectionAndPluginMessageDescendantsReturnCompleteValues()
    {
        var session = new DataverseMetadataSession(sandbox.Profile, sandbox.Connections, Token);
        var selectedRequirements = new GenerationMetadataRequirements(
        [
            new("xrmt_rental", DataverseTableFields.None, DataverseAttributeFields.LogicalName,
                ["xrmt_customerid", "xrmt_notes", "xrmt_channel"])
        ]);
        GenerationMetadataSnapshot selected;
        using (var operation = sandbox.Measure("generation metadata (named rental columns)"))
        {
            selected = await GenerationMetadataLoader.LoadAsync(session, selectedRequirements, Token);
            Assert.Equal(4, operation.DataverseRequests);
        }
        Assert.Equal(["xrmt_channel", "xrmt_customerid", "xrmt_notes"],
            selected.Entities["xrmt_rental"].Columns.Select(column => column.LogicalName).Order(StringComparer.Ordinal));
        Assert.Equal(DataverseMetadataCollectionState.Present,
            Column(selected.Entities["xrmt_rental"], "xrmt_channel").OptionSetState);
        Assert.Equal(DataverseMetadataCollectionState.Present,
            Column(selected.Entities["xrmt_rental"], "xrmt_customerid").TargetsState);

        GenerationMetadataSnapshot completeRental;
        using (var operation = sandbox.Measure("generation metadata (complete rental table)"))
        {
            completeRental = await GenerationMetadataLoader.LoadAsync(session,
                new([new("xrmt_rental", DataverseTableFields.None, DataverseAttributeFields.LogicalName)]), Token);
            Assert.True(operation.DataverseRequests > 4);
        }
        Assert.NotEmpty(completeRental.Entities["xrmt_rental"].Columns);

        var messageProjection = new DataverseSdkMessageProjection(
            DataverseSdkMessageFields.Name | DataverseSdkMessageFields.IsPrivate,
            DataverseSdkMessagePairFields.Namespace | DataverseSdkMessagePairFields.Endpoint,
            DataverseSdkMessageRequestFields.Name | DataverseSdkMessageRequestFields.PrimaryObjectTypeCode,
            DataverseSdkMessageRequestParameterFields.All,
            DataverseSdkMessageResponseFields.All,
            DataverseSdkMessageResponseParameterFields.All);
        DataverseSdkMessageMetadata? create;
        using (sandbox.Measure("SDK message Create (requests and responses)"))
            create = await session.GetSdkMessageAsync("Create", messageProjection);
        Assert.NotNull(create);
        Assert.Equal("Create", create.Name);
        Assert.Equal(DataverseMetadataCollectionState.Present, create.PairsState);
        Assert.NotEmpty(create.Pairs);
        var requests = create.Pairs.SelectMany(pair => pair.Requests ?? []).ToArray();
        Assert.NotEmpty(requests);
        Assert.All(requests, request =>
        {
            Assert.Equal(DataverseMetadataCollectionState.Present, request.ParametersState);
            Assert.Equal(DataverseMetadataCollectionState.Present, request.ResponsesState);
            Assert.NotEmpty(request.Responses);
            Assert.All(request.Responses!, response =>
            {
                Assert.Equal(DataverseMetadataCollectionState.Present, response.ParametersState);
                Assert.All(response.Parameters ?? [], parameter =>
                    Assert.False(string.IsNullOrWhiteSpace(parameter.Name)));
            });
        });

        using var apiListOperation = sandbox.Measure("Custom API sample discovery");
        using var apiList = await sandbox.GetJsonAsync("customapis?$select=customapiid&$top=1", Token);
        var apiRows = apiList.RootElement.GetProperty("value");
        if (apiRows.GetArrayLength() == 0)
        {
            TestContext.Current.TestOutputHelper?.WriteLine(
                "[live] No Custom API definitions are deployed; there is no suitable existing API example to verify.");
            return;
        }
        Guid apiId = apiRows[0].GetProperty("customapiid").GetGuid();
        var api = await session.GetCustomApiAsync(apiId);
        Assert.NotNull(api);
        Assert.Equal(apiId, api.Id);
        Assert.Equal(DataverseMetadataCollectionState.Present, api.RequestParametersState);
        Assert.Equal(DataverseMetadataCollectionState.Present, api.ResponsePropertiesState);
        Assert.All(api.RequestParameters ?? [], parameter => Assert.NotNull(parameter.Type));
        Assert.All(api.ResponseProperties ?? [], property => Assert.NotNull(property.Type));
    }

    [LiveFact]
    public async Task DateBehaviorAndChoiceLabelsCoverSpecializedRuntimeRetrieval()
    {
        var session = OpenSession();
        var equipmentDates = await session.GetDateTimeBehaviorsAsync("xrmt_equipment",
            ["xrmt_purchasedate", "xrmt_nextserviceon"]);
        Assert.Equal("DateOnly", equipmentDates["xrmt_purchasedate"]);
        Assert.Equal("TimeZoneIndependent", equipmentDates["xrmt_nextserviceon"]);
        var rentalDates = await session.GetDateTimeBehaviorsAsync("xrmt_rental",
            ["xrmt_pickupon", "xrmt_dueon", "xrmt_returnedon"]);
        Assert.All(rentalDates.Values, behavior => Assert.Equal("UserLocal", behavior));

        var localChoice = await session.GetChoiceOptionsAsync("xrmt_location", "xrmt_locationtype",
            DataverseChoiceKind.Picklist);
        Assert.Equal(["Depot", "Warehouse", "Partner yard"], localChoice.OrderBy(option => option.Value)
            .Select(option => option.Label));
        var globalChoice = await session.GetChoiceOptionsForColumnAsync("xrmt_equipment", "xrmt_condition");
        Assert.Equal(["New", "Excellent", "Good", "Fair", "Damaged"], globalChoice.OrderBy(option => option.Value)
            .Select(option => option.Label));
    }

    private static string FindRepositoryRoot()
    {
        for (var current = new DirectoryInfo(AppContext.BaseDirectory); current is not null; current = current.Parent)
            if (File.Exists(Path.Combine(current.FullName, "tools", "CodeGen.G1", "BootstrapProbe.cs")))
                return current.FullName;
        throw new DirectoryNotFoundException("Cannot find the SDK-style generation fixture.");
    }

    private sealed class CountingTemplateContentSource(ITemplateContentSource inner) : ITemplateContentSource
    {
        private int readCount;
        public int ReadCount => Volatile.Read(ref readCount);

        public bool TryRead(string path, out string content)
        {
            Interlocked.Increment(ref readCount);
            return inner.TryRead(path, out content);
        }
    }

    private static DataverseColumnMetadata Column(DataverseTableMetadata table, string logicalName) =>
        Assert.Single(table.Columns, column =>
            string.Equals(column.LogicalName, logicalName, StringComparison.OrdinalIgnoreCase));
}
