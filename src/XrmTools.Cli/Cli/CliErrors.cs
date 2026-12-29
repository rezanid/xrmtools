using System.Globalization;
using System.Net;
using System.Text;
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
    int? HttpStatus = null, CliSourceLocation? Location = null, Guid? CorrelationId = null)
{
    public string? Reason { get; init; }
    public string? Provider { get; init; }
    public string? ProviderCode { get; init; }
    public int[]? EntraCodes { get; init; }
    public int? RetryAfterSeconds { get; init; }
    /// <summary>Whether a Dataverse request was sent. Present only when the command resolved an environment.</summary>
    public string? Outcome { get; init; }
}
internal sealed record CliErrorEnvelope(CliError Error);

internal static class CliErrors
{
    internal const string Schema = """
        {"type":"object","properties":{"error":{"type":"object","properties":{"code":{"type":"string"},"message":{"type":"string"},"suggestions":{"type":"array","items":{"type":"string"}},"retryable":{"type":"boolean"},"httpStatus":{"type":"integer","minimum":100,"maximum":599},"location":{"type":"object","properties":{"line":{"type":"integer","minimum":1},"column":{"type":"integer","minimum":1}},"required":["line","column"],"additionalProperties":false},"correlationId":{"type":"string","format":"uuid"},"reason":{"type":"string","enum":["noSession","accountUnavailable","accountAmbiguous","interactionRequired","additionalAction","consentRequired","passwordExpired","environmentVariable","windowsCredential","brokerFailed","identityUnavailable"]},"provider":{"type":"string","enum":["entra","dataverse"]},"providerCode":{"type":"string","maxLength":64},"entraCodes":{"type":"array","items":{"type":"integer","minimum":1},"maxItems":8},"retryAfterSeconds":{"type":"integer","minimum":0,"maximum":3600},"outcome":{"type":"string","enum":["notDispatched","responded","unknown"]}},"required":["code","message","suggestions","retryable"],"additionalProperties":false}},"required":["error"],"additionalProperties":false}
        """;

    private const string AggregateLimit = "0x8004e023";
    private const string DisabledOrganization = "0x8004a104";

    internal static async Task<int> WriteAsync(TextWriter error, Exception exception, string path, bool machine,
        bool cancelled, bool isOutputFile, CliInvocation? invocation = null, bool allowReferenceNames = false)
    {
        var (exit, detail) = Classify(exception, path, allowReferenceNames && !machine && !isOutputFile, cancelled, isOutputFile, invocation);
        if (invocation is { ProfileAdded: true, Target: { } added })
            detail = detail with { Retryable = false, Message = $"Environment '{added.Name}' was saved. {detail.Message}" };
        else if (detail.Retryable && (invocation?.AuthenticationMayChange == true || !isOutputFile && invocation?.HasStreamedRows == true))
            detail = detail with { Retryable = false };
        if (invocation is { Target: not null })
        {
            var outcome = invocation.Dispatch.Outcome;
            // A request that may have reached Dataverse may have applied a write; never advertise repeating it.
            detail = detail with
            {
                Outcome = DispatchEvidence.Name(outcome),
                Retryable = detail.Retryable && outcome != DispatchOutcome.Unknown
            };
        }
        var message = machine ? JsonSerializer.Serialize(new CliErrorEnvelope(detail), CliResultJson.Default.CliErrorEnvelope)
            : FormatHuman(detail);
        try { await error.WriteLineAsync(message); }
        catch (IOException io) when (IsBrokenPipe(io)) { }
        return exit;
    }

