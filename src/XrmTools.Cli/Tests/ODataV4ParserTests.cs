namespace XrmTools.Cli.Tests;

public sealed class ODataV4ParserTests
{
    [Fact]
    public void BuildsResourceArgumentsAliasesAndEncodedExpressions()
    {
        const string url = "https://example.invalid/api/data/v9.2/accounts(accountnumber='A%2FB',region=@r)/Microsoft.Dynamics.CRM.Example(day=@d)?@r=['x','y']&@d=2024-01-03T10:15:00Z&%24filter=statecode%20%65q%200";
        var syntax = ODataUrlSyntax.Parse(url);

        Assert.Empty(syntax.Errors);
        Assert.Equal("https://example.invalid", url[..syntax.PathStart]);
        var keys = Assert.IsType<ODataExpression[]>(syntax.Path[3].ArgumentExpressions);
        Assert.All(keys, key => Assert.Equal(ODataExpressionKind.NamedArgument, key.Kind));
        Assert.Equal("'A%2FB'", keys[0].Right!.Span.Slice(url).ToString());
        var function = syntax.Path[4];
        Assert.Equal("Microsoft.Dynamics.CRM.Example", function.Name.Slice(url).ToString());
        Assert.Equal("@d", Assert.Single(function.ArgumentExpressions!).Right!.Span.Slice(url).ToString());
        Assert.Equal(ODataExpressionKind.Literal, Assert.Single(syntax.Query[0].Expressions!).Kind);
        Assert.Equal(ODataExpressionKind.Literal, Assert.Single(syntax.Query[1].Expressions!).Kind);
        Assert.Equal(ODataOptionKind.Filter, syntax.Query[2].Kind);
        Assert.Equal("%65q", Assert.Single(syntax.Query[2].Expressions!).Head.Slice(url).ToString());
    }

    [Fact]
    public void BuildsPrecedenceAndLambdaScopes()
    {
        const string url = "/accounts?$filter=total add 2 mul 3 gt 1 eq true and contacts/any(c:c/lastname in ('O''Neil','Smith')) or not active";
        var syntax = ODataUrlSyntax.Parse(url);
        Assert.Empty(syntax.Errors);
        var expression = Assert.Single(syntax.Query[0].Expressions!);
        Assert.Equal("or", expression.Head.Slice(url).ToString());
        Assert.Equal("not", expression.Right!.Head.Slice(url).ToString());
        var and = expression.Left!;
        Assert.Equal("and", and.Head.Slice(url).ToString());
        var equality = and.Left!;
        Assert.Equal("eq", equality.Head.Slice(url).ToString());
        Assert.Equal("gt", equality.Left!.Head.Slice(url).ToString());
        var addition = equality.Left.Left!;
        Assert.Equal("add", addition.Head.Slice(url).ToString());
        Assert.Equal("mul", addition.Right!.Head.Slice(url).ToString());
        Assert.Equal(ODataExpressionKind.Member, and.Right!.Kind);
        var lambda = Assert.Single(and.Right.Right!.Items!);
        Assert.Equal(ODataExpressionKind.Lambda, lambda.Kind);
        Assert.Equal("in", lambda.Right!.Head.Slice(url).ToString());
        Assert.Equal(2, lambda.Right.Right!.Items!.Length);
    }

    [Fact]
    public void BuildsNestedProjectionsAndKeepsMissingNodes()
    {
        const string url = "/contacts?$expand=parentcustomerid_account($select=name;$expand=primarycontactid($select=fullname)),ownerid($se";
        var syntax = ODataUrlSyntax.Parse(url);
        var expand = Assert.IsType<ODataProjectionItem[]>(syntax.Query[0].Projection);
        Assert.Equal(2, expand.Length);
        var account = expand[0].Group!;
        Assert.True(account.IsClosed);
        var nested = Assert.Single(account.Options[1].Projection!);
        Assert.Equal("primarycontactid", Assert.Single(nested.Path).Name.Slice(url).ToString());
        var fullname = Assert.Single(Assert.Single(nested.Group!.Options).Projection!);
        Assert.Equal("fullname", Assert.Single(fullname.Path).Name.Slice(url).ToString());
        Assert.False(expand[1].Group!.IsClosed);
        Assert.Null(Assert.Single(expand[1].Group!.Options).Value);
        Assert.Single(syntax.Errors);
        Assert.Equal("$select=", Assert.Single(ODataQueryCompletion.GetItems(url, url.Length, syntax)).NewText);
    }

    [Theory]
    [InlineData("/accounts?$orderby=name desc,createdon asc", "OrderBy", "Unary")]
    [InlineData("/accounts?$compute=revenue div 2 as half", "Compute", "Binary")]
    [InlineData("/accounts?$search=blue \"sports car\" OR NOT green", "Search", "Binary")]
    [InlineData("/accounts?$apply=groupby((statecode),aggregate(revenue with sum as total))/filter(total gt 1)", "Apply", "Member")]
    [InlineData("/accounts?$top=10", "Scalar", "Literal")]
    public void ParsesQueryOptions(string url, string option, string expression)
    {
        var syntax = ODataUrlSyntax.Parse(url);
        Assert.Empty(syntax.Errors);
        var query = Assert.Single(syntax.Query);
        Assert.Equal(option, query.Kind.ToString());
        Assert.Equal(expression, query.Expressions![0].Kind.ToString());
        Assert.Equal(url.Length, query.Expressions[^1].Span.End);
    }

