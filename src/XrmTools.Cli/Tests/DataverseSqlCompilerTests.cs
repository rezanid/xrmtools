using System.Xml.Linq;
using XrmTools.Cli.FetchXml;
using XrmTools.Cli.Sql;
using XrmTools.Sql;

namespace XrmTools.Cli.Tests;

public sealed class DataverseSqlCompilerTests
{
    [Theory]
    [InlineData("today(c.createdon)", "today", null)]
    [InlineData("YESTERDAY(c.createdon)", "yesterday", null)]
    [InlineData("LAST_X_DAYS(c.createdon, 7)", "last-x-days", "7")]
    [InlineData("NEXT_X_DAYS(c.createdon, 12)", "next-x-days", "12")]
    public void CompilesRelativeDateConditions(string predicate, string operation, string? value)
    {
        var fetch = DataverseSqlCompiler.Compile($"SELECT c.fullname FROM contact AS c WHERE {predicate}").FetchXml;
        var condition = XElement.Parse(fetch).Descendants("condition").Single();
        Assert.Equal("createdon", (string?)condition.Attribute("attribute"));
        Assert.Equal(operation, (string?)condition.Attribute("operator"));
        Assert.Equal(value, (string?)condition.Attribute("value"));
    }

    [Theory]
    [InlineData("TODAY()")]
    [InlineData("TODAY(createdon, 1)")]
    [InlineData("LAST_X_DAYS(createdon)")]
    [InlineData("NEXT_X_DAYS(createdon, '7')")]
    [InlineData("LAST_X_DAYS(createdon, 7, 8)")]
    public void RejectsMalformedRelativeDateCalls(string predicate) =>
        Assert.Throws<DataverseSqlException>(() => DataverseSqlCompiler.Parse("SELECT fullname FROM contact WHERE " + predicate));

    [Fact]
    public void RecoversRelativeDateCallsAndFindsCompletionSlots()
    {
        const string prefix = "SELECT c.fullname FROM contact AS c WHERE LAST_X_DAYS(c.";
        Assert.Null(DataverseSqlCompiler.Analyze(prefix).Error);
        Assert.True(DataverseSqlCompiler.IsRelativeDateColumnCompletion(prefix, prefix.Length));
        Assert.Equal(("contact", prefix.Length, SqlAggregateKind.None), DataverseSqlCompiler.FindColumnCompletion(prefix, prefix.Length));
        Assert.Null(DataverseSqlCompiler.Analyze(prefix + ")").Error);
        const string count = "SELECT fullname FROM contact WHERE LAST_X_DAYS(createdon, ";
        Assert.Null(DataverseSqlCompiler.Analyze(count).Error);
        Assert.False(DataverseSqlCompiler.IsRelativeDateColumnCompletion(count, count.Length));
        const string name = "SELECT fullname FROM contact WHERE LA";
        Assert.Equal(name.Length - 2, DataverseSqlCompiler.FindRelativePredicateCompletionStart(name, name.Length));
        Assert.Null(DataverseSqlCompiler.Analyze(name).Error);
        Assert.Null(DataverseSqlCompiler.Analyze("SELECT fullname FROM contact WHERE TODAY").Error);
    }

    [Fact]
    public void FormattingPreservesRelativeDateFilters()
    {
        const string sql = "select fullname from contact where today(createdon) or last_x_days(createdon, 7)";
        var formatted = SqlFormatting.Format(sql, new FetchXmlLanguageServer.FormattingOptions(2, true));
        Assert.Equal(DataverseSqlCompiler.Compile(sql).FetchXml, DataverseSqlCompiler.Compile(formatted).FetchXml);
    }

    [Theory]
    [InlineData("SELECT a.name, c.fullname FROM account AS a LEFT JOIN contact AS c ON c.parentcustomerid = a.accountid WHERE TODAY(c.", "contact")]
    [InlineData("SELECT c.fullname FROM contact AS c WHERE EXISTS (SELECT 1 FROM task AS t WHERE t.regardingobjectid = c.contactid AND TODAY(t.", "task")]
    public void CompletesRelativeDateColumnsInJoinedAndExistsScopes(string text, string table)
    {
        Assert.True(DataverseSqlCompiler.IsRelativeDateColumnCompletion(text, text.Length));
        Assert.Equal((table, text.Length, SqlAggregateKind.None), DataverseSqlCompiler.FindColumnCompletion(text, text.Length));
    }

