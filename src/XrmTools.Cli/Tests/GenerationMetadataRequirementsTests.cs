namespace XrmTools.Cli.Tests;

using XrmTools.CodeGeneration;
using XrmTools.Environments;
using XrmTools.Runtime.Metadata;
using System.Collections.Concurrent;

public sealed class GenerationMetadataRequirementsTests
{
    [Fact]
    public void MergeUnionsNamedColumnsAndLetsAllColumnsDominate()
    {
        var merged = GenerationMetadataRequirements.Merge(new[]
        {
            new GenerationMetadataRequirements(new[]
            {
                new GenerationEntityMetadataRequirement("account", DataverseTableFields.SchemaName,
                    DataverseAttributeFields.LogicalName, new[] { "name" })
            }),
            new GenerationMetadataRequirements(new[]
            {
                new GenerationEntityMetadataRequirement("ACCOUNT", DataverseTableFields.EntitySetName,
                    DataverseAttributeFields.OptionSet, new[] { "statuscode" })
            }, new[] { "Update" }),
            new GenerationMetadataRequirements(new[]
            {
                new GenerationEntityMetadataRequirement("account", DataverseTableFields.PrimaryNameAttribute,
                    DataverseAttributeFields.Description)
            }, new[] { "UPDATE" })
        });
        var entity = Assert.Single(merged.Entities);
        Assert.Equal("account", entity.LogicalName);
        Assert.Equal(DataverseTableFields.SchemaName | DataverseTableFields.EntitySetName |
            DataverseTableFields.PrimaryNameAttribute, entity.TableFields);
        Assert.Equal(DataverseAttributeFields.LogicalName | DataverseAttributeFields.OptionSet |
            DataverseAttributeFields.Description, entity.AttributeFields);
        Assert.Null(entity.AttributeNames);
        Assert.Equal(["Update"], merged.SdkMessages);

        var namedOnly = GenerationMetadataRequirements.Merge(new[]
        {
            new GenerationMetadataRequirements(new[]
            {
                new GenerationEntityMetadataRequirement("account", DataverseTableFields.None,
                    DataverseAttributeFields.LogicalName, new[] { "name" })
            }),
            new GenerationMetadataRequirements(new[]
            {
                new GenerationEntityMetadataRequirement("account", DataverseTableFields.None,
                    DataverseAttributeFields.AttributeType, new[] { "statuscode" })
            })
        });
        Assert.Equal(["name", "statuscode"], Assert.Single(namedOnly.Entities).AttributeNames);
    }

    [Fact]
    public async Task LoaderMergesApiTablesWithEntitiesAndDeduplicatesMessagesAndGlobalChoices()
    {
        var session = new FakeSession();
        var apiId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        var requirements = GenerationMetadataRequirements.Merge(
        [
            new([
                new("account", DataverseTableFields.SchemaName, DataverseAttributeFields.DisplayName, ["name"]),
                new("contact", DataverseTableFields.LogicalName, DataverseAttributeFields.OptionSet, null)
            ], ["Update", "Update"], [apiId]),
            new([new("ACCOUNT", DataverseTableFields.EntitySetName, DataverseAttributeFields.Description, null)],
                ["update"], [apiId])
        ]);

        var snapshot = await GenerationMetadataLoader.LoadAsync(session, requirements);

        Assert.Equal(3, snapshot.Entities.Count);
        Assert.Equal(1, snapshot.CustomApis.Count);
        Assert.Equal(1, snapshot.SdkMessages.Count);
        Assert.Single(snapshot.SharedGlobalChoices);
        Assert.Equal(1, session.ApiReads);
        Assert.Equal(1, session.MessageReads);
        Assert.Equal(3, session.TableReads);
        Assert.True(session.MessageProjection!.RequestFields.HasFlag(
            DataverseSdkMessageRequestFields.PrimaryObjectTypeCode));
        Assert.True(session.Projections["account"].TableFields.HasFlag(DataverseTableFields.DisplayName));
        Assert.True(session.Projections["account"].TableFields.HasFlag(DataverseTableFields.Description));
        Assert.Null(session.Projections["account"].AttributeNames);
        Assert.Equal(DataverseAttributeFields.DisplayName | DataverseAttributeFields.Description |
            DataverseAttributeFields.LogicalName | DataverseAttributeFields.SchemaName | DataverseAttributeFields.AttributeType |
            DataverseAttributeFields.AttributeTypeName | DataverseAttributeFields.AttributeOf |
            DataverseAttributeFields.IsPrimaryId | DataverseAttributeFields.IsPrimaryName |
            DataverseAttributeFields.IsValidForRead | DataverseAttributeFields.IsValidForCreate |
            DataverseAttributeFields.IsValidForUpdate | DataverseAttributeFields.IsLogical |
            DataverseAttributeFields.RequiredLevel | DataverseAttributeFields.MaxLength |
            DataverseAttributeFields.Targets | DataverseAttributeFields.AutoNumberFormat |
            DataverseAttributeFields.OptionSet,
            session.Projections["account"].AttributeFields);
        Assert.Equal(DataverseAttributeFields.None, session.Projections["team"].AttributeFields);
    }

