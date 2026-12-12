namespace XrmTools.Tests.FetchXml;

using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using XrmTools.FetchXml;
using Xunit;

public class FetchXmlResultExportTests
{
    [Fact]
    public void CsvQuotesCellsAndUsesTheCapturedOrderAndLabels()
    {
        var result = FetchXmlResultSet.Create(JArray.Parse("""
            [
              { "name": "Acme,\"International\"\r\nEurope", "statuscode": 1,
                "statuscode@OData.Community.Display.V1.FormattedValue": "Active" },
              { "name": "Other", "statuscode": null }
            ]
            """));
        var export = new FetchXmlResultExport(result.Columns.Reverse().ToArray(), result.Rows.Reverse().ToArray());

        Assert.Equal("statuscode,name\r\n,Other\r\nActive,\"Acme,\"\"International\"\"\r\nEurope\"\r\n",
            export.GetText(FetchXmlExportFormat.Csv));
    }

    [Fact]
    public void JsonPreservesRawTypesAndOmitsDataverseAnnotations()
    {
        var result = FetchXmlResultSet.Create(JArray.Parse("""
            [
              { "statuscode": 1, "enabled": true, "statuscode@OData.Community.Display.V1.FormattedValue": "Active" },
              { "enabled": false }
            ]
            """));
        var export = new FetchXmlResultExport(result.Columns, result.Rows);
        var objects = JArray.Parse(export.GetText(FetchXmlExportFormat.Json));

        Assert.Equal(new[] { "statuscode", "enabled" }, ((JObject)objects[0]).Properties().Select(p => p.Name));
        Assert.Equal(JTokenType.Integer, objects[0]["statuscode"].Type);
        Assert.Equal(1, (int)objects[0]["statuscode"]);
        Assert.True((bool)objects[0]["enabled"]);
        Assert.Equal(JTokenType.Null, objects[1]["statuscode"].Type);
    }

    [Fact]
    public void MarkdownEscapesTableSyntaxAndKeepsMultilineCellsOnOneRow()
    {
        var result = FetchXmlResultSet.Create(JArray.Parse("""
            [{ "a|b": "a|b\r\n<script>& `test` \\" }]
            """));
        var export = new FetchXmlResultExport(result.Columns, result.Rows);
        var lines = export.GetText(FetchXmlExportFormat.Markdown).Split([Environment.NewLine], StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(new[] { "| a\\|b |", "| --- |", "| a\\|b<br>&lt;script&gt;&amp; \\`test\\` \\\\ |" }, lines);
    }

    [Fact]
    public void SaveReplacesExistingFileAndKeepsUnicodeCsvReadable()
    {
        var result = FetchXmlResultSet.Create(JArray.Parse("""[{ "city": "Liège" }]"""));
        var export = new FetchXmlResultExport(result.Columns, result.Rows);
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "existing");
            export.Save(path, FetchXmlExportFormat.Csv);
            Assert.Equal("city\r\nLiège\r\n", File.ReadAllText(path));
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, File.ReadAllBytes(path).Take(3));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
