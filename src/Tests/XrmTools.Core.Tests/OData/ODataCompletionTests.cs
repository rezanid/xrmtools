namespace XrmTools.Core.Tests.OData;

using System.Linq;
using System.Threading;
using XrmTools.OData;
using Xunit;

public class ODataCompletionTests
{
    [Theory]
    [InlineData("GET /{{accountWithContacts.", '.', true)]
    [InlineData("GET /{{accountWithContacts.response.", '.', true)]
    [InlineData("GET /{{accountWithContacts.response.body.", '.', true)]
    [InlineData("GET /{{accountWithContacts.response.body.$.value[", '[', true)]
    [InlineData("GET /{{accountWithContacts.response.body.$.value[0].", '.', true)]
    [InlineData("X-Id: {{accountWithContacts.response.headers.", '.', true)]
    [InlineData("GET /{{accountWithContacts.response.other.", '.', false)]
    [InlineData("GET /api/data/v9.", '.', false)]
    [InlineData("# {{accountWithContacts.response.", '.', false)]
    public void SeparatorsStartFreshResponseCompletionOnlyInsideReferences(string line, char separator, bool expected)
        => Assert.Equal(expected, ODataCompletion.StartsResponseSegment(line, line.Length, separator));

    [Fact]
    public void FindsCapturedPathAndSuggestsKeysAcrossSampledArrayItems()
    {
        const string line = "GET /{{list.response.body.$.value[*].";
        Assert.True(ODataCompletion.TryGetCapturedSpan(line, line.Length, out int start, out int length, out string name, out string path));
        Assert.Equal(".", line.Substring(start, length));
        Assert.Equal("list", name);
        Assert.Equal("$.value[*]", path);
        using var capture = new ODataCapturedResponse { Body = "{\"value\":[{\"accountid\":1,\"nested\":[1,2]},{\"@odata.etag\":\"tag\"}]}" };
        Assert.Equal(new ODataResponseCompletion[] { new("['@odata.etag']", "String"), new(".accountid", "Number"), new(".nested", "Array") },
            capture.GetBodyCompletion(path, TestContext.Current.CancellationToken));
        Assert.Equal(new ODataResponseCompletion[] { new("[0]", "Object"), new("[1]", "Object"), new("[*]", "All array items") },
            capture.GetBodyCompletion("$.value", TestContext.Current.CancellationToken));
        Assert.Equal(new ODataResponseCompletion[] { new("[0]", "Number"), new("[1]", "Number"), new("[*]", "All array items") },
            capture.GetBodyCompletion("$.value[0].nested", TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("GET /{{|}}", "", "")]
    [InlineData("GET /{{  acc|ountId}}", "", "accountId")]
    [InlineData("X-ID: {{list.res|ponse.body.$}}", "list.", "response")]
    [InlineData("X-ID: {{list.response.body.|}}", "list.response.body.", "")]
    public void ReplacesOnlyTheCurrentSegment(string markedLine, string expectedQualifier, string expectedText)
    {
        int caret = markedLine.IndexOf('|');
        string line = markedLine.Remove(caret, 1);
        Assert.True(ODataCompletion.TryGetSpan(line, caret, out int start, out int length, out var qualifier));
        Assert.Equal(expectedQualifier, qualifier);
        Assert.Equal(expectedText, line.Substring(start, length));
    }

    [Theory]
    [InlineData("# Use {{")]
    [InlineData("GET /{{name}}")]
    [InlineData("GET /{{list.response.body.$.value")]
    public void DoesNotCompleteOutsideSupportedPlaceholderPositions(string line)
        => Assert.False(ODataCompletion.TryGetSpan(line, line.Length, out _, out _, out _));

    [Theory]
    [InlineData("", "accountId,$guid,list")]
    [InlineData("list.", "response")]
    [InlineData("list.response.", "body,headers")]
    [InlineData("list.response.body.", "$")]
    [InlineData("List.", "")]
    public void OffersDocumentSymbolsAndResponseSyntax(string qualifier, string expected)
    {
        var document = ODataDocument.Parse("@accountId = example\n# @name list\nGET /accounts");
        Assert.Equal(expected, string.Join(",", ODataCompletion.GetItems(document, qualifier).Select(item => item.Text)));
    }

    [Fact]
    public void OffersEnvironmentVariablesInTheirOwnCategoryAndShowsDocumentOverridesOnce()
    {
        var document = ODataDocument.Parse("@account1 = local\nGET /accounts");
        document.SetEnvironmentVariables(new System.Collections.Generic.Dictionary<string, string>
        {
            ["account1"] = "environment",
            ["region"] = "West"
        });

        var items = ODataCompletion.GetItems(document, "").ToArray();
        Assert.Single(items.Where(item => item.Text == "account1"));
        Assert.Contains(items, item => item.Text == "account1" && item.Kind == ODataCompletionKind.DocumentVariable);
        Assert.Contains(items, item => item.Text == "region" && item.Kind == ODataCompletionKind.EnvironmentVariable);
    }
}
