using System.Net;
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
                    new(ExplorerRelationKind.OneToMany, "account_parent_contact", "account", "accountid", "contact", "parentcustomerid", null),
                    new(ExplorerRelationKind.ManyToOne, "account_primary_contact", "contact", "contactid", "account", "primarycontactid", null),
                    new(ExplorerRelationKind.ManyToMany, "account_contact_junction", "account", null, "contact", null, "junction",
                        Entity1IntersectAttribute: "accountref", Entity2IntersectAttribute: "contactref"),
                    new(ExplorerRelationKind.ManyToOne, "account_parent", "account", "accountid", "account", "parentaccountid", null),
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

    internal static ExplorerTableMetadata? Metadata(string name) => name switch
    {
        "account" => new([Column("name", "StringType"), Column("createdon", "DateTimeType"),
            Column("primarycontactid", "LookupType"), Column("segment", "MultiSelectPicklistType"), Column("statuscode", "StatusType")],
            [new(ExplorerRelationKind.ManyToOne, "account_primary_contact", "contact", "contactid", "account",
                "primarycontactid", null)], [], DisplayName: "Account", TableType: "Standard", PrimaryIdAttribute: "accountid"),
        "contact" => new([Column("contactid", "UniqueidentifierType"), Column("fullname", "StringType")], [], [],
            DisplayName: "Contact", TableType: "Standard", PrimaryIdAttribute: "contactid"),
        _ => null
    };

    private static ExplorerColumn Column(string name, string type) =>
        new(name, null, name, "", type, null, null, null, null);

    private static (FetchXmlEditorDocument Document, FetchXmlLanguageServer.Position Position) ReadDocument(string markedText)
    {
        var offset = markedText.IndexOf('|');
        var document = new FetchXmlEditorDocument(1, markedText.Remove(offset, 1));
        return (document, document.PositionAt(offset));
    }
}
