using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Xml.Linq;
using XrmTools.Connections;
using XrmTools.Environments;
using XrmTools.Cli.Sql;
using XrmTools.Sql;

namespace XrmTools.Cli;

internal sealed record BackendRequest
{
    public Guid Id { get; init; }
    public string? Operation { get; init; }
    public string? Environment { get; init; }
    public string? NewName { get; init; }
    public string? ImportSource { get; init; }
    public string? OrganizationUrl { get; init; }
    public EnvironmentProfile? Profile { get; init; }
    public EnvironmentProfile[]? Profiles { get; init; }
    public Guid? Revision { get; init; }
    public string? Current { get; init; }
    public string? SignInMethod { get; init; }
    public string? ExpectedPrincipal { get; init; }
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
    public string? Pipe { get; init; }
    public int? Status { get; init; }
    public Dictionary<string, string[]>? Headers { get; init; }
    public ProfileCatalog? Catalog { get; init; }
    public EnvironmentProfile? Profile { get; init; }
    public WhoAmIResult? Identity { get; init; }
    public string? Principal { get; init; }
    public string? Environment { get; init; }
    public AppSecretReference? CredentialReference { get; init; }
    public string[]? RenamedProfiles { get; init; }
    public SqlPreparedQuery? SqlPlan { get; init; }
    public SqlExplanation? SqlExplanation { get; init; }
    public SqlCodeGenerationPlan? SqlCodePlan { get; init; }
    public string? SqlTemplate { get; init; }
}

