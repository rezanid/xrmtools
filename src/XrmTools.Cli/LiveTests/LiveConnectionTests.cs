using System.Text.Json;
using XrmTools.Connections;

namespace XrmTools.Cli.LiveTests;

public sealed class LiveConnectionTests(LiveSandbox sandbox)
{
    [LiveFact]
    public async Task WhoAmIAuthenticatesTheApplicationAgainstTheExpectedOrganization()
    {
        // A fresh provider measures token acquisition; the shared connections already hold a cached token.
        var provider = AppCredentialConfiguration.CreateTokenProvider(sandbox.Http, sandbox.Profile.AppAuthentication!);
        WhoAmIResult result;
        using (var operation = sandbox.Measure("WhoAmI (new token)"))
        {
            result = await new DataverseClient(sandbox.Http, provider).WhoAmIAsync(sandbox.Profile, TestContext.Current.CancellationToken);
            Assert.Equal(1, operation.DataverseRequests);
            Assert.Contains(operation.Requests, request => request.Kind == LiveRequestKind.Authentication);
        }
        Assert.Equal(LiveSettings.OrganizationId, result.OrganizationId);
        Assert.Equal(sandbox.Identity, result);

        using (var operation = sandbox.Measure("WhoAmI (cached token)"))
        {
            using var whoami = await sandbox.GetJsonAsync("WhoAmI", TestContext.Current.CancellationToken);
            Assert.Equal(sandbox.Identity.UserId, whoami.RootElement.GetProperty("UserId").GetGuid());
            Assert.All(operation.Requests, request => Assert.Equal(LiveRequestKind.Dataverse, request.Kind));
        }
        Assert.Empty(sandbox.Recorder.Violations);
    }

    [LiveFact]
    public async Task ColdConnectionWhoAmIIsolatesNetworkSetupFromProcessStartup()
    {
        // A new handler pays DNS, TLS and token acquisition like a fresh CLI process, without process start-up or JIT.
        using var recorder = new LiveHttpRecorder(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false },
            LiveSettings.OrganizationUrl);
        using var http = new HttpClient(recorder);
        var provider = AppCredentialConfiguration.CreateTokenProvider(http, sandbox.Profile.AppAuthentication!);
        using (var operation = new LiveOperation(recorder, "WhoAmI (cold connections, new token)"))
        {
            var result = await new DataverseClient(http, provider).WhoAmIAsync(sandbox.Profile, TestContext.Current.CancellationToken);
            Assert.Equal(LiveSettings.OrganizationId, result.OrganizationId);
            Assert.Equal(1, operation.DataverseRequests);
        }
        Assert.Empty(recorder.Violations);

