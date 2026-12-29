using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Xml.Linq;
using XrmTools.Connections;
using XrmTools.Environments;
using XrmTools.Cli.Sql;
using XrmTools.Runtime.Metadata;
using XrmTools.Sql;

namespace XrmTools.Cli;

internal sealed record BackendRequest
{
    public Guid Id { get; init; }
    public string? Operation { get; init; }
    public int? Version { get; init; }
    public Guid? ProfileId { get; init; }
    public string? ImportSource { get; init; }
    public string? OrganizationUrl { get; init; }
    /// <summary>An unsaved draft for <c>profiles.test</c>. It has no saved identity.</summary>
    public EnvironmentProfile? Profile { get; init; }
    public BackendProfile[]? Profiles { get; init; }
    public Guid? Revision { get; init; }
    /// <summary>Index into <see cref="Profiles"/> of the row to select, or null.</summary>
    public int? CurrentIndex { get; init; }
    public string? SignInMethod { get; init; }
    public string? Binding { get; init; }
    public bool Verify { get; init; }
    public long? OwnerWindow { get; init; }
    public string? Method { get; init; }
    public string? Path { get; init; }
    public string? Table { get; init; }
    public string? Sql { get; init; }
    public string? PrimaryColumn { get; init; }
    public string? NewLine { get; init; }
    public int SqlLineOffset { get; init; }
    public int SqlCharacterOffset { get; init; }
    public Dictionary<string, string>? SqlParameters { get; init; }
    public bool SqlCodeGeneration { get; init; }
    public bool SqlFormatFetchXml { get; init; }
    public string? FetchXml { get; init; }
    public string? EntitySet { get; init; }
    public string[]? Columns { get; init; }
    public SqlOutputColumn[]? SqlColumns { get; init; }
    public Guid? SolutionId { get; init; }
    public Dictionary<string, string[]>? Headers { get; init; }
    public bool Upload { get; init; }
    public long? ContentLength { get; init; }
}

internal sealed record BackendEvent(Guid Id, string Kind)
{
    public int? Version { get; init; }
    public string? Code { get; init; }
    public string? Message { get; init; }
    /// <summary>On errors: <c>notDispatched</c>, <c>responded</c> or <c>unknown</c> for the operation's Dataverse requests.</summary>
    public string? Outcome { get; init; }
    public int? HttpStatus { get; init; }
    public Guid? CorrelationId { get; init; }
    public string? ProviderCode { get; init; }
    /// <summary>On <c>signInRequired</c>: why interaction is needed, such as <c>noSession</c> or <c>additionalAction</c>.</summary>
    public string? Reason { get; init; }
    /// <summary>
    /// On <c>signInRequired</c>: the cached account's display name, when known. On <c>auth.prepare</c> and <c>auth.signIn</c>:
    /// the signed-in delegated account's display name. Never a token or object ID.
    /// </summary>
    public string? Account { get; init; }
    public string? Pipe { get; init; }
    public int? Status { get; init; }
    public Dictionary<string, string[]>? Headers { get; init; }
    public BackendCatalog? Catalog { get; init; }
    public WhoAmIResult? Identity { get; init; }
    public string? Binding { get; init; }
    public string? Environment { get; init; }
    public AppSecretReference? CredentialReference { get; init; }
    public string[]? RenamedProfiles { get; init; }
    public SqlPreparedQuery? SqlPlan { get; init; }
    public SqlExplanation? SqlExplanation { get; init; }
    public SqlCodeGenerationPlan? SqlCodePlan { get; init; }
    public string? SqlTemplate { get; init; }
}

/// <summary>A saved profile on the private wire. Only this host contract exposes the immutable ID.</summary>
internal sealed record BackendProfile(Guid? Id, string Name, Uri OrganizationUrl,
    AppAuthenticationProfile? AppAuthentication = null, UserAuthenticationProfile? UserAuthentication = null)
{
    public static BackendProfile From(EnvironmentProfile profile) =>
        new(profile.Id, profile.Name, profile.OrganizationUrl, profile.AppAuthentication, profile.UserAuthentication);

    public EnvironmentProfile ToProfile() => new(Name, OrganizationUrl, AppAuthentication, UserAuthentication);
}