    private static (int Exit, CliError Detail) Classify(Exception exception, string path, bool allowReferenceNames, bool cancelled,
        bool isOutputFile, CliInvocation? invocation) => exception switch
    {
        OperationCanceledException when cancelled || exception is SignInCancelledException =>
            (130, Detail("cli.cancelled", "Cancelled.")),
        OperationCanceledException or TimeoutException or DataverseNetworkException { TimedOut: true } =>
            (8, Detail("network.timeout", "The operation timed out.", true)),
        CliUsageException => (2, Detail("cli.invalid_arguments", exception.Message, suggestions: [$"Run '{path} --help'."])),
        CliFailure failure => (failure.ExitCode, failure.Error),
        MissingAppCredentialException missing => (3, Detail("auth.credential_missing", "The application credential is not available.",
            suggestions: [CredentialHint(missing, allowReferenceNames, invocation?.Target?.AppAuthentication?.Kind)]) with
            { Reason = missing.Reference.Source == AppSecretSource.EnvironmentVariable ? "environmentVariable" : "windowsCredential" }),
        InvalidAppCredentialException => (3, Detail("auth.credential_invalid", exception.Message,
            suggestions: ["Check the configured credential material, then retry."])),
        AuthenticationMethodUnavailableException => (3, Detail("auth.method_unavailable", exception.Message,
            suggestions: ["Use --method browser or --method device-code."])),
        SignInRequiredException when invocation?.Target?.AppAuthentication is not null =>
            (3, Detail("auth.failed", "Application authentication failed.", suggestions: ["Check the configured application credentials and tenant."])),
        SignInRequiredException signIn => (3, SignInRequired(signIn, invocation)),
        WamSignInException { Failure: { } failure } => FromAuthentication(failure, invocation, broker: true),
        WamSignInException => (3, Detail("auth.failed", exception.Message) with { Reason = "brokerFailed" }),
        AuthenticationFailureException failure => FromAuthentication(failure, invocation),
        AuthenticationChangedException => (10, Detail("auth.binding_changed",
            "The environment's authentication or identity changed during the operation.",
            suggestions: ["Check the selected environment and account, then run the command again."])),
        DataverseResponseException response => FromDataverse(response, invocation),
        HttpRequestException { StatusCode: { } status } => FromHttp(status, invocation),
        HttpRequestException => (8, Detail("network.failed", "Could not reach the remote service. Check connectivity.", true)),
        DataverseNetworkException => (8, Detail("network.failed", "The Dataverse connection failed. Check connectivity.", true)),
        ProfileNotFoundException => (5, Detail("env.profile_not_found", exception.Message,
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

    private static string CredentialHint(MissingAppCredentialException missing, bool allowReferenceNames, AppCredentialKind? kind)
    {
        var reference = missing.Reference;
        if (allowReferenceNames && reference.Name.Length <= 100 &&
            reference.Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.'))
            return missing.Message;
        if (reference.Source == AppSecretSource.WindowsCredentialManager)
            return "Set up the configured Windows generic credential.";
        return kind switch
        {
            AppCredentialKind.ClientSecret => "Set the configured client secret environment variable.",
            AppCredentialKind.Certificate => "Check the certificate path and password environment variables.",
            AppCredentialKind.Federated => "Set the configured federated token file environment variable.",
            _ => "Set the environment variable configured for this application credential."
        };
    }

    private static CliError SignInRequired(SignInRequiredException signIn, CliInvocation? invocation)
    {
        var target = invocation?.Target;
        var suggestions = new List<string>(2)
        {
            target is null ? "Run 'xrmtools env login --env <environment>' and retry."
                : invocation!.TargetSaved ? $"Run {LoginCommand(target)} and retry."
                : "A delegated draft has no saved session. Save it with 'xrmtools env add <profile> --url <url> --login', then test the saved profile."
        };
        if (signIn.Reason switch
        {
            SignInRequirement.ConsentRequired => "An administrator may need to grant consent for the sign-in application.",
            SignInRequirement.PasswordExpired => "Change your password, then sign in again.",
            SignInRequirement.AdditionalAction => "Complete the additional verification that Microsoft Entra requests during sign-in.",
            SignInRequirement.AccountAmbiguous => "Sign in again to choose a single account for this environment.",
            _ => null
        } is { } remedy)
            suggestions.Add(remedy);
        return (Detail("auth.sign_in_required", target is null ? "Sign-in is required." : $"Sign-in is required for environment '{target.Name}'.",
            suggestions: [.. suggestions]) with { Reason = ToCamelCase(signIn.Reason.ToString()) }).WithProvider(signIn.Provider);
    }

    private static (int, CliError) FromAuthentication(AuthenticationFailureException failure, CliInvocation? invocation, bool broker = false)
    {
        (int Exit, string Code, bool Retryable, string? Suggestion) outcome = failure.Kind switch
        {
            AuthenticationFailureKind.InvalidConfiguration => (2, "cli.invalid_configuration", false,
                "Check the organization URL, application registration and requested permissions."),
            AuthenticationFailureKind.CredentialRejected => (3, "auth.credential_rejected", false,
                "Check the tenant ID, client ID and credential, including its expiry, and that the application exists in that tenant."),
            AuthenticationFailureKind.PolicyDenied => (4, "auth.policy_denied", false,
                "Ask an administrator to review application permissions, consent and Conditional Access."),
            AuthenticationFailureKind.ProviderUnavailable => (7, "auth.provider_unavailable", true, "Wait for the service to recover."),
            AuthenticationFailureKind.Network => (8, "network.failed", true, null),
            AuthenticationFailureKind.Timeout => (8, "network.timeout", true, null),
            AuthenticationFailureKind.StorageUnavailable => (3, "auth.storage_unavailable", false, "Check access to the local sign-in cache and secure storage."),
            AuthenticationFailureKind.SignInInProgress => (10, "auth.sign_in_in_progress", false, null),
            AuthenticationFailureKind.TenantDiscovery => (7, "auth.tenant_discovery_failed", false, null),
            _ => (3, "auth.failed", false, !broker && invocation?.Target is { AppAuthentication: null } target && invocation.TargetSaved
                ? $"Run {LoginCommand(target)} and retry." : null)
        };
        var detail = Detail(outcome.Code, failure.Message, outcome.Retryable, outcome.Suggestion is null ? null : [outcome.Suggestion])
            .WithProvider(failure.Provider);
        if (broker)
            detail = detail with { Reason = "brokerFailed" };
        else if (failure.Kind == AuthenticationFailureKind.IdentityUnavailable)
            detail = detail with { Reason = "identityUnavailable" };
        return (outcome.Exit, detail);
    }

    private static (int, CliError) FromDataverse(DataverseResponseException response, CliInvocation? invocation)
    {
        var code = response.ErrorCode;
        var (exit, detail) = code switch
        {
            AggregateLimit when response.Status == HttpStatusCode.BadRequest =>
                (7, Detail("dataverse.aggregate_limit", "Dataverse reached the 50,000-row aggregate input limit.",
                suggestions: ["Narrow the query with a filter."])),
            DisabledOrganization when response.Status is HttpStatusCode.NotFound or HttpStatusCode.BadRequest =>
                (7, Detail("dataverse.environment_disabled", "The Dataverse environment is disabled.",
                suggestions: ["Re-enable the environment or select an active profile."])),
            _ when response.Status is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity && QueryValidationMessage(code) is { } message =>
                (6, Detail("query.validation_failed", message, suggestions: ["Correct the query and run it again."])),
            _ => FromHttp(response.Status, invocation)
        };
        return (exit, detail with
        {
            HttpStatus = (int)response.Status, CorrelationId = response.CorrelationId, Provider = ProviderDiagnostics.Dataverse,
            ProviderCode = code, RetryAfterSeconds = response.RetryAfterSeconds
        });
    }

    private static (int, CliError) FromHttp(HttpStatusCode status, CliInvocation? invocation)
    {
        var (exit, error) = status switch
        {
            HttpStatusCode.Unauthorized => (3, TokenRejected(invocation)),
            HttpStatusCode.Forbidden => (4, Detail("dataverse.forbidden", "Dataverse denied access. Check the caller's security roles.")),
            HttpStatusCode.NotFound => (5, Detail("dataverse.not_found", "Dataverse did not find the requested resource.")),
            HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => (8, Detail("network.timeout", "The Dataverse request timed out.", true)),
            HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed => (10, Detail("dataverse.conflict", "The Dataverse request conflicted with current state.")),
            HttpStatusCode.TooManyRequests => (7, Detail("dataverse.throttled", "Dataverse throttled the request.", true,
                ["Wait before retrying, and reduce concurrent requests."])),
            _ => (7, Detail("dataverse.failed", "Dataverse rejected the request.", (int)status is 502 or 503))
        };
        return (exit, error with { HttpStatus = (int)status });
    }

    // Dataverse rejected an access token after the request was sent. Not a sign-in challenge before dispatch.
    private static CliError TokenRejected(CliInvocation? invocation) => invocation?.Target switch
    {
        { AppAuthentication: not null } => Detail("auth.rejected_app", "Dataverse rejected the application token.",
            suggestions: ["Check the tenant and the application's Dataverse user and security roles."]),
        { } target when invocation!.TargetSaved => Detail("auth.token_rejected", $"Dataverse rejected the access token for environment '{target.Name}'.",
            suggestions: [$"Run {LoginCommand(target)} and retry.", "If it persists, check the account's access to this organization."]),
        _ => Detail("auth.token_rejected", "Dataverse rejected the access token.",
            suggestions: ["Sign in again and retry. If it persists, check the account's access to this organization."])
    };

    /// <summary>
    /// Dataverse query-builder errors that reject a well-formed request as semantically invalid.
    /// Source: Microsoft Learn, "Web service error codes (Microsoft Dataverse)", QueryBuilder* range 0x800410fd–0x80041146.
    /// </summary>
    internal static string? QueryValidationMessage(string? code)
    {
        if (code is not { Length: 10 } || !uint.TryParse(code.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value))
            return null;
        return value switch
        {
            0x80041103 or 0x8005e009 => "A column in the query does not exist on its table.",
            0x80041102 => "A table in the query does not exist.",
            0x80041120 or 0x80048415 => "The query uses an unsupported condition operator.",
            0x80040303 => "Dataverse rejected the FetchXML as malformed.",
            >= 0x800410fd and <= 0x800410ff or 0x80041104 or >= 0x80041106 and <= 0x80041126 or
            0x80041128 or 0x8004112c or >= 0x8004112e and <= 0x80041135 or
            >= 0x80041137 and <= 0x80041139 or >= 0x80041140 and <= 0x80041147 or 0x80040c05 =>
                "Dataverse rejected the query as invalid.",
            _ => null
        };
    }

    private static string FormatHuman(CliError detail)
    {
        var text = new StringBuilder();
        if (detail.Location is { } location)
            text.Append(CultureInfo.InvariantCulture, $"Line {location.Line}, column {location.Column}: ");
        text.Append(detail.Message);
        foreach (var suggestion in detail.Suggestions)
            text.Append(' ').Append(suggestion);
        var facts = new List<string>(4);
        if (detail.Provider is { } provider)
            facts.Add((provider == ProviderDiagnostics.Entra ? "Entra" : "Dataverse") + (detail.ProviderCode is { } code ? " " + code : ""));
        if (detail.EntraCodes is { Length: > 0 } entraCodes)
            facts.Add(string.Join(", ", entraCodes.Select(value => "AADSTS" + value.ToString(CultureInfo.InvariantCulture))));
        if (detail.HttpStatus is { } status)
            facts.Add(FormattableString.Invariant($"HTTP {status}"));
        if (detail.RetryAfterSeconds is { } delay)
            facts.Add(FormattableString.Invariant($"retry after {delay}s"));
        if (detail.CorrelationId is { } id)
            facts.Add($"correlation ID {id:D}");
        if (detail.Outcome == "unknown")
            facts.Add("a request may have reached Dataverse");
        if (facts.Count != 0)
            text.Append(" (").AppendJoin("; ", facts).Append(')');
        return text.ToString();
    }

    private static CliError WithProvider(this CliError error, ProviderDiagnostics? provider) => provider is null ? error : error with
    {
        Provider = provider.Provider, ProviderCode = provider.Code, EntraCodes = provider.EntraCodes,
        HttpStatus = provider.HttpStatus ?? error.HttpStatus, CorrelationId = provider.CorrelationId ?? error.CorrelationId,
        RetryAfterSeconds = provider.RetryAfterSeconds
    };

    // Profile names allow spaces; quote them so the suggestion can be pasted into a shell.
    private static string LoginCommand(EnvironmentProfile target) => $"'xrmtools env login --env \"{target.Name}\"'";

    private static string ToCamelCase(string value) => char.ToLowerInvariant(value[0]) + value[1..];

    private static bool IsBrokenPipe(IOException exception)
    {
        var code = exception.HResult & 0xffff;
        return OperatingSystem.IsWindows() ? code is 109 or 232 or 233 : code == 32;
    }

    private static CliError Detail(string code, string message, bool retryable = false, string[]? suggestions = null) =>
        new(code, message, suggestions ?? [], retryable);
}
