namespace XrmTools.Cli.Tests;

using System.Net;
using System.Text;
using System.Security.Cryptography;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using XrmTools.CodeGeneration;
using XrmTools.Connections;
using XrmTools.Environments;
using XrmTools.Runtime.Metadata;

public sealed class EntityGenerationTests
{
    [Fact]
    public async Task EntityArtifactFingerprintAndOutputIgnoreUnrelatedMethodEdits()
    {
        string root = FindRepositoryRoot();
        string directory = Path.Combine(root, "src", "Testbed", "SdkStyle", "SdkPluginsCS10");
        string projectPath = Path.Combine(directory, "SdkPluginsCS10.csproj");
        string inputPath = Path.Combine(directory, "Entities.cs");
        var opened = await ProjectContextLoader.OpenAsync(new(projectPath, "Release", "AnyCPU"),
            TestContext.Current.CancellationToken);
        Assert.True(opened.Context is not null, string.Join(Environment.NewLine, opened.Diagnostics));
        using var project = opened.Context!;
        var template = EntityTemplateResolver.Resolve(new FileTemplateContentSource(), inputPath,
            projectDirectory: directory);
        Assert.NotNull(template.Value);
        var options = new EntityRenderOptions("SdkPluginsCS10", "Entities.cs",
            "[GeneratedCode(\"TemplatedCodeGenerator\", \"2.10.0.0\")]");
        var session = new DataverseMetadataSession(
            new EnvironmentProfile("Synthetic", new Uri("https://example.invalid/")),
            new SyntheticG1Sender(), TestContext.Current.CancellationToken);
        var additionalInputs = new[]
        {
            new GenerationArtifactFingerprintPart("effective-namespace", options.DefaultNamespace),
            new GenerationArtifactFingerprintPart("template", template.Value!.Content)
        };

        var before = await project.AnalyzeDeclarationsAsync(TestContext.Current.CancellationToken);
        string fingerprintBefore = GenerationArtifactFingerprint.ForDeclarations(before,
            GenerationArtifactFamily.Entity, "Entities.cs", additionalInputs);
        var first = await EntityGeneration.GenerateAsync(project, inputPath, session, template.Value!,
            options, TestContext.Current.CancellationToken);
        Assert.NotNull(first.Value);

        string source = await File.ReadAllTextAsync(inputPath, TestContext.Current.CancellationToken);
        project.UpdateDocument(inputPath, source + """

            // This handwritten method does not contribute to entity generation.
            public static class UnrelatedSource
            {
                public static int ReadValue() => 1;
            }
            """);

        var after = await project.AnalyzeDeclarationsAsync(TestContext.Current.CancellationToken);
        string fingerprintAfter = GenerationArtifactFingerprint.ForDeclarations(after,
            GenerationArtifactFamily.Entity, "Entities.cs", additionalInputs);
        var second = await EntityGeneration.GenerateAsync(project, inputPath, session, template.Value!,
            options, TestContext.Current.CancellationToken);

        Assert.Equal(fingerprintBefore, fingerprintAfter);
        Assert.Equal(first.Value, second.Value);
    }

