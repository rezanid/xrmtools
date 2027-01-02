namespace XrmTools.Cli.Tests;

using System.Diagnostics;
using XrmTools.CodeGeneration;

public sealed class ArtifactPlanningTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PlansMixedFamiliesForClassicAndSdkProjects(bool sdkStyle)
    {
        using var temp = new TemporaryDirectory();
        string root = Path.Combine(temp.Path, sdkStyle ? "Sdk" : "Classic");
        var fixture = CreateProject(root, sdkStyle);
        string[] paths =
        [
            "Entities.cs", "Entities.yaml", "AccountPlugin.cs", "Echo.cs",
            "Queries/Accounts.fetch", "Queries/Accounts.xsql"
        ];
        foreach (string path in paths)
            WriteSource(root, path);

        var candidates = new List<GenerationArtifactCandidate>
        {
            Candidate("Entities.cs", GenerationArtifactFamily.Entity, "entity-source"),
            Candidate("Entities.yaml", GenerationArtifactFamily.Entity, "yaml-source"),
            Candidate("AccountPlugin.cs", GenerationArtifactFamily.Plugin, "plugin"),
            Candidate("Echo.cs", GenerationArtifactFamily.Plugin, "echo-plugin"),
            Candidate("Echo.cs", GenerationArtifactFamily.CustomApi, "echo-api"),
            Candidate("Queries/Accounts.fetch", GenerationArtifactFamily.FetchXml, "fetch"),
            Candidate("Queries/Accounts.xsql", GenerationArtifactFamily.Sql, "sql"),
            Candidate("@project", GenerationArtifactFamily.GlobalOptionSets, "shared")
        };

        var plan = GenerationArtifactPlanner.Plan(new(fixture.ProjectPath, candidates, FullProject: true, CandidateDiscoveryComplete: true));

        Assert.True(plan.IsSafeToPublish, string.Join(Environment.NewLine, plan.Diagnostics));
        Assert.Collection(plan.Items,
            item => Assert.Equal(("AccountPlugin.g.cs", GenerationArtifactState.New), (item.RelativePath, item.State)),
            item => Assert.Equal(("Echo.custom-api.g.cs", GenerationArtifactState.New), (item.RelativePath, item.State)),
            item => Assert.Equal(("Echo.plugin.g.cs", GenerationArtifactState.New), (item.RelativePath, item.State)),
            item => Assert.Equal(("Entities.g.cs", GenerationArtifactState.New), (item.RelativePath, item.State)),
            item => Assert.Equal(("Entities.yaml.g.cs", GenerationArtifactState.New), (item.RelativePath, item.State)),
            item => Assert.Equal(("GlobalOptionSets.g.cs", GenerationArtifactState.New), (item.RelativePath, item.State)),
            item => Assert.Equal(("Queries/Accounts.fetch.g.cs", GenerationArtifactState.New), (item.RelativePath, item.State)),
            item => Assert.Equal(("Queries/Accounts.xsql.g.cs", GenerationArtifactState.New), (item.RelativePath, item.State)));

        var restricted = GenerationArtifactPlanner.Plan(new(fixture.ProjectPath,
        [
            candidates[0],
            candidates[^1]
        ], FullProject: false));
        Assert.Equal(["Entities.g.cs", "GlobalOptionSets.g.cs"],
            restricted.Items.Select(item => item.RelativePath));

        string qualified = GenerationArtifactNaming.GetRelativeOutputPath(
            "Declarations.cs", GenerationArtifactFamily.Entity, outputFamilyCount: 2);
        Assert.Equal("Declarations.entity.g.cs", qualified);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PlansRepresentativeLegacyTestbedInputs(bool sdkStyle)
    {
        string repository = FindRepositoryRoot();
        string testbed = Path.Combine(repository, "src", "Testbed",
            sdkStyle ? "SdkStyle" : "Classic",
            sdkStyle ? "SdkPluginsCS10" : "ClassicPluginsCS13");
        string projectName = sdkStyle ? "SdkPluginsCS10.csproj" : "ClassicPluginsCS13.csproj";
        string pluginSource = sdkStyle ? "Plugin1.cs" : "AccountGreetingPlugin.cs";
        string fetchSource = sdkStyle ? "Queries/Fetch1.fetch" : "Queries/AllAccounts.fetch";

        using var temp = new TemporaryDirectory();
        File.Copy(Path.Combine(testbed, projectName), Path.Combine(temp.Path, projectName));
        foreach (string source in new[] { "Entities.cs", pluginSource, fetchSource })
        {
            string sourcePath = Path.Combine(testbed, source.Replace('/', Path.DirectorySeparatorChar));
            string destination = Path.Combine(temp.Path, source.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(sourcePath, destination);
        }
        File.Copy(Path.Combine(repository, "src", "Testbed", "Classic", "ClassicPluginsCS13", "EchoApi.cs"),
            Path.Combine(temp.Path, "EchoApi.cs"));
        WriteSource(temp.Path, "Queries/Accounts.xsql");

        var candidates = new[]
        {
            Candidate("Entities.cs", GenerationArtifactFamily.Entity, "entity"),
            Candidate(pluginSource, GenerationArtifactFamily.Plugin, "plugin"),
            Candidate("EchoApi.cs", GenerationArtifactFamily.Plugin, "api-plugin"),
            Candidate("EchoApi.cs", GenerationArtifactFamily.CustomApi, "api"),
            Candidate(fetchSource, GenerationArtifactFamily.FetchXml, "fetch"),
            Candidate("Queries/Accounts.xsql", GenerationArtifactFamily.Sql, "sql"),
            Candidate("@project", GenerationArtifactFamily.GlobalOptionSets, "shared")
        };
        var plan = GenerationArtifactPlanner.Plan(new(Path.Combine(temp.Path, projectName), candidates, FullProject: true, CandidateDiscoveryComplete: true));

        Assert.True(plan.IsSafeToPublish, string.Join(Environment.NewLine, plan.Diagnostics));
        Assert.Contains(plan.Items, item => item.RelativePath == "Entities.g.cs");
        Assert.Contains(plan.Items, item => item.RelativePath ==
            (sdkStyle ? "Plugin1.g.cs" : "AccountGreetingPlugin.g.cs"));
        Assert.Contains(plan.Items, item => item.RelativePath == "EchoApi.custom-api.g.cs");
        Assert.Contains(plan.Items, item => item.RelativePath == "EchoApi.plugin.g.cs");
        Assert.Contains(plan.Items, item => item.RelativePath == fetchSource + ".g.cs");
        Assert.Contains(plan.Items, item => item.RelativePath == "Queries/Accounts.xsql.g.cs");
        Assert.Contains(plan.Items, item => item.RelativePath == "GlobalOptionSets.g.cs");
    }

    [Fact]
    public void ClassifiesNewUnchangedChangedObsoleteUnmarkedAndConflictingArtifacts()
    {
        using var temp = new TemporaryDirectory();
        var fixture = CreateProject(temp.Path, sdkStyle: true);
        foreach (string path in new[] { "Keep.cs", "Change.cs", "New.cs", "Conflict.cs", "Bom.cs" })
            WriteSource(temp.Path, path);

        string keepFingerprint = Fingerprint(GenerationArtifactFamily.Entity, "keep");
        string priorFingerprint = Fingerprint(GenerationArtifactFamily.Plugin, "old");
        string newFingerprint = Fingerprint(GenerationArtifactFamily.Plugin, "new");
        WriteOwned(temp.Path, fixture.ProjectPath, "Keep.g.cs", "Keep.cs", GenerationArtifactFamily.Entity, keepFingerprint);
        File.AppendAllText(Path.Combine(temp.Path, "Keep.g.cs"), "// manually edited output body\n");
        string bomHeader = GenerationArtifactHeaderCodec.Create(new(1, "App.csproj", "Bom.cs", "entity",
            Fingerprint(GenerationArtifactFamily.Entity, "bom")));
        File.WriteAllText(Path.Combine(temp.Path, "Bom.g.cs"), bomHeader, new System.Text.UTF8Encoding(true));
        WriteOwned(temp.Path, fixture.ProjectPath, "Change.g.cs", "Change.cs", GenerationArtifactFamily.Plugin, priorFingerprint);
        WriteOwned(temp.Path, fixture.ProjectPath, "Deleted.g.cs", "Deleted.cs", GenerationArtifactFamily.Plugin, priorFingerprint);
        WriteSource(temp.Path, "Conflict.g.cs");
        File.WriteAllText(Path.Combine(temp.Path, "Legacy.g.cs"), "// third-party generated source\n");
        File.WriteAllText(Path.Combine(temp.Path, "Broken.g.cs"),
            "// <auto-generated />\n// xrmtools: {not-json}\n");
        File.WriteAllText(Path.Combine(temp.Path, "Future.g.cs"),
            "// <auto-generated />\n// xrmtools: {\"v\":9,\"project\":\"App.csproj\",\"source\":\"Future.cs\",\"family\":\"plugin\",\"fingerprint\":\"sha256:" + new string('a', 64) + "\"}\n");
        File.WriteAllText(Path.Combine(temp.Path, "LargeHeader.g.cs"),
            "// <auto-generated />\n// xrmtools: " + new string('a', 5000) + "\n");

        var candidates = new[]
        {
            new GenerationArtifactCandidate("Keep.cs", GenerationArtifactFamily.Entity, keepFingerprint),
            Candidate("Bom.cs", GenerationArtifactFamily.Entity, "bom"),
            new GenerationArtifactCandidate("Change.cs", GenerationArtifactFamily.Plugin, newFingerprint),
            Candidate("New.cs", GenerationArtifactFamily.Entity, "new"),
            Candidate("Conflict.cs", GenerationArtifactFamily.Entity, "conflict")
        };
        var plan = GenerationArtifactPlanner.Plan(new(fixture.ProjectPath, candidates, FullProject: true, CandidateDiscoveryComplete: true));

        AssertState(plan, "Keep.g.cs", GenerationArtifactState.Unchanged);
        AssertState(plan, "Bom.g.cs", GenerationArtifactState.Unchanged);
        AssertState(plan, "Change.g.cs", GenerationArtifactState.Changed);
        AssertState(plan, "New.g.cs", GenerationArtifactState.New);
        AssertState(plan, "Deleted.g.cs", GenerationArtifactState.Preserved);
        AssertState(plan, "Legacy.g.cs", GenerationArtifactState.LegacyUnmarked);
        AssertState(plan, "Conflict.g.cs", GenerationArtifactState.Conflict);
        AssertState(plan, "Broken.g.cs", GenerationArtifactState.Conflict);
        AssertState(plan, "Future.g.cs", GenerationArtifactState.Conflict);
        AssertState(plan, "LargeHeader.g.cs", GenerationArtifactState.Conflict);
        Assert.Contains(plan.Diagnostics, item => item.Code == "artifact.output_unowned");
        Assert.Contains(plan.Diagnostics, item => item.Code == "artifact.header_malformed");
        Assert.Contains(plan.Diagnostics, item => item.Code == "artifact.header_version_unsupported");
        Assert.Contains(plan.Diagnostics, item => item.Code == "artifact.header_malformed" &&
            item.Message.Contains("LargeHeader.g.cs", StringComparison.Ordinal));

        var restricted = GenerationArtifactPlanner.Plan(new(fixture.ProjectPath, candidates, FullProject: false));
        Assert.DoesNotContain(restricted.Items, item => item.State == GenerationArtifactState.Obsolete);
    }

    [Fact]
    public void CopiedAndRenamedHeadersNeverAuthorizeCleanup()
    {
        using var temp = new TemporaryDirectory();
        var fixture = CreateProject(temp.Path, sdkStyle: true);
        WriteSource(temp.Path, "AccountPlugin.cs");
        string fingerprint = Fingerprint(GenerationArtifactFamily.Plugin, "account");
        WriteOwned(temp.Path, fixture.ProjectPath, "AccountPlugin.g.cs", "AccountPlugin.cs",
            GenerationArtifactFamily.Plugin, fingerprint);
        WriteOwned(temp.Path, fixture.ProjectPath, "Experimental/AccountPluginBackup.cs", "AccountPlugin.cs",
            GenerationArtifactFamily.Plugin, fingerprint);
        WriteOwned(temp.Path, fixture.ProjectPath, "AccountPluginBackup.g.cs", "AccountPlugin.cs",
            GenerationArtifactFamily.Plugin, fingerprint);
        WriteOwned(temp.Path, fixture.ProjectPath, "Legacy.Generated.cs", "AccountPlugin.cs",
            GenerationArtifactFamily.Plugin, fingerprint);
        var plan = GenerationArtifactPlanner.Plan(new(fixture.ProjectPath,
            [new("AccountPlugin.cs", GenerationArtifactFamily.Plugin, fingerprint)], true, true));

        AssertState(plan, "AccountPlugin.g.cs", GenerationArtifactState.Unchanged);
        foreach (string path in new[] { "Experimental/AccountPluginBackup.cs", "AccountPluginBackup.g.cs", "Legacy.Generated.cs" })
        {
            AssertState(plan, path, GenerationArtifactState.Preserved);
            Assert.Contains(plan.Diagnostics, d => d.Code == "artifact.ownership_path_mismatch" && d.RelativePath == path);
        }
        Assert.DoesNotContain(plan.Items, item => item.State == GenerationArtifactState.Obsolete);
    }

    [Fact]
    public void CompleteCleanFullPlanIdentifiesDeletedRenamedAndSharedOutputs()
    {
        using var temp = new TemporaryDirectory();
        var fixture = CreateProject(temp.Path, sdkStyle: true);
        WriteSource(temp.Path, "Nested/Renamed.cs");
        WriteOwned(temp.Path, fixture.ProjectPath, "Nested/Deleted.g.cs", "Nested/Deleted.cs",
            GenerationArtifactFamily.Plugin, Fingerprint(GenerationArtifactFamily.Plugin, "deleted"));
        WriteOwned(temp.Path, fixture.ProjectPath, "Nested/OldName.g.cs", "Nested/OldName.cs",
            GenerationArtifactFamily.Entity, Fingerprint(GenerationArtifactFamily.Entity, "old"));
        WriteOwned(temp.Path, fixture.ProjectPath, "GlobalOptionSets.g.cs", "@project",
            GenerationArtifactFamily.GlobalOptionSets, Fingerprint(GenerationArtifactFamily.GlobalOptionSets, "shared"));
        var plan = GenerationArtifactPlanner.Plan(new(fixture.ProjectPath,
            [Candidate("Nested/Renamed.cs", GenerationArtifactFamily.Entity, "renamed")], true, true));

        Assert.True(plan.IsSafeToPublish, string.Join(Environment.NewLine, plan.Diagnostics));
        AssertState(plan, "Nested/Deleted.g.cs", GenerationArtifactState.Obsolete);
        AssertState(plan, "Nested/OldName.g.cs", GenerationArtifactState.Obsolete);
        AssertState(plan, "GlobalOptionSets.g.cs", GenerationArtifactState.Obsolete);
        AssertState(plan, "Nested/Renamed.g.cs", GenerationArtifactState.New);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FamilyCountTransitionsRecognizePriorCanonicalNames(bool previouslyQualified)
    {
        using var temp = new TemporaryDirectory();
        var fixture = CreateProject(temp.Path, sdkStyle: true);
        WriteSource(temp.Path, "Nested/Plugin.cs");
        string old = previouslyQualified ? "Nested/Plugin.plugin.g.cs" : "Nested/Plugin.g.cs";
        WriteOwned(temp.Path, fixture.ProjectPath, old, "Nested/Plugin.cs", GenerationArtifactFamily.Plugin,
            Fingerprint(GenerationArtifactFamily.Plugin, "old"));
        var candidates = new List<GenerationArtifactCandidate>
        {
            Candidate("Nested/Plugin.cs", GenerationArtifactFamily.Plugin, "new")
        };
        if (!previouslyQualified)
            candidates.Add(Candidate("Nested/Plugin.cs", GenerationArtifactFamily.CustomApi, "api"));
        var plan = GenerationArtifactPlanner.Plan(new(fixture.ProjectPath, candidates, true, true));

        Assert.True(plan.IsSafeToPublish, string.Join(Environment.NewLine, plan.Diagnostics));
        AssertState(plan, old, GenerationArtifactState.Obsolete);
        AssertState(plan, previouslyQualified ? "Nested/Plugin.g.cs" : "Nested/Plugin.plugin.g.cs",
            GenerationArtifactState.New);
    }

    [Fact]
    public void AmbiguousCanonicalClaimsAndCaseDifferencesArePreserved()
    {
        using var temp = new TemporaryDirectory();
        var fixture = CreateProject(temp.Path, sdkStyle: true);
        WriteSource(temp.Path, "Plugin.cs");
        string fingerprint = Fingerprint(GenerationArtifactFamily.Plugin, "plugin");
        WriteOwned(temp.Path, fixture.ProjectPath, "Plugin.g.cs", "Plugin.cs", GenerationArtifactFamily.Plugin, fingerprint);
        WriteOwned(temp.Path, fixture.ProjectPath, "Plugin.plugin.g.cs", "Plugin.cs", GenerationArtifactFamily.Plugin, fingerprint);
        WriteOwned(temp.Path, fixture.ProjectPath, "Other.g.cs", "other.cs", GenerationArtifactFamily.Plugin, fingerprint);

        var plan = GenerationArtifactPlanner.Plan(new(fixture.ProjectPath,
            [new("Plugin.cs", GenerationArtifactFamily.Plugin, fingerprint)], true, true));

        AssertState(plan, "Plugin.plugin.g.cs", GenerationArtifactState.Preserved);
        Assert.Contains(plan.Diagnostics, d => d.Code == "artifact.ownership_duplicate");
        AssertState(plan, "Other.g.cs", GenerationArtifactState.Preserved);
        Assert.Contains(plan.Diagnostics, d => d.Code == "artifact.ownership_path_mismatch");
        Assert.DoesNotContain(plan.Items, item => item.State == GenerationArtifactState.Obsolete);
    }

    [Fact]
    public void CleanupRequiresExplicitCompleteDiscoveryAndAPlanWithoutErrors()
    {
        using var temp = new TemporaryDirectory();
        var fixture = CreateProject(temp.Path, sdkStyle: true);
        WriteOwned(temp.Path, fixture.ProjectPath, "Deleted.g.cs", "Deleted.cs",
            GenerationArtifactFamily.Plugin, Fingerprint(GenerationArtifactFamily.Plugin, "deleted"));

        var incomplete = GenerationArtifactPlanner.Plan(new(fixture.ProjectPath, [], FullProject: true));
        AssertState(incomplete, "Deleted.g.cs", GenerationArtifactState.Preserved);
        Assert.Contains(incomplete.Diagnostics, d => d.Code == "artifact.candidate_discovery_incomplete");
        Assert.False(incomplete.IsSafeToPublish);

        var failed = GenerationArtifactPlanner.Plan(new(fixture.ProjectPath,
            [Candidate("Missing.cs", GenerationArtifactFamily.Plugin, "missing")], true, true));
        AssertState(failed, "Deleted.g.cs", GenerationArtifactState.Preserved);
        Assert.Contains(failed.Diagnostics, d => d.Code == "artifact.source_missing");

        var empty = GenerationArtifactPlanner.Plan(new(fixture.ProjectPath, [], true, true));
        Assert.True(empty.IsSafeToPublish);
        AssertState(empty, "Deleted.g.cs", GenerationArtifactState.Obsolete);

        var restricted = GenerationArtifactPlanner.Plan(new(fixture.ProjectPath, [], false, true));
        Assert.DoesNotContain(restricted.Items, item => item.State == GenerationArtifactState.Obsolete);
    }

    [Fact]
    public void PreservesSharedCopiesWrongFamilyAndProjectCaseAmbiguity()
    {
        using var temp = new TemporaryDirectory();
        var fixture = CreateProject(temp.Path, sdkStyle: true);
        WriteOwned(temp.Path, fixture.ProjectPath, "Copies/GlobalOptionSets.g.cs", "@project",
            GenerationArtifactFamily.GlobalOptionSets, Fingerprint(GenerationArtifactFamily.GlobalOptionSets, "shared"));
        WriteOwned(temp.Path, fixture.ProjectPath, "Query.fetch.g.cs", "Query.fetch",
            GenerationArtifactFamily.Plugin, Fingerprint(GenerationArtifactFamily.Plugin, "wrong family"));
        string header = GenerationArtifactHeaderCodec.Create(new(1, "app.csproj", "Old.cs", "plugin",
            Fingerprint(GenerationArtifactFamily.Plugin, "old")));
        File.WriteAllText(Path.Combine(temp.Path, "Old.g.cs"), header);

        var plan = GenerationArtifactPlanner.Plan(new(fixture.ProjectPath, [], true, true));

        AssertState(plan, "Copies/GlobalOptionSets.g.cs", GenerationArtifactState.Preserved);
        AssertState(plan, "Query.fetch.g.cs", GenerationArtifactState.Preserved);
        AssertState(plan, "Old.g.cs", GenerationArtifactState.Preserved);
        Assert.Contains(plan.Diagnostics, d => d.Code == "artifact.project_case_mismatch");
        Assert.DoesNotContain(plan.Items, item => item.State == GenerationArtifactState.Obsolete);
    }

    [Theory]
    [InlineData("Nested.CSPROJ")]
    [InlineData("Nested.fsproj")]
    [InlineData("Nested.vbproj")]
    public void ExcludesOtherNestedProjectTypesFromCleanup(string projectName)
    {
        using var temp = new TemporaryDirectory();
        var fixture = CreateProject(temp.Path, sdkStyle: true);
        string nested = Path.Combine(temp.Path, "Nested");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(nested, projectName), "<Project />");
        WriteOwned(temp.Path, fixture.ProjectPath, "Nested/Old.g.cs", "Nested/Old.cs",
            GenerationArtifactFamily.Plugin, Fingerprint(GenerationArtifactFamily.Plugin, "old"));

        var plan = GenerationArtifactPlanner.Plan(new(fixture.ProjectPath, [], true, true));

        Assert.True(plan.IsSafeToPublish, string.Join(Environment.NewLine, plan.Diagnostics));
        Assert.DoesNotContain(plan.Items, item => item.RelativePath == "Nested/Old.g.cs");
    }

    [Fact]
    public void UnchangedFingerprintDoesNotMeanRenderedBytesMatch()
    {
        using var temp = new TemporaryDirectory();
        var fixture = CreateProject(temp.Path, sdkStyle: true);
        WriteSource(temp.Path, "Plugin.cs");
        string fingerprint = Fingerprint(GenerationArtifactFamily.Plugin, "plugin");
        WriteOwned(temp.Path, fixture.ProjectPath, "Plugin.g.cs", "Plugin.cs", GenerationArtifactFamily.Plugin, fingerprint);
        string output = Path.Combine(temp.Path, "Plugin.g.cs");
        byte[] renderedBytes = File.ReadAllBytes(output);
        File.AppendAllText(output, "// manual modification\n");

        var plan = GenerationArtifactPlanner.Plan(new(fixture.ProjectPath,
            [new("Plugin.cs", GenerationArtifactFamily.Plugin, fingerprint)], true, true));

        AssertState(plan, "Plugin.g.cs", GenerationArtifactState.Unchanged);
        Assert.False(renderedBytes.SequenceEqual(File.ReadAllBytes(output)));
    }

    [Fact]
    public void HeaderCodecIsCompactStrictAndVersioned()
    {
        string fingerprint = Fingerprint(GenerationArtifactFamily.Plugin, "input");
        var header = new GenerationArtifactHeader(1, "App.csproj", "Plugins/Account.cs", "plugin", fingerprint);
        string content = GenerationArtifactHeaderCodec.Create(header);

        Assert.StartsWith("// <auto-generated />\n// xrmtools: {\"v\":1,\"project\":\"App.csproj\",\"source\":\"Plugins/Account.cs\",\"family\":\"plugin\",\"fingerprint\":\"sha256:",
            content.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Equal(header, GenerationArtifactHeaderCodec.Parse(content).Header);
        Assert.False(GenerationArtifactHeaderCodec.Parse("// user source\n").IsMarked);
        Assert.True(GenerationArtifactHeaderCodec.Parse(
            "// <auto-generated />\n// xrmtools: {\"v\":2}\n").IsUnsupportedVersion);
        Assert.True(GenerationArtifactHeaderCodec.Parse(
            "// <auto-generated />\n// xrmtools: {\"v\":1,\"project\":\"../App.csproj\"}\n").Error is not null);
        Assert.Throws<ArgumentException>(() => GenerationArtifactHeaderCodec.Create(
            header with { Source = "../outside.cs" }));
    }

    [Fact]
    public void DetectsCaseOnlyPathCollisionsAndRejectsUnsafeInputs()
    {
        using var temp = new TemporaryDirectory();
        var fixture = CreateProject(temp.Path, sdkStyle: false);
        WriteSource(temp.Path, "Account.cs");
        WriteSource(temp.Path, "account.cs");
        var plan = GenerationArtifactPlanner.Plan(new(fixture.ProjectPath,
        [
            Candidate("Account.cs", GenerationArtifactFamily.Plugin, "one"),
            Candidate("account.cs", GenerationArtifactFamily.Plugin, "two"),
            Candidate("../outside.cs", GenerationArtifactFamily.Entity, "three")
        ], FullProject: true, CandidateDiscoveryComplete: true));

        Assert.Contains(plan.Diagnostics, item => item.Code == "artifact.output_collision");
        Assert.Contains(plan.Diagnostics, item => item.Code == "artifact.source_case_collision");
        Assert.Contains(plan.Diagnostics, item => item.Code == "artifact.unsafe_source_path");
    }

    [Fact]
    public void DetectsCaseVariantDirectoryAtPlannedOutput()
    {
        using var temp = new TemporaryDirectory();
        var fixture = CreateProject(temp.Path, sdkStyle: true);
        WriteSource(temp.Path, "Account.cs");
        Directory.CreateDirectory(Path.Combine(temp.Path, "account.g.cs"));

        var plan = GenerationArtifactPlanner.Plan(new(fixture.ProjectPath,
            [Candidate("Account.cs", GenerationArtifactFamily.Plugin, "account")], FullProject: false));

        AssertState(plan, "Account.g.cs", GenerationArtifactState.Conflict);
        Assert.Contains(plan.Diagnostics, item => item.Code ==
            (OperatingSystem.IsWindows() ? "artifact.output_path_not_file" : "artifact.output_case_collision"));
    }

    [Fact]
    public void DetectsCaseVariantExistingOutputFile()
    {
        using var temp = new TemporaryDirectory();
        var fixture = CreateProject(temp.Path, sdkStyle: true);
        WriteSource(temp.Path, "Account.cs");
        string fingerprint = Fingerprint(GenerationArtifactFamily.Plugin, "account");
        WriteOwned(temp.Path, fixture.ProjectPath, "account.g.cs", "Account.cs",
            GenerationArtifactFamily.Plugin, fingerprint);

        var plan = GenerationArtifactPlanner.Plan(new(fixture.ProjectPath,
            [new("Account.cs", GenerationArtifactFamily.Plugin, fingerprint)], FullProject: false));

        AssertState(plan, "Account.g.cs", GenerationArtifactState.Conflict);
        Assert.Contains(plan.Diagnostics, item => item.Code == "artifact.output_case_collision");
    }

    [Fact]
    public void IgnoresNestedProjectsAndIntermediateDirectoriesDuringOwnedDiscovery()
    {
        using var temp = new TemporaryDirectory();
        var fixture = CreateProject(temp.Path, sdkStyle: true);
        WriteSource(temp.Path, "Main.cs");
        Directory.CreateDirectory(Path.Combine(temp.Path, "Nested"));
        File.WriteAllText(Path.Combine(temp.Path, "Nested", "Nested.csproj"), "<Project />");
        Directory.CreateDirectory(Path.Combine(temp.Path, "obj"));
        WriteOwned(temp.Path, fixture.ProjectPath, "Nested/Old.g.cs", "Old.cs",
            GenerationArtifactFamily.Plugin, Fingerprint(GenerationArtifactFamily.Plugin, "nested"));
        WriteOwned(temp.Path, fixture.ProjectPath, "obj/Old.g.cs", "Old.cs",
            GenerationArtifactFamily.Plugin, Fingerprint(GenerationArtifactFamily.Plugin, "obj"));

        var plan = GenerationArtifactPlanner.Plan(new(fixture.ProjectPath,
            [Candidate("Main.cs", GenerationArtifactFamily.Plugin, "main")], FullProject: true, CandidateDiscoveryComplete: true));

        Assert.DoesNotContain(plan.Items, item => item.RelativePath.StartsWith("Nested/", StringComparison.Ordinal));
        Assert.DoesNotContain(plan.Items, item => item.RelativePath.StartsWith("obj/", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(plan.Items, item => item.State == GenerationArtifactState.Obsolete);
    }

    [Fact]
    public void RestrictedPlanDoesNotScanUnrelatedSubdirectories()
    {
        using var temp = new TemporaryDirectory();
        var fixture = CreateProject(temp.Path, sdkStyle: true);
        WriteSource(temp.Path, "Main.cs");
        for (int i = 0; i < 500; i++)
            WriteSource(temp.Path, $"Sources/Source{i:D4}.cs");

        var plan = GenerationArtifactPlanner.Plan(new(fixture.ProjectPath,
            [Candidate("Main.cs", GenerationArtifactFamily.Plugin, "main")], FullProject: false));

        Assert.True(plan.IsSafeToPublish, string.Join(Environment.NewLine, plan.Diagnostics));
        Assert.Equal(1, plan.Metrics.DirectoriesVisited);
        Assert.True(plan.Metrics.FilesEnumerated < 10);
        Assert.Equal(0, plan.Metrics.CSharpFilesInspected);
        Assert.Equal(0, plan.Metrics.HeadersRead);
        Assert.Equal(1, plan.Metrics.OutputPathsChecked);
    }

    [Fact]
    public void RejectsInputsInsideNestedProjectsAndIntermediateDirectories()
    {
        using var temp = new TemporaryDirectory();
        var fixture = CreateProject(temp.Path, sdkStyle: true);
        WriteSource(temp.Path, "Main.cs");
        WriteSource(temp.Path, "Nested/Owned.cs");
        WriteSource(temp.Path, "obj/GeneratedInput.cs");
        File.WriteAllText(Path.Combine(temp.Path, "Nested", "Nested.csproj"), "<Project />");

        var plan = GenerationArtifactPlanner.Plan(new(fixture.ProjectPath,
        [
            Candidate("Main.cs", GenerationArtifactFamily.Plugin, "main"),
            Candidate("Nested/Owned.cs", GenerationArtifactFamily.Plugin, "nested"),
            Candidate("obj/GeneratedInput.cs", GenerationArtifactFamily.Entity, "intermediate")
        ], FullProject: false));

        Assert.Contains(plan.Diagnostics, item =>
            item.Code == "artifact.unsafe_source_path" && item.Message.Contains("nested project", StringComparison.Ordinal));
        Assert.Contains(plan.Diagnostics, item =>
            item.Code == "artifact.unsafe_source_path" && item.Message.Contains("excluded", StringComparison.Ordinal));
        Assert.DoesNotContain(plan.Items, item => item.SourcePath == "Nested/Owned.cs");
        Assert.DoesNotContain(plan.Items, item => item.SourcePath == "obj/GeneratedInput.cs");
    }

    [Fact]
    public void PlansAreIndependentOfCheckoutLocationAndRepeatable()
    {
        using var firstTemp = new TemporaryDirectory();
        using var secondTemp = new TemporaryDirectory();
        var first = CreateProject(Path.Combine(firstTemp.Path, "checkout-a"), sdkStyle: true);
        var second = CreateProject(Path.Combine(secondTemp.Path, "checkout-b"), sdkStyle: true);
        foreach (var fixture in new[] { first, second })
        {
            WriteSource(Path.GetDirectoryName(fixture.ProjectPath)!, "Entities.cs");
            WriteSource(Path.GetDirectoryName(fixture.ProjectPath)!, "Queries/Accounts.fetch");
        }
        var inputs = new[]
        {
            Candidate("Entities.cs", GenerationArtifactFamily.Entity, "entity"),
            Candidate("Queries/Accounts.fetch", GenerationArtifactFamily.FetchXml, "fetch")
        };
        var firstPlan = GenerationArtifactPlanner.Plan(new(first.ProjectPath, inputs, FullProject: true, CandidateDiscoveryComplete: true));
        var repeatPlan = GenerationArtifactPlanner.Plan(new(first.ProjectPath, inputs, FullProject: true, CandidateDiscoveryComplete: true));
        var secondPlan = GenerationArtifactPlanner.Plan(new(second.ProjectPath, inputs, FullProject: true, CandidateDiscoveryComplete: true));
        string fingerprint = Fingerprint(GenerationArtifactFamily.Entity, "stable-local-input");
        string firstHeader = GenerationArtifactHeaderCodec.Create(new(1, "App.csproj", "Entities.cs", "entity", fingerprint));
        string secondHeader = GenerationArtifactHeaderCodec.Create(new(1, "App.csproj", "Entities.cs", "entity", fingerprint));

        Assert.Equal(Signature(firstPlan), Signature(repeatPlan));
        Assert.Equal(Signature(firstPlan), Signature(secondPlan));
        Assert.Equal(firstHeader, secondHeader);
        TestContext.Current.TestOutputHelper?.WriteLine("Deterministic plan signature: " + Signature(firstPlan));
    }

    [Fact]
    public void MeasuresSmallAndLargePlanningWorkloads()
    {
        using var smallTemp = new TemporaryDirectory();
        using var largeTemp = new TemporaryDirectory();
        var small = CreateMeasuredProject(smallTemp.Path, inputCount: 8, unrelatedCount: 16);
        var large = CreateMeasuredProject(largeTemp.Path, inputCount: 120, unrelatedCount: 2400);

        Measure("small-full", small, fullProject: true);
        Measure("large-full", large, fullProject: true);
        Measure("large-restricted-one-input",
            new(large.ProjectPath, large.Candidates.Take(1).ToArray(), large.ExpectedCSharpFiles),
            fullProject: false);

        static void Measure(string name, MeasuredProject project, bool fullProject)
        {
            _ = GenerationArtifactPlanner.Plan(new(project.ProjectPath, project.Candidates, fullProject, CandidateDiscoveryComplete: true));
            const int sampleCount = 21;
            var elapsed = new List<double>(sampleCount);
            var allocated = new List<long>(sampleCount);
            GenerationArtifactPlan? last = null;
            for (int i = 0; i < sampleCount; i++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                var timer = Stopwatch.StartNew();
                last = GenerationArtifactPlanner.Plan(new(project.ProjectPath, project.Candidates, fullProject, CandidateDiscoveryComplete: true));
                timer.Stop();
                allocated.Add(GC.GetAllocatedBytesForCurrentThread() - before);
                elapsed.Add(timer.Elapsed.TotalMilliseconds);
                Assert.True(last.IsSafeToPublish, string.Join(Environment.NewLine, last.Diagnostics));
            }
            Assert.NotNull(last);
            Assert.Equal(fullProject ? project.ExpectedCSharpFiles : project.Candidates.Count,
                last.Metrics.CSharpFilesInspected);
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"Artifact plan {name}: {last.Metrics.DirectoriesVisited} dirs, {last.Metrics.FilesEnumerated} entries, " +
                $"{last.Metrics.CSharpFilesInspected} C# files, {last.Metrics.OutputPathsChecked} outputs, " +
                $"{last.Metrics.HeadersRead} headers, {last.Metrics.HeaderBytesRead} header bytes; " +
                $"median/p95 {Percentile(elapsed, 0.5):F2}/{Percentile(elapsed, 0.95):F2} ms, " +
                $"median allocation {PercentileLong(allocated, 0.5):N0} bytes.");
        }
    }

    private static MeasuredProject CreateMeasuredProject(string parent, int inputCount, int unrelatedCount)
    {
        var fixture = CreateProject(Path.Combine(parent, "Measurement"), sdkStyle: true);
        var candidates = new List<GenerationArtifactCandidate>(inputCount);
        for (int i = 0; i < inputCount; i++)
        {
            string source = $"Plugins/Plugin{i:D4}.cs";
            WriteSource(Path.GetDirectoryName(fixture.ProjectPath)!, source);
            var candidate = Candidate(source, GenerationArtifactFamily.Plugin, $"plugin-{i:D4}");
            candidates.Add(candidate);
            string output = GenerationArtifactNaming.GetRelativeOutputPath(source, candidate.Family, 1);
            WriteOwned(Path.GetDirectoryName(fixture.ProjectPath)!, fixture.ProjectPath, output, source,
                candidate.Family, candidate.Fingerprint);
        }
        for (int i = 0; i < unrelatedCount; i++)
            WriteSource(Path.GetDirectoryName(fixture.ProjectPath)!, $"Sources/Source{i:D5}.cs");
        return new(fixture.ProjectPath, candidates, (inputCount * 2) + unrelatedCount);
    }

    private static (string ProjectPath, bool SdkStyle) CreateProject(string root, bool sdkStyle)
    {
        Directory.CreateDirectory(root);
        string projectPath = Path.Combine(root, "App.csproj");
        File.WriteAllText(projectPath, sdkStyle
            ? "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>"
            : "<Project><ItemGroup><Compile Include=\"Main.cs\" /></ItemGroup></Project>");
        return (projectPath, sdkStyle);
    }

    private static void WriteSource(string root, string relativePath)
    {
        string path = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!File.Exists(path))
            File.WriteAllText(path, "// fixture input\n");
    }

    private static void WriteOwned(
        string root,
        string projectPath,
        string relativeOutput,
        string source,
        GenerationArtifactFamily family,
        string fingerprint)
    {
        string output = Path.Combine(root, relativeOutput.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var header = new GenerationArtifactHeader(
            GenerationArtifactHeaderCodec.CurrentVersion,
            Path.GetFileName(projectPath),
            source.Replace('\\', '/'),
            GenerationArtifactNaming.FamilyName(family),
            fingerprint);
        File.WriteAllText(output, GenerationArtifactHeaderCodec.Create(header) + "internal class Generated {}\n");
    }

    private static GenerationArtifactCandidate Candidate(
        string source,
        GenerationArtifactFamily family,
        string input) =>
        new(source, family, Fingerprint(family, input));

    private static string Fingerprint(GenerationArtifactFamily family, string input) =>
        GenerationArtifactFingerprint.Create(family, [new("input", input)]);

    private static void AssertState(GenerationArtifactPlan plan, string path, GenerationArtifactState expected)
    {
        var item = Assert.Single(plan.Items, item => item.RelativePath == path);
        Assert.Equal(expected, item.State);
    }

    private static string Signature(GenerationArtifactPlan plan) =>
        string.Join("|", plan.Items.Select(item =>
            $"{item.RelativePath}:{item.SourcePath}:{item.Family}:{item.State}:{item.Fingerprint}:{item.DiagnosticCode}")) +
        "#" + string.Join("|", plan.Diagnostics.Select(item =>
            $"{item.Code}:{item.RelativePath}:{item.Message}"));

    private static string FindRepositoryRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "src", "Testbed", "Classic",
                    "ClassicPluginsCS13", "ClassicPluginsCS13.csproj")))
                return directory.FullName;
        throw new DirectoryNotFoundException("Could not locate the repository testbed fixtures.");
    }

    private static double Percentile(IEnumerable<double> values, double percentile)
    {
        var ordered = values.Order().ToArray();
        return ordered[(int)Math.Ceiling(percentile * ordered.Length) - 1];
    }

    private static long PercentileLong(IEnumerable<long> values, double percentile)
    {
        var ordered = values.Order().ToArray();
        return ordered[(int)Math.Ceiling(percentile * ordered.Length) - 1];
    }

    private sealed record MeasuredProject(
        string ProjectPath,
        IReadOnlyList<GenerationArtifactCandidate> Candidates,
        int ExpectedCSharpFiles);
}
