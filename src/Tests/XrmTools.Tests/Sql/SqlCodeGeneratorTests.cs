namespace XrmTools.Tests.Sql;

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using XrmTools.Sql;
using Xunit;

public sealed class SqlCodeGeneratorTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GeneratedMethodSendsProjectionAliasOrderingAsSourceColumn(bool nullableEnabled)
    {
        var fetch = DataverseSqlCompiler.Compile("SELECT TOP (1) c.fullname AS contact_name FROM contact AS c ORDER BY CONTACT_NAME DESC");
        var plan = new SqlCodeGenerationPlan(new("contact", fetch.FetchXml, 1), []);
        var assembly = Compile(SqlCodeGenerator.Render(plan, "Contacts", "Sample"), nullableEnabled);
        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference => reference.Name.StartsWith("XrmTools"));
        var serviceType = assembly.GetType("ScriptedService", throwOnError: true);
        var service = Activator.CreateInstance(serviceType);
        serviceType.GetField("Limited").SetValue(service, true);
        var query = assembly.GetType("Sample.SqlQueries", throwOnError: true).GetMethod("QueryContacts");
        Assert.Single(((IEnumerable)query.Invoke(null, new[] { service })).Cast<object>());
        var xml = XElement.Parse(Assert.Single((List<string>)serviceType.GetField("Requests").GetValue(service)));
        var order = Assert.Single(xml.Descendants("order"));
        Assert.Equal("fullname", (string)order.Attribute("attribute"));
        Assert.Equal("true", (string)order.Attribute("descending"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GeneratedLookupFilterBindsGuidInScalarAndList(bool nullableEnabled)
    {
        const string fetch = """
            <fetch top="1"><entity name="contact"><attribute name="parentcustomerid" alias="customer" />
            <filter type="or"><condition attribute="parentcustomerid" operator="eq" value="" />
            <condition attribute="ownerid" operator="in"><value>00000000-0000-0000-0000-000000000001</value><value></value></condition>
            </filter></entity></fetch>
            """;
        var plan = new SqlCodeGenerationPlan(new("contact", fetch, 1),
            [new("id", "Uniqueidentifier", [0], [new(1, 1)])]);
        var assembly = Compile(SqlCodeGenerator.Render(plan, "Contacts", "Sample"), nullableEnabled);
        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference => reference.Name.StartsWith("XrmTools"));
        var serviceType = assembly.GetType("ScriptedService", throwOnError: true);
        var service = Activator.CreateInstance(serviceType);
        serviceType.GetField("Limited").SetValue(service, true);
        serviceType.GetField("LookupRows").SetValue(service, true);
        var query = assembly.GetType("Sample.SqlQueries", throwOnError: true).GetMethod("QueryContacts");
        var id = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var row = Assert.Single(((IEnumerable)query.Invoke(null, new object[] { service, id })).Cast<object>());
        var attributes = (IDictionary)row.GetType().GetProperty("Attributes").GetValue(row);
        Assert.Same(serviceType.GetField("LastLookup").GetValue(service),
            attributes["customer"].GetType().GetProperty("Value").GetValue(attributes["customer"]));
        var xml = XElement.Parse(Assert.Single((List<string>)serviceType.GetField("Requests").GetValue(service)));
        Assert.Equal(id.ToString("D"), (string)xml.Descendants("condition").First().Attribute("value"));
        Assert.Equal(id.ToString("D"), xml.Descendants("value").Last().Value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GeneratedWindowSkipsAndStopsAcrossPages(bool nullableEnabled)
    {
        var plan = new SqlCodeGenerationPlan(new("contact",
            "<fetch><entity name='contact'><attribute name='fullname' /><order attribute='contactid' /></entity></fetch>",
            null, new SqlWindow(1, 1)), []);
        var assembly = Compile(SqlCodeGenerator.Render(plan, "Contacts", "Sample"), nullableEnabled);
        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference => reference.Name.StartsWith("XrmTools"));
        var serviceType = assembly.GetType("ScriptedService", throwOnError: true);
        var service = Activator.CreateInstance(serviceType);
        var query = assembly.GetType("Sample.SqlQueries", throwOnError: true).GetMethod("QueryContacts");
        Assert.Single(((IEnumerable)query.Invoke(null, new[] { service })).Cast<object>());
        var requests = (List<string>)serviceType.GetField("Requests").GetValue(service);
        Assert.Equal(2, requests.Count);
        Assert.Equal("<cookie page='1' />", (string)XElement.Parse(requests[1]).Attribute("paging-cookie"));
    }

    [Fact]
    public void GeneratedWindowChecksSimplePagingLimitBeforeReturningFinalRow()
    {
        var plan = new SqlCodeGenerationPlan(new("contact",
            "<fetch><entity name='contact'><attribute name='fullname' /><order attribute='contactid' /></entity></fetch>",
            null, new SqlWindow(49999, 1)), []);
        var assembly = Compile(SqlCodeGenerator.Render(plan, "Contacts", "Sample"));
        var serviceType = assembly.GetType("ScriptedService", throwOnError: true);
        var service = Activator.CreateInstance(serviceType);
        serviceType.GetField("SimplePaging").SetValue(service, true);
        var query = assembly.GetType("Sample.SqlQueries", throwOnError: true).GetMethod("QueryContacts");

        var rows = ((IEnumerable)query.Invoke(null, new[] { service })).Cast<object>();
        Assert.Throws<InvalidOperationException>(() => rows.ToList());
        Assert.Equal(100, ((List<string>)serviceType.GetField("Requests").GetValue(service)).Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GeneratedJoinedWildcardKeepsQualifiedSdkValues(bool nullableEnabled)
    {
        const string fetch = """
            <fetch top="1"><entity name="contact"><attribute name="ownerid" alias="c.ownerid" />
            <link-entity name="systemuser" alias="u" link-type="outer"><attribute name="businessunitid" alias="u.businessunitid" /></link-entity>
            </entity></fetch>
            """;
        var plan = new SqlCodeGenerationPlan(new("contact", fetch, 1), []);
        var assembly = Compile(SqlCodeGenerator.Render(plan, "Contacts", "Sample"), nullableEnabled);
        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference => reference.Name.StartsWith("XrmTools"));
        var serviceType = assembly.GetType("ScriptedService", throwOnError: true);
        var service = Activator.CreateInstance(serviceType);
        serviceType.GetField("Limited").SetValue(service, true);
        serviceType.GetField("LookupRows").SetValue(service, true);
        var query = assembly.GetType("Sample.SqlQueries", throwOnError: true).GetMethod("QueryContacts");
        var row = Assert.Single(((IEnumerable)query.Invoke(null, new[] { service })).Cast<object>());
        var attributes = (IDictionary)row.GetType().GetProperty("Attributes").GetValue(row);
        foreach (var name in new[] { "c.ownerid", "u.businessunitid" })
            Assert.Same(serviceType.GetField("LastLookup").GetValue(service),
                attributes[name].GetType().GetProperty("Value").GetValue(attributes[name]));
        var xml = XElement.Parse(Assert.Single((List<string>)serviceType.GetField("Requests").GetValue(service)));
        Assert.Equal(new[] { "c.ownerid", "u.businessunitid" },
            xml.Descendants("attribute").Select(attribute => (string)attribute.Attribute("alias")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GeneratedWildcardPlanUsesExplicitAttributes(bool nullableEnabled)
    {
        const string fetch = """
            <fetch top="1"><entity name="contact"><attribute name="contactid" /><attribute name="fullname" />
            <attribute name="ownerid" /><attribute name="new_interests" /></entity></fetch>
            """;
        var plan = new SqlCodeGenerationPlan(new("contact", fetch, 1), []);
        var assembly = Compile(SqlCodeGenerator.Render(plan, "Contacts", "Sample"), nullableEnabled);
        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference => reference.Name.StartsWith("XrmTools"));
        var serviceType = assembly.GetType("ScriptedService", throwOnError: true);
        var service = Activator.CreateInstance(serviceType);
        serviceType.GetField("Limited").SetValue(service, true);
        var query = assembly.GetType("Sample.SqlQueries", throwOnError: true).GetMethod("QueryContacts");
        Assert.Single(((IEnumerable)query.Invoke(null, new[] { service })).Cast<object>());
        var xml = XElement.Parse(Assert.Single((List<string>)serviceType.GetField("Requests").GetValue(service)));
        Assert.Equal(new[] { "contactid", "fullname", "ownerid", "new_interests" },
            xml.Descendants("attribute").Select(attribute => (string)attribute.Attribute("name")));
        Assert.Empty(xml.Descendants("all-attributes"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GeneratedMethodReturnsSdkLookupAndAliasedLookupUnchanged(bool nullableEnabled)
    {
        var fetch = DataverseSqlCompiler.Compile("SELECT TOP (1) c.ownerid, c.parentcustomerid AS customer FROM contact AS c");
        var assembly = Compile(SqlCodeGenerator.Render(fetch, "Contacts", "Sample"), nullableEnabled);
        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference => reference.Name.StartsWith("XrmTools"));
        var serviceType = assembly.GetType("ScriptedService", throwOnError: true);
        var service = Activator.CreateInstance(serviceType);
        serviceType.GetField("Limited").SetValue(service, true);
        serviceType.GetField("LookupRows").SetValue(service, true);
        var query = assembly.GetType("Sample.SqlQueries", throwOnError: true).GetMethod("QueryContacts");
        var row = Assert.Single(((IEnumerable)query.Invoke(null, new[] { service })).Cast<object>());
        var attributes = (IDictionary)row.GetType().GetProperty("Attributes").GetValue(row);
        Assert.Same(serviceType.GetField("LastLookup").GetValue(service), attributes["ownerid"]);
        Assert.Same(serviceType.GetField("LastLookup").GetValue(service),
            attributes["customer"].GetType().GetProperty("Value").GetValue(attributes["customer"]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GeneratedMethodReturnsJoinedAliasedSdkLookupUnchanged(bool nullableEnabled)
    {
        const string sql = "SELECT TOP (1) c.fullname, u.businessunitid AS unit FROM contact AS c " +
            "LEFT JOIN systemuser AS u ON c.createdby = u.systemuserid";
        var fetch = DataverseSqlCompiler.Emit(DataverseSqlCompiler.Parse(sql), sql.Length);
        var assembly = Compile(SqlCodeGenerator.Render(fetch, "Contacts", "Sample"), nullableEnabled);
        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference => reference.Name.StartsWith("XrmTools"));
        var serviceType = assembly.GetType("ScriptedService", throwOnError: true);
        var service = Activator.CreateInstance(serviceType);
        serviceType.GetField("Limited").SetValue(service, true);
        serviceType.GetField("LookupRows").SetValue(service, true);
        var query = assembly.GetType("Sample.SqlQueries", throwOnError: true).GetMethod("QueryContacts");
        var row = Assert.Single(((IEnumerable)query.Invoke(null, new[] { service })).Cast<object>());
        var attributes = (IDictionary)row.GetType().GetProperty("Attributes").GetValue(row);
        Assert.Same(serviceType.GetField("LastLookup").GetValue(service),
            attributes["unit"].GetType().GetProperty("Value").GetValue(attributes["unit"]));
        var xml = XElement.Parse(Assert.Single((List<string>)serviceType.GetField("Requests").GetValue(service)));
        Assert.Equal("outer", (string)Assert.Single(xml.Descendants("link-entity")).Attribute("link-type"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GeneratedMethodReturnsSdkMultiChoiceValuesUnchanged(bool nullableEnabled)
    {
        var fetch = DataverseSqlCompiler.Compile("SELECT TOP (1) c.new_interests AS interests FROM contact AS c");
        var assembly = Compile(SqlCodeGenerator.Render(fetch, "Contacts", "Sample"), nullableEnabled);
        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference => reference.Name.StartsWith("XrmTools"));
        var serviceType = assembly.GetType("ScriptedService", throwOnError: true);
        var service = Activator.CreateInstance(serviceType);
        serviceType.GetField("Limited").SetValue(service, true);
        serviceType.GetField("ChoiceRows").SetValue(service, true);
        var query = assembly.GetType("Sample.SqlQueries", throwOnError: true).GetMethod("QueryContacts");
        var row = Assert.Single(((IEnumerable)query.Invoke(null, new[] { service })).Cast<object>());
        var attributes = (IDictionary)row.GetType().GetProperty("Attributes").GetValue(row);
        var aliased = attributes["interests"];
        var choices = aliased.GetType().GetProperty("Value").GetValue(aliased);
        Assert.Same(serviceType.GetField("LastChoice").GetValue(service), choices);
        Assert.Equal(new[] { 1, 2 }, ((IEnumerable)choices).Cast<object>().Select(option =>
            (int)option.GetType().GetProperty("Value").GetValue(option)));
    }

    [Fact]
    public void GeneratedMethodSendsMultiChoiceConditionsAndBindsEachValue()
    {
        const string fetch = """
            <fetch top="1"><entity name="contact"><attribute name="fullname" />
            <filter type="or"><condition attribute="new_interests" operator="contain-values"><value></value><value>2</value></condition>
            <condition attribute="new_interests" operator="not-contain-values"><value></value></condition></filter>
            </entity></fetch>
            """;
        var plan = new SqlCodeGenerationPlan(new("contact", fetch, 1),
            [new("interest", "Integer", [], [new(0, 0), new(1, 0)])]);
        var assembly = Compile(SqlCodeGenerator.Render(plan, "Contacts", "Sample"));
        var serviceType = assembly.GetType("ScriptedService", throwOnError: true);
        var service = Activator.CreateInstance(serviceType);
        serviceType.GetField("Limited").SetValue(service, true);
        var query = assembly.GetType("Sample.SqlQueries", throwOnError: true).GetMethod("QueryContacts");
        Assert.Single(((IEnumerable)query.Invoke(null, new object[] { service, 1 })).Cast<object>());
        var request = XElement.Parse(Assert.Single((List<string>)serviceType.GetField("Requests").GetValue(service)));
        var conditions = request.Descendants("condition").ToArray();
        Assert.Equal(new[] { "contain-values", "not-contain-values" }, conditions.Select(c => (string)c.Attribute("operator")));
        Assert.Equal(new[] { "1", "2" }, conditions[0].Elements("value").Select(value => value.Value));
        Assert.Equal(new[] { "1" }, conditions[1].Elements("value").Select(value => value.Value));
    }

    [Fact]
    public void GeneratedMethodBindsFiscalPeriodAndYearInOrder()
    {
        const string fetch = """
            <fetch top="1"><entity name="contact"><attribute name="fullname" />
            <filter><condition attribute="createdon" operator="this-fiscal-period" />
            <condition attribute="createdon" operator="in-fiscal-period-and-year"><value></value><value></value></condition>
            <condition attribute="createdon" operator="in-fiscal-period-and-year"><value>2</value><value></value></condition></filter>
            </entity></fetch>
            """;
        var plan = new SqlCodeGenerationPlan(new("contact", fetch, 1),
            [new("period", "BigInt", [], [new(1, 0)]), new("year", "BigInt", [], [new(1, 1), new(2, 1)])]);
        var assembly = Compile(SqlCodeGenerator.Render(plan, "Contacts", "Sample"));
        var serviceType = assembly.GetType("ScriptedService", throwOnError: true);
        var service = Activator.CreateInstance(serviceType);
        serviceType.GetField("Limited").SetValue(service, true);
        var query = assembly.GetType("Sample.SqlQueries", throwOnError: true).GetMethod("QueryContacts");
        Assert.Single(((IEnumerable)query.Invoke(null, new object[] { service, 3L, 2026L })).Cast<object>());
        var request = XElement.Parse(Assert.Single((List<string>)serviceType.GetField("Requests").GetValue(service)));
        var conditions = request.Descendants("condition").ToArray();
        Assert.Null(conditions[0].Attribute("value"));
        Assert.Equal("in-fiscal-period-and-year", (string)conditions[1].Attribute("operator"));
        Assert.Equal(new[] { "3", "2026" }, conditions[1].Elements("value").Select(value => value.Value));
        Assert.Equal(new[] { "2", "2026" }, conditions[2].Elements("value").Select(value => value.Value));
    }

    [Fact]
    public void GeneratedMethodSendsCurrentUserPredicatesThroughCallerService()
    {
        const string fetch = """
            <fetch top="1"><entity name="contact"><attribute name="fullname" />
            <filter type="or"><condition attribute="createdby" operator="eq-userid" />
            <condition attribute="ownerid" operator="eq-useroruserteams" /></filter>
            </entity></fetch>
            """;
        var plan = new SqlCodeGenerationPlan(new("contact", fetch, 1), []);
        var assembly = Compile(SqlCodeGenerator.Render(plan, "Contacts", "Sample"));
        var serviceType = assembly.GetType("ScriptedService", throwOnError: true);
        var first = Activator.CreateInstance(serviceType);
        var second = Activator.CreateInstance(serviceType);
        serviceType.GetField("Limited").SetValue(first, true);
        serviceType.GetField("Limited").SetValue(second, true);
        var query = assembly.GetType("Sample.SqlQueries", throwOnError: true).GetMethod("QueryContacts");
        foreach (var service in new[] { first, second })
        {
            Assert.Single(((IEnumerable)query.Invoke(null, new[] { service })).Cast<object>());
            var request = XElement.Parse(Assert.Single((List<string>)serviceType.GetField("Requests").GetValue(service)));
            var conditions = request.Descendants("condition").ToArray();
            Assert.Equal(new[] { "eq-userid", "eq-useroruserteams" }, conditions.Select(c => (string)c.Attribute("operator")));
            Assert.All(conditions, condition => Assert.Null(condition.Attribute("value")));
        }
    }

    [Fact]
    public void GeneratedMethodBindsRelativeDateCountAtRuntime()
    {
        const string fetch = """
            <fetch top="1"><entity name="contact"><attribute name="fullname" />
            <filter><condition attribute="createdon" operator="today" />
            <condition attribute="birthdate" operator="next-x-days" value="" /></filter>
            </entity></fetch>
            """;
        var plan = new SqlCodeGenerationPlan(new("contact", fetch, 1), [new("days", "BigInt", [1])]);
        var assembly = Compile(SqlCodeGenerator.Render(plan, "Contacts", "Sample"));
        var serviceType = assembly.GetType("ScriptedService", throwOnError: true);
        var service = Activator.CreateInstance(serviceType);
        serviceType.GetField("Limited").SetValue(service, true);
        var query = assembly.GetType("Sample.SqlQueries", throwOnError: true).GetMethod("QueryContacts");
        Assert.Single(((IEnumerable)query.Invoke(null, new object[] { service, 7L })).Cast<object>());
        var request = XElement.Parse(Assert.Single((List<string>)serviceType.GetField("Requests").GetValue(service)));
        var conditions = request.Descendants("condition").ToArray();
        Assert.Null(conditions[0].Attribute("value"));
        Assert.Equal("7", (string)conditions[1].Attribute("value"));
    }

    [Fact]
    public void GeneratedMethodPreservesColumnComparison()
    {
        const string fetch = """
            <fetch top="1"><entity name="contact"><attribute name="fullname" />
            <filter><condition attribute="createdon" operator="le" valueof="modifiedon" /></filter>
            </entity></fetch>
            """;
        var plan = new SqlCodeGenerationPlan(new("contact", fetch, 1), []);
        var assembly = Compile(SqlCodeGenerator.Render(plan, "Contacts", "Sample"));
        var serviceType = assembly.GetType("ScriptedService", throwOnError: true);
        var service = Activator.CreateInstance(serviceType);
        serviceType.GetField("Limited").SetValue(service, true);
        var query = assembly.GetType("Sample.SqlQueries", throwOnError: true).GetMethod("QueryContacts");
        Assert.Single(((IEnumerable)query.Invoke(null, new object[] { service })).Cast<object>());
        var request = XElement.Parse(Assert.Single((List<string>)serviceType.GetField("Requests").GetValue(service)));
        var condition = Assert.Single(request.Descendants("condition"));
        Assert.Equal("modifiedon", (string)condition.Attribute("valueof"));
        Assert.Null(condition.Attribute("value"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void CodeGenerationCanBeEnabledWhenNoCustomToolIsSet(string current)
    {
        Assert.True(SqlCodeGenerationSettings.CanToggle(current));
        Assert.Equal(SqlCodeGenerator.Name, SqlCodeGenerationSettings.NextGenerator(current));
    }

    [Theory]
    [InlineData("XrmTools SQL Generator")]
    [InlineData("xrmtools sql generator")]
    public void CodeGenerationCanBeDisabledWithoutReplacingAnotherTool(string current)
    {
        Assert.True(SqlCodeGenerationSettings.IsEnabled(current));
        Assert.Null(SqlCodeGenerationSettings.NextGenerator(current));
    }

    [Fact]
    public void CodeGenerationDoesNotReplaceAnotherCustomTool()
    {
        Assert.False(SqlCodeGenerationSettings.CanToggle("Another Generator"));
        Assert.Throws<InvalidOperationException>(() => SqlCodeGenerationSettings.NextGenerator("Another Generator"));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("Other.g.cs", true)]
    [InlineData("Other.g.cs", false)]
    public void CodeGenerationDoesNotReplaceUnrelatedOutput(string lastOutput, bool exists)
    {
        Assert.Throws<InvalidOperationException>(() => SqlCodeGenerationSettings.ValidateOutput("Query.g.cs", lastOutput, exists));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("query.g.cs", true)]
    [InlineData("query.g.cs", false)]
    public void CodeGenerationCanReuseItsOwnOutput(string lastOutput, bool exists)
    {
        SqlCodeGenerationSettings.ValidateOutput("Query.g.cs", lastOutput, exists);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisablingRemovesOwnedOutputOnlyAfterProjectRemoval(bool projectRemovalSucceeds)
    {
        var output = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".g.cs");
        File.WriteAllText(output, "generated");
        try
        {
            if (projectRemovalSucceeds)
                await SqlCodeGenerationSettings.RemoveOutputAsync(output, Path.GetFileName(output), () => Task.FromResult(true));
            else
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    SqlCodeGenerationSettings.RemoveOutputAsync(output, Path.GetFileName(output), () => Task.FromResult(false)));

            Assert.Equal(!projectRemovalSucceeds, File.Exists(output));
        }
        finally { File.Delete(output); }
    }

    [Fact]
    public async Task DisablingDoesNotRemoveUnownedOutput()
    {
        var output = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".g.cs");
        File.WriteAllText(output, "unrelated");
        bool removeCalled = false;
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                SqlCodeGenerationSettings.RemoveOutputAsync(output, null, () =>
                {
                    removeCalled = true;
                    return Task.FromResult(true);
                }));
            Assert.False(removeCalled);
            Assert.True(File.Exists(output));
        }
        finally { File.Delete(output); }
    }

    [Fact]
    public async Task DisablingAllowsMissingGeneratedOutput()
    {
        var output = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".g.cs");
        bool removeCalled = false;
        await SqlCodeGenerationSettings.RemoveOutputAsync(output, Path.GetFileName(output), () =>
        {
            removeCalled = true;
            return Task.FromResult(true);
        });
        Assert.False(removeCalled);
    }

    [Fact]
    public void GeneratedHavingFiltersAliasedMoneyAndKeepsPaging()
    {
        const string fetch = """
            <fetch aggregate="true"><entity name="account">
            <attribute name="revenue" alias="total" aggregate="sum" />
            </entity></fetch>
            """;
        var plan = new SqlCodeGenerationPlan(new("account", fetch, null), [new("Minimum", "Money", []), new("Maximum", "Money", [])],
            new(null, "and", null, Terms:
            [
                new("total", "ge", null, "minimum"),
                new(null, "or", null, Terms: [new("total", "lt", null, "Maximum"), new("total", "le", 1m)])
            ]));
        var assembly = Compile(SqlCodeGenerator.Render(plan, "AccountTotals", "Sample"));
        var serviceType = assembly.GetType("ScriptedService", throwOnError: true);
        var service = Activator.CreateInstance(serviceType);
        serviceType.GetField("HavingRows").SetValue(service, true);
        var query = assembly.GetType("Sample.SqlQueries", throwOnError: true).GetMethod("QueryAccountTotals");
        Assert.Single(((IEnumerable)query.Invoke(null, new object[] { service, 5m, 6m })).Cast<object>());
        var requests = (List<string>)serviceType.GetField("Requests").GetValue(service);
        Assert.Equal(new[] { "1", "2" }, requests.Select(request => (string)XElement.Parse(request).Attribute("page")));
    }

    [Fact]
    public void GeneratedMethodSerializesDatesByColumnBehavior()
    {
        const string fetch = """
            <fetch top="1"><entity name="account"><attribute name="name"/>
              <filter type="and"><condition attribute="createdon" operator="ge" value=""/>
                <condition attribute="birthday" operator="eq" value=""/>
                <condition attribute="localstart" operator="lt" value=""/></filter>
            </entity></fetch>
            """;
        var plan = new SqlCodeGenerationPlan(new("account", fetch, 1),
            [new("instant", "UserLocal", [0]), new("day", "DateOnly", [1]), new("wallClock", "TimeZoneIndependent", [2])]);
        var assembly = Compile(SqlCodeGenerator.Render(plan, "Dates", "Sample"));
        var serviceType = assembly.GetType("ScriptedService", throwOnError: true);
        var service = Activator.CreateInstance(serviceType);
        serviceType.GetField("Limited").SetValue(service, true);
        var query = assembly.GetType("Sample.SqlQueries", throwOnError: true).GetMethod("QueryDates");
        var instant = new DateTimeOffset(2026, 3, 1, 1, 0, 0, TimeSpan.FromHours(1));
        var wallClock = new DateTime(2026, 3, 1, 8, 30, 0, DateTimeKind.Unspecified);
        Assert.Single(((IEnumerable)query.Invoke(null, new object[] { service, instant, wallClock.Date, wallClock })).Cast<object>());
        var request = XElement.Parse(Assert.Single((List<string>)serviceType.GetField("Requests").GetValue(service)));
        Assert.Equal(new[] { "2026-03-01T00:00:00.0000000Z", "2026-03-01", "2026-03-01T08:30:00.0000000" },
            request.Descendants("condition").Select(condition => (string)condition.Attribute("value")));
        var invalid = (IEnumerable)query.Invoke(null, new object[] { service, instant, wallClock, wallClock });
        Assert.Throws<ArgumentException>(() => invalid.GetEnumerator().MoveNext());
    }

    [Fact]
    public void GeneratedAggregateKeepsFetchXmlAliasesAndRuntimeParameters()
    {
        const string fetch = """
            <fetch aggregate="true"><entity name="account">
            <attribute name="statecode" alias="state" groupby="true" />
            <attribute name="accountid" alias="total" aggregate="count" />
            <filter><condition attribute="statecode" operator="ge" value="" /></filter>
            <order alias="state" /></entity></fetch>
            """;
        var plan = new SqlCodeGenerationPlan(new("account", fetch, null), [new("minimum", "Integer", [0])]);
        var assembly = Compile(SqlCodeGenerator.Render(plan, "AccountCounts", "Sample"));
        var serviceType = assembly.GetType("ScriptedService", throwOnError: true);
        var service = Activator.CreateInstance(serviceType);
        serviceType.GetField("Limited").SetValue(service, true);
        var query = assembly.GetType("Sample.SqlQueries", throwOnError: true).GetMethod("QueryAccountCounts");
        Assert.Single(((IEnumerable)query.Invoke(null, new object[] { service, 0 })).Cast<object>());
        var request = XElement.Parse(Assert.Single((List<string>)serviceType.GetField("Requests").GetValue(service)));
        Assert.Equal("true", (string)request.Attribute("aggregate"));
        Assert.Equal(new[] { "state", "total" }, request.Descendants("attribute").Select(column => (string)column.Attribute("alias")));
        Assert.Equal("0", (string)request.Descendants("condition").Single().Attribute("value"));
    }

    [Theory]
    [InlineData(true, "\n")]
    [InlineData(false, "\r\n")]
    public void GeneratedFileUsesTheClosestRuleForTheOutputPath(bool hasOutputRule, string ending)
    {
        var root = Path.Combine(Path.GetTempPath(), "xrmtools-sql-" + Guid.NewGuid().ToString("N"));
        var folder = Directory.CreateDirectory(Path.Combine(root, "Queries"));
        try
        {
            File.WriteAllText(Path.Combine(root, ".editorconfig"), "root = true\n[*.cs]\nend_of_line = crlf\n");
            File.WriteAllText(Path.Combine(folder.FullName, ".editorconfig"),
                "[*.xsql]\nend_of_line = lf\n" + (hasOutputRule ? "[*.g.cs]\nend_of_line = lf\n" : ""));
            var input = Path.Combine(folder.FullName, "Query.xsql");
            File.WriteAllText(Path.ChangeExtension(input, ".g.cs"), "previous\rother\r");
            var plan = DataverseSqlCompiler.Compile("SELECT TOP 10 name FROM account");
            var output = Encoding.UTF8.GetString(SqlCodeGenerator.EncodeGeneratedSource(input, SqlCodeGenerator.Render(plan, "Query", "Sample")));
            Assert.Contains(ending, output);
            Assert.DoesNotContain("\r", output.Replace(ending, ""));
            Assert.DoesNotContain("\n", output.Replace(ending, ""));
            Compile(output);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(null, "\r\n")]
    [InlineData("previous\nother\n", "\n")]
    [InlineData("previous\nother\r\n", "\r\n")]
    public void PreservesConsistentOutputOrUsesWindowsDefault(string previous, string ending)
    {
        var root = Path.Combine(Path.GetTempPath(), "xrmtools-sql-" + Guid.NewGuid().ToString("N"));
        var folder = Directory.CreateDirectory(Path.Combine(root, "Queries"));
        try
        {
            File.WriteAllText(Path.Combine(root, ".editorconfig"), "[*.cs]\nend_of_line = lf\n");
            File.WriteAllText(Path.Combine(folder.FullName, ".editorconfig"), "root = true\n");
            var input = Path.Combine(folder.FullName, "Query.xsql");
            if (previous != null) File.WriteAllText(Path.ChangeExtension(input, ".g.cs"), previous);
            var output = SqlCodeGenerator.EncodeGeneratedSource(input, "one\r\ntwo\nthree\r");
            Assert.Equal("one" + ending + "two" + ending + "three" + ending, Encoding.UTF8.GetString(output));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GeneratedMethodBindsTypedParametersAtRuntime(bool limited)
    {
        var fetch = "<fetch" + (limited ? " top=\"1\"" : "") + "><entity name=\"account\"><attribute name=\"name\" />" +
            "<filter type=\"and\"><condition attribute=\"name\" operator=\"eq\" value=\"\" />" +
            "<condition attribute=\"statecode\" operator=\"eq\" value=\"\" />" +
            "<condition attribute=\"name\" operator=\"eq\" value=\"\" /></filter></entity></fetch>";
        var plan = new SqlCodeGenerationPlan(new("account", fetch, limited ? 1 : (int?)null),
            [new("name", "String", [0, 2]), new("state", "Integer", [1])]);
        var assembly = Compile(SqlCodeGenerator.Render(plan, "Accounts", "Sample"));
        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference => reference.Name.StartsWith("XrmTools"));
        var serviceType = assembly.GetType("ScriptedService", throwOnError: true);
        var service = Activator.CreateInstance(serviceType);
        serviceType.GetField("Limited").SetValue(service, limited);
        var query = assembly.GetType("Sample.SqlQueries", throwOnError: true).GetMethod("QueryAccounts");
        const string name = "O'Brien & <Sons> = '--\"";
        var rows = ((IEnumerable)query.Invoke(null, new object[] { service, name, 0 })).Cast<object>().ToArray();
        var requests = (List<string>)serviceType.GetField("Requests").GetValue(service);
        Assert.Equal(limited ? 1 : 2, rows.Length);
        foreach (var request in requests)
        {
            var conditions = XElement.Parse(request).Descendants("condition").ToArray();
            Assert.Equal(new[] { name, "0", name }, conditions.Select(c => (string)c.Attribute("value")));
        }
    }

    [Fact]
    public void GeneratedMethodBindsListAndScalarParametersInNestedFilters()
    {
        const string fetch = """
            <fetch top="1"><entity name="account"><attribute name="name" />
            <filter type="or"><condition attribute="name" operator="like" value="" />
            <filter type="and"><condition attribute="name" operator="in"><value> </value><value></value><value></value></condition>
            <condition attribute="name" operator="not-null" /></filter></filter></entity></fetch>
            """;
        var plan = new SqlCodeGenerationPlan(new("account", fetch, 1),
            [new("name", "String", [0], [new(1, 2)]), new("other", "String", [], [new(1, 1)])]);
        var assembly = Compile(SqlCodeGenerator.Render(plan, "Accounts", "Sample"));
        var serviceType = assembly.GetType("ScriptedService", throwOnError: true);
        var service = Activator.CreateInstance(serviceType);
        serviceType.GetField("Limited").SetValue(service, true);
        var query = assembly.GetType("Sample.SqlQueries", throwOnError: true).GetMethod("QueryAccounts");
        const string name = "O'Brien & <Sons>\r\nLine two[_]%";
        Assert.Single(((IEnumerable)query.Invoke(null, new object[] { service, name, "other" })).Cast<object>());
        var request = XElement.Parse(Assert.Single((List<string>)serviceType.GetField("Requests").GetValue(service)), LoadOptions.PreserveWhitespace);
        Assert.Equal("like", (string)request.Descendants("condition").First().Attribute("operator"));
        Assert.Equal(name, (string)request.Descendants("condition").First().Attribute("value"));
        Assert.Equal(new[] { " ", "other", name }, request.Descendants("value").Select(value => value.Value));
    }

    [Fact]
    public void GeneratedMethodKeepsUnaryNotGuardsAndParameterPositions()
    {
        const string fetch = """
            <fetch top="1"><entity name="account"><attribute name="name" /><filter type="and">
            <filter type="and"><condition attribute="statecode" operator="ne" value="" /><condition attribute="statecode" operator="not-null" /></filter>
            <filter type="and"><condition attribute="name" operator="not-like" value="" /><condition attribute="name" operator="not-null" /></filter>
            </filter></entity></fetch>
            """;
        var plan = new SqlCodeGenerationPlan(new("account", fetch, 1),
            [new("state", "Integer", [0]), new("pattern", "String", [2])]);
        var assembly = Compile(SqlCodeGenerator.Render(plan, "Accounts", "Sample"));
        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference => reference.Name.StartsWith("XrmTools"));
        var serviceType = assembly.GetType("ScriptedService", throwOnError: true);
        var service = Activator.CreateInstance(serviceType);
        serviceType.GetField("Limited").SetValue(service, true);
        var query = assembly.GetType("Sample.SqlQueries", throwOnError: true).GetMethod("QueryAccounts");
        Assert.Single(((IEnumerable)query.Invoke(null, new object[] { service, 0, "Test%" })).Cast<object>());
        var request = XElement.Parse(Assert.Single((List<string>)serviceType.GetField("Requests").GetValue(service)));
        var conditions = request.Descendants("condition").ToArray();
        Assert.Equal(new[] { "ne", "not-null", "not-like", "not-null" }, conditions.Select(c => (string)c.Attribute("operator")));
        Assert.Equal("0", (string)conditions[0].Attribute("value"));
        Assert.Equal("Test%", (string)conditions[2].Attribute("value"));
        Assert.Null(conditions[1].Attribute("value"));
        Assert.Null(conditions[3].Attribute("value"));
    }

    [Theory]
    [InlineData("any", true, false)]
    [InlineData("any", true, true)]
    [InlineData("not any", false, false)]
    [InlineData("not any", false, true)]
    public void GeneratedExistenceMethodPreservesFiltersAndBindsParameters(string linkType, bool limited, bool nullableEnabled)
    {
        var fetch = "<fetch" + (limited ? " top=\"1\"" : "") + """
            ><entity name="contact"><attribute name="fullname" /><filter type="and">
            <condition attribute="fullname" operator="eq" value="" />
            <link-entity name="task" from="regardingobjectid" to="contactid" link-type="
            """ + linkType + """
            "><filter type="and"><condition attribute="subject" operator="eq" value="" />
            <condition attribute="statecode" operator="in"><value>0</value><value></value></condition>
            </filter></link-entity><condition attribute="fullname" operator="eq" value="" />
            </filter></entity></fetch>
            """;
        var plan = new SqlCodeGenerationPlan(new("contact", fetch, limited ? 1 : (int?)null),
            [new("shared", "String", [0, 1]), new("state", "Integer", [], [new(2, 1)]), new("tail", "String", [3])]);
        var assembly = Compile(SqlCodeGenerator.Render(plan, "Contacts", "Sample"), nullableEnabled);
        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference => reference.Name.StartsWith("XrmTools"));
        var serviceType = assembly.GetType("ScriptedService", throwOnError: true);
        var service = Activator.CreateInstance(serviceType);
        serviceType.GetField("Limited").SetValue(service, limited);
        var query = assembly.GetType("Sample.SqlQueries", throwOnError: true).GetMethod("QueryContacts");
        const string shared = "A&B <test>";
        var rows = ((IEnumerable)query.Invoke(null, new object[] { service, shared, 1, "last" })).Cast<object>().ToArray();
        var requests = (List<string>)serviceType.GetField("Requests").GetValue(service);
        Assert.Equal(limited ? 1 : 2, rows.Length);
        Assert.Equal(limited ? 1 : 2, requests.Count);
        foreach (var request in requests)
        {
            var document = XElement.Parse(request);
            var link = Assert.Single(document.Descendants("link-entity"));
            Assert.Equal(linkType, (string)link.Attribute("link-type"));
            Assert.Equal("regardingobjectid", (string)link.Attribute("from"));
            Assert.Equal("contactid", (string)link.Attribute("to"));
            Assert.Empty(link.Elements("attribute"));
            var conditions = document.Descendants("condition").ToArray();
            Assert.Equal(shared, (string)conditions[0].Attribute("value"));
            Assert.Equal(shared, (string)conditions[1].Attribute("value"));
            Assert.Equal(new[] { "0", "1" }, conditions[2].Elements("value").Select(value => value.Value));
            Assert.Equal("last", (string)conditions[3].Attribute("value"));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GeneratedMethodCompilesWithoutXrmToolsAndExecutesThePlan(bool limited)
    {
        var plan = DataverseSqlCompiler.Compile(
            (limited ? "SELECT TOP 1 " : "SELECT ") + "name FROM account WHERE name = N'O''Brien & Sons'");
        var code = SqlCodeGenerator.Render(plan, "Active-Accounts", "Sample");
        var assembly = Compile(code);
        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference => reference.Name.StartsWith("XrmTools"));
        var serviceType = assembly.GetType("ScriptedService", throwOnError: true);
        var service = Activator.CreateInstance(serviceType);
        serviceType.GetField("Limited").SetValue(service, limited);
        var query = assembly.GetType("Sample.SqlQueries", throwOnError: true).GetMethod("QueryActive_Accounts");

        var rows = ((IEnumerable)query.Invoke(null, new[] { service })).Cast<object>().ToArray();
        var requests = (List<string>)serviceType.GetField("Requests").GetValue(service);
        Assert.Equal(limited ? 1 : 2, rows.Length);
        if (limited)
        {
            Assert.Equal(plan.FetchXml, Assert.Single(requests));
        }
        else
        {
            Assert.Equal(2, requests.Count);
            var first = XElement.Parse(requests[0]);
            var second = XElement.Parse(requests[1]);
            Assert.Equal("1", (string)first.Attribute("page"));
            Assert.Equal("2", (string)second.Attribute("page"));
            Assert.Equal("<cookie page='1' />", (string)second.Attribute("paging-cookie"));
            Assert.True(XNode.DeepEquals(XElement.Parse(plan.FetchXml).Element("entity"), second.Element("entity")));
        }
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    public void GeneratedCodeHasConsistentIndentation(bool hasNamespace, bool limited, bool hasParameters)
    {
        var fetch = "<fetch" + (limited ? " top=\"1\"" : "") +
            "><entity name=\"account\"><attribute name=\"name\" />" +
            (hasParameters ? "<filter><condition attribute=\"name\" operator=\"eq\" value=\"\" /></filter>" : "") +
            "</entity></fetch>";
        var plan = new SqlCodeGenerationPlan(new("account", fetch, limited ? 1 : (int?)null),
            hasParameters ? [new("name", "String", [0])] : []);
        var code = SqlCodeGenerator.Render(plan, "Query1", hasNamespace ? "Sample" : null);
        var syntax = CSharpSyntaxTree.ParseText(code).GetRoot();
        var sqlClass = syntax.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax>().Single();
        var method = sqlClass.Members.OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>().Single();
        int classIndent = hasNamespace ? 4 : 0;
        Assert.Equal(classIndent, Indentation(sqlClass.GetFirstToken().SpanStart));
        Assert.Equal(classIndent + 4, Indentation(method.GetFirstToken().SpanStart));
        Assert.All(method.Body.Statements, statement =>
            Assert.Equal(classIndent + 8, Indentation(statement.GetFirstToken().SpanStart)));
        Compile(code);

        int Indentation(int offset)
        {
            int lineStart = code.LastIndexOf('\n', offset - 1) + 1;
            return offset - lineStart;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GeneratedDistinctMethodPreservesDistinctPaging(bool nullableEnabled)
    {
        const string fetch = """
            <fetch distinct="true" useraworderby="true"><entity name="account"><attribute name="name" />
            <link-entity name="contact" from="parentcustomerid" to="accountid" link-type="inner" alias="c">
            <attribute name="fullname" alias="fullname" /></link-entity>
            <order attribute="name" descending="false" /><order attribute="fullname" descending="false" entityname="c" />
            </entity></fetch>
            """;
        var plan = new SqlCodeGenerationPlan(new("account", fetch, null), []);
        var assembly = Compile(SqlCodeGenerator.Render(plan, "Distinct", "Sample"), nullableEnabled);
        var serviceType = assembly.GetType("ScriptedService", throwOnError: true);
        var service = Activator.CreateInstance(serviceType);
        var method = assembly.GetType("Sample.SqlQueries", throwOnError: true).GetMethod("QueryDistinct");
        Assert.Equal(2, ((IEnumerable)method.Invoke(null, new[] { service })).Cast<object>().Count());
        var requests = (List<string>)serviceType.GetField("Requests").GetValue(service);
        Assert.Equal(2, requests.Count);
        foreach (var request in requests)
        {
            var xml = XElement.Parse(request);
            Assert.Equal("true", (string)xml.Attribute("distinct"));
            Assert.Equal(new[] { "name", "fullname" }, xml.Descendants("attribute").Select(attribute => (string)attribute.Attribute("name")));
            Assert.Equal(new[] { "name", "fullname" }, xml.Descendants("order").Select(order => (string)order.Attribute("attribute")));
        }
    }

    private static Assembly Compile(string generated, bool nullableEnabled = false)
    {
        var parseOptions = new CSharpParseOptions(nullableEnabled ? LanguageVersion.CSharp8 : LanguageVersion.CSharp7_3);
        var references = new[] { typeof(object), typeof(Enumerable), typeof(XElement), typeof(XmlReader) }
            .Select(type => MetadataReference.CreateFromFile(type.Assembly.Location));
        var compilation = CSharpCompilation.Create("GeneratedSql" + Guid.NewGuid().ToString("N"),
            new[] { CSharpSyntaxTree.ParseText(nullableEnabled ? "#nullable enable\n" + generated : generated, parseOptions),
                CSharpSyntaxTree.ParseText(DataverseContract, parseOptions) },
            references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var output = new MemoryStream();
        var result = compilation.Emit(output);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        if (nullableEnabled)
            Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Warning &&
                diagnostic.Id.StartsWith("CS86", StringComparison.Ordinal));
        return Assembly.Load(output.ToArray());
    }

    private const string DataverseContract = """
        using System.Collections.Generic;
        using Microsoft.Xrm.Sdk;
        using Microsoft.Xrm.Sdk.Query;

        namespace Microsoft.Xrm.Sdk
        {
            public interface IOrganizationService
            {
                EntityCollection RetrieveMultiple(QueryBase query);
            }

            public sealed class Entity
            {
                public Dictionary<string, object> Attributes { get; } = new Dictionary<string, object>();
            }
            public sealed class AliasedValue
            {
                public AliasedValue(object value) { Value = value; }
                public object Value { get; }
            }
            public sealed class Money
            {
                public Money(decimal value) { Value = value; }
                public decimal Value { get; }
            }
            public sealed class OptionSetValue
            {
                public OptionSetValue(int value) { Value = value; }
                public int Value { get; }
            }
            public sealed class OptionSetValueCollection : List<OptionSetValue> { }
            public sealed class EntityReference
            {
                public EntityReference(string logicalName, System.Guid id) { LogicalName = logicalName; Id = id; }
                public string LogicalName { get; }
                public System.Guid Id { get; }
            }

            public sealed class EntityCollection
            {
                public List<Entity> Entities { get; } = new List<Entity>();
                public bool MoreRecords { get; set; }
                public string PagingCookie { get; set; }
            }
        }

        namespace Microsoft.Xrm.Sdk.Query
        {
            public abstract class QueryBase { }

            public sealed class FetchExpression : QueryBase
            {
                public FetchExpression(string query) { Query = query; }
                public string Query { get; }
            }
        }

        public sealed class ScriptedService : IOrganizationService
        {
            public readonly List<string> Requests = new List<string>();
            public bool Limited;
            public bool SimplePaging;
            public bool HavingRows;
            public bool ChoiceRows;
            public object LastChoice;
            public bool LookupRows;
            public object LastLookup;

            public EntityCollection RetrieveMultiple(QueryBase query)
            {
                Requests.Add(((FetchExpression)query).Query);
                if (SimplePaging)
                {
                    var simplePage = new EntityCollection { MoreRecords = true };
                    for (int i = 0; i < 500; i++) simplePage.Entities.Add(new Entity());
                    return simplePage;
                }
                var more = !Limited && Requests.Count == 1;
                var page = new EntityCollection { MoreRecords = more, PagingCookie = more ? "<cookie page='1' />" : null };
                var row = new Entity();
                if (HavingRows) row.Attributes["total"] = new AliasedValue(new Money(more ? 1m : 5m));
                if (ChoiceRows)
                {
                    var choices = new OptionSetValueCollection { new OptionSetValue(1), new OptionSetValue(2) };
                    LastChoice = choices;
                    row.Attributes["interests"] = new AliasedValue(choices);
                }
                if (LookupRows)
                {
                    var reference = new EntityReference("account", System.Guid.Parse("00000000-0000-0000-0000-000000000001"));
                    LastLookup = reference;
                    row.Attributes["ownerid"] = reference;
                    row.Attributes["customer"] = new AliasedValue(reference);
                    row.Attributes["unit"] = new AliasedValue(reference);
                    row.Attributes["c.ownerid"] = new AliasedValue(reference);
                    row.Attributes["u.businessunitid"] = new AliasedValue(reference);
                }
                page.Entities.Add(row);
                return page;
            }
        }
        """;
}