    [Theory]
    [InlineData("=", "eq")]
    [InlineData("<>", "ne")]
    [InlineData("!=", "ne")]
    [InlineData(">", "gt")]
    [InlineData(">=", "ge")]
    [InlineData("<", "lt")]
    [InlineData("<=", "le")]
    public void CompilesSameRowColumnComparisons(string sqlOperator, string fetchOperator)
    {
        var plan = DataverseSqlCompiler.Compile(
            $"SELECT c.fullname FROM contact AS c WHERE c.createdon {sqlOperator} c.modifiedon");
        var condition = XElement.Parse(plan.FetchXml).Descendants("condition").First();
        Assert.Equal(fetchOperator, (string?)condition.Attribute("operator"));
        Assert.Equal("modifiedon", (string?)condition.Attribute("valueof"));
        Assert.Null(condition.Attribute("value"));
    }

    [Fact]
    public void RecoversAndCompletesRightHandColumnWhileEditing()
    {
        const string prefix = "SELECT c.fullname FROM contact AS c WHERE c.createdon <= c.";
        Assert.Null(DataverseSqlCompiler.Analyze(prefix).Error);
        Assert.Equal(("contact", prefix.Length, SqlAggregateKind.None),
            DataverseSqlCompiler.FindColumnCompletion(prefix, prefix.Length));
        Assert.Null(DataverseSqlCompiler.FindChoiceCompletion(prefix, prefix.Length));
    }

    [Fact]
    public void CompilesAnAliasInANonAggregateProjection()
    {
        var plan = DataverseSqlCompiler.Compile("SELECT a.name AS company_name FROM account AS a");
        var field = Assert.Single(XElement.Parse(plan.FetchXml).Descendants("attribute"));
        Assert.Equal("name", (string?)field.Attribute("name"));
        Assert.Equal("company_name", (string?)field.Attribute("alias"));
    }

    [Theory]
    [InlineData("SELECT name FROM |")]
    [InlineData("SELECT name\nFROM ac|")]
    [InlineData("SELECT [from] FROM dbo.ac|")]
    [InlineData("SELECT TOP (2) name /* FROM wrong */ FROM dbo.|")]
    public void FindsThePartialTableName(string marked)
    {
        var caret = marked.IndexOf('|');
        var query = marked.Substring(0, caret);
        var start = DataverseSqlCompiler.FindTableCompletionStart(query);
        Assert.NotNull(start);
        Assert.Equal(query.EndsWith("ac", StringComparison.Ordinal) ? "ac" : "", query.Substring(start.Value));
    }

    [Theory]
    [InlineData("UPDATE account SET name = 'x'")]
    [InlineData("SELECT name FROM")]
    [InlineData("SELECT name FROM account ")]
    [InlineData("SELECT name FROM -- account")]
    [InlineData("SELECT name FROM account WHERE name = 'FROM a")]
    public void OnlyCompletesInTheFromTableSlot(string query)
        => Assert.Null(DataverseSqlCompiler.FindTableCompletionStart(query));

    [Theory]
    [InlineData("SELECT name FROM account AS a WHERE a.name = 'a.|'")]
    [InlineData("SELECT name FROM account AS a -- a.|")]
    public void DoesNotCompleteQualifiedColumnsInsideStringsOrComments(string marked)
    {
        var caret = marked.IndexOf('|');
        Assert.Null(DataverseSqlCompiler.FindColumnCompletion(marked.Remove(caret, 1), caret));
    }

