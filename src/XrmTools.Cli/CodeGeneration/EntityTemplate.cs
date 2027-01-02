namespace XrmTools.CodeGeneration;

public sealed record EntityTemplate(string Path, string Content, ITemplateContentSource Includes);

public static class EntityTemplateResolver
{
    public static GenerationResult<EntityTemplate> Resolve(
        ITemplateContentSource source, string inputPath, string? configuredPath = null,
        string? projectDirectory = null, string? solutionDirectory = null, string? fallbackPath = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        string?[] candidates =
        [
            Path.ChangeExtension(inputPath, ".sbncs"),
            configuredPath,
            projectDirectory is null ? null : Path.Combine(projectDirectory, "CodeGenTemplates", "Entity.sbncs"),
            solutionDirectory is null ? null : Path.Combine(solutionDirectory, "CodeGenTemplates", "Entity.sbncs"),
            fallbackPath
        ];
        return ResolveFrom(source, candidates, "Entity.sbncs", "The bundled entity template is missing.");
    }

    public static GenerationResult<EntityTemplate> ResolveGlobalChoices(
        ITemplateContentSource source, string? configuredPath = null,
        string? projectDirectory = null, string? solutionDirectory = null, string? fallbackPath = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        string?[] candidates =
        [
            configuredPath,
            projectDirectory is null ? null : Path.Combine(projectDirectory, "CodeGenTemplates", "GlobalOptionSets.sbncs"),
            solutionDirectory is null ? null : Path.Combine(solutionDirectory, "CodeGenTemplates", "GlobalOptionSets.sbncs"),
            fallbackPath
        ];
        return ResolveFrom(source, candidates, "GlobalOptionSets.sbncs",
            "The bundled global-choice template is missing.");
    }

    public static GenerationResult<EntityTemplate> ResolvePlugin(
        ITemplateContentSource source, string inputPath, string? configuredPath = null,
        string? projectDirectory = null, string? solutionDirectory = null, string? fallbackPath = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        string?[] candidates =
        [
            Path.ChangeExtension(inputPath, ".sbncs"),
            configuredPath,
            projectDirectory is null ? null : Path.Combine(projectDirectory, "CodeGenTemplates", "Plugin.sbncs"),
            solutionDirectory is null ? null : Path.Combine(solutionDirectory, "CodeGenTemplates", "Plugin.sbncs"),
            fallbackPath
        ];
        return ResolveFrom(source, candidates, "Plugin.sbncs", "The bundled plugin template is missing.");
    }

    private static GenerationResult<EntityTemplate> ResolveFrom(
        ITemplateContentSource source, IEnumerable<string?> candidates, string bundledName, string missingMessage)
    {
        try
        {
            foreach (var candidate in candidates)
                if (!string.IsNullOrWhiteSpace(candidate) && source.TryRead(candidate, out var content))
                    return GenerationResult<EntityTemplate>.Success(new(candidate, content, source));

            var bundled = new BundledEntityTemplates();
            if (!bundled.TryRead(bundledName, out var fallback))
                throw new InvalidOperationException(missingMessage);
            return GenerationResult<EntityTemplate>.Success(new(bundledName, fallback, bundled));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return GenerationResult<EntityTemplate>.Failure("template.read_failed", error.Message);
        }
    }

    private sealed class BundledEntityTemplates : ITemplateContentSource
    {
        public bool TryRead(string path, out string content)
        {
            string resource = "XrmTools.CodeGeneration.Templates." + Path.GetFileName(path);
            using var stream = typeof(EntityTemplateResolver).Assembly.GetManifestResourceStream(resource);
            if (stream is null)
            {
                content = "";
                return false;
            }
            using var reader = new StreamReader(stream);
            content = reader.ReadToEnd();
            return true;
        }
    }
}
