namespace XrmTools.Cli.Tests;

using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Xrm.Sdk;
using XrmTools.CodeGeneration;
using XrmTools.Connections;
using XrmTools.Environments;
using XrmTools.Runtime.Metadata;

public sealed class PluginGenerationTests
{
    [Fact]
    public async Task GeneratesSdkG1PluginThroughRuntimeAndCompiles()
    {
        string root = FindRepositoryRoot();
        string directory = Path.Combine(root, "src", "Testbed", "SdkStyle", "SdkPluginsCS10");
        string projectPath = Path.Combine(directory, "SdkPluginsCS10.csproj");
        string inputPath = Path.Combine(directory, "Plugin1.cs");
        var opened = await ProjectContextLoader.OpenAsync(new(projectPath, "Release", "AnyCPU"),
            TestContext.Current.CancellationToken);
        Assert.True(opened.Context is not null, string.Join(Environment.NewLine, opened.Diagnostics));
        using var project = opened.Context!;
        project.UpdateDocument(inputPath, File.ReadAllText(inputPath).Replace(
            "[Step(\"Create\", \"account\", \"name\", Stages.PostOperation, ExecutionMode.Asynchronous)]",
            """
            [Step("Create", "account", "name", Stages.PostOperation, ExecutionMode.Asynchronous)]
            [Image(ImageTypes.PreImage, "name", Name = "PreImage", EntityAlias = "pre")]
            """, StringComparison.Ordinal));

        var sender = new SyntheticPluginSender { TargetParser = "EntitySelector" };
        var session = new DataverseMetadataSession(
            new EnvironmentProfile("Synthetic", new Uri("https://example.invalid/")), sender,
            TestContext.Current.CancellationToken);
        var resolved = EntityTemplateResolver.ResolvePlugin(new FileTemplateContentSource(), inputPath,
            projectDirectory: directory);
        Assert.True(resolved.Value is not null, string.Join("; ", resolved.Diagnostics));

        var options = new PluginRenderOptions("SdkPluginsCS10", "Plugin1.cs",
            "[GeneratedCode(\"TemplatedCodeGenerator\", \"2.10.0.0\")]");
        var generated = await PluginGeneration.GenerateAsync(project, inputPath, session, resolved.Value!,
            options, TestContext.Current.CancellationToken);
        Assert.True(generated.Value is not null, string.Join("; ", generated.Diagnostics));
        var repeat = await PluginGeneration.GenerateAsync(project, inputPath, session, resolved.Value!,
            options, TestContext.Current.CancellationToken);
        Assert.Equal(generated.Value, repeat.Value);
        string outputPath = Assert.Single(project.Project.Documents,
            document => document.Name == "Plugin1.g.cs").FilePath!;
        project.UpdateDocument(outputPath, generated.Value!);

        var compilation = Assert.IsAssignableFrom<CSharpCompilation>(await project.GetCompilationAsync(
            TestContext.Current.CancellationToken));
        var errors = compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.True(errors.Length == 0, string.Join(Environment.NewLine, errors.Select(error => error.ToString())));
        var plugin = compilation.GetTypeByMetadataName("SdkPluginsCS10.Plugin1");
        Assert.NotNull(plugin);
        var target = Assert.Single(plugin.GetMembers().OfType<IPropertySymbol>(),
            property => property.Name == "Target");
        var targetType = Assert.IsAssignableFrom<INamedTypeSymbol>(target.Type);
        Assert.Single(plugin.GetTypeMembers(targetType.Name));
        Assert.Contains("Target", generated.Value!, StringComparison.Ordinal);
        Assert.Contains("public const string Name = \"name\";", generated.Value!, StringComparison.Ordinal);
        Assert.Contains("CreateScope(IServiceProvider serviceProvider)", generated.Value!, StringComparison.Ordinal);
        Assert.Contains("PreEntityImages", generated.Value!, StringComparison.Ordinal);
        Assert.Contains("PreImageAccount", generated.Value!, StringComparison.Ordinal);
        Assert.Equal(4, sender.Requests);
    }

    [Fact]
    public async Task GeneratesDistinctStagesAndMessagesWithTypedTargets()
    {
        string root = FindRepositoryRoot();
        string directory = Path.Combine(root, "src", "Testbed", "SdkStyle", "SdkPluginsCS10");
        string projectPath = Path.Combine(directory, "SdkPluginsCS10.csproj");
        string inputPath = Path.Combine(directory, "Plugin1.cs");
        var opened = await ProjectContextLoader.OpenAsync(new(projectPath, "Release", "AnyCPU"),
            TestContext.Current.CancellationToken);
        Assert.True(opened.Context is not null, string.Join(Environment.NewLine, opened.Diagnostics));
        using var project = opened.Context!;
        project.UpdateDocument(inputPath, File.ReadAllText(inputPath).Replace(
            "[Step(\"Create\", \"account\", \"name\", Stages.PostOperation, ExecutionMode.Asynchronous)]",
            """
            [Step("Create", "account", "name", Stages.PreOperation, ExecutionMode.Synchronous)]
            [Step("Create", "account", "name", Stages.PostOperation, ExecutionMode.Asynchronous)]
            [Step("Update", "account", "name", Stages.PostOperation, ExecutionMode.Asynchronous)]
            """, StringComparison.Ordinal));

        var sender = new SyntheticPluginSender
        {
            TargetParser = "EntitySelector",
            IncludeWrongTargetRequest = true
        };
        var session = new DataverseMetadataSession(
            new EnvironmentProfile("Synthetic", new Uri("https://example.invalid/")), sender,
            TestContext.Current.CancellationToken);
        var template = EntityTemplateResolver.ResolvePlugin(new FileTemplateContentSource(), inputPath,
            projectDirectory: directory).Value!;
        var generated = await PluginGeneration.GenerateAsync(project, inputPath, session, template,
            new PluginRenderOptions("SdkPluginsCS10", "Plugin1.cs"),
            TestContext.Current.CancellationToken);
        Assert.True(generated.Value is not null, string.Join("; ", generated.Diagnostics));

        string outputPath = Assert.Single(project.Project.Documents,
            document => document.Name == "Plugin1.g.cs").FilePath!;
        project.UpdateDocument(outputPath, generated.Value!);
        var compilation = Assert.IsAssignableFrom<CSharpCompilation>(await project.GetCompilationAsync(
            TestContext.Current.CancellationToken));
        var errors = compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.True(errors.Length == 0, string.Join(Environment.NewLine, errors.Select(error => error.ToString())));
        Assert.Contains("CreatePreOperationInputParameters", generated.Value!, StringComparison.Ordinal);
        Assert.Contains("CreatePostOperationInputParameters", generated.Value!, StringComparison.Ordinal);
        Assert.Contains("UpdateInputParameters", generated.Value!, StringComparison.Ordinal);
        Assert.Equal(5, sender.Requests);
    }

