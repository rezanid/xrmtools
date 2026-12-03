namespace XrmTools.Cli.Tests;

public sealed class ODataActionBodyCompletionTests
{
    [Theory]
    [InlineData("{|}", "", false, "")]
    [InlineData("{\n  |\n}", "", false, "")]
    [InlineData("{\"St|", "St", false, "\"St")]
    [InlineData("{St|}", "St", false, "St")]
    [InlineData("{\"St|atus\" : 1}", "St", true, "\"Status\"")]
    [InlineData("{\"Target\":{\"Reason\": [1, \"two,three\"]}, \"St|\": 1}", "St", true, "\"St\"")]
    public void FindsTopLevelPropertyName(string marked, string prefix, bool hasColon, string replacement)
    {
        int caret = marked.IndexOf('|');
        string body = marked.Remove(caret, 1);
        var result = Assert.IsType<ODataActionBodyCompletion>(ODataActionBodyCompletion.Find(body, caret));
        Assert.Equal(prefix, result.Prefix);
        Assert.Equal(hasColon, result.HasColon);
        Assert.Equal(replacement, result.Replacement.Slice(body).ToString());
    }

    [Theory]
    [InlineData("[{|}]")]
    [InlineData("{}|")]
    public void IgnoresPositionsOutsideAnObject(string marked)
    {
        int caret = marked.IndexOf('|');
        Assert.Null(ODataActionBodyCompletion.Find(marked.Remove(caret, 1), caret));
    }
}