    [Fact]
    public void PreservesQuotedPlaceholdersAndSeparatesRawUriDelimitersFromEncodedData()
    {
        const string url = "/accounts?$filter=name eq '{{response[?(@.name=='x&y')]}}'&foo%3Dbar=a%26b&$expand=contacts%28$select%3Dname%29";
        var syntax = ODataUrlSyntax.Parse(url);
        Assert.Empty(syntax.Errors);
        Assert.Equal(3, syntax.Query.Count);
        Assert.Equal("foo%3Dbar", syntax.Query[1].Name.Slice(url).ToString());
        var contacts = Assert.Single(syntax.Query[2].Projection!);
        Assert.Equal(ODataOptionKind.Select, Assert.Single(contacts.Group!.Options).Kind);
    }

    [Theory]
    [InlineData("O%27Neil", "!special")]
    [InlineData("O'Neil%26Co%23tag", "$select=name")]
    [InlineData("unbalanced(foo", "$select=name")]
    [InlineData("foo%3Dbar?baz", "$select=name")]
    public void ReadsCustomQueryValuesWithoutExpressionTokenization(string value, string next)
    {
        string url = $"/accounts?search={value}&{next}#fragment";
        var syntax = ODataUrlSyntax.Parse(url);

        Assert.Empty(syntax.Errors);
        Assert.Equal(2, syntax.Query.Count);
        Assert.Equal(value, syntax.Query[0].Value!.Value.Slice(url).ToString());
        Assert.Null(syntax.Query[0].Expressions);
        Assert.Equal(next.Split('=')[0], syntax.Query[1].Name.Slice(url).ToString());
    }

    [Theory]
    [InlineData("/accounts/$count/name", "name", "terminal")]
    [InlineData("/accounts?$expand=contacts/$ref($select=fullname)", "$select", "$expand/$ref")]
    [InlineData("/accounts?$expand=contacts/$count($top=2)", "$top", "$expand/$count")]
    [InlineData("/accounts?$expand=contacts($levels=1.5)", "1.5", "$levels")]
    [InlineData("/accounts?$filter=contacts/all()", "all", "lambda variable")]
    [InlineData("/accounts?$filter=any()", "any", "collection path")]
    public void ValidatesRecoveredTreeAtTheRelevantToken(string url, string token, string message)
    {
        var syntax = ODataUrlSyntax.Parse(url);

        Assert.Empty(syntax.Errors);
        var diagnostic = Assert.IsType<ODataUrlError>(ODataUrlValidation.FindError(url, syntax));
        Assert.Equal(token, diagnostic.Span.Slice(url).ToString());
        Assert.Contains(message, diagnostic.Message);
    }

    [Theory]
    [InlineData("/accounts?$expand=contacts/$ref($filter=active;$count=true)")]
    [InlineData("/accounts?$expand=contacts/$count($filter=active)")]
    [InlineData("/accounts?$filter=contacts/any() or contacts/all(c:c/active)")]
    [InlineData("/accounts?$expand=contacts($levels=max)")]
    [InlineData("/accounts?$expand=contacts($levels=%32)")]
    [InlineData("/accounts?$expand=contacts/$ref($se)")]
    [InlineData("/accounts?$filter= active")]
    [InlineData("/accounts(accountnumber='A/B')")]
    public void ValidatesEditorFriendlySyntax(string url)
    {
        var syntax = ODataUrlSyntax.Parse(url);

        Assert.Empty(syntax.Errors);
        Assert.Null(ODataUrlValidation.FindError(url, syntax));
    }

    [Fact]
    public void RecoversOnEveryTypingPrefixAndBoundsNesting()
    {
        const string request = "/contacts({{contactId}})?$expand=parentcustomerid_account($select=name;$filter=name eq 'a;b')&$filter=contains(name,'x') or revenue gt 2";
        for (int length = 0; length <= request.Length; length++)
        {
            string prefix = request[..length];
            var syntax = ODataUrlSyntax.Parse(prefix);
            Assert.All(syntax.Errors, error => Assert.InRange(error.Span.End, error.Span.Start, prefix.Length));
            _ = ODataQueryCompletion.GetItems(prefix, prefix.Length, syntax);
        }

        string deep = "/accounts?$filter=" + new string('(', 10_000) + "value" + new string(')', 10_000);
        var reported = ODataUrlSyntax.Parse(deep).Errors;
        Assert.Contains(reported, error => error.Message.Contains("nesting depth", StringComparison.Ordinal));
        Assert.InRange(reported.Count, 1, 20);
    }
}
