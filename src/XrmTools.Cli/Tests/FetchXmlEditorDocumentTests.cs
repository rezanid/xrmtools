using XrmTools.Cli.FetchXml;
using XrmTools.FetchXml;
using static XrmTools.Cli.FetchXml.FetchXmlLanguageServer;

namespace XrmTools.Cli.Tests;

public sealed class FetchXmlEditorDocumentTests
{
    [Theory]
    [InlineData("<|", "fetch")]
    [InlineData("<fetch><en|", "entity")]
    [InlineData("<fetch>\r\n<!-- 🌐 --><en|titty/></fetch>", "entity")]
    [InlineData("<fetch><entity name='account'><li|", "link-entity")]
    [InlineData("<fetch><entity name='account'><filter><con|", "condition")]
    [InlineData("<fetch><entity na|", "name")]
    [InlineData("<fetch><entity name='account'><filter t|", "type")]
    [InlineData("<fetch><entity name='account'><filter><condition operator='eq-u|'", "eq-userid")]
    [InlineData("<fetch><entity name='account'><link-entity link-type=\"o|", "outer")]
    [InlineData("<fetch><entity name='account'><filter><link-entity link-type='not a|'", "not any")]
    public void CompleteUsesTheRecoveredTreeAndReplacesTheWholeToken(string markedText, string expected)
    {
        var (document, position) = ReadDocument(markedText);
        var result = Assert.Single(document.Complete(position), item => item.Label == expected);
        Assert.Equal(expected, result.TextEdit.NewText);
        Assert.Equal(position.Line, result.TextEdit.Range.Start.Line);
        Assert.Equal(position.Line, result.TextEdit.Range.End.Line);
        Assert.InRange(position.Character, result.TextEdit.Range.Start.Character, result.TextEdit.Range.End.Character);
        if (markedText.Contains("titty", StringComparison.Ordinal))
            Assert.Equal(position.Character + "titty".Length, result.TextEdit.Range.End.Character);
    }

    [Theory]
    [InlineData("<fetch><entity name='account' na|", "name")]
    [InlineData("<fetch><entity name='account' /><en|", "entity")]
    [InlineData("<fetch><entity name='account'><link-entity link-type='|'", "any")]
    [InlineData("<fetch><entity name='account'><filter><link-entity link-type='|'", "inner")]
    [InlineData("<fetch><entity name='ac|count'/>", null)]
    [InlineData("<fetch><!-- <en| -->", null)]
    [InlineData("<fetch><![CDATA[<en|]]>", null)]
    public void CompleteOmitsItemsFromOtherContexts(string markedText, string? excluded)
    {
        var (document, position) = ReadDocument(markedText);
        var items = document.Complete(position);
        if (excluded is null)
            Assert.Empty(items);
        else
            Assert.DoesNotContain(items, item => item.Label == excluded);
    }

    [Theory]
    [InlineData("<fetch></|", "fetch", "<fetch></fetch>")]
    [InlineData("<fetch>\r\n<entity>\r\n<filter>\r\n</|\r\n</entity>\r\n</fetch>", "filter", "<fetch>\r\n<entity>\r\n<filter>\r\n</filter>\r\n</entity>\r\n</fetch>")]
    [InlineData("<fetch><entity></en|titty>\n</fetch>", "entity", "<fetch><entity></entity>\n</fetch>")]
    [InlineData("<fetch><entity></|  ></fetch>", "entity", "<fetch><entity></entity></fetch>")]
    [InlineData("<fetch><entity /></|", "fetch", "<fetch><entity /></fetch>")]
    [InlineData("<fetch><entity></entity></|", "fetch", "<fetch><entity></entity></fetch>")]
    [InlineData("<fetch><entity><filter><filter></|</filter></entity></fetch>", "filter", "<fetch><entity><filter><filter></filter></filter></entity></fetch>")]
    public void CompleteClosesTheInnermostElementAndReplacesTheEndTagToken(
        string markedText, string expectedLabel, string expectedText)
    {
        var (document, position) = ReadDocument(markedText);
        var completion = Assert.Single(document.Complete(position));
        Assert.Equal(expectedLabel, completion.Label);
        var (start, end) = completion.TextEdit.Range;
        Assert.Equal(position.Line, start.Line);
        Assert.Equal(position.Line, end.Line);
        int caret = markedText.IndexOf('|');
        int lineStart = caret - position.Character;
        string text = markedText.Remove(caret, 1);
        Assert.Equal(expectedText, text[..(lineStart + start.Character)] + completion.TextEdit.NewText + text[(lineStart + end.Character)..]);
    }

