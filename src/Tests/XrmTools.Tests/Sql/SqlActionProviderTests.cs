namespace XrmTools.Tests.Sql;

using System;
using XrmTools.Sql;
using Xunit;

public sealed class SqlActionProviderTests
{
    [Theory]
    [InlineData("SELECT", 0)]
    [InlineData("  select fullname FROM contact", 2)]
    [InlineData("-- SELECT ignored\n\n  SELECT", 21)]
    [InlineData("/* SELECT /* nested */ ignored */\r\nSELECT", 35)]
    [InlineData("SELECT 'unfinished", 0)]
    public void ActionTargetsSelectEvenWhileTheQueryIsIncomplete(string sql, int position) =>
        Assert.Equal(position, SqlActionProvider.FindActionPosition(sql));

    [Theory]
    [InlineData("")]
    [InlineData("-- SELECT contactid")]
    [InlineData("/* SELECT */")]
    [InlineData("'SELECT'")]
    [InlineData("UPDATE contact SET name = 'SELECT'")]
    [InlineData("SELEC")]
    public void NoActionWithoutASelectStatement(string sql) =>
        Assert.Null(SqlActionProvider.FindActionPosition(sql));
}
