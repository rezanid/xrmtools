using System.Diagnostics;
using XrmTools.Connections;

namespace XrmTools.Cli.Tests;

public sealed class ProcessTests(ITestOutputHelper log)
{
    [Fact]
    public async Task ExecutableReportsClosedStdoutPipe()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "xrmtools.exe"))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in new[] { "--help", "-f", "json" })
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Failed to start CLI.");
        process.StandardOutput.Dispose();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            Assert.Equal(1, process.ExitCode);
            Assert.Contains("output.broken_pipe", await process.StandardError.ReadToEndAsync(timeout.Token));
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public async Task ExecutableDiscoveryWorksWithAnUnusableProfileDirectory()
    {
        var help = await RunProcessAsync("relative-home", "--help", "-f", "json");
        Assert.Equal(0, help.Code);
        Assert.Empty(help.Error);
        using var discovery = System.Text.Json.JsonDocument.Parse(help.Output);
        Assert.Equal("xrmtools", discovery.RootElement.GetProperty("name").GetString());

        var schema = await RunProcessAsync("relative-home", "sql", "run", "--schema");
        Assert.Equal(0, schema.Code);
        Assert.Empty(schema.Error);
        using var schemas = System.Text.Json.JsonDocument.Parse(schema.Output);
        Assert.Equal("array", schemas.RootElement.GetProperty("output").GetProperty("$defs")
            .GetProperty("json").GetProperty("type").GetString());
    }

    [Fact]
    public async Task SqlValidationAcceptsInlineQueryAndRedirectedStdin()
    {
        using var data = new TemporaryDirectory();
        const string query = "SELECT name FROM account";
        var inline = await RunProcessAsync(data.Path, "sql", "validate", "-q", query);
        var stdin = await RunProcessWithInputAsync(data.Path, null, query, "sql", "validate", "-");
        Assert.Equal(0, inline.Code);
        Assert.Empty(inline.Error);
        Assert.Contains("SQL syntax is valid", inline.Output);
        Assert.Equal(inline, stdin);
    }

    [Fact]
    public async Task RealExecutablePersistsProfilesAndSeparatesOutputStreams()
    {
        using var data = new TemporaryDirectory();
        var help = await RunProcessAsync(data.Path, "--help");
        Assert.Equal(0, help.Code);
        Assert.Contains("Connections:", help.Output);
        Assert.Empty(help.Error);

        var add = await RunProcessAsync(data.Path, "env", "add", "dev", "--url", "https://contoso.crm.dynamics.com");
        Assert.Equal(0, add.Code);
        Assert.Contains("Added dev", add.Output);
        Assert.Empty(add.Error);

        var list = await RunProcessAsync(data.Path, "env", "list");
        Assert.Equal(0, list.Code);
        using var profiles = System.Text.Json.JsonDocument.Parse(list.Output);
        Assert.Equal("dev", profiles.RootElement[0].GetProperty("name").GetString());
        Assert.True(profiles.RootElement[0].GetProperty("isCurrent").GetBoolean());
        Assert.Equal(3, profiles.RootElement[0].EnumerateObject().Count());
        Assert.Empty(list.Error);

        var selected = await RunProcessAsync(data.Path, "env", "use", "DEV");
        Assert.Equal(0, selected.Code);
        Assert.Contains("Current environment: dev", selected.Output);
        var markedList = await RunProcessAsync(data.Path, "env", "list", "-f", "table");
        Assert.StartsWith("* dev", markedList.Output);

        var failure = await RunProcessAsync(data.Path, "env", "whoami", "--format", "json");
        Assert.Equal(3, failure.Code);
        Assert.Empty(failure.Output);
        Assert.Contains("auth.sign_in_required", failure.Error);

        var declined = await RunProcessWithInputAsync(data.Path, null, "yes\n", "env", "remove", "dev");
        Assert.Equal(2, declined.Code);
        Assert.Contains("cli.confirmation_required", declined.Error);
        Assert.Empty(declined.Output);
        Assert.Equal(list.Output, (await RunProcessAsync(data.Path, "env", "list")).Output);
        Assert.Equal(0, (await RunProcessAsync(data.Path, "env", "remove", "dev", "-y")).Code);
    }

    [Fact]
    public async Task ConcurrentProcessesMigrateLegacyCatalogOnceAndPreserveSelectionAndReferences()
    {
        using var data = new TemporaryDirectory();
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateDirectory(Path.Combine(data.Path, "profiles")).FullName;
        var path = Path.Combine(directory, "catalog.json");
        const string source = "11111111222233334444555555555555";
        const string legacy = """
            {"Revision":"12345678-1234-1234-1234-123456789012","Current":"BUILD","Profiles":[
              {"Name":"Dev","OrganizationUrl":"https://contoso.crm.dynamics.com/",
               "UserAuthentication":{"ClientId":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","TenantId":"bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"}},
              {"Name":"Build","OrganizationUrl":"https://contoso.crm.dynamics.com/",
               "AppAuthentication":{"Kind":3,"ClientId":"cccccccc-cccc-cccc-cccc-cccccccccccc","TenantId":"bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb",
                 "Credentials":"CI","SecretReference":{"Source":2,"Name":"Build reference"}}}],
             "VsixImports":["11111111222233334444555555555555"]}
            """;
        await File.WriteAllTextAsync(path, legacy, token);
        await File.WriteAllTextAsync(Path.Combine(directory, ".interrupted.tmp"), """{"Version":2,"Entries":[""", token);
        var auth = Directory.CreateDirectory(Path.Combine(data.Path, "auth")).FullName;
        const string oldKey = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa\ndev\nhttps://contoso.crm.dynamics.com/";
        var hint = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(oldKey)));
        var legacyHint = Path.Combine(auth, hint + ".tenant");
        await File.WriteAllTextAsync(legacyHint, "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb", token);
        using var observer = new AuthenticationRevisionStore(Path.Combine(data.Path, "auth-revisions"));
        using var previous = observer.OpenLegacyRevision("Dev", token);
        var before = previous.Value;
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => RunProcessAsync(data.Path, "env", "list")));
        Assert.All(results, result =>
        {
            Assert.Equal(0, result.Code);
            Assert.Equal(results[0].Output, result.Output);
            Assert.Empty(result.Error);
        });
        Assert.Equal(before + 2, previous.Value);
        var store = new FileEnvironmentProfileStore(directory, observer);
        var catalog = await store.ReadCatalogAsync(token);
        Assert.Equal("Build", catalog.Current);
        Assert.Equal(source, Assert.Single(catalog.VsixImports!));
        var dev = catalog.Profiles[0];
        var build = catalog.Profiles[1];
        Assert.NotEqual(Guid.Empty, dev.Id);
        Assert.NotEqual(dev.Id, build.Id);
        var clientId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        Assert.Equal(clientId, dev.UserAuthentication!.ClientId);
        Assert.Equal(new AppSecretReference(AppSecretSource.WindowsCredentialManager, "Build reference"),
            build.AppAuthentication!.SecretReference);
        var snapshot = await File.ReadAllTextAsync(path, token);
        using var json = System.Text.Json.JsonDocument.Parse(snapshot);
        Assert.Equal(build.Id, json.RootElement.GetProperty("CurrentId").GetGuid());
        Assert.False(json.RootElement.TryGetProperty("Profiles", out _));
        Assert.Equal(0, (await RunProcessAsync(data.Path, "env", "list")).Code);
        Assert.Equal(snapshot, await File.ReadAllTextAsync(path, token));
        Assert.Equal(before + 2, previous.Value);
        Assert.Equal(dev, await store.FindAsync("dev", token));
        Assert.DoesNotContain(dev.Id.ToString(), results[0].Output);
        Assert.Equal(legacyHint, Assert.Single(Directory.GetFiles(auth)));
        using var http = new HttpClient(new StubHttpHandler((_, _) => throw new InvalidOperationException("Unexpected HTTP request.")));
        var discovery = new TenantDiscoveringAuthentication(http, auth, clientId,
            _ => throw new InvalidOperationException("Borrowed a legacy tenant hint."));
        await Assert.ThrowsAsync<SignInRequiredException>(() => discovery.GetAccessTokenAsync(dev, token));
    }

    [Fact]
    public async Task WhoAmIRejectsAuthOverrideForUserProfiles()
    {
        using var data = new TemporaryDirectory();
        var added = await RunProcessAsync(data.Path, "env", "add", "dev", "--url", "https://contoso.crm.dynamics.com");
        Assert.Equal(0, added.Code);

        var failure = await RunProcessAsync(data.Path, "env", "whoami", "--env", "dev", "--auth", "federated", "--format", "json");
        Assert.Equal(2, failure.Code);
        Assert.Empty(failure.Output);
        Assert.Contains("Unknown option", failure.Error);
    }

    [Fact]
    public async Task SavesIndependentAppProfilesAndResolvesCredentialsAtUse()
    {
        using var data = new TemporaryDirectory();
        var fallbackTenant = Guid.NewGuid();
        var explicitTenant = Guid.NewGuid();
        var clientIds = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var profiles = new[]
        {
            (Name: "dev", Auth: "client-secret", Kind: AppCredentialKind.ClientSecret, CredentialSuffix: "_CLIENT_SECRET"),
            (Name: "qa", Auth: "certificate", Kind: AppCredentialKind.Certificate, CredentialSuffix: "_CLIENT_CERTIFICATE_PATH"),
            (Name: "prod", Auth: "federated", Kind: AppCredentialKind.Federated, CredentialSuffix: "_FEDERATED_TOKEN_FILE")
        };

        for (var index = 0; index < profiles.Length; index++)
        {
            var (name, auth, kind, suffix) = profiles[index];
            var prefix = "XRMTOOLS_TEST_" + Guid.NewGuid().ToString("N");
            var credential = prefix + suffix;
            var tenant = index == 0 ? fallbackTenant : explicitTenant;
            var settings = new Dictionary<string, string>
            {
                [prefix + "_CLIENT_ID"] = clientIds[index].ToString(),
                ["XRMTOOLS_TENANT_ID"] = fallbackTenant.ToString(),
                [credential] = "value-must-stay-out-of-the-profile"
            };
            if (index != 0)
                settings[prefix + "_TENANT_ID"] = explicitTenant.ToString();

            var incompatible = await RunProcessAsync(data.Path, settings, "env", "add", name,
                "--url", "https://contoso.crm.dynamics.com", "--auth", auth, "--credentials", prefix, "--login");
            Assert.Equal(2, incompatible.Code);
            Assert.Contains("app-only authentication", incompatible.Error);
            var added = await RunProcessAsync(data.Path, settings, "env", "add", name,
                "--url", "https://contoso.crm.dynamics.com", "--auth", auth, "--credentials", prefix);
            Assert.Equal(0, added.Code);
            Assert.Contains($"Added {name}", added.Output);
            Assert.Empty(added.Error);

            var storedProfiles = Path.Combine(data.Path, "profiles");
            var store = new FileEnvironmentProfileStore(storedProfiles);
            var stored = await store.FindAsync(name, TestContext.Current.CancellationToken);
            Assert.Equal(new AppAuthenticationProfile(kind, clientIds[index], tenant, prefix), stored?.AppAuthentication);
            Assert.DoesNotContain(settings[credential], await File.ReadAllTextAsync(
                Path.Combine(storedProfiles, "catalog.json"), TestContext.Current.CancellationToken));

            // An existing profile must work without the original ID variables and request only its own credential.
            var missing = await RunProcessAsync(data.Path, "env", "whoami", "--env", name, "--format", "json");
            Assert.Equal(3, missing.Code);
            Assert.Empty(missing.Output);
            Assert.Contains("auth.credential_missing", missing.Error);
            Assert.DoesNotContain(credential, missing.Error);
        }

        Assert.Equal(0, (await RunProcessAsync(data.Path, "env", "use", "qa")).Code);
        var wrongMethod = await RunProcessAsync(data.Path, "env", "whoami", "--auth", "client-secret");
        Assert.Equal(2, wrongMethod.Code);
        Assert.Contains("Unknown option", wrongMethod.Error);
        var login = await RunProcessAsync(data.Path, "env", "login");
        Assert.Equal(2, login.Code);
        Assert.Contains("app-only authentication", login.Error);
    }

    [Theory]
    [InlineData("--auth", "federated", "Specify --credentials")]
    [InlineData("--credentials", "DEV", "Use --auth")]
    public async Task AppOnlyAddRequiresBothOptions(string option, string value, string diagnostic)
    {
        using var data = new TemporaryDirectory();
        var result = await RunProcessAsync(data.Path, "env", "add", "dev", "--url",
            "https://contoso.crm.dynamics.com", option, value);
        Assert.Equal(2, result.Code);
        Assert.Empty(result.Output);
        Assert.Contains(diagnostic, result.Error);
    }

    [Fact]
    public async Task RealExecutableServesTheControlProtocol()
    {
        using var data = new TemporaryDirectory();
        var executable = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "xrmtools.exe" : "xrmtools");
        var info = new ProcessStartInfo(executable)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        info.ArgumentList.Add("backend");
        info.ArgumentList.Add("serve");
        info.Environment["XRMTOOLS_HOME"] = data.Path;
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Failed to start backend.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var hello = new BackendRequest { Id = Guid.NewGuid(), Operation = "hello", Version = BackendServer.ProtocolVersion };
            await process.StandardInput.WriteLineAsync(System.Text.Json.JsonSerializer.Serialize(hello, BackendJson.Default.BackendRequest));
            await process.StandardInput.FlushAsync(timeout.Token);
            var line = await process.StandardOutput.ReadLineAsync(timeout.Token);
            Assert.NotNull(line);
            var result = System.Text.Json.JsonSerializer.Deserialize(line, BackendJson.Default.BackendEvent);
            Assert.Equal(hello.Id, result?.Id);
            Assert.Equal(("complete", (int?)BackendServer.ProtocolVersion), (result?.Kind, result?.Version));
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            Assert.Equal(0, process.ExitCode);
            Assert.Empty(await process.StandardError.ReadToEndAsync(timeout.Token));
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
    }

    [Theory]
    [InlineData("odata")]
    [InlineData("fetchxml")]
    [InlineData("sql")]
    public async Task LanguageServerLaunchesExitWhenStandardInputCloses(string area)
    {
        using var data = new TemporaryDirectory();
        var executable = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "xrmtools.exe" : "xrmtools");
        var info = new ProcessStartInfo(executable)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        info.ArgumentList.Add(area);
        info.ArgumentList.Add("lsp");
        info.ArgumentList.Add("--stdio");
        info.Environment["XRMTOOLS_HOME"] = data.Path;

        using var process = Process.Start(info) ?? throw new InvalidOperationException("Failed to start language server.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            Assert.Equal(0, process.ExitCode);
            Assert.Empty(await error);
            _ = await output;
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    [Trait("Category", "Performance")]
    public async Task MeasureReleaseCliOverhead()
    {
        if (Environment.GetEnvironmentVariable("XRMTOOLS_MEASURE") != "1")
            return;

        using var data = new TemporaryDirectory();
        var store = new FileEnvironmentProfileStore(Path.Combine(data.Path, "profiles"));
        await store.AddAsync(Fakes.Profile, TestContext.Current.CancellationToken);
        await MeasureProcessAsync(data.Path, "--help");
        await MeasureProcessAsync(data.Path, "env", "list");

        var auth = new FakeAuthentication();
        using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(Fakes.SuccessResponse())));
        var app = Fakes.CreateApplication(store, () => auth, () => new DataverseClient(http, auth));
        string[] args = ["env", "whoami", "--env", "Dev", "--format", "json"];
        for (var index = 0; index < 20; index++)
            Assert.Equal(0, await app.RunAsync(args, TextWriter.Null, TextWriter.Null, TestContext.Current.CancellationToken));

        using var output = new StringWriter();
        var samples = new double[200];
        for (var index = 0; index < samples.Length; index++)
        {
            output.GetStringBuilder().Clear();
            var start = Stopwatch.GetTimestamp();
            var code = await app.RunAsync(args, output, TextWriter.Null, TestContext.Current.CancellationToken);
            samples[index] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Assert.Equal(0, code);
        }
        Assert.Contains("organizationId", output.ToString());
        Report("whoami (warm dispatcher / fake token / stub HTTP)", samples);
    }

    private async Task MeasureProcessAsync(string data, params string[] args)
    {
        for (var index = 0; index < 3; index++)
            Assert.Equal(0, (await RunProcessAsync(data, args)).Code);

        var samples = new double[25];
        for (var index = 0; index < samples.Length; index++)
        {
            var start = Stopwatch.GetTimestamp();
            var result = await RunProcessAsync(data, args);
            samples[index] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Assert.Equal(0, result.Code);
        }
        Report(string.Join(' ', args), samples);
    }

    private void Report(string command, double[] samples)
    {
        Array.Sort(samples);
        var median = (samples[(samples.Length - 1) / 2] + samples[samples.Length / 2]) / 2;
        var p95 = samples[(int)Math.Ceiling(samples.Length * 0.95) - 1];
        log.WriteLine($"{command}: n={samples.Length}, median={median:F3} ms, p95={p95:F3} ms");
    }

    private static Task<(int Code, string Output, string Error)> RunProcessAsync(string data, params string[] args) =>
        RunProcessAsync(data, null, args);

    private static Task<(int Code, string Output, string Error)> RunProcessAsync(string data,
        IReadOnlyDictionary<string, string>? variables, params string[] args) =>
        RunProcessWithInputAsync(data, variables, null, args);

    private static async Task<(int Code, string Output, string Error)> RunProcessWithInputAsync(string data,
        IReadOnlyDictionary<string, string>? variables, string? input, params string[] args)
    {
        var executable = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "xrmtools.exe" : "xrmtools");
        var start = new ProcessStartInfo(executable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = input is not null,
            UseShellExecute = false
        };
        start.Environment["XRMTOOLS_HOME"] = data;
        start.Environment.Remove("XRMTOOLS_CLIENT_ID");
        start.Environment.Remove("XRMTOOLS_TENANT_ID");
        if (variables is not null)
        {
            foreach (var (name, value) in variables)
                start.Environment[name] = value;
        }
        foreach (var arg in args)
            start.ArgumentList.Add(arg);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Failed to start CLI.");
        var output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var error = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            if (input is not null)
            {
                await process.StandardInput.WriteAsync(input.AsMemory(), timeout.Token);
                process.StandardInput.Close();
            }
            await process.WaitForExitAsync(timeout.Token);
            return (process.ExitCode, await output, await error);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            throw;
        }
    }
}
