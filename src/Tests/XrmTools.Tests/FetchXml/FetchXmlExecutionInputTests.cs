namespace XrmTools.Tests.FetchXml;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using XrmTools.FetchXml;
using Xunit;

public class FetchXmlExecutionInputTests
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("<other/>")]
    [InlineData("<fetch/>")]
    [InlineData("<fetch><entity/></fetch>")]
    public async Task RejectsMissingQueryOrEntity(string text)
    {
        await Assert.ThrowsAsync<FormatException>(() => FetchXmlExecutionInput.ParseAsync(text, CancellationToken.None));
    }

    [Fact]
    public async Task CapturesEntityAndXmlFromTheSameInput()
    {
        var first = await FetchXmlExecutionInput.ParseAsync("<fetch><entity name='account'/></fetch>", CancellationToken.None);
        var second = await FetchXmlExecutionInput.ParseAsync("<fetch><entity name='contact'/></fetch>", CancellationToken.None);
        Assert.Equal("account", first.EntityName);
        Assert.Equal("contact", second.EntityName);
        Assert.Contains("contact", second.Xml);
        Assert.DoesNotContain("account", second.Xml);
    }

    [Fact]
    public async Task ResolvesEntityParameterDefault()
    {
        var result = await FetchXmlExecutionInput.ParseAsync("<fetch><entity name='{{entity:account}}'/></fetch>", CancellationToken.None);
        Assert.Equal("account", result.EntityName);
        Assert.DoesNotContain("{{", result.Xml);
    }

    [Fact]
    public async Task AppliesPromptValuesToTheCapturedQuery()
    {
        const string text = """
            <fetch>
              <entity name='{{table:account}}'>
                <filter>
                  <condition attribute='name' operator='eq' value="{{name:Sample}}" />
                  <condition attribute='name' operator='ne' value='{{name:Another default}}' />
                </filter>
                <param name='extra' />
              </entity>
            </fetch>
            """;
        const string name = "North & <West> \"Sales\" 'Team'";
        var result = await FetchXmlExecutionInput.ParseAsync(text, CancellationToken.None, (parameters, _) =>
        {
            Assert.Equal(4, parameters.Count);
            Assert.Contains(parameters, p => p.Name == "table" && p.DefaultValue == "account");
            Assert.Contains(parameters, p => p.Name == "extra" && p.IsElementParameter);
            return Task.FromResult<IReadOnlyDictionary<(string, bool), string>>(new Dictionary<(string, bool), string>
            {
                [("table", false)] = "contact",
                [("name", false)] = name,
                [("extra", true)] = "<attribute name='fullname'/>",
            });
        });

        Assert.Equal("contact", result.EntityName);
        var entity = XElement.Parse(result.Xml).Element("entity");
        Assert.Equal("contact", (string)entity.Attribute("name"));
        Assert.Equal("fullname", (string)entity.Element("attribute").Attribute("name"));
        Assert.All(entity.Element("filter").Elements("condition"),
            condition => Assert.Equal(name, (string)condition.Attribute("value")));
    }

    [Fact]
    public async Task CancelingThePromptStopsExecutionPreparation()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FetchXmlExecutionInput.ParseAsync(
            "<fetch><entity name='{{table:account}}'/></fetch>", CancellationToken.None,
            (_, _) => Task.FromResult<IReadOnlyDictionary<(string, bool), string>>(null)));
    }

    [Fact]
    public async Task SkipsThePromptForQueriesWithoutParameters()
    {
        var result = await FetchXmlExecutionInput.ParseAsync("<fetch><entity name='account'/></fetch>",
            CancellationToken.None, (_, _) => throw new InvalidOperationException("Unexpected prompt."));
        Assert.Equal("account", result.EntityName);
    }

    [Fact]
    public async Task RejectsMalformedXmlBeforeSendingTheQuery()
    {
        await Assert.ThrowsAsync<XmlException>(() => FetchXmlExecutionInput.ParseAsync(
            "<fetch><entity name='account'></fetch>", CancellationToken.None));
    }

    [Fact]
    public async Task HonorsCancellationBeforeParsing()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            FetchXmlExecutionInput.ParseAsync("<fetch><entity name='account'/></fetch>", cts.Token));
    }

    [Theory]
    [InlineData("<fetch><entity name='account'/></fetch>")]
    [InlineData("<?xml version='1.0'?>\n<!-- <fetch>example</fetch> -->\n<fetch><entity name='account'/></fetch>")]
    [InlineData("<!-- <fetch>example</fetch> -->\n<fetch><entity name='account'/></fetch>")]
    [InlineData("\n  <fetch>\n<entity name='account'/>\n</fetch>")]
    public void ActionTargetsRootAndIgnoresCommentExamples(string text)
    {
        Assert.Equal(text.LastIndexOf("<fetch>", StringComparison.Ordinal), FetchXmlExecutionInput.FindActionPosition(text));
    }

    [Theory]
    [InlineData("")]
    [InlineData("<!-- <fetch/> -->")]
    [InlineData("<other><fetch/></other>")]
    public void DoesNotAddAnActionWithoutFetchRoot(string text) =>
        Assert.Null(FetchXmlExecutionInput.FindActionPosition(text));
}