    [Fact]
    public async Task LoaderHonorsCancellationAndRejectsMissingRequiredMetadata()
    {
        var cancelled = new CancellationToken(canceled: true);
        var session = new FakeSession();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            GenerationMetadataLoader.LoadAsync(session, new(), cancelled));
        Assert.Equal(0, session.TableReads + session.ApiReads + session.MessageReads);

        session.MissingMessage = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => GenerationMetadataLoader.LoadAsync(session,
            new(sdkMessages: ["Missing"])));
        Assert.Equal(1, session.MessageReads);

        session.MissingMessage = false;
        session.MissingApiMetadata = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => GenerationMetadataLoader.LoadAsync(session,
            new(customApiIds: [Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb")])));

        session.MissingApiMetadata = false;
        session.MissingColumns = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => GenerationMetadataLoader.LoadAsync(session,
            new([new("account", DataverseTableFields.None, DataverseAttributeFields.LogicalName)])));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoaderRejectsConflictingLocalizedOrMissingGlobalChoiceData(bool missingOptions)
    {
        var session = new FakeSession
        {
            ChoiceForTable = table =>
            {
                var label = new DataverseLabelMetadata("Shared", [new(1033, "Shared"), new(1036,
                    missingOptions || table == "account" ? "Premier" : "Deuxième")]);
                return new("shared_choice", true, "Picklist", label, null,
                    missingOptions && table == "account" ? null : [],
                    missingOptions && table == "account"
                        ? DataverseMetadataCollectionState.Missing : DataverseMetadataCollectionState.Present);
            }
        };
        var requirements = new GenerationMetadataRequirements([
            new("account", DataverseTableFields.None, DataverseAttributeFields.LogicalName),
            new("contact", DataverseTableFields.None, DataverseAttributeFields.LogicalName)
        ]);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            GenerationMetadataLoader.LoadAsync(session, requirements));
        Assert.Contains(missingOptions ? "omitted options for global choice 'shared_choice'" :
            "conflicting metadata for global choice 'shared_choice'", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GlobalChoiceComparisonIncludesOptionDescriptions(bool conflict)
    {
        var session = new FakeSession
        {
            ChoiceForTable = table => new("shared_choice", true, "Picklist",
                new("Shared", [new(1033, "Shared")]), null,
                [new(1, new("One", [new(1033, "One")]),
                    new("First", [new(1036, conflict && table == "contact" ? "Différent" : "Premier")]))],
                DataverseMetadataCollectionState.Present)
        };
        var requirements = new GenerationMetadataRequirements([
            new("account", DataverseTableFields.None, DataverseAttributeFields.LogicalName),
            new("contact", DataverseTableFields.None, DataverseAttributeFields.LogicalName)
        ]);
        if (conflict)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                GenerationMetadataLoader.LoadAsync(session, requirements));
            Assert.Contains("conflicting metadata for global choice 'shared_choice'", error.Message);
        }
        else
        {
            var result = await GenerationMetadataLoader.LoadAsync(session, requirements);
            Assert.Single(result.SharedGlobalChoices);
        }
    }

    private sealed class FakeSession : IDataverseMetadataSession
    {
        private static readonly DataverseOptionSetMetadata GlobalChoice = new("shared_choice", true, "Picklist",
            new("Shared choice", []), new("Choice description", []),
            [new(1, new("One", []), new("First", []))], DataverseMetadataCollectionState.Present);

        private int tableReads;
        public int TableReads => Volatile.Read(ref tableReads);
        public int MessageReads { get; private set; }
        public DataverseSdkMessageProjection? MessageProjection { get; private set; }
        public int ApiReads { get; private set; }
        public bool MissingMessage { get; set; }
        public bool MissingApiMetadata { get; set; }
        public bool MissingColumns { get; set; }
        public Func<string, DataverseOptionSetMetadata>? ChoiceForTable { get; set; }
        public ConcurrentDictionary<string, DataverseTableProjection> Projections { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task<DataverseTableMetadata> GetTableAsync(string logicalName, DataverseTableProjection projection)
        {
            Interlocked.Increment(ref tableReads);
            Projections[logicalName] = projection;
            DataverseColumnMetadata[] columns = projection.AttributeFields == DataverseAttributeFields.None
                ? []
                : [new DataverseColumnMetadata("statuscode", "StatusCode", "Status", "", "Picklist",
                    false, false, true, null, AttributeType: "Picklist",
                    OptionSet: ChoiceForTable?.Invoke(logicalName) ?? GlobalChoice,
                    TargetsState: DataverseMetadataCollectionState.NotApplicable,
                    OptionSetState: DataverseMetadataCollectionState.Present)];
            return Task.FromResult(new DataverseTableMetadata(columns, [], [],
                EntitySetName: logicalName + "s", LogicalName: logicalName, SchemaName: logicalName,
                PrimaryIdAttribute: logicalName + "id",
                ColumnsState: MissingColumns ? DataverseMetadataCollectionState.Missing :
                    DataverseMetadataCollectionState.Present));
        }

        public Task<DataverseSdkMessageMetadata?> GetSdkMessageAsync(string name, DataverseSdkMessageProjection projection)
        {
            MessageReads++;
            MessageProjection = projection;
            return Task.FromResult<DataverseSdkMessageMetadata?>(MissingMessage ? null :
                new(null, name, false, null, null, null, null, 0,
                    [], DataverseMetadataCollectionState.Present));
        }

        public Task<DataverseCustomApiMetadata?> GetCustomApiAsync(Guid id)
        {
            ApiReads++;
            return Task.FromResult<DataverseCustomApiMetadata?>(new(id, "new_DoThing", "Do thing", "Do thing", null,
                false, 0, "account", false, null,
                [new("Target", "Target", null, 2, "account", true)],
                [new("Result", "Result", null, 0, null, null),
                    new("AlsoResult", "Also result", null, 0, "contact", null),
                    new("ForTeam", "For team", null, 2, "team", null)],
                MissingApiMetadata ? DataverseMetadataCollectionState.Missing : DataverseMetadataCollectionState.Present,
                DataverseMetadataCollectionState.Present));
        }

        public Task<DataverseTableCatalogItem[]> GetTableCatalogAsync(bool includeDisplayNames = true) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, string?>> GetDateTimeBehaviorsAsync(string logicalName, IReadOnlyCollection<string>? attributeNames = null) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, int?>> GetStringMaxLengthsAsync(string logicalName, IReadOnlyCollection<string>? attributeNames = null) => throw new NotSupportedException();
        public Task<IReadOnlyList<DataverseChoiceOption>> GetChoiceOptionsAsync(string table, string column, DataverseChoiceKind kind) => throw new NotSupportedException();
        public Task<IReadOnlyList<DataverseChoiceOption>> GetChoiceOptionsForColumnAsync(string table, string column) => throw new NotSupportedException();
        public Task<DataverseColumnDetails> GetColumnDetailsAsync(string table, string column) => throw new NotSupportedException();
    }
}