    [Fact]
    public void CompilesToValidFetchXmlWithDataAndSortOrderIntact()
    {
        var plan = DataverseSqlCompiler.Compile("""
            /* SQL query */ SELECT TOP (40) [Name], "accountnumber"
            FROM [dbo].[Account] -- Dataverse logical names
            WHERE [name] = N'O''Brien & Sons < Ltd' AND revenue >= -125.25
              AND accountnumber IS NOT NULL AND accountid IS NULL
            ORDER BY statecode DESC, name ASC;
            """);

        Assert.Equal("account", plan.Table);
        Assert.Equal(40, plan.Limit);
        Assert.Empty(FetchXmlDocument.Parse(plan.FetchXml).Diagnostics);
        var fetch = XElement.Parse(plan.FetchXml);
        var entity = fetch.Element("entity")!;
        Assert.Equal("40", (string?)fetch.Attribute("top"));
        Assert.Equal("true", (string?)fetch.Attribute("useraworderby"));
        Assert.Equal(["name", "accountnumber"], entity.Elements("attribute").Select(node => (string?)node.Attribute("name")));
        var conditions = entity.Element("filter")!.Elements("condition").ToArray();
        Assert.Equal(["eq", "ge", "not-null", "null"], conditions.Select(node => (string?)node.Attribute("operator")));
        Assert.Equal(["O'Brien & Sons < Ltd", "-125.25", null, null],
            conditions.Select(node => (string?)node.Attribute("value")));
        Assert.Equal(["true", "false"], entity.Elements("order").Select(node => (string?)node.Attribute("descending")));
    }

    [Fact]
    public void KeepsAndPrecedenceAndExplicitGroupsInFetchXml()
    {
        var plan = DataverseSqlCompiler.Compile("""
            SELECT name FROM account
            WHERE statecode = 0 OR (name IN ('A & <B>', 'O''Brien') OR name IS NULL) AND revenue >= 5
            """);
        var root = XElement.Parse(plan.FetchXml).Element("entity")!.Element("filter")!;
        Assert.Equal("or", (string?)root.Attribute("type"));
        Assert.Equal("0", (string?)root.Element("condition")!.Attribute("value"));
        var conjunction = Assert.Single(root.Elements("filter"));
        Assert.Equal("and", (string?)conjunction.Attribute("type"));
        Assert.Equal("ge", (string?)conjunction.Element("condition")!.Attribute("operator"));
        var group = Assert.Single(conjunction.Elements("filter"));
        Assert.Equal("or", (string?)group.Attribute("type"));
        Assert.Collection(group.Elements("condition"),
            condition =>
            {
                Assert.Equal("in", (string?)condition.Attribute("operator"));
                Assert.Null(condition.Attribute("value"));
                Assert.Equal(["A & <B>", "O'Brien"], condition.Elements("value").Select(value => value.Value));
            },
            condition => Assert.Equal("null", (string?)condition.Attribute("operator")));
    }

    [Theory]
    [InlineData("EXISTS", "any", "t.regardingobjectid = c.contactid")]
    [InlineData("NOT EXISTS", "not any", "c.contactid = t.regardingobjectid")]
    public void CompilesCorrelatedExistenceAsAParentFilter(string syntax, string linkType, string correlation)
    {
        var sql = $"""
            SELECT TOP (20) c.contactid, c.fullname
            FROM contact AS c
            WHERE c.statecode = 0 AND {syntax} (
                SELECT 1 FROM task AS t
                WHERE {correlation} AND (t.statecode = 0 OR t.statecode = 1)
            ) OR c.fullname = 'Unmatched'
            ORDER BY c.fullname, c.contactid
            """;
        var plan = DataverseSqlCompiler.Emit(DataverseSqlCompiler.Parse(sql), sql.Length);

        var fetch = XElement.Parse(plan.FetchXml);
        Assert.Equal("20", (string?)fetch.Attribute("top"));
        var root = fetch.Element("entity")!;
        var filter = root.Element("filter")!;
        Assert.Equal("or", (string?)filter.Attribute("type"));
        var conjunction = Assert.Single(filter.Elements("filter"));
        Assert.Equal("and", (string?)conjunction.Attribute("type"));
        var existence = Assert.Single(conjunction.Elements("link-entity"));
        Assert.Equal("task", (string?)existence.Attribute("name"));
        Assert.Equal("regardingobjectid", (string?)existence.Attribute("from"));
        Assert.Equal("contactid", (string?)existence.Attribute("to"));
        Assert.Equal(linkType, (string?)existence.Attribute("link-type"));
        Assert.Null(existence.Attribute("alias"));
        Assert.Empty(existence.Elements("attribute"));
        var childFilter = existence.Element("filter")!;
        Assert.Equal("or", (string?)Assert.Single(childFilter.Elements("filter")).Attribute("type"));
        Assert.Equal(["0", "1"], childFilter.Descendants("condition").Select(condition => (string?)condition.Attribute("value")));
        Assert.Equal("fullname", (string?)filter.Elements("condition").Single().Attribute("attribute"));
    }

