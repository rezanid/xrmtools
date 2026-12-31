namespace XrmTools.CodeGeneration;

public interface ITemplateContentSource
{
    bool TryRead(string path, out string content);
}

public sealed class FileTemplateContentSource : ITemplateContentSource
{
    public bool TryRead(string path, out string content)
    {
        try
        {
            content = File.ReadAllText(path);
            return true;
        }
        catch (FileNotFoundException) { content = string.Empty; return false; }
        catch (DirectoryNotFoundException) { content = string.Empty; return false; }
    }
}

public sealed record FetchTemplate(string Path, string Content, ITemplateContentSource Includes);

public static class FetchTemplateResolver
{
    public static GenerationResult<FetchTemplate> Resolve(
        ITemplateContentSource source, string inputPath, string? configuredPath,
        string? projectDirectory, string? solutionDirectory, string? fallbackPath)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        var candidates = new[]
        {
            Path.ChangeExtension(inputPath, ".sbncs"),
            configuredPath,
            projectDirectory is null ? null : Path.Combine(projectDirectory, "CodeGenTemplates", "FetchXml.sbncs"),
            solutionDirectory is null ? null : Path.Combine(solutionDirectory, "CodeGenTemplates", "FetchXml.sbncs"),
            fallbackPath
        };
        try
        {
            foreach (var candidate in candidates)
                if (!string.IsNullOrWhiteSpace(candidate) && source.TryRead(candidate, out var content))
                    return GenerationResult<FetchTemplate>.Success(new(candidate, content, source));

            using var stream = typeof(FetchTemplateResolver).Assembly
                .GetManifestResourceStream("XrmTools.CodeGeneration.Templates.FetchXml.sbncs")
                ?? throw new InvalidOperationException("The bundled FetchXML template is missing.");
            using var reader = new StreamReader(stream);
            return GenerationResult<FetchTemplate>.Success(new("FetchXml.sbncs", reader.ReadToEnd(), source));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return GenerationResult<FetchTemplate>.Failure("template.read_failed", error.Message);
        }
    }
}
