namespace XrmTools.Tests.OData;

using XrmTools.OData;
using Xunit;

public class ODataCommentCommandsTests
{
    [Theory]
    [InlineData("// GET /accounts", 3)]
    [InlineData("//GET /accounts", 2)]
    [InlineData("// # @name accounts", 3)]
    [InlineData("// // @assert status == 200", 3)]
    [InlineData("// @name accounts", 0)]
    [InlineData("// @if 1 == 1", 0)]
    [InlineData("// @assert status == 200", 0)]
    [InlineData("### Next", 0)]
    public void RemovesOnlyAnInactiveSlashComment(string line, int count) =>
        Assert.Equal(count, ODataCommentCommands.CommentPrefixLength(line));
}