    [Theory]
    [InlineData("SELECT name FROM account WHERE EXISTS (SELECT 1 FROM contact WHERE contact.parentcustomerid = account.accountid)", "explicit table alias")]
    [InlineData("SELECT name FROM account WHERE EXISTS (SELECT name FROM contact AS c WHERE c.parentcustomerid = account.accountid)", "literal 1")]
    [InlineData("SELECT name FROM account WHERE EXISTS (SELECT 1 FROM contact AS c WHERE c.parentcustomerid = account.accountid OR c.statecode = 0)", "direct correlation")]
    [InlineData("SELECT name FROM account WHERE EXISTS (SELECT 1 FROM contact AS c WHERE c.parentcustomerid = account.accountid AND account.statecode = 0)", "only the inner table alias")]
    [InlineData("SELECT name FROM account WHERE EXISTS (SELECT 1 FROM contact AS c WHERE c.parentcustomerid = account.accountid AND c.parentcustomerid = account.accountid)", "exactly one direct correlation")]
    [InlineData("SELECT name FROM account WHERE EXISTS (SELECT 1 FROM contact AS c WHERE c.parentcustomerid = account.accountid AND EXISTS (SELECT 1 FROM task AS t WHERE t.regardingobjectid = c.contactid))", "Nested EXISTS")]
    public void RejectsUnsupportedExistenceShapesWithSpecificDiagnostics(string sql, string diagnostic)
    {
        var error = Assert.Throws<DataverseSqlException>(() => DataverseSqlCompiler.Compile(sql));
        Assert.Contains(diagnostic, error.Message);
    }

    [Fact]
    public void CompletesQualifiedColumnsInTheExistenceScope()
    {
        const string prefix = "SELECT c.fullname FROM contact AS c WHERE EXISTS (SELECT 1 FROM task AS t WHERE t.";
        var slot = DataverseSqlCompiler.FindColumnCompletion(prefix, prefix.Length);
        Assert.NotNull(slot);
        Assert.Equal("task", slot.Value.Table);
        Assert.Equal(prefix.Length, slot.Value.Start);
    }

    [Fact]
    public void CompletesInnerTableNamesInExistenceQueries()
    {
        const string prefix = "SELECT c.fullname FROM contact AS c WHERE EXISTS (SELECT 1 FROM ta";
        var slot = DataverseSqlCompiler.FindTableCompletion(prefix);
        Assert.NotNull(slot);
        Assert.Equal(prefix.Length - 2, slot.Value.Start);
        Assert.Null(slot.Value.JoinOffset);
    }

    [Fact]
    public void CompletesInnerChoiceValuesInExistenceFilters()
    {
        const string prefix = "SELECT c.fullname FROM contact AS c WHERE EXISTS " +
            "(SELECT 1 FROM task AS t WHERE t.regardingobjectid = c.contactid AND t.statecode = ";
        var slot = DataverseSqlCompiler.FindChoiceCompletion(prefix, prefix.Length);
        Assert.NotNull(slot);
        Assert.Equal(("task", "statecode", prefix.Length, prefix.Length),
            (slot.Value.Table, slot.Value.Column, slot.Value.Start, slot.Value.End));
    }

