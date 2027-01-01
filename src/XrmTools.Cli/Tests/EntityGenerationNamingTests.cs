namespace XrmTools.Cli.Tests;

using System.Collections.Immutable;
using XrmTools.CodeGeneration;
using XrmTools.Environments;

public sealed class EntityGenerationNamingTests
{
    [Fact]
    public void AppliesPrefixesBeforeResolvingEnclosingCollisionsWithoutMutatingMetadata()
    {
        var metadata = Table("new_postalcode",
            Column("new_postalcode", "new_postalcode"),
            Column("other", "new_postalcodeValue"),
            Column("another", "new_postalcodeValue1"));
        var result = EntityGenerationNaming.Resolve(Declaration(), metadata,
            [new(["new_"], null)]);

        var table = Assert.IsType<EntityNamedTable>(result.Value);
        Assert.Equal("Postalcode", table.Name);
        Assert.Equal(["PostalcodeValue1", "PostalcodeValue2", "PostalcodeValue"],
            table.Attributes.Select(a => a.Name));
        Assert.Equal("new_postalcode", metadata.Columns[0].SchemaName);
    }

    [Fact]
    public void ReportsBothSourcesWhenPrefixReplacementCreatesCollision()
    {
        var result = EntityGenerationNaming.Resolve(Declaration(),
            Table("new_table", Column("first", "new_name"), Column("second", "Name")),
            [new(["new_"], "")]);

        Assert.Null(result.Value);
        var message = Assert.Single(result.Diagnostics).Message;
        Assert.Contains("first", message);
        Assert.Contains("second", message);
        Assert.Contains("'Name'", message);
        Assert.Contains("new_", message);
    }

    [Fact]
    public void DetectsDuplicateEnclosingNamesBeforeApplyingSuffix()
    {
        var result = EntityGenerationNaming.Resolve(Declaration(),
            Table("new_name", Column("first", "new_name"), Column("second", "Name")),
            [new(["new_"], "")]);

        Assert.Null(result.Value);
        Assert.Contains("first", Assert.Single(result.Diagnostics).Message);
        Assert.Contains("second", Assert.Single(result.Diagnostics).Message);
    }

    [Fact]
    public void ReportsBothSourcesForProjectWideTypeCollisions()
    {
        var first = Declaration() with { SourcePath = "first.cs" };
        var second = Declaration() with { LogicalName = "other", SourcePath = "second.cs" };
        var result = EntityGenerationNaming.ResolveProject(
            [(second, Table("Table") with { LogicalName = "other" }), (first, Table("new_table"))],
            [new(["new_"], "")]);

        var message = Assert.Single(result.Diagnostics).Message;
        Assert.Contains("first.cs", message);
        Assert.Contains("second.cs", message);
        Assert.Contains("'Table'", message);
        Assert.Contains("new_", message);
    }

    [Fact]
    public void RejectsIncompleteOrMissingSelectedMetadata()
    {
        var metadata = Table("new_table", Column("first", "new_first"));
        var declaration = Declaration(["missing"]);
        var missing = EntityGenerationNaming.Resolve(declaration, metadata, []);
        Assert.Contains("missing", Assert.Single(missing.Diagnostics).Message);

        var unrequested = EntityGenerationNaming.Resolve(Declaration(),
            metadata with { ColumnsState = DataverseMetadataCollectionState.Unrequested }, []);
        Assert.Contains("projection", Assert.Single(unrequested.Diagnostics).Message);
        var noReadValidity = EntityGenerationNaming.Resolve(Declaration(),
            Table("new_table", Column("first", "new_first") with { IsValidForRead = null }), []);
        Assert.Contains("read-validity", Assert.Single(noReadValidity.Diagnostics).Message);
    }

    [Fact]
    public void SelectsRequestedAttributesOrDefaultReadableNonDerivedAttributes()
    {
        var metadata = Table("new_table", Column("readable", "new_readable"),
            Column("unreadable", "new_unreadable") with { IsValidForRead = false },
            Column("derived", "new_derived") with { AttributeOf = "readable" });

        var all = EntityGenerationNaming.Resolve(Declaration(), metadata, []);
        Assert.Equal(["readable"], Assert.IsType<EntityNamedTable>(all.Value).Attributes.Select(a => a.Metadata.LogicalName));
        var selected = EntityGenerationNaming.Resolve(Declaration(["UNREADABLE", "derived"]), metadata, []);
        Assert.Equal(["derived", "unreadable"],
            Assert.IsType<EntityNamedTable>(selected.Value).Attributes.Select(a => a.Metadata.LogicalName));
    }

    [Fact]
    public void RejectsInvalidIdentifierAndCollisionWithGeneratedMetaType()
    {
        var invalid = EntityGenerationNaming.Resolve(Declaration(), Table("new_table", Column("bad", "new_")), [new(["new_"], "")]);
        Assert.Contains("invalid identifier", Assert.Single(invalid.Diagnostics).Message);
        var reserved = EntityGenerationNaming.Resolve(Declaration(), Table("new_table", Column("meta", "Meta")), []);
        Assert.Contains("generated nested type", Assert.Single(reserved.Diagnostics).Message);
    }

    [Fact]
    public void ReportsFieldMethodAndLookupTargetsCollisions()
    {
        var method = EntityGenerationNaming.Resolve(Declaration(), Table("new_table", Column("get", "Get")), []);
        Assert.Contains("generated method 'Get'", Assert.Single(method.Diagnostics).Message);

        var targets = EntityGenerationNaming.Resolve(Declaration(), Table("new_table",
            Column("lookup", "Account") with { AttributeType = "Lookup" },
            Column("other", "AccountTargets")), []);
        var message = Assert.Single(targets.Diagnostics).Message;
        Assert.Contains("lookup", message);
        Assert.Contains("other", message);
        Assert.Contains("AccountTargets", message);
    }

    private static GenerationEntityDeclaration Declaration(ImmutableArray<string> attributes = default) =>
        new("table", attributes.IsDefault ? [] : attributes, null, [], "entities.cs", 0);

    private static DataverseTableMetadata Table(string schema, params DataverseColumnMetadata[] columns) =>
        new(columns, [], [], LogicalName: "table", SchemaName: schema,
            ColumnsState: DataverseMetadataCollectionState.Present);

    private static DataverseColumnMetadata Column(string logical, string schema) =>
        new(logical, schema, "", "", "String", false, false, false, null,
            IsValidForRead: true, AttributeType: "String");
}