    [Theory]
    [InlineData("</|")]
    [InlineData("<fetch></fetch></|")]
    [InlineData("<fetch><entity><filter /></enX|")]
    [InlineData("<fetch><!-- </| -->")]
    [InlineData("<fetch><![CDATA[</|]]>")]
    [InlineData("<fetch><?test </| ?>")]
    [InlineData("<fetch><entity name='account</|' /></fetch>")]
    [InlineData("<fetch><entity name='account</|")]
    [InlineData("<fetch><entity </|")]
    public void CompleteOmitsClosingTagsOutsideElementContent(string markedText)
    {
        var (document, position) = ReadDocument(markedText);
        Assert.Empty(document.Complete(position));
    }

    [Theory]
    [InlineData("<fetch><^entity|></entity></fetch>", true)]
    [InlineData("<fetch>^<en|tity></entity></fetch>", true)]
    [InlineData("<fetch><^entity>|</entity></fetch>", false)]
    [InlineData("<fetch><^entity>ddddd|</entity></fetch>", false)]
    [InlineData("<fetch><^entity name|='account'/></fetch>", false)]
    [InlineData("<fetch><entity ^na|me='account'/></fetch>", true)]
    [InlineData("<fetch><entity ^name='ac|count'/></fetch>", false)]
    [InlineData("<fetch><entity name=^'ac|count'/></fetch>", true)]
    [InlineData("<fetch><entity name='^account'|/></fetch>", false)]
    [InlineData("<fetch><^entity /><filter|/></fetch>", false)]
    [InlineData("<fetch><entity>^</|</fetch>", true)]
    [InlineData("<fetch><entity><^/en|</fetch>", true)]
    [InlineData("<fetch><entity>^ </en|</fetch>", false)]
    public void CompletionSessionStartMustBelongToTheCurrentXmlToken(string markedText, bool expected)
    {
        var start = markedText.IndexOf('^');
        var withCaret = markedText.Remove(start, 1);
        var caret = withCaret.IndexOf('|');
        var text = withCaret.Remove(caret, 1);
        var document = FetchXmlDocument.Parse(text);
        var context = FetchXmlCompletionContext.Find(document.Root, text, caret);
        Assert.Equal(expected, context?.ContainsSessionStart(text, start, caret) ?? false);
    }

    [Fact]
    public void FoldUsesCompleteElementsAndCommentsInARecoveredDocument()
    {
        const string text = "<fetch>\r\n<entity name='account'>\r\n<!-- Fold\r\nme -->\r\n<filter>\r\n</entity>\r\n</fetch>";
        var folds = new FetchXmlEditorDocument(1, text).Fold();
        Assert.Equal([new FoldingRange(0, 6, null), new FoldingRange(1, 5, null), new FoldingRange(2, 3, "comment")], folds);
    }

    [Theory]
    [InlineData("<fetch>|", "</fetch>")]
    [InlineData("<fetch><entity name='account'>|</fetch>", "</entity>")]
    [InlineData("<fetch><entity\r\n  name=\"a>b\">|</fetch>", "</entity>")]
    [InlineData("<fetch><entity name='a' />|</fetch>", null)]
    [InlineData("<fetch><entity name='a'>|</entity></fetch>", null)]
    [InlineData("<fetch><entity name='a'><filter><filter>|</filter></entity></fetch>", "</filter>")]
    [InlineData("<fetch><entity name='a'><filter><filter>|</filter></filter></entity></fetch>", null)]
    [InlineData("<fetch><entity name='a'>|<attribute name='name'/></entity></fetch>", null)]
    [InlineData("<fetch><entity name='a'>|</entity</fetch>", null)]
    [InlineData("<fetch><entity name='a>b|'>", null)]
    [InlineData("<fetch><!-- <entity>| -->", null)]
    [InlineData("<fetch><![CDATA[<entity>|]]>", null)]
    [InlineData("<fetch><entity name=>|</fetch>", null)]
    [InlineData("<fetch></fetch>|", null)]
    public void ClosingTagOnlyCompletesAnUnpairedStartTag(string markedText, string? expected)
    {
        var offset = markedText.IndexOf('|');
        Assert.Equal(expected, FetchXmlClosingTag.GetInsertion(markedText.Remove(offset, 1), offset));
    }

