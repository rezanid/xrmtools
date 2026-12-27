using System.Net;
using System.Text.Json;
using XrmTools.Cli;
using XrmTools.Cli.FetchXml;
using XrmTools.Connections;
using XrmTools.Environments;
using XrmTools.FetchXml;

namespace XrmTools.Cli.Tests;

public sealed class FetchXmlMetadataBindingTests
{
    [Theory]
    [InlineData("<condition attribute='createdon' operator='ge' value='2026-02-30T10:00:00Z'/>", "2026-02-30T10:00:00Z")]
    [InlineData("<condition attribute='createdon' operator='ge' value='2026-02-28T10:00:00'/>", null)]
    [InlineData("<condition attribute='createdon' operator='ge' value='{{since}}'/>", null)]
    [InlineData("<condition attribute='createdon' operator='last-x-days' value='7'/>", null)]
    [InlineData("<condition attribute='createdon' operator='between'><value>2026-02-28</value><value>2026-13-01</value></condition>", "2026-13-01")]
    public void ChecksDateOperandsWithoutApplyingTimestampRulesToRelativeFilters(string condition, string? errorValue)
    {
        var source = "<fetch><entity name='account'><filter>" + condition + "</filter></entity></fetch>";
        var document = FetchXmlDocument.Parse(source);
        Assert.Empty(document.Diagnostics);
        var diagnostics = new List<FetchXmlDiagnostic>();
        Binding().Validate(document.Root, diagnostics);
        if (errorValue is null) Assert.Empty(diagnostics);
        else
        {
            var diagnostic = Assert.Single(diagnostics);
            Assert.Equal("FX104", diagnostic.Code);
            Assert.Contains(errorValue, source.Substring(diagnostic.Start, diagnostic.Length));
        }
    }

    [Fact]
    public void DateColumnHoverShowsItsDataverseBehavior()
    {
        var (document, position) = ReadDocument("<fetch><entity name='account'><attribute name='cre|atedon'/></entity></fetch>");
        var binding = new FetchXmlMetadataBinding(null, Metadata, getDateBehavior: (table, column) =>
        {
            Assert.Equal(("account", "createdon"), (table, column));
            return "UserLocal";
        });
        Assert.Contains("Date/time behavior: User Local", document.Hover(position, () => binding)?.Contents.Value);
    }

