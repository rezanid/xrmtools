namespace XrmTools.CodeGeneration;

using Humanizer;
using Microsoft.Language.Xml;
using Scriban;
using Scriban.Parsing;
using Scriban.Runtime;
using Scriban.Syntax;
using System.Xml;
using XrmTools.FetchXml.CodeGen;
using XrmTools.FetchXml.Model;
using XrmTools.Xrm.Generators;

public sealed class FetchGenerationModel
{
    internal FetchGenerationModel(FetchQuery query) => Query = query;
    internal FetchQuery Query { get; }
}

public sealed record FetchRenderOptions(
    string DefaultNamespace, string InputFileName, string CodegenAttribute);

public static class FetchGeneration
{
    internal static readonly Lazy<ScriptObject> HumanizerFunctions = new(CreateHumanizerFunctions);

    public static async Task<GenerationResult<FetchGenerationModel>> AnalyzeAsync(
        string input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(input))
            return GenerationResult<FetchGenerationModel>.Failure("fetch.invalid", "FetchXML input is empty.");
        try
        {
            using (var reader = XmlReader.Create(new StringReader(input),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
                while (reader.Read()) { }
            var document = Microsoft.Language.Xml.Parser.ParseText(input);
            if (document is null || document.ContainsDiagnostics || document.Root is null ||
                !string.Equals(document.Root.Name, "fetch", StringComparison.OrdinalIgnoreCase))
                return GenerationResult<FetchGenerationModel>.Failure("fetch.invalid", "FetchXML must have a valid <fetch> root.");
            var model = await FetchXmlModelBuilder.CreateAsync(document, cancellationToken).ConfigureAwait(false);
            return GenerationResult<FetchGenerationModel>.Success(new(model));
        }
        catch (Exception error) when (error is FormatException or XmlException)
        {
            return GenerationResult<FetchGenerationModel>.Failure("fetch.invalid", error.Message);
        }
    }

    public static GenerationResult<string> Render(
        FetchGenerationModel model, FetchTemplate template, FetchRenderOptions options)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(options);
        var parsed = Template.Parse(template.Content, template.Path);
        if (parsed.HasErrors)
            return GenerationResult<string>.Failure("template.invalid", string.Join(Environment.NewLine, parsed.Messages));
        var globals = new ScriptObject();
        globals.Import(typeof(ScribanExtensions));
        globals.Import(typeof(UnsupportedFetchTemplateFunctions));
        globals.Add("humanizr", HumanizerFunctions.Value);
        globals.Add("config", new FetchTemplateConfig(options.DefaultNamespace, template.Path, options.InputFileName));
        globals.Add("model", model.Query);
        globals.Add("settings", model.Query.Settings);
        globals.Add("codegen_attribute", options.CodegenAttribute);
        var context = new TemplateContext { LoopLimit = 5000, TemplateLoader = new IncludeLoader(template.Path, template.Includes) };
        context.PushGlobal(globals);
        try
        {
            return GenerationResult<string>.Success(parsed.Render(context));
        }
        catch (Exception error) when (error is ScriptRuntimeException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return GenerationResult<string>.Failure("template.render_failed", error.Message);
        }
    }

    internal static class UnsupportedFetchTemplateFunctions
    {
        private static object Unavailable() =>
            throw new NotSupportedException("This metadata-specific Scriban helper is not available for FetchXML generation.");

        public static object GetAttributeByName(params object?[] args) => Unavailable();
        public static object LocalizedDisplayName(params object?[] args) => Unavailable();
        public static object SafeDisplayName(params object?[] args) => Unavailable();
        public static object FilterEnumAttributes(params object?[] args) => Unavailable();
        public static object FilterGlobalEnumAttributes(params object?[] args) => Unavailable();
        public static object FilterDistinctEnumAttributes(params object?[] args) => Unavailable();
        public static object FilterLocalEnumAttributes(params object?[] args) => Unavailable();
        public static object IsEnumAttribute(params object?[] args) => Unavailable();
        public static object GetLabel(params object?[] args) => Unavailable();
        public static object StepTypeDiscriminator(params object?[] args) => Unavailable();
    }

    private static ScriptObject CreateHumanizerFunctions()
    {
        var assembly = typeof(CasingExtensions).Assembly;
        var result = new ScriptObject();
        foreach (var type in assembly.GetTypes().Where(t => t.Name.EndsWith("Extensions", StringComparison.OrdinalIgnoreCase)))
            result.Import(type);
        return result;
    }

    private sealed record FetchTemplateConfig(string DefaultNamespace, string TemplateFilePath, string InputFileName)
    {
        public object[] Entities => [];
        public object? EntityDefinitions => null;
        public string[] RemovePrefixes => [];
    }

    internal sealed class IncludeLoader(string templatePath, ITemplateContentSource includes) : ITemplateLoader
    {
        public string GetPath(TemplateContext context, SourceSpan callerSpan, string templateName)
        {
            var directory = Path.GetFullPath(Path.GetDirectoryName(templatePath) is { Length: > 0 } path ? path : ".");
            var result = Path.GetFullPath(templateName, directory);
            var relative = Path.GetRelativePath(directory, result);
            if (Path.IsPathRooted(relative) || relative == ".." ||
                relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new ScriptRuntimeException(callerSpan, $"Template include '{templateName}' is outside its template directory.");
            return result;
        }

        public string Load(TemplateContext context, SourceSpan callerSpan, string templatePath) =>
            includes.TryRead(templatePath, out var content)
                ? content : throw new FileNotFoundException("Template include was not found.", templatePath);

        public ValueTask<string?> LoadAsync(TemplateContext context, SourceSpan callerSpan, string templatePath) =>
            ValueTask.FromResult<string?>(Load(context, callerSpan, templatePath));
    }
}