    [Theory]
    [InlineData("<fetch><entity name=|", "<fetch><entity name=\"|\"")]
    [InlineData("<fetch><entity name=| /></fetch>", "<fetch><entity name=\"|\" /></fetch>")]
    [InlineData("<fetch><entity\r\n  name =| /></fetch>", "<fetch><entity\r\n  name =\"|\" /></fetch>")]
    [InlineData("<fetch><entity name=|'<account>'/></fetch>", null)]
    [InlineData("<fetch><entity name=|\"account\"/></fetch>", null)]
    [InlineData("<fetch><entity name=|account/></fetch>", null)]
    [InlineData("<fetch><entity name='a=|b'/></fetch>", null)]
    [InlineData("<fetch><!-- name=| --></fetch>", null)]
    [InlineData("<fetch>name=|</fetch>", null)]
    public void EqualsAddsQuotesOnlyForAnAttributeWithoutAValue(string markedText, string? expected)
    {
        var caret = markedText.IndexOf('|');
        var text = markedText.Remove(caret, 1);
        var insertion = FetchXmlAttributeQuotes.GetInsertion(text, caret);
        Assert.Equal(expected, insertion is { } quotes
            ? text.Insert(caret, quotes.Text).Insert(caret + quotes.CaretOffset, "|")
            : null);
    }

    [Theory]
    [InlineData("<fetch>\n  <entity>|</entity>\n</fetch>", "\n", 2, 4, true, "\n    |\n  ")]
    [InlineData("<fetch>\r\n\t<entity name='account'>|</entity>\r\n</fetch>", "\r\n", 4, 4, false, "\r\n\t\t|\r\n\t")]
    [InlineData("  <entity\n      name='account'>|</entity>", "\n", 2, 4, true, "\n    |\n  ")]
    [InlineData("  <entity>|</entity>", "\n", 3, 4, false, "\n  \t |\n  ")]
    public void ReturnBetweenTagsAlignsTheClosingTagAndIndentsTheCaret(
        string markedText, string newline, int indentSize, int tabSize, bool useSpaces, string expected)
    {
        var caret = markedText.IndexOf('|');
        var insertion = FetchXmlClosingTag.GetLineBreak(markedText.Remove(caret, 1), caret,
            newline, indentSize, tabSize, useSpaces);
        Assert.NotNull(insertion);
        Assert.Equal(expected, insertion.Value.Text.Insert(insertion.Value.CaretOffset, "|"));
    }

    [Theory]
    [InlineData("<entity>|</fetch>")]
    [InlineData("<fetch><entity />|</fetch>")]
    [InlineData("<fetch><entity>|<attribute /></entity></fetch>")]
    [InlineData("<fetch><!-- <entity>|</entity> --></fetch>")]
    [InlineData("<fetch><![CDATA[<entity>|</entity>]]></fetch>")]
    [InlineData("<fetch><entity name=>|</entity></fetch>")]
    public void ReturnLeavesOtherEditorContextsToTheDefaultHandler(string markedText)
    {
        var caret = markedText.IndexOf('|');
        Assert.Null(FetchXmlClosingTag.GetLineBreak(markedText.Remove(caret, 1), caret,
            "\n", indentSize: 2, tabSize: 4, useSpaces: true));
    }

    private static (FetchXmlEditorDocument Document, Position Position) ReadDocument(string markedText)
    {
        var offset = markedText.IndexOf('|');
        var document = new FetchXmlEditorDocument(1, markedText.Remove(offset, 1));
        return (document, document.PositionAt(offset));
    }
}
