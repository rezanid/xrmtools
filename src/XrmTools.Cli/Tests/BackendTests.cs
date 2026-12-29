using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using XrmTools.Cli.TestSupport;
using XrmTools.Connections;
using XrmTools.Environments;
using XrmTools.Sql;

namespace XrmTools.Cli.Tests;

public sealed class BackendTests
{
    private const string Accounts = DataverseWebApi.ApiRoot + "accounts";

    [Fact]
    public async Task JoinedWildcardEditorAndGeneratorUseTheSameProjection()
    {
        int optionReads = 0;
        await using var backend = await CreateHarnessAsync((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var content = path.Contains("MultiSelectPicklistAttributeMetadata", StringComparison.Ordinal)
                ? Options() : path.Contains("EntityDefinitions", StringComparison.Ordinal) ? Metadata(path) : """
                {"value":[{"c.contactid":"00000000-0000-0000-0000-000000000001","a.new_tags":"1"}]}
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(content, Encoding.UTF8, "application/json")
            });

            string Options()
            {
                optionReads++;
                return """{"OptionSet":{"Options":[{"Value":1,"Label":{"UserLocalizedLabel":{"Label":"Art"}}}]}}""";
            }

            static string Metadata(string path) => path.Contains("LogicalName='contact'", StringComparison.Ordinal) ? """
                {"EntitySetName":"contacts","PrimaryIdAttribute":"contactid","Attributes":[
                 {"LogicalName":"contactid","AttributeType":"Uniqueidentifier","IsValidForRead":true},
                 {"LogicalName":"parentcustomerid","AttributeType":"Customer","IsValidForRead":true}],
                 "ManyToOneRelationships":[{"ReferencedEntity":"account","ReferencedAttribute":"accountid",
                  "ReferencingEntity":"contact","ReferencingAttribute":"parentcustomerid"}]}
                """ : """
                {"EntitySetName":"accounts","PrimaryIdAttribute":"accountid","Attributes":[
                 {"LogicalName":"accountid","AttributeType":"Uniqueidentifier","IsValidForRead":true},
                 {"LogicalName":"name","AttributeType":"String","IsValidForRead":true},
                 {"LogicalName":"new_tags","AttributeTypeName":{"Value":"MultiSelectPicklistType"},"IsValidForRead":true}]}
                """;
        });
        var request = new BackendRequest
        {
            Operation = "sql.plan", ProfileId = backend.ProfileId,
            Sql = "SELECT TOP (10) c.*, a.* FROM contact AS c LEFT JOIN account AS a ON c.parentcustomerid = a.accountid"
        };
        var plan = Assert.IsType<Sql.SqlPreparedQuery>((await backend.CallAsync(request)).SqlPlan);
        var preview = Assert.IsType<Sql.SqlPreparedQuery>((await backend.CallAsync(request with { SqlFormatFetchXml = true })).SqlPlan);
        var generated = Assert.IsType<SqlCodeGenerationPlan>((await backend.CallAsync(request with { SqlCodeGeneration = true })).SqlCodePlan);
        var expected = new[] { "c.contactid", "c.parentcustomerid", "a.accountid", "a.name", "a.new_tags" };
        Assert.Equal(expected, plan.Columns.Select(column => column.Name));
        foreach (var xml in new[] { plan.Translation.FetchXml, preview.Translation.FetchXml, generated.Translation.FetchXml })
            Assert.Equal(expected, XElement.Parse(xml).Descendants("attribute").Select(attribute => (string?)attribute.Attribute("alias")));
        Assert.Equal(1, optionReads);
        using var output = new MemoryStream();
        Assert.Equal(200, await backend.TransferAsync(new BackendRequest
        {
            Operation = "sql.page", ProfileId = backend.ProfileId, EntitySet = plan.EntitySet,
            FetchXml = plan.Translation.FetchXml, SqlColumns = plan.Columns
        }, null, output));
        using var json = JsonDocument.Parse(output.ToArray());
        var row = json.RootElement.GetProperty("rows")[0];
        Assert.Equal([1], row.GetProperty("a.new_tags").EnumerateArray().Select(value => value.GetInt32()));
        Assert.Equal("Art", row.GetProperty("a.new_tags@OData.Community.Display.V1.FormattedValue").GetString());
    }

    [Fact]
    public async Task WildcardEditorAndGeneratorUseExpandedChoiceSources()
    {
        int optionReads = 0;
        await using var backend = await CreateHarnessAsync((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("MultiSelectPicklistAttributeMetadata", StringComparison.Ordinal))
            {
                optionReads++;
                return Task.FromResult(Json("""{"OptionSet":{"Options":[{"Value":1,"Label":{"UserLocalizedLabel":{"Label":"Art"}}}]}}"""));
            }
            if (path.Contains("EntityDefinitions", StringComparison.Ordinal))
                return Task.FromResult(Json("""
                    {"EntitySetName":"contacts","PrimaryIdAttribute":"contactid","Attributes":[
                     {"LogicalName":"contactid","AttributeType":"Uniqueidentifier","IsValidForRead":true},
                     {"LogicalName":"new_interests","AttributeTypeName":{"Value":"MultiSelectPicklistType"},"IsValidForRead":true},
                     {"LogicalName":"fullname","AttributeType":"String","IsValidForRead":true}]}
                    """));
            return Task.FromResult(Json("""{"value":[{"fullname":"A","new_interests":"1","extra":"A"}]}"""));
        });
        var request = new BackendRequest
        {
            Operation = "sql.plan", ProfileId = backend.ProfileId,
            Sql = "SELECT c.*, c.fullname AS extra FROM contact AS c"
        };
        var reply = await backend.CallAsync(request);
        var plan = Assert.IsType<Sql.SqlPreparedQuery>(reply.SqlPlan);
        Assert.Equal(["contactid", "fullname", "new_interests", "extra"], plan.Columns.Select(column => column.Name));
        Assert.Equal(1, optionReads);
        using var output = new MemoryStream();
        Assert.Equal(200, await backend.TransferAsync(new BackendRequest
        {
            Operation = "sql.page", ProfileId = backend.ProfileId, EntitySet = plan.EntitySet,
            FetchXml = plan.Translation.FetchXml, SqlColumns = plan.Columns
        }, null, output));
        using var json = JsonDocument.Parse(output.ToArray());
        Assert.Equal("Art", json.RootElement.GetProperty("rows")[0]
            .GetProperty("new_interests@OData.Community.Display.V1.FormattedValue").GetString());
        var preview = Assert.IsType<Sql.SqlPreparedQuery>((await backend.CallAsync(request with { SqlFormatFetchXml = true })).SqlPlan);
        Assert.Equal(["contactid", "fullname", "new_interests", "fullname"],
            XElement.Parse(preview.Translation.FetchXml).Descendants("attribute").Select(attribute => (string?)attribute.Attribute("name")));
        var generated = Assert.IsType<SqlCodeGenerationPlan>((await backend.CallAsync(request with { SqlCodeGeneration = true })).SqlCodePlan);
        Assert.Equal(["contactid", "fullname", "new_interests", "fullname"],
            XElement.Parse(generated.Translation.FetchXml).Descendants("attribute").Select(attribute => (string?)attribute.Attribute("name")));
        Assert.Equal(1, optionReads);

        static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(content, Encoding.UTF8, "application/json")
        };
    }

    [Fact]
    public async Task SqlEditorProjectsLookupAnnotationsWithoutAdditionalRequests()
    {
        int dataRequests = 0, metadataRequests = 0;
        await using var backend = await CreateHarnessAsync((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("EntityDefinitions", StringComparison.Ordinal))
            {
                metadataRequests++;
                return Task.FromResult(Json("""
                    {"EntitySetName":"contacts","PrimaryIdAttribute":"contactid","Attributes":[
                     {"LogicalName":"contactid","AttributeType":"Uniqueidentifier"},
                     {"LogicalName":"fullname","AttributeType":"String"},
                     {"LogicalName":"parentcustomerid","AttributeType":"Customer"},
                     {"LogicalName":"ownerid","AttributeType":"Owner"}]}
                    """));
            }
            dataRequests++;
            Assert.Contains("Microsoft.Dynamics.CRM.lookuplogicalname", request.Headers.GetValues("Prefer").Single());
            return Task.FromResult(Json("""
                {"value":[{"fullname":"One","customer":"00000000-0000-0000-0000-000000000001",
                 "customer@Microsoft.Dynamics.CRM.lookuplogicalname":"account",
                 "customer@OData.Community.Display.V1.FormattedValue":"A company",
                 "owner":"00000000-0000-0000-0000-000000000002",
                 "owner@Microsoft.Dynamics.CRM.lookuplogicalname":"team"},{"fullname":"Empty"}]}
                """));
        });
        var reply = await backend.CallAsync(new BackendRequest
        {
            Operation = "sql.plan", ProfileId = backend.ProfileId,
            Sql = "SELECT c.fullname, c.parentcustomerid AS customer, c.ownerid AS owner FROM contact AS c"
        });
        var plan = Assert.IsType<Sql.SqlPreparedQuery>(reply.SqlPlan);
        using var output = new MemoryStream();
        Assert.Equal(200, await backend.TransferAsync(new BackendRequest
        {
            Operation = "sql.page", ProfileId = backend.ProfileId, EntitySet = plan.EntitySet,
            FetchXml = plan.Translation.FetchXml, SqlColumns = plan.Columns
        }, null, output));
        using var json = JsonDocument.Parse(output.ToArray());
        var rows = json.RootElement.GetProperty("rows");
        Assert.Equal("A company", rows[0].GetProperty("customer@OData.Community.Display.V1.FormattedValue").GetString());
        Assert.Equal("account", rows[0].GetProperty("customer").GetProperty("logicalName").GetString());
        Assert.Equal("team", rows[0].GetProperty("owner").GetProperty("logicalName").GetString());
        Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("customer").ValueKind);
        Assert.Equal(1, metadataRequests);
        Assert.Equal(1, dataRequests);

        static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(content, Encoding.UTF8, "application/json")
        };
    }

    [Fact]
    public async Task SqlCodeGenerationPlansJoinedLookupProjection()
    {
        await using var backend = await CreateHarnessAsync((request, _) =>
        {
            var contact = request.RequestUri!.AbsolutePath.Contains("EntityDefinitions(LogicalName='contact')", StringComparison.Ordinal);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(contact ? """
                    {"EntitySetName":"contacts","PrimaryIdAttribute":"contactid","Attributes":[
                     {"LogicalName":"contactid","AttributeType":"Uniqueidentifier"},
                     {"LogicalName":"fullname","AttributeType":"String"}],
                     "ManyToOneRelationships":[{"ReferencedEntity":"account","ReferencedAttribute":"accountid",
                      "ReferencingEntity":"contact","ReferencingAttribute":"parentcustomerid"}]}
                    """ : """
                    {"EntitySetName":"accounts","PrimaryIdAttribute":"accountid","Attributes":[
                     {"LogicalName":"accountid","AttributeType":"Uniqueidentifier"},
                     {"LogicalName":"primarycontactid","AttributeType":"Lookup"}]}
                    """, Encoding.UTF8, "application/json")
            });
        });
        var reply = await backend.CallAsync(new BackendRequest
        {
            Operation = "sql.plan", ProfileId = backend.ProfileId, SqlCodeGeneration = true,
            Sql = "SELECT TOP 1 c.fullname, a.primarycontactid AS manager FROM contact AS c " +
                  "LEFT JOIN account AS a ON c.parentcustomerid = a.accountid"
        });
        var plan = Assert.IsType<SqlCodeGenerationPlan>(reply.SqlCodePlan);
        var link = Assert.Single(XElement.Parse(plan.Translation.FetchXml).Descendants("link-entity"));
        Assert.Equal("outer", (string?)link.Attribute("link-type"));
        Assert.Equal("manager", (string?)link.Element("attribute")!.Attribute("alias"));
    }

    [Fact]
    public async Task SqlEditorLoadsChoiceLabelsOnceAndProjectsThemForEveryPage()
    {
        int optionLoads = 0, pageLoads = 0;
        await using var backend = await CreateHarnessAsync((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("MultiSelectPicklistAttributeMetadata", StringComparison.Ordinal))
            {
                optionLoads++;
                return Task.FromResult(Json("""
                    {"OptionSet":{"Options":[{"Value":1,"Label":{"UserLocalizedLabel":{"Label":"Art"}}},
                                               {"Value":2,"Label":{"UserLocalizedLabel":{"Label":"Music"}}}]}}
                    """));
            }
            if (path.Contains("EntityDefinitions", StringComparison.Ordinal))
                return Task.FromResult(Json("""
                    {"EntitySetName":"contacts","PrimaryIdAttribute":"contactid","Attributes":[
                      {"LogicalName":"contactid","AttributeType":"Uniqueidentifier"},
                      {"LogicalName":"fullname","AttributeType":"String"},
                      {"LogicalName":"new_interests","AttributeType":"Virtual","AttributeTypeName":{"Value":"MultiSelectPicklistType"}}]}
                    """));
            pageLoads++;
            return Task.FromResult(Json(pageLoads == 1
                ? """{"value":[{"fullname":"One","interests":"1"},{"fullname":"Both","interests":"1,2,99"}]}"""
                : """{"value":[{"fullname":"Empty"}]}"""));
        });
        var planReply = await backend.CallAsync(new BackendRequest
        {
            Operation = "sql.plan", ProfileId = backend.ProfileId,
            Sql = "SELECT c.fullname, c.new_interests AS interests FROM contact AS c WHERE CONTAINS_CHOICES(c.new_interests, 1)"
        });
        var plan = Assert.IsType<Sql.SqlPreparedQuery>(planReply.SqlPlan);
        Assert.Equal(1, optionLoads);
        async Task<JsonDocument> PageAsync()
        {
            using var output = new MemoryStream();
            Assert.Equal(200, await backend.TransferAsync(new BackendRequest
            {
                Operation = "sql.page", ProfileId = backend.ProfileId, EntitySet = plan.EntitySet,
                FetchXml = plan.Translation.FetchXml, SqlColumns = plan.Columns
            }, null, output));
            return JsonDocument.Parse(output.ToArray());
        }
        using var first = await PageAsync();
        var rows = first.RootElement.GetProperty("rows");
        Assert.Equal([1], rows[0].GetProperty("interests").EnumerateArray().Select(value => value.GetInt32()));
        Assert.Equal([1, 2, 99], rows[1].GetProperty("interests").EnumerateArray().Select(value => value.GetInt32()));
        Assert.Equal("Art; Music; 99", rows[1].GetProperty("interests@OData.Community.Display.V1.FormattedValue").GetString());
        using var second = await PageAsync();
        Assert.Equal(JsonValueKind.Null, second.RootElement.GetProperty("rows")[0].GetProperty("interests").ValueKind);
        Assert.Equal(1, optionLoads);
        Assert.Equal(2, pageLoads);

        static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(content, Encoding.UTF8, "application/json")
        };
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SqlEditorRestoresColumnsFromQualifiedKeysAndAliases(bool nested, bool includeOption)
    {
        await using var backend = await CreateHarnessAsync((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("EntityDefinitions(LogicalName='ber_category')", StringComparison.Ordinal))
                return Task.FromResult(Json("""
                    {"EntitySetName":"ber_categories","PrimaryIdAttribute":"ber_categoryid",
                     "Attributes":[{"LogicalName":"ber_s_title","AttributeType":"String"}]}
                    """));
            if (path.Contains("EntityDefinitions(LogicalName='ber_question')", StringComparison.Ordinal))
                return Task.FromResult(Json("""
                    {"EntitySetName":"ber_questions","PrimaryIdAttribute":"ber_questionid",
                     "Attributes":[{"LogicalName":"ber_s_label","AttributeType":"String"}],
                     "ManyToOneRelationships":[{"ReferencedEntity":"ber_category","ReferencedAttribute":"ber_categoryid",
                      "ReferencingEntity":"ber_question","ReferencingAttribute":"ber_lk_category"}]}
                    """));
            if (path.Contains("EntityDefinitions(LogicalName='ber_response')", StringComparison.Ordinal))
                return Task.FromResult(Json("""
                    {"EntitySetName":"ber_responses","PrimaryIdAttribute":"ber_responseid",
                     "Attributes":[{"LogicalName":"ber_s_textvalue","AttributeType":"String"},
                                   {"LogicalName":"ber_responseid","AttributeType":"Uniqueidentifier"}],
                     "ManyToOneRelationships":[{"ReferencedEntity":"ber_question","ReferencedAttribute":"ber_questionid",
                      "ReferencingEntity":"ber_response","ReferencingAttribute":"ber_lk_question"}]}
                    """));
            if (path.Contains("EntityDefinitions(LogicalName='ber_option')", StringComparison.Ordinal))
                return Task.FromResult(Json("""
                    {"EntitySetName":"ber_options","PrimaryIdAttribute":"ber_optionid",
                     "Attributes":[{"LogicalName":"ber_s_label","AttributeType":"String"}],
                     "ManyToOneRelationships":[{"ReferencedEntity":"ber_question","ReferencedAttribute":"ber_questionid",
                      "ReferencingEntity":"ber_option","ReferencingAttribute":"ber_lk_question"}]}
                    """));

            if (nested)
            {
                Assert.EndsWith("/ber_categories", path);
                var entity = XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..])).Element("entity")!;
                var question = Assert.Single(entity.Elements("link-entity"));
                Assert.Equal("q", (string?)question.Attribute("alias"));
                if (includeOption)
                {
                    Assert.Equal("question_label", (string?)question.Element("attribute")!.Attribute("alias"));
                    var option = Assert.Single(question.Elements("link-entity"), link => (string?)link.Attribute("alias") == "o");
                    Assert.Equal("option_label", (string?)option.Element("attribute")!.Attribute("alias"));
                    return Task.FromResult(Json("""
                        {"value":[{"ber_s_title":"Category A","question_label":"Question A",
                                   "r_x002e_ber_responseid":"53f868bb-91f9-4ad0-8274-9f4f051e0592",
                                   "o_x002e_ber_s_label":"Option A"}]}
                        """));
                }
                Assert.Null(question.Element("attribute")!.Attribute("alias"));
                var response = Assert.Single(question.Elements("link-entity"));
                Assert.Equal("r", (string?)response.Attribute("alias"));
                Assert.Null(response.Element("attribute")!.Attribute("alias"));
                return Task.FromResult(Json("""
                    {"value":[{"ber_s_title":"Category A","q_x002e_ber_s_label":"Question A","r_x002e_ber_s_textvalue":"Response A"},
                              {"ber_s_title":"Category B","q.ber_s_label":"Question B"}]}
                    """));
            }
            Assert.EndsWith("/ber_questions", path);
            var link = Assert.Single(XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..])).Descendants("link-entity"));
            Assert.Equal("cat", (string?)link.Attribute("alias"));
            Assert.Null(link.Element("attribute")!.Attribute("alias"));
            return Task.FromResult(Json("""
                {"value":[{"cat_x002e_ber_s_title":"Category A","ber_questionid":"ignored"},
                          {"cat.ber_s_title":"Category B"},
                          {"ber_s_title":"Do not substitute an unqualified value"}]}
                """));
        });
        var planRequest = new BackendRequest
        {
            Operation = "sql.plan", ProfileId = backend.ProfileId,
            Sql = includeOption ? """
                SELECT cat.ber_s_title, q.ber_s_label AS question_label, r.ber_responseid, o.ber_s_label AS option_label
                FROM ber_category AS cat
                INNER JOIN ber_question AS q ON cat.ber_categoryid = q.ber_lk_category
                INNER JOIN ber_response AS r ON q.ber_questionid = r.ber_lk_question
                INNER JOIN ber_option AS o ON q.ber_questionid = o.ber_lk_question
                """ : nested ? """
                SELECT cat.ber_s_title, q.ber_s_label, r.ber_s_textvalue
                FROM ber_category AS cat
                INNER JOIN ber_question AS q ON cat.ber_categoryid = q.ber_lk_category
                INNER JOIN ber_response AS r ON q.ber_questionid = r.ber_lk_question
                """ : """
                SELECT cat.ber_s_title
                FROM ber_category AS cat
                INNER JOIN ber_question AS q ON cat.ber_categoryid = q.ber_lk_category
                """
        };
        var planReply = await backend.CallAsync(planRequest);
        var plan = Assert.IsType<Sql.SqlPreparedQuery>(planReply.SqlPlan);
        using var output = new MemoryStream();
        Assert.Equal(200, await backend.TransferAsync(new()
        {
            Operation = "sql.page", ProfileId = backend.ProfileId, EntitySet = plan.EntitySet,
            FetchXml = plan.Translation.FetchXml, Columns = plan.Columns.Select(column => column.Name).ToArray()
        }, null, output));
        using var result = JsonDocument.Parse(output.ToArray());
        if (includeOption)
        {
            var row = Assert.Single(result.RootElement.GetProperty("rows").EnumerateArray());
            Assert.Equal(["ber_s_title", "question_label", "ber_responseid", "option_label"], row.EnumerateObject().Select(column => column.Name));
            Assert.Equal("Question A", row.GetProperty("question_label").GetString());
            Assert.Equal("Option A", row.GetProperty("option_label").GetString());
            var codeReply = await backend.CallAsync(planRequest with { SqlCodeGeneration = true });
            var generated = Assert.IsType<XrmTools.Sql.SqlCodeGenerationPlan>(codeReply.SqlCodePlan);
            Assert.Equal(["question_label", "option_label"], XElement.Parse(generated.Translation.FetchXml).Descendants("attribute")
                .Where(field => (string?)field.Attribute("name") == "ber_s_label").Select(field => (string?)field.Attribute("alias")));
            var duplicate = await backend.CallAsync(planRequest with { Sql = planRequest.Sql!.Replace("option_label", "question_label", StringComparison.Ordinal) });
            Assert.Equal("error", duplicate.Kind);
            Assert.Contains("Use distinct AS aliases", duplicate.Message);
            return;
        }
        if (nested)
        {
            var rows = result.RootElement.GetProperty("rows");
            Assert.Equal(2, rows.GetArrayLength());
            Assert.Equal(["ber_s_title", "ber_s_label", "ber_s_textvalue"], rows[0].EnumerateObject().Select(column => column.Name));
            Assert.Equal(["Category A", "Question A", "Response A"], rows[0].EnumerateObject().Select(column => column.Value.GetString()));
            Assert.Equal(["Category B", "Question B", null], rows[1].EnumerateObject().Select(column => column.Value.GetString()));
            return;
        }
        var titles = result.RootElement.GetProperty("rows").EnumerateArray()
            .Select(row => Assert.Single(row.EnumerateObject()).Value.GetString());
        Assert.Equal(["Category A", "Category B", null], titles);

        static HttpResponseMessage Json(string payload) =>
            new(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
    }

    [Fact]
    public async Task SqlCodePlanInfersDateParameterTypesAndPreservesRangePositions()
    {
        await using var backend = await CreateHarnessAsync((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            string payload = path.EndsWith("/Attributes/Microsoft.Dynamics.CRM.DateTimeAttributeMetadata", StringComparison.Ordinal)
                ? """
                    {"value":[{"LogicalName":"createdon","DateTimeBehavior":{"Value":"UserLocal"}},
                              {"LogicalName":"birthday","DateTimeBehavior":{"Value":"DateOnly"}}]}
                    """
                : """
                    {"EntitySetName":"contacts","Attributes":[{"LogicalName":"fullname","AttributeType":"String"},
                        {"LogicalName":"createdon","AttributeType":"DateTime"},{"LogicalName":"birthday","AttributeType":"DateTime"}]}
                    """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(payload, Encoding.UTF8, "application/json") });
        });
        var reply = await backend.CallAsync(new()
        {
            Operation = "sql.plan", ProfileId = backend.ProfileId, SqlCodeGeneration = true,
            Sql = "SELECT TOP 10 fullname FROM contact WHERE createdon BETWEEN @first AND @last OR birthday = @day"
        });
        var plan = Assert.IsType<XrmTools.Sql.SqlCodeGenerationPlan>(reply.SqlCodePlan);
        Assert.Equal(["UserLocal", "UserLocal", "DateOnly"], plan.Parameters.Select(parameter => parameter.Type));
        Assert.Equal([0, 1, 2], plan.Parameters.Select(parameter => Assert.Single(parameter.Conditions)));
        Assert.Equal(["ge", "le", "eq"], XElement.Parse(plan.Translation.FetchXml).Descendants("condition")
            .Select(condition => (string?)condition.Attribute("operator")));
    }

    [Fact]
    public async Task SqlCodePlanKeepsAggregateAliasesAndParameterBindings()
    {
        await using var backend = await CreateHarnessAsync((request, _) =>
        {
            Assert.Contains("EntityDefinitions", request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"EntitySetName":"accounts","Attributes":[{"LogicalName":"revenue","AttributeType":"Money"},
                        {"LogicalName":"createdon","AttributeType":"DateTime"},{"LogicalName":"statecode","AttributeType":"State"}]}
                    """, Encoding.UTF8, "application/json")
            });
        });
        var reply = await backend.CallAsync(new()
        {
            Operation = "sql.plan", ProfileId = backend.ProfileId, SqlCodeGeneration = true,
            Sql = "SELECT SUM(revenue) AS total, MAX(createdon) AS latest, COUNT(DISTINCT statecode) AS states " +
                "FROM account WHERE statecode = @state HAVING total > @threshold AND (states >= @STATE OR latest IS NULL)"
        });
        var plan = Assert.IsType<XrmTools.Sql.SqlCodeGenerationPlan>(reply.SqlCodePlan);
        Assert.Equal(["Integer", "Money"], plan.Parameters.Select(parameter => parameter.Type));
        Assert.Empty(plan.Parameters[1].Conditions);
        Assert.Equal("and", plan.Having?.Operator);
        Assert.Equal("threshold", plan.Having?.Terms?[0].Parameter);
        Assert.Equal("total", plan.Having?.Terms?[0].Alias);
        Assert.Equal("or", plan.Having?.Terms?[1].Operator);
        Assert.Equal("STATE", plan.Having?.Terms?[1].Terms?[0].Parameter);
        var columns = XElement.Parse(plan.Translation.FetchXml).Descendants("attribute").ToArray();
        Assert.Equal(["sum", "max", "countcolumn"], columns.Select(column => (string?)column.Attribute("aggregate")));
        Assert.Equal(["total", "latest", "states"], columns.Select(column => (string?)column.Attribute("alias")));
        Assert.Equal("true", (string?)columns[2].Attribute("distinct"));
    }

    [Fact]
    public async Task SqlCurrentUserPreviewAndGeneratedPlanPreserveServerConditions()
    {
        await using var backend = await CreateHarnessAsync((request, _) =>
        {
            Assert.Contains("EntityDefinitions", request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"EntitySetName":"contacts","PrimaryIdAttribute":"contactid","Attributes":[
                      {"LogicalName":"contactid","AttributeType":"Uniqueidentifier"},
                      {"LogicalName":"fullname","AttributeType":"String"},
                      {"LogicalName":"ownerid","AttributeType":"Owner"}]}
                    """, Encoding.UTF8, "application/json")
            });
        });
        var request = new BackendRequest
        {
            Operation = "sql.plan", ProfileId = backend.ProfileId,
            Sql = "SELECT fullname FROM contact WHERE IS_CURRENT_USER(ownerid) OR IS_CURRENT_USER_OR_TEAM(ownerid)"
        };
        var execution = await backend.CallAsync(request);
        var original = Assert.IsType<Sql.SqlPreparedQuery>(execution.SqlPlan);
        Assert.NotNull(execution.SqlExplanation);
        var preview = Assert.IsType<Sql.SqlPreparedQuery>((await backend.CallAsync(request with { SqlFormatFetchXml = true })).SqlPlan);
        var generated = Assert.IsType<XrmTools.Sql.SqlCodeGenerationPlan>((await backend.CallAsync(request with { SqlCodeGeneration = true })).SqlCodePlan);
        var originalXml = XElement.Parse(original.Translation.FetchXml);
        Assert.True(XNode.DeepEquals(originalXml, XElement.Parse(preview.Translation.FetchXml)));
        Assert.True(XNode.DeepEquals(originalXml, XElement.Parse(generated.Translation.FetchXml)));
        var conditions = originalXml.Descendants("condition").ToArray();
        Assert.Equal(["eq-userid", "eq-useroruserteams"], conditions.Select(condition => (string?)condition.Attribute("operator")));
        Assert.All(conditions, condition => Assert.Null(condition.Attribute("value")));
    }

    [Fact]
    public async Task SqlMultiChoicePreviewAndGeneratedPlanPreserveValues()
    {
        await using var backend = await CreateHarnessAsync((request, _) =>
        {
            Assert.Contains("EntityDefinitions", request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"EntitySetName":"contacts","PrimaryIdAttribute":"contactid","Attributes":[
                      {"LogicalName":"contactid","AttributeType":"Uniqueidentifier"},
                      {"LogicalName":"fullname","AttributeType":"String"},
                      {"LogicalName":"new_interests","AttributeType":"Virtual","AttributeTypeName":{"Value":"MultiSelectPicklistType"}}]}
                    """, Encoding.UTF8, "application/json")
            });
        });
        var request = new BackendRequest
        {
            Operation = "sql.plan", ProfileId = backend.ProfileId,
            Sql = "SELECT fullname FROM contact WHERE CONTAINS_CHOICES(new_interests, @interest, 2)",
            SqlParameters = new() { ["interest"] = "1" }
        };
        var reply = await backend.CallAsync(request);
        var execution = Assert.IsType<Sql.SqlPreparedQuery>(reply.SqlPlan);
        Assert.NotNull(reply.SqlExplanation);
        var preview = Assert.IsType<Sql.SqlPreparedQuery>((await backend.CallAsync(request with { SqlFormatFetchXml = true })).SqlPlan);
        var generated = Assert.IsType<XrmTools.Sql.SqlCodeGenerationPlan>((await backend.CallAsync(request with { SqlCodeGeneration = true })).SqlCodePlan);
        var condition = XElement.Parse(preview.Translation.FetchXml).Descendants("condition").Single();
        Assert.Equal("contain-values", (string?)condition.Attribute("operator"));
        Assert.Equal(["1", "2"], condition.Elements("value").Select(value => value.Value));
        Assert.True(XNode.DeepEquals(XElement.Parse(execution.Translation.FetchXml), XElement.Parse(preview.Translation.FetchXml)));
        var parameter = Assert.Single(generated.Parameters);
        Assert.Equal("Integer", parameter.Type);
        Assert.Equal(new XrmTools.Sql.SqlCodeListValue(0, 0), Assert.Single(parameter.ListValues!));
    }

    [Fact]
    public async Task SqlFiscalPreviewAndGeneratedPlanPreserveOperandOrder()
    {
        await using var backend = await CreateHarnessAsync((request, _) =>
        {
            Assert.Contains("EntityDefinitions", request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"EntitySetName":"contacts","PrimaryIdAttribute":"contactid","Attributes":[
                      {"LogicalName":"contactid","AttributeType":"Uniqueidentifier"},
                      {"LogicalName":"fullname","AttributeType":"String"},
                      {"LogicalName":"createdon","AttributeType":"DateTime"}]}
                    """, Encoding.UTF8, "application/json")
            });
        });
        var request = new BackendRequest
        {
            Operation = "sql.plan", ProfileId = backend.ProfileId,
            Sql = "SELECT fullname FROM contact WHERE IN_FISCAL_PERIOD_AND_YEAR(createdon, @period, @year)",
            SqlParameters = new() { ["period"] = "3", ["year"] = "2026" }
        };
        var reply = await backend.CallAsync(request);
        var execution = Assert.IsType<Sql.SqlPreparedQuery>(reply.SqlPlan);
        Assert.NotNull(reply.SqlExplanation);
        var preview = Assert.IsType<Sql.SqlPreparedQuery>((await backend.CallAsync(request with { SqlFormatFetchXml = true })).SqlPlan);
        var generated = Assert.IsType<XrmTools.Sql.SqlCodeGenerationPlan>((await backend.CallAsync(request with { SqlCodeGeneration = true })).SqlCodePlan);
        var condition = XElement.Parse(preview.Translation.FetchXml).Descendants("condition").Single();
        Assert.Equal("in-fiscal-period-and-year", (string?)condition.Attribute("operator"));
        Assert.Equal(["3", "2026"], condition.Elements("value").Select(value => value.Value));
        Assert.True(XNode.DeepEquals(XElement.Parse(execution.Translation.FetchXml), XElement.Parse(preview.Translation.FetchXml)));
        Assert.Equal(["BigInt", "BigInt"], generated.Parameters.Select(parameter => parameter.Type));
        Assert.Equal(new XrmTools.Sql.SqlCodeListValue(0, 0), Assert.Single(generated.Parameters[0].ListValues!));
        Assert.Equal(new XrmTools.Sql.SqlCodeListValue(0, 1), Assert.Single(generated.Parameters[1].ListValues!));
    }

    [Fact]
    public async Task SqlFetchXmlPreviewShowsTheDataverseRequestAndWarnsAboutHaving()
    {
        await using var backend = await CreateHarnessAsync((request, _) =>
        {
            Assert.Contains("EntityDefinitions", request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"EntitySetName":"contacts","PrimaryIdAttribute":"contactid",
                     "Attributes":[{"LogicalName":"address1_city","AttributeType":"String"}]}
                    """, Encoding.UTF8, "application/json")
            });
        });
        var request = new BackendRequest
        {
            Operation = "sql.plan", ProfileId = backend.ProfileId,
            Sql = "SELECT address1_city AS city, COUNT(*) AS contacts FROM contact GROUP BY address1_city HAVING contacts >= 2"
        };
        var execution = Assert.IsType<Sql.SqlPreparedQuery>((await backend.CallAsync(request)).SqlPlan);
        var reply = await backend.CallAsync(request with { SqlFormatFetchXml = true });
        var preview = Assert.IsType<Sql.SqlPreparedQuery>(reply.SqlPlan);
        var document = XDocument.Parse(preview.Translation.FetchXml);
        var note = Assert.IsType<XComment>(document.FirstNode);
        Assert.Contains("HAVING runs in Xrm Tools after Dataverse returns the aggregates", note.Value);
        Assert.Contains("Running this FetchXML alone returns groups before that filter", note.Value);
        Assert.Contains(Environment.NewLine + "  <entity", preview.Translation.FetchXml);
        Assert.True(XNode.DeepEquals(XElement.Parse(execution.Translation.FetchXml), document.Root));
        Assert.Equal(execution.Having, preview.Having);
        Assert.Equal("Having", reply.SqlExplanation?.Operators[1].Kind);
    }

    [Fact]
    public async Task SqlEditorPreparesAndStreamsTheCapturedEnvironment()
    {
        int dataRequests = 0;
        string? fetchXml = null;
        await using var backend = await CreateHarnessAsync((request, _) =>
        {
            Assert.Equal(Fakes.Profile.OrganizationUrl.Host, request.RequestUri!.Host);
            if (request.RequestUri.AbsolutePath.Contains("EntityDefinitions"))
                return Task.FromResult(Json("""{"EntitySetName":"accounts","Attributes":[{"LogicalName":"name","AttributeType":"String"}]}"""));
            dataRequests++;
            Assert.Equal(fetchXml, WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..]));
            return Task.FromResult(Json("""{"value":[{"name":"Contoso","accountid":"ignored"}]}"""));
        });
        var planRequest = new BackendRequest
        {
            Operation = "sql.plan", ProfileId = backend.ProfileId,
            Sql = "SELECT TOP 1 a.name FROM account AS a WHERE a.name = 'A & <B>'"
        };
        var planReply = await backend.CallAsync(planRequest);
        var plan = Assert.IsType<Sql.SqlPreparedQuery>(planReply.SqlPlan);
        Assert.Equal(Fakes.Profile.Name, planReply.SqlExplanation?.Environment);
        Assert.DoesNotContain('\n', plan.Translation.FetchXml);
        var preview = await backend.CallAsync(planRequest with { SqlFormatFetchXml = true });
        var previewXml = Assert.IsType<Sql.SqlPreparedQuery>(preview.SqlPlan).Translation.FetchXml;
        Assert.Contains(Environment.NewLine + "  <entity", previewXml);
        Assert.True(XNode.DeepEquals(XElement.Parse(plan.Translation.FetchXml), XElement.Parse(previewXml)));
        Assert.Equal(0, dataRequests);
        var codeReply = await backend.CallAsync(new()
        {
            Operation = "sql.plan", ProfileId = backend.ProfileId, SqlCodeGeneration = true,
            Sql = "SELECT TOP 1 a.name FROM account AS a WHERE a.name NOT LIKE @Name OR (a.name NOT IN ('fixed', @name) AND a.name != @name) AND a.name = @name"
        });
        var codePlan = Assert.IsType<XrmTools.Sql.SqlCodeGenerationPlan>(codeReply.SqlCodePlan);
        var parameter = Assert.Single(codePlan.Parameters);
        Assert.Equal("String", parameter.Type);
        var codeXml = XElement.Parse(codePlan.Translation.FetchXml);
        Assert.Equal([0, 4, 6], parameter.Conditions);
        Assert.Equal(["not-like", "not-null", "not-in", "not-null", "ne", "not-null", "eq"],
            codeXml.Descendants("condition").Select(condition => (string?)condition.Attribute("operator")));
        Assert.Equal(new XrmTools.Sql.SqlCodeListValue(2, 1), Assert.Single(parameter.ListValues!));
        Assert.Equal(["fixed", ""], codeXml.Descendants("value").Select(value => value.Value));
        Assert.DoesNotContain("@Name", codePlan.Translation.FetchXml);
        Assert.Equal(0, dataRequests);
        fetchXml = plan.Translation.FetchXml;
        var page = new BackendRequest
        {
            Operation = "sql.page",
            ProfileId = backend.ProfileId,
            OrganizationUrl = Fakes.Profile.OrganizationUrl.AbsoluteUri,
            EntitySet = plan.EntitySet,
            FetchXml = fetchXml,
            Columns = plan.Columns.Select(column => column.Name).ToArray()
        };
        var denied = await backend.CallAsync(page with { OrganizationUrl = "https://other.crm.dynamics.com/" });
        Assert.Equal("error", denied.Kind);
        Assert.Equal(0, dataRequests);
        var invalidSelection = await backend.CallAsync(new()
        {
            Operation = "sql.plan", ProfileId = backend.ProfileId,
            Sql = "SELECT name\r\nFROM account AS a\r\nWHERE x.name = N'😀'",
            SqlLineOffset = 4, SqlCharacterOffset = 6
        });
        Assert.Contains("SQL (7,7)", invalidSelection.Message);
        Assert.Equal(0, dataRequests);
        var other = new EnvironmentProfile("Other", new Uri("https://other.crm.dynamics.com/"));
        await backend.Profiles.AddAsync(other, TestContext.Current.CancellationToken, use: true);
        using var output = new MemoryStream();
        Assert.Equal(200, await backend.TransferAsync(page, null, output));
        using var result = JsonDocument.Parse(output.ToArray());
        var row = Assert.Single(result.RootElement.GetProperty("rows").EnumerateArray());
        Assert.Equal("Contoso", Assert.Single(row.EnumerateObject()).Value.GetString());
        Assert.Equal(1, dataRequests);

        static HttpResponseMessage Json(string payload) =>
            new(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
    }


    [Fact]
    public async Task ExplorerExpandsTableWithOnePipeAndConcurrentSummaryRequests()
    {
        int started = 0;
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var backend = await CreateHarnessAsync(async (request, token) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(Fakes.Profile.OrganizationUrl.Host, request.RequestUri!.Host);
            var query = Uri.UnescapeDataString(request.RequestUri.Query);
            string payload;
            if (request.RequestUri.AbsolutePath.EndsWith("/systemforms", StringComparison.Ordinal))
            {
                Assert.Contains("$filter=objecttypecode eq 'account'", query);
                Assert.DoesNotContain("formxml", query);
                Assert.DoesNotContain("formjson", query);
                payload = """
                    {"value":[{"formid":"776c6eb5-0041-426c-9075-e21ced857957","name":"General","type":2,
                    "formactivationstate":1,"formpresentation":1,"isdefault":true,"uniquename":"accountmain"}]}
                    """;
            }
            else if (request.RequestUri.AbsolutePath.EndsWith("/savedqueries", StringComparison.Ordinal))
            {
                Assert.Contains("$filter=returnedtypecode eq 'account'", query);
                Assert.DoesNotContain("fetchxml", query);
                Assert.DoesNotContain("offlinesqlquery", query);
                payload = """
                    {"value":[{"savedqueryid":"86e33be1-1625-46ad-b261-74ad6755f6d7","name":"Active Accounts",
                    "querytype":0,"isquickfindquery":true,"modifiedon":"2026-01-02T03:04:05Z"}]}
                    """;
            }
            else
            {
                Assert.EndsWith("/EntityDefinitions(LogicalName='account')", request.RequestUri.AbsolutePath);
                payload = """{"Attributes":[{"LogicalName":"name","AttributeType":"String"}]}""";
            }

            if (Interlocked.Increment(ref started) == 3) allStarted.SetResult();
            await allStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
        });
        using var download = new MemoryStream();
        Assert.Equal(200, await backend.TransferAsync(new()
        {
            Operation = "explorer.tableChildren", ProfileId = backend.ProfileId, Table = "account"
        }, null, download));
        var children = JsonSerializer.Deserialize(download.ToArray(), ExplorerMetadataJson.Default.ExplorerTableChildren)!;
        Assert.Equal(3, started);
        Assert.Equal(1, backend.Authentication.Acquisitions);
        Assert.Equal("name", Assert.Single(children.Metadata.Columns).LogicalName);
        var form = Assert.Single(children.Forms);
        Assert.Equal(Guid.Parse("776c6eb5-0041-426c-9075-e21ced857957"), form.FormId);
        Assert.Equal(2, form.Type);
        Assert.Equal(1, form.FormPresentation);
        Assert.True(form.IsDefault);
        var view = Assert.Single(children.Views);
        Assert.Equal(Guid.Parse("86e33be1-1625-46ad-b261-74ad6755f6d7"), view.SavedQueryId);
        Assert.Equal(0, view.QueryType);
        Assert.True(view.IsQuickFindQuery);
        Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), view.ModifiedOn);
    }

    [Fact]
    public async Task ExplorerExpansionDoesNotPublishPartialResultsWhenAListFails()
    {
        await using var backend = await CreateHarnessAsync((request, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath.EndsWith("/savedqueries", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"value":[]}""") }));
        var reply = await backend.CallAsync(new()
        {
            Operation = "explorer.tableChildren", ProfileId = backend.ProfileId, Table = "account"
        });
        Assert.Equal("error", reply.Kind);
        Assert.Equal("connection", reply.Code);
        Assert.Contains("could not load views", reply.Message);
        Assert.Null(reply.Pipe);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("account")]
    [InlineData("deleted_table")]
    public async Task ExplorerStreamsSortedTableSummariesAndFiltersRefreshes(string? logicalName)
    {
        int requests = 0;
        const string account = """
            {"MetadataId":"776c6eb5-0041-426c-9075-e21ced857957","LogicalName":"account","SchemaName":"Account",
             "EntitySetName":"accounts","TableType":"Standard","OwnershipType":"UserOwned","PrimaryIdAttribute":"accountid",
             "PrimaryNameAttribute":"name","ModifiedOn":"2026-01-02T03:04:05Z",
             "DisplayName":{"UserLocalizedLabel":{"Label":"Account"}},
             "Description":{"LocalizedLabels":[{"Label":""},{"Label":"A customer account"}]}}
            """;
        await using var backend = await CreateHarnessAsync((request, _) =>
        {
            requests++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(Fakes.Profile.OrganizationUrl.Host, request.RequestUri!.Host);
            Assert.Equal(DataverseWebApi.ApiRoot + "EntityDefinitions", request.RequestUri.AbsolutePath);
            var query = Uri.UnescapeDataString(request.RequestUri.Query);
            Assert.StartsWith("?$select=MetadataId,LogicalName,", query);
            Assert.DoesNotContain("$expand", query);
            if (logicalName is null) Assert.DoesNotContain("$filter", query);
            else Assert.EndsWith($"&$filter=LogicalName eq '{logicalName}'", query);
            string rows = logicalName switch
            {
                null => """{"LogicalName":"contact"},{"LogicalName":" "},""" + account,
                "account" => account,
                _ => ""
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"value\":[" + rows + "]}", Encoding.UTF8, "application/json")
            });
        });
        using var download = new MemoryStream();
        Assert.Equal(200, await backend.TransferAsync(new()
        {
            Operation = "explorer.tables", ProfileId = backend.ProfileId, Table = logicalName
        }, null, download));
        var tables = JsonSerializer.Deserialize(download.ToArray(), ExplorerMetadataJson.Default.ExplorerTableArray)!;
        Assert.Equal(1, requests);
        if (logicalName == "deleted_table")
        {
            Assert.Empty(tables);
            return;
        }
        Assert.Equal(logicalName is null ? ["Account", "contact"] : new[] { "Account" },
            tables.Select(table => table.DisplayName));
        var first = tables[0];
        Assert.Equal(Guid.Parse("776c6eb5-0041-426c-9075-e21ced857957"), first.MetadataId);
        Assert.Equal("Account", first.SchemaName);
        Assert.Equal("accounts", first.EntitySetName);
        Assert.Equal("A customer account", first.Description);
        Assert.Equal("UserOwned", first.OwnershipType);
        Assert.Equal("Standard", first.TableType);
        Assert.Equal("accountid", first.PrimaryIdAttribute);
        Assert.Equal("name", first.PrimaryNameAttribute);
        Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), first.ModifiedOn);
    }

    [Fact]
    public async Task ExplorerListsSolutionsAndKeepsOnlyMemberTablesAcrossPages()
    {
        const string solutionId = "776c6eb5-0041-426c-9075-e21ced857957";
        const string accountId = "356c6eb5-0041-426c-9075-e21ced857957";
        const string contactId = "886c6eb5-0041-426c-9075-e21ced857957";
        const string excludedId = "456c6eb5-0041-426c-9075-e21ced857957";
        await using var backend = await CreateHarnessAsync((request, _) =>
        {
            var uri = request.RequestUri!;
            var query = Uri.UnescapeDataString(uri.Query);
            string json;
            switch (uri.AbsolutePath)
            {
                case DataverseWebApi.ApiRoot + "solutions":
                    Assert.Contains("$filter=isvisible eq true", query);
                    json = $$"""{"value":[{"solutionid":"{{solutionId}}","friendlyname":"Contoso Core","uniquename":"contoso_core"}]}""";
                    break;
                case DataverseWebApi.ApiRoot + "solutioncomponents" when query.Contains("$skiptoken=second"):
                    json = $$"""{"value":[{"objectid":"{{contactId}}"}]}""";
                    break;
                case DataverseWebApi.ApiRoot + "solutioncomponents":
                    Assert.Contains($"componenttype eq 1 and _solutionid_value eq {solutionId}", query);
                    var next = new Uri(uri, DataverseWebApi.ApiRoot + "solutioncomponents?$skiptoken=second");
                    json = $$"""{"value":[{"objectid":"{{accountId}}"}],"@odata.nextLink":"{{next}}"}""";
                    break;
                case DataverseWebApi.ApiRoot + "EntityDefinitions":
                    json = $$"""{"value":[{"MetadataId":"{{contactId}}","LogicalName":"contact"},{"MetadataId":"{{excludedId}}","LogicalName":"outside"},{"MetadataId":"{{accountId}}","LogicalName":"account"}]}""";
                    break;
                default:
                    throw new InvalidOperationException($"Unexpected request: {uri}.");
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        });
        using var solutionDownload = new MemoryStream();
        Assert.Equal(200, await backend.TransferAsync(new()
        {
            Operation = "explorer.solutions", ProfileId = backend.ProfileId
        }, null, solutionDownload));
        var solution = Assert.Single(JsonSerializer.Deserialize(solutionDownload.ToArray(), ExplorerMetadataJson.Default.ExplorerSolutionArray)!);
        Assert.Equal(new ExplorerSolution(Guid.Parse(solutionId), "Contoso Core", "contoso_core"), solution);

        using var tableDownload = new MemoryStream();
        Assert.Equal(200, await backend.TransferAsync(new()
        {
            Operation = "explorer.tables", ProfileId = backend.ProfileId, SolutionId = solution.SolutionId
        }, null, tableDownload));
        var tables = JsonSerializer.Deserialize(tableDownload.ToArray(), ExplorerMetadataJson.Default.ExplorerTableArray)!;
        Assert.Equal(new[] { "account", "contact" }, tables.Select(table => table.LogicalName));
    }

    [Fact]
    public async Task ExplorerTableListRejectsInvalidRefreshNamesBeforeHttp()
    {
        await using var backend = await CreateHarnessAsync((_, _) => throw new InvalidOperationException("Unexpected HTTP request."));
        var reply = await backend.CallAsync(new()
        {
            Operation = "explorer.tables", ProfileId = backend.ProfileId, Table = "account' or 'a' eq 'a"
        });
        Assert.Equal("configuration", reply.Code);
        Assert.Null(reply.Pipe);
    }

    [Fact]
    public async Task ExplorerStreamsShapedTableMetadataFromOneDataverseRequest()
    {
        int requests = 0;
        await using var backend = await CreateHarnessAsync((request, _) =>
        {
            requests++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(Fakes.Profile.OrganizationUrl.Host, request.RequestUri!.Host);
            Assert.Equal(DataverseWebApi.ApiRoot + "EntityDefinitions(LogicalName='account')", request.RequestUri.AbsolutePath);
            Assert.Contains("$expand=Attributes(", request.RequestUri.Query);
            Assert.Contains("AttributeOf", request.RequestUri.Query);
            Assert.Contains("ManyToOneRelationships(", request.RequestUri.Query);
            Assert.Contains("OneToManyRelationships(", request.RequestUri.Query);
            Assert.Contains("ManyToManyRelationships(", request.RequestUri.Query);
            Assert.Contains("ReferencingEntityNavigationPropertyName", request.RequestUri.Query);
            Assert.Contains("Entity2NavigationPropertyName", request.RequestUri.Query);
            Assert.Contains("Keys(", request.RequestUri.Query);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {
                      "Attributes": [
                        { "LogicalName": "name", "SchemaName": "Name", "AttributeType": "String", "IsPrimaryName": true },
                        { "LogicalName": "accountid", "AttributeType": "Uniqueidentifier", "IsPrimaryId": true,
                          "IsCustomAttribute": false, "ModifiedOn": "2026-01-02T03:04:05Z",
                          "DisplayName": { "UserLocalizedLabel": { "Label": "Account ID" } },
                          "Description": { "LocalizedLabels": [{ "Label": " " }, { "Label": "Unique account ID" }] } },
                        { "LogicalName": "parentaccountidname", "AttributeType": "String", "AttributeOf": "parentaccountid" }
                      ],
                      "ManyToOneRelationships": [
                        { "SchemaName": "z_owner", "ReferencedEntity": "systemuser", "ReferencingAttribute": "ownerid",
                          "ReferencedEntityNavigationPropertyName": "user_accounts", "ReferencingEntityNavigationPropertyName": "owninguser" },
                        { "SchemaName": "A_parent" }
                      ],
                      "OneToManyRelationships": [{ "SchemaName": "z_contacts", "ReferencingEntity": "contact" }],
                      "ManyToManyRelationships": [{ "SchemaName": "account_tags", "Entity1LogicalName": "account",
                        "Entity2LogicalName": "tag", "IntersectEntityName": "account_tag",
                        "Entity1NavigationPropertyName": "account_tags", "Entity2NavigationPropertyName": "tag_accounts" }],
                      "Keys": [{ "LogicalName": "account_key", "SchemaName": "Account_Key", "KeyAttributes": ["name"] }]
                    }
                    """, Encoding.UTF8, "application/json")
            });
        });
        using var download = new MemoryStream();
        Assert.Equal(200, await backend.TransferAsync(new()
        {
            Operation = "explorer.tableMetadata", ProfileId = backend.ProfileId,
            OrganizationUrl = Fakes.Profile.OrganizationUrl.AbsoluteUri, Table = "account"
        }, null, download));
        var metadata = JsonSerializer.Deserialize(download.ToArray(), ExplorerMetadataJson.Default.DataverseTableMetadata)!;

        Assert.Equal(1, requests);
        Assert.Collection(metadata.Columns, column =>
        {
            Assert.Equal("Account ID", column.DisplayName);
            Assert.Equal("Unique account ID", column.Description);
            Assert.True(column.IsPrimaryId);
            Assert.False(column.IsCustom);
            Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), column.ModifiedOn);
        }, column =>
        {
            Assert.Equal("name", column.DisplayName);
            Assert.Equal("String", column.ColumnType);
            Assert.True(column.IsPrimaryName);
            Assert.Null(column.AttributeOf);
        }, column =>
        {
            Assert.Equal("parentaccountidname", column.LogicalName);
            Assert.Equal("parentaccountid", column.AttributeOf);
        });
        Assert.Equal(["A_parent", "z_owner", "z_contacts", "account_tags"], metadata.Relations.Select(relation => relation.SchemaName));
        Assert.Equal("ownerid", metadata.Relations[1].ReferencingAttribute);
        Assert.Equal("user_accounts", metadata.Relations[1].ReferencedNavigationProperty);
        Assert.Equal("owninguser", metadata.Relations[1].ReferencingNavigationProperty);
        Assert.Equal(DataverseRelationshipKind.ManyToMany, metadata.Relations[3].Kind);
        Assert.Equal("account_tag", metadata.Relations[3].IntersectEntityName);
        Assert.Equal("account_tags", metadata.Relations[3].ReferencedNavigationProperty);
        Assert.Equal("tag_accounts", metadata.Relations[3].ReferencingNavigationProperty);
        Assert.Equal("name", Assert.Single(Assert.IsType<string[]>(Assert.Single(metadata.Keys).KeyAttributes)));
    }

    [Theory]
    [InlineData(null, "configuration")]
    [InlineData("account')?$expand=other", "configuration")]
    [InlineData("account", "dataverse")]
    public async Task ExplorerMetadataReportsErrorsBeforeOpeningTheDataPipe(string? table, string code)
    {
        int requests = 0;
        await using var backend = await CreateHarnessAsync((_, _) =>
        {
            requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        var error = await backend.CallAsync(new() { Operation = "explorer.tableMetadata", ProfileId = backend.ProfileId, Table = table });
        Assert.Equal("error", error.Kind);
        Assert.Equal(code, error.Code);
        Assert.Null(error.Pipe);
        Assert.Equal(code == "dataverse" ? 1 : 0, requests);
        Assert.Equal(code == "dataverse" ? "responded" : "notDispatched", error.Outcome);
        Assert.Equal(code == "dataverse" ? 404 : null, error.HttpStatus);
    }

    [Fact]
    public async Task ExplorerMetadataCancellationReachesDataverseBeforeThePipeOpens()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var token = TestContext.Current.CancellationToken;
        await using var backend = await CreateHarnessAsync(async (_, requestToken) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, requestToken);
            throw new InvalidOperationException("The request should have been cancelled.");
        });
        var id = Guid.NewGuid();
        await backend.SendAsync(new() { Id = id, Operation = "explorer.tableMetadata", ProfileId = backend.ProfileId, Table = "account" });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        await backend.SendAsync(new() { Id = id, Operation = "cancel" });
        var reply = await backend.ReceiveAsync();
        Assert.Equal(id, reply.Id);
        Assert.Equal("cancelled", reply.Code);
        Assert.Null(reply.Pipe);
    }

    [Fact]
    public async Task MissingCredentialIsIdentifiedBeforeOpeningTheUploadPipe()
    {
        var reference = new AppSecretReference(AppSecretSource.EnvironmentVariable, "XRMTOOLS_TEST_" + Guid.NewGuid().ToString("N"));
        var profile = new EnvironmentProfile(Fakes.Profile.Name, Fakes.Profile.OrganizationUrl,
            new(AppCredentialKind.ClientSecret, Guid.NewGuid(), Guid.NewGuid(), "DEV", reference));
        await using var backend = await BackendHarness.CreateAsync(profile, (_, _) => throw new InvalidOperationException("Unexpected HTTP request."),
            TestContext.Current.CancellationToken, timeout: TimeSpan.FromSeconds(10));
        var result = await backend.CallAsync(new()
        {
            Operation = "http.send", ProfileId = backend.ProfileId, Method = "POST", Path = Accounts, Upload = true
        });
        Assert.Equal("error", result.Kind);
        Assert.Equal("missingCredential", result.Code);
        Assert.Equal(profile.Name, result.Environment);
        Assert.Equal(reference, result.CredentialReference);
    }

    [Fact]
    public async Task VsixImportPreservesConflictAndDoesNotReimportDeletedProfiles()
    {
        await using var backend = await CreateHarnessAsync((_, _) => throw new InvalidOperationException());
        var original = new BackendProfile(null, Fakes.Profile.Name, new Uri("https://legacy.crm.dynamics.com"));
        var source = Guid.NewGuid().ToString("N");
        var request = new BackendRequest { Operation = "profiles.importVsix", ImportSource = source, Profiles = [original], CurrentIndex = 0 };
        var imported = await backend.CallAsync(request);
        Assert.Equal("complete", imported.Kind);
        var catalog = imported.Catalog!;
        Assert.Contains(source, catalog.VsixImports!);
        Assert.Equal("Dev VS", catalog.Profiles.Single(p => p.Id == catalog.CurrentId).Name);
        Assert.Equal("Dev → Dev VS", Assert.Single(imported.RenamedProfiles!));
        Assert.Equal([Fakes.Profile.OrganizationUrl, original.OrganizationUrl], catalog.Profiles.Select(p => p.OrganizationUrl));
        await backend.CallAsync(new() { Operation = "profiles.save", Revision = catalog.Revision, Profiles = [catalog.Profiles[0]] });
        var retried = await backend.CallAsync(request);
        Assert.Contains(source, retried.Catalog!.VsixImports!);
        Assert.Empty(retried.RenamedProfiles!);
        Assert.Equal(backend.ProfileId, Assert.Single(retried.Catalog.Profiles).Id);
    }

    [Fact]
    public async Task ImportRejectsRowsClaimingASavedIdentity()
    {
        await using var backend = await CreateHarnessAsync((_, _) => throw new InvalidOperationException());
        var claimed = new BackendProfile(backend.ProfileId, "Copy", Fakes.Profile.OrganizationUrl);
        var reply = await backend.CallAsync(new() { Operation = "profiles.import", Profiles = [claimed] });
        Assert.Equal(("error", "configuration"), (reply.Kind, reply.Code));
    }

    [Fact]
    public async Task SignInRequirementsCarryTheReasonAndOnlyASafeAccountHint()
    {
        await using var backend = await CreateHarnessAsync((_, _) => throw new InvalidOperationException("Not sent."));
        backend.Authentication.Failure = new SignInRequiredException(SignInRequirement.AdditionalAction) { Account = "alice@contoso.com" };
        var required = await backend.CallAsync(new() { Operation = "auth.prepare", ProfileId = backend.ProfileId });
        Assert.Equal(("error", "signInRequired", "additionalAction", "alice@contoso.com"),
            (required.Kind, required.Code, required.Reason, required.Account));

        Assert.Equal("alice@contoso.com", SignInRequiredException.DisplayAccount(" alice@contoso.com "));
        Assert.Null(SignInRequiredException.DisplayAccount("alice\r\nInjected: header"));
        Assert.Null(SignInRequiredException.DisplayAccount(new string('a', 257)));
        Assert.Null(SignInRequiredException.DisplayAccount(" "));
    }

    [Fact]
    public async Task PrepareAndSignInReportTheCachedAccountWithoutDataverseRequests()
    {
        await using var backend = await CreateHarnessAsync((_, _) => throw new InvalidOperationException("Not sent."));
        // Short-lived tokens are re-read from the provider, like a cache that renews silently.
        backend.Authentication.Lifetime = TimeSpan.FromMinutes(1);
        var silent = await backend.CallAsync(new() { Operation = "auth.prepare", ProfileId = backend.ProfileId });
        Assert.Equal(("complete", null), (silent.Kind, silent.Account));

        backend.Authentication.Account = "alice@contoso.com";
        var known = await backend.CallAsync(new() { Operation = "auth.prepare", ProfileId = backend.ProfileId });
        var signedIn = await backend.CallAsync(new() { Operation = "auth.signIn", ProfileId = backend.ProfileId, SignInMethod = "browser" });
        Assert.Equal(("alice@contoso.com", "alice@contoso.com"), (known.Account, signedIn.Account));
        Assert.Equal(known.Binding, signedIn.Binding);
    }

    [Fact]
    public async Task PrepareBindsWithoutDataverseRequestsAndVerifyRunsWhoAmIOncePerBinding()
    {
        var whoAmI = 0;
        var writes = 0;
        await using var backend = await CreateHarnessAsync((request, _) =>
        {
            Assert.Equal("Bearer offline-token", request.Headers.Authorization?.ToString());
            if (request.RequestUri!.AbsolutePath.EndsWith("/WhoAmI", StringComparison.Ordinal))
            {
                whoAmI++;
                return Task.FromResult(Fakes.SuccessResponse());
            }
            writes++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        });
        var prepared = await backend.CallAsync(new() { Operation = "auth.prepare", ProfileId = backend.ProfileId });
        Assert.Equal("complete", prepared.Kind);
        Assert.Null(prepared.Identity);
        Assert.Equal(0, whoAmI);
        Assert.True(OperationBinding.TryParse(prepared.Binding, out var binding));
        Assert.Equal(backend.ProfileId, binding.ProfileId);
        var wire = System.Text.Json.JsonSerializer.Serialize(prepared, BackendJson.Default.BackendEvent);
        Assert.DoesNotContain("offline-token", wire);
        Assert.DoesNotContain("user:offline", wire);

        for (var i = 0; i < 2; i++)
        {
            var verified = await backend.CallAsync(new() { Operation = "auth.prepare", ProfileId = backend.ProfileId, Verify = true });
            Assert.Equal(prepared.Binding, verified.Binding);
            Assert.Equal(Fakes.Identity, verified.Identity);
        }
        Assert.Equal(1, whoAmI);

        Assert.Equal(204, await backend.TransferAsync(new BackendRequest
        {
            Operation = "http.send", ProfileId = backend.ProfileId, Method = "PATCH", Path = Accounts, Binding = prepared.Binding
        }, null, Stream.Null));
        Assert.Equal(1, writes);
        Assert.Equal(1, backend.Authentication.Acquisitions);
    }

    [Theory]
    [InlineData("stamp")]
    [InlineData("revision")]
    [InlineData("profile")]
    public async Task StaleBindingsAreRejectedBeforeDispatch(string change)
    {
        var sends = 0;
        await using var backend = await CreateHarnessAsync((_, _) =>
        {
            sends++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        });
        var prepared = await backend.CallAsync(new() { Operation = "auth.prepare", ProfileId = backend.ProfileId });
        Assert.True(OperationBinding.TryParse(prepared.Binding, out var binding));
        var stale = change switch
        {
            "stamp" => binding with { Stamp = new string('A', 22) },
            "revision" => binding with { Revision = binding.Revision + 2 },
            _ => binding with { ProfileId = Guid.NewGuid() }
        };
        var rejected = await backend.CallAsync(new()
        {
            Operation = "http.send", ProfileId = backend.ProfileId, Method = "PATCH", Path = Accounts, Binding = stale.ToString()
        });
        Assert.Equal(("error", "bindingChanged", "notDispatched"), (rejected.Kind, rejected.Code, rejected.Outcome));
        Assert.Contains("was not sent", rejected.Message);
        Assert.Equal(0, sends);

        var malformed = await backend.CallAsync(new()
        {
            Operation = "http.send", ProfileId = backend.ProfileId, Method = "PATCH", Path = Accounts, Binding = "not-a-binding"
        });
        Assert.Equal(("configuration", "notDispatched"), (malformed.Code, malformed.Outcome));
        Assert.Equal(0, sends);
    }

    [Fact]
    public async Task ChangedPrincipalAfterTokenRejectionInvalidatesTheBinding()
    {
        var responses = new Queue<HttpStatusCode>([HttpStatusCode.Unauthorized]);
        var sends = 0;
        await using var backend = await CreateHarnessAsync((_, _) =>
        {
            sends++;
            return Task.FromResult(new HttpResponseMessage(responses.Count > 0 ? responses.Dequeue() : HttpStatusCode.NoContent));
        });
        var binding = (await backend.CallAsync(new() { Operation = "auth.prepare", ProfileId = backend.ProfileId })).Binding;
        var request = new BackendRequest { Operation = "http.send", ProfileId = backend.ProfileId, Method = "PATCH", Path = Accounts, Binding = binding };
        Assert.Equal(401, await backend.TransferAsync(request, null, Stream.Null));

        // The rejected token is evicted; silent renewal returns another account.
        backend.Authentication.Principal = "user:other";
        var rejected = await backend.CallAsync(request);
        Assert.Equal(("bindingChanged", "notDispatched"), (rejected.Code, rejected.Outcome));
        Assert.Equal(1, sends);
        var rebound = (await backend.CallAsync(new() { Operation = "auth.prepare", ProfileId = backend.ProfileId })).Binding;
        Assert.NotEqual(binding, rebound);
    }

    [Fact]
    public async Task SilentRenewalForTheSamePrincipalKeepsTheBinding()
    {
        await using var backend = await CreateHarnessAsync((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent)));
        backend.Authentication.Lifetime = TimeSpan.FromMinutes(1);
        var binding = (await backend.CallAsync(new() { Operation = "auth.prepare", ProfileId = backend.ProfileId })).Binding;
        for (var i = 0; i < 2; i++)
            Assert.Equal(204, await backend.TransferAsync(new BackendRequest
            {
                Operation = "http.send", ProfileId = backend.ProfileId, Method = "PATCH", Path = Accounts, Binding = binding
            }, null, Stream.Null));
        Assert.Equal(3, backend.Authentication.Acquisitions);
    }

    [Fact]
    public async Task RenameKeepsBindingsWhileRemovalAndRecreationDoNot()
    {
        var sends = 0;
        await using var backend = await CreateHarnessAsync((_, _) =>
        {
            sends++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        });
        var binding = (await backend.CallAsync(new() { Operation = "auth.prepare", ProfileId = backend.ProfileId })).Binding;
        var catalog = (await backend.CallAsync(new() { Operation = "profiles.list" })).Catalog!;
        var renamed = catalog.Profiles[0] with { Name = "Renamed" };
        Assert.Equal("complete", (await backend.CallAsync(new()
        {
            Operation = "profiles.save", Revision = catalog.Revision, Profiles = [renamed], CurrentIndex = 0
        })).Kind);
        var after = (await backend.CallAsync(new() { Operation = "profiles.list" })).Catalog!;
        Assert.Equal((backend.ProfileId, "Renamed", backend.ProfileId), (after.Profiles[0].Id!.Value, after.Profiles[0].Name, after.CurrentId!.Value));
        var send = new BackendRequest { Operation = "http.send", ProfileId = backend.ProfileId, Method = "PATCH", Path = Accounts, Binding = binding };
        Assert.Equal(204, await backend.TransferAsync(send, null, Stream.Null));

        // Same name and URL, but no ID: a new profile that never inherits the removed one's identity.
        var recreated = renamed with { Id = null };
        Assert.Equal("complete", (await backend.CallAsync(new()
        {
            Operation = "profiles.save", Revision = after.Revision, Profiles = [recreated]
        })).Kind);
        var replaced = (await backend.CallAsync(new() { Operation = "profiles.list" })).Catalog!;
        var successor = Assert.Single(replaced.Profiles).Id!.Value;
        Assert.NotEqual(backend.ProfileId, successor);
        Assert.Null(replaced.CurrentId);
        var removed = await backend.CallAsync(send);
        Assert.Equal(("profileNotFound", "notDispatched"), (removed.Code, removed.Outcome));
        var foreign = await backend.CallAsync(send with { ProfileId = successor });
        Assert.Equal(("bindingChanged", "notDispatched"), (foreign.Code, foreign.Outcome));
        Assert.Equal(1, sends);
    }

    [Fact]
    public async Task BulkSaveRejectsUnknownAndDuplicateIdentities()
    {
        await using var backend = await CreateHarnessAsync((_, _) => throw new InvalidOperationException());
        var catalog = (await backend.CallAsync(new() { Operation = "profiles.list" })).Catalog!;
        var saved = catalog.Profiles[0];
        foreach (var rows in new[] { new[] { saved with { Id = Guid.NewGuid() } }, [saved, saved with { Name = "Copy" }] })
        {
            var reply = await backend.CallAsync(new() { Operation = "profiles.save", Revision = catalog.Revision, Profiles = rows });
            Assert.Equal(("error", "configuration"), (reply.Kind, reply.Code));
        }
        Assert.Equal(catalog.Revision, (await backend.CallAsync(new() { Operation = "profiles.list" })).Catalog!.Revision);
        var outOfRange = await backend.CallAsync(new() { Operation = "profiles.save", Revision = catalog.Revision, Profiles = [saved], CurrentIndex = 1 });
        Assert.Equal("error", outOfRange.Kind);
    }

    [Fact]
    public async Task StaleOrganizationUrlIsRejectedBeforeAuthentication()
    {
        await using var backend = await CreateHarnessAsync((_, _) => throw new InvalidOperationException("Unexpected Web API request."));
        var rejected = await backend.CallAsync(new()
        {
            Operation = "http.send", ProfileId = backend.ProfileId, Method = "PATCH", Path = Accounts,
            OrganizationUrl = "https://other.crm.dynamics.com", Upload = true
        });
        Assert.Equal("profileChanged", rejected.Code);
        Assert.Contains("URL changed", rejected.Message);
        Assert.Equal(0, backend.Authentication.Acquisitions);
    }

    [Fact]
    public async Task CatalogSelectionIsByIdAndStaleSavesAreRejected()
    {
        await using var backend = await CreateHarnessAsync((_, _) => throw new InvalidOperationException());
        var later = new BackendProfile(null, "Alpha", Fakes.Profile.OrganizationUrl);
        var result = await backend.CallAsync(new() { Operation = "profiles.import", Profiles = [later], CurrentIndex = 0 });
        Assert.Equal("complete", result.Kind);
        var before = (await backend.CallAsync(new() { Operation = "profiles.list" })).Catalog!;
        var alpha = before.Profiles.Single(p => p.Name == "Alpha");
        Assert.Equal(alpha.Id, before.CurrentId);
        var wire = System.Text.Json.JsonSerializer.SerializeToElement(before, BackendJson.Default.BackendCatalog);
        Assert.Equal(["id", "name", "organizationUrl"], wire.GetProperty("profiles")[0].EnumerateObject().Select(item => item.Name));

        Assert.Equal("complete", (await backend.CallAsync(new() { Operation = "profiles.use", ProfileId = backend.ProfileId })).Kind);
        var after = (await backend.CallAsync(new() { Operation = "profiles.list" })).Catalog!;
        Assert.Equal(backend.ProfileId, after.CurrentId);

        var stale = await backend.CallAsync(new() { Operation = "profiles.save", Profiles = [alpha], Revision = before.Revision });
        Assert.Equal("profileChanged", stale.Code);
        Assert.Equal(2, (await backend.CallAsync(new() { Operation = "profiles.list" })).Catalog?.Profiles.Length);
        var saved = await backend.CallAsync(new() { Operation = "profiles.save", Profiles = [alpha], CurrentIndex = 0, Revision = after.Revision });
        Assert.Equal("complete", saved.Kind);
        var final = (await backend.CallAsync(new() { Operation = "profiles.list" })).Catalog!;
        Assert.Equal(alpha, Assert.Single(final.Profiles));
        Assert.Equal(alpha.Id, final.CurrentId);
    }

    [Fact]
    public async Task DraftTestDoesNotPersistAndOwnerIsForwardedForSignIn()
    {
        await using var backend = await CreateHarnessAsync((_, _) => throw new InvalidOperationException());
        var draft = new EnvironmentProfile("Unsaved", Fakes.Profile.OrganizationUrl);
        var tested = await backend.CallAsync(new() { Operation = "profiles.test", Profile = draft, SignInMethod = "wam", OwnerWindow = 42 });
        Assert.Equal(Fakes.Identity, tested.Identity);
        Assert.Equivalent(draft, backend.LastDraft!.Value.Item1);
        Assert.Equal(InteractiveSignInMethod.Wam, backend.LastDraft.Value.Item2);
        Assert.Equal((nint)42, backend.LastDraft.Value.Item3);
        Assert.Null(await backend.Profiles.FindAsync(draft.Name, TestContext.Current.CancellationToken));

        var signedIn = await backend.CallAsync(new() { Operation = "auth.signIn", ProfileId = backend.ProfileId, SignInMethod = "wam", OwnerWindow = 43 });
        Assert.Equal("complete", signedIn.Kind);
        Assert.True(OperationBinding.TryParse(signedIn.Binding, out _));
        Assert.Equal((InteractiveSignInMethod.Wam, (nint)43), backend.Authentication.LastSignIn);
    }

    [Fact]
    public async Task DismissedSignInReturnsCancellationWithoutACallerCancellation()
    {
        await using var backend = await BackendHarness.CreateAsync(Fakes.Profile, (_, _) => throw new InvalidOperationException(),
            TestContext.Current.CancellationToken, () => throw new SignInCancelledException(), TimeSpan.FromSeconds(45));
        var reply = await backend.CallAsync(new() { Operation = "profiles.test", Profile = Fakes.Profile, SignInMethod = "wam" });
        Assert.Equal("error", reply.Kind);
        Assert.Equal("cancelled", reply.Code);
    }

    [Fact]
    public async Task PostDispatchUnauthorizedIsTokenRejectedWithRespondedOutcome()
    {
        var dataRequests = 0;
        await using var backend = await BackendHarness.CreateAsync(Fakes.Profile, (_, _) =>
        {
            dataRequests++;
            var response = new HttpResponseMessage(HttpStatusCode.Unauthorized);
            response.Headers.Add("x-ms-service-request-id", "44444444-4444-4444-4444-444444444444");
            return Task.FromResult(response);
        }, TestContext.Current.CancellationToken, () => throw new InvalidOperationException(), TimeSpan.FromSeconds(45));

        var page = await backend.CallAsync(new()
        {
            Operation = "sql.page", ProfileId = backend.ProfileId, OrganizationUrl = Fakes.Profile.OrganizationUrl.AbsoluteUri,
            EntitySet = "accounts", FetchXml = """<fetch><entity name="account"><attribute name="name"/></entity></fetch>""",
            Columns = ["name"]
        });
        Assert.Equal(("error", "tokenRejected", "responded", (int?)401), (page.Kind, page.Code, page.Outcome, page.HttpStatus));
        Assert.Equal("Dev", page.Environment);
        Assert.Equal(1, dataRequests);
    }

    [Fact]
    public async Task HandlerFailureAfterHandoffReportsAnUnknownOutcome()
    {
        await using var backend = await CreateHarnessAsync((_, _) => throw new HttpRequestException("Connection reset."));
        var reply = await backend.CallAsync(new() { Operation = "http.send", ProfileId = backend.ProfileId, Method = "POST", Path = Accounts });
        Assert.Equal(("error", "unknown"), (reply.Kind, reply.Outcome));
        Assert.DoesNotContain("Connection reset", reply.Message);
    }

    [Fact]
    public async Task UploadCancelledBeforeHandoffIsNotDispatched()
    {
        await using var backend = await CreateHarnessAsync((_, _) => throw new InvalidOperationException("Network must not be reached."));
        var request = new BackendRequest
        {
            Id = Guid.NewGuid(), Operation = "http.send", ProfileId = backend.ProfileId, Method = "POST", Path = Accounts,
            Upload = true, ContentLength = 4
        };
        await backend.SendAsync(request);
        Assert.Equal("upload", (await backend.ReceiveAsync()).Kind);
        // The host abandons the request before streaming content, so nothing reached the HTTP handoff.
        await backend.SendAsync(new() { Id = request.Id, Operation = "cancel" });
        var reply = await backend.ReceiveAsync();
        Assert.Equal(("error", "cancelled", "notDispatched"), (reply.Kind, reply.Code, reply.Outcome));
    }

    [Fact]
    public async Task HandshakeIsRequiredAndMismatchedVersionsFailClosed()
    {
        await using var backend = await BackendHarness.CreateAsync(Fakes.Profile,
            (_, _) => throw new InvalidOperationException("Network must not be reached."), TestContext.Current.CancellationToken,
            timeout: TimeSpan.FromSeconds(45), negotiate: false);
        var early = await backend.CallAsync(new() { Operation = "profiles.list" });
        Assert.Equal(("error", "protocolMismatch", (int?)BackendServer.ProtocolVersion), (early.Kind, early.Code, early.Version));
        Assert.Contains("Reinstall or update Xrm Tools", early.Message);
        foreach (int? version in new int?[] { null, 1, BackendServer.ProtocolVersion + 1 })
        {
            var hello = await backend.CallAsync(new() { Operation = "hello", Version = version });
            Assert.Equal(("error", "protocolMismatch"), (hello.Kind, hello.Code));
            Assert.Equal("protocolMismatch", (await backend.CallAsync(new() { Operation = "profiles.list" })).Code);
        }
        var accepted = await backend.CallAsync(new() { Operation = "hello", Version = BackendServer.ProtocolVersion });
        Assert.Equal(("complete", (int?)BackendServer.ProtocolVersion), (accepted.Kind, accepted.Version));
        Assert.Equal("complete", (await backend.CallAsync(new() { Operation = "profiles.list" })).Kind);
        foreach (var removed in new[] { "profiles.rename", "profiles.resolveUrl", "auth.identity" })
            Assert.Equal(("configuration", "Unknown backend operation."), (await backend.CallAsync(new() { Operation = removed, ProfileId = backend.ProfileId }) is var gone ? (gone.Code, gone.Message) : default));
    }

    [Fact]
    public async Task StreamsBinaryUploadAndDownloadAndReusesWarmToken()
    {
        var payload = new byte[3 * 1024 * 1024];
        new Random(923).NextBytes(payload);
        var calls = 0;
        await using var backend = await CreateHarnessAsync(async (request, token) =>
        {
            Assert.Equal("Bearer offline-token", request.Headers.Authorization?.ToString());
            Assert.Equal("https://contoso.crm.dynamics.com" + Accounts, request.RequestUri!.AbsoluteUri);
            if (request.Method == HttpMethod.Post)
            {
                Assert.Equal("application/octet-stream", request.Content!.Headers.ContentType?.MediaType);
                Assert.Equal(payload, await request.Content.ReadAsByteArrayAsync(token));
            }
            calls++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(payload, writable: false)) };
        });

        using var input = new MemoryStream(payload, writable: false);
        using var downloaded = new MemoryStream();
        var post = await backend.TransferAsync(HttpMethod.Post, Accounts, input, downloaded, "application/octet-stream");
        Assert.Equal(200, post);
        Assert.Equal(payload, downloaded.ToArray());
        Assert.Equal(200, await backend.TransferAsync(HttpMethod.Get, Accounts, null, Stream.Null));
        Assert.Equal(2, calls);
        Assert.Equal(1, backend.Authentication.Acquisitions);
    }

    [Fact]
    public async Task BatchRelaysMultipartAndKeepsIndividualStatusLines()
    {
        using var get = new HttpRequestMessage(HttpMethod.Get, Accounts);
        using var write = new HttpRequestMessage(HttpMethod.Patch, Accounts + "(abc)") { Content = new StringContent("{\"name\":\"example\"}") };
        using var batch = new DataverseBatchContent(Fakes.Profile,
            [new DataverseBatchOperation(get), new DataverseChangeSet([new(write, "1")])]);
        using var upload = new MemoryStream();
        await batch.CopyToAsync(upload, TestContext.Current.CancellationToken);
        upload.Position = 0;
        const string response = "--result\r\nContent-Type: application/http\r\n\r\nHTTP/1.1 400 Bad Request\r\n\r\n--result--\r\n";
        await using var backend = await CreateHarnessAsync(async (request, token) =>
        {
            Assert.EndsWith("/$batch", request.RequestUri!.AbsolutePath);
            var mime = request.Content!.Headers.ContentType;
            Assert.Equal(batch.Headers.ContentType?.ToString(), mime?.ToString());
            var text = await request.Content.ReadAsStringAsync(token);
            Assert.Contains("GET https://contoso.crm.dynamics.com" + Accounts + " HTTP/1.1\r\n\r\n\r\n--batch_", text);
            Assert.Contains("Content-ID: 1\r\n", text);
            Assert.Contains("{\"name\":\"example\"}", text);
            var content = new StringContent(response);
            content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse("multipart/mixed; boundary=result");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        using var downloaded = new MemoryStream();
        Assert.Equal(200, await backend.TransferAsync(HttpMethod.Post, DataverseWebApi.ApiRoot + "$batch", upload, downloaded,
            batch.Headers.ContentType!.ToString()));
        Assert.Equal(response, System.Text.Encoding.UTF8.GetString(downloaded.ToArray()));
    }

    [Fact]
    public async Task CancellingARequestKeepsTheBackendAvailable()
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var backend = await CreateHarnessAsync(async (_, token) =>
        {
            reached.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        });
        var id = Guid.NewGuid();
        await backend.SendAsync(new() { Id = id, Operation = "http.send", ProfileId = backend.ProfileId, Method = "GET", Path = Accounts });
        await reached.Task.WaitAsync(TestContext.Current.CancellationToken);
        await backend.SendAsync(new() { Id = id, Operation = "cancel" });
        Assert.Equal("cancelled", (await backend.ReceiveAsync()).Code);
        var hello = await backend.CallAsync(new() { Operation = "hello", Version = BackendServer.ProtocolVersion });
        Assert.Equal(("complete", (int?)BackendServer.ProtocolVersion), (hello.Kind, hello.Version));
    }

    [Theory]
    [InlineData("https://other.example/api/data/v9.2/accounts", null)]
    [InlineData("/api/data/v9.2/../../foo", null)]
    [InlineData(Accounts, "Authorization")]
    [InlineData(Accounts, "Host")]
    public async Task RejectsUnscopedRequestsBeforeAuthentication(string path, string? header)
    {
        await using var backend = await CreateHarnessAsync((_, _) => throw new InvalidOperationException("Network must not be reached."));
        var result = await backend.CallAsync(new()
        {
            Operation = "http.send", ProfileId = backend.ProfileId, Method = "GET", Path = path,
            Headers = header is null ? null : new() { [header] = ["invalid"] }
        });
        Assert.Equal("configuration", result.Code);
        Assert.Equal(0, backend.Authentication.Acquisitions);
    }

    [Fact]
    public async Task InteractiveSignInForOneProfileDoesNotBlockAnotherProfile()
    {
        var token = TestContext.Current.CancellationToken;
        await using var backend = await CreateHarnessAsync((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent)));
        await backend.Profiles.ImportAsync([new EnvironmentProfile("Unrelated", new Uri("https://unrelated.crm.dynamics.com"))], null, token);
        var unrelated = BackendCatalog.From(await backend.Profiles.ReadCatalogAsync(token)).Profiles.Single(p => p.Name == "Unrelated").Id!.Value;
        var picker = new TaskCompletionSource();
        backend.Authentication.HoldSignIn = picker.Task;

        var signIn = new BackendRequest { Id = Guid.NewGuid(), Operation = "auth.signIn", ProfileId = backend.ProfileId, SignInMethod = "wam" };
        await backend.SendAsync(signIn);
        await backend.Authentication.SignInStarted.Task.WaitAsync(token);

        // The picker for the first profile stays open while the unrelated profile prepares and sends.
        var prepared = await backend.CallAsync(new() { Operation = "auth.prepare", ProfileId = unrelated });
        Assert.Equal("complete", prepared.Kind);
        Assert.Equal(204, await backend.TransferAsync(new BackendRequest
        {
            Operation = "http.send", ProfileId = unrelated, Method = "GET", Path = DataverseWebApi.ApiRoot + "WhoAmI", Binding = prepared.Binding
        }, null, Stream.Null));

        picker.SetResult();
        var completed = await backend.ReceiveAsync();
        Assert.Equal((signIn.Id, "complete"), (completed.Id, completed.Kind));
    }

    private static Task<BackendHarness> CreateHarnessAsync(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        BackendHarness.CreateAsync(Fakes.Profile, send, TestContext.Current.CancellationToken, () => Fakes.Identity, TimeSpan.FromSeconds(45));
}