    [Fact]
    public void FormattingPreservesExistenceSemantics()
    {
        const string sql = "select c.fullname from contact as c where not exists (select 1 from task as t " +
            "where t.regardingobjectid = c.contactid and (t.statecode = 0 or t.statecode = 1))";
        var formatted = XrmTools.Cli.Sql.SqlFormatting.Format(sql, new(2, true));
        Assert.Contains("NOT EXISTS", formatted);
        Assert.Contains("SELECT 1", formatted);
        Assert.Equal(DataverseSqlCompiler.Emit(DataverseSqlCompiler.Parse(sql), sql.Length).FetchXml,
            DataverseSqlCompiler.Emit(DataverseSqlCompiler.Parse(formatted), formatted.Length).FetchXml);
    }

    [Theory]
    [InlineData("WHERE (statecode IN (|))", "")]
    [InlineData("WHERE (name IS NULL OR statecode IN (1, Ac|))", "Ac")]
    [InlineData("WHERE statecode IN (0) OR (statecode = Ac|)", "Ac")]
    [InlineData("WHERE (statecode = |)", "")]
    [InlineData("WHERE (name LIKE 'A%' OR statecode IN (1, Ac|))", "Ac")]
    [InlineData("WHERE (statecode NOT IN (1, Ac|))", "Ac")]
    [InlineData("WHERE (name NOT LIKE 'A%' OR statecode <> |)", "")]
    [InlineData("WHERE (statecode != Ac|)", "Ac")]
    [InlineData("WHERE statecode BETWEEN 0 AND Ac|", "Ac")]
    [InlineData("WHERE statecode NOT BETWEEN Ac| AND 2", "Ac")]
    public void CompletesChoiceValuesInGroupedComparisonsAndLists(string filter, string prefix)
    {
        var marked = "SELECT name FROM account " + filter;
        var caret = marked.IndexOf('|');
        var text = marked.Remove(caret, 1);
        var slot = DataverseSqlCompiler.FindChoiceCompletion(text, caret);
        Assert.NotNull(slot);
        Assert.Equal(("account", "statecode"), (slot.Value.Table, slot.Value.Column));
        Assert.Equal(prefix, text[slot.Value.Start..slot.Value.End]);
    }

    [Fact]
    public void NumericRangeKeepsItsSeparatorAndBooleanPrecedence()
    {
        const string sql = "select name from account where revenue not between 100 and 200 and statecode = 0 or name is null";
        string formatted = XrmTools.Cli.Sql.SqlFormatting.Format(sql, new(2, true));
        Assert.Contains("revenue NOT BETWEEN 100 AND 200\n", formatted);
        var fetch = XElement.Parse(DataverseSqlCompiler.Compile(formatted).FetchXml);
        var filter = fetch.Element("entity")!.Element("filter")!;
        Assert.Equal("or", (string?)filter.Attribute("type"));
        var active = Assert.Single(filter.Elements("filter"));
        Assert.Equal("and", (string?)active.Attribute("type"));
        var outsideRange = Assert.Single(active.Elements("filter"));
        Assert.Equal("or", (string?)outsideRange.Attribute("type"));
        Assert.Equal(["lt", "gt"], outsideRange.Elements("condition").Select(condition => (string?)condition.Attribute("operator")));
        Assert.Equal("eq", (string?)Assert.Single(active.Elements("condition")).Attribute("operator"));
    }

    [Fact]
    public void CompletesColumnsInsideAnIncompleteGroup()
    {
        const string text = "SELECT name FROM account WHERE (statecode = 0 OR na";
        Assert.Equal(("account", text.Length - 2, SqlAggregateKind.None), DataverseSqlCompiler.FindColumnCompletion(text, text.Length));
    }

    [Fact]
    public void DoesNotAddAnImplicitLimit()
    {
        var plan = DataverseSqlCompiler.Compile("SELECT name FROM account;");
        Assert.Null(plan.Limit);
        Assert.Null(XElement.Parse(plan.FetchXml).Attribute("top"));
    }

    [Fact]
    public void LiteralXmlEscapingPreservesQuotesAndLineEndings()
    {
        var plan = DataverseSqlCompiler.Compile("SELECT name FROM account WHERE name = 'x \"y\"\r\n\t&<>'");
        var condition = XElement.Parse(plan.FetchXml).Descendants("condition").Single();
        Assert.Equal("x \"y\"\r\n\t&<>", (string?)condition.Attribute("value"));
    }

