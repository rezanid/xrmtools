using System.Globalization;
using System.Net.Http.Headers;
using Microsoft.Identity.Client;

namespace XrmTools.Connections;

/// <summary>Why delegated sign-in is required. Hosts use it to explain the remedy, not to retry.</summary>
internal enum SignInRequirement
{
    NoSession,
    AccountUnavailable,
    AccountAmbiguous,
    InteractionRequired,
    AdditionalAction,
    ConsentRequired,
    PasswordExpired
}

internal enum AuthenticationFailureKind
{
    Unknown,
    InvalidConfiguration,
    CredentialRejected,
    PolicyDenied,
    ProviderUnavailable,
    Network,
    Timeout,
    StorageUnavailable,
    SignInInProgress,
    TenantDiscovery,
    IdentityUnavailable
}

/// <summary>
/// Allowlisted provider facts. Never holds provider messages, claims, response bodies, tokens or account identifiers.
/// </summary>
internal sealed record ProviderDiagnostics(string Provider, string? Code = null, int[]? EntraCodes = null,
    int? HttpStatus = null, Guid? CorrelationId = null, int? RetryAfterSeconds = null)
{
    internal const string Entra = "entra";
    internal const string Dataverse = "dataverse";
    private const int MaxEntraCodes = 8;
    private const int MaxRetryAfterSeconds = 3600;

    internal static ProviderDiagnostics FromMsal(MsalException exception)
    {
        var service = exception as MsalServiceException;
        return new(Entra, SafeCode(exception.ErrorCode), EntraCodesFrom(service?.ErrorCodesForLogging),
            service?.StatusCode is >= 100 and <= 599 and var status ? status : null,
            Guid.TryParseExact(exception.CorrelationId, "D", out var id) && id != Guid.Empty ? id : null,
            RetryAfter(service?.Headers, DateTimeOffset.UtcNow));
    }

    // OAuth's error field is remote input. Even a short, well-formed identifier can be a secret.
    internal static string? SafeCode(string? code) => code switch
    {
        "invalid_client" or "invalid_grant" or "invalid_request" or "invalid_resource" or "invalid_scope" or
        "unauthorized_client" or "unsupported_grant_type" or "unsupported_response_type" or "access_denied" or
        "interaction_required" or "login_required" or "consent_required" or "account_selection_required" or
        "authorization_declined" or "authorization_pending" or "expired_token" or "bad_verification_code" or
        "temporarily_unavailable" or "server_error" or "service_not_available" or "request_throttled" or
        "request_timeout" or "network_not_available" or "non_parsable_oauth_error" or "user_null" or
        "no_tokens_found" or "multiple_matching_tokens" or "broker_not_available" => code,
        _ => null
    };

    internal static int? RetryAfter(HttpHeaders? headers, DateTimeOffset now)
    {
        if (headers is not HttpResponseHeaders { RetryAfter: { } retry })
            return null;
        var delay = retry.Delta ?? (retry.Date is { } date ? date - now : null);
        return delay is { } value ? (int)Math.Clamp(Math.Ceiling(value.TotalSeconds), 0, MaxRetryAfterSeconds) : null;
    }

    private static int[]? EntraCodesFrom(IEnumerable<string>? values)
    {
        if (values is null)
            return null;
        List<int>? codes = null;
        foreach (var value in values)
        {
            if (value is { Length: <= 8 } && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var code) &&
                code > 0 && !(codes ??= []).Contains(code))
                codes.Add(code);
            if (codes?.Count == MaxEntraCodes)
                break;
        }
        return codes?.ToArray();
    }
}

internal static class MsalFailures
{
    internal const string ProviderUnavailableMessage = "Microsoft Entra is temporarily unavailable or is throttling requests.";

    internal static SignInRequiredException SignInRequired(MsalUiRequiredException exception, string? account = null) =>
        new(exception.Classification switch
        {
            UiRequiredExceptionClassification.ConsentRequired => SignInRequirement.ConsentRequired,
            UiRequiredExceptionClassification.UserPasswordExpired => SignInRequirement.PasswordExpired,
            UiRequiredExceptionClassification.BasicAction or UiRequiredExceptionClassification.AdditionalAction or
                UiRequiredExceptionClassification.MessageOnly => SignInRequirement.AdditionalAction,
            _ => SignInRequirement.InteractionRequired
        }, ProviderDiagnostics.FromMsal(exception)) { Account = SignInRequiredException.DisplayAccount(account) };

    /// <summary>Classifies by MSAL error code, status and type only. Provider messages are never inspected or retained.</summary>
    internal static AuthenticationFailureException Classify(MsalException exception, string fallbackMessage, bool application)
    {
        var kind = exception switch
        {
            MsalThrottledServiceException => AuthenticationFailureKind.ProviderUnavailable,
            MsalServiceException { StatusCode: 408 or 504 } or { ErrorCode: "request_timeout" } => AuthenticationFailureKind.Timeout,
            MsalServiceException { StatusCode: 429 or >= 500 } => AuthenticationFailureKind.ProviderUnavailable,
            { ErrorCode: "service_not_available" or "request_throttled" or "temporarily_unavailable" or "server_error" } =>
                AuthenticationFailureKind.ProviderUnavailable,
            { ErrorCode: "network_not_available" } => AuthenticationFailureKind.Network,
            { ErrorCode: "access_denied" or "authorization_declined" } or MsalServiceException { StatusCode: 403 } =>
                AuthenticationFailureKind.PolicyDenied,
            { ErrorCode: "invalid_scope" or "invalid_resource" or "unsupported_grant_type" } =>
                AuthenticationFailureKind.InvalidConfiguration,
            // A proxy response or invalid scope is not evidence of rejected credentials.
            { ErrorCode: "invalid_client" or "invalid_grant" } when application =>
                AuthenticationFailureKind.CredentialRejected,
            _ => AuthenticationFailureKind.Unknown
        };
        var message = kind switch
        {
            AuthenticationFailureKind.ProviderUnavailable => ProviderUnavailableMessage,
            AuthenticationFailureKind.Timeout => "The Microsoft Entra request timed out.",
            AuthenticationFailureKind.Network => "Could not reach Microsoft Entra. Check connectivity and proxy settings.",
            AuthenticationFailureKind.PolicyDenied => "Microsoft Entra denied the sign-in request.",
            AuthenticationFailureKind.InvalidConfiguration => "Microsoft Entra rejected the authentication configuration.",
            AuthenticationFailureKind.CredentialRejected => "Microsoft Entra rejected the application's token request.",
            _ => fallbackMessage
        };
        return new(kind, message, ProviderDiagnostics.FromMsal(exception));
    }
}