internal sealed record BackendCatalog(Guid Revision, Guid? CurrentId, BackendProfile[] Profiles, string[]? VsixImports)
{
    public static BackendCatalog From(ProfileCatalog catalog) =>
        new(catalog.Revision, catalog.Find(catalog.Current)?.Id, Array.ConvertAll(catalog.Profiles, BackendProfile.From), catalog.VsixImports);
}

internal sealed class BackendServer(FileEnvironmentProfileStore profiles, BackendConnections connections,
    Func<EnvironmentProfile, InteractiveSignInMethod?, nint, Func<string, Task>, CancellationToken, Task<WhoAmIResult>> testProfile,
    Func<string, PipeDirection, NamedPipeServerStream>? openPipe = null)
{
    private const int MaxConcurrentOperations = 32;
    private const int CopyBufferSize = 64 * 1024;
    /// <summary>The private Visual Studio protocol. Both ends ship together; any difference fails closed.</summary>
    internal const int ProtocolVersion = 2;
    private readonly ConcurrentDictionary<Guid, PendingOperation> active = new();
    private readonly SemaphoreSlim outputLock = new(1, 1);
    private bool negotiated;

    private static BackendEvent ProtocolMismatch(Guid id) => new(id, "error")
    {
        Code = "protocolMismatch", Version = ProtocolVersion,
        Message = "Visual Studio and the bundled Xrm Tools CLI use different backend protocol versions. Reinstall or update Xrm Tools, then restart Visual Studio."
    };

    public async Task RunAsync(TextReader input, TextWriter output, CancellationToken cancellationToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            while (await input.ReadLineAsync(lifetime.Token) is { } line)
            {
                BackendRequest? request;
                var invalidId = Guid.Empty;
                try
                {
                    request = line.Length <= 1024 * 1024
                        ? JsonSerializer.Deserialize(line, BackendJson.Default.BackendRequest)
                        : null;
                }
                catch (Exception exception) when (exception is JsonException or ConnectionConfigurationException)
                {
                    request = null;
                    try
                    {
                        using var document = JsonDocument.Parse(line);
                        if (document.RootElement.ValueKind == JsonValueKind.Object &&
                            document.RootElement.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                            id.TryGetGuid(out invalidId);
                    }
                    catch (JsonException) { }
                }

                if (request is null || request.Id == Guid.Empty)
                {
                    await EmitAsync(output, new(invalidId, "error") { Code = "invalidRequest", Message = "Expected a valid request and non-empty ID." }, lifetime.Token);
                    continue;
                }

                // Negotiated in order on the read loop, so no other request can run before the versions match.
                if (request.Operation == "hello")
                {
                    negotiated = request.Version == ProtocolVersion;
                    await EmitAsync(output, negotiated
                        ? new(request.Id, "complete") { Version = ProtocolVersion }
                        : ProtocolMismatch(request.Id), lifetime.Token);
                    continue;
                }

                if (!negotiated)
                {
                    await EmitAsync(output, ProtocolMismatch(request.Id), lifetime.Token);
                    continue;
                }

                if (request.Operation == "cancel")
                {
                    if (active.TryGetValue(request.Id, out var operation))
                        operation.Cancel();
                    continue;
                }

                if (active.Count >= MaxConcurrentOperations)
                {
                    await EmitAsync(output, new(request.Id, "error") { Code = "busy", Message = "Too many active requests." }, lifetime.Token);
                    continue;
                }

                var pending = new PendingOperation(lifetime.Token);
                if (!active.TryAdd(request.Id, pending))
                {
                    pending.Dispose();
                    await EmitAsync(output, new(Guid.Empty, "error") { Code = "invalidRequest", Message = "Request IDs must be unique while active." }, lifetime.Token);
                    continue;
                }
                pending.Completion = HandleAsync(output, request, pending, lifetime.Token);
            }
        }
        finally
        {
            lifetime.Cancel();
            await Task.WhenAll(active.Values.Select(operation => operation.Completion));
        }
    }

    private async Task HandleAsync(TextWriter output, BackendRequest request, PendingOperation pending, CancellationToken lifetime)
    {
        var state = new RequestState();
        state.Evidence.Track();
        try
        {
            var final = await DispatchAsync(request, state, message => EmitAsync(output, message, lifetime), pending.Token);
            await EmitAsync(output, final, lifetime);
        }
        catch (Exception exception)
        {
            if (!lifetime.IsCancellationRequested)
            {
                try { await EmitAsync(output, Describe(exception, request, state, pending.Token), lifetime); }
                catch (Exception error) when (error is IOException || lifetime.IsCancellationRequested) { }
            }
        }
        finally
        {
            active.TryRemove(request.Id, out _);
            pending.Dispose();
        }
    }

    // Messages are local templates. Remote bodies, exception text from providers and principals never cross the wire.
    private static BackendEvent Describe(Exception exception, BackendRequest request, RequestState state, CancellationToken token)
    {
        var target = state.Profile ?? request.Profile;
        var detail = new BackendEvent(request.Id, "error")
        {
            Outcome = DispatchEvidence.Name(state.Evidence.Outcome), Environment = target?.Name
        };
        return exception switch
        {
            SignInRequiredException signIn => detail with
            {
                Code = "signInRequired", Message = "Sign in to this environment and retry.",
                Reason = char.ToLowerInvariant(signIn.Reason.ToString()[0]) + signIn.Reason.ToString()[1..], Account = signIn.Account
            },
            AuthenticationChangedException => detail with { Code = "bindingChanged", Message = exception.Message },
            ProfileNotFoundException => detail with { Code = "profileNotFound",
                Message = "The environment was removed or replaced. Select an environment and retry." },
            ProfileConflictException => detail with { Code = "profileChanged", Message = exception.Message },
            WamSignInException => detail with { Code = "wamUnavailable", Message = exception.Message },
            MissingAppCredentialException missing => detail with
            {
                Code = "missingCredential", Message = exception.Message, CredentialReference = missing.Reference
            },
            ConnectionConfigurationException => detail with { Code = "configuration", Message = exception.Message },
            DataverseResponseException response => detail with
            {
                Code = response.Status switch
                {
                    System.Net.HttpStatusCode.Unauthorized => "tokenRejected",
                    System.Net.HttpStatusCode.Forbidden => "forbidden",
                    System.Net.HttpStatusCode.TooManyRequests => "throttled",
                    _ => "dataverse"
                },
                Message = response.Status switch
                {
                    System.Net.HttpStatusCode.Unauthorized when target?.AppAuthentication is not null =>
                        "Dataverse rejected the application token. Check the tenant and the application user's security roles.",
                    System.Net.HttpStatusCode.Unauthorized => "Dataverse rejected the access token. Sign in to this environment again and retry.",
                    System.Net.HttpStatusCode.Forbidden => "Dataverse denied access. Check the account's security roles.",
                    System.Net.HttpStatusCode.TooManyRequests => "Dataverse throttled the request. Wait, then retry.",
                    _ => response.Message
                },
                HttpStatus = (int)response.Status, CorrelationId = response.CorrelationId, ProviderCode = response.ErrorCode
            },
            DataverseNetworkException { TimedOut: true } => detail with { Code = "timeout", Message = exception.Message },
            DataverseNetworkException => detail with { Code = "network", Message = exception.Message },
            AuthenticationFailureException failure => detail with
            {
                Code = "authenticationFailed", Message = exception.Message,
                ProviderCode = failure.Provider?.Code, CorrelationId = failure.Provider?.CorrelationId
            },
            ConnectionException => detail with { Code = "connection", Message = exception.Message },
            OperationCanceledException when token.IsCancellationRequested || exception is SignInCancelledException =>
                detail with { Code = "cancelled", Message = "The operation was cancelled." },
            OperationCanceledException => detail with { Code = "timeout", Message = "The operation timed out." },
            HttpRequestException or IOException => detail with { Code = "transport", Message = "An HTTP or local streaming connection failed." },
            _ => detail with { Code = "internal", Message = "The backend could not complete this operation." }
        };
    }

    private async Task<BackendEvent> DispatchAsync(BackendRequest request, RequestState state, Func<BackendEvent, Task> emit,
        CancellationToken token)
    {
        var result = new BackendEvent(request.Id, "complete");
        switch (request.Operation)
        {
            case "profiles.list": return result with { Catalog = BackendCatalog.From(await profiles.ReadCatalogAsync(token)) };
            case "profiles.use":
                await profiles.SetCurrentAsync(await FindAsync(request, state, token), token);
                return result;
            case "profiles.save":
                var saved = Array.ConvertAll(request.Profiles ?? throw MissingFields(), row => new ProfileRow(row.Id, row.ToProfile()));
                await profiles.SaveAsync(request.Revision ?? throw MissingFields(), saved, request.CurrentIndex, token);
                return result;
            case "profiles.import":
                var imported = NewProfiles(request);
                await profiles.ImportAsync(imported, CurrentName(imported, request), token);
                return result;
            case "profiles.importVsix":
                var legacy = NewProfiles(request);
                var renamed = await profiles.ImportVsixAsync(Required(request.ImportSource), legacy, CurrentName(legacy, request), token);
                return result with { RenamedProfiles = renamed, Catalog = BackendCatalog.From(await profiles.ReadCatalogAsync(token)) };
            case "profiles.test":
                var draft = request.Profile ?? throw MissingFields();
                var method = request.SignInMethod is null ? (InteractiveSignInMethod?)null : ParseMethod(request.SignInMethod);
                var identity = await testProfile(draft, method, Owner(request),
                    message => emit(new(request.Id, "instruction") { Message = message }), token);
                return result with { Identity = identity };
            case "auth.signIn":
                var signInProfile = await FindAsync(request, state, token);
                await connections.SignInAsync(signInProfile, ParseMethod(request.SignInMethod), Owner(request),
                    message => emit(new(request.Id, "instruction") { Message = message }), token);
                // Return the new binding so the host needs no follow-up identity request.
                var signedIn = await connections.PrepareAsync(signInProfile, token);
                return result with { Binding = signedIn.Binding.ToString(), Account = signedIn.Account };
            case "auth.signOut":
                await connections.SignOutAsync(await FindAsync(request, state, token), token);
                return result;
            case "auth.prepare":
                var prepared = await FindAsync(request, state, token);
                var (binding, account) = await connections.PrepareAsync(prepared, token);
                return result with
                {
                    Binding = binding.ToString(), Account = account,
                    Identity = request.Verify ? await connections.VerifyAsync(prepared, binding, token) : null
                };
            case "http.send":
                await SendAsync(request, await FindAsync(request, state, token), emit, token);
                return result;
            case "sql.template":
                return result with { SqlTemplate = SqlExplorerDrop.CreateQuery(Required(request.Table), request.PrimaryColumn,
                    request.NewLine ?? Environment.NewLine) ?? throw new ConnectionConfigurationException("Expected a Dataverse table and primary column.") };
            case "sql.plan":
                var sql = Required(request.Sql);
                try
                {
                    var query = SqlQueryService.ParseAndValidate(sql);
                    var sqlProfile = await FindAsync(request, state, token);
                    var metadataSession = connections.OpenMetadataSession(sqlProfile, token);
                    if (request.SqlCodeGeneration)
                        return result with { SqlCodePlan = await SqlQueryService.PrepareCodeValidatedAsync(sql, query, metadataSession, token) };
                    var plan = await SqlQueryService.PrepareValidatedAsync(sql, query, metadataSession, token, request.SqlParameters);
                    if (!request.SqlFormatFetchXml && plan.Columns.Any(column => column.Type == "MultiSelectPicklist"))
                    {
                        var labels = new Dictionary<DataverseChoiceColumn, Dictionary<string, string>>();
                        var output = (SqlOutputColumn[])plan.Columns.Clone();
                        for (int i = 0; i < output.Length; i++)
                        {
                            if (output[i].Type != "MultiSelectPicklist") continue;
                            var key = new DataverseChoiceColumn(
                                output[i].SourceTable ?? throw new ConnectionConfigurationException("Missing SQL choice source table."),
                                output[i].SourceName ?? throw new ConnectionConfigurationException("Missing SQL choice source column."));
                            if (!labels.TryGetValue(key, out var options))
                            {
                                var metadataOptions = await metadataSession.GetChoiceOptionsAsync(
                                    key.Table, key.Column, DataverseChoiceKind.MultiSelectPicklist);
                                options = new(metadataOptions.Count, StringComparer.Ordinal);
                                foreach (var option in metadataOptions)
                                    options.TryAdd(option.Value.ToString(CultureInfo.InvariantCulture), option.Label);
                                labels.Add(key, options);
                            }
                            output[i] = output[i] with { ChoiceLabels = options };
                        }
                        plan = plan with { Columns = output };
                    }
                    if (request.SqlFormatFetchXml)
                    {
                        var xml = XrmTools.FetchXml.FetchXmlRun.Serialize(
                            XElement.Parse(plan.Translation.FetchXml, LoadOptions.PreserveWhitespace), indent: true);
                        if (plan.Having is not null)
                        {
                            var note = new XComment(" HAVING runs in Xrm Tools after Dataverse returns the aggregates." + Environment.NewLine +
                                "     Running this FetchXML alone returns groups before that filter." + Environment.NewLine +
                                "     Use Explain to see the full plan. ");
                            xml = note + Environment.NewLine + xml;
                        }
                        if (plan.Translation.Window is { } window)
                            xml = $"<!-- OFFSET {window.Offset} FETCH NEXT {window.Fetch}: Xrm Tools skips and limits rows client-side; this XML alone does not represent the SQL window. Paging attributes are added at execution. -->"
                                + Environment.NewLine + xml;
                        plan = plan with { Translation = plan.Translation with { FetchXml = xml } };
                    }
                    return result with { SqlPlan = plan, SqlExplanation = plan.Explain(sqlProfile.Name) };
                }
                catch (DataverseSqlException error)
                {
                    var (line, character) = SqlTextPosition.Get(sql, error.Offset);
                    var documentLine = line + 1L + Math.Max(0, request.SqlLineOffset);
                    var documentColumn = character + 1L + (line == 0 ? Math.Max(0, request.SqlCharacterOffset) : 0);
                    throw new ConnectionConfigurationException($"SQL ({documentLine},{documentColumn}): {error.Message}");
                }
            case "sql.page":
                var pageProfile = await FindAsync(request, state, token);
                using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    deadline.CancelAfter(TimeSpan.FromMinutes(5));
                    var pageToken = deadline.Token;
                    var fetchXml = Required(request.FetchXml);
                    var project = SqlPreparedQuery.CreateProjection(fetchXml,
                        request.SqlColumns ?? request.Columns?.Select(name => new SqlOutputColumn(name, "")).ToArray()
                            ?? throw new ConnectionConfigurationException("Expected SQL output columns."));
                    var page = await new FetchXml.FetchXmlQueryClient(connections, pageProfile).FetchPageAsync(
                        Required(request.EntitySet), fetchXml, pageToken, preserveDecimals: true);
                    var rows = project(page.Rows);
                    var payload = new Newtonsoft.Json.Linq.JObject
                    {
                        ["rows"] = rows, ["more"] = page.More, ["cookie"] = page.Cookie
                    };
                    await SendDownloadAsync(request.Id, 200, new() { ["Content-Type"] = ["application/json"] }, async destination =>
                    {
                        await using var text = new StreamWriter(destination, leaveOpen: true);
                        using var writer = new Newtonsoft.Json.JsonTextWriter(text) { CloseOutput = false };
                        await payload.WriteToAsync(writer, pageToken);
                        await text.FlushAsync(pageToken);
                    }, emit, pageToken);
                }
                return result;
            case "explorer.tableMetadata":
                var metadataProfile = await FindAsync(request, state, token);
                await SendExplorerAsync(request.Id, ExplorerMetadataJson.Default.DataverseTableMetadata,
                    ct => ExplorerTableMetadataReader.ReadAsync(connections, metadataProfile, Required(request.Table), ct), emit, token);
                return result;
            case "explorer.tableChildren":
                var childrenProfile = await FindAsync(request, state, token);
                await SendExplorerAsync(request.Id, ExplorerMetadataJson.Default.ExplorerTableChildren,
                    ct => ExplorerTableMetadataReader.ReadChildrenAsync(connections, childrenProfile, Required(request.Table), ct), emit, token);
                return result;
            case "explorer.tables":
                var listProfile = await FindAsync(request, state, token);
                await SendExplorerAsync(request.Id, ExplorerMetadataJson.Default.ExplorerTableArray,
                    ct => ExplorerTableMetadataReader.ListAsync(connections, listProfile, request.Table, request.SolutionId, ct), emit, token);
                return result;
            case "explorer.solutions":
                var solutionProfile = await FindAsync(request, state, token);
                await SendExplorerAsync(request.Id, ExplorerMetadataJson.Default.ExplorerSolutionArray,
                    ct => ExplorerTableMetadataReader.ListSolutionsAsync(connections, solutionProfile, ct), emit, token);
                return result;
            default: throw new ConnectionConfigurationException("Unknown backend operation.");
        }
    }

    private async Task SendAsync(BackendRequest message, EnvironmentProfile profile, Func<BackendEvent, Task> emit,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        var token = deadline.Token;
        var path = Required(message.Path);
        OperationBinding? binding = null;
        if (message.Binding is not null)
            binding = OperationBinding.TryParse(message.Binding, out var parsed) ? parsed
                : throw new ConnectionConfigurationException("The operation binding is invalid. Prepare the operation again.");
        if (!Uri.TryCreate(path, UriKind.Relative, out var relative) ||
            !path.StartsWith(DataverseWebApi.ApiRoot, StringComparison.Ordinal))
            throw new ConnectionConfigurationException("Use a relative Dataverse Web API request path.");
        using var request = new HttpRequestMessage(HttpMethod.Parse(Required(message.Method)), relative);

        if (message.ContentLength is < 0 || (!message.Upload && message.ContentLength is not null))
            throw new ConnectionConfigurationException("Content length is optional and applies to uploads only.");

        var uploadName = NewPipeName();
        using var upload = message.Upload ? OpenPipe(uploadName, PipeDirection.In) : null;
        if (upload is not null)
        {
            request.Content = new StreamContent(upload, CopyBufferSize);
            request.Content.Headers.ContentLength = message.ContentLength;
        }
        ApplyHeaders(request, message.Headers);
        async Task ConnectUploadAsync()
        {
            await emit(new(message.Id, "upload") { Pipe = uploadName });
            await upload!.WaitForConnectionAsync(token);
        }

        using var response = binding is { } bound
            ? await connections.SendAsync(profile, request, bound, upload is null ? null : ConnectUploadAsync, token)
            : await connections.SendAsync(profile, request, token, null, upload is null ? null : ConnectUploadAsync);
        var headers = response.Headers.Concat(response.Content.Headers)
            .GroupBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.SelectMany(pair => pair.Value).ToArray(), StringComparer.OrdinalIgnoreCase);
        var hasBody = request.Method != HttpMethod.Head && response.Content.Headers.ContentLength != 0 &&
            (int)response.StatusCode is not (204 or 205 or 304);
        await SendDownloadAsync(message.Id, (int)response.StatusCode, headers, hasBody ? CopyBodyAsync : null, emit, token);

        async Task CopyBodyAsync(Stream destination)
        {
            await using var body = await response.Content.ReadAsStreamAsync(token);
            await body.CopyToAsync(destination, CopyBufferSize, token);
        }
    }

    private async Task SendExplorerAsync<T>(Guid id, JsonTypeInfo<T> type, Func<CancellationToken, Task<T>> read,
        Func<BackendEvent, Task> emit, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        var token = deadline.Token;
        var metadata = await read(token);
        await SendDownloadAsync(id, 200, new() { ["Content-Type"] = ["application/json"] },
            destination => JsonSerializer.SerializeAsync(destination, metadata, type, token), emit, token);
    }

    private async Task SendDownloadAsync(Guid id, int status, Dictionary<string, string[]> headers,
        Func<Stream, Task>? writeBody, Func<BackendEvent, Task> emit, CancellationToken token)
    {
        var downloadName = writeBody is not null ? NewPipeName() : null;
        using var download = downloadName is null ? null : OpenPipe(downloadName, PipeDirection.Out);
        await emit(new(id, "headers") { Status = status, Headers = headers, Pipe = downloadName });
        if (download is not null)
        {
            await download.WaitForConnectionAsync(token);
            await writeBody!(download);
        }
    }

    private static void ApplyHeaders(HttpRequestMessage request, Dictionary<string, string[]>? headers)
    {
        if (headers is null)
            return;
        foreach (var (name, values) in headers)
        {
            if (ForbiddenHeaders.Contains(name) || values is null || values.Any(value => value is null || value.Contains('\r') || value.Contains('\n')) ||
                (!request.Headers.TryAddWithoutValidation(name, values) &&
                 (request.Content is null || !request.Content.Headers.TryAddWithoutValidation(name, values))))
                throw new ConnectionConfigurationException("A request header is invalid or managed by the backend.");
        }
    }

    private static readonly HashSet<string> ForbiddenHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization", "Proxy-Authorization", "Host", "Content-Length", "Connection", "Transfer-Encoding",
        "Keep-Alive", "Upgrade", "TE", "Trailer", "Expect"
    };

    private async Task<EnvironmentProfile> FindAsync(BackendRequest request, RequestState state, CancellationToken token)
    {
        var id = request.ProfileId is { } value && value != Guid.Empty ? value : throw MissingFields();
        var profile = await profiles.FindAsync(id, token) ?? throw new ProfileNotFoundException(id.ToString("D"));
        if (request.OrganizationUrl is not null && EnvironmentProfile.ParseOrganizationUrl(request.OrganizationUrl) != profile.OrganizationUrl)
            throw new ProfileConflictException("The environment URL changed. Select the environment again.");
        state.Profile = profile;
        return profile;
    }

    // Imported rows are always new profiles. A row ID would claim an identity the request cannot own.
    private static EnvironmentProfile[] NewProfiles(BackendRequest request) =>
        Array.ConvertAll(request.Profiles ?? throw MissingFields(), row => row.Id is null ? row.ToProfile()
            : throw new ConnectionConfigurationException("Imported profiles cannot carry saved identities."));

    private static string? CurrentName(EnvironmentProfile[] profiles, BackendRequest request) =>
        request.CurrentIndex is not { } index ? null
            : (uint)index < (uint)profiles.Length ? profiles[index].Name : throw MissingFields();

    private async Task EmitAsync(TextWriter output, BackendEvent message, CancellationToken token)
    {
        var line = JsonSerializer.Serialize(message, BackendJson.Default.BackendEvent);
        await outputLock.WaitAsync(token);
        try
        {
            await output.WriteLineAsync(line.AsMemory(), token);
            await output.FlushAsync(token);
        }
        finally { outputLock.Release(); }
    }

    internal static InteractiveSignInMethod ParseMethod(string? value) => value switch
    {
        null or "auto" => InteractiveSignInMethod.Automatic,
        "browser" => InteractiveSignInMethod.Browser,
        "device-code" => InteractiveSignInMethod.DeviceCode,
        "wam" => InteractiveSignInMethod.Wam,
        _ => throw new ConnectionConfigurationException("Unknown sign-in method.")
    };

    private static nint Owner(BackendRequest request) => checked((nint)(request.OwnerWindow ?? 0));
    private static string NewPipeName() => "xrmtools-" + Guid.NewGuid().ToString("N");
    private NamedPipeServerStream OpenPipe(string name, PipeDirection direction) =>
        openPipe?.Invoke(name, direction) ?? new(name, direction, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private static string Required(string? value) => !string.IsNullOrWhiteSpace(value) ? value : throw MissingFields();
    private static ConnectionConfigurationException MissingFields() => new("A required request field is missing.");

    private sealed class RequestState
    {
        public readonly DispatchEvidence Evidence = new();
        public EnvironmentProfile? Profile;
    }

    private sealed class PendingOperation(CancellationToken lifetime) : IDisposable
    {
        private readonly CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        public CancellationToken Token => cancellation.Token;
        public Task Completion { get; set; } = Task.CompletedTask;
        public void Cancel() { try { cancellation.Cancel(); } catch (ObjectDisposedException) { } }
        public void Dispose() => cancellation.Dispose();
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(BackendRequest))]
[JsonSerializable(typeof(BackendEvent))]
[JsonSerializable(typeof(BackendCatalog))]
internal sealed partial class BackendJson : JsonSerializerContext;