    [Theory]
    [InlineData("c.fullname <> 'A'", "ne")]
    [InlineData("c.fullname != 'A'", "ne")]
    [InlineData("c.fullname NOT LIKE 'A%'", "not-like")]
    [InlineData("c.statecode NOT IN (1, 2)", "not-in")]
    public void NegatedComparisonKeepsItsNullGuardInsideTheOrBranch(string predicate, string operation)
    {
        string text = "SELECT a.name FROM account AS a LEFT JOIN contact AS c ON c.parentcustomerid = a.accountid " +
            $"WHERE {predicate} OR c.contactid IS NULL";
        var plan = DataverseSqlCompiler.Emit(DataverseSqlCompiler.Parse(text), text.Length);
        var filter = XElement.Parse(plan.FetchXml).Element("entity")!.Element("filter")!;
        Assert.Equal("or", (string?)filter.Attribute("type"));
        var branch = Assert.Single(filter.Elements("filter"));
        Assert.Equal("and", (string?)branch.Attribute("type"));
        var terms = branch.Elements("condition").ToArray();
        Assert.Equal([operation, "not-null"], terms.Select(term => (string?)term.Attribute("operator")));
        Assert.All(terms, term => Assert.Equal("c", (string?)term.Attribute("entityname")));
        Assert.Equal((string?)terms[0].Attribute("attribute"), (string?)terms[1].Attribute("attribute"));
        Assert.Equal("null", (string?)Assert.Single(filter.Elements("condition")).Attribute("operator"));
    }

    [Theory]
    [InlineData("DELETE FROM account", "DELETE")]
    [InlineData("SELECT SUM(*) AS total FROM account", "*")]
    [InlineData("SELECT COUNT(DISTINCT *) AS total FROM account", "*")]
    [InlineData("SELECT COUNT(DISTINCT name, accountid) AS total FROM account", ",")]
    [InlineData("SELECT avg(revenue) FROM account", "FROM")]
    [InlineData("SELECT name FROM account; UPDATE account SET name = 'x'", "UPDATE")]
    [InlineData("SELECT name FROM account WHERE name = @", "@")]
    [InlineData("SELECT name FROM account WHERE name = NULL", "NULL")]
    [InlineData("SELECT name FROM account WHERE name IN ()", ")")]
    [InlineData("SELECT name FROM account WHERE name IN ('x', NULL)", "NULL")]
    [InlineData("SELECT name FROM account WHERE name LIKE 123", "123")]
    [InlineData("SELECT name FROM account WHERE name NOT IN ('x', NULL)", "NULL")]
    [InlineData("SELECT name FROM account WHERE name NOT = 'x'", "=")]
    [InlineData("SELECT name FROM account WHERE (name = 'x' OR )", ")")]
    [InlineData("SELECT TOP 0 name FROM account", "0")]
    [InlineData("SELECT name FROM account WHERE name = 'unterminated", "'")]
    public void UnsupportedOrMalformedSqlReportsTheOffendingOffset(string sql, string token)
    {
        var error = Assert.Throws<DataverseSqlException>(() => DataverseSqlCompiler.Compile(sql));
        Assert.Equal(sql.IndexOf(token, StringComparison.Ordinal), error.Offset);
    }

    [Fact]
    public void ParsesDistinctAndCompletesItsProjection()
    {
        const string sql = "SELECT DISTINCT TOP (5) name FROM account";
        var query = DataverseSqlCompiler.Parse(sql);
        Assert.True(query.Distinct);
        Assert.Equal(5, query.Limit);
        Assert.Equal("true", (string?)XElement.Parse(DataverseSqlCompiler.Emit(query, sql.Length).FetchXml).Attribute("distinct"));
        const string completion = "SELECT DISTINCT na FROM account";
        Assert.Equal(("account", "SELECT DISTINCT ".Length, SqlAggregateKind.None),
            DataverseSqlCompiler.FindColumnCompletion(completion, "SELECT DISTINCT na".Length));
    }