    [Fact]
    public async Task GeneratesClassicAccountPluginAndCompiles()
    {
        string root = FindRepositoryRoot();
        string directory = Path.Combine(root, "src", "Testbed", "Classic", "ClassicPluginsCS13");
        string projectPath = Path.Combine(directory, "ClassicPluginsCS13.csproj");
        string inputPath = Path.Combine(directory, "AccountGreetingPlugin.cs");
        var opened = await ProjectContextLoader.OpenAsync(new(projectPath, "Release", "AnyCPU"),
            TestContext.Current.CancellationToken);
        Assert.True(opened.Context is not null, string.Join(Environment.NewLine, opened.Diagnostics));
        using var project = opened.Context!;
        var sender = new SyntheticPluginSender();
        var session = new DataverseMetadataSession(
            new EnvironmentProfile("Synthetic", new Uri("https://example.invalid/")), sender,
            TestContext.Current.CancellationToken);
        var template = EntityTemplateResolver.ResolvePlugin(new FileTemplateContentSource(), inputPath,
            projectDirectory: directory).Value!;
        var generated = await PluginGeneration.GenerateAsync(project, inputPath, session, template,
            new PluginRenderOptions("XrmGenTest", "AccountGreetingPlugin.cs"),
            TestContext.Current.CancellationToken);
        Assert.True(generated.Value is not null, string.Join("; ", generated.Diagnostics));

        string outputPath = Assert.Single(project.Project.Documents,
            document => document.Name == "AccountGreetingPlugin.g.cs").FilePath!;
        project.UpdateDocument(outputPath, generated.Value!);
        var compilation = Assert.IsAssignableFrom<CSharpCompilation>(await project.GetCompilationAsync(
            TestContext.Current.CancellationToken));
        var errors = compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.True(errors.Length == 0, string.Join(Environment.NewLine, errors.Select(error => error.ToString())));
        Assert.Contains("public const string AccountNumber = \"accountnumber\";", generated.Value!,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildsAndExecutesIsolatedDependencyScopes()
    {
        string root = FindRepositoryRoot();
        string directory = Path.Combine(root, "src", "Testbed", "SdkStyle", "SdkPluginsCS10");
        string projectPath = Path.Combine(directory, "SdkPluginsCS10.csproj");
        string inputPath = Path.Combine(directory, "Plugin1.cs");
        var opened = await ProjectContextLoader.OpenAsync(new(projectPath, "Release", "AnyCPU"),
            TestContext.Current.CancellationToken);
        Assert.True(opened.Context is not null, string.Join(Environment.NewLine, opened.Diagnostics));
        using var project = opened.Context!;
        project.UpdateDocument(inputPath, File.ReadAllText(inputPath).Replace(
            "[Step(\"Create\", \"account\", \"name\", Stages.PostOperation, ExecutionMode.Asynchronous)]",
            """
            [Step("Create", "account", "name", Stages.PostOperation, ExecutionMode.Asynchronous)]
            [Image(ImageTypes.PreImage, "name", Name = "PreImage", EntityAlias = "pre")]
            """, StringComparison.Ordinal));
        string dependencyPath = Path.Combine(directory, "PluginDependencies.G3D2.cs");
        project.AddDocument(dependencyPath, """
            namespace SdkPluginsCS10
            {
                using System;
                using Microsoft.Xrm.Sdk;
                using XrmTools.Meta.Attributes;

                public interface IProbeService { int Value { get; } }

                public sealed class ProbeService : IProbeService, System.IDisposable
                {
                    public static int Created;
                    public static int Disposed;
                    public ProbeService() => System.Threading.Interlocked.Increment(ref Created);
                    public int Value => 42;
                    public void Dispose() => System.Threading.Interlocked.Increment(ref Disposed);
                }

                public sealed class AlternateProbeService : IProbeService
                {
                    public int Value => 21;
                }

                public abstract class ProbeConsumerBase
                {
                    [Dependency]
                    public ITracingService TraceService { get; set; } = null!;
                }

                public sealed class ProbeConsumer : ProbeConsumerBase
                {
                    public ProbeConsumer(IProbeService service, ITracingService tracing)
                    {
                        ConstructorService = service;
                        Tracing = tracing;
                    }
                    public IProbeService ConstructorService { get; }
                    public ITracingService Tracing { get; }
                }

                public sealed class ProbePropertyConsumer
                {
                    [Dependency]
                    public IProbeService Service { get; set; } = null!;
                }

                public sealed class ProbeDisposable : System.IDisposable
                {
                    public static int Created;
                    public static int Disposed;
                    public static bool ThrowOnDispose;
                    public ProbeDisposable() => System.Threading.Interlocked.Increment(ref Created);
                    public void Dispose()
                    {
                        System.Threading.Interlocked.Increment(ref Disposed);
                        if (ThrowOnDispose) throw new InvalidOperationException("dispose failure");
                    }
                }

                public partial class Plugin1
                {
                    [Dependency] private ProbeConsumer First => Require<ProbeConsumer>();
                    [Dependency] private ProbeConsumer Second => Require<ProbeConsumer>();
                    [Dependency] private ProbePropertyConsumer Property => Require<ProbePropertyConsumer>();
                    [Dependency("primary")] private IProbeService DirectService => Require<IProbeService>("primary");
                    [Dependency] private ProbeDisposable Disposable => Require<ProbeDisposable>();
                    [DependencyProvider("primary")] private IProbeService ProbeProvider => new ProbeService();

                    public string ExecuteProbe(IServiceProvider services)
                    {
                        using var scope = CreateScope(services);
                        var context = Require<IPluginExecutionContext>();
                        return $"{context.CorrelationId:N}|{Target.Name}|{PreImage.Name}|" +
                            $"{System.Object.ReferenceEquals(First, Second)}|" +
                            $"{System.Object.ReferenceEquals(First.ConstructorService, Property.Service)}|" +
                            $"{System.Object.ReferenceEquals(First.ConstructorService, DirectService)}|" +
                            $"{System.Object.ReferenceEquals(First.Tracing, Require<ITracingService>())}|" +
                            $"{System.Object.ReferenceEquals(First.TraceService, Require<ITracingService>())}|" +
                            $"{Disposable.GetType().Name}";
                    }

                    public void ExecuteThrowing(IServiceProvider services)
                    {
                        using var scope = CreateScope(services);
                        throw new InvalidOperationException("expected test exception");
                    }

                    public Guid ReadOutsideScope() => Require<IPluginExecutionContext>().CorrelationId;
                }
            }
            """);

        var sender = new SyntheticPluginSender();
        var session = new DataverseMetadataSession(
            new EnvironmentProfile("Synthetic", new Uri("https://example.invalid/")), sender,
            TestContext.Current.CancellationToken);
        var template = EntityTemplateResolver.ResolvePlugin(new FileTemplateContentSource(), inputPath,
            projectDirectory: directory).Value!;
        long coldAllocated = GC.GetTotalAllocatedBytes(true);
        var coldWatch = Stopwatch.StartNew();
        var generated = await PluginGeneration.GenerateAsync(project, inputPath, session, template,
            new PluginRenderOptions("SdkPluginsCS10", "Plugin1.cs"), TestContext.Current.CancellationToken);
        coldWatch.Stop();
        coldAllocated = GC.GetTotalAllocatedBytes(true) - coldAllocated;
        Assert.True(generated.Value is not null, string.Join("; ", generated.Diagnostics));
        int requestsAfterColdGeneration = sender.Requests;
        long warmAllocated = GC.GetTotalAllocatedBytes(true);
        var warmWatch = Stopwatch.StartNew();
        var warmGenerated = await PluginGeneration.GenerateAsync(project, inputPath, session, template,
            new PluginRenderOptions("SdkPluginsCS10", "Plugin1.cs"), TestContext.Current.CancellationToken);
        warmWatch.Stop();
        warmAllocated = GC.GetTotalAllocatedBytes(true) - warmAllocated;
        Assert.Equal(generated.Value, warmGenerated.Value);
        Assert.Equal(requestsAfterColdGeneration, sender.Requests);
        int requestsAfterWarmGeneration = sender.Requests;

        string outputPath = Assert.Single(project.Project.Documents,
            document => document.Name == "Plugin1.g.cs").FilePath!;
        project.UpdateDocument(outputPath, generated.Value!);
        var compilation = Assert.IsAssignableFrom<CSharpCompilation>(await project.GetCompilationAsync(
            TestContext.Current.CancellationToken));
        var errors = compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.True(errors.Length == 0, string.Join(Environment.NewLine, errors.Select(error => error.ToString())));

        using var assemblyBytes = new MemoryStream();
        var emit = compilation.Emit(assemblyBytes,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(emit.Success, string.Join(Environment.NewLine,
            emit.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)));
        var assembly = Assembly.Load(assemblyBytes.ToArray());
        var pluginType = assembly.GetType("SdkPluginsCS10.Plugin1", throwOnError: true)!;
        var plugin = Activator.CreateInstance(pluginType, "unsecure", "secure")!;
        var execute = pluginType.GetMethod("ExecuteProbe", BindingFlags.Instance | BindingFlags.Public)!;

        var firstTask = Task.Run(() => execute.Invoke(plugin, [CreateExecutionServices(
            Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), "first-target", "first-image")]) as string);
        var secondTask = Task.Run(() => execute.Invoke(plugin, [CreateExecutionServices(
            Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"), "second-target", "second-image")]) as string);
        string?[] results = await Task.WhenAll(firstTask, secondTask);

        Assert.Contains(results, result => result?.StartsWith(
            "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa|first-target|first-image|True|True|True|True|True|ProbeDisposable",
            StringComparison.Ordinal) == true);
        Assert.Contains(results, result => result?.StartsWith(
            "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb|second-target|second-image|True|True|True|True|True|ProbeDisposable",
            StringComparison.Ordinal) == true);
        var probeType = assembly.GetType("SdkPluginsCS10.ProbeService", throwOnError: true)!;
        Assert.Equal(2, (int)probeType.GetField("Created")!.GetValue(null)!);
        Assert.Equal(0, (int)probeType.GetField("Disposed")!.GetValue(null)!);
        var disposableType = assembly.GetType("SdkPluginsCS10.ProbeDisposable", throwOnError: true)!;
        Assert.Equal(2, (int)disposableType.GetField("Created")!.GetValue(null)!);
        Assert.Equal(2, (int)disposableType.GetField("Disposed")!.GetValue(null)!);
        disposableType.GetField("ThrowOnDispose")!.SetValue(null, true);
        var throwing = pluginType.GetMethod("ExecuteThrowing", BindingFlags.Instance | BindingFlags.Public)!;
        try
        {
            var exception = Assert.Throws<TargetInvocationException>(() =>
                throwing.Invoke(plugin, [CreateExecutionServices(Guid.NewGuid(), "throw-target", "throw-image")]));
            Assert.IsType<InvalidOperationException>(exception.InnerException);
            Assert.Equal("expected test exception", exception.InnerException!.Message);
        }
        finally
        {
            disposableType.GetField("ThrowOnDispose")!.SetValue(null, false);
        }
        Assert.Equal(3, (int)disposableType.GetField("Created")!.GetValue(null)!);
        Assert.Equal(3, (int)disposableType.GetField("Disposed")!.GetValue(null)!);
        var outsideScope = pluginType.GetMethod("ReadOutsideScope", BindingFlags.Instance | BindingFlags.Public)!;
        var scopeException = Assert.Throws<TargetInvocationException>(() => outsideScope.Invoke(plugin, null));
        Assert.IsType<NullReferenceException>(scopeException.InnerException);
        var executeDelegate = (Func<IServiceProvider, string>)execute.CreateDelegate(
            typeof(Func<IServiceProvider, string>), plugin);
        var executionServices = CreateExecutionServices(Guid.NewGuid(), "bench-target", "bench-image");
        executeDelegate(executionServices);
        long executionAllocated = GC.GetTotalAllocatedBytes(true);
        var executionWatch = Stopwatch.StartNew();
        for (int i = 0; i < 250; i++)
            executeDelegate(executionServices);
        executionWatch.Stop();
        executionAllocated = GC.GetTotalAllocatedBytes(true) - executionAllocated;
        Console.WriteLine(
            $"G3D.2 synthetic: cold={coldWatch.Elapsed.TotalMilliseconds:F2}ms/{coldAllocated:N0}B, " +
            $"warm={warmWatch.Elapsed.TotalMilliseconds:F2}ms/{warmAllocated:N0}B, " +
            $"requests={requestsAfterWarmGeneration}, execution={executionWatch.Elapsed.TotalMilliseconds / 250:F3}ms/" +
            $"{executionAllocated / 250:N0}B per invocation.");
    }

    [Fact]
    public async Task ReportsMissingImplementationsCyclesAndAmbiguousProviders()
    {
        string root = FindRepositoryRoot();
        string directory = Path.Combine(root, "src", "Testbed", "SdkStyle", "SdkPluginsCS10");
        string projectPath = Path.Combine(directory, "SdkPluginsCS10.csproj");
        string inputPath = Path.Combine(directory, "Plugin1.cs");
        var opened = await ProjectContextLoader.OpenAsync(new(projectPath, "Release", "AnyCPU"),
            TestContext.Current.CancellationToken);
        Assert.True(opened.Context is not null, string.Join(Environment.NewLine, opened.Diagnostics));
        using var project = opened.Context!;
        project.AddDocument(Path.Combine(directory, "InvalidDependencies.G3D2.cs"), """
            namespace SdkPluginsCS10
            {
                using XrmTools.Meta.Attributes;

                public interface IUnmappedProbe { }
                public interface IAmbiguousProviderProbe { }
                public interface IAmbiguousImplementationProbe { }
                public sealed class AmbiguousProviderProbe : IAmbiguousProviderProbe { }
                public sealed class ImplementationOne : IAmbiguousImplementationProbe { }
                public sealed class ImplementationTwo : IAmbiguousImplementationProbe { }

                public sealed class CycleA
                {
                    [Dependency] public CycleB Next { get; set; } = null!;
                }

                public sealed class CycleB
                {
                    [Dependency] public CycleA Previous { get; set; } = null!;
                }

                public sealed class UnassignableDependency
                {
                    [Dependency] private ITracingService Trace { get; set; } = null!;
                }

                public partial class Plugin1
                {
                    [Dependency] private IUnmappedProbe Missing => Require<IUnmappedProbe>();
                    [Dependency] private CycleA Cycle => Require<CycleA>();
                    [Dependency] private IAmbiguousProviderProbe Ambiguous => Require<IAmbiguousProviderProbe>();
                    [Dependency] private IAmbiguousImplementationProbe MultipleImplementations =>
                        Require<IAmbiguousImplementationProbe>();
                    [Dependency] private UnassignableDependency Unassignable =>
                        Require<UnassignableDependency>();
                    [DependencyProvider] private IAmbiguousProviderProbe FirstProvider => new AmbiguousProviderProbe();
                    [DependencyProvider] private IAmbiguousProviderProbe SecondProvider => new AmbiguousProviderProbe();
                }
            }
            """);

        var sender = new SyntheticPluginSender();
        var session = new DataverseMetadataSession(
            new EnvironmentProfile("Synthetic", new Uri("https://example.invalid/")), sender,
            TestContext.Current.CancellationToken);
        var template = EntityTemplateResolver.ResolvePlugin(new FileTemplateContentSource(), inputPath,
            projectDirectory: directory).Value!;

        var result = await PluginGeneration.GenerateAsync(project, inputPath, session, template,
            new PluginRenderOptions("SdkPluginsCS10", "Plugin1.cs"), TestContext.Current.CancellationToken);

        Assert.Null(result.Value);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "dependency.implementation_missing");
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "dependency.ambiguous_implementation");
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "dependency.provider_ambiguous");
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "dependency.property_not_assignable");
        Assert.Contains(result.Diagnostics, diagnostic =>
            diagnostic.Code == "dependency.cycle" &&
            diagnostic.Message.Contains("CycleA", StringComparison.Ordinal) &&
            diagnostic.Message.Contains("CycleB", StringComparison.Ordinal));
        Assert.Equal(0, sender.Requests);
    }

    [Fact]
    public async Task RequiresExplicitConfigurationProviderForStringDependencies()
    {
        string root = FindRepositoryRoot();
        string directory = Path.Combine(root, "src", "Testbed", "SdkStyle", "SdkPluginsCS10");
        string inputPath = Path.Combine(directory, "Plugin1.cs");
        var opened = await ProjectContextLoader.OpenAsync(new(
            Path.Combine(directory, "SdkPluginsCS10.csproj"), "Release", "AnyCPU"),
            TestContext.Current.CancellationToken);
        Assert.True(opened.Context is not null, string.Join(Environment.NewLine, opened.Diagnostics));
        using var project = opened.Context!;
        project.AddDocument(Path.Combine(directory, "ConfigurationDependency.G3D2.cs"), """
            namespace SdkPluginsCS10
            {
                using XrmTools.Meta.Attributes;

                public partial class Plugin1
                {
                    [Dependency] private string Config => Require<string>();
                }
            }
            """);
        var sender = new SyntheticPluginSender();
        var session = new DataverseMetadataSession(
            new EnvironmentProfile("Synthetic", new Uri("https://example.invalid/")), sender,
            TestContext.Current.CancellationToken);
        var template = EntityTemplateResolver.ResolvePlugin(new FileTemplateContentSource(), inputPath,
            projectDirectory: directory).Value!;

        var result = await PluginGeneration.GenerateAsync(project, inputPath, session, template,
            new PluginRenderOptions("SdkPluginsCS10", "Plugin1.cs"), TestContext.Current.CancellationToken);

        Assert.Null(result.Value);
        Assert.Contains(result.Diagnostics, diagnostic =>
            diagnostic.Code == "dependency.string_provider_required" &&
            diagnostic.Message.Contains("Dataverse", StringComparison.Ordinal));
        Assert.Equal(0, sender.Requests);
    }

    [Fact]
    public async Task GeneratesAndCompilesCustomApiRequestAndResponseAdapters()
    {
        string root = FindRepositoryRoot();
        string directory = Path.Combine(root, "src", "Testbed", "Classic", "ClassicPluginsCS13");
        string inputPath = Path.Combine(directory, "EchoApi.cs");
        var opened = await ProjectContextLoader.OpenAsync(new(
            Path.Combine(directory, "ClassicPluginsCS13.csproj"), "Release", "AnyCPU"),
            TestContext.Current.CancellationToken);
        Assert.True(opened.Context is not null, string.Join(Environment.NewLine, opened.Diagnostics));
        using var project = opened.Context!;
        string outputPath = Path.Combine(directory, "EchoApi.g.cs");
        var baselineCompilation = Assert.IsAssignableFrom<CSharpCompilation>(
            await project.GetCompilationAsync(TestContext.Current.CancellationToken));
        string[] baselineWarnings = baselineCompilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Warning &&
                string.Equals(diagnostic.Location.SourceTree?.FilePath, outputPath, StringComparison.OrdinalIgnoreCase))
            .Select(diagnostic => diagnostic.Id).Order(StringComparer.Ordinal).ToArray();
        var baselineErrors = baselineCompilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.True(baselineErrors.Length == 0,
            string.Join(Environment.NewLine, baselineErrors.Select(error => error.ToString())));
        var legacyOutput = ExecuteEchoApi(baselineCompilation);
        var sender = new SyntheticPluginSender();
        var session = new DataverseMetadataSession(
            new EnvironmentProfile("Synthetic", new Uri("https://example.invalid/")), sender,
            TestContext.Current.CancellationToken);
        var template = EntityTemplateResolver.ResolvePlugin(new FileTemplateContentSource(), inputPath,
            projectDirectory: directory).Value!;

        var generated = await PluginGeneration.GenerateAsync(project, inputPath, session, template,
            new PluginRenderOptions("XrmGenTest", "EchoApi.cs"),
            TestContext.Current.CancellationToken);

        Assert.True(generated.Value is not null, string.Join("; ", generated.Diagnostics));
        Assert.Contains("GetRequest(IExecutionContext context)", generated.Value!, StringComparison.Ordinal);
        Assert.Contains("SetResponse(IExecutionContext context, EchoApi.Response response)", generated.Value!,
            StringComparison.Ordinal);
        Assert.Contains("InputParameters.TryGetValue(\"StringParameter\"", generated.Value!,
            StringComparison.Ordinal);
        Assert.Contains("OutputParameters[\"EntityCollectionParameter\"]", generated.Value!,
            StringComparison.Ordinal);
        Assert.Equal(0, sender.Requests);
        string customTemplatePath = Path.Combine(directory, "CustomEchoApi.sbncs");
        string customIncludePath = Path.Combine(directory, "ApiModel.sbncs");
        var customSource = new CountingTemplateSource(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [customIncludePath] = "{{ model.plugin_types[0].custom_api.unique_name }}|{{ config.input_file_name }}"
        });
        var customTemplate = new EntityTemplate(customTemplatePath,
            "{{ include 'ApiModel.sbncs' }}", customSource);
        var customRendered = await PluginGeneration.GenerateAsync(project, inputPath, session, customTemplate,
            new PluginRenderOptions("XrmGenTest", "EchoApi.cs"), TestContext.Current.CancellationToken);
        Assert.Equal("test_Echo|EchoApi.cs", customRendered.Value);
        Assert.Equal(1, customSource.Reads);

