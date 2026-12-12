using XrmTools.Cli.FetchXml;

namespace XrmTools.Cli.Tests;

public sealed class FetchXmlDocumentTests
{
    [Theory]
    [InlineData("<fetch><entity name='account' /></fetch>")]
    [InlineData("<?xml version='1.0'?>\r\n<!-- 🌐 -->\r\n<fetch><entity name='account' /></fetch>")]
    [InlineData("<fetch><entity name='account'><order alias='month' /><filter /><filter /></entity></fetch>")]
    [InlineData("<fetch xmlns:xsi='http://www.w3.org/2001/XMLSchema-instance' xsi:noNamespaceSchemaLocation='legacy.xsd'><entity name='account' /></fetch>")]
    [InlineData("<fetch><entity name='account'><filter><link-entity name='contact' link-type='any'><link-entity name='systemuser' link-type='inner' /></link-entity></filter></entity></fetch>")]
    [InlineData("<fetch><entity name='account'><filter><link-entity name='contact' link-type='not any' /></filter></entity></fetch>")]
    [InlineData("<fetch><entity name='account'><param name='filterXml'><filter /></param></entity></fetch>")]
    [InlineData("<fetch><param name='queryEntity'><entity name='account' /></param></fetch>")]
    public void PreservesValidQueryWithoutRequiringMetadata(string xml)
    {
        var document = FetchXmlDocument.Parse(xml);

        Assert.Equal(xml, document.Root.ToFullString());
        Assert.Empty(document.Diagnostics);
    }

    [Theory]
    [InlineData("<fetch><entity name='account")]
    [InlineData("<fetch><entity name='account'><filter></entity></fetch>")]
    [InlineData("<fetch><entity name='account'/></fetch><fetch/>")]
    public void IncompleteOrMalformedXmlPreservesSourceAndReportsXmlDiagnostics(string xml)
    {
        var document = FetchXmlDocument.Parse(xml);

        Assert.Equal(xml, document.Root.ToFullString());
        Assert.NotEmpty(document.Diagnostics);
        Assert.All(document.Diagnostics, diagnostic =>
        {
            Assert.StartsWith("XML:", diagnostic.Code);
            Assert.InRange(diagnostic.Start, 0, xml.Length);
            Assert.InRange(diagnostic.Length, 0, xml.Length - diagnostic.Start);
        });
    }

    [Theory]
    [InlineData("<entity name='account' />", "FX001", "entity")]
    [InlineData("<fetch />", "FX002", "fetch")]
    [InlineData("<fetch><entity name='account'/><entity name='contact'/></fetch>", "FX002", "fetch")]
    [InlineData("<fetch><entity /></fetch>", "FX008", "entity")]
    [InlineData("<fetch><entity name='account'><order /></entity></fetch>", "FX003", "order")]
    [InlineData("<fetch><entity name='account'><value>1</value></entity></fetch>", "FX004", "value")]
    [InlineData("<fetch><!-- 🌐 --><entity name='account'><value>1</value></entity></fetch>", "FX004", "value")]
    [InlineData("<fetch><entity name='account'><link-entity name='contact' link-type='any'/></entity></fetch>", "FX005", "'any'")]
    [InlineData("<fetch><entity name='account'><filter><link-entity name='contact'/></filter></entity></fetch>", "FX005", "link-entity")]
    [InlineData("<fetch><entity name='account'><filter><link-entity name='contact' link-type='inner'/></filter></entity></fetch>", "FX005", "'inner'")]
    public void ReportsGrammarDiagnosticAtTheOffendingSource(string xml, string code, string fragment)
    {
        var diagnostic = Assert.Single(FetchXmlDocument.Parse(xml).Diagnostics);

        Assert.Equal(code, diagnostic.Code);
        Assert.Equal(fragment, xml.Substring(diagnostic.Start, diagnostic.Length));
    }

