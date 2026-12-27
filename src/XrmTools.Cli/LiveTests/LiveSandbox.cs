using System.Diagnostics;
using System.Net;
using System.Text.Json;
using XrmTools.Connections;

namespace XrmTools.Cli.LiveTests;

/// <summary>
/// Shared live context. Initialization is fail-closed: credentials, the organization identity and the isolated
/// CLI profile are all verified before any test runs, and a failure stops the whole assembly.
/// </summary>
public sealed class LiveSandbox : IAsyncLifetime
{
    private readonly List<DirectoryInfo> directories = [];
    private HttpClient? http;
    private LiveHttpRecorder? recorder;
    private string? secret;

    public LiveHttpRecorder Recorder => recorder ?? throw NotInitialized();
    public HttpClient Http => http ?? throw NotInitialized();
    public EnvironmentProfile Profile { get; private set; } = null!;
    internal BackendConnections Connections { get; private set; } = null!;
    /// <summary>Isolated CLI data directory containing the verified <see cref="LiveSettings.ProfileName"/> profile.</summary>
    public string CliHome { get; private set; } = null!;
    public WhoAmIResult Identity { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        if (!LiveSettings.Enabled)
            return;

        LoadCredentials();
        recorder = new LiveHttpRecorder(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All
        }, LiveSettings.OrganizationUrl);
        http = new HttpClient(recorder) { Timeout = TimeSpan.FromMinutes(2) };
        var app = AppCredentialConfiguration.CreateProfile(AppCredentialKind.ClientSecret, LiveSettings.CredentialPrefix);
        Profile = new EnvironmentProfile(LiveSettings.ProfileName, LiveSettings.OrganizationUrl, app);
        Connections = new BackendConnections(http,
            _ => throw new LiveSafetyException("Live tests use app-only authentication; interactive sign-in is not allowed."));

        var token = TestContext.Current.CancellationToken;
        await VerifyOrganizationAsync(token);