    [Fact]
    public void HavingAliasCompletionWorksBeforeTheComparisonIsWritten()
    {
        const string prefix = "SELECT statecode AS state, COUNT(*) AS total FROM account GROUP BY statecode HAVING ";
        var slot = DataverseSqlCompiler.FindHavingAliasCompletion(prefix, prefix.Length);
        Assert.NotNull(slot);
        Assert.Equal("total", Assert.Single(slot.Value.Aliases));
        Assert.Equal(prefix.Length, slot.Value.Start);
        var afterConnector = prefix + "total > 0 AND (";
        var next = DataverseSqlCompiler.FindHavingAliasCompletion(afterConnector, afterConnector.Length);
        Assert.NotNull(next);
        Assert.Equal("total", Assert.Single(next.Value.Aliases));
        var aggregateArgument = afterConnector + "COUNT(";
        Assert.Null(DataverseSqlCompiler.FindHavingAliasCompletion(aggregateArgument, aggregateArgument.Length));
        const string comment = "SELECT COUNT(*) AS total FROM account -- HAVING ";
        Assert.Null(DataverseSqlCompiler.FindHavingAliasCompletion(comment, comment.Length));
    }

    [Fact]
    public void AggregateFunctionNamesRemainAvailableAsColumnIdentifiers()
    {
        const string text = "select min, max from account";
        var fetch = XElement.Parse(DataverseSqlCompiler.Compile(text).FetchXml);
        Assert.Null(fetch.Attribute("aggregate"));
        Assert.Equal(["min", "max"], fetch.Descendants("attribute").Select(column => (string?)column.Attribute("name")));
        var formatted = XrmTools.Cli.Sql.SqlFormatting.Format("select sum /* total */ (revenue) as total from account", new(2, true));
        Assert.Contains("SELECT SUM /* total */ (revenue)", formatted);
    }

    [Fact]
    public void RecoversTheFromScopeWithoutMakingAnIncompleteQueryExecutable()
    {
        const string text = "SELECT a.\r\nFROM [dbo].[account] AS a\r\nWHERE a.name =";
        var result = DataverseSqlCompiler.Analyze(text);
        Assert.Null(result.Query);
        Assert.NotNull(result.Error);
        Assert.Equal("account", result.From?.Table.Text);
        Assert.Equal("a", result.From?.Alias?.Text);
        Assert.Throws<DataverseSqlException>(() => DataverseSqlCompiler.Compile(text));
        Assert.Null(DataverseSqlCompiler.Analyze("SELECT name; FROM account").From);
    }

    [Fact]
    public void ExtractsOnlyNamedOperandsAndRefusesUnboundTranslation()
    {
        const string text = "SELECT name FROM account WHERE name = '@literal' AND name = @Name /* @comment */";
        var operand = Assert.Single(DataverseSqlCompiler.Parse(text).ParameterOperands());
        Assert.Equal("Name", operand.Parameter);
        var error = Assert.Throws<DataverseSqlException>(() => DataverseSqlCompiler.Compile(text));
        Assert.Equal(text.IndexOf("@Name", StringComparison.Ordinal), error.Offset);
    }

    [Fact]
    public void RecoversJoinedColumnCompletionBeforeTheOnClauseIsWritten()
    {
        const string text = "SELECT TOP 10 a.name, c. FROM account AS a INNER JOIN contact AS c ON";
        var caret = text.IndexOf("c.", StringComparison.Ordinal) + 2;
        Assert.Equal(("contact", caret, SqlAggregateKind.None), DataverseSqlCompiler.FindColumnCompletion(text, caret));
        const string joinPrefix = "SELECT TOP 10 a.name FROM account AS a JOIN con";
        Assert.Equal(joinPrefix.Length - 3, DataverseSqlCompiler.FindTableCompletionStart(joinPrefix));
    }

    [Fact]
    public void RecoversLaterJoinAliasesWhileEditing()
    {
        const string text = "SELECT a.name, t.sub FROM account AS a JOIN contact AS c ON c.parentcustomerid = a.accountid JOIN task AS t ON";
        var start = text.IndexOf("sub", StringComparison.Ordinal);
        Assert.Equal(("task", start, SqlAggregateKind.None), DataverseSqlCompiler.FindColumnCompletion(text, start + 3));
        const string prefix = "SELECT a.name FROM account AS a JOIN contact AS c ON c.parentcustomerid = a.accountid JOIN ta";
        Assert.Equal(prefix.Length - 2, DataverseSqlCompiler.FindTableCompletionStart(prefix));
    }