    [Fact]
    public async Task GeneratesSdkG1AccountFromDeclarationThroughRuntimeAndCompiles()
    {
        string root = FindRepositoryRoot();
        string directory = Path.Combine(root, "src", "Testbed", "SdkStyle", "SdkPluginsCS10");
        string projectPath = Path.Combine(directory, "SdkPluginsCS10.csproj");
        string inputPath = Path.Combine(directory, "Entities.cs");
        var opened = await ProjectContextLoader.OpenAsync(new(projectPath, "Release", "AnyCPU"),
            TestContext.Current.CancellationToken);
        Assert.True(opened.Context is not null, string.Join(Environment.NewLine, opened.Diagnostics));
        using var project = opened.Context!;
        var originalCompilation = Assert.IsAssignableFrom<CSharpCompilation>(await project.GetCompilationAsync());
        var originalAccount = originalCompilation.GetTypeByMetadataName("SdkPluginsCS10.Account");
        Assert.NotNull(originalAccount);
        var outputDocument = Assert.Single(project.Project.Documents.Where(document => document.Name == "Entities.g.cs"));
        project.UpdateDocument(outputDocument.FilePath!, "");
        var declarations = await project.AnalyzeDeclarationsAsync(TestContext.Current.CancellationToken);
        Assert.Equal("account", Assert.Single(declarations.ForInput("Entities.cs").Entities).LogicalName);
        Assert.Contains(declarations.MetadataRequirements.Entities, item =>
            item.LogicalName == "account" && item.AttributeNames is null);

        var sender = new SyntheticG1Sender();
        var session = new DataverseMetadataSession(
            new EnvironmentProfile("Synthetic", new Uri("https://example.invalid/")), sender,
            TestContext.Current.CancellationToken);
        var resolved = EntityTemplateResolver.Resolve(new FileTemplateContentSource(), inputPath,
            projectDirectory: directory);
        Assert.True(resolved.Value is not null, string.Join("; ", resolved.Diagnostics));
        var options = new EntityRenderOptions("SdkPluginsCS10", "Entities.cs",
            "[GeneratedCode(\"TemplatedCodeGenerator\", \"2.10.0.0\")]");
        var generated = await EntityGeneration.GenerateAsync(project, inputPath, session, resolved.Value!,
            options, TestContext.Current.CancellationToken);
        Assert.True(generated.Value is not null, string.Join("; ", generated.Diagnostics));
        var repeat = await EntityGeneration.GenerateAsync(project, inputPath, session, resolved.Value!,
            options, TestContext.Current.CancellationToken);
        Assert.Equal(generated.Value, repeat.Value);
        Assert.Equal(3, sender.Requests);

        project.UpdateDocument(outputDocument.FilePath!, generated.Value!);
        var compilation = Assert.IsAssignableFrom<CSharpCompilation>(await project.GetCompilationAsync());
        var errors = compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.True(errors.Length == 0, string.Join(Environment.NewLine, errors.Select(error => error.ToString())));
        foreach (var nullable in new[] { NullableContextOptions.Enable, NullableContextOptions.Disable })
        {
            using var image = new MemoryStream();
            var emitted = compilation.WithOptions(compilation.Options.WithNullableContextOptions(nullable)).Emit(image);
            Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
        }

        var generatedAccount = compilation.GetTypeByMetadataName("SdkPluginsCS10.Account");
        Assert.NotNull(generatedAccount);
        Assert.Equal(["AccountCategoryCode", "AccountNumber", "Description", "Name"],
            generatedAccount.GetMembers().OfType<IPropertySymbol>().Select(property => property.Name));
        var fields = generatedAccount.GetTypeMembers("Meta").Single().GetTypeMembers("Fields").Single();
        Assert.Equal(["AccountCategoryCode", "AccountNumber", "Description", "Name"],
            fields.GetMembers().OfType<IFieldSymbol>()
                .Where(field => field.HasConstantValue && field.ConstantValue is string)
                .Select(field => field.Name));
        Assert.Contains("new string[] {AccountCategoryCode,AccountNumber,Description,Name,};", generated.Value!,
            StringComparison.Ordinal);
        foreach (string name in new[] { "AccountCategoryCode", "Name", "Description", "AccountNumber" })
        {
            var actual = Assert.Single(generatedAccount.GetMembers(name).OfType<IPropertySymbol>());
            var expected = Assert.Single(originalAccount.GetMembers(name).OfType<IPropertySymbol>());
            Assert.Equal(expected.Type.ToDisplayString(), actual.Type.ToDisplayString());
            Assert.Equal(expected.GetMethod is not null, actual.GetMethod is not null);
            Assert.Equal(expected.SetMethod is not null, actual.SetMethod is not null);
            var originalField = Assert.Single(originalAccount.GetTypeMembers("Meta")).GetTypeMembers("Fields").Single()
                .GetMembers(name).OfType<IFieldSymbol>().Single();
            var generatedField = Assert.Single(generatedAccount.GetTypeMembers("Meta")).GetTypeMembers("Fields").Single()
                .GetMembers(name).OfType<IFieldSymbol>().Single();
            Assert.Equal(originalField.ConstantValue, generatedField.ConstantValue);
        }
        var category = generatedAccount.GetTypeMembers("Meta").Single().GetTypeMembers("OptionSets").Single()
            .GetTypeMembers("Category").Single();
        Assert.Equal(1, Assert.Single(category.GetMembers("Preferredcustomer").OfType<IFieldSymbol>()).ConstantValue);
        Assert.Equal(2, Assert.Single(category.GetMembers("Standard").OfType<IFieldSymbol>()).ConstantValue);
        var fixtureCategory = originalAccount.GetTypeMembers("Meta").Single().GetTypeMembers("OptionSets").Single()
            .GetTypeMembers("Category").Single();
        Assert.Equal(1, Assert.Single(fixtureCategory.GetMembers("PreferredCustomer").OfType<IFieldSymbol>()).ConstantValue);
        Assert.NotEmpty(generated.Value!);
        Assert.Equal("629f672b4e707d89684b50344c874e995709b543ca9c59a2a800fdf9bcfea1a4",
            ExactOutputHash(generated.Value!));

        var failedSession = new DataverseMetadataSession(
            new EnvironmentProfile("Synthetic", new Uri("https://example.invalid/")),
            new SyntheticG1Sender { Fail = true }, TestContext.Current.CancellationToken);
        var failed = await EntityGeneration.GenerateAsync(project, inputPath, failedSession, resolved.Value!,
            options, TestContext.Current.CancellationToken);
        Assert.Null(failed.Value);
        Assert.Contains(failed.Diagnostics, diagnostic => diagnostic.Code == "entity.metadata_failed");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            EntityGeneration.GenerateAsync(project, inputPath, session, resolved.Value!, options, cancelled.Token));
    }

    [Fact]
    public async Task BootstrapsMissingExistingAndStaleEntityOutputsOnlyInMemory()
    {
        string root = FindRepositoryRoot();
        string directory = Path.Combine(root, "src", "Testbed", "SdkStyle", "SdkPluginsCS10");
        string projectPath = Path.Combine(directory, "SdkPluginsCS10.csproj");
        string inputPath = Path.Combine(directory, "Entities.cs");
        var opened = await ProjectContextLoader.OpenAsync(new(projectPath, "Release", "AnyCPU"));
        Assert.True(opened.Context is not null, string.Join(Environment.NewLine, opened.Diagnostics));
        using var project = opened.Context!;
        var outputDocument = Assert.Single(project.Project.Documents.Where(document => document.Name == "Entities.g.cs"));
        string outputPath = outputDocument.FilePath!;
        string diskOutput = await File.ReadAllTextAsync(outputPath);
        project.UpdateDocument(outputPath, "");
        project.UpdateDocument(inputPath, """
            using XrmTools.Meta.Attributes;
            [assembly: Entity("account", BaseType = typeof(CustomBase))]
            public class CustomBase : Microsoft.Xrm.Sdk.Entity { }
            """);

        var template = EntityTemplateResolver.Resolve(new FileTemplateContentSource(), inputPath,
            projectDirectory: directory).Value!;
        var sources = new[]
        {
            new EntityGenerationSource(inputPath, null, template,
                new("SdkPluginsCS10", "Entities.cs", "[GeneratedCode(\"TemplatedCodeGenerator\", \"2.10.0.0\")]"))
        };
        var sender = new SyntheticG1Sender();
        var session = new DataverseMetadataSession(
            new EnvironmentProfile("Synthetic", new Uri("https://example.invalid/")), sender,
            TestContext.Current.CancellationToken);

        project.RemoveDocument(outputPath);
        var missing = await EntityGeneration.GenerateAndStageProjectAsync(project, sources, session,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(missing.Value);
        string generatedText = Assert.Single(missing.Value.Generated.Entities).Content;
        Assert.Contains("CustomBase", generatedText, StringComparison.Ordinal);
        Assert.Contains(project.Project.Documents, document => document.FilePath == outputPath);
        Assert.Equal("account", Assert.Single(missing.Value.Declarations.Entities).LogicalName);
        var bootstrappedAccount = (await project.GetCompilationAsync())!.GetTypeByMetadataName("SdkPluginsCS10.Account");
        Assert.NotNull(bootstrappedAccount);
        Assert.Equal("CustomBase", bootstrappedAccount.BaseType!.Name);

        project.UpdateDocument(outputPath, generatedText + "\n// stale output marker\n");
        var stale = await EntityGeneration.GenerateAndStageProjectAsync(project, sources, session,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(stale.Value);
        Assert.DoesNotContain("stale output marker", Assert.Single(stale.Value.Generated.Entities).Content,
            StringComparison.Ordinal);
        Assert.Equal(missing.Value.Declarations.Fingerprint, stale.Value.Declarations.Fingerprint);

        var existing = await EntityGeneration.GenerateAndStageProjectAsync(project, sources, session,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(existing.Value);
        Assert.Equal(generatedText, Assert.Single(existing.Value.Generated.Entities).Content);
        Assert.Same(stale.Value.Declarations, existing.Value.Declarations);
        Assert.Equal(3, sender.Requests);
        Assert.Equal(diskOutput, await File.ReadAllTextAsync(outputPath));
    }

    [Fact]
    public async Task GeneratesProjectWideEntitiesAndSharedChoicesFromCSharpAndYamlInputs()
    {
        string root = FindRepositoryRoot();
        string directory = Path.Combine(root, "src", "Testbed", "SdkStyle", "SdkPluginsCS10");
        string projectPath = Path.Combine(directory, "SdkPluginsCS10.csproj");
        string entitiesPath = Path.Combine(directory, "Entities.cs");
        string contactPath = Path.Combine(directory, "ContactEntities.cs");
        string yamlPath = Path.Combine(directory, "Rental.entity.yaml");
        var opened = await ProjectContextLoader.OpenAsync(new(projectPath, "Release", "AnyCPU"),
            TestContext.Current.CancellationToken);
        Assert.True(opened.Context is not null, string.Join(Environment.NewLine, opened.Diagnostics));
        using var project = opened.Context!;
        var existingCompilation = Assert.IsAssignableFrom<CSharpCompilation>(await project.GetCompilationAsync());
        var existingOutput = Assert.Single(project.Project.Documents.Where(document => document.Name == "Entities.g.cs"));
        project.UpdateDocument(existingOutput.FilePath!, "");
        project.UpdateDocument(entitiesPath, """
            using XrmTools.Meta.Attributes;
            [assembly: Entity("account")]
            [assembly: CodeGenGlobalOptionSet(GlobalOptionSetGenerationMode.GlobalOptionSetFile)]
            [assembly: CodeGenReplacePrefixes("xrmt_", "")]
            """);
        project.AddDocument(contactPath, """
            using XrmTools.Meta.Attributes;
            [assembly: Entity("contact", AttributeNames = "lastname,xrmt_customertier")]
            """);

        var bundledEntity = EntityTemplateResolver.Resolve(new FileTemplateContentSource(), entitiesPath,
            projectDirectory: directory).Value!;
        string customTemplateDirectory = Path.Combine(Path.GetTempPath(), "xrmtools-custom-template");
        var customFiles = new MemoryTemplates(new Dictionary<string, string>
        {
            [Path.Combine(customTemplateDirectory, "EntityBody.sbncs")] = bundledEntity.Content
        }, Path.Combine(root, "src", "XrmTools", "CodeGenTemplates"));
        var customEntity = new EntityTemplate(Path.Combine(customTemplateDirectory, "CustomEntity.sbncs"),
            "// {{ (model.entity_definitions[0].attributes | get_attribute_by_name 'xrmt_condition').option_set.display_name | get_label 1033 }}\n" +
            "{{ include 'EntityBody.sbncs' }}", customFiles);
        var globalTemplate = EntityTemplateResolver.ResolveGlobalChoices(new FileTemplateContentSource(),
            projectDirectory: directory).Value!;
        const string yaml = """
            entities:
              - logicalName: xrmt_equipment
                attributeNames: xrmt_name,xrmt_condition,xrmt_categoryid,xrmt_equipmentcategory
              - logicalName: xrmt_rentalline
                attributeNames: xrmt_returncondition,xrmt_quantity
            replacePrefixes:
              - prefixes: xrmt_
                replaceWith: ""
            globalOptionSetCodeGen:
              mode: GlobalOptionSetFile
            """;
        var entityOptions = new EntityRenderOptions("SdkPluginsCS10", "Entities.cs",
            "[GeneratedCode(\"TemplatedCodeGenerator\", \"2.10.0.0\")]");
        var sources = new[]
        {
            new EntityGenerationSource(entitiesPath, null, bundledEntity, entityOptions),
            new EntityGenerationSource(contactPath, null, bundledEntity, entityOptions with { InputFileName = "ContactEntities.cs" }),
            new EntityGenerationSource(yamlPath, yaml, customEntity, entityOptions with { InputFileName = "Rental.entity.yaml" })
        };
        var session = new SyntheticProjectMetadataSession(SyntheticEquipmentRentalMetadata());
        var generated = await EntityGeneration.GenerateProjectAsync(project, sources, session, globalTemplate,
            TestContext.Current.CancellationToken);
        Assert.True(generated.Value is not null, string.Join(Environment.NewLine, generated.Diagnostics));

        Assert.Equal(["account", "contact", "xrmt_equipment", "xrmt_rentalline"],
            session.RequestedTables.Order(StringComparer.Ordinal));
        Assert.Equal(4, session.RequestCount);
        Assert.Equal(3, generated.Value!.Entities.Length);
        Assert.Equal(["Entities.g.cs", "ContactEntities.g.cs", "Rental.entity.g.cs"],
            generated.Value.Entities.Select(output => Path.GetFileName(output.Path)));
        Assert.NotNull(generated.Value.GlobalOptionSets);
        Assert.Equal(1, Count(generated.Value.GlobalOptionSets!.Content, "public enum ConditionGrade"));
        Assert.Equal(1, Count(generated.Value.GlobalOptionSets.Content, "public enum CustomerGrade"));
        Assert.Contains("Shared condition description", generated.Value.GlobalOptionSets.Content, StringComparison.Ordinal);
        Assert.Contains("// Condition Grade", generated.Value.Entities[2].Content, StringComparison.Ordinal);
        Assert.Contains("public enum EquipmentCategory", generated.Value.Entities[2].Content, StringComparison.Ordinal);
        Assert.Contains("Portable = 1", generated.Value.Entities[2].Content, StringComparison.Ordinal);
        Assert.Contains("Forklift = 2", generated.Value.Entities[2].Content, StringComparison.Ordinal);
        Assert.Contains("public EntityReference CategoryId", generated.Value.Entities[2].Content, StringComparison.Ordinal);
        Assert.Contains("Local equipment category description", generated.Value.Entities[2].Content, StringComparison.Ordinal);
        Assert.Contains("SdkPluginsCS10.OptionSets.ConditionGrade?", generated.Value.Entities[2].Content, StringComparison.Ordinal);
        Assert.Contains("new string[] {CategoryId,Condition,EquipmentCategory,Name,};",
            generated.Value.Entities[2].Content, StringComparison.Ordinal);
        Assert.DoesNotContain("FirstName", generated.Value.Entities[1].Content, StringComparison.Ordinal);
        Assert.True(generated.Value.Entities[2].Content.IndexOf("class Equipment ", StringComparison.Ordinal) <
            generated.Value.Entities[2].Content.IndexOf("class RentalLine ", StringComparison.Ordinal));
        Assert.DoesNotContain("xrmt_notselected", string.Join('\n', generated.Value.Entities.Select(output => output.Content)),
            StringComparison.Ordinal);
        Assert.Contains("Preferredcustomer", generated.Value.GlobalOptionSets.Content, StringComparison.Ordinal);
        Assert.Contains("New = 1", generated.Value.GlobalOptionSets.Content, StringComparison.Ordinal);
        Assert.Contains("Preferredcustomer = 2", generated.Value.GlobalOptionSets.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("PreferredCustomer =", generated.Value.GlobalOptionSets.Content, StringComparison.Ordinal);

        var duplicateYaml = new EntityGenerationSource(
            Path.Combine(directory, "Duplicate.entity.yaml"),
            "entities:\n  - logicalName: account\n",
            customEntity, entityOptions with { InputFileName = "Duplicate.entity.yaml" });
        var duplicateType = await EntityGeneration.GenerateProjectAsync(project,
            [.. sources, duplicateYaml], session, globalTemplate, TestContext.Current.CancellationToken);
        Assert.Null(duplicateType.Value);
        Assert.Contains(duplicateType.Diagnostics, diagnostic =>
            diagnostic.Code == "entity.naming_invalid" &&
            diagnostic.Message.Contains("both normalize to 'Account'", StringComparison.Ordinal) &&
            diagnostic.Message.Contains("Duplicate.entity.yaml", StringComparison.Ordinal) &&
            diagnostic.Message.Contains("Entities.cs", StringComparison.Ordinal));

        var accountOutput = generated.Value.Entities.Single(output => Path.GetFileName(output.Path) == "Entities.g.cs");
        project.UpdateDocument(existingOutput.FilePath!, accountOutput.Content);
        var compilation = Assert.IsAssignableFrom<CSharpCompilation>(await project.GetCompilationAsync());
        foreach (var output in generated.Value.Entities.Where(output => output != accountOutput)
            .Append(generated.Value.GlobalOptionSets))
            compilation = compilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText(output!.Content,
                compilation.SyntaxTrees.First().Options as CSharpParseOptions, output.Path));
        var equipmentType = compilation.GetTypeByMetadataName("SdkPluginsCS10.Equipment");
        Assert.NotNull(equipmentType);
        Assert.Equal(["CategoryId", "Condition", "EquipmentCategory", "Name"],
            equipmentType.GetMembers().OfType<IPropertySymbol>().Select(property => property.Name));
        var newEntityOutputPaths = generated.Value.Entities
            .Where(output => output != accountOutput).Select(output => output.Path)
            .Append(generated.Value.GlobalOptionSets!.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var nullable in new[] { NullableContextOptions.Enable, NullableContextOptions.Disable })
        {
            var baseline = existingCompilation.WithOptions(existingCompilation.Options.WithNullableContextOptions(nullable))
                .GetDiagnostics()
                .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Warning &&
                    diagnostic.Location.SourceTree?.FilePath == existingOutput.FilePath)
                .Select(diagnostic => $"{diagnostic.Id}:{diagnostic.GetMessage()}")
                .Order(StringComparer.Ordinal).ToArray();
            var configuredCompilation = compilation.WithOptions(compilation.Options.WithNullableContextOptions(nullable));
            var errors = configuredCompilation.GetDiagnostics()
                .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();
            Assert.True(errors.Length == 0, string.Join(Environment.NewLine, errors.Select(error => error.ToString())));
            using var image = new MemoryStream();
            var emitted = configuredCompilation.Emit(image);
            Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));

            var accountWarnings = configuredCompilation.GetDiagnostics()
                .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Warning &&
                    diagnostic.Location.SourceTree?.FilePath == existingOutput.FilePath)
                .Select(diagnostic => $"{diagnostic.Id}:{diagnostic.GetMessage()}")
                .Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(baseline, accountWarnings);
            var introducedWarnings = configuredCompilation.GetDiagnostics()
                .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Warning &&
                    diagnostic.Location.SourceTree?.FilePath is { } path && newEntityOutputPaths.Contains(path))
                .Select(diagnostic => $"{diagnostic.Id}:{diagnostic.GetMessage()}")
                .Order(StringComparer.Ordinal).ToArray();
            Assert.Empty(introducedWarnings);
        }
    }

    [Fact]
    public void ReportsTemplateErrors()
    {
        var templates = new EntityTemplate("broken", "{{ if }}", new FileTemplateContentSource());
        var model = new EntityGenerationModel([], [], new("NestedInEntityClass"), null);
        var result = EntityGeneration.Render(model, templates, new("Example", "Entities.cs"));
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "template.invalid");
    }

    [Fact]
    public void ReadsAssemblyNamingConfigurationAndRejectsIncompleteChoiceMetadata()
    {
        var entity = new GenerationEntityDeclaration("sample", [], "Microsoft.Xrm.Sdk.Entity", [], "Entities.cs", 0);
        var prefixAttribute = new GenerationAttributeModel("XrmTools.Meta.Attributes.CodeGenReplacePrefixesAttribute",
            [Constant("org_")], [], "Entities.cs", 0);
        var suffixAttribute = new GenerationAttributeModel("XrmTools.Meta.Attributes.CodeGenNameCollisionSuffixAttribute",
            [Constant("Field")], [], "Entities.cs", 1);
        var assembly = new GenerationAssemblyModel("Example", "1.0", "", [prefixAttribute, suffixAttribute]);
        var column = new DataverseColumnMetadata("org_sample", "org_sample", "", "", "String", false,
            false, false, null, IsValidForRead: true, AttributeType: "String");
        var table = new DataverseTableMetadata([column], [], [], LogicalName: "sample", SchemaName: "org_sample",
            ColumnsState: DataverseMetadataCollectionState.Present);
        var snapshot = Snapshot(table);

        var result = EntityGeneration.Prepare([entity], assembly, snapshot);
        Assert.NotNull(result.Value);
        Assert.Equal("Sample", Assert.Single(result.Value.EntityDefinitions).SchemaName);
        Assert.Equal("SampleField", Assert.Single(Assert.Single(result.Value.EntityDefinitions).Attributes).SchemaName);

        var choice = new DataverseOptionSetMetadata("choice", false, "Picklist", new("Choice", []),
            null, null, DataverseMetadataCollectionState.Missing);
        var invalid = column with { AttributeType = "Picklist", OptionSet = choice,
            OptionSetState = DataverseMetadataCollectionState.Present };
        var failure = EntityGeneration.Prepare([entity], assembly, Snapshot(table with { Columns = [invalid] }));
        Assert.Contains(failure.Diagnostics, diagnostic => diagnostic.Message.Contains("complete options", StringComparison.Ordinal));
        var missing = EntityGeneration.Prepare([entity], assembly,
            Snapshot(table with { Columns = [invalid with { OptionSet = null }] }));
        Assert.Contains(missing.Diagnostics, diagnostic => diagnostic.Message.Contains("complete choice metadata", StringComparison.Ordinal));
    }

    [Fact]
    public void ResolvesCustomEntityTemplateAndIncludes()
    {
        string directory = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "entity-template-fixture"));
        string input = Path.Combine(directory, "Entities.cs");
        string sibling = Path.ChangeExtension(input, ".sbncs");
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [sibling] = "{{ include 'child.sbncs' }}|{{ config.input_file_name }}",
            [Path.Combine(directory, "child.sbncs")] = "{{ model.entities.size }}",
            [Path.Combine(directory, "configured.sbncs")] = "wrong"
        };
        var result = EntityTemplateResolver.Resolve(new MemoryTemplates(files), input,
            Path.Combine(directory, "configured.sbncs"));
        Assert.Equal(sibling, result.Value!.Path);
        var rendered = EntityGeneration.Render(new([], [], new("NestedInEntityClass"), null),
            result.Value, new("Example", "Entities.cs"));
        Assert.Equal("0|Entities.cs", rendered.Value);
    }

    private static GenerationTypedConstant Constant(string value) => new("Primitive", "string", value, []);

    private static string ExactOutputHash(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static int Count(string text, string value) =>
        (text.Length - text.Replace(value, "", StringComparison.Ordinal).Length) / value.Length;

    private static GenerationMetadataSnapshot Snapshot(DataverseTableMetadata table) =>
        new(new Dictionary<string, DataverseTableMetadata> { [table.LogicalName!] = table },
            new Dictionary<string, DataverseOptionSetMetadata>(),
            new Dictionary<string, DataverseSdkMessageMetadata>(),
            new Dictionary<Guid, DataverseCustomApiMetadata>());

    private sealed class MemoryTemplates(
        Dictionary<string, string> files, string? fallbackDirectory = null) : ITemplateContentSource
    {
        public bool TryRead(string path, out string content)
        {
            if (files.TryGetValue(path, out content!))
                return true;
            string? fallback = fallbackDirectory is null ? null : Path.Combine(fallbackDirectory, Path.GetFileName(path));
            if (fallback is not null && File.Exists(fallback))
            {
                content = File.ReadAllText(fallback);
                return true;
            }
            content = "";
            return false;
        }
    }

    private static string FindRepositoryRoot()
    {
        for (var current = new DirectoryInfo(AppContext.BaseDirectory); current is not null; current = current.Parent)
            if (File.Exists(Path.Combine(current.FullName, "tools", "CodeGen.G1", "BootstrapProbe.cs")))
                return current.FullName;
        throw new DirectoryNotFoundException("Cannot find the G1 fixture.");
    }

    // Same four Account attributes and local choice as CodeGen.G1/BootstrapProbe.cs.
    private sealed class SyntheticG1Sender : IDataverseRequestSender
    {
        private int requests;
        public int Requests => Volatile.Read(ref requests);
        public bool Fail { get; init; }
        public Task<string> GetAccessTokenAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
            Task.FromResult("synthetic");
        public Task<AccessTokenLease> GetTokenLeaseAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
            Task.FromResult(new AccessTokenLease("synthetic", DateTimeOffset.UtcNow.AddHours(1)) { Principal = "synthetic" });

        public async Task<HttpResponseMessage> SendAsync(EnvironmentProfile profile, HttpRequestMessage request,
            CancellationToken cancellationToken, string? expectedPrincipal = null, Func<Task>? readyToSend = null)
        {
            if (readyToSend is not null)
                await readyToSend();
            Interlocked.Increment(ref requests);
            if (Fail)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("{\"error\":{\"message\":\"Synthetic failure\"}}", Encoding.UTF8, "application/json")
                };
            string path = Uri.UnescapeDataString(request.RequestUri!.OriginalString);
            string json = path.Contains("StringAttributeMetadata", StringComparison.Ordinal)
                ? """{"value":[{"LogicalName":"name"},{"LogicalName":"description"},{"LogicalName":"accountnumber"}]}"""
                : path.Contains("PicklistAttributeMetadata", StringComparison.Ordinal)
                    ? """
                      {"value":[{"LogicalName":"accountcategorycode","OptionSet":{
                        "Name":"category","IsGlobal":false,"OptionSetType":"Picklist",
                        "DisplayName":{"LocalizedLabels":[{"LanguageCode":1033,"Label":"Category"}]},
                        "Description":{"LocalizedLabels":[{"LanguageCode":1033,"Label":"Category"}]},
                        "Options":[
                          {"Value":1,"Label":{"LocalizedLabels":[{"LanguageCode":1033,"Label":"PreferredCustomer"}]}},
                          {"Value":2,"Label":{"LocalizedLabels":[{"LanguageCode":1033,"Label":"Standard"}]}}]}}]}
                      """
                    : path.Contains("EntityDefinitions(LogicalName='account')", StringComparison.Ordinal) ? """
                      {"LogicalName":"account","SchemaName":"Account","LogicalCollectionName":"accounts",
                       "PrimaryIdAttribute":"accountid","EntitySetName":"accounts","Attributes":[
                       {"LogicalName":"accountcategorycode","SchemaName":"AccountCategoryCode","AttributeType":"Picklist","AttributeTypeName":{"Value":"PicklistType"},"IsPrimaryId":false,"IsValidForRead":true,"IsValidForCreate":true,"IsValidForUpdate":true,"IsLogical":false,"RequiredLevel":{"Value":"None"}},
                       {"LogicalName":"name","SchemaName":"Name","AttributeType":"String","AttributeTypeName":{"Value":"StringType"},"IsPrimaryId":false,"IsValidForRead":true,"IsValidForCreate":true,"IsValidForUpdate":true,"IsLogical":false,"RequiredLevel":{"Value":"None"}},
                       {"LogicalName":"description","SchemaName":"Description","AttributeType":"String","AttributeTypeName":{"Value":"StringType"},"IsPrimaryId":false,"IsValidForRead":true,"IsValidForCreate":true,"IsValidForUpdate":true,"IsLogical":false,"RequiredLevel":{"Value":"None"}},
                       {"LogicalName":"accountnumber","SchemaName":"AccountNumber","AttributeType":"String","AttributeTypeName":{"Value":"StringType"},"IsPrimaryId":false,"IsValidForRead":true,"IsValidForCreate":true,"IsValidForUpdate":true,"IsLogical":false,"RequiredLevel":{"Value":"None"}}]}
                      """
                    : throw new InvalidOperationException("Unexpected synthetic metadata request: " + path);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }

    private static IReadOnlyDictionary<string, DataverseTableMetadata> SyntheticEquipmentRentalMetadata()
    {
        DataverseOptionSetMetadata LocalCategory() => Choice("category", false, "Equipment Category",
            "Local equipment category description",
            (2, "Forklift"), (1, "Portable"));
        DataverseOptionSetMetadata Condition() => Choice("xrmt_conditiongrade", true, "Condition Grade",
            "Shared condition description", (2, "PreferredCustomer"), (1, "New"));
        DataverseOptionSetMetadata CustomerGrade() => Choice("xrmt_customergrade", true, "Customer Grade",
            "Customer grade description", (2, "Standard"), (1, "PreferredCustomer"));
        DataverseTableMetadata Table(string logicalName, string schemaName, string primaryId,
            params DataverseColumnMetadata[] columns) =>
            new(columns, [], [], LogicalName: logicalName, SchemaName: schemaName,
                LogicalCollectionName: logicalName + "s", EntitySetName: logicalName + "s",
                PrimaryIdAttribute: primaryId, PrimaryNameAttribute: columns.FirstOrDefault()?.LogicalName,
                ColumnsState: DataverseMetadataCollectionState.Present,
                DisplayNameMetadata: Label(schemaName), DescriptionMetadata: Label(schemaName + " description"));
        DataverseColumnMetadata Column(string logicalName, string schemaName, string type,
            DataverseOptionSetMetadata? optionSet = null, string[]? targets = null,
            string? description = null) =>
            new(logicalName, schemaName, schemaName, description ?? (schemaName + " description"),
                type, false, false, true, null,
                IsValidForRead: true, AttributeType: type, AttributeTypeName: type + "Type",
                DisplayLabel: schemaName, DescriptionText: description ?? (schemaName + " description"),
                IsValidForCreate: true, IsValidForUpdate: true, IsLogical: false,
                RequiredLevel: "None", Targets: targets, OptionSet: optionSet,
                DisplayNameMetadata: Label(schemaName), DescriptionMetadata: Label(description ?? (schemaName + " description")),
                TargetsState: targets is null ? DataverseMetadataCollectionState.NotApplicable : DataverseMetadataCollectionState.Present,
                OptionSetState: optionSet is null ? DataverseMetadataCollectionState.NotApplicable : DataverseMetadataCollectionState.Present);
        DataverseOptionSetMetadata Choice(string name, bool global, string label, string description,
            params (int Value, string Label)[] options) =>
            new(name, global, "Picklist", Label(label), Label(description),
                options.Select(option => new DataverseOptionMetadata(option.Value, Label(option.Label),
                    Label(option.Label + " description"))).ToArray(), DataverseMetadataCollectionState.Present);
        static DataverseLabelMetadata Label(string value) =>
            new(value, [new DataverseLocalizedLabel(1033, value)]);

        var accountCategory = Choice("category", false, "Category", "Account category",
            (2, "Standard"), (1, "PreferredCustomer"));
        var tables = new Dictionary<string, DataverseTableMetadata>(StringComparer.OrdinalIgnoreCase)
        {
            ["account"] = Table("account", "Account", "accountid",
                Column("accountcategorycode", "AccountCategoryCode", "Picklist", accountCategory),
                Column("name", "Name", "String"), Column("description", "Description", "Memo"),
                Column("accountnumber", "AccountNumber", "String")),
            ["contact"] = Table("contact", "Contact", "contactid",
                Column("lastname", "LastName", "String"),
                Column("xrmt_customertier", "xrmt_CustomerTier", "Picklist", CustomerGrade()),
                Column("firstname", "FirstName", "String")),
            ["xrmt_equipment"] = Table("xrmt_equipment", "xrmt_Equipment", "xrmt_equipmentid",
                Column("xrmt_name", "xrmt_Name", "String"),
                Column("xrmt_condition", "xrmt_Condition", "Picklist", Condition()),
                Column("xrmt_categoryid", "xrmt_CategoryId", "Lookup", targets: ["xrmt_equipmentcategory"]),
                Column("xrmt_equipmentcategory", "xrmt_EquipmentCategory", "Picklist", LocalCategory()),
                Column("xrmt_notselected", "xrmt_NotSelected", "String")),
            ["xrmt_rentalline"] = Table("xrmt_rentalline", "xrmt_RentalLine", "xrmt_rentallineid",
                Column("xrmt_returncondition", "xrmt_ReturnCondition", "Picklist", Condition()),
                Column("xrmt_quantity", "xrmt_Quantity", "Decimal"))
        };
        return tables;
    }

    private sealed class SyntheticProjectMetadataSession(
        IReadOnlyDictionary<string, DataverseTableMetadata> tables) : IDataverseMetadataSession
    {
        private readonly List<string> requested = [];
        public int RequestCount => requested.Count;
        public string[] RequestedTables => requested.ToArray();

        public Task<DataverseTableMetadata> GetTableAsync(string logicalName, DataverseTableProjection projection)
        {
            lock (requested)
                requested.Add(logicalName);
            return Task.FromResult(tables[logicalName]);
        }

        public Task<DataverseTableCatalogItem[]> GetTableCatalogAsync(bool includeDisplayNames = true) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, string?>> GetDateTimeBehaviorsAsync(string logicalName,
            IReadOnlyCollection<string>? attributeNames = null) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, int?>> GetStringMaxLengthsAsync(string logicalName,
            IReadOnlyCollection<string>? attributeNames = null) => throw new NotSupportedException();
        public Task<IReadOnlyList<DataverseChoiceOption>> GetChoiceOptionsAsync(
            string table, string column, DataverseChoiceKind kind) => throw new NotSupportedException();
        public Task<IReadOnlyList<DataverseChoiceOption>> GetChoiceOptionsForColumnAsync(
            string table, string column) => throw new NotSupportedException();
        public Task<DataverseColumnDetails> GetColumnDetailsAsync(string table, string column) => throw new NotSupportedException();
        public Task<DataverseSdkMessageMetadata?> GetSdkMessageAsync(
            string name, DataverseSdkMessageProjection projection) => throw new NotSupportedException();
        public Task<DataverseCustomApiMetadata?> GetCustomApiAsync(Guid id) => throw new NotSupportedException();
    }
}
