namespace XrmTools.CodeGeneration;

public sealed record GenerationDiagnostic(string Code, string Message, int? Offset = null);

public sealed record GenerationResult<T>(T? Value, IReadOnlyList<GenerationDiagnostic> Diagnostics)
    where T : class
{
    internal static GenerationResult<T> Success(T value) => new(value, []);
    internal static GenerationResult<T> Failure(string code, string message, int? offset = null) =>
        new(null, [new GenerationDiagnostic(code, message, offset)]);
}