    [Fact]
    public void RecoversTheLeftJoinAliasBeforeOnIsComplete()
    {
        const string text = "SELECT a.name, c.full FROM account AS a LEFT OUTER JOIN contact AS c ON";
        int start = text.IndexOf("full", StringComparison.Ordinal);
        Assert.Equal(("contact", start, SqlAggregateKind.None), DataverseSqlCompiler.FindColumnCompletion(text, start + 4));
        const string prefix = "SELECT a.name FROM account AS a LEFT JOIN con";
        Assert.Equal(prefix.Length - 3, DataverseSqlCompiler.FindTableCompletionStart(prefix));
    }

    [Theory]
    [InlineData("JOIN task AS c ON c.regardingobjectid = a.accountid", "distinct names or aliases")]
    [InlineData("JOIN task AS t ON t.regardingobjectid = future.contactid", "earlier table")]
    [InlineData("JOIN task AS t ON a.accountid = c.contactid", "earlier table")]
    public void RejectsInvalidJoinScopes(string lastJoin, string message)
    {
        const string prefix = "SELECT a.name FROM account AS a JOIN contact AS c ON c.parentcustomerid = a.accountid ";
        Assert.Contains(message, Assert.Throws<DataverseSqlException>(() => DataverseSqlCompiler.Parse(prefix + lastJoin)).Message);
    }

    [Fact]
    public void EmitsOuterJoinsFromTheRootAndAnInnerJoinSource()
    {
        const string text = """
            SELECT a.name, c.fullname, u.fullname AS owner_name
            FROM account AS a
            LEFT JOIN contact AS c ON c.parentcustomerid = a.accountid
            INNER JOIN territory AS t ON a.territoryid = t.territoryid
            LEFT JOIN systemuser AS u ON u.systemuserid = t.managerid
            """;
        var query = DataverseSqlCompiler.Parse(text);
        var root = XElement.Parse(DataverseSqlCompiler.Emit(query, text.Length).FetchXml).Element("entity")!;
        var links = root.Elements("link-entity").ToArray();
        Assert.Equal(["outer", "inner"], links.Select(link => (string?)link.Attribute("link-type")));
        var nested = Assert.Single(links[1].Elements("link-entity"));
        Assert.Equal("u", (string?)nested.Attribute("alias"));
        Assert.Equal("outer", (string?)nested.Attribute("link-type"));
    }

    [Theory]
    [InlineData("INNER JOIN")]
    [InlineData("LEFT JOIN")]
    public void RejectsJoinsFromAnOptionalSource(string join)
    {
        var text = "SELECT a.name FROM account AS a LEFT JOIN contact AS c ON c.parentcustomerid = a.accountid " +
            join + " task AS t ON t.regardingobjectid = c.contactid";
        var error = Assert.Throws<DataverseSqlException>(() => DataverseSqlCompiler.Parse(text));
        Assert.Contains("Joining from a LEFT JOIN table", error.Message);
        Assert.Equal(text.LastIndexOf("c.contactid", StringComparison.Ordinal), error.Offset);
    }

    [Fact]
    public void RejectsQueriesBeyondTheFetchXmlJoinLimit()
    {
        const string prefix = "SELECT a.name FROM account AS a ";
        string joins = string.Concat(Enumerable.Range(1, 15).Select(i => $"JOIN contact AS c{i} ON c{i}.parentcustomerid = a.accountid "));
        Assert.Equal(15, DataverseSqlCompiler.Parse(prefix + joins).Joins.Length);
        Assert.Contains("at most 15", Assert.Throws<DataverseSqlException>(() => DataverseSqlCompiler.Parse(
            prefix + joins + "JOIN contact AS c16 ON c16.parentcustomerid = a.accountid")).Message);
    }
}
