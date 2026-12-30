#nullable enable
namespace XrmTools.WebApi;

using System;
using System.Collections.Concurrent;
using System.ComponentModel.Composition;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using XrmTools.Environments;
using XrmTools.Logging.Compatibility;

internal interface IWebApiOperationContext
{
    IDisposable Bind(DataverseEnvironment environment, string binding);
}

public interface IWebApiService
{
    Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken);
    Task<HttpResponseMessage> GetAsync(string uri, CancellationToken cancellationToken);
    Task<ODataQueryResponse<T>> QueryAsync<T>(string odataQuery, CancellationToken cancellationToken = default);
    Task<TResponse> SendAsync<TResponse>(WebApiRequest<TResponse> request, bool noThrow = false, CancellationToken cancellationToken = default);
    Task<Uri?> GetBaseUrlAsync();
}

[Export(typeof(IWebApiService))]
[Export(typeof(IWebApiOperationContext))]
[method: ImportingConstructor]
internal class WebApiService(
    IDataverseConnection connection, IEnvironmentProvider environmentProvider, ILogger<WebApiService> logger)
    : IWebApiService, IWebApiOperationContext
{
    private readonly ConcurrentDictionary<string, string> sessionTokens = new(StringComparer.OrdinalIgnoreCase);
    private readonly AsyncLocal<BoundOperation?> boundOperation = new();

    public async Task<Uri?> GetBaseUrlAsync() =>
        (boundOperation.Value?.Environment ?? await environmentProvider.GetActiveEnvironmentAsync(false).ConfigureAwait(false))?.BaseServiceUrl;

    public IDisposable Bind(DataverseEnvironment environment, string binding)
    {
        if (boundOperation.Value is not null)
            throw new InvalidOperationException("A Dataverse operation is already bound in this execution flow.");
        var operation = new BoundOperation(environment, binding);
        boundOperation.Value = operation;
        return new OperationScope(this, operation);
    }

    /// <summary>
    /// Processes requests and returns responses. Manages Service Protection Limit errors.
    /// </summary>
    /// <param name="request">The request to send.</param>
    /// <returns>The response from the HttpClient</returns>
    /// <exception cref="Exception"></exception>
    public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken = default)
    {
        var operation = boundOperation.Value;
        var environment = operation?.Environment
            ?? await environmentProvider.GetActiveEnvironmentAsync(false).ConfigureAwait(false)
            ?? throw new InvalidOperationException("No environment selected.");
        return await SendAsync(environment, request, false, cancellationToken, operation?.Binding).ConfigureAwait(false);
    }

    internal async Task<HttpResponseMessage> SendAsync(DataverseEnvironment environment, HttpRequestMessage request, bool allowInteraction,
        CancellationToken cancellationToken, string? binding = null)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));
        var operation = boundOperation.Value;
        if (operation is not null)
        {
            if (!SameEnvironment(operation.Environment, environment))
                throw new CliBackendException("bindingChanged", "The active environment changed during this operation.")
                {
                    Outcome = "notDispatched"
                };
            binding = operation.Binding;
        }
        var sessionKey = $"{environment.ProfileId:N}\n{environment.Url}";

        // Session token used by elastic tables to enable strong consistency
        // See https://learn.microsoft.com/power-apps/developer/data-platform/use-elastic-tables?tabs=webapi#sending-the-session-token
        if (request.Method == HttpMethod.Get && sessionTokens.TryGetValue(sessionKey, out var sessionToken)) {
            request.Headers.Add("MSCRM.SessionToken", sessionToken);
        }

        var response = await connection.SendAsync(environment, request, allowInteraction, cancellationToken, binding).ConfigureAwait(false);

        // Capture the current session token value
        // See https://learn.microsoft.com/power-apps/developer/data-platform/use-elastic-tables?tabs=webapi#getting-the-session-token
        if (response.Headers.TryGetValues("x-ms-session-token", out var tokens) && tokens.FirstOrDefault() is { } currentToken)
            sessionTokens[sessionKey] = currentToken;

        if (RecommendedDegreeOfParallelism <= 0 && 
            response.Headers.TryGetValues("x-ms-dop-hint", out var maxDopValues) &&
            maxDopValues.FirstOrDefault() is string maxDopValue &&
            int.TryParse(maxDopValue, out var maxDopInt))
        {
            RecommendedDegreeOfParallelism = maxDopInt;
        }

        if (!response.IsSuccessStatusCode && !response.Content.IsMimeMultipartContent())
        {
            var exception = await response.AsServiceExceptionAsync();
            logger.LogError(exception, $"Error in Web API call. {exception.Message}");
            if (exception is not null)
            {
                response.Dispose();
                throw exception;
            }
        }
        return response;
    }

    public async Task<TResponse> SendAsync<TResponse>(
        WebApiRequest<TResponse> request,
        bool noThrow = false, CancellationToken ct = default)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));

        using var raw = await SendAsync((HttpRequestMessage)request, ct)
            .ConfigureAwait(false);

        if (!noThrow)
        {
            raw.EnsureSuccessStatusCode();
        }

        return await request.CreateResponseAsync(raw, ct).ConfigureAwait(false);
    }

    public async Task<HttpResponseMessage> GetAsync(string uri, CancellationToken cancellationToken = default)
        => await SendAsync(new HttpRequestMessage(HttpMethod.Get, new Uri(uri, UriKind.Relative)), cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Performs an query with a given OData query string and deserialized the result.
    /// </summary>
    /// <typeparam name="T">Type of the entity to serialize the result of the query.</typeparam>
    /// <param name="odataQuery">OData query.</param>
    /// <returns>OData response that include deserialized list of records in <see cref="ODataQueryResponse{T}.Value"/> property.</returns>
    public async Task<ODataQueryResponse<T>> QueryAsync<T>(string odataQuery, CancellationToken cancellationToken = default)
    {
        using var response = await GetAsync(odataQuery, cancellationToken).ConfigureAwait(false);
        return await response.CastAsync<ODataQueryResponse<T>>().ConfigureAwait(false);
    }

    /// <summary>
    /// The recommended degree of parallelism for the connection.
    /// </summary>
    public int RecommendedDegreeOfParallelism { get; private set; }

    private static bool SameEnvironment(DataverseEnvironment left, DataverseEnvironment right) =>
        left.ProfileId == right.ProfileId &&
        string.Equals(left.Url?.TrimEnd('/'), right.Url?.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    private sealed record BoundOperation(DataverseEnvironment Environment, string Binding);

    private sealed class OperationScope(WebApiService service, BoundOperation operation) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0 && ReferenceEquals(service.boundOperation.Value, operation))
                service.boundOperation.Value = null;
        }
    }
}
#nullable restore
