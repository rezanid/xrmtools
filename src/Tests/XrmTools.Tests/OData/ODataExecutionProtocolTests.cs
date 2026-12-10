namespace XrmTools.Tests.OData;

using System.Text.Json;
using XrmTools.OData;
using Xunit;

public sealed class ODataExecutionProtocolTests
{
    [Fact]
    public void ReadsExecutionProgressWithCaseSensitiveJsonMatching()
    {
        const string json = """
            {"revision":9,"running":true,"rows":[
                {"id":1,"state":"Succeeded","elapsedMilliseconds":24.5,"bodyAvailable":true,"status":"200 OK","statusCode":200}
            ]}
            """;

        var progress = Assert.IsType<ODataRunProgress>(JsonSerializer.Deserialize<ODataRunProgress>(json));
        Assert.True(progress.Running);
        Assert.Equal(9L, progress.Revision);
        Assert.Equal(new ODataRunRow(1, "Succeeded", null, 24.5, true, "200 OK", 200), Assert.Single(progress.Rows));
    }

    [Fact]
    public void ReadsResponseDetailsAndAssertionsWithCaseSensitiveJsonMatching()
    {
        const string json = """
            {"status":"200 OK","headers":"","body":"{}","request":"GET accounts?$select=name","raw":"",
             "statusCode":200,"elapsedMilliseconds":25,"contentByteLength":2,"mediaType":"application/json",
             "isJson":true,"truncated":false,"assertionResultsEvicted":false,
             "assertions":[{"line":3,"passed":true,"selector":"status","operator":"==","errorKind":0,"expectedErrorKind":0}]}
            """;

        var response = Assert.IsType<ODataRunResponse>(JsonSerializer.Deserialize<ODataRunResponse>(json));
        Assert.Equal("GET accounts?$select=name", response.Request);
        Assert.Equal("{}", response.Body);
        Assert.Equal(200, response.StatusCode);
        Assert.True(response.IsJson);
        var assertion = Assert.Single(response.Assertions);
        Assert.True(assertion.Passed);
        Assert.Equal(3, assertion.Line);
        Assert.Equal("status", assertion.Selector);
        Assert.Equal("==", assertion.Operator);
    }
}
