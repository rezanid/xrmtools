namespace XrmTools.Tests.FetchXml;

using System;
using System.Text.Json;
using System.Windows;
using System.Xml.Linq;
using XrmTools.DataverseExplorer.Models;
using XrmTools.OData;
using XrmTools.DataverseExplorer.Services;
using XrmTools.FetchXml;
using Xunit;

public class FetchXmlExplorerDropTests
{
    [Fact]
    public void ExplorerDragDataKeepsTheColumnAndRelationshipAlongsideTheODataPayload()
    {
        var table = new TableNode { LogicalName = "account" };
        var columns = new TableGroupNode { Parent = table };
        var column = new TableColumnNode { LogicalName = "name", Parent = columns };
        var columnData = new ExplorerODataDragItem("accounts", "name").CreateDataObject();
        FetchXmlExplorerDragItem.FromNode(column).WriteTo(columnData);
        Assert.Equal(new FetchXmlExplorerDragItem("account", Column: "name"), FetchXmlExplorerDragItem.Read(columnData));

        var relations = new TableGroupNode { Parent = table };
        var relationship = new TableRelationshipNode
        {
            Parent = relations, RelationType = "One-To-Many", ReferencedEntity = "account", ReferencedAttribute = "accountid",
            ReferencingEntity = "contact", ReferencingAttribute = "parentcustomerid"
        };
        var relationData = new DataObject(DataFormats.UnicodeText, "contact");
        FetchXmlExplorerDragItem.FromNode(relationship).WriteTo(relationData);
        Assert.Equal(new FetchXmlExplorerDragItem("account", Join: new("contact", "parentcustomerid", "accountid")),
            FetchXmlExplorerDragItem.Read(relationData));
    }

    [Fact]
    public void TableMenuAndBlankDropStartABoundedQueryWithLogicalNames()
    {
        var template = TableFetchXmlCommandProvider.CreateTemplate("account", "name");
        var edit = FetchXmlExplorerDropEdit.Plan("", 0, new("account", PrimaryColumn: "name"), Environment.NewLine, "  ");
        Assert.Equal("account.fetch", template.FileName);
        Assert.Equal(template.Content, edit.Text);
        var query = XElement.Parse(template.Content);
        Assert.Equal("10", (string)query.Attribute("top"));
        Assert.Equal("account", (string)query.Element("entity").Attribute("name"));
        Assert.Equal("name", (string)query.Element("entity").Element("attribute").Attribute("name"));
    }

    [Theory]
    [InlineData("<|fetch />")]
    [InlineData("<fetch>|</fetch>")]
    public void TableCanFillAnExistingFetchRoot(string text)
    {
        var query = XElement.Parse(Apply(text, new("account")));
        Assert.Equal("account", (string)query.Element("entity").Attribute("name"));
    }

    [Fact]
    public void TableDropReplacesOnlyTheEntityNameValue()
    {
        Assert.Equal("<fetch><entity name='account' alias='a' /></fetch>",
            Apply("<fetch><entity name='co|ntact' alias='a' /></fetch>", new("account")));
    }

    [Theory]
    [InlineData("<fetch>\n  <entity name=\"ac|count\" />\n</fetch>")]
    [InlineData("<fetch>\n  <ent|ity name=\"account\">\n  </entity>\n</fetch>")]
    public void ColumnDropAddsAnIndentedSelection(string text)
    {
        Assert.Equal("<fetch>\n  <entity name=\"account\">\n    <attribute name=\"name\" />\n  </entity>\n</fetch>",
            Apply(text, new("account", Column: "name")));
    }

    [Fact]
    public void FilterDropPlacesTheCaretBetweenTheNewValueQuotes()
    {
        var text = Apply("<fetch>\n  <entity name='account'>\n    <fil|ter />\n  </entity>\n</fetch>",
            new("account", Column: "name"), showCaret: true);
        Assert.Contains("attribute=\"name\" operator=\"eq\" value=\"|\"", text);
        XElement.Parse(text.Replace("|", ""));
    }

    [Fact]
    public void LinkedColumnDropUsesTheLinkedTable()
    {
        var query = XElement.Parse(Apply("""
            <fetch>
              <entity name="account">
                <link-entity name="contact">
                  <attribute name="ol|d" />
                </link-entity>
              </entity>
            </fetch>
            """, new("contact", Column: "fullname")));
        Assert.Equal("fullname", (string)query.Element("entity").Element("link-entity").Element("attribute").Attribute("name"));
    }

    [Fact]
    public void RelationshipDropAddsJoinColumnsInFetchXmlOrder()
    {
        var query = XElement.Parse(Apply("<fetch><ent|ity name='account' /></fetch>",
            new("account", Join: new("contact", "parentcustomerid", "accountid"))));
        var link = query.Element("entity").Element("link-entity");
        Assert.Equal("contact", (string)link.Attribute("name"));
        Assert.Equal("parentcustomerid", (string)link.Attribute("from"));
        Assert.Equal("accountid", (string)link.Attribute("to"));
    }