    [Theory]
    [InlineData("<fetch top='lalala'><entity name='account'/></fetch>", "'lalala'", "positive integer")]
    [InlineData("<fetch top='0'><entity name='account'/></fetch>", "'0'", "positive integer")]
    [InlineData("<fetch count='1.5'><entity name='account'/></fetch>", "'1.5'", "positive integer")]
    [InlineData("<fetch page='-1'><entity name='account'/></fetch>", "'-1'", "positive integer")]
    [InlineData("<fetch aggregatelimit='2147483648'><entity name='account'/></fetch>", "'2147483648'", "positive integer")]
    [InlineData("<fetch top=''><entity name='account'/></fetch>", "''", "positive integer")]
    [InlineData("<fetch distinct='yes'><entity name='account'/></fetch>", "'yes'", "Boolean")]
    [InlineData("<fetch><entity name='account'><filter type='xor'/></entity></fetch>", "'xor'", "and, or")]
    public void ReportsInvalidAttributeLiterals(string xml, string fragment, string expected)
    {
        var diagnostic = Assert.Single(FetchXmlDocument.Parse(xml).Diagnostics);
        Assert.Equal("FX009", diagnostic.Code);
        Assert.Equal(fragment, xml.Substring(diagnostic.Start, diagnostic.Length));
        Assert.Contains(expected, diagnostic.Message);
    }

    [Theory]
    [InlineData("<fetch top='25' distinct='1'><entity name='account'/></fetch>")]
    [InlineData("<fetch count=' 20 ' page='2' datasource='retained'><entity name='account'/></fetch>")]
    [InlineData("<fetch top='{{limit:10}}'><entity name='account'/></fetch>")]
    [InlineData("<fetch><entity name='account'><filter type='or' isquickfindfields='0'/></entity></fetch>")]
    public void AcceptsTypedLiteralsAndParameters(string xml) => Assert.Empty(FetchXmlDocument.Parse(xml).Diagnostics);

    [Theory]
    [InlineData("<condition attribute='name' operator='eq' value='' />")]
    [InlineData("<condition attribute='name' operator='eq' value='Tom &amp; Ada' />")]
    [InlineData("<condition attribute='createdby' operator='ne' valueof='account.createdby' />")]
    [InlineData("<condition attribute='accountid' alias='probe_parent' operator='not-null' />")]
    [InlineData("<condition attribute='name' operator='null' />")]
    [InlineData("<condition attribute='accountid' operator='not-in'><value>de6ff805-03db-4330-b5ba-1a25bdbf77f7</value><value>c235c8f4-4f90-427c-a120-050c6b75f0b4</value></condition>")]
    [InlineData("<condition attribute='createdon' operator='in-fiscal-period-and-year'><value>1</value><value>2026</value></condition>")]
    [InlineData("<condition attribute='name' operator='{{op:eq}}' value='Ada' />")]
    [InlineData("<condition attribute='name' operator='in'><param name='values'><value>Ada</value></param></condition>")]
    public void SupportsObservedAndDocumentedOperandForms(string condition)
    {
        Assert.Empty(ParseCondition(condition).Diagnostics);
    }

    [Theory]
    [InlineData("<condition alias='probe_id' operator='null' />", "FX008")]
    [InlineData("<condition attribute='name' />", "FX008")]
    [InlineData("<condition attribute='name' operator='bogus' />", "FX006")]
    [InlineData("<condition attribute='name' operator='null' value='Ada' />", "FX007")]
    [InlineData("<condition attribute='name' operator='eq' />", "FX007")]
    [InlineData("<condition attribute='name' operator='eq' value='Ada' valueof='name' />", "FX007")]
    [InlineData("<condition attribute='name' operator='eq' valueof='' />", "FX007")]
    [InlineData("<condition attribute='name' operator='like' valueof='firstname' />", "FX007")]
    [InlineData("<condition attribute='name' operator='in' />", "FX007")]
    [InlineData("<condition attribute='createdon' operator='between'><value>2026-01-01</value></condition>", "FX007")]
    public void RejectsUnsupportedConditionShapes(string condition, string code)
    {
        Assert.Equal(code, Assert.Single(ParseCondition(condition).Diagnostics).Code);
    }

    private static FetchXmlDocument ParseCondition(string condition) =>
        FetchXmlDocument.Parse($"<fetch><entity name='account'><filter>{condition}</filter></entity></fetch>");
}