internal sealed class BackendServer(FileEnvironmentProfileStore profiles, BackendConnections connections,
    Func<EnvironmentProfile, InteractiveSignInMethod?, nint, Func<string, Task>, CancellationToken, Task<WhoAmIResult>> testProfile,
    Func<string, PipeDirection, NamedPipeServerStream>? openPipe = null)
{
    private const int MaxConcurrentOperations = 32;
    private const int CopyBufferSize = 64 * 1024;
    private readonly ConcurrentDictionary<Guid, PendingOperation> active = new();
    private readonly SemaphoreSlim outputLock = new(1, 1);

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
        try
        {
            var final = await DispatchAsync(request, message => EmitAsync(output, message, lifetime), pending.Token);
            await EmitAsync(output, final, lifetime);
        }
        catch (Exception exception)
        {
            var (code, message) = exception switch
            {
                SignInRequiredException => ("signInRequired", "Sign in to this environment and retry."),
                WamSignInException => ("wamUnavailable", exception.Message),
                MissingAppCredentialException => ("missingCredential", exception.Message),
                ConnectionConfigurationException => ("configuration", exception.Message),
                ConnectionException => ("connection", exception.Message),
                OperationCanceledException when pending.Token.IsCancellationRequested || exception is SignInCancelledException => ("cancelled", "The operation was cancelled."),
                OperationCanceledException => ("timeout", "The operation timed out."),
                HttpRequestException or IOException => ("transport", "An HTTP or local streaming connection failed."),
                _ => ("internal", "The backend could not complete this operation.")
            };
            if (!lifetime.IsCancellationRequested)
            {
                try
                {
                    await EmitAsync(output, new(request.Id, "error")
                    {
                        Code = code, Message = message, Environment = request.Environment ?? request.Profile?.Name,
                        CredentialReference = (exception as MissingAppCredentialException)?.Reference
                    }, lifetime);
                }
                catch (Exception error) when (error is IOException || lifetime.IsCancellationRequested) { }
            }
        }
        finally
        {
            active.TryRemove(request.Id, out _);
            pending.Dispose();
        }
    }

    private async Task<BackendEvent> DispatchAsync(BackendRequest request, Func<BackendEvent, Task> emit, CancellationToken token)
    {
        var result = new BackendEvent(request.Id, "complete");
        switch (request.Operation)
        {
            case "hello": return result with { Version = 1 };
            case "profiles.list": return result with { Catalog = await profiles.ReadCatalogAsync(token) };
            case "profiles.resolveUrl":
                var url = EnvironmentProfile.ParseOrganizationUrl(request.OrganizationUrl);
                var catalog = await profiles.ReadCatalogAsync(token);
                return result with { Profile = Array.Find(catalog.Profiles, profile => profile.OrganizationUrl == url) };
            case "profiles.use":
                await profiles.SetCurrentAsync(await FindAsync(request, token), token);
                return result;
            case "profiles.rename":
                await profiles.RenameAsync(Required(request.Environment), Required(request.NewName), token);
                return result;
            case "profiles.save":
                await profiles.SaveAsync(request.Revision ?? throw MissingFields(), request.Profiles ?? throw MissingFields(), request.Current, token);
                return result;
            case "profiles.import":
                await profiles.ImportAsync(request.Profiles ?? throw MissingFields(), request.Current, token);
                return result;
            case "profiles.importVsix":
                var renamed = await profiles.ImportVsixAsync(Required(request.ImportSource), request.Profiles ?? throw MissingFields(), request.Current, token);
                return result with { RenamedProfiles = renamed, Catalog = await profiles.ReadCatalogAsync(token) };
            case "profiles.test":
                var draft = request.Profile ?? throw MissingFields();
                var method = request.SignInMethod is null ? (InteractiveSignInMethod?)null : ParseMethod(request.SignInMethod);
                var identity = await testProfile(draft, method, Owner(request),
                    message => emit(new(request.Id, "instruction") { Message = message }), token);
                return result with { Identity = identity };
            case "auth.signIn":
                await connections.SignInAsync(await FindAsync(request, token), ParseMethod(request.SignInMethod), Owner(request),
                    message => emit(new(request.Id, "instruction") { Message = message }), token);
                return result;
            case "auth.signOut":
                await connections.SignOutAsync(await FindAsync(request, token), token);
                return result;
            case "auth.identity":
                var lease = await connections.GetTokenLeaseAsync(await FindAsync(request, token), token);
                return result with { Principal = lease.Principal };
            case "http.send":
                await SendAsync(request, await FindAsync(request, token), emit, token);
                return result;
            case "sql.template":
                return result with { SqlTemplate = SqlExplorerDrop.CreateQuery(Required(request.Table), request.PrimaryColumn,
                    request.NewLine ?? Environment.NewLine) ?? throw new ConnectionConfigurationException("Expected a Dataverse table and primary column.") };
            case "sql.plan":
                var sql = Required(request.Sql);
                try
                {
                    var query = DataverseSqlCompiler.Parse(sql);
                    DataverseSqlCompiler.ValidateQualifiers(query);
                    var sqlProfile = await FindAsync(request, token);
                    Task<ExplorerTableMetadata> LoadAsync(string name, CancellationToken ct) =>
                        ExplorerTableMetadataReader.ReadAsync(connections, sqlProfile, name, ct, includeAttributeTypeName: true);
                    Task<IReadOnlyDictionary<string, string?>> LoadDatesAsync(string name, CancellationToken ct) =>
                        ExplorerTableMetadataReader.ReadDateBehaviorsAsync(connections, sqlProfile, name, ct);
                    Task<IReadOnlyDictionary<string, int?>> LoadLengthsAsync(string name, CancellationToken ct) =>
                        ExplorerTableMetadataReader.ReadStringLengthsAsync(connections, sqlProfile, name, ct);
                    if (request.SqlCodeGeneration)
                        return result with { SqlCodePlan = await SqlQueryService.PrepareCodeAsync(sql, query, LoadAsync, token, LoadDatesAsync, LoadLengthsAsync) };
                    var plan = await SqlQueryService.PrepareAsync(sql, query, LoadAsync, token, request.SqlParameters, LoadDatesAsync, LoadLengthsAsync);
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
                                options = (await DataverseChoiceOptions.LoadAsync(connections, sqlProfile, key,
                                    "MultiSelectPicklistAttributeMetadata", token)).Labels();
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
                var pageProfile = await FindAsync(request, token);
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
                var metadataProfile = await FindAsync(request, token);
                await SendExplorerAsync(request.Id, ExplorerMetadataJson.Default.ExplorerTableMetadata,
                    ct => ExplorerTableMetadataReader.ReadAsync(connections, metadataProfile, Required(request.Table), ct), emit, token);
                return result;
            case "explorer.tableChildren":
                var childrenProfile = await FindAsync(request, token);
                await SendExplorerAsync(request.Id, ExplorerMetadataJson.Default.ExplorerTableChildren,
                    ct => ExplorerTableMetadataReader.ReadChildrenAsync(connections, childrenProfile, Required(request.Table), ct), emit, token);
                return result;
            case "explorer.tables":
                var listProfile = await FindAsync(request, token);
                await SendExplorerAsync(request.Id, ExplorerMetadataJson.Default.ExplorerTableArray,
                    ct => ExplorerTableMetadataReader.ListAsync(connections, listProfile, request.Table, request.SolutionId, ct), emit, token);
                return result;
            case "explorer.solutions":
                var solutionProfile = await FindAsync(request, token);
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

        using var response = await connections.SendAsync(profile, request, token, message.ExpectedPrincipal,
            upload is null ? null : ConnectUploadAsync);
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

    private async Task<EnvironmentProfile> FindAsync(BackendRequest request, CancellationToken token)
    {
        var profile = await profiles.FindAsync(Required(request.Environment), token)
            ?? throw new ConnectionConfigurationException("The named environment does not exist.");
        if (request.OrganizationUrl is not null && EnvironmentProfile.ParseOrganizationUrl(request.OrganizationUrl) != profile.OrganizationUrl)
            throw new ConnectionConfigurationException("The environment URL changed. Select the environment again.");
        return profile;
    }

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
internal sealed partial class BackendJson : JsonSerializerContext;
