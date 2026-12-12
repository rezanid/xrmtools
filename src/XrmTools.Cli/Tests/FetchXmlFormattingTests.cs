using XrmTools.Cli.FetchXml;
using static XrmTools.Cli.FetchXml.FetchXmlLanguageServer;

namespace XrmTools.Cli.Tests;

public sealed class FetchXmlFormattingTests
{
    [Theory]
    [InlineData("\r\n", true, "  ")]
    [InlineData("\n", false, "\t")]
    public void IndentsStructureAndPreservesSourceContent(string newline, bool spaces, string indent)
    {
        const string declaration = "<?xml version='1.0'?>";
        const string comment = "<!-- fx.name: MyQuery -->";
        const string parameter = "<param name='fragment'> <filter><condition /></filter> </param>";
        const string value = "<value>  A &amp; B  </value>";
        const string preserve = "<filter xml:space='preserve'> <filter><condition /></filter> </filter>";
        const string mixed = "<filter>\u00a0<condition /></filter>";
        var source = declaration + newline +
            comment + "<fetch>" + parameter + "<entity name='account'><filter><condition operator='in' attribute='name'>" +
            value + "</condition></filter>" + preserve + mixed + "</entity></fetch>" + newline;
        var expected = string.Join(newline, declaration, comment, "<fetch>",
            indent + parameter, indent + "<entity name='account'>", indent + indent + "<filter>",
            indent + indent + indent + "<condition operator='in' attribute='name'>",
            indent + indent + indent + indent + value,
            indent + indent + indent + "</condition>", indent + indent + "</filter>",
            indent + indent + preserve, indent + indent + mixed, indent + "</entity>", "</fetch>", "");
        var options = new FormattingOptions(2, spaces);
        Assert.Equal(expected, ApplyEdits(source, options));
        Assert.Empty(new FetchXmlEditorDocument(1, expected).Format(options, null, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void FormatsSelectedLinesWithoutChangingTheRestOfTheDocument()
    {
        const string source = "<fetch>\n   <entity name='account'>\n<attribute name='name'/><attribute name='number'/>\n</entity></fetch>";
        const string expected = "<fetch>\n   <entity name='account'>\n    <attribute name='name'/>\n    <attribute name='number'/>\n</entity></fetch>";
        var selection = new FetchXmlLanguageServer.Range(new(2, 0), new(3, 0));
        Assert.Equal(expected, ApplyEdits(source, new(2, true), selection));
    }

    [Fact]
    public void LeavesMalformedXmlAlone()
    {
        var document = new FetchXmlEditorDocument(1, "<fetch><entity name='account'></fetch>");
        Assert.Empty(document.Format(new(4, true), null, TestContext.Current.CancellationToken));
    }

    private static string ApplyEdits(string source, FormattingOptions options, FetchXmlLanguageServer.Range? range = null)
    {
        var document = new FetchXmlEditorDocument(1, source);
        var edits = document.Format(options, range, TestContext.Current.CancellationToken);
        var offsets = new List<int> { 0 };
        for (var index = 0; index < source.Length; index++)
        {
            if (source[index] == '\n')
                offsets.Add(index + 1);
        }
        foreach (var edit in edits.Reverse())
        {
            var start = Offset(edit.Range.Start);
            source = source[..start] + edit.NewText + source[Offset(edit.Range.End)..];
        }
        return source;

        int Offset(Position position) => offsets[position.Line] + position.Character;
    }
}
