using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Formatting;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using XrmTools.Analyzers;
using XrmTools.CodeGen.CustomApi;
using XrmTools.Core.Repositories;
using XrmTools.FetchXml.CodeGen;
using XrmTools.Meta.Model;
using XrmTools.Meta.Model.Configuration;
using XrmTools.Sql;
using XrmTools.WebApi;
using XrmTools.WebApi.Entities;
using XrmTools.WebApi.Types;
using XrmTools.Xrm.Generators;

internal static class BootstrapProbe
{
    private const string OwnedMarker = "// XrmTools.G1 fixture-owned";
    private static readonly SyntheticSender Sender = new SyntheticSender();
    private static readonly Dictionary<string, EntityMetadata> MetadataCache = new Dictionary<string, EntityMetadata>(StringComparer.OrdinalIgnoreCase);
    private static int metadataLookups;
    private static int renders;

    private static int Main(string[] args)
    {
        try { return Run(args); }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.ToString());
            return 1;
        }
    }

    private static int Run(string[] args)
    {
        if (args.Length < 3 || args.Length > 4) throw new ArgumentException("Expected snapshot, template directory, output path, and optional plugin trace name.");
        var snapshot = JObject.Parse(File.ReadAllText(args[0]));
        var host = MefHostServices.Create(MefHostServices.DefaultAssemblies.Concat(new[]
        {
            typeof(CSharpCompilation).Assembly, typeof(CSharpFormattingOptions).Assembly
        }));
        using (var workspace = new AdhocWorkspace(host))
        {
            var parseOptions = new CSharpParseOptions(
                (LanguageVersion)Enum.Parse(typeof(LanguageVersion), (string)snapshot["LanguageVersion"]),
                preprocessorSymbols: snapshot["Defines"].Values<string>());
            var nullable = (NullableContextOptions)Enum.Parse(typeof(NullableContextOptions), (string)snapshot["Nullable"]);
            var project = workspace.AddProject((string)snapshot["Name"], LanguageNames.CSharp)
                .WithParseOptions(parseOptions)
                .WithCompilationOptions(new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: nullable))
                .AddMetadataReferences(snapshot["References"].Values<string>().Select(p => MetadataReference.CreateFromFile(p)));
            foreach (var doc in snapshot["Documents"])
            {
                var name = (string)doc["Name"];
                var path = (string)doc["FilePath"] ?? name;
                project = project.AddDocument(name, SourceText.From((string)doc["Text"]), filePath: path).Project;
            }

            var parser = new CSharpXrmMetaParser(new CSharpDependencyAnalyzer(), new DependencyPreparation());
            var service = new CSharpXrmMetaDataService(parser);
            if (args.Length == 4 && args[3] == "--g1c-once")
                return RunProjectOnceBench(project, service, args[1], args[2]);
            if (args.Length == 4 && args[3] == "--g1c")
                return RunBench(project, service, args[1], args[2]);
            if (args.Length == 4)
            {
                Console.Error.WriteLine("trace: compilation start");
                var compilation = project.GetCompilationAsync().GetAwaiter().GetResult();
                Console.Error.WriteLine("trace: compilation ready");
                var symbol = compilation.GetTypeByMetadataName(args[3]) ?? throw new InvalidOperationException("Trace type not found: " + args[3]);
                Console.Error.WriteLine("trace: dependency analyzer start " + symbol.ToDisplayString());
                var dependency = new CSharpDependencyAnalyzer().Analyze(symbol, compilation);
                Console.Error.WriteLine("trace: dependency analyzer returned " + dependency.Dependencies.Count);
                Console.Error.WriteLine("trace: dependency graph " + DependencyNames(dependency));
                Console.Error.WriteLine("trace: plugin parser start");
                var parsed = parser.ParsePluginConfig(symbol, compilation);
                Console.Error.WriteLine("trace: plugin parser returned " + (parsed != null));
                Console.Error.WriteLine("trace: project parser start");
                var doc = project.Documents.Single(d => d.Name == "G1Api.cs");
                var projectModel = service.ParsePluginsAsync(doc, CancellationToken.None).GetAwaiter().GetResult();
                Console.Error.WriteLine("trace: project parser returned " + projectModel.PluginTypes.Count);
                Console.Error.WriteLine("trace: inspection start");
                Inspect(project, service, args[1]);
                Console.Error.WriteLine("trace: inspection returned");
                return 0;
            }
            var stopwatch = Stopwatch.StartNew();
            ValidateUnsupportedPluginDependencies(project);
            ValidateDirectDependencyCycles(project);
            var initial = Inspect(project, service, args[1]);
            var beforeStage = stopwatch.Elapsed.TotalMilliseconds;

            var updates = new List<Tuple<string, string>>();
            foreach (var input in InputDocuments(project))
            {
                var model = service.ParseEntitiesAsync(input, CancellationToken.None).GetAwaiter().GetResult();
                if (model == null || !model.Entities.Any()) continue;
                model.EntityDefinitions = model.Entities.Select(e => Metadata(e.LogicalName)).ToArray();
                var output = Render(model, args[1], "Entity.sbncs", Namespace(project), input.Name);
                if (!output.Contains("public partial class")) throw new InvalidOperationException("Entity renderer did not generate classes: " + output);
                updates.Add(Tuple.Create(input.Name, output));
            }
            if (updates.Count == 0) throw new InvalidOperationException("No entity inputs found.");
            var renderedAt = stopwatch.Elapsed.TotalMilliseconds;

            foreach (var document in project.Documents.Where(IsOwned).ToArray())
                project = project.RemoveDocument(document.Id);
            var stagedEntityIds = new Dictionary<string, DocumentId>();
            foreach (var update in updates)
            {
                var added = project.AddDocument(update.Item1 + ".G1.generated.cs", SourceText.From(update.Item2));
                stagedEntityIds.Add(update.Item1, added.Id);
                project = added.Project;
            }
            var stagedCompilation = project.GetCompilationAsync().GetAwaiter().GetResult();
            var firstUpdateAt = stopwatch.Elapsed.TotalMilliseconds;
            ValidateEntityAttributes(stagedCompilation);
            var corrections = 0;
            for (int i = 0; i < updates.Count; i++)
            {
                var update = updates[i];
                var input = project.Documents.Single(d => d.Name == update.Item1);
                var model = service.ParseEntitiesAsync(input, CancellationToken.None).GetAwaiter().GetResult();
                model.EntityDefinitions = model.Entities.Select(e => Metadata(e.LogicalName)).ToArray();
                var corrected = Render(model, args[1], "Entity.sbncs", Namespace(project), input.Name);
                if (corrected == update.Item2) continue;
                updates[i] = Tuple.Create(update.Item1, corrected);
                project = project.GetDocument(stagedEntityIds[update.Item1]).WithText(SourceText.From(corrected)).Project;
                corrections++;
            }
            if (corrections != 0)
            {
                stagedCompilation = project.GetCompilationAsync().GetAwaiter().GetResult();
                ValidateEntityAttributes(stagedCompilation);
            }
            var updatedAt = stopwatch.Elapsed.TotalMilliseconds;
            foreach (var input in InputDocuments(project)) ValidateRelevantProperties(input);
            var staged = Inspect(project, service, args[1]);
            var doneAt = stopwatch.Elapsed.TotalMilliseconds;
            var pluginUpdates = new List<Tuple<string, string>>();
            foreach (var input in InputDocuments(project))
            {
                var model = service.ParsePluginsAsync(input, CancellationToken.None).GetAwaiter().GetResult();
                if (model == null || !model.PluginTypes.Any()) continue;
                AddPluginMetadata(model);
                var code = Render(model, args[1], "Plugin.sbncs", Namespace(project), input.Name);
                if (!code.Contains("partial class")) throw new InvalidOperationException("Plugin renderer failed for " + input.Name + ": " + code);
                pluginUpdates.Add(Tuple.Create(input.Name, code));
            }
            var pluginsRenderedAt = stopwatch.Elapsed.TotalMilliseconds;
            foreach (var update in pluginUpdates)
                project = project.AddDocument(update.Item1 + ".G1.generated.cs", SourceText.From(update.Item2)).Project;
            var finalCompilation = project.GetCompilationAsync().GetAwaiter().GetResult();
            var finalAt = stopwatch.Elapsed.TotalMilliseconds;
            var final = Inspect(project, service, args[1]);
            bool emitSuccess;
            string[] emitErrors;
            long emittedBytes;
            using (var stream = new MemoryStream())
            {
                var emit = finalCompilation.Emit(stream);
                emitSuccess = emit.Success;
                emitErrors = emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString()).ToArray();
                emittedBytes = stream.Length;
            }
            var outputDirectory = Path.ChangeExtension(args[2], null) + "-outputs";
            Directory.CreateDirectory(outputDirectory);
            foreach (var update in updates.Concat(pluginUpdates))
                File.WriteAllText(Path.Combine(outputDirectory, update.Item1 + ".generated.txt"), update.Item2, new UTF8Encoding(false));
            WriteAdditionalGoldens(outputDirectory, args[1], Namespace(project));
            var sharedCoordination = VerifySharedChoices(project, service, args[1], stagedEntityIds, args[2]);
            var additionalTrees = new[] { "GlobalChoices", "FetchXml", "Sql" }.Select(name =>
                CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(outputDirectory, name + ".generated.txt")),
                    (CSharpParseOptions)project.ParseOptions, name + ".generated.cs")).ToArray();
            var additionalCompiles = new List<object>();
            foreach (var nullableMode in new[] { NullableContextOptions.Enable, NullableContextOptions.Disable })
            {
                var combined = ((CSharpCompilation)finalCompilation).AddSyntaxTrees(additionalTrees)
                    .WithOptions(((CSharpCompilationOptions)finalCompilation.Options).WithNullableContextOptions(nullableMode));
                using (var stream = new MemoryStream())
                {
                    var emit = combined.Emit(stream);
                    var errors = emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString()).ToArray();
                    if (!emit.Success) throw new InvalidOperationException("Additional output compile failed (" + nullableMode + "): " + string.Join("; ", errors));
                    additionalCompiles.Add(new { nullable = nullableMode.ToString(), emittedBytes = stream.Length });
                }
            }
            var beforeReuseRequests = Sender.Requests.Count;
            var beforeReuseLookups = metadataLookups;
            var beforeReuseRenders = renders;
            var reuseTimer = Stopwatch.StartNew();
            ValidateEntityAttributes(finalCompilation);
            foreach (var input in InputDocuments(project))
            {
                ValidateRelevantProperties(input);
                service.ParseEntitiesAsync(input, CancellationToken.None).GetAwaiter().GetResult();
                service.ParsePluginsAsync(input, CancellationToken.None).GetAwaiter().GetResult();
            }
            reuseTimer.Stop();
            var trustedReuse = new
            {
                metadataRequests = Sender.Requests.Count - beforeReuseRequests,
                metadataLookups = metadataLookups - beforeReuseLookups,
                renders = renders - beforeReuseRenders,
                milliseconds = reuseTimer.Elapsed.TotalMilliseconds
            };
            var result = new
            {
                initial,
                staged,
                final,
                entityOutputs = updates.Select(u => new { input = u.Item1, chars = u.Item2.Length, attachmentBase = FindBase(u.Item2, "Attachment"), accountBase = FindBase(u.Item2, "Account") }),
                pluginOutputs = pluginUpdates.Select(u => new { input = u.Item1, chars = u.Item2.Length }),
                entityCorrections = corrections,
                metadataRequests = Sender.Requests.ToArray(),
                sharedCoordination,
                additionalCompiles,
                trustedReuse,
                timingMs = new { initial = beforeStage, entityParseAndRender = renderedAt - beforeStage, compilationUpdate = firstUpdateAt - renderedAt, entityCorrection = updatedAt - firstUpdateAt, stagedInspection = doneAt - updatedAt, pluginParseAndRender = pluginsRenderedAt - doneAt, pluginCompilationUpdate = finalAt - pluginsRenderedAt },
                stagedErrors = stagedCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)
                    .GroupBy(d => d.Id).Select(g => new { id = g.Key, count = g.Count(), example = g.First().GetMessage() }).ToArray(),
                emitSuccess,
                emitErrors,
                emittedBytes,
                finalErrors = finalCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)
                    .Select(d => d.ToString()).ToArray()
            };
            File.WriteAllText(args[2], JsonConvert.SerializeObject(result, Formatting.Indented));
        }
        return 0;
    }

    private static Document[] InputDocuments(Project project)
    {
        return project.Documents.Where(d => d.FilePath != null &&
            !d.Name.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) &&
            !d.Name.EndsWith(".generated.cs", StringComparison.OrdinalIgnoreCase) && !IsOwned(d)).ToArray();
    }

    private static string DependencyNames(Dependency dependency)
    {
        return dependency.FullTypeName + (dependency.Dependencies.Count == 0 ? "" :
            "(" + string.Join(",", dependency.Dependencies.Select(DependencyNames)) + ")");
    }

    private static int RunBench(Project project, CSharpXrmMetaDataService service, string templates, string output)
    {
        var allocMethod = typeof(GC).GetMethod("GetAllocatedBytesForCurrentThread", Type.EmptyTypes);
        var allocated = allocMethod == null ? null : (Func<long>)Delegate.CreateDelegate(typeof(Func<long>), allocMethod);
        var singleName = project.Name == "ClassicPluginsCS13" ? "ContactGreetingPlugin.cs" : "Plugin1.cs";
        var inputs = InputDocuments(project);
        var plugin = inputs.Single(d => d.Name == singleName);
        var api = inputs.Single(d => d.Name == "G1Api.cs");
        var entity = inputs.Single(d => d.Name == "Entities.cs");
        var ns = Namespace(project);
        Sender.Requests.Clear();
        MetadataCache.Clear();
        var firstTimer = Stopwatch.StartNew();
        var firstProjectHash = GeneratePlugins(project, service, templates, null);
        firstTimer.Stop();
        var firstRequests = Sender.Requests.ToArray();
        var beforeReuse = Sender.Requests.Count;
        var secondProjectHash = GeneratePlugins(project, service, templates, null);
        var repeatRequests = Sender.Requests.Count - beforeReuse;
        if (firstProjectHash != secondProjectHash || repeatRequests != 0)
            throw new InvalidOperationException("Warm metadata reuse or project output was not stable.");

        var pluginModel = service.ParsePluginsAsync(plugin, CancellationToken.None).GetAwaiter().GetResult();
        AddPluginMetadata(pluginModel);
        var apiModel = service.ParsePluginsAsync(api, CancellationToken.None).GetAwaiter().GetResult();
        var entityModel = service.ParseEntitiesAsync(entity, CancellationToken.None).GetAwaiter().GetResult();
        entityModel.EntityDefinitions = entityModel.Entities.Select(e => Metadata(e.LogicalName)).ToArray();
        var choiceModel = new PluginAssemblyConfig { GlobalOptionSetDefinitions = new[] { GlobalChoice("shared_status", "Shared Status") } };
        var fetchModel = FetchXmlCodeGenerator.CreateTemplateModelAsync(Microsoft.Language.Xml.Parser.ParseText(
            "<!-- fx.return_mode: single --><fetch><entity name='account'><filter><condition attribute='name' operator='eq' value='{{company:Contoso}}'/></filter></entity></fetch>")).GetAwaiter().GetResult();
        var fetchGenerator = new TemplatedCodeGenerator(null)
        {
            Config = new XrmCodeGenConfig { DefaultNamespace = ns, InputFileName = "Accounts", TemplateFilePath = Path.Combine(templates, "FetchXml.sbncs") }
        };
        var sqlModel = DataverseSqlCompiler.Compile("SELECT TOP (1) name FROM account");
        var families = new Dictionary<string, object>
        {
            ["plugin"] = Bench(() => Render(pluginModel, templates, "Plugin.sbncs", ns, plugin.Name), 100, allocated),
            ["customApiPlugin"] = Bench(() => Render(apiModel, templates, "Plugin.sbncs", ns, api.Name), 100, allocated),
            ["entity"] = Bench(() => Render(entityModel, templates, "Entity.sbncs", ns, entity.Name), 100, allocated),
            ["globalChoices"] = Bench(() => Render(choiceModel, templates, "GlobalOptionSets.sbncs", ns + ".OptionSets", "Shared"), 100, allocated),
            ["fetchXml"] = Bench(() => fetchGenerator.GenerateCode(fetchModel), 100, allocated),
            ["sql"] = Bench(() => SqlCodeGenerator.Render(sqlModel, "Accounts", ns), 100, allocated)
        };
        var trustedOutput = GeneratePlugins(project, service, templates, singleName);
        var beforeStageRequests = Sender.Requests.Count;
        var stageTimer = Stopwatch.StartNew();
        var stagedOutput = StageAndGeneratePlugin(project, service, templates, singleName);
        stageTimer.Stop();
        if (stagedOutput != trustedOutput) throw new InvalidOperationException("Staged plugin output differs from trusted output.");
        var firstStageRequests = Sender.Requests.Skip(beforeStageRequests).ToArray();
        var beforeOperations = Sender.Requests.Count;
        var operations = new Dictionary<string, object>
        {
            ["singlePlugin"] = Bench(() => GeneratePlugins(project, service, templates, singleName), 30, allocated),
            ["projectPlugins"] = Bench(() => GeneratePlugins(project, service, templates, null), 30, allocated),
            ["projectEntitiesAndPlugins"] = Bench(() => GenerateEntitiesAndPlugins(project, service, templates), 30, allocated),
            ["trustedPlugin"] = Bench(() => GeneratePlugins(project, service, templates, singleName), 30, allocated),
            ["stagedPlugin"] = Bench(() => StageAndGeneratePlugin(project, service, templates, singleName), 30, allocated),
            ["unchangedScan"] = Bench(() => ScanUnchanged(project, service), 30, allocated)
        };
        var result = new
        {
            project = project.Name, firstProjectMs = firstTimer.Elapsed.TotalMilliseconds, firstRequests,
            firstStageMs = stageTimer.Elapsed.TotalMilliseconds, firstStageRequests,
            repeatedProjectRequests = repeatRequests,
            measuredOperationRequests = Sender.Requests.Count - beforeOperations,
            allocationSource = allocated == null ? "unavailable" : "current-thread",
            families, operations
        };
        File.WriteAllText(output, JsonConvert.SerializeObject(result, Formatting.Indented));
        return 0;
    }

    private static object Bench(Func<string> action, int count, Func<long> allocated)
    {
        var samples = new List<object>();
        string expected = null;
        for (var i = 0; i < count + 5; i++)
        {
            var before = allocated == null ? 0 : allocated();
            var timer = Stopwatch.StartNew();
            var actual = action();
            timer.Stop();
            var bytes = allocated == null ? -1 : allocated() - before;
            if (expected == null) expected = actual;
            else if (!string.Equals(expected, actual, StringComparison.Ordinal))
                throw new InvalidOperationException("Benchmark output changed between iterations.");
            if (i >= 5) samples.Add(new { ms = timer.Elapsed.TotalMilliseconds, allocatedBytes = bytes });
        }
        return new { samples, resultHash = Hash(expected) };
    }

    private static string GeneratePlugins(Project project, CSharpXrmMetaDataService service, string templates, string only)
    {
        var outputs = new List<string>();
        foreach (var input in InputDocuments(project))
        {
            if (only != null && input.Name != only) continue;
            ValidateRelevantProperties(input);
            var model = service.ParsePluginsAsync(input, CancellationToken.None).GetAwaiter().GetResult();
            if (model == null || !model.PluginTypes.Any()) continue;
            AddPluginMetadata(model);
            outputs.Add(input.Name + "\n" + Render(model, templates, "Plugin.sbncs", Namespace(project), input.Name));
        }
        if (outputs.Count == 0) throw new InvalidOperationException("No plugin outputs.");
        return string.Join("\n", outputs);
    }

    private static int RunProjectOnceBench(Project project, CSharpXrmMetaDataService service, string templates, string output)
    {
        var allocMethod = typeof(GC).GetMethod("GetAllocatedBytesForCurrentThread", Type.EmptyTypes);
        var allocated = allocMethod == null ? null : (Func<long>)Delegate.CreateDelegate(typeof(Func<long>), allocMethod);
        var baseline = GeneratePlugins(project, service, templates, null);
        var once = GeneratePluginsOnce(project, service, templates);
        if (baseline != once) throw new InvalidOperationException("Parse-once outputs differ from per-document parsing.");
        var before = Sender.Requests.Count;
        var result = new
        {
            project = project.Name,
            repeatedParse = Bench(() => GeneratePlugins(project, service, templates, null), 30, allocated),
            projectParseOnce = Bench(() => GeneratePluginsOnce(project, service, templates), 30, allocated),
            requests = Sender.Requests.Count - before
        };
        File.WriteAllText(output, JsonConvert.SerializeObject(result, Formatting.Indented));
        return 0;
    }

    private static string GeneratePluginsOnce(Project project, CSharpXrmMetaDataService service, string templates)
    {
        var model = service.ParseProjectPluginsAsync(project, CancellationToken.None).GetAwaiter().GetResult();
        if (model == null) throw new InvalidOperationException("No project plugin model.");
        var all = model.PluginTypes.ToArray();
        var compilation = project.GetCompilationAsync().GetAwaiter().GetResult();
        var inputs = InputDocuments(project);
        var ownership = new Dictionary<DocumentId, List<PluginTypeConfig>>();
        foreach (var plugin in all)
        {
            var symbol = compilation.GetTypeByMetadataName(plugin.TypeName) ??
                throw new InvalidOperationException("Cannot resolve project plugin " + plugin.TypeName);
            var owner = inputs.FirstOrDefault(d => symbol.DeclaringSyntaxReferences.Any(r =>
                r.SyntaxTree == d.GetSyntaxTreeAsync().GetAwaiter().GetResult()));
            if (owner == null) throw new InvalidOperationException("Cannot identify plugin input " + plugin.TypeName);
            if (!ownership.TryGetValue(owner.Id, out var types)) ownership.Add(owner.Id, types = new List<PluginTypeConfig>());
            types.Add(plugin);
        }
        var clone = typeof(object).GetMethod("MemberwiseClone", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        var outputs = new List<string>();
        foreach (var input in inputs)
        {
            ValidateRelevantProperties(input);
            if (!ownership.TryGetValue(input.Id, out var selected)) continue;
            var current = (PluginAssemblyConfig)clone.Invoke(model, null);
            current.PluginTypes = selected;
            current.OtherPluginTypes = all.Where(p => !selected.Any(s => s.TypeName == p.TypeName))
                .Select(p => new PluginTypeConfig { TypeName = p.TypeName }).ToList();
            AddPluginMetadata(current);
            outputs.Add(input.Name + "\n" + Render(current, templates, "Plugin.sbncs", Namespace(project), input.Name));
        }
        return string.Join("\n", outputs);
    }

    private static string StageAndGeneratePlugin(Project project, CSharpXrmMetaDataService service, string templates, string only)
    {
        var updates = new List<Tuple<string, string>>();
        foreach (var input in InputDocuments(project))
        {
            var model = service.ParseEntitiesAsync(input, CancellationToken.None).GetAwaiter().GetResult();
            if (model == null || !model.Entities.Any()) continue;
            model.EntityDefinitions = model.Entities.Select(e => Metadata(e.LogicalName)).ToArray();
            updates.Add(Tuple.Create(input.Name, Render(model, templates, "Entity.sbncs", Namespace(project), input.Name)));
        }
        foreach (var document in project.Documents.Where(IsOwned).ToArray()) project = project.RemoveDocument(document.Id);
        var ids = new Dictionary<string, DocumentId>();
        foreach (var update in updates)
        {
            var added = project.AddDocument(update.Item1 + ".G1.generated.cs", SourceText.From(update.Item2));
            ids.Add(update.Item1, added.Id);
            project = added.Project;
        }
        var compilation = project.GetCompilationAsync().GetAwaiter().GetResult();
        ValidateEntityAttributes(compilation);
        foreach (var update in updates)
        {
            var model = service.ParseEntitiesAsync(project.Documents.Single(d => d.Name == update.Item1), CancellationToken.None).GetAwaiter().GetResult();
            model.EntityDefinitions = model.Entities.Select(e => Metadata(e.LogicalName)).ToArray();
            var corrected = Render(model, templates, "Entity.sbncs", Namespace(project), update.Item1);
            if (corrected != update.Item2)
                project = project.GetDocument(ids[update.Item1]).WithText(SourceText.From(corrected)).Project;
        }
        return GeneratePlugins(project, service, templates, only);
    }

    private static string GenerateEntitiesAndPlugins(Project project, CSharpXrmMetaDataService service, string templates)
    {
        var outputs = new List<string>();
        foreach (var input in InputDocuments(project))
        {
            var model = service.ParseEntitiesAsync(input, CancellationToken.None).GetAwaiter().GetResult();
            if (model == null || !model.Entities.Any()) continue;
            model.EntityDefinitions = model.Entities.Select(e => Metadata(e.LogicalName)).ToArray();
            outputs.Add(input.Name + "\n" + Render(model, templates, "Entity.sbncs", Namespace(project), input.Name));
        }
        outputs.Add(GeneratePlugins(project, service, templates, null));
        return string.Join("\n", outputs);
    }

    private static string ScanUnchanged(Project project, CSharpXrmMetaDataService service)
    {
        foreach (var input in InputDocuments(project))
        {
            ValidateRelevantProperties(input);
            service.ParseEntitiesAsync(input, CancellationToken.None).GetAwaiter().GetResult();
            service.ParsePluginsAsync(input, CancellationToken.None).GetAwaiter().GetResult();
        }
        return project.Name;
    }

    private static void WriteAdditionalGoldens(string outputDirectory, string templates, string ns)
    {
        var choices = new PluginAssemblyConfig
        {
            GlobalOptionSetDefinitions = new[] { new OptionSetMetadata
            {
                Name = "shared_status", IsGlobal = true, DisplayName = Label("Shared Status"),
                Description = Label("Shared status"), IsCustomizable = new ManagedBooleanProperty(true),
                ExternalTypeName = string.Empty, IntroducedVersion = string.Empty,
                Options = new[] { new OptionMetadata(Label("Open"), 1), new OptionMetadata(Label("Closed"), 2) }
            } }
        };
        var shared = Render(choices, templates, "GlobalOptionSets.sbncs", ns + ".OptionSets", "Shared");
        var fetchModel = FetchXmlCodeGenerator.CreateTemplateModelAsync(
            Microsoft.Language.Xml.Parser.ParseText("<!-- fx.return_mode: single --><fetch><entity name='account'><filter><condition attribute='name' operator='eq' value='{{company:Contoso}}'/></filter></entity></fetch>"))
            .GetAwaiter().GetResult();
        var generator = new TemplatedCodeGenerator(null)
        {
            Config = new XrmCodeGenConfig { DefaultNamespace = ns, InputFileName = "Accounts", TemplateFilePath = Path.Combine(templates, "FetchXml.sbncs") }
        };
        var fetch = generator.GenerateCode(fetchModel);
        var sql = SqlCodeGenerator.Render(DataverseSqlCompiler.Compile("SELECT TOP (1) name FROM account"), "Accounts", ns);
        if (!shared.Contains("enum SharedStatus") || !shared.Contains("Open = 1") ||
            !fetch.Contains("QueryAccounts") || !fetch.Contains("company") ||
            !sql.Contains("QueryAccounts") || !sql.Contains("account"))
            throw new InvalidOperationException("An additional generator did not produce the expected fixture.");
        File.WriteAllText(Path.Combine(outputDirectory, "GlobalChoices.generated.txt"), shared, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(outputDirectory, "FetchXml.generated.txt"), fetch, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(outputDirectory, "Sql.generated.txt"), sql, new UTF8Encoding(false));
    }

    private static object VerifySharedChoices(Project project, CSharpXrmMetaDataService service, string templates,
        Dictionary<string, DocumentId> entityIds, string resultPath)
    {
        var shared = GlobalChoice("shared_status", "Shared Status");
        var duplicate = GlobalChoice("shared_status", "Shared Status");
        var accountOnly = GlobalChoice("account_status", "Account Status");
        var leadOnly = GlobalChoice("lead_status", "Lead Status");
        var account = Metadata("account");
        var lead = Metadata("lead");
        account.Attributes = account.Attributes.Concat(new[] { GlobalAttribute("SharedStatus", shared), GlobalAttribute("AccountStatus", accountOnly) }).ToArray();
        lead.Attributes = lead.Attributes.Concat(new[] { GlobalAttribute("SharedStatus", duplicate), GlobalAttribute("LeadStatus", leadOnly) }).ToArray();

        var models = new List<PluginAssemblyConfig>();
        foreach (var name in entityIds.Keys.OrderBy(n => n, StringComparer.Ordinal))
        {
            var model = service.ParseEntitiesAsync(project.Documents.Single(d => d.Name == name), CancellationToken.None).GetAwaiter().GetResult();
            model.EntityDefinitions = model.Entities.Select(e => Metadata(e.LogicalName)).ToArray();
            model.GlobalOptionSetCodeGen.Mode = (XrmTools.Meta.Attributes.GlobalOptionSetGenerationMode)1;
            models.Add(model);
        }
        var all = models.SelectMany(m => m.EntityDefinitions).SelectMany(e => e.Attributes)
            .OfType<PicklistAttributeMetadata>().Select(a => a.OptionSet).Where(o => o != null && o.IsGlobal == true).ToArray();
        var coordinated = CoordinateChoices(all);
        var reverse = CoordinateChoices(all.AsEnumerable().Reverse());
        var ns = Namespace(project);
        var choices = Render(new PluginAssemblyConfig { GlobalOptionSetDefinitions = coordinated }, templates, "GlobalOptionSets.sbncs", ns + ".OptionSets", "Shared");
        var reversed = Render(new PluginAssemblyConfig { GlobalOptionSetDefinitions = reverse }, templates, "GlobalOptionSets.sbncs", ns + ".OptionSets", "Shared");
        if (choices != reversed || coordinated.Count != 3 || choices.Split(new[] { "enum SharedStatus" }, StringSplitOptions.None).Length != 2)
            throw new InvalidOperationException("Shared choices were not deduplicated and ordered deterministically.");
        var remaining = CoordinateChoices(lead.Attributes.OfType<PicklistAttributeMetadata>().Select(a => a.OptionSet));
        if (remaining.Count != 2 || remaining.Any(o => o.Name == "account_status") || !remaining.Any(o => o.Name == "shared_status"))
            throw new InvalidOperationException("Shared choices after contributor removal are incorrect.");
        ExpectChoiceConflict(all.Concat(new[] { GlobalChoice("shared_status", "Changed Status") }));
        ExpectChoiceConflict(all.Concat(new[] { GlobalChoice("other_status", "Shared Status") }));

        foreach (var id in entityIds.Values) project = project.RemoveDocument(id);
        for (var i = 0; i < models.Count; i++)
            project = project.AddDocument("coordinated-" + i + ".cs",
                SourceText.From(Render(models[i], templates, "Entity.sbncs", ns, "Entities"))).Project;
        project = project.AddDocument("SharedChoices.cs", SourceText.From(choices)).Project;
        var compilation = project.GetCompilationAsync().GetAwaiter().GetResult();
        using (var stream = new MemoryStream())
        {
            var emit = compilation.Emit(stream);
            if (!emit.Success) throw new InvalidOperationException("Coordinated choice compilation failed: " +
                string.Join("; ", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        }
        File.WriteAllText(Path.ChangeExtension(resultPath, ".coordinated.cs"), choices, new UTF8Encoding(false));
        return new { inputs = models.Count, gathered = all.Length, unique = coordinated.Count, remaining = remaining.Count, deterministic = true, conflictChecks = 2 };
    }

    private static List<OptionSetMetadata> CoordinateChoices(IEnumerable<OptionSetMetadata> choices)
    {
        var result = new List<OptionSetMetadata>();
        var identifiers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in choices.GroupBy(o => o.Name, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var first = group.First();
            if (group.Any(o => JsonConvert.SerializeObject(o) != JsonConvert.SerializeObject(first)))
                throw new InvalidOperationException("Conflicting metadata for global choice " + group.Key);
            var identifier = ScribanExtensions.Tokenize(first.DisplayName.LocalizedLabels.Single(l => l.LanguageCode == 1033).Label);
            if (!identifiers.Add(identifier)) throw new InvalidOperationException("Conflicting global choice identifier " + identifier);
            result.Add(first);
        }
        return result;
    }

    private static void ExpectChoiceConflict(IEnumerable<OptionSetMetadata> choices)
    {
        try { CoordinateChoices(choices); }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("Conflicting", StringComparison.Ordinal)) { return; }
        throw new InvalidOperationException("Expected a shared choice conflict.");
    }

    private static OptionSetMetadata GlobalChoice(string name, string label)
    {
        return new OptionSetMetadata
        {
            Name = name, IsGlobal = true, DisplayName = Label(label), Description = Label(label),
            IsCustomizable = new ManagedBooleanProperty(true), ExternalTypeName = string.Empty, IntroducedVersion = string.Empty,
            OptionSetType = OptionSetType.Picklist,
            Options = new[] { new OptionMetadata(Label("Open"), 1), new OptionMetadata(Label("Closed"), 2) }
        };
    }

    private static PicklistAttributeMetadata GlobalAttribute(string name, OptionSetMetadata choice)
    {
        return new PicklistAttributeMetadata(name)
        {
            SchemaName = name, LogicalName = name.ToLowerInvariant(), IsValidForRead = true,
            IsValidForCreate = true, IsValidForUpdate = true,
            RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None), OptionSet = choice
        };
    }

    private static bool IsOwned(Document document)
    {
        return document.GetTextAsync().GetAwaiter().GetResult().ToString().StartsWith(OwnedMarker, StringComparison.Ordinal);
    }

    private static bool HasErrorType(ITypeSymbol type)
    {
        if (type == null || type.TypeKind == TypeKind.Error) return true;
        if (type is IArrayTypeSymbol array) return HasErrorType(array.ElementType);
        if (type is IPointerTypeSymbol pointer) return HasErrorType(pointer.PointedAtType);
        if (type is INamedTypeSymbol named)
            return (named.ContainingType != null && HasErrorType(named.ContainingType)) || named.TypeArguments.Any(HasErrorType);
        return false;
    }

    private static void ValidateRelevantProperties(Document document)
    {
        var root = document.GetSyntaxRootAsync().GetAwaiter().GetResult();
        var semantic = document.GetSemanticModelAsync().GetAwaiter().GetResult();
        foreach (var property in root.DescendantNodes().OfType<PropertyDeclarationSyntax>())
        {
            var symbol = semantic.GetDeclaredSymbol(property);
            if (symbol == null) throw new InvalidOperationException("Cannot resolve property in " + document.Name);
            var attributes = symbol.GetAttributes().Select(a => a.AttributeClass?.ToDisplayString());
            var ownerAttributes = symbol.ContainingType.GetAttributes().Select(a => a.AttributeClass?.ToDisplayString());
            var relevant = attributes.Contains("XrmTools.Meta.Attributes.DependencyAttribute") ||
                ownerAttributes.Contains("XrmTools.Meta.Attributes.CustomApiRequestAttribute") ||
                ownerAttributes.Contains("XrmTools.Meta.Attributes.CustomApiResponseAttribute");
            if (relevant && HasErrorType(symbol.Type))
                throw new InvalidOperationException("Unresolved generation-relevant property " + symbol.ToDisplayString() +
                    " in " + document.Name + "; fix the declaration or use a shared [Entity] declaration for generated entity dependencies.");
            if (attributes.Contains("XrmTools.Meta.Attributes.DependencyAttribute") &&
                symbol.Type is INamedTypeSymbol dependency && dependency.ContainingType != null)
                throw new InvalidOperationException("Unsupported nested dependency " + symbol.ToDisplayString() +
                    "; use a top-level service or shared [Entity] type instead.");
        }
    }

    private static void ValidateDirectDependencyCycles(Project project)
    {
        foreach (var document in InputDocuments(project))
        {
            var root = document.GetSyntaxRootAsync().GetAwaiter().GetResult();
            var semantic = document.GetSemanticModelAsync().GetAwaiter().GetResult();
            foreach (var declaration in root.DescendantNodes().OfType<PropertyDeclarationSyntax>())
            {
                var property = semantic.GetDeclaredSymbol(declaration);
                if (property == null || !property.GetAttributes().Any(a =>
                    a.AttributeClass?.ToDisplayString() == "XrmTools.Meta.Attributes.DependencyAttribute")) continue;
                var owner = property.ContainingType;
                var hasProvider = false;
                for (var current = owner; current != null; current = current.BaseType)
                    hasProvider |= current.GetMembers().OfType<IPropertySymbol>().Any(p => p.GetAttributes().Any(a =>
                        a.AttributeClass?.ToDisplayString() == "XrmTools.Meta.Attributes.DependencyProviderAttribute"));
                if (hasProvider) continue;
                var path = new List<INamedTypeSymbol>();
                if (FindDirectConstructorCycle(property.Type as INamedTypeSymbol, path))
                    throw new InvalidOperationException("Circular concrete constructor dependency at " + property.ToDisplayString() +
                        ": " + string.Join(" -> ", path.Select(t => t.ToDisplayString())) +
                        "; remove the cycle or supply a dependency provider.");
            }
        }
    }

    private static bool FindDirectConstructorCycle(INamedTypeSymbol type, List<INamedTypeSymbol> path)
    {
        if (type == null || type.TypeKind != TypeKind.Class || type.ContainingType != null ||
            !type.Locations.Any(l => l.IsInSource)) return false;
        if (path.Any(t => SymbolEqualityComparer.Default.Equals(t, type))) { path.Add(type); return true; }
        path.Add(type);
        var constructors = type.InstanceConstructors.Where(c => c.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Public).ToArray();
        var constructor = constructors.FirstOrDefault(c => c.GetAttributes().Any(a =>
            a.AttributeClass?.ToDisplayString() == "XrmTools.Meta.Attributes.DependencyConstructorAttribute")) ?? constructors.FirstOrDefault();
        if (constructor != null)
            foreach (var parameter in constructor.Parameters)
                if (FindDirectConstructorCycle(parameter.Type as INamedTypeSymbol, path)) return true;
        path.RemoveAt(path.Count - 1);
        return false;
    }

    private static void ValidateUnsupportedPluginDependencies(Project project)
    {
        foreach (var document in InputDocuments(project))
        {
            var root = document.GetSyntaxRootAsync().GetAwaiter().GetResult();
            var semantic = document.GetSemanticModelAsync().GetAwaiter().GetResult();
            foreach (var declaration in root.DescendantNodes().OfType<PropertyDeclarationSyntax>())
            {
                var property = semantic.GetDeclaredSymbol(declaration);
                if (property == null || !property.GetAttributes().Any(a =>
                    a.AttributeClass?.ToDisplayString() == "XrmTools.Meta.Attributes.DependencyAttribute")) continue;
                var type = property.Type as INamedTypeSymbol;
                if (type?.ContainingType == null || !type.ContainingType.GetAttributes().Any(a =>
                    a.AttributeClass?.ToDisplayString() == "XrmTools.Meta.Attributes.PluginAttribute")) continue;
                if (type.DeclaringSyntaxReferences.Any(r =>
                    r.SyntaxTree.GetText().ToString().StartsWith(OwnedMarker, StringComparison.Ordinal)))
                    throw new InvalidOperationException("Unsupported plugin-generated nested dependency " + property.ToDisplayString() +
                        "; use a shared [Entity] declaration instead.");
            }
        }
    }

    private static void ValidateEntityAttributes(Compilation compilation)
    {
        foreach (var attribute in compilation.Assembly.GetAttributes().Where(a =>
            a.AttributeClass?.ToDisplayString() == "XrmTools.Meta.Attributes.EntityAttribute"))
        {
            foreach (var value in attribute.ConstructorArguments.Concat(attribute.NamedArguments.Select(a => a.Value)))
                if (HasErrorConstant(value))
                    throw new InvalidOperationException("Unresolved entity attribute type; generate its producer or fix the declaration before publishing.");
        }
    }

    private static bool HasErrorConstant(TypedConstant value)
    {
        if (value.Kind == TypedConstantKind.Error) return true;
        if (value.Kind == TypedConstantKind.Array) return !value.IsNull && value.Values.Any(HasErrorConstant);
        return value.Kind == TypedConstantKind.Type && value.Value is ITypeSymbol type && HasErrorType(type);
    }

    private static object Inspect(Project project, CSharpXrmMetaDataService service, string templates)
    {
        var compilation = project.GetCompilationAsync().GetAwaiter().GetResult();
        var apiDocument = project.Documents.Single(d => d.Name == "G1Api.cs");
        var model = service.ParsePluginsAsync(apiDocument, CancellationToken.None).GetAwaiter().GetResult();
        var plugin = model.PluginTypes.Single(p => p.TypeName.EndsWith(".G1Api", StringComparison.Ordinal));
        var api = plugin.CustomApi;
        var type = compilation.GetTypeByMetadataName(plugin.TypeName);
        var source = CustomApiSourceReader.Enrich(api, api, type, compilation, CancellationToken.None);
        var code = Render(model, templates, "Plugin.sbncs", Namespace(project), "G1Api.cs");
        if (!code.Contains("partial class G1Api")) throw new InvalidOperationException("Plugin renderer did not generate a class: " + code);
        var representativeName = project.Name == "ClassicPluginsCS13" ? "ContactGreetingPlugin.cs" : "Plugin1.cs";
        var representativeDoc = project.Documents.Single(d => d.Name == representativeName);
        ValidateRelevantProperties(representativeDoc);
        var representative = service.ParsePluginsAsync(representativeDoc, CancellationToken.None).GetAwaiter().GetResult();
        AddPluginMetadata(representative);
        var representativeCode = Render(representative, templates, "Plugin.sbncs", Namespace(project), representativeName);
        if (!representativeCode.Contains("partial class")) throw new InvalidOperationException("Representative plugin rendering failed: " + representativeCode);
        var entityValues = new List<object>();
        foreach (var input in project.Documents.Where(d => d.Name == "Entities.cs" || d.Name == "Entities2.cs"))
        {
            var entityModel = service.ParseEntitiesAsync(input, CancellationToken.None).GetAwaiter().GetResult();
            entityValues.AddRange(entityModel.Entities.Select(e => new { input = input.Name, logicalName = e.LogicalName, baseType = e.BaseType }));
        }
        return new
        {
            errors = compilation.GetDiagnostics().Count(d => d.Severity == DiagnosticSeverity.Error),
            entityValues,
            request = api.RequestParameters.Select(p => new { p.Name, type = p.Type.ToString(), p.TypeName, p.FullTypeName }).ToArray(),
            response = api.ResponseProperties.Select(p => new { p.Name, type = p.Type.ToString(), p.TypeName, p.FullTypeName }).ToArray(),
            dependencies = plugin.DependencyGraph.Dependencies.Select(d => new { d.PropertyName, d.FullTypeName, d.ResolvedFullTypeName }).ToArray(),
            choiceSchema = source.Inputs.ContainsKey("Choice") ? source.Inputs["Choice"].ToString(Formatting.None) : null,
            sourceDiagnostics = source.Diagnostics,
            representativePluginHash = Hash(representativeCode),
            representativePluginDependencies = representative.PluginTypes.SelectMany(p => p.DependencyGraph.Dependencies)
                .Select(d => d.FullTypeName + ":" + d.ResolvedFullTypeName).ToArray(),
            representativePluginSteps = representative.PluginTypes.SelectMany(p => p.Steps).Count(),
            representativePluginImages = representative.PluginTypes.SelectMany(p => p.Steps).SelectMany(s => s.Images).Count(),
            renderedEntityBranch = code.Contains("request.EntityInput = new "),
            renderedStringBranch = code.Contains("out " + api.RequestParameters.Single(p => p.Name == "EntityInput").FullTypeName + " entityinput"),
            renderedChoiceAsPicklist = code.Contains("out OptionSetValue choice")
        };
    }

    private static string Render(PluginAssemblyConfig model, string directory, string template, string ns, string input)
    {
        renders++;
        var generator = new TemplatedCodeGenerator(null)
        {
            Config = new XrmCodeGenConfig { DefaultNamespace = ns, TemplateFilePath = Path.Combine(directory, template), InputFileName = input }
        };
        return generator.GenerateCode(model);
    }

    private static void AddPluginMetadata(PluginAssemblyConfig model)
    {
        foreach (var plugin in model.PluginTypes)
        foreach (var step in plugin.Steps)
        {
            if (string.IsNullOrEmpty(step.PrimaryEntityName)) continue;
            step.PrimaryEntityDefinition = Metadata(step.PrimaryEntityName);
            step.Message = Message(step.MessageName);
            foreach (var image in step.Images)
                image.MessagePropertyDefinition = Metadata(step.PrimaryEntityName);
        }
    }

    private static string Hash(string value)
    {
        using (var sha = SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "").ToLowerInvariant();
    }

    private static EntityMetadata Metadata(string name)
    {
        metadataLookups++;
        if (!MetadataCache.TryGetValue(name, out var value))
        {
            using (var repository = new EntityMetadataRepository(Sender, null))
                value = repository.GetAsync(name, CancellationToken.None).GetAwaiter().GetResult();
            MetadataCache.Add(name, value);
        }
        return value;
    }

    private sealed class SyntheticSender : IWebApiService
    {
        public readonly List<string> Requests = new List<string>();
        public Task<HttpResponseMessage> GetAsync(string uri, CancellationToken cancellationToken)
        {
            var match = Regex.Match(uri, @"LogicalName=@p1.*@p1='([^']+)'");
            if (!match.Success) throw new InvalidOperationException("Unexpected metadata request: " + uri);
            var name = match.Groups[1].Value;
            Requests.Add(name);
            var metadata = CreateMetadata(name);
            var body = JObject.FromObject(metadata);
            var attributes = (JArray)body["Attributes"];
            for (var i = 0; i < metadata.Attributes.Length; i++)
                if (metadata.Attributes[i] is PicklistAttributeMetadata)
                    ((JObject)attributes[i])["@odata.type"] = "#PicklistAttributeMetadata";
            var json = new JObject { ["EntityMetadata"] = body }.ToString(Formatting.None);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => throw new InvalidOperationException("Unexpected request.");
        public Task<ODataQueryResponse<T>> QueryAsync<T>(string query, CancellationToken cancellationToken = default(CancellationToken)) => throw new InvalidOperationException("Unexpected query.");
        public Task<T> SendAsync<T>(WebApiRequest<T> request, bool noThrow = false, CancellationToken cancellationToken = default(CancellationToken)) => throw new InvalidOperationException("Unexpected request.");
        public Task<Uri> GetBaseUrlAsync() => throw new InvalidOperationException("Unexpected base URL request.");
    }

    private static EntityMetadata CreateMetadata(string name)
    {
        var schema = char.ToUpperInvariant(name[0]) + name.Substring(1);
        var option = new OptionSetMetadata
        {
            Name = "category",
            DisplayName = Label("Category"),
            Description = Label("Category"),
            IsCustomizable = new ManagedBooleanProperty(true),
            ExternalTypeName = string.Empty,
            IntroducedVersion = string.Empty,
            IsGlobal = false,
            OptionSetType = OptionSetType.Picklist,
            Options = new[] { new OptionMetadata(Label("PreferredCustomer"), 1), new OptionMetadata(Label("Standard"), 2) }
        };
        var attributes = new List<AttributeMetadata>();
        if (name == "account")
        {
            attributes.Add(new PicklistAttributeMetadata("AccountCategoryCode")
            {
                SchemaName = "AccountCategoryCode", LogicalName = "accountcategorycode",
                IsValidForRead = true, IsValidForCreate = true, IsValidForUpdate = true,
                RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None), OptionSet = option
            });
            attributes.Add(StringAttribute("Name", "name"));
            attributes.Add(StringAttribute("Description", "description"));
            attributes.Add(StringAttribute("AccountNumber", "accountnumber"));
        }
        if (name == "contact")
        {
            attributes.Add(StringAttribute("FirstName", "firstname"));
            attributes.Add(StringAttribute("LastName", "lastname"));
            attributes.Add(StringAttribute("Description", "description"));
        }
        return new EntityMetadata(name, name + "s")
        {
            SchemaName = schema,
            PrimaryIdAttribute = name + "id",
            LogicalCollectionName = name + "s",
            Attributes = attributes.ToArray()
        };
    }

    private static AttributeMetadata StringAttribute(string schema, string logical)
    {
        return new AttributeMetadata
        {
            SchemaName = schema, LogicalName = logical, AttributeType = AttributeTypeCode.String,
            IsValidForRead = true, IsValidForCreate = true, IsValidForUpdate = true,
            RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None)
        };
    }

    private static SdkMessage Message(string name)
    {
        return new SdkMessage
        {
            Name = name,
            Pairs = new List<SdkMessagePair> { new SdkMessagePair { Request = new List<SdkMessageRequest> { new SdkMessageRequest
            {
                Fields = new List<SdkMessageRequestField> { new SdkMessageRequestField { Name = "Target", Parser = "Microsoft.Xrm.Sdk.Entity, Microsoft.Xrm.Sdk", Optional = false } }
            } } } }
        };
    }

    private static Label Label(string value)
    {
        return new Label { LocalizedLabels = new[] { new LocalizedLabel { LanguageCode = 1033, Label = value } } };
    }

    private static string FindBase(string code, string name)
    {
        return code.Split('\n').FirstOrDefault(line => line.Contains("class " + name + " :"))?.Trim();
    }

    private static string Namespace(Project project)
    {
        return project.Name == "ClassicPluginsCS13" ? "XrmGenTest" : "SdkPluginsCS10";
    }
}
