using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using XrmTools.CodeGeneration;
using XrmTools.Meta.Attributes.SourceGenerator;

namespace XrmTools.Cli.Tests;

public sealed class ProjectContextTests
{
    [Fact]
    public void IncompatibleSdkHostArchitectureIsReportedBeforeRegistration()
    {
        var lines = new[] { ".NET SDK:", "Host:", "Architecture: arm64" };
        var error = Assert.Throws<InvalidOperationException>(() =>
            ProjectContextLoader.ValidateSdkHostArchitecture(lines, Architecture.X64));
        Assert.Contains("x64", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SdkHostIsResolvedFromPathRatherThanTheBundledRuntime()
    {
        using var fixture = new ProjectFixture(false);
        var directory = Path.GetDirectoryName(fixture.ProjectPath)!;
        var sdkDirectory = Directory.CreateDirectory(Path.Combine(directory, "sdk-host")).FullName;
        var executable = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var sdkHost = Path.Combine(sdkDirectory, executable);
        File.WriteAllText(sdkHost, "");
        var path = string.Join(Path.PathSeparator, Path.Combine(directory, "missing"), sdkDirectory);
        Assert.Equal(sdkHost, ProjectContextLoader.FindDotnetHost(directory, path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoadsEvaluatedContextAndActualAttributeGenerator(bool classic)
    {
        if (classic && !OperatingSystem.IsWindows())
            return;

        using var fixture = new ProjectFixture(classic);
        await fixture.RestoreAsync();
        var result = await ProjectContextLoader.OpenAsync(new(fixture.ProjectPath, "Release", "AnyCPU"));
        Assert.True(result.Context is not null, string.Join(Environment.NewLine, result.Diagnostics));
        using var context = result.Context!;
        var compilation = Assert.IsAssignableFrom<CSharpCompilation>(await context.GetCompilationAsync());
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.True(errors.Length == 0, string.Join(Environment.NewLine, errors.Select(d => d.ToString())));
        var options = Assert.IsType<CSharpParseOptions>(context.Project.ParseOptions);
        Assert.Equal(classic ? LanguageVersion.CSharp13 : LanguageVersion.CSharp10, options.LanguageVersion);
        Assert.Equal(classic ? NullableContextOptions.Enable : NullableContextOptions.Disable,
            compilation.Options.NullableContextOptions);
        Assert.Contains("FIXTURE_INHERITED", options.PreprocessorSymbolNames);
        Assert.Equal(classic, context.GenerationEnabled);
        var pluginAttribute = compilation.GetTypeByMetadataName("XrmTools.Meta.Attributes.PluginAttribute");
        Assert.NotNull(pluginAttribute);
        Assert.Equal(classic ? Accessibility.Public : Accessibility.Internal, pluginAttribute.DeclaredAccessibility);
        Assert.NotNull(compilation.GetTypeByMetadataName("XrmTools.DependencyScope`1"));
        var plugin = compilation.GetTypeByMetadataName("Fixture.Plugin");
        Assert.NotNull(plugin);
        Assert.Contains(plugin.GetAttributes(), a => a.AttributeClass?.Name == "PluginAttribute");
        Assert.Contains(plugin.GetAttributes(), a => a.AttributeClass?.Name == "StepAttribute");
        Assert.NotNull(compilation.GetTypeByMetadataName("Fixture.ConditionalType"));
        Assert.NotEmpty(await context.Project.GetSourceGeneratedDocumentsAsync());

        var fetch = await FetchGeneration.AnalyzeAsync(
            "<fetch><entity name='account'><filter><condition attribute='name' operator='eq' value='{{company:Contoso}}'/></filter></entity></fetch>");
        Assert.NotNull(fetch.Value);
        var template = FetchTemplateResolver.Resolve(new FileTemplateContentSource(),
            Path.Combine(Path.GetDirectoryName(fixture.ProjectPath)!, "Accounts.fetch"), null, null, null, null);
        Assert.NotNull(template.Value);
        var fetchOutput = FetchGeneration.Render(fetch.Value, template.Value, new("Fixture", "Accounts", ""));
        Assert.NotNull(fetchOutput.Value);
        var sqlInput = SqlGeneration.Analyze("SELECT TOP (1) name FROM account", SqlGenerationMode.Local);
        Assert.NotNull(sqlInput.Value);
        var sqlModel = await SqlGeneration.PrepareAsync(sqlInput.Value);
        Assert.NotNull(sqlModel.Value);
        var sqlOutput = SqlGeneration.Render(sqlModel.Value, "Accounts", "Fixture");
        Assert.NotNull(sqlOutput.Value);
        var withGenerated = compilation.AddSyntaxTrees(
            CSharpSyntaxTree.ParseText(fetchOutput.Value, options),
            CSharpSyntaxTree.ParseText(sqlOutput.Value, options));
        var generationErrors = withGenerated.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.True(generationErrors.Length == 0, string.Join(Environment.NewLine, generationErrors.Select(d => d.ToString())));

        var document = Assert.Single(context.Project.Documents.Where(d => d.Name == "Plugin.cs"));
        var diskText = await File.ReadAllTextAsync(document.FilePath!);
        context.UpdateDocument(document.FilePath!, diskText.Replace("\"Create\"", "\"Update\""));
        var updated = Assert.IsAssignableFrom<CSharpCompilation>(await context.GetCompilationAsync());
        var step = updated.GetTypeByMetadataName("Fixture.Plugin")!.GetAttributes()
            .Single(a => a.AttributeClass?.Name == "StepAttribute");
        Assert.Equal("Update", step.ConstructorArguments[0].Value);
        Assert.Equal(diskText, await File.ReadAllTextAsync(document.FilePath!));
    }

    [Fact]
    public async Task MissingAssetsAndAmbiguousFrameworksAreReported()
    {
        using var fixture = new ProjectFixture(false);
        await File.WriteAllTextAsync(fixture.ProjectPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFrameworks>net10.0;net11.0</TargetFrameworks></PropertyGroup>
              <ItemGroup><PackageReference Include="Example.Missing" Version="1.0.0" /></ItemGroup>
            </Project>
            """);
        var ambiguous = await ProjectContextLoader.OpenAsync(new(fixture.ProjectPath, "Release", "AnyCPU"));
        Assert.Null(ambiguous.Context);
        Assert.Contains(ambiguous.Diagnostics, d => d.Message.Contains("multiple frameworks", StringComparison.Ordinal));
        var missing = await ProjectContextLoader.OpenAsync(new(fixture.ProjectPath, "Release", "AnyCPU", "net11.0"));
        Assert.Null(missing.Context);
        Assert.Contains(missing.Diagnostics, d => d.Code == "project.restore_required");
        var invalid = await ProjectContextLoader.OpenAsync(new(fixture.ProjectPath, "Release", "AnyCPU", "net9.0"));
        Assert.Null(invalid.Context);
        Assert.Contains(invalid.Diagnostics, d => d.Message.Contains("not declared", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InvalidGenerationPropertyIsNotTreatedAsDisabled()
    {
        using var fixture = new ProjectFixture(false);
        await fixture.RestoreAsync();
        await File.AppendAllTextAsync(Path.Combine(Path.GetDirectoryName(fixture.ProjectPath)!, "Directory.Build.targets"),
            "<Project><PropertyGroup><XrmToolsGenerate>invalid</XrmToolsGenerate></PropertyGroup></Project>");
        var result = await ProjectContextLoader.OpenAsync(new(fixture.ProjectPath, "Release", "AnyCPU"));
        Assert.Null(result.Context);
        Assert.Contains(result.Diagnostics, d => d.Code == "project.invalid_configuration");
    }

    [Fact]
    public async Task MultiTargetPropertiesAreEvaluatedForSelectedFramework()
    {
        using var fixture = new ProjectFixture(false);
        await File.WriteAllTextAsync(fixture.ProjectPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFrameworks>net11.0;net11.0-windows</TargetFrameworks></PropertyGroup>
              <PropertyGroup Condition="'$(TargetFramework)' == 'net11.0-windows'"><XrmToolsGenerate>false</XrmToolsGenerate></PropertyGroup>
            </Project>
            """);
        await fixture.RestoreAsync();
        var result = await ProjectContextLoader.OpenAsync(new(fixture.ProjectPath, "Release", "AnyCPU", "net11.0-windows"));
        Assert.True(result.Context is not null, string.Join(Environment.NewLine, result.Diagnostics));
        using var context = result.Context!;
        Assert.Equal("net11.0-windows", context.TargetFramework);
        Assert.False(context.GenerationEnabled);
    }

    [Fact]
    public async Task MissingSdkIsReportedWithoutFallingBack()
    {
        using var fixture = new ProjectFixture(false);
        await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(fixture.ProjectPath)!, "global.json"),
            """{"sdk":{"version":"99.0.100","rollForward":"disable"}}""");
        var result = await ProjectContextLoader.OpenAsync(new(fixture.ProjectPath, "Release", "AnyCPU"));
        Assert.Null(result.Context);
        Assert.Contains(result.Diagnostics, d => d.Code == "project.load_failed");
    }

    [Fact]
    public async Task MissingClassicTargetingPackIsReported()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var fixture = new ProjectFixture(true);
        var project = await File.ReadAllTextAsync(fixture.ProjectPath);
        await File.WriteAllTextAsync(fixture.ProjectPath, project.Replace("v4.6.2", "v4.0.999"));
        var result = await ProjectContextLoader.OpenAsync(new(fixture.ProjectPath, "Release", "AnyCPU"));
        result.Context?.Dispose();
        Assert.Null(result.Context);
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("reference assemblies", StringComparison.OrdinalIgnoreCase) ||
                                                 d.Message.Contains("targeting pack", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ClassicProjectRejectsExplicitTargetFramework()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var fixture = new ProjectFixture(true);
        var result = await ProjectContextLoader.OpenAsync(new(fixture.ProjectPath, "Release", "AnyCPU", "net11.0"));
        Assert.Null(result.Context);
        Assert.Contains(result.Diagnostics, d => d.Code == "project.invalid_configuration");
    }

    private sealed class ProjectFixture : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("xrmtools-project-context-").FullName;
        private readonly bool _classic;

        internal ProjectFixture(bool classic)
        {
            _classic = classic;
            ProjectPath = Path.Combine(_root, "Fixture.csproj");
            File.WriteAllText(Path.Combine(_root, "Directory.Build.props"), """
                <Project><PropertyGroup>
                  <DefineConstants>$(DefineConstants);FIXTURE_INHERITED</DefineConstants>
                  <XrmToolsGenerate>true</XrmToolsGenerate>
                  <XrmToolsMetaAttributesUsePublicAccessibility>true</XrmToolsMetaAttributesUsePublicAccessibility>
                  <Nullable>enable</Nullable>
                </PropertyGroup></Project>
                """);
            File.WriteAllText(Path.Combine(_root, "Plugin.cs"), """
                using XrmTools.Meta.Attributes;
                namespace Fixture {
                    [Plugin]
                    [Step("Create", Stages.PostOperation, ExecutionMode.Synchronous)]
                    public class Plugin : Service { }
                #if FIXTURE_INHERITED
                    public class ConditionalType { }
                #endif
                }
                """);
            File.WriteAllText(Path.Combine(_root, "Service.cs"), "namespace Fixture { public class Service { } }");
            var analyzer = SecurityElement.Escape(typeof(XrmToolsMetaAttributesGenerator).Assembly.Location);
            var sdk = SecurityElement.Escape(typeof(Microsoft.Xrm.Sdk.Entity).Assembly.Location);
            var items = $"""
                <ItemGroup>
                  <Analyzer Include="{analyzer}" />
                  <CompilerVisibleProperty Include="XrmToolsMetaAttributesUsePublicAccessibility" />
                  <Reference Include="Microsoft.Xrm.Sdk"><HintPath>{sdk}</HintPath></Reference>
                </ItemGroup>
                """;
            var project = classic
                ? $"""
                    <Project ToolsVersion="15.0" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
                      <Import Project="$(MSBuildExtensionsPath)\$(MSBuildToolsVersion)\Microsoft.Common.props" />
                      <PropertyGroup><TargetFrameworkVersion>v4.6.2</TargetFrameworkVersion><OutputType>Library</OutputType>
                        <LangVersion>13</LangVersion><OutputPath>bin\$(Configuration)\</OutputPath></PropertyGroup>
                      <ItemGroup><Compile Include="Plugin.cs" /><Compile Include="Service.cs" />
                        <Reference Include="System.Xml" /><Reference Include="System.Xml.Linq" />
                      </ItemGroup>
                      {items}
                      <Import Project="$(MSBuildToolsPath)\Microsoft.CSharp.targets" />
                    </Project>
                    """
                : $"""
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup><TargetFramework>net11.0</TargetFramework><LangVersion>10.0</LangVersion>
                        <Nullable>disable</Nullable><XrmToolsGenerate>false</XrmToolsGenerate>
                        <XrmToolsMetaAttributesUsePublicAccessibility>false</XrmToolsMetaAttributesUsePublicAccessibility>
                      </PropertyGroup>
                      {items}
                    </Project>
                    """;
            File.WriteAllText(ProjectPath, project);
        }

        internal string ProjectPath { get; }

        internal async Task RestoreAsync()
        {
            if (_classic)
                return;
            var source = Path.Combine(_root, "empty-feed");
            Directory.CreateDirectory(source);
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = _root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            foreach (var argument in new[] { "restore", ProjectPath, "--source", source, "--nologo" })
                start.ArgumentList.Add(argument);
            start.Environment["XRMTOOLS_HOME"] = Path.Combine(_root, "home");
            start.Environment["DOTNET_CLI_HOME"] = Path.Combine(_root, "dotnet-home");
            start.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
            start.Environment["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false";
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start dotnet restore.");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.True(process.ExitCode == 0, (await output) + (await error));
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