    [Theory]
    [InlineData("""[{"label":"ber_question_response","link":{"table":"ber_response","from":"ber_questionid","to":"ber_questionid"}}]""",
        "ber_response", null)]
    [InlineData("""[{"label":"ber_question_response","link":{"table":"ber_intersect","from":"ber_questionid","to":"ber_questionid","child":{"table":"ber_response","from":"ber_responseid","to":"ber_responseid"}}}]""",
        "ber_intersect", "ber_response")]
    public void LanguageServerRelationshipReplyDeserializesAndInsertsThroughTheEditorPlanner(
        string reply, string linkTable, string childTable)
    {
        const string source = """<fetch><entity name="ber_question" /></fetch>""";
        const int offset = 12;
        var choices = JsonSerializer.Deserialize<FetchXmlRelationshipChoice[]>(reply);
        var choice = Assert.Single(choices);
        Assert.Equal("ber_question_response", choice.Label);
        Assert.NotNull(choice.Link);
        FetchXmlExplorerDropEdit.Plan(source, offset, new("ber_response"), "\n", "  ", out var target);
        var edit = FetchXmlExplorerDropEdit.PlanRelationship(source, target, choice.Link, "\n", "  ");
        Assert.NotNull(edit);
        var updated = source.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.Text);
        var link = XElement.Parse(updated).Element("entity").Element("link-entity");
        Assert.Equal(linkTable, (string)link.Attribute("name"));
        Assert.Equal("ber_questionid", (string)link.Attribute("from"));
        Assert.Equal("ber_questionid", (string)link.Attribute("to"));
        Assert.Equal(childTable, (string)link.Element("link-entity")?.Attribute("name"));
    }

    [Theory]
    [InlineData("""{"label":"relationship"}""")]
    [InlineData("""{"label":"relationship","link":{"table":"ber_response","from":"ber_questionid"}}""")]
    [InlineData("""{"label":"relationship","link":{"table":"ber_intersect","from":"qid","to":"qid","child":{"table":"ber_response"}}}""")]
    public void IncompleteRelationshipRepliesDoNotProduceAnEdit(string reply)
    {
        const string source = """<fetch><entity name="ber_question" /></fetch>""";
        var choice = JsonSerializer.Deserialize<FetchXmlRelationshipChoice>(reply);
        FetchXmlExplorerDropEdit.Plan(source, 12, new("ber_response"), "\n", "  ", out var target);
        Assert.NotNull(target);
        Assert.False(FetchXmlExplorerDropEdit.IsValidRelationship(choice.Link));
        Assert.Null(FetchXmlExplorerDropEdit.PlanRelationship(source, target, choice.Link, "\n", "  "));
    }

    [Theory]
    [InlineData("<fetch><ent|ity name='account' /></fetch>")]
    [InlineData("<fetch><entity name='ac|count' /></fetch>")]
    public void ATableDropResolvesTheExistingEntityBeforeANameReplacement(string marked)
    {
        var source = marked.Replace("|", "");
        FetchXmlExplorerDropEdit.Plan(source, marked.IndexOf('|'), new("contact"), "\n", "  ", out var target);
        Assert.NotNull(target);
        var link = new FetchXmlRelationshipLink("contact", "parentcustomerid", "accountid");
        var edit = FetchXmlExplorerDropEdit.PlanRelationship(source, target, link, "\n", "  ");
        Assert.NotNull(edit);
        var updated = source.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.Text);
        var entity = XElement.Parse(updated).Element("entity");
        Assert.Equal("account", (string)entity.Attribute("name"));
        Assert.Equal("contact", (string)entity.Element("link-entity").Attribute("name"));
    }

    [Fact]
    public void TableDropBuildsAndDeduplicatesANestedIntersectLink()
    {
        const string source = "<fetch>\n  <entity name='account' />\n</fetch>";
        int offset = source.IndexOf("<entity", StringComparison.Ordinal);
        var item = new FetchXmlExplorerDragItem("contact");
        var link = new FetchXmlRelationshipLink("junction", "accountref", "accountid", new("contact", "contactid", "contactref"));
        FetchXmlExplorerDropEdit.Plan(source, offset, item, "\n", "  ", out var target);
        var edit = FetchXmlExplorerDropEdit.PlanRelationship(source, target, link, "\n", "  ");
        Assert.NotNull(edit);
        var updated = source.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.Text);
        Assert.Contains("\n    <link-entity name=\"junction\" from=\"accountref\" to=\"accountid\" intersect=\"true\">\n" +
            "      <link-entity name=\"contact\" from=\"contactid\" to=\"contactref\" />\n    </link-entity>", updated);
        FetchXmlExplorerDropEdit.Plan(updated, offset, item, "\n", "  ", out target);
        Assert.Null(FetchXmlExplorerDropEdit.PlanRelationship(updated, target, link, "\n", "  "));
    }

    [Theory]
    [InlineData("<fetch><ent|ity name='contact' /></fetch>")]
    [InlineData("<fetch><entity name='account'><!-- drop |here --></entity></fetch>")]
    [InlineData("<fetch><ent|ity name='account'><attribute name='name' /></entity></fetch>")]
    [InlineData("<fetch><entity name='account'><filter><condition attribute='na|me' entityname='child' operator='eq' value='' /></filter></entity></fetch>")]
    public void ColumnDropAvoidsIncompatibleTargets(string text)
    {
        Assert.Null(FetchXmlExplorerDropEdit.Plan(text.Replace("|", ""), text.IndexOf('|'), new("account", Column: "name"), "\n", "  "));
    }

    private static string Apply(string text, FetchXmlExplorerDragItem item, bool showCaret = false)
    {
        int offset = text.IndexOf('|');
        var source = text.Remove(offset, 1);
        var edit = FetchXmlExplorerDropEdit.Plan(source, offset, item, "\n", "  ");
        Assert.NotNull(edit);
        var result = source.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.Text);
        return showCaret ? result.Insert(edit.Start + edit.CaretOffset, "|") : result;
    }
}
