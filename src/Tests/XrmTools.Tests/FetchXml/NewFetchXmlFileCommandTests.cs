namespace XrmTools.Tests.FetchXml;

using System;
using System.IO;
using XrmTools.Commands;
using Xunit;

public sealed class NewFetchXmlFileCommandTests
{
    [Fact]
    public void NumberingUsesExactNamesInTheDestinationDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "xrmtools-fetch-" + Guid.NewGuid().ToString("N"));
        var folder = Directory.CreateDirectory(Path.Combine(root, "Queries")).FullName;
        try
        {
            File.WriteAllText(Path.Combine(root, "Fetch2.fetch"), "");
            File.WriteAllText(Path.Combine(folder, "FETCH1.FETCH"), "");
            File.WriteAllText(Path.Combine(folder, "LocalFetch2.fetch"), "");

            Assert.Equal("Fetch2.fetch", NewFetchXmlFileCommand.GenerateUniqueFilename(folder));
            Assert.Equal("Fetch1.fetch", NewFetchXmlFileCommand.GenerateUniqueFilename(root));

            Directory.CreateDirectory(Path.Combine(folder, "Fetch2.fetch"));
            Assert.Equal("Fetch3.fetch", NewFetchXmlFileCommand.GenerateUniqueFilename(folder));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
