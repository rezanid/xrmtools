using System.Net;
using System.Text.Json;
using XrmTools.Connections;
using XrmTools.FetchXml;

namespace XrmTools.Cli;

internal sealed class CliFailure(int exitCode, string code, string message, string[]? suggestions = null,
    bool retryable = false, CliSourceLocation? location = null) : Exception(message)
{
    public int ExitCode { get; } = exitCode;
    public CliError Error { get; } = new(code, message, suggestions ?? [], retryable, Location: location);
}

internal sealed record CliSourceLocation(int Line, int Column);
internal sealed record CliError(string Code, string Message, string[] Suggestions, bool Retryable,
    int? HttpStatus = null, CliSourceLocation? Location = null, string? DataverseCode = null, Guid? CorrelationId = null);
internal sealed record CliErrorEnvelope(CliError Error);

internal static class CliErrors
{
    internal const string Schema = """
        {"type":"object","properties":{"error":{"type":"object","properties":{"code":{"type":"string"},"message":{"type":"string"},"suggestions":{"type":"array","items":{"type":"string"}},"retryable":{"type":"boolean"},"httpStatus":{"type":"integer"},"dataverseCode":{"type":"string"},"correlationId":{"type":"string","format":"uuid"},"location":{"type":"object","properties":{"line":{"type":"integer","minimum":1},"column":{"type":"integer","minimum":1}},"required":["line","column"],"additionalProperties":false}},"required":["code","message","suggestions","retryable"],"additionalProperties":false}},"required":["error"],"additionalProperties":false}
        """;

    internal static async Task<int> WriteAsync(TextWriter error, Exception exception, string path, bool machine,
        bool cancelled, bool isOutputFile)
    {
        var (exit, detail) = exception switch
        {
            OperationCanceledException when cancelled || exception is SignInCancelledException =>
                (130, Detail("cli.cancelled", "Cancelled.")),
            OperationCanceledException or TimeoutException =>
                (8, Detail("network.timeout", "The operation timed out.", true)),
            CliUsageException => (2, Detail("cli.invalid_arguments", exception.Message, suggestions: [$"Run '{path} --help'."])),
            CliFailure failure => (failure.ExitCode, failure.Error),
            MissingAppCredentialException => (3, Detail("auth.credential_missing", "An application credential is unavailable.",
                suggestions: ["Check the configured credential reference."])),
            SignInRequiredException => (3, Detail("auth.sign_in_required", "Sign-in is required.",
                suggestions: ["Run 'xrmtools env login --env <profile>' and retry."])),
            AuthenticationFailureException or WamSignInException => (3, Detail("auth.failed", "Authentication failed.",
                suggestions: ["Check the profile and sign-in method, then retry."])),
            DataverseResponseException { ErrorCode: "0x8004E023" } response =>
                (7, Detail("dataverse.aggregate_limit", "Dataverse reached the 50,000-row aggregate input limit.",
                    suggestions: ["Narrow the query with WHERE."]) with
                    { HttpStatus = (int)response.Status, DataverseCode = response.ErrorCode, CorrelationId = response.CorrelationId }),
            DataverseResponseException { ErrorCode: "0x8004a104" } response =>
                (7, Detail("dataverse.environment_disabled", "The Dataverse environment is disabled.",
                    suggestions: ["Re-enable the environment or select an active profile."]) with
                    { HttpStatus = (int)response.Status, DataverseCode = response.ErrorCode, CorrelationId = response.CorrelationId }),
            DataverseResponseException response => FromHttp(response.Status, response.CorrelationId),
            HttpRequestException { StatusCode: { } status } => FromHttp(status),
            HttpRequestException => (8, Detail("network.failed", "Could not reach the remote service. Check connectivity.", true)),
            DataverseNetworkException => (8, Detail("network.failed", "The Dataverse connection failed or timed out.", true)),
            ProfileNotFoundException => (5, Detail("env.profile_not_found", "The selected profile does not exist.",
                suggestions: ["Run 'xrmtools env list'."])),
            ProfileConflictException => (10, Detail("env.profile_conflict", "The profile already exists or changed during the operation.",
                suggestions: ["Reload the profile list and retry."])),
            ConnectionConfigurationException => (2, Detail("cli.invalid_configuration", exception.Message)),
            FetchXmlPagingException => (7, Detail("dataverse.paging_failed", exception.Message)),
            ConnectionException => (7, Detail("dataverse.failed", "The remote operation failed.")),
            FetchXml.FetchXmlRowCountException => (9, Detail("query.assertion_failed", exception.Message)),
            FileNotFoundException or DirectoryNotFoundException => (5, Detail("file.not_found", "The input file or output directory was not found.")),
            UnauthorizedAccessException => (4, Detail("file.access_denied", "Access to local CLI data or output was denied.")),
            IOException io when !isOutputFile && IsBrokenPipe(io) => (1, Detail("output.broken_pipe", "The output pipe was closed.")),
            IOException => (1, Detail("file.io_error", "Could not read local CLI data or write output.")),
            _ => (1, Detail("cli.unexpected", "An unexpected error occurred."))
        };

        var message = machine ? JsonSerializer.Serialize(new CliErrorEnvelope(detail), CliResultJson.Default.CliErrorEnvelope)
            : (detail.Location is { } location ? $"Line {location.Line}, column {location.Column}: " : "") +
              (detail.Suggestions.Length == 0 ? detail.Message : $"{detail.Message} {string.Join(' ', detail.Suggestions)}");
        try { await error.WriteLineAsync(message); }
        catch (IOException io) when (IsBrokenPipe(io)) { }
        return exit;
    }

    private static bool IsBrokenPipe(IOException exception)
    {
        var code = exception.HResult & 0xffff;
        return OperatingSystem.IsWindows() ? code is 109 or 232 or 233 : code == 32;
    }

    private static CliError Detail(string code, string message, bool retryable = false, string[]? suggestions = null) =>
        new(code, message, suggestions ?? [], retryable);

    private static (int, CliError) FromHttp(HttpStatusCode status, Guid? correlationId = null)
    {
        var (exit, error) = status switch
        {
            HttpStatusCode.Unauthorized => (3, Detail("auth.failed", "Dataverse rejected authentication.")),
            HttpStatusCode.Forbidden => (4, Detail("dataverse.forbidden", "Dataverse denied access. Check the caller's security roles.")),
            HttpStatusCode.NotFound => (5, Detail("dataverse.not_found", "Dataverse did not find the requested resource.")),
            HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => (8, Detail("network.timeout", "The Dataverse request timed out.", true)),
            HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed => (10, Detail("dataverse.conflict", "The Dataverse request conflicted with current state.")),
            _ => (7, Detail("dataverse.failed", "Dataverse rejected the request.", (int)status is 429 or 502 or 503))
        };
        return (exit, error with { HttpStatus = (int)status, CorrelationId = correlationId });
    }
}
