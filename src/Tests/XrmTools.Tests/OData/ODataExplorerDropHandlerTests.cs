namespace XrmTools.Tests.OData;

using Microsoft.VisualStudio.Text;
using Moq;
using XrmTools.OData;
using Xunit;

public sealed class ODataExplorerDropHandlerTests
{
    [Theory]
    [InlineData("?$select=name")]
    [InlineData("")]
    public void ReadsLanguageServerEditWithCaseSensitiveJsonMatching(string text)
    {
        string json = "{\"offset\":8,\"text\":\"" + text + "\",\"label\":\"name\"}";
        var edit = System.Text.Json.JsonSerializer.Deserialize<ODataExplorerDropEdit>(json);

        Assert.Equal(new ODataExplorerDropEdit(8, text, "name"), edit);
    }

    [Fact]
    public void MapsAnExpansionAtTheEndOfAMultilineRequest()
    {
        const string firstLine = "GET /accounts\r\n";
        const string continuation = "    ?$select=name";
        const string source = firstLine + continuation;
        var snapshot = new Mock<ITextSnapshot>();
        snapshot.SetupGet(value => value.Length).Returns(source.Length);
        var line = new Mock<ITextSnapshotLine>();
        line.SetupGet(value => value.Start).Returns(new SnapshotPoint(snapshot.Object, firstLine.Length));
        line.SetupGet(value => value.Length).Returns(continuation.Length);
        snapshot.Setup(value => value.GetLineFromLineNumber(1)).Returns(line.Object);

        SnapshotPoint? insertionPoint = null;
        ODataDocument.Parse(source, requestTarget: (_, _, target, parts) =>
        {
            insertionPoint = ODataExplorerDropHandlerProvider.MapTargetOffset(snapshot.Object, parts, target.Length);
        });

        Assert.Equal(source.Length, insertionPoint?.Position);
    }
}