        var existingOutput = project.Project.Documents.FirstOrDefault(document =>
            string.Equals(document.FilePath, outputPath, StringComparison.OrdinalIgnoreCase));
        if (existingOutput is null)
            project.AddDocument(outputPath, generated.Value!);
        else
            project.UpdateDocument(outputPath, generated.Value!);
        var compilation = Assert.IsAssignableFrom<CSharpCompilation>(await project.GetCompilationAsync(
            TestContext.Current.CancellationToken));
        var errors = compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.True(errors.Length == 0, string.Join(Environment.NewLine, errors.Select(error => error.ToString())));
        string[] generatedWarnings = compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Warning &&
                string.Equals(diagnostic.Location.SourceTree?.FilePath, outputPath, StringComparison.OrdinalIgnoreCase))
            .Select(diagnostic => diagnostic.Id).Order(StringComparer.Ordinal).ToArray();
        Console.WriteLine(
            $"G3D.3 Echo API fixture warnings at generated path: legacy=[{string.Join(",", baselineWarnings)}], " +
            $"new=[{string.Join(",", generatedWarnings)}].");
        var generatedOutput = ExecuteEchoApi(compilation);
        Assert.Equal(legacyOutput.Keys.Order(StringComparer.Ordinal),
            generatedOutput.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(legacyOutput["StringParameter"], generatedOutput["StringParameter"]);
        Assert.Equal(3, Assert.IsType<OptionSetValue>(generatedOutput["EnumParameter"]).Value);
        Assert.Equal(
            Assert.IsAssignableFrom<Entity>(legacyOutput["CustomEntityParameter"]).LogicalName,
            Assert.IsAssignableFrom<Entity>(generatedOutput["CustomEntityParameter"]).LogicalName);
        Assert.IsType<EntityCollection>(generatedOutput["CustomEntitiesParameter"]);

        ParameterCollection ExecuteEchoApi(CSharpCompilation sourceCompilation)
        {
            using var image = new MemoryStream();
            var emitted = sourceCompilation.Emit(image, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
            var assembly = Assembly.Load(image.ToArray());
            var apiType = assembly.GetType("XrmGenTest.EchoApi", throwOnError: true)!;
            var api = (IPlugin)Activator.CreateInstance(apiType)!;
            var context = DispatchProxy.Create<IPluginExecutionContext, ExecutionContextProxy>();
            var proxy = (ExecutionContextProxy)(object)context;
            proxy.InputParameters = new ParameterCollection
            {
                ["BooleanParameter"] = true,
                ["DateTimeParameter"] = new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc),
                ["DecimalParameter"] = 12.5m,
                ["EntityParameter"] = new Entity("account") { Id = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa") },
                ["CustomEntityParameter"] = new Entity("custom_entity") { ["custom_field"] = "value" },
                ["EntityCollectionParameter"] = new EntityCollection(),
                ["CustomEntitiesParameter"] = new EntityCollection(),
                ["EntityReferenceParameter"] = new EntityReference("account", Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb")),
                ["FloatParameter"] = 4.5d,
                ["IntegerParameter"] = 7,
                ["MoneyParameter"] = new Money(99.25m),
                ["PicklistParameter"] = new OptionSetValue(2),
                ["EnumParameter"] = new OptionSetValue(3),
                ["OptionalEnumParameter"] = new OptionSetValue(3),
                ["StringParameter"] = "round-trip",
                ["StringArrayParameter"] = new[] { "one", "two" },
                ["GuidParameter"] = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc")
            };
            proxy.OutputParameters = new ParameterCollection();
            api.Execute(new TestServiceProvider(context,
                DispatchProxy.Create<ITracingService, EmptyServiceProxy>()));
            return proxy.OutputParameters;
        }
    }

    [Fact]
    public async Task AllowsExplicitStringDependencyProviderWithoutEmbeddingItsValue()
    {
        string root = FindRepositoryRoot();
        string directory = Path.Combine(root, "src", "Testbed", "SdkStyle", "SdkPluginsCS10");
        string inputPath = Path.Combine(directory, "Plugin1.cs");
        var opened = await ProjectContextLoader.OpenAsync(new(
            Path.Combine(directory, "SdkPluginsCS10.csproj"), "Release", "AnyCPU"),
            TestContext.Current.CancellationToken);
        Assert.True(opened.Context is not null, string.Join(Environment.NewLine, opened.Diagnostics));
        using var project = opened.Context!;
        project.AddDocument(Path.Combine(directory, "ExplicitConfigProvider.G3D3.cs"), """
            using System;

            namespace SdkPluginsCS10
            {
                using XrmTools.Meta.Attributes;

                public sealed class ConfigConsumer
                {
                    public ConfigConsumer([Dependency("ApiKey")] string apiKey) => ApiKey = apiKey;
                    public string ApiKey { get; }
                }

                public partial class Plugin1
                {
                    [Dependency] private ConfigConsumer Consumer => Require<ConfigConsumer>();
                    [DependencyProvider("ApiKey")] private string ApiKey => "secret-value-not-generated";

                    public string ReadConfiguredApiKey(IServiceProvider services)
                    {
                        using var scope = CreateScope(services);
                        return Consumer.ApiKey;
                    }
                }
            }
            """);
        var sender = new SyntheticPluginSender();
        var session = new DataverseMetadataSession(
            new EnvironmentProfile("Synthetic", new Uri("https://example.invalid/")), sender,
            TestContext.Current.CancellationToken);
        var template = EntityTemplateResolver.ResolvePlugin(new FileTemplateContentSource(), inputPath,
            projectDirectory: directory).Value!;

        var generated = await PluginGeneration.GenerateAsync(project, inputPath, session, template,
            new PluginRenderOptions("SdkPluginsCS10", "Plugin1.cs"),
            TestContext.Current.CancellationToken);

        Assert.True(generated.Value is not null, string.Join("; ", generated.Diagnostics));
        Assert.Contains("this.ApiKey", generated.Value!, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-value-not-generated", generated.Value!, StringComparison.Ordinal);
        string outputPath = Path.Combine(directory, "Plugin1.g.cs");
        project.UpdateDocument(outputPath, generated.Value!);
        var compilation = Assert.IsAssignableFrom<CSharpCompilation>(await project.GetCompilationAsync(
            TestContext.Current.CancellationToken));
        var errors = compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.True(errors.Length == 0, string.Join(Environment.NewLine, errors.Select(error => error.ToString())));
        using var assemblyBytes = new MemoryStream();
        var emitted = compilation.Emit(assemblyBytes,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
        var assembly = Assembly.Load(assemblyBytes.ToArray());
        var pluginType = assembly.GetType("SdkPluginsCS10.Plugin1", throwOnError: true)!;
        var plugin = Activator.CreateInstance(pluginType, "unsecure", "secure")!;
        var readConfiguration = pluginType.GetMethod("ReadConfiguredApiKey", BindingFlags.Instance | BindingFlags.Public)!;
        Assert.Equal("secret-value-not-generated",
            readConfiguration.Invoke(plugin, [CreateExecutionServices(Guid.NewGuid(), "target", "image")]));
    }

    [Fact]
    public async Task GeneratesEntitiesPluginsAndCustomApisTogetherAndReplacesStaleOutputs()
    {
        string root = FindRepositoryRoot();
        string directory = Path.Combine(root, "src", "Testbed", "SdkStyle", "SdkPluginsCS10");
        string projectPath = Path.Combine(directory, "SdkPluginsCS10.csproj");
        string entityInput = Path.Combine(directory, "Entities.cs");
        string pluginInput = Path.Combine(directory, "Plugin1.cs");
        string apiInput = Path.Combine(directory, "AccountApi.G3D3.cs");
        string entityOutput = Path.Combine(directory, "Entities.g.cs");
        string pluginOutput = Path.Combine(directory, "Plugin1.g.cs");
        string apiOutput = Path.Combine(directory, "AccountApi.G3D3.g.cs");
        var opened = await ProjectContextLoader.OpenAsync(new(projectPath, "Release", "AnyCPU"),
            TestContext.Current.CancellationToken);
        Assert.True(opened.Context is not null, string.Join(Environment.NewLine, opened.Diagnostics));
        using var project = opened.Context!;
        project.UpdateDocument(entityOutput, "");
        project.UpdateDocument(pluginOutput, "// stale plugin artifact");
        project.AddDocument(apiInput, """
            #nullable enable
            namespace SdkPluginsCS10
            {
                using System;
                using Microsoft.Xrm.Sdk;
                using XrmTools.Meta.Attributes;

                [Plugin]
                [CustomApi("test_AccountRoundTrip", BoundEntityLogicalName = "account")]
                public partial class AccountApi : IPlugin
                {
                    public void Execute(IServiceProvider serviceProvider) { }

                    [CustomApiRequest]
                    public class Request
                    {
                        [CustomApiRequestParameter(UniqueName = "record")]
                        public Account? Record { get; set; }

                        [CustomApiRequestParameter(UniqueName = "category_value")]
                        public Account.Meta.OptionSets.Category? Category { get; set; }
                    }

                    [CustomApiResponse]
                    public class Response
                    {
                        [CustomApiResponseProperty(UniqueName = "record")]
                        public Account? Record { get; set; }

                        [CustomApiResponseProperty(UniqueName = "category_value")]
                        public Account.Meta.OptionSets.Category? Category { get; set; }
                    }
                }
            }
            """);

        var sender = new SyntheticPluginSender
        {
            TargetParser = "EntitySelector",
            IncludeAccountCategoryChoice = true
        };
        var session = new DataverseMetadataSession(
            new EnvironmentProfile("Synthetic", new Uri("https://example.invalid/")), sender,
            TestContext.Current.CancellationToken);
        var entityTemplate = EntityTemplateResolver.Resolve(new FileTemplateContentSource(), entityInput,
            projectDirectory: directory).Value!;
        var pluginTemplate = EntityTemplateResolver.ResolvePlugin(new FileTemplateContentSource(), pluginInput,
            projectDirectory: directory).Value!;
        var entitySources = new[]
        {
            new EntityGenerationSource(entityInput, null, entityTemplate,
                new("SdkPluginsCS10", "Entities.cs"))
        };
        var pluginSources = new[]
        {
            new PluginGenerationSource(pluginInput, pluginOutput, pluginTemplate,
                new("SdkPluginsCS10", "Plugin1.cs")),
            new PluginGenerationSource(apiInput, apiOutput, pluginTemplate,
                new("SdkPluginsCS10", "AccountApi.G3D3.cs"))
        };

        long coldAllocated = GC.GetTotalAllocatedBytes(true);
        var coldWatch = Stopwatch.StartNew();
        var result = await PluginGeneration.GenerateProjectAsync(project, entitySources, pluginSources,
            session, cancellationToken: TestContext.Current.CancellationToken);
        coldWatch.Stop();
        coldAllocated = GC.GetTotalAllocatedBytes(true) - coldAllocated;

        Assert.NotNull(result.Value);
        Assert.Equal(2, result.Value.Plugins.Length);
        Assert.Single(result.Value.Entities.Entities);
        Assert.DoesNotContain("stale plugin artifact",
            Assert.Single(result.Value.Plugins, artifact => artifact.Path == Path.GetFullPath(pluginOutput)).Content,
            StringComparison.Ordinal);
        Assert.Contains(result.Value.Plugins, artifact =>
            artifact.Path == Path.GetFullPath(apiOutput) && artifact.Content.Contains("GetRequest", StringComparison.Ordinal));
        Assert.Contains("OptionSetValue",
            result.Value.Plugins.Single(artifact => artifact.Path == Path.GetFullPath(apiOutput)).Content,
            StringComparison.Ordinal);
        Assert.Contains("InputParameters.TryGetValue(\"record\"",
            result.Value.Plugins.Single(artifact => artifact.Path == Path.GetFullPath(apiOutput)).Content,
            StringComparison.Ordinal);
        Assert.Contains("OutputParameters[\"record\"]",
            result.Value.Plugins.Single(artifact => artifact.Path == Path.GetFullPath(apiOutput)).Content,
            StringComparison.Ordinal);
        Assert.Contains(project.Project.Documents, document => document.FilePath == entityOutput);
        Assert.Contains(project.Project.Documents, document => document.FilePath == apiOutput);
        Assert.NotNull((await project.GetCompilationAsync(TestContext.Current.CancellationToken))!
            .GetTypeByMetadataName("SdkPluginsCS10.Account"));
        var compilation = Assert.IsAssignableFrom<CSharpCompilation>(await project.GetCompilationAsync(
            TestContext.Current.CancellationToken));
        var errors = compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.True(errors.Length == 0, string.Join(Environment.NewLine, errors.Select(error => error.ToString())));
        int requestsAfterFirstRun = sender.Requests;
        long warmAllocated = GC.GetTotalAllocatedBytes(true);
        var warmWatch = Stopwatch.StartNew();
        var repeat = await PluginGeneration.GenerateProjectAsync(project, entitySources, pluginSources,
            session, cancellationToken: TestContext.Current.CancellationToken);
        warmWatch.Stop();
        warmAllocated = GC.GetTotalAllocatedBytes(true) - warmAllocated;
        Assert.NotNull(repeat.Value);
        Assert.Equal(result.Value.Plugins.Select(artifact => artifact.Content),
            repeat.Value.Plugins.Select(artifact => artifact.Content));
        Assert.Equal(requestsAfterFirstRun, sender.Requests);
        Assert.True(sender.Requests >= 3);
        Console.WriteLine(
            $"G3D.3 synthetic project: cold={coldWatch.Elapsed.TotalMilliseconds:F2}ms/{coldAllocated:N0}B, " +
            $"warm={warmWatch.Elapsed.TotalMilliseconds:F2}ms/{warmAllocated:N0}B, requests={sender.Requests}, " +
            $"payload={sender.PayloadBytes:N0}B, outputs={result.Value.Entities.Entities.Sum(entity => Encoding.UTF8.GetByteCount(entity.Content)) + result.Value.Plugins.Sum(plugin => Encoding.UTF8.GetByteCount(plugin.Content)):N0}B.");
    }

    [Fact]
    public async Task DetectsProjectWideCustomApiUniqueNameConflictsBeforeMetadataRequests()
    {
        string root = FindRepositoryRoot();
        string directory = Path.Combine(root, "src", "Testbed", "SdkStyle", "SdkPluginsCS10");
        string inputPath = Path.Combine(directory, "Plugin1.cs");
        var opened = await ProjectContextLoader.OpenAsync(new(
            Path.Combine(directory, "SdkPluginsCS10.csproj"), "Release", "AnyCPU"),
            TestContext.Current.CancellationToken);
        Assert.True(opened.Context is not null, string.Join(Environment.NewLine, opened.Diagnostics));
        using var project = opened.Context!;
        string firstPath = Path.Combine(directory, "DuplicateApiOne.G3D3.cs");
        string secondPath = Path.Combine(directory, "DuplicateApiTwo.G3D3.cs");
        const string apiSource = """
            namespace SdkPluginsCS10
            {
                using System;
                using Microsoft.Xrm.Sdk;
                using XrmTools.Meta.Attributes;

                [Plugin]
                [CustomApi("shared_unique_name")]
                public partial class API_NAME : IPlugin
                {
                    public void Execute(IServiceProvider serviceProvider) { }
                }
            }
            """;
        project.AddDocument(firstPath, apiSource.Replace("API_NAME", "FirstApi", StringComparison.Ordinal));
        project.AddDocument(secondPath, apiSource.Replace("API_NAME", "SecondApi", StringComparison.Ordinal));
        var sender = new SyntheticPluginSender();
        var session = new DataverseMetadataSession(
            new EnvironmentProfile("Synthetic", new Uri("https://example.invalid/")), sender,
            TestContext.Current.CancellationToken);
        var template = EntityTemplateResolver.ResolvePlugin(new FileTemplateContentSource(), inputPath,
            projectDirectory: directory).Value!;

        var result = await PluginGeneration.GenerateProjectAsync(project, [],
            [
                new(inputPath, Path.Combine(directory, "Plugin1.g.cs"), template,
                    new("SdkPluginsCS10", "Plugin1.cs")),
                new(firstPath, Path.Combine(directory, "FirstApi.g.cs"), template,
                    new("SdkPluginsCS10", "DuplicateApiOne.G3D3.cs")),
                new(secondPath, Path.Combine(directory, "SecondApi.g.cs"), template,
                    new("SdkPluginsCS10", "DuplicateApiTwo.G3D3.cs"))
            ],
            session, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Null(result.Value);
        var diagnostic = Assert.Single(result.Diagnostics,
            item => item.Code == "plugin.custom_api_unique_name_conflict");
        Assert.Contains("FirstApi", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("SecondApi", diagnostic.Message, StringComparison.Ordinal);
        Assert.Equal(0, sender.Requests);
    }

    private static IServiceProvider CreateExecutionServices(Guid correlationId, string targetName, string imageName)
    {
        var context = DispatchProxy.Create<IPluginExecutionContext, ExecutionContextProxy>();
        var proxy = (ExecutionContextProxy)(object)context;
        proxy.CorrelationId = correlationId;
        proxy.InputParameters = new ParameterCollection
        {
            ["Target"] = new Entity("account") { ["name"] = targetName }
        };
        proxy.PreEntityImages = new EntityImageCollection
        {
            ["PreImage"] = new Entity("account") { ["name"] = imageName }
        };
        return new TestServiceProvider(context,
            DispatchProxy.Create<ITracingService, EmptyServiceProxy>());
    }

    private sealed class TestServiceProvider(params object[] services) : IServiceProvider
    {
        private readonly Dictionary<Type, object> servicesByType = services
            .SelectMany(service => service.GetType().GetInterfaces()
                .Select(serviceType => (serviceType, service)))
            .ToDictionary(item => item.serviceType, item => item.service);

        public object? GetService(Type serviceType) =>
            servicesByType.TryGetValue(serviceType, out var service) ? service : null;
    }

    public class ExecutionContextProxy : DispatchProxy
    {
        public Guid CorrelationId { get; set; }
        public ParameterCollection InputParameters { get; set; } = new();
        public ParameterCollection OutputParameters { get; set; } = new();
        public EntityImageCollection PreEntityImages { get; set; } = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name switch
            {
                "get_CorrelationId" => CorrelationId,
                "get_InputParameters" => InputParameters,
                "get_OutputParameters" => OutputParameters,
                "get_PreEntityImages" => PreEntityImages,
                _ => targetMethod is null || targetMethod.ReturnType == typeof(void)
                    ? null
                    : targetMethod.ReturnType.IsValueType
                        ? Activator.CreateInstance(targetMethod.ReturnType)
                        : null
            };
    }

    public class EmptyServiceProxy : DispatchProxy
    {
            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
                targetMethod is null || targetMethod.ReturnType == typeof(void)
                    ? null
                    : targetMethod.ReturnType.IsValueType
                        ? Activator.CreateInstance(targetMethod.ReturnType)
                        : null;
    }

    [Fact]
    public async Task RejectsMissingTypedTargetMetadata()
    {
        string root = FindRepositoryRoot();
        string directory = Path.Combine(root, "src", "Testbed", "SdkStyle", "SdkPluginsCS10");
        var opened = await ProjectContextLoader.OpenAsync(new(
            Path.Combine(directory, "SdkPluginsCS10.csproj"), "Release", "AnyCPU"),
            TestContext.Current.CancellationToken);
        Assert.True(opened.Context is not null, string.Join(Environment.NewLine, opened.Diagnostics));
        using var project = opened.Context!;
        var session = new DataverseMetadataSession(
            new EnvironmentProfile("Synthetic", new Uri("https://example.invalid/")),
            new SyntheticPluginSender { IncludeTarget = false }, TestContext.Current.CancellationToken);
        string inputPath = Path.Combine(directory, "Plugin1.cs");
        var template = EntityTemplateResolver.ResolvePlugin(new FileTemplateContentSource(), inputPath,
            projectDirectory: directory).Value!;

        var result = await PluginGeneration.GenerateAsync(project, inputPath, session, template,
            new PluginRenderOptions("SdkPluginsCS10", "Plugin1.cs"), TestContext.Current.CancellationToken);

        Assert.Null(result.Value);
        Assert.Contains(result.Diagnostics, diagnostic =>
            diagnostic.Code == "plugin.message_target_missing" &&
            diagnostic.Message.Contains("'Create'", StringComparison.Ordinal));
    }

    [Fact]
    public void RendersCustomPluginTemplateAndReusesIncludesWithinOneOperation()
    {
        string inputPath = Path.Combine(Path.GetTempPath(), "plugin-template-fixture", "Plugin.cs");
        string templatePath = Path.ChangeExtension(inputPath, ".sbncs");
        string includePath = Path.Combine(Path.GetDirectoryName(inputPath)!, "child.sbncs");
        var source = new CountingTemplateSource(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [templatePath] = "{{ include 'child.sbncs' }}|{{ include 'child.sbncs' }}|{{ config.input_file_name }}",
            [includePath] = "included"
        });
        var resolved = EntityTemplateResolver.ResolvePlugin(source, inputPath);
        Assert.NotNull(resolved.Value);
        source.Reset();

        var rendered = PluginGeneration.Render(new([]), resolved.Value!,
            new PluginRenderOptions("Example", "Plugin.cs"));

        Assert.Equal("included|included|Plugin.cs", rendered.Value);
        Assert.Equal(1, source.Reads);
    }

    private static string FindRepositoryRoot()
    {
        for (var current = new DirectoryInfo(AppContext.BaseDirectory); current is not null; current = current.Parent)
            if (File.Exists(Path.Combine(current.FullName, "tools", "CodeGen.G1", "BootstrapProbe.cs")))
                return current.FullName;
        throw new DirectoryNotFoundException("Cannot find the G1 fixture.");
    }

    private sealed class SyntheticPluginSender : IDataverseRequestSender
    {
        private int requests;
        private long payloadBytes;
        public int Requests => Volatile.Read(ref requests);
        public long PayloadBytes => Interlocked.Read(ref payloadBytes);
        public bool IncludeTarget { get; init; } = true;
        public string TargetParser { get; init; } = "Entity";
        public bool IncludeWrongTargetRequest { get; init; }
        public bool IncludeAccountCategoryChoice { get; init; }

        public Task<string> GetAccessTokenAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
            Task.FromResult("synthetic");

        public Task<AccessTokenLease> GetTokenLeaseAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
            Task.FromResult(new AccessTokenLease("synthetic", DateTimeOffset.UtcNow.AddHours(1))
                { Principal = "synthetic" });

        public async Task<HttpResponseMessage> SendAsync(EnvironmentProfile profile, HttpRequestMessage request,
            CancellationToken cancellationToken, string? expectedPrincipal = null, Func<Task>? readyToSend = null)
        {
            if (readyToSend is not null)
                await readyToSend();
            Interlocked.Increment(ref requests);
            string path = Uri.UnescapeDataString(request.RequestUri!.OriginalString);
            string json;
            if (path.Contains("sdkmessages?", StringComparison.OrdinalIgnoreCase))
            {
                string messageName = path.Contains("name eq 'Update'", StringComparison.OrdinalIgnoreCase)
                    ? "Update" : "Create";
                string parameters = IncludeTarget
                    ? $"{{\"name\":\"Target\",\"optional\":false,\"position\":0,\"publicname\":\"Target\"," +
                        $"\"parser\":\"{TargetParser}\"{(TargetParser == "Entity" ? ",\"clrparser\":\"Microsoft.Xrm.Sdk.Entity, Microsoft.Xrm.Sdk, Version=9.0.0.0\"" : "")}}}"
                    : "";
                string accountRequest =
                    $"{{\"name\":\"{messageName}\",\"primaryobjecttypecode\":\"account\"," +
                    $"\"messagerequest_sdkmessagerequestfield\":[{parameters}],\"messagerequest_sdkmessageresponse\":[]}}";
                string requests = IncludeWrongTargetRequest
                    ? "{\"name\":\"WrongRequest\",\"primaryobjecttypecode\":\"aaa\"," +
                        "\"messagerequest_sdkmessagerequestfield\":[{\"name\":\"Target\",\"optional\":false," +
                        "\"position\":0,\"publicname\":\"Target\",\"parser\":\"EntityReference\"}]," +
                        "\"messagerequest_sdkmessageresponse\":[]}," + accountRequest
                    : accountRequest;
                json = $$"""
                    {"value":[{"sdkmessageid":"11111111-1111-1111-1111-111111111111","name":"{{messageName}}",
                      "message_sdkmessagepair":[{"namespace":"Xrm","endpoint":"Organization",
                        "messagepair_sdkmessagerequest":[{{requests}}]}]}]}
                    """;
            }
            else if (IncludeAccountCategoryChoice &&
                     path.Contains("PicklistAttributeMetadata", StringComparison.Ordinal))
            {
                json = """
                    {"value":[{"LogicalName":"accountcategorycode","OptionSet":{
                      "Name":"category","IsGlobal":false,"OptionSetType":"Picklist",
                      "DisplayName":{"LocalizedLabels":[{"LanguageCode":1033,"Label":"Category"}]},
                      "Options":[
                        {"Value":1,"Label":{"LocalizedLabels":[{"LanguageCode":1033,"Label":"PreferredCustomer"}]}},
                        {"Value":2,"Label":{"LocalizedLabels":[{"LanguageCode":1033,"Label":"Standard"}]}}]}}]}
                    """;
            }
            else if (path.Contains("StringAttributeMetadata", StringComparison.Ordinal))
            {
                json = """{"value":[{"LogicalName":"name","MaxLength":160},{"LogicalName":"accountnumber","MaxLength":20}]}""";
            }
            else if (path.Contains("MemoAttributeMetadata", StringComparison.Ordinal))
            {
                json = """{"value":[{"LogicalName":"description","MaxLength":2000}]}""";
            }
            else if (path.Contains("EntityDefinitions(LogicalName='account')", StringComparison.Ordinal))
            {
                string category = IncludeAccountCategoryChoice
                    ? """
                      {"LogicalName":"accountcategorycode","SchemaName":"AccountCategoryCode","AttributeType":"Picklist",
                       "AttributeTypeName":{"Value":"PicklistType"},"IsPrimaryId":false,"IsPrimaryName":false,
                       "IsValidForRead":true,"IsValidForCreate":true,"IsValidForUpdate":true,"IsLogical":false,
                       "RequiredLevel":{"Value":"None"}},
                      """
                    : "";
                json = """
                    {"LogicalName":"account","SchemaName":"Account","LogicalCollectionName":"accounts",
                     "PrimaryIdAttribute":"accountid","PrimaryNameAttribute":"name","EntitySetName":"accounts",
                     "Attributes":[
                    """ + category + """
                       {"LogicalName":"name","SchemaName":"Name","AttributeType":"String",
                        "AttributeTypeName":{"Value":"StringType"},"IsPrimaryId":false,"IsPrimaryName":true,
                        "IsValidForRead":true,"IsValidForCreate":true,"IsValidForUpdate":true,"IsLogical":false,
                        "RequiredLevel":{"Value":"None"}},
                       {"LogicalName":"description","SchemaName":"Description","AttributeType":"Memo",
                        "AttributeTypeName":{"Value":"MemoType"},"IsPrimaryId":false,"IsPrimaryName":false,
                        "IsValidForRead":true,"IsValidForCreate":true,"IsValidForUpdate":true,"IsLogical":false,
                        "RequiredLevel":{"Value":"None"}},
                       {"LogicalName":"accountnumber","SchemaName":"AccountNumber","AttributeType":"String",
                        "AttributeTypeName":{"Value":"StringType"},"IsPrimaryId":false,"IsPrimaryName":false,
                        "IsValidForRead":true,"IsValidForCreate":true,"IsValidForUpdate":true,"IsLogical":false,
                        "RequiredLevel":{"Value":"None"}}]}
                    """;
            }
            else
            {
                throw new InvalidOperationException("Unexpected synthetic metadata request: " + path);
            }

            Interlocked.Add(ref payloadBytes, Encoding.UTF8.GetByteCount(json));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class CountingTemplateSource(Dictionary<string, string> files) : ITemplateContentSource
    {
        public int Reads { get; private set; }
        public void Reset() => Reads = 0;

        public bool TryRead(string path, out string content)
        {
            Reads++;
            return files.TryGetValue(path, out content!);
        }
    }
}
