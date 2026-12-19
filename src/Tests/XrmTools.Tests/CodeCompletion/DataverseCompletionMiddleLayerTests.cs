#nullable enable
namespace XrmTools.Tests.CodeCompletion;

using System;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Xunit;
using XrmTools.CodeCompletion;
using XrmTools.FetchXml;
using XrmTools.OData;
using XrmTools.Sql;

public sealed class DataverseCompletionMiddleLayerTests
{
    [Fact]
    public void AllQueryLanguageClientsUseTheSameCompletionMiddleLayer()
    {
        Assert.Same(DataverseCompletionMiddleLayer.Instance, new ODataLanguageClient().MiddleLayer);
        Assert.Same(DataverseCompletionMiddleLayer.Instance, new FetchXmlLanguageClient().MiddleLayer);
        Assert.Same(DataverseCompletionMiddleLayer.Instance, new SqlLanguageClient().MiddleLayer);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplacesNativeTableKindsAndPreservesOtherKinds(bool useCompletionList)
    {
        var items = JArray.Parse("""
            [
              {"kind":7,"data":{"xrmtoolsSymbol":"table"}},
              {"kind":10,"data":{"xrmtoolsSymbol":"text"}},
              {"kind":10,"data":{"xrmtoolsSymbol":"lookup"}},
              {"kind":10,"data":{"xrmtoolsSymbol":"futureType"}},
              {"kind":14},
              {"kind":18,"data":{"xrmtoolsSymbol":"navigation"}},
              {"kind":7,"data":{"xrmtoolsSymbol":"standardTable"}},
              {"kind":12,"data":{"xrmtoolsSymbol":"activityTable"}},
              {"kind":7,"data":{"xrmtoolsSymbol":"elasticTable"}},
              {"kind":12,"data":{"xrmtoolsSymbol":"virtualTable"}},
              {"kind":12,"data":{"xrmtoolsSymbol":"number"}},
              {"kind":7}
            ]
            """);
        JToken response = useCompletionList ? new JObject { ["isIncomplete"] = true, ["items"] = items } : items;
        var layer = DataverseCompletionMiddleLayer.Instance;

        var result = await layer.HandleRequestAsync("textDocument/completion", new JObject(), _ => Task.FromResult<JToken?>(response));

        Assert.Same(response, result);
        AssertIcon(items[0], 3032, "Dataverse table");
        AssertIcon(items[1], 2985, "Dataverse text");
        AssertIcon(items[2], 1724, "Dataverse lookup");
        Assert.Null(items[3]["_vs_icon"]);
        Assert.Null(items[4]["_vs_icon"]);
        AssertIcon(items[5], 1724, "Dataverse navigation");
        AssertIcon(items[6], 3032, "Dataverse standardTable");
        AssertIcon(items[7], 1157, "Dataverse activityTable");
        AssertIcon(items[8], 1060, "Dataverse elasticTable");
        AssertIcon(items[9], 887, "Dataverse virtualTable");
        foreach (var index in new[] { 0, 6, 7, 8, 9 })
            Assert.Null(items[index]["kind"]);
        Assert.Equal(10, items[2].Value<int>("kind"));
        Assert.Equal(12, items[10].Value<int>("kind"));
        Assert.Equal(7, items[11].Value<int>("kind"));
    }

    private static void AssertIcon(JToken item, int id, string automationName)
    {
        var icon = Assert.IsType<JObject>(item["_vs_icon"]);
        var imageId = Assert.IsType<JObject>(icon["ImageId"]);
        Assert.Equal(new Guid("ae27a6b0-e345-4288-96df-5eaf394ee369"), imageId.Value<Guid>("Guid"));
        Assert.Equal(id, imageId.Value<int>("Id"));
        Assert.Equal(automationName, icon.Value<string>("AutomationName"));
    }
}