    [Fact]
    public async Task DataverseReaderPaginatesLogicalNamesAndPreservesDetailedColumnTypes()
    {
        var requests = new List<string>();
        using var http = new HttpClient(new StubHttpHandler((request, _) =>
        {
            var uri = request.RequestUri!;
            var path = Uri.UnescapeDataString(uri.PathAndQuery);
            requests.Add(path);
            Assert.Equal(Fakes.Profile.OrganizationUrl.Host, uri.Host);
            var json = requests.Count switch
            {
                1 => $$"""{"value":[{"LogicalName":"account","TableType":"Standard"}],"@odata.nextLink":"{{Fakes.Profile.OrganizationUrl.GetLeftPart(UriPartial.Authority)}}{{DataverseWebApi.ApiRoot}}EntityDefinitions?$skiptoken=page2"}""",
                2 => """{"value":[{"LogicalName":"contact"}]}""",
                3 => """
                    {"DisplayName":{"UserLocalizedLabel":{"Label":"Account"}},"TableType":"Standard","PrimaryIdAttribute":"accountid",
                     "Attributes":[{"LogicalName":"segment","AttributeType":"Virtual","AttributeTypeName":{"Value":"MultiSelectPicklistType"}}],
                     "ManyToManyRelationships":[{"SchemaName":"account_tags","Entity1LogicalName":"account","Entity2LogicalName":"tag",
                       "IntersectEntityName":"accounttag","Entity1IntersectAttribute":"accountref","Entity2IntersectAttribute":"tagref"}]}
                    """,
                _ => throw new InvalidOperationException("Unexpected metadata request.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }));
        var connections = new BackendConnections(http, _ => new FakeAuthentication());
        var token = TestContext.Current.CancellationToken;

        var names = await ExplorerTableMetadataReader.ListTableSuggestionsAsync(connections, Fakes.Profile, token, includeDisplayNames: false);
        var metadata = await ExplorerTableMetadataReader.ReadAsync(connections, Fakes.Profile, "account", token,
            includeAttributeTypeName: true);

        Assert.Equal(["account", "contact"], names.Select(table => table.Name));
        Assert.Equal("standardTable", names[0].Symbol);
        Assert.Equal(DataverseWebApi.ApiRoot + "EntityDefinitions?$select=LogicalName,TableType,IsActivity,EntitySetName,DataProviderId", requests[0]);
        Assert.EndsWith("EntityDefinitions?$skiptoken=page2", requests[1]);
        Assert.Contains("AttributeTypeName", requests[2]);
        Assert.Equal("MultiSelectPicklistType", Assert.Single(metadata.Columns).ColumnType);
        Assert.Equal("Account", metadata.DisplayName);
        Assert.Equal("Standard", metadata.TableType);
        Assert.Equal("accountid", metadata.PrimaryIdAttribute);
        var relation = Assert.Single(metadata.Relations);
        Assert.Equal("accountref", relation.Entity1IntersectAttribute);
        Assert.Equal("tagref", relation.Entity2IntersectAttribute);
    }

    [Fact]
    public async Task FetchXmlCatalogUsesTheRuntimeReaderWithoutRequestingDisplayLabels()
    {
        string? requestPath = null;
        using var http = new HttpClient(new StubHttpHandler((request, _) =>
        {
            requestPath = Uri.UnescapeDataString(request.RequestUri!.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"value":[{"LogicalName":"account","TableType":"Standard","IsActivity":false,"EntitySetName":"accounts"}]}""")
            });
        }));
        var connections = new BackendConnections(http, _ => new FakeAuthentication());

        var tables = await ExplorerTableMetadataReader.ListTableSuggestionsFromRuntimeAsync(
            connections, Fakes.Profile, TestContext.Current.CancellationToken, includeDisplayNames: false);

        var table = Assert.Single(tables);
        Assert.Equal("account", table.Name);
        Assert.Equal("standardTable", table.Symbol);
        Assert.Equal("accounts", table.EntitySetName);
        Assert.Equal("", table.DisplayName);
        Assert.Equal(DataverseWebApi.ApiRoot +
            "EntityDefinitions?$select=LogicalName,TableType,IsActivity,EntitySetName,DataProviderId", requestPath);
    }

    [Fact]
    public async Task FetchXmlProjectionPreservesEditorCompletionContents()
    {
        string explorer = await CaptureEditorContentsAsync(useFetchXmlProjection: false);
        string fetchXml = await CaptureEditorContentsAsync(useFetchXmlProjection: true);

        Assert.Equal(explorer, fetchXml);
    }

    [Theory]
    [InlineData("<fetch><entity name='ac|'/></fetch>", "account")]
    [InlineData("<fetch><entity name='account'><attribute name='cre|'/></entity></fetch>", "createdon")]
    [InlineData("<fetch><entity name='account'><filter><condition entityname='p' attribute='full|'/>" +
        "</filter><link-entity name='contact' alias='p' /></entity></fetch>", "fullname")]
    [InlineData("<fetch><entity name='account'><link-entity name='contact' from='cont|' /></entity></fetch>", "contactid")]
    [InlineData("<fetch><entity name='account'><link-entity name='contact' to='prim|' /></entity></fetch>", "primarycontactid")]
    [InlineData("<fetch><entity name='account'><link-entity name='contact' alias='p'><filter>" +
        "<condition valueof='account.cre|' /></filter></link-entity></entity></fetch>", "account.createdon")]
    [InlineData("<fetch><entity name='account'><filter><condition attribute='createdon' operator='today|' /></filter></entity></fetch>", "today")]
    [InlineData("<fetch><entity name='account'><filter><condition attribute='segment' operator='contain-v|' /></filter></entity></fetch>", "contain-values")]
    public void CompletesLogicalNamesUsingTheQueryScope(string markedText, string expected)
    {
        var (document, position) = ReadDocument(markedText);
        Assert.Contains(document.Complete(position, Binding()), item => item.Label == expected);
    }

    [Fact]
    public async Task ChoiceValuesUseLabelsAndInsertNumbersInTheResolvedScope()
    {
        await using var metadata = new MemoryStream("""{"GlobalOptionSet":{"Options":[{"Value":12,"Label":{"UserLocalizedLabel":{"Label":"Preferred"}}}]}}"""u8.ToArray());
        var choices = await DataverseChoiceOptions.ReadAsync(metadata, TestContext.Current.CancellationToken);
        var requests = new List<(DataverseChoiceColumn Column, string Type)>();
        var binding = new FetchXmlMetadataBinding(TableCatalog(), Metadata,
            getChoices: (column, type) => { requests.Add((column, type)); return choices; });

        Check("<fetch><entity name='account'><filter><condition attribute='statuscode' operator='eq' value='Pre|'/></filter></entity></fetch>",
            "account", "statuscode", "StatusAttributeMetadata", "Preferred");
        Check("<fetch><entity name='contact'><link-entity name='account' alias='a'/><filter><condition entityname='a' attribute='segment' operator='contain-values'><value>1|2</value></condition></filter></entity></fetch>",
            "account", "segment", "MultiSelectPicklistAttributeMetadata", "12");
        Check("<fetch><entity name='account'><filter><condition attribute='segment' operator='contain-values'><value>|</value></condition></filter></entity></fetch>",
            "account", "segment", "MultiSelectPicklistAttributeMetadata", "Preferred");

        var ordinary = ReadDocument("<fetch><entity name='account'><filter><condition attribute='name' operator='eq' value='|'/></filter></entity></fetch>");
        Assert.Empty(ordinary.Document.Complete(ordinary.Position, binding));
        Assert.Empty(requests);

        void Check(string text, string table, string column, string type, string filterText)
        {
            var (document, position) = ReadDocument(text);
            var option = Assert.Single(document.Complete(position, binding));
            Assert.Equal("Preferred", option.Label);
            Assert.Equal("12", option.TextEdit.NewText);
            Assert.Equal(filterText, option.FilterText);
            Assert.Equal((new DataverseChoiceColumn(table, column), type), Assert.Single(requests));
            requests.Clear();
        }
    }

    [Fact]
    public void RanksRelationshipColumnsAndAllowsOtherJoinColumns()
    {
        var (document, position) = ReadDocument(
            "<fetch><entity name='account'><link-entity name='contact' to='primarycontactid' from='|' /></entity></fetch>");
        var completions = document.Complete(position, Binding());
        Assert.Equal("contactid", completions[0].Label);
        Assert.Contains(completions, item => item.Label == "fullname");
        Assert.True(string.CompareOrdinal(completions[0].SortText, completions[^1].SortText) < 0);
    }

    [Theory]
    [InlineData("<fetch><entity name='CCOU|'/></fetch>", "standardTable")]
    [InlineData("<fetch><entity name='account'><attribute name='name|'/></entity></fetch>", "text")]
    [InlineData("<fetch><entity name='account'><attribute name='createdon|'/></entity></fetch>", "dateTime")]
    [InlineData("<fetch><entity name='account'><attribute name='primarycontactid|'/></entity></fetch>", "lookup")]
    public void SendsSharedDataverseCompletionSymbols(string markedText, string symbol)
    {
        var (document, position) = ReadDocument(markedText);
        var item = Assert.Single(document.Complete(position, Binding()));
        Assert.Equal(symbol, item.Data?.XrmtoolsSymbol);
    }

    [Fact]
    public void CompletingALinkNameFillsTheRelationshipWithoutOverwritingExplicitColumns()
    {
        var (document, position) = ReadDocument("<fetch><entity name='account'><link-entity name='cont|' /></entity></fetch>");
        var item = Assert.Single(document.Complete(position, Binding()));
        Assert.Equal("contact", item.TextEdit.NewText);
        Assert.Equal(" from=\"contactid\" to=\"primarycontactid\"", Assert.Single(item.AdditionalTextEdits!).NewText);

        (document, position) = ReadDocument("<fetch><entity name='account'><link-entity name='cont|' to='customid' /></entity></fetch>");
        Assert.Null(Assert.Single(document.Complete(position, Binding())).AdditionalTextEdits);
    }

    [Fact]
    public void FiltersIncompatibleOperatorsButKeepsOfflineOperators()
    {
        var (document, position) = ReadDocument(
            "<fetch><entity name='account'><filter><condition attribute='name' operator='today|' /></filter></entity></fetch>");
        Assert.Empty(document.Complete(position, Binding()));
        Assert.Equal("today", Assert.Single(document.Complete(position)).Label);
    }

    [Theory]
    [InlineData("<fetch><entity name='accounts' /></fetch>", "FX101")]
    [InlineData("<fetch><entity name='account'><attribute name='fullname' /></entity></fetch>", "FX102")]
    [InlineData("<fetch><entity name='account'><link-entity name='contact' from='contactid' to='contactid' /></entity></fetch>", "FX102")]
    [InlineData("<fetch><entity name='account'><filter><condition attribute='name' operator='today' /></filter></entity></fetch>", "FX103")]
    [InlineData("<fetch><entity name='account'><filter><condition attribute='name' operator='eq' valueof='account.unknown' /></filter></entity></fetch>", "FX102")]
    public void ReportsDataverseMetadataProblems(string text, string expected)
    {
        var diagnostics = new List<FetchXmlDiagnostic>();
        Binding().Validate(FetchXmlDocument.Parse(text).Root, diagnostics);
        Assert.Equal(expected, Assert.Single(diagnostics).Code);
    }

    [Theory]
    [InlineData("<fetch><entity name='{{table}}'><attribute name='{{column}}' /></entity></fetch>")]
    [InlineData("<fetch><entity name='account'><order alias='projection' /></entity></fetch>")]
    [InlineData("<fetch><entity name='account'><link-entity name='contact' from='fullname' to='name' /></entity></fetch>")]
    [InlineData("<fetch><entity name='account'><link-entity name='contact' alias='p' /><filter>" +
        "<condition entityname='p' attribute='fullname' operator='like' value='A%' /></filter></entity></fetch>")]
    public void LeavesValidQueriesAndParametersUnchanged(string text)
    {
        var diagnostics = new List<FetchXmlDiagnostic>();
        Binding().Validate(FetchXmlDocument.Parse(text).Root, diagnostics);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public void HoverResolvesColumnThroughItsLinkAlias()
    {
        var (document, position) = ReadDocument(
            "<fetch><entity name='account'><link-entity name='contact' alias='p'/><filter>" +
            "<condition entityname='p' attribute='full|name' operator='like' value='A%' /></filter></entity></fetch>");
        var hover = Assert.IsType<FetchXmlLanguageServer.HoverResult>(document.Hover(position, Binding));
        Assert.Contains("contact.fullname", hover.Contents.Value);
        Assert.Contains("string", hover.Contents.Value, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(position.Character - 4, hover.Range.Start.Character);
        Assert.Equal(position.Character + 4, hover.Range.End.Character);
    }

    [Fact]
    public void OperatorAndUnrelatedValuesDoNotTouchMetadata()
    {
        var (document, position) = ReadDocument(
            "<fetch><entity name='account'><filter><condition attribute='name' operator='i|n' /></filter></entity></fetch>");
        Assert.Contains("<value> elements", document.Hover(position, UnexpectedMetadata)!.Contents.Value);
        (document, position) = ReadDocument("<fetch top='1|0'><entity name='account'/></fetch>");
        Assert.Null(document.Hover(position, UnexpectedMetadata));

        static FetchXmlMetadataBinding? UnexpectedMetadata() => throw new InvalidOperationException();
    }

    [Theory]
    [InlineData("<fetch><en|tity name='account'/></fetch>", "Account (account)")]
    [InlineData("<fetch><entity name='account'><link-entity name='con|tact'/></entity></fetch>", "Contact (contact)")]
    public void HoverDescribesTheTable(string markedText, string title)
    {
        var (document, position) = ReadDocument(markedText);
        var hover = Assert.IsType<FetchXmlLanguageServer.HoverResult>(document.Hover(position, Binding));
        Assert.StartsWith(title + "\nType: Standard", hover.Contents.Value);
    }

    [Fact]
    public void RelationshipChoicesUseMetadataJoinColumnsAndKeepSelfRelationshipDirections()
    {
        var binding = new FetchXmlMetadataBinding(TableCatalog(), name =>
            name == "account" ? Metadata(name)! with
            {
                Relations =
                [
                    new(DataverseRelationshipKind.OneToMany, "account_parent_contact", "account", "accountid", "contact", "parentcustomerid", null),
                    new(DataverseRelationshipKind.ManyToOne, "account_primary_contact", "contact", "contactid", "account", "primarycontactid", null),
                    new(DataverseRelationshipKind.ManyToMany, "account_contact_junction", "account", null, "contact", null, "junction",
                        Entity1IntersectAttribute: "accountref", Entity2IntersectAttribute: "contactref"),
                    new(DataverseRelationshipKind.ManyToOne, "account_parent", "account", "accountid", "account", "parentaccountid", null),
                ]
            } : Metadata(name));
        var links = binding.RelationshipChoices("account", "contact")!.Select(choice => choice.Link).ToArray();
        Assert.Equal(3, links.Length);
        Assert.Contains(new FetchXmlRelationshipLink("contact", "parentcustomerid", "accountid"), links);
        Assert.Contains(new FetchXmlRelationshipLink("contact", "contactid", "primarycontactid"), links);
        Assert.Contains(new FetchXmlRelationshipLink("junction", "accountref", "accountid", new("contact", "contactid", "contactref")), links);
        Assert.Equal(2, binding.RelationshipChoices("account", "account")!.Length);
        Assert.Empty(binding.RelationshipChoices("account", "other")!);
    }

    private static FetchXmlMetadataBinding Binding() => new(TableCatalog(), Metadata);

    private static Dictionary<string, DataverseTableSuggestion> TableCatalog() => new(StringComparer.Ordinal)
    {
        ["account"] = new("account", Type: "Standard"),
        ["contact"] = new("contact")
    };

    internal static DataverseTableMetadata? Metadata(string name) => name switch
    {
        "account" => new([Column("name", "StringType"), Column("createdon", "DateTimeType"),
            Column("primarycontactid", "LookupType"), Column("segment", "MultiSelectPicklistType"), Column("statuscode", "StatusType")],
            [new(DataverseRelationshipKind.ManyToOne, "account_primary_contact", "contact", "contactid", "account",
                "primarycontactid", null)], [], DisplayName: "Account", TableType: "Standard", PrimaryIdAttribute: "accountid"),
        "contact" => new([Column("contactid", "UniqueidentifierType"), Column("fullname", "StringType")], [], [],
            DisplayName: "Contact", TableType: "Standard", PrimaryIdAttribute: "contactid"),
        _ => null
    };

    private static DataverseColumnMetadata Column(string name, string type) =>
        new(name, null, name, "", type, null, null, null, null);

    private static async Task<string> CaptureEditorContentsAsync(bool useFetchXmlProjection)
    {
        using var http = new HttpClient(new MetadataProjectionHandler());
        var connections = new BackendConnections(http, _ => new FakeAuthentication());
        var token = TestContext.Current.CancellationToken;
        var catalog = useFetchXmlProjection
            ? await ExplorerTableMetadataReader.ListTableSuggestionsFromRuntimeAsync(
                connections, Fakes.Profile, token, includeDisplayNames: false)
            : await ExplorerTableMetadataReader.ListTableSuggestionsAsync(
                connections, Fakes.Profile, token, includeDisplayNames: false);
        var labeledCatalog = useFetchXmlProjection
            ? await ExplorerTableMetadataReader.ListTableSuggestionsFromRuntimeAsync(
                connections, Fakes.Profile, token, includeDisplayNames: true)
            : await ExplorerTableMetadataReader.ListTableSuggestionsAsync(
                connections, Fakes.Profile, token, includeDisplayNames: true);

        var details = new Dictionary<string, DataverseTableMetadata>(StringComparer.Ordinal);
        foreach (string table in new[] { "account", "contact", "tag" })
        {
            details.Add(table, useFetchXmlProjection
                ? await ExplorerTableMetadataReader.ReadFetchXmlAsync(connections, Fakes.Profile, table, token)
                : await ExplorerTableMetadataReader.ReadAsync(connections, Fakes.Profile, table, token,
                    includeAttributeTypeName: true));
        }

        var status = await DataverseChoiceOptions.LoadAsync(connections, Fakes.Profile,
            new("account", "statuscode"), "StatusAttributeMetadata", token);
        var multiSelect = await DataverseChoiceOptions.LoadAsync(connections, Fakes.Profile,
            new("account", "segment"), "MultiSelectPicklistAttributeMetadata", token);
        var choices = new Dictionary<string, DataverseChoiceOptions>(StringComparer.Ordinal)
        {
            ["StatusAttributeMetadata"] = status,
            ["MultiSelectPicklistAttributeMetadata"] = multiSelect
        };
        var tableNames = catalog.ToDictionary(table => table.Name, StringComparer.Ordinal);
        var binding = new FetchXmlMetadataBinding(tableNames, name => details.GetValueOrDefault(name),
            getChoices: (_, type) => choices.GetValueOrDefault(type));

        string Complete(string markedText)
        {
            var (document, position) = ReadDocument(markedText);
            return JsonSerializer.Serialize(document.Complete(position, binding));
        }

        string? Hover(string markedText)
        {
            var (document, position) = ReadDocument(markedText);
            return document.Hover(position, () => binding)?.Contents.Value;
        }

        return JsonSerializer.Serialize(new
        {
            Catalog = catalog,
            LabeledCatalog = labeledCatalog,
            Table = Complete("<fetch><entity name='a|ccount'/></fetch>"),
            Column = Complete("<fetch><entity name='account'><attribute name='na|me'/></entity></fetch>"),
            RelationshipName = Complete(
                "<fetch><entity name='account'><link-entity name='con|tact' /></entity></fetch>"),
            RelationshipColumn = Complete(
                "<fetch><entity name='account'><link-entity name='contact' to='primarycontactid' from='|' /></entity></fetch>"),
            TableHover = Hover("<fetch><en|tity name='account'/></fetch>"),
            AccountContactRelationships = binding.RelationshipChoices("account", "contact"),
            AccountTagRelationships = binding.RelationshipChoices("account", "tag"),
            StatusChoices = Complete(
                "<fetch><entity name='account'><filter><condition attribute='statuscode' operator='eq' value='A|'/></filter></entity></fetch>"),
            MultiSelectChoices = Complete(
                "<fetch><entity name='account'><filter><condition attribute='segment' operator='contain-values'><value>|</value></condition></filter></entity></fetch>")
        });
    }

    private static (FetchXmlEditorDocument Document, FetchXmlLanguageServer.Position Position) ReadDocument(string markedText)
    {
        var offset = markedText.IndexOf('|');
        var document = new FetchXmlEditorDocument(1, markedText.Remove(offset, 1));
        return (document, document.PositionAt(offset));
    }

    private sealed class MetadataProjectionHandler : HttpMessageHandler
    {
        private static readonly string ChoicesJson = JsonSerializer.Serialize(new
        {
            OptionSet = new
            {
                Options = new[]
                {
                    new { Value = 1, Label = new { UserLocalizedLabel = new { Label = "Active" } } },
                    new { Value = 2, Label = new { UserLocalizedLabel = new { Label = "Inactive" } } }
                }
            },
            GlobalOptionSet = (object?)null
        });

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string path = Uri.UnescapeDataString(request.RequestUri!.OriginalString);
            string json;
            if (path.Contains("EntityDefinitions?$select=", StringComparison.Ordinal))
                json = CatalogJson(path.Contains(",DisplayName", StringComparison.Ordinal));
            else if (path.Contains("EntityDefinitions(LogicalName=", StringComparison.Ordinal))
            {
                string table = path.Contains("LogicalName='contact'", StringComparison.Ordinal) ? "contact" :
                    path.Contains("LogicalName='tag'", StringComparison.Ordinal) ? "tag" : "account";
                json = TableJson(table, includeExplorerFields: path.Contains("Keys($select=", StringComparison.Ordinal));
            }
            else if (path.Contains("StatusAttributeMetadata", StringComparison.Ordinal) ||
                path.Contains("MultiSelectPicklistAttributeMetadata", StringComparison.Ordinal))
                json = ChoicesJson;
            else
                throw new InvalidOperationException($"Unexpected metadata request '{path}'.");

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }

        private static string CatalogJson(bool includeDisplayNames)
        {
            var tables = new List<Dictionary<string, object?>>();
            foreach (string table in new[] { "account", "contact", "tag" })
            {
                var item = new Dictionary<string, object?>
                {
                    ["LogicalName"] = table,
                    ["TableType"] = "Standard",
                    ["IsActivity"] = false,
                    ["EntitySetName"] = table + "s",
                    ["DataProviderId"] = null
                };
                if (includeDisplayNames)
                    item["DisplayName"] = Label(char.ToUpperInvariant(table[0]) + table[1..]);
                tables.Add(item);
            }
            return JsonSerializer.Serialize(new { value = tables });
        }

        private static string TableJson(string table, bool includeExplorerFields)
        {
            string[] names = table switch
            {
                "account" => ["accountid", "name", "createdon", "statuscode", "segment", "primarycontactid"],
                "contact" => ["contactid", "fullname", "parentcustomerid"],
                _ => ["tagid", "name"]
            };
            string primaryId = table + "id";
            var attributes = names.Select(name => Attribute(name, includeExplorerFields)).ToArray();
            var metadata = new Dictionary<string, object?>
            {
                ["DisplayName"] = Label(char.ToUpperInvariant(table[0]) + table[1..]),
                ["TableType"] = "Standard",
                ["Description"] = Label($"Synthetic {table} table."),
                ["PrimaryIdAttribute"] = primaryId,
                ["Attributes"] = attributes,
                ["ManyToOneRelationships"] = table switch
                {
                    "account" => new object[]
                    {
                        Relationship("account_primary_contact", "contact", "contactid", "account", "primarycontactid",
                            includeExplorerFields)
                    },
                    "contact" => new object[]
                    {
                        Relationship("contact_parent_account", "account", "accountid", "contact", "parentcustomerid",
                            includeExplorerFields)
                    },
                    _ => Array.Empty<object>()
                },
                ["OneToManyRelationships"] = table == "account"
                    ? new object[]
                    {
                        Relationship("contact_parent_account", "account", "accountid", "contact", "parentcustomerid",
                            includeExplorerFields)
                    }
                    : Array.Empty<object>(),
                ["ManyToManyRelationships"] = table == "account"
                    ? new object[] { ManyToMany(includeExplorerFields) }
                    : Array.Empty<object>()
            };
            if (includeExplorerFields)
            {
                metadata["EntitySetName"] = table + "s";
                metadata["Keys"] = new[]
                {
                    new
                    {
                        LogicalName = "alternatekey",
                        SchemaName = "AlternateKey",
                        DisplayName = Label("Alternate Key"),
                        EntityLogicalName = table,
                        KeyAttributes = new[] { names[1] }
                    }
                };
            }
            return JsonSerializer.Serialize(metadata);
        }

        private static Dictionary<string, object?> Attribute(string name, bool includeExplorerFields)
        {
            string type = name switch
            {
                "accountid" or "contactid" or "tagid" => "Uniqueidentifier",
                "createdon" => "DateTime",
                "statuscode" => "Status",
                "segment" => "MultiSelectPicklist",
                "primarycontactid" or "parentcustomerid" => "Lookup",
                _ => "String"
            };
            var attribute = new Dictionary<string, object?>
            {
                ["LogicalName"] = name,
                ["AttributeType"] = type,
                ["AttributeTypeName"] = new { Value = type + "Type" },
                ["DisplayName"] = Label(name switch
                {
                    "accountid" => "Account ID",
                    "contactid" => "Contact ID",
                    "tagid" => "Tag ID",
                    "createdon" => "Created On",
                    "statuscode" => "Status",
                    "segment" => "Segment",
                    "primarycontactid" => "Primary Contact",
                    "parentcustomerid" => "Parent Customer",
                    "fullname" => "Full Name",
                    _ => "Name"
                }),
                ["Description"] = Label($"Synthetic {name}."),
                ["AttributeOf"] = null
            };
            if (includeExplorerFields)
            {
                attribute["SchemaName"] = name;
                attribute["IsPrimaryId"] = name is "accountid" or "contactid" or "tagid";
                attribute["IsPrimaryName"] = name is "name" or "fullname";
                attribute["IsCustomAttribute"] = true;
                attribute["ModifiedOn"] = DateTime.UnixEpoch;
            }
            return attribute;
        }

        private static Dictionary<string, object?> Relationship(string schemaName, string referencedEntity,
            string referencedAttribute, string referencingEntity, string referencingAttribute, bool includeNavigation)
        {
            var relationship = new Dictionary<string, object?>
            {
                ["SchemaName"] = schemaName,
                ["ReferencedEntity"] = referencedEntity,
                ["ReferencedAttribute"] = referencedAttribute,
                ["ReferencingEntity"] = referencingEntity,
                ["ReferencingAttribute"] = referencingAttribute
            };
            if (includeNavigation)
            {
                relationship["ReferencedEntityNavigationPropertyName"] = referencingAttribute + "_navigation";
                relationship["ReferencingEntityNavigationPropertyName"] = schemaName;
            }
            return relationship;
        }

        private static Dictionary<string, object?> ManyToMany(bool includeNavigation)
        {
            var relationship = new Dictionary<string, object?>
            {
                ["SchemaName"] = "account_tag",
                ["Entity1LogicalName"] = "account",
                ["Entity2LogicalName"] = "tag",
                ["IntersectEntityName"] = "account_tag",
                ["Entity1IntersectAttribute"] = "accountid",
                ["Entity2IntersectAttribute"] = "tagid"
            };
            if (includeNavigation)
            {
                relationship["Entity1NavigationPropertyName"] = "account_tags";
                relationship["Entity2NavigationPropertyName"] = "tag_accounts";
            }
            return relationship;
        }

        private static object Label(string value) => new { UserLocalizedLabel = new { Label = value } };
    }
}
