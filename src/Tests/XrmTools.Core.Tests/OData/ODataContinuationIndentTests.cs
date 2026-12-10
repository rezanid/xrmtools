namespace XrmTools.Core.Tests.OData;

using XrmTools.OData;
using Xunit;

public sealed class ODataContinuationIndentTests
{
    [Theory]
    [InlineData("GET /accounts\n?$select=name", "    ", "    ")]
    [InlineData("GET /accounts\n", "    ", "    ")]
    [InlineData("  GET /accounts?$filter=statecode eq 0\nand name ne null", "    ", "      ")]
    [InlineData("GET /accounts\n    ?$select=name\n&$top=1", "    ", "    ")]
    [InlineData("GET /accounts\n\t?$expand=contacts(\n$select=fullname)", "\t", "\t\t")]
    [InlineData("GET /accounts\n    ?$expand=contacts(\n        $select=fullname\n)", "    ", "    ")]
    [InlineData("GET /accounts\nAccept: application/json", "    ", null)]
    [InlineData("GET /accounts\n\n{}", "    ", null)]
    [InlineData("GET /accounts?$filter=name eq 'part\nrest'", "    ", null)]
    [InlineData("POST /accounts\n", "    ", null)]
    [InlineData("GET /accounts HTTP/1.1\n?$select=name", "    ", null)]
    [InlineData("GET /accounts\n### Next", "    ", null)]
    public void IndentsOnlyQueryContinuations(string source, string unit, string? expected)
    {
        string[] lines = source.Split('\n');
        Assert.Equal(expected, ODataContinuationIndent.GetIndentation(line => lines[line], lines.Length - 1, unit));
    }
}