        CliHome = CreateHome();
        var add = await RunCliAsync(["env", "add", LiveSettings.ProfileName, "--url", LiveSettings.OrganizationUrl.AbsoluteUri,
            "--auth", "client-secret", "--credentials", LiveSettings.CredentialPrefix, "-f", "json"]);
        if (add.ExitCode != 0)
            throw new LiveSafetyException($"Could not create the isolated CLI profile (exit {add.ExitCode}).");
        var whoami = await RunCliAsync(["env", "whoami", "--env", LiveSettings.ProfileName, "-f", "json"]);
        using var document = whoami.ExitCode == 0 ? JsonDocument.Parse(whoami.Output) : null;
        if (document is null || document.RootElement.GetProperty("organizationId").GetGuid() != LiveSettings.OrganizationId)
            throw new LiveSafetyException("The CLI profile did not resolve the expected Dataverse organization.");
    }

    /// <summary>Loads the test credentials into this process from the user scope when absent. Values are never written out.</summary>
    private void LoadCredentials()
    {
        foreach (var name in LiveSettings.CredentialVariables)
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrWhiteSpace(value) && OperatingSystem.IsWindows())
            {
                value = Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User);
                if (!string.IsNullOrWhiteSpace(value))
                    Environment.SetEnvironmentVariable(name, value);
            }
            if (string.IsNullOrWhiteSpace(value))
                throw new LiveSafetyException($"{name} is not set. Live tests were requested with {LiveSettings.OptInVariable}=1, so they fail instead of skipping.");
        }
        secret = Environment.GetEnvironmentVariable(LiveSettings.CredentialPrefix + "_CLIENT_SECRET");
    }

    /// <summary>Confirms both the organization ID and the organization's own web application URL before any other request.</summary>
    private async Task VerifyOrganizationAsync(CancellationToken token)
    {
        using (var whoami = await GetJsonAsync("WhoAmI", token))
        {
            var organization = whoami.RootElement.GetProperty("OrganizationId").GetGuid();
            if (organization != LiveSettings.OrganizationId)
                throw new LiveSafetyException($"WhoAmI returned organization {organization:D}; expected {LiveSettings.OrganizationId:D}.");
            Identity = new(whoami.RootElement.GetProperty("UserId").GetGuid(),
                whoami.RootElement.GetProperty("BusinessUnitId").GetGuid(), organization);
        }

        using var current = await GetJsonAsync(
            "RetrieveCurrentOrganization(AccessType=@p)?@p=Microsoft.Dynamics.CRM.EndpointAccessType'Default'", token);
        var detail = current.RootElement.GetProperty("Detail");
        if (detail.GetProperty("OrganizationId").GetGuid() != LiveSettings.OrganizationId)
            throw new LiveSafetyException("RetrieveCurrentOrganization returned an unexpected organization ID.");
        var endpoints = detail.GetProperty("Endpoints");
        var keys = endpoints.GetProperty("Keys").EnumerateArray().Select(key => key.GetString()).ToArray();
        var values = endpoints.GetProperty("Values").EnumerateArray().Select(value => value.GetString()).ToArray();
        var index = Array.IndexOf(keys, "WebApplication");
        if (index < 0 || index >= values.Length || !Uri.TryCreate(values[index], UriKind.Absolute, out var web) ||
            !string.Equals(web.Host, LiveSettings.OrganizationUrl.Host, StringComparison.OrdinalIgnoreCase))
            throw new LiveSafetyException($"The organization does not report {LiveSettings.OrganizationUrl} as its web application URL.");
    }

    public async Task<JsonDocument> GetJsonAsync(string relativePath, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(DataverseWebApi.ApiRoot + relativePath, UriKind.Relative));
        using var response = await Connections.SendAsync(Profile, request, token, expectedPrincipal: null, readyToSend: null);
        if (!response.IsSuccessStatusCode)
            throw new LiveSafetyException($"GET {relativePath.Split('?')[0]} failed with HTTP {(int)response.StatusCode}.");
        await using var body = await response.Content.ReadAsStreamAsync(token);
        return await JsonDocument.ParseAsync(body, cancellationToken: token);
    }

    public LiveOperation Measure(string operation) => new(Recorder, operation);

    /// <summary>Creates an empty private CLI data directory under the temporary folder.</summary>
    public string CreateHome()
    {
        var directory = Directory.CreateTempSubdirectory("xrmtools-live-");
        lock (directories) directories.Add(directory);
        return directory.FullName;
    }

    /// <summary>
    /// Runs the real CLI executable with an isolated <c>XRMTOOLS_HOME</c>. Inherited XRMTOOLS_* settings are removed so the
    /// developer's selected environment, client and tenant can never apply; only the test credentials are passed on.
    /// </summary>
    public async Task<CliRun> RunCliAsync(IReadOnlyList<string> arguments, string? home = null, string? operation = null)
    {
        home ??= CliHome;
        if (!Path.GetFullPath(home).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase))
            throw new LiveSafetyException("Live CLI runs must use an isolated temporary XRMTOOLS_HOME.");

        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "xrmtools.exe" : "xrmtools"))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false
        };
        foreach (var name in start.Environment.Keys.Where(name => name.StartsWith("XRMTOOLS_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(name);
        foreach (var name in LiveSettings.CredentialVariables)
            start.Environment[name] = Environment.GetEnvironmentVariable(name);
        start.Environment["XRMTOOLS_HOME"] = home;
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        var token = TestContext.Current.CancellationToken;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var started = Stopwatch.GetTimestamp();
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Failed to start the CLI.");
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        var run = new CliRun(process.ExitCode, await output, await error, Stopwatch.GetElapsedTime(started));
        AssertRedacted(run.Output);
        AssertRedacted(run.Error);
        LiveMetrics.Write(new(operation ?? string.Join(' ', arguments.TakeWhile(argument => !argument.StartsWith('-')).Take(2)),
            "cli", run.Elapsed.TotalMilliseconds, ExitCode: run.ExitCode, CommandMs: ReadCommandDuration(run)));
        return run;
    }

    /// <summary>The CLI's own <c>meta.durationMs</c>, which excludes process start-up and shutdown.</summary>
    private static double? ReadCommandDuration(CliRun run)
    {
        if (run.ExitCode != 0 || !run.Output.StartsWith("{\"data\"", StringComparison.Ordinal))
            return null;
        using var document = JsonDocument.Parse(run.Output);
        return document.RootElement.GetProperty("meta").TryGetProperty("durationMs", out var duration) ? duration.GetDouble() : null;
    }

    /// <summary>Fails if text contains the client secret, a bearer token or a JWT.</summary>
    public void AssertRedacted(string text)
    {
        if (!string.IsNullOrEmpty(secret) && text.Contains(secret, StringComparison.Ordinal))
            throw new LiveSafetyException("Output contained the client secret.");
        if (text.Contains("Bearer ", StringComparison.OrdinalIgnoreCase) || text.Contains("eyJ0eX", StringComparison.Ordinal) ||
            text.Contains("eyJhbG", StringComparison.Ordinal))
            throw new LiveSafetyException("Output contained an access token.");
    }

    /// <summary>Fails if any file under the directory contains the client secret or an access token.</summary>
    public void AssertDirectoryRedacted(string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            string text;
            try { text = File.ReadAllText(file); }
            catch (IOException) { continue; }
            AssertRedacted(text);
        }
    }

    public ValueTask DisposeAsync()
    {
        http?.Dispose();
        lock (directories)
        {
            foreach (var directory in directories)
            {
                try { directory.Delete(recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        return ValueTask.CompletedTask;
    }

    private static InvalidOperationException NotInitialized() => new("The live sandbox is not initialized.");
}

public sealed record CliRun(int ExitCode, string Output, string Error, TimeSpan Elapsed)
{
    public JsonDocument Json() => JsonDocument.Parse(Output);

    /// <summary>The structured stderr failure written for JSON output.</summary>
    public JsonElement ErrorJson()
    {
        var line = Error.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Last();
        using var document = JsonDocument.Parse(line);
        return document.RootElement.GetProperty("error").Clone();
    }
}