        // Offline commands bound process start-up; the envelope's durationMs bounds in-command time.
        var version = await sandbox.RunCliAsync(["--version"], operation: "--version (offline)");
        Assert.Equal(0, version.ExitCode);
        var list = await sandbox.RunCliAsync(["env", "list", "--include-meta"], operation: "env list (offline)");
        Assert.Equal(0, list.ExitCode);
        var whoami = await sandbox.RunCliAsync(["env", "whoami", "--env", LiveSettings.ProfileName, "--include-meta"],
            operation: "env whoami (envelope)");
        Assert.Equal(0, whoami.ExitCode);
        var query = await sandbox.RunCliAsync(["sql", "run", "--env", LiveSettings.ProfileName, "--include-meta", "--query",
            $"SELECT uniquename FROM solution WHERE uniquename = '{LiveSettings.SolutionUniqueName}'"], operation: "sql run (envelope)");
        Assert.Equal(0, query.ExitCode);
    }

    [LiveFact]
    public async Task CliWhoAmIWritesDirectJsonAndMetadataEnvelope()
    {
        var direct = await sandbox.RunCliAsync(["env", "whoami", "--env", LiveSettings.ProfileName, "-f", "json"]);
        Assert.Equal(0, direct.ExitCode);
        Assert.Empty(direct.Error);
        using var identity = direct.Json();
        AssertIdentity(identity.RootElement);

        var enveloped = await sandbox.RunCliAsync(["env", "whoami", "--env", LiveSettings.ProfileName, "--include-meta"]);
        Assert.Equal(0, enveloped.ExitCode);
        using var envelope = enveloped.Json();
        AssertIdentity(envelope.RootElement.GetProperty("data"));
        Assert.Equal(identity.RootElement.GetRawText(), envelope.RootElement.GetProperty("data").GetRawText());
        var meta = envelope.RootElement.GetProperty("meta");
        Assert.Equal(LiveSettings.ProfileName, meta.GetProperty("environment").GetString());
        Assert.True(meta.GetProperty("durationMs").GetInt64() >= 0);
    }

    [LiveFact]
    public async Task CliTestVerifiesAnUnsavedProfileWithoutPersistingIt()
    {
        var home = sandbox.CreateHome();
        var test = await sandbox.RunCliAsync(["env", "test", "draft", "--url", LiveSettings.OrganizationUrl.AbsoluteUri,
            "--auth", "client-secret", "--credentials", LiveSettings.CredentialPrefix, "-f", "json"], home);
        Assert.Equal(0, test.ExitCode);
        using var identity = test.Json();
        AssertIdentity(identity.RootElement);

        var list = await sandbox.RunCliAsync(["env", "list", "-f", "json"], home);
        Assert.Equal(0, list.ExitCode);
        Assert.Equal("[]", list.Output.Trim());
    }

    [LiveFact]
    public async Task ProfileLifecycleStaysInIsolatedStorage()
    {
        var home = sandbox.CreateHome();
        async Task<CliRun> Run(params string[] arguments)
        {
            var run = await sandbox.RunCliAsync(arguments, home);
            Assert.True(run.ExitCode == 0, $"{string.Join(' ', arguments.Take(2))} exited {run.ExitCode}.");
            return run;
        }
        async Task<JsonElement[]> ListAsync()
        {
            using var list = (await Run("env", "list", "-f", "json")).Json();
            return list.RootElement.EnumerateArray().Select(entry => entry.Clone()).ToArray();
        }

        await Run("env", "add", "first", "--url", LiveSettings.OrganizationUrl.AbsoluteUri, "--auth", "client-secret",
            "--credentials", LiveSettings.CredentialPrefix, "-f", "json");
        var added = Assert.Single(await ListAsync());
        Assert.Equal("first", added.GetProperty("name").GetString());
        Assert.Equal(LiveSettings.OrganizationUrl.AbsoluteUri, added.GetProperty("url").GetString());
        Assert.True(added.GetProperty("isCurrent").GetBoolean());

        await Run("env", "use", "first", "-f", "json");
        Assert.True(Assert.Single(await ListAsync()).GetProperty("isCurrent").GetBoolean());
        using (var current = (await Run("env", "whoami", "-f", "json")).Json())
            AssertIdentity(current.RootElement);

        await Run("env", "rename", "first", "second", "-f", "json");
        var renamed = Assert.Single(await ListAsync());
        Assert.Equal("second", renamed.GetProperty("name").GetString());
        Assert.True(renamed.GetProperty("isCurrent").GetBoolean());
        using (var explicitRun = (await Run("env", "whoami", "--env", "second", "-f", "json")).Json())
            AssertIdentity(explicitRun.RootElement);

        // Profiles reference the credential variable prefix; neither the secret nor a token may be stored.
        sandbox.AssertDirectoryRedacted(home);

        await Run("env", "remove", "second", "--yes", "-f", "json");
        Assert.Empty(await ListAsync());
        var unselected = await sandbox.RunCliAsync(["env", "whoami", "-f", "json"], home);
        Assert.Equal(2, unselected.ExitCode);
        Assert.Empty(unselected.Output);
        Assert.Equal("cli.invalid_configuration", unselected.ErrorJson().GetProperty("code").GetString());
    }

    private void AssertIdentity(JsonElement identity)
    {
        Assert.Equal(LiveSettings.OrganizationId, identity.GetProperty("organizationId").GetGuid());
        Assert.Equal(sandbox.Identity.UserId, identity.GetProperty("userId").GetGuid());
        Assert.Equal(sandbox.Identity.BusinessUnitId, identity.GetProperty("businessUnitId").GetGuid());
    }
}
