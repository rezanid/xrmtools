using System.Text.Json;
using XrmTools.Cli.FetchXml;
using XrmTools.Cli.Sql;
using XrmTools.Connections;

namespace XrmTools.Cli.Tests;

public sealed class CommandTests
{
    [Theory]
    [InlineData("--help", "Xrm Tools CLI")]
    [InlineData("env --help", "whoami")]
    [InlineData("env add --help", "--url")]
    [InlineData("env whoami -h", "-f, --format <format>")]
    [InlineData("--version", "1.0.0")]
    [InlineData("env --version", "1.0.0")]
    [InlineData("env add --version", "1.0.0")]
    public async Task HelpAndVersionUseStdout(string command, string expected)
    {
        using var composition = new CliComposition();
        var result = await RunAsync(composition.CreateApplication(), command);
        Assert.Equal(0, result.Code);
        Assert.Contains(expected, result.Output);
        Assert.Empty(result.Error);
    }

    [Theory]
    [InlineData("other", "Unknown command")]
    [InlineData("environment list", "Unknown command")]
    [InlineData("env remove", "Provide <profile>")]
    [InlineData("env add --url https://contoso.crm.dynamics.com", "Provide <profile>")]
    [InlineData("env add dev", "Specify --url")]
    [InlineData("env add dev --url", "Provide a value")]
    [InlineData("env add dev --url http://example.com", "HTTPS")]
    [InlineData("env add ../dev --url https://contoso.crm.dynamics.com", "environment name")]
    [InlineData("env list --env dev", "Unknown option")]
    [InlineData("env list dev", "Unexpected positional")]
    [InlineData("env login", "No current environment")]
    [InlineData("env whoami", "No current environment")]
    [InlineData("env whoami --env dev --env test", "once")]
    [InlineData("env whoami --env dev --format xml", "text, json")]
    [InlineData("env whoami --auth federated", "Unknown option")]
    [InlineData("env login --auth federated", "Unknown option")]
    public async Task InvalidArgumentsFailBeforeNetwork(string command, string expected)
    {
        using var temp = new TemporaryDirectory();
        var store = new FileEnvironmentProfileStore(temp.Path);
        var app = Fakes.CreateApplication(store, UnexpectedAuthentication, UnexpectedDataverse);
        var result = await RunAsync(app, command);
        Assert.Equal(2, result.Code);
        Assert.Empty(result.Output);
        Assert.Contains(expected, result.Error);
        Assert.Empty(await store.ListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SqlAndFetchXmlShareCanonicalOptionsAndRepeatableParameters()
    {
        using var temp = new TemporaryDirectory();
        var sqlPath = Path.Combine(temp.Path, "query.xsql");
        var fetchXmlPath = Path.Combine(temp.Path, "query.fetchxml");
        await File.WriteAllTextAsync(sqlPath,
            "SELECT name FROM account WHERE name = @name AND address1_city = @city", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(fetchXmlPath, """
            <fetch><entity name="account"><filter>
              <condition attribute="name" operator="eq" value="{{name}}"/>
              <condition attribute="address1_city" operator="eq" value="{{city}}"/>
            </filter></entity></fetch>
            """, TestContext.Current.CancellationToken);

        var app = CreateSqlAndFetchXmlApplication(new FileEnvironmentProfileStore(Path.Combine(temp.Path, "profiles")));

        var sqlWrongEnvironmentOption = await RunAsync(app, ["sql", "validate", sqlPath, "--environment", "qa"]);
        Assert.Equal(2, sqlWrongEnvironmentOption.Code);
        Assert.Contains("Unknown option", sqlWrongEnvironmentOption.Error);

        var fetchXmlWrongEnvironmentOption = await RunAsync(app, ["fetchxml", "run", fetchXmlPath, "--environment", "qa"]);
        Assert.Equal(2, fetchXmlWrongEnvironmentOption.Code);
        Assert.Contains("Unknown option", fetchXmlWrongEnvironmentOption.Error);

        var sqlMissingParameterValue = await RunAsync(app, ["sql", "validate", sqlPath, "--param"]);
        Assert.Equal(2, sqlMissingParameterValue.Code);
        Assert.Contains("Provide a value for --param", sqlMissingParameterValue.Error);

        var fetchXmlMissingParameterValue = await RunAsync(app, ["fetchxml", "run", fetchXmlPath, "--param"]);
        Assert.Equal(2, fetchXmlMissingParameterValue.Code);
        Assert.Contains("Provide a value for --param", fetchXmlMissingParameterValue.Error);

        var sqlDuplicateEnvironment = await RunAsync(app, ["sql", "validate", sqlPath, "--env", "qa", "--env", "qa"]);
        Assert.Equal(2, sqlDuplicateEnvironment.Code);
        Assert.Contains("Specify --env once", sqlDuplicateEnvironment.Error);

        var fetchXmlDuplicateEnvironment = await RunAsync(app,
            ["fetchxml", "run", fetchXmlPath, "--env", "qa", "-e", "qa"]);
        Assert.Equal(2, fetchXmlDuplicateEnvironment.Code);
        Assert.Contains("Specify --env once", fetchXmlDuplicateEnvironment.Error);

        var sqlRepeatedParameters = await RunAsync(app,
            ["sql", "validate", sqlPath, "--param", "name=first", "--param", "city=Ghent"]);
        Assert.Equal(2, sqlRepeatedParameters.Code);
        Assert.Contains("No current environment", sqlRepeatedParameters.Error);

        var fetchXmlRepeatedParameters = await RunAsync(app,
            ["fetchxml", "run", fetchXmlPath, "--param", "name=first", "--param", "city=Ghent"]);
        Assert.Equal(2, fetchXmlRepeatedParameters.Code);
        Assert.Contains("No current environment", fetchXmlRepeatedParameters.Error);

        var sqlDuplicateParameter = await RunAsync(app,
            ["sql", "validate", sqlPath, "--param", "name=first", "--param", "name=second"]);
        Assert.Equal(2, sqlDuplicateParameter.Code);
        Assert.Contains("SQL parameter @name was supplied more than once", sqlDuplicateParameter.Error);

        var fetchXmlDuplicateParameter = await RunAsync(app,
            ["fetchxml", "run", fetchXmlPath, "--param", "name=first", "--param", "name=second"]);
        Assert.Equal(2, fetchXmlDuplicateParameter.Code);
        Assert.Contains("Parameter 'name' was specified more than once with --param", fetchXmlDuplicateParameter.Error);
    }

    [Fact]
    public async Task DiscoveryReflectsExecutableCommandsAndDoesNotRunThem()
    {
        using var composition = new CliComposition();
        var app = composition.CreateApplication();
        var root = await RunAsync(app, ["--help", "-f", "json"]);
        Assert.Equal(0, root.Code);
        Assert.Empty(root.Error);
        using var rootJson = JsonDocument.Parse(root.Output);
        var resources = rootJson.RootElement.GetProperty("resources").EnumerateArray().ToArray();
        Assert.Equal(new[] { "env", "fetchxml", "sql" }, resources.Select(resource => resource.GetProperty("name").GetString()));
        foreach (var resource in resources)
        {
            var name = resource.GetProperty("name").GetString()!;
            var group = await RunAsync(app, [name, "--help", "--format=json"]);
            Assert.Equal(0, group.Code);
            Assert.Empty(group.Error);
            Assert.Equal(resource.GetRawText(), group.Output.TrimEnd());
            foreach (var command in resource.GetProperty("commands").EnumerateArray())
            {
                var action = command.GetProperty("name").GetString()!;
                var machine = await RunAsync(app, [name, action, "--help", "-f", "json"]);
                var human = await RunAsync(app, [name, action, "--help"]);
                var schema = await RunAsync(app, [name, action, "--schema"]);
                Assert.Equal(0, machine.Code);
                Assert.Equal(0, human.Code);
                Assert.Equal(0, schema.Code);
                Assert.Equal(command.GetRawText(), machine.Output.TrimEnd());
                using var schemas = JsonDocument.Parse(schema.Output);
                var input = schemas.RootElement.GetProperty("input");
                var output = schemas.RootElement.GetProperty("output");
                Assert.Equal("https://json-schema.org/draft/2020-12/schema", output.GetProperty("$schema").GetString());
                Assert.Equal(command.GetProperty("formats").EnumerateArray().Select(format => format.GetString()),
                    output.GetProperty("$defs").EnumerateObject().Where(definition => definition.Name != "jsonEnvelope").Select(definition => definition.Name));
                if (output.GetProperty("$defs").TryGetProperty("json", out _))
                    Assert.Equal("#/$defs/json", output.GetProperty("$defs").GetProperty("jsonEnvelope")
                        .GetProperty("properties").GetProperty("data").GetProperty("$ref").GetString());
                foreach (var argument in command.GetProperty("arguments").EnumerateArray())
                {
                    var argumentName = argument.GetProperty("name").GetString()!;
                    Assert.Contains($"<{argumentName}>", human.Output);
                    Assert.Equal(argument.GetProperty("schema").GetRawText(), input.GetProperty("properties").GetProperty(argumentName).GetRawText());
                    Assert.Equal(argument.GetProperty("required").GetBoolean(),
                        input.GetProperty("required").EnumerateArray().Any(property => property.GetString() == argumentName));
                }
                foreach (var option in command.GetProperty("options").EnumerateArray())
                {
                    var longName = option.GetProperty("name").GetString()!;
                    Assert.Contains(longName, human.Output);
                    if (option.TryGetProperty("shortName", out var alias))
                        Assert.Contains(alias.GetString()! + ", " + longName, human.Output);
                    Assert.Equal(option.GetProperty("schema").GetRawText(), input.GetProperty("properties").GetProperty(longName[2..]).GetRawText());
                    Assert.Equal(option.GetProperty("required").GetBoolean(),
                        input.GetProperty("required").EnumerateArray().Any(property => property.GetString() == longName[2..]));
                }
                if (command.TryGetProperty("constraints", out var constraints))
                {
                    Assert.Contains(constraints[0].GetString()!, human.Output);
                    Assert.Equal(new[] { "file", "query" },
                        input.GetProperty("oneOf").EnumerateArray().Select(branch => branch.GetProperty("required")[0].GetString()));
                }
            }
        }
    }

    [Fact]
    public async Task ParserBindsQualifiedAndOrdinaryPositionalsAndCanonicalizesOptions()
    {
        CommandContext? context = null;
        var definition = new CliCommand("get", "Parser fixture.",
            [CliArgument.Qualified("column", "Qualified column."), new("file", "Local file.")],
            [CliOption.Environment, CliOption.RepeatedParameter], parsed =>
            {
                context = parsed;
                return Task.CompletedTask;
            }, [CliOutput.Text]);
        var app = new CliApplication("1.0.0", [new("column", "Test resource.", [definition], "Tests")]);
        var result = await RunAsync(app, ["column", "get", "-e=Dev", "contact.firstname",
            "-p", "x=00123", "--param=y=0", "--", "--help"]);
        Assert.Equal(0, result.Code);
        Assert.Equal(["contact.firstname", "--help"], context!.Arguments);
        Assert.Equal("Dev", context.Options["--env"]);
        Assert.Equal(["x=00123", "y=0"], context.GetRepeatedValues("--param"));
        Assert.Equal(2, (await RunAsync(app, ["column", "get", "contact..firstname", "other"])).Code);
        Assert.Equal(2, (await RunAsync(app, ["column", "get", "contact.firstname\n", "other"])).Code);
    }

    [Theory]
    [InlineData("sql validate", "exactly one")]
    [InlineData("sql execute", "Unknown sql action")]
    [InlineData("sql validate missing.xsql -q SELECT", "exactly one")]
    [InlineData("sql validate -q SELECT -p invalid", "--param <name=value>")]
    [InlineData("fetchxml run missing.fetch --expect-rows -1", "Provide a value for --expect-rows")]
    [InlineData("fetchxml run missing.fetch --expect-rows=-1", "nonnegative integer")]
    [InlineData("fetchxml run missing.fetch --output-file sample.csv", "Unknown option")]
    [InlineData("env --schema", "Select an action")]
    [InlineData("env whoami --version --help", "only one")]
    [InlineData("env whoami --help -f csv", "one of: json")]
    public async Task RejectsInvalidInputsBeforeDispatch(string command, string diagnostic)
    {
        using var composition = new CliComposition();
        var result = await RunAsync(composition.CreateApplication(), command);
        Assert.Equal(2, result.Code);
        Assert.Empty(result.Output);
        Assert.Contains(diagnostic, result.Error);
    }

    [Fact]
    public async Task LocalCommandsPersistProfilesWithoutCreatingNetworkServices()
    {
        using var temp = new TemporaryDirectory();
        var store = new FileEnvironmentProfileStore(temp.Path);
        var app = Fakes.CreateApplication(store, UnexpectedAuthentication, UnexpectedDataverse);
        var added = await RunAsync(app, "env add dev --url https://contoso.crm.dynamics.com");
        var list = await RunAsync(app, "env list");
        var duplicate = await RunAsync(app, "env add DEV --url https://other.crm.dynamics.com");
        var missing = await RunAsync(app, "env login --env other");

        Assert.Equal(0, added.Code);
        Assert.Equal(0, list.Code);
        Assert.Equal("* dev\thttps://contoso.crm.dynamics.com/", list.Output.TrimEnd());
        Assert.Empty(list.Error);
        Assert.Equal(10, duplicate.Code);
        Assert.Contains("already exists", duplicate.Error);
        Assert.Equal(5, missing.Code);
        Assert.Contains("Environment 'other' does not exist", missing.Error);
    }

    [Theory]
    [InlineData("env login --env dev", InteractiveSignInMethod.Automatic, "")]
    [InlineData("env login --env dev --method browser", InteractiveSignInMethod.Browser, "")]
    [InlineData("env login --env dev --method device-code", InteractiveSignInMethod.DeviceCode, "Interactive sign-in instructions")]
    public async Task LoginSelectsMethodAndRoutesInstructions(string command, InteractiveSignInMethod method, string instructions)
    {
        using var temp = new TemporaryDirectory();
        var store = new FileEnvironmentProfileStore(temp.Path);
        await store.AddAsync(Fakes.Profile, TestContext.Current.CancellationToken);
        var auth = new FakeAuthentication();
        var app = Fakes.CreateApplication(store, () => auth, UnexpectedDataverse);
        var result = await RunAsync(app, command);
        Assert.Equal(0, result.Code);
        Assert.Equal("Signed in to Dev.", result.Output.TrimEnd());
        Assert.Equal(instructions, result.Error.TrimEnd());
        Assert.Equal(method, auth.LastSignInMethod);
        Assert.Equal(1, auth.InteractiveCalls);
        Assert.Equal(0, auth.SilentCalls);
        Assert.Single(Directory.GetFiles(temp.Path, "catalog.json"));
    }

    [Fact]
    public async Task WamSelectionChecksWindowsBeforeAuthentication()
    {
        using var temp = new TemporaryDirectory();
        var store = new FileEnvironmentProfileStore(temp.Path);
        await store.AddAsync(Fakes.Profile, TestContext.Current.CancellationToken);
        var auth = new FakeAuthentication();
        var app = Fakes.CreateApplication(store, () => auth, UnexpectedDataverse);
        var result = await RunAsync(app, "env login --env dev --method wam");
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063))
        {
            Assert.Equal(0, result.Code);
            Assert.Equal(InteractiveSignInMethod.Wam, auth.LastSignInMethod);
        }
        else
        {
            Assert.Equal(2, result.Code);
            Assert.Contains("--method browser", result.Error);
            Assert.Equal(0, auth.InteractiveCalls);
        }
    }

    [Fact]
    public async Task LoginFailureUsesStderrAndRequestFailureExitCode()
    {
        using var temp = new TemporaryDirectory();
        var store = new FileEnvironmentProfileStore(temp.Path);
        await store.AddAsync(Fakes.Profile, TestContext.Current.CancellationToken);
        var auth = new FakeAuthentication { Failure = new AuthenticationFailureException(AuthenticationFailureKind.Unknown, "Entra sign-in failed.") };
        var result = await RunAsync(Fakes.CreateApplication(store, () => auth, UnexpectedDataverse),
            "env login --env dev");
        Assert.Equal(3, result.Code);
        Assert.Empty(result.Output);
        Assert.Contains("Entra sign-in failed.", result.Error);
    }

    [Fact]
    public async Task TransientLoginFailureAfterSavingIsNotSafeToRepeat()
    {
        using var temp = new TemporaryDirectory();
        var store = new FileEnvironmentProfileStore(temp.Path);
        var auth = new FakeAuthentication { Failure = new AuthenticationFailureException(
            AuthenticationFailureKind.ProviderUnavailable, MsalFailures.ProviderUnavailableMessage) };
        var app = Fakes.CreateApplication(store, () => auth, UnexpectedDataverse);
        var add = await RunAsync(app, "env add dev --url https://contoso.crm.dynamics.com --login -f json");
        Assert.Equal(7, add.Code);
        Assert.Empty(add.Output);
        using var json = JsonDocument.Parse(add.Error);
        var error = json.RootElement.GetProperty("error");
        Assert.Contains("was saved", error.GetProperty("message").GetString());
        Assert.False(error.GetProperty("retryable").GetBoolean());
        Assert.Equal("dev", await store.GetCurrentNameAsync(TestContext.Current.CancellationToken));
        Assert.Equal(1, auth.InteractiveCalls);
        Assert.Equal(0, auth.SilentCalls);
    }

    [Fact]
    public async Task WhoAmITimeoutIsNotAChallengeOrUserCancellation()
    {
        using var temp = new TemporaryDirectory();
        var store = new FileEnvironmentProfileStore(temp.Path);
        await store.AddAsync(Fakes.Profile, TestContext.Current.CancellationToken);
        var auth = new FakeAuthentication();
        using var http = new HttpClient(new StubHttpHandler((_, _) => throw new TaskCanceledException("private")));
        var result = await RunAsync(Fakes.CreateApplication(store, () => auth, () => new DataverseClient(http, auth)),
            "env whoami --env dev --format json");
        Assert.Equal(8, result.Code);
        Assert.Contains("network.timeout", result.Error);
        Assert.DoesNotContain("private", result.Error);
        Assert.Equal(1, auth.SilentCalls);
        Assert.Equal(0, auth.InteractiveCalls);
    }

    [Fact]
    public async Task LoginReportsLocalFailuresWithoutBlamingTheProvider()
    {
        using var temp = new TemporaryDirectory();
        var store = new FileEnvironmentProfileStore(temp.Path);
        await store.AddAsync(Fakes.Profile, TestContext.Current.CancellationToken);
        var auth = new FakeAuthentication { Failure = new UnauthorizedAccessException("C:\\private\\cache") };
        var result = await RunAsync(Fakes.CreateApplication(store, () => auth, UnexpectedDataverse),
            "env login --env dev --format json");
        Assert.Equal(4, result.Code);
        using var json = JsonDocument.Parse(result.Error);
        Assert.Equal("file.access_denied", json.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.DoesNotContain("private", result.Error);
    }

    [Fact]
    public async Task WhoAmIAutomationGetsOneJsonResultWithAllIds()
    {
        using var temp = new TemporaryDirectory();
        var store = new FileEnvironmentProfileStore(temp.Path);
        await store.AddAsync(Fakes.Profile, TestContext.Current.CancellationToken);
        var auth = new FakeAuthentication();
        using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(Fakes.SuccessResponse())));
        var app = Fakes.CreateApplication(store, () => auth, () => new DataverseClient(http, auth));
        var result = await RunAsync(app, "env whoami --format json --env dev");
        Assert.Equal(0, result.Code);
        Assert.Empty(result.Error);
        Assert.Single(result.Output.TrimEnd().Split('\n'));
        using var json = JsonDocument.Parse(result.Output);
        Assert.Equal(Fakes.Identity.UserId, json.RootElement.GetProperty("userId").GetGuid());
        Assert.Equal(Fakes.Identity.BusinessUnitId, json.RootElement.GetProperty("businessUnitId").GetGuid());
        Assert.Equal(Fakes.Identity.OrganizationId, json.RootElement.GetProperty("organizationId").GetGuid());
        Assert.Equal(3, json.RootElement.EnumerateObject().Count());
    }

    [Fact]
    public async Task WhoAmISilentFailureSuggestsLoginWithoutJsonNoise()
    {
        using var temp = new TemporaryDirectory();
        var store = new FileEnvironmentProfileStore(temp.Path);
        await store.AddAsync(Fakes.Profile, TestContext.Current.CancellationToken);
        var auth = new FakeAuthentication { Failure = new SignInRequiredException() };
        using var http = new HttpClient(new StubHttpHandler((_, _) => throw new InvalidOperationException("Unexpected HTTP call.")));
        var app = Fakes.CreateApplication(store, () => auth, () => new DataverseClient(http, auth));
        var result = await RunAsync(app, "env whoami --env dev --format json");
        Assert.Equal(3, result.Code);
        Assert.Empty(result.Output);
        using var json = JsonDocument.Parse(result.Error);
        Assert.Equal("auth.sign_in_required", json.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(0, auth.InteractiveCalls);
    }

    [Fact]
    public async Task CancellationReturns130AndLeavesStdoutEmpty()
    {
        using var composition = new CliComposition();
        var result = await RunAsync(composition.CreateApplication(), "env list", new CancellationToken(true));
        Assert.Equal(130, result.Code);
        Assert.Empty(result.Output);
        Assert.Contains("Cancelled", result.Error);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AddSelectionIsIndependentOfLoginOutcome(bool fail, bool use)
    {
        using var temp = new TemporaryDirectory();
        var store = new FileEnvironmentProfileStore(temp.Path);
        var token = TestContext.Current.CancellationToken;
        await store.AddAsync(Fakes.Profile, token);
        var auth = new FakeAuthentication { Failure = fail ? new AuthenticationFailureException(AuthenticationFailureKind.Unknown, "Sign-in failed.") : null };
        var app = Fakes.CreateApplication(store, () => auth, UnexpectedDataverse);
        var result = await RunAsync(app, "env add test --url https://test.crm.dynamics.com --login" + (use ? " --use" : ""));

        Assert.Equal(fail ? 3 : 0, result.Code);
        Assert.Equal(1, auth.InteractiveCalls);
        Assert.NotNull(await store.FindAsync("test", token));
        Assert.Equal(use ? "test" : "Dev", await store.GetCurrentNameAsync(token));

        Assert.Equal(0, (await RunAsync(app, "env add local --url https://local.crm.dynamics.com")).Code);
        Assert.Equal(1, auth.InteractiveCalls);
        Assert.Equal(use ? "test" : "Dev", await store.GetCurrentNameAsync(token));
    }

    [Fact]
    public async Task CancelledExplicitLoginKeepsNewProfileAndItsSelection()
    {
        using var temp = new TemporaryDirectory();
        var store = new FileEnvironmentProfileStore(temp.Path);
        var auth = new FakeAuthentication { Failure = new SignInCancelledException() };
        var result = await RunAsync(Fakes.CreateApplication(store, () => auth, UnexpectedDataverse),
            "env add dev --url https://contoso.crm.dynamics.com --login -f json");
        Assert.Equal(130, result.Code);
        Assert.Empty(result.Output);
        Assert.Contains("cli.cancelled", result.Error);
        Assert.Contains("was saved", result.Error);
        Assert.Equal("dev", await store.GetCurrentNameAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DraftTestCannotBorrowOrReplaceTheMatchingSavedUserSession()
    {
        using var temp = new TemporaryDirectory();
        var token = TestContext.Current.CancellationToken;
        var store = new FileEnvironmentProfileStore(temp.Path);
        var saved = await store.AddAsync(Fakes.Profile, token);
        var before = await store.ReadCatalogAsync(token);
        var auth = new FakeAuthentication();
        using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(Fakes.SuccessResponse())));
        var app = Fakes.CreateApplication(store, UnexpectedAuthentication, () => new DataverseClient(http, auth));
        var draft = await RunAsync(app, $"env test Dev --url {saved.OrganizationUrl} -f json");
        Assert.Equal(3, draft.Code);
        Assert.Contains("auth.sign_in_required", draft.Error);
        Assert.Contains("--login", draft.Error);
        Assert.Equal(0, auth.SilentCalls);
        var test = await RunAsync(app, "env test Dev -f json");
        Assert.Equal(0, test.Code);
        Assert.Contains(Fakes.Identity.UserId.ToString(), test.Output);
        Assert.Equal(1, auth.SilentCalls);
        Assert.Equal(0, auth.InteractiveCalls);
        Assert.Equal(before.Revision, (await store.ReadCatalogAsync(token)).Revision);
        Assert.Equal(saved, await store.FindAsync("Dev", token));
    }

    [Theory]
    [InlineData("yes\n", 0)]
    [InlineData("Y\n", 0)]
    [InlineData("no\n", 130)]
    [InlineData("\n", 130)]
    [InlineData("", 130)]
    public async Task RemovalNeedsAnExplicitAffirmativeResponse(string answer, int exit)
    {
        using var temp = new TemporaryDirectory();
        var store = new FileEnvironmentProfileStore(temp.Path);
        var token = TestContext.Current.CancellationToken;
        var saved = await store.AddAsync(Fakes.Profile, token);
        var app = Fakes.CreateApplication(store, UnexpectedAuthentication, UnexpectedDataverse,
            confirmationInput: new StringReader(answer));
        var machine = await RunAsync(app, "env remove dev -f json");
        Assert.Equal(2, machine.Code);
        Assert.Contains("cli.confirmation_required", machine.Error);
        Assert.Equal(saved, await store.FindAsync("Dev", token));
        var result = await RunAsync(app, "env remove dev");
        Assert.Equal(exit, result.Code);
        Assert.Contains(saved.Name, result.Error);
        Assert.Contains(saved.OrganizationUrl.AbsoluteUri, result.Error);
        Assert.Equal(exit == 0 ? null : saved, await store.FindAsync("Dev", token));
    }

    [Fact]
    public async Task RemoveClearsSelectionOnlyForCurrentProfile()
    {
        using var temp = new TemporaryDirectory();
        var store = new FileEnvironmentProfileStore(temp.Path);
        var app = Fakes.CreateApplication(store, UnexpectedAuthentication, UnexpectedDataverse);
        Assert.Equal(0, (await RunAsync(app, "env add dev --url https://contoso.crm.dynamics.com")).Code);
        Assert.Equal(0, (await RunAsync(app, "env add other --url https://other.crm.dynamics.com")).Code);
        Assert.Equal(0, (await RunAsync(app, "env remove other -y")).Code);
        Assert.StartsWith("* dev", (await RunAsync(app, "env list")).Output);
        Assert.Equal(0, (await RunAsync(app, "env add qa --url https://qa.crm.dynamics.com")).Code);
        Assert.Equal(0, (await RunAsync(app, "env remove DEV --yes")).Code);
        Assert.Equal(0, (await RunAsync(app, "env add prod --url https://prod.crm.dynamics.com")).Code);
        Assert.DoesNotContain("*", (await RunAsync(app, "env list")).Output);
        Assert.Null(await store.GetCurrentNameAsync(TestContext.Current.CancellationToken));
        Assert.Equal(5, (await RunAsync(app, "env remove missing")).Code);
    }

    [Fact]
    public async Task LogoutUsesCurrentProfileAndKeepsSelection()
    {
        using var temp = new TemporaryDirectory();
        var store = new FileEnvironmentProfileStore(temp.Path);
        var token = TestContext.Current.CancellationToken;
        await store.AddAsync(Fakes.Profile, token);
        var auth = new FakeAuthentication();
        var app = Fakes.CreateApplication(store, () => auth, UnexpectedDataverse);
        Assert.Equal(0, (await RunAsync(app, "env logout")).Code);
        Assert.Equal(1, auth.SignOutCalls);
        Assert.Equal(Fakes.Profile.Name, await store.GetCurrentNameAsync(token));
    }

    [Fact]
    public async Task RemovedProfileCannotBeSelectedOrRemovedAgainAfterNameReuse()
    {
        using var temp = new TemporaryDirectory();
        var store = new FileEnvironmentProfileStore(temp.Path);
        var token = TestContext.Current.CancellationToken;
        var original = await store.AddAsync(Fakes.Profile, token);
        await store.RemoveAsync(original, token);
        var replacement = await store.AddAsync(original, token);
        Assert.NotEqual(original.Id, replacement.Id);
        await Assert.ThrowsAsync<ProfileConflictException>(() => store.SetCurrentAsync(original, token));
        await Assert.ThrowsAsync<ProfileConflictException>(() => store.RemoveAsync(original, token));
        Assert.Equal(replacement, await store.FindAsync("Dev", token));
    }

    [Fact]
    public async Task RemovingCurrentProfileCannotClearAnotherProcessSelection()
    {
        using var temp = new TemporaryDirectory();
        var remover = new FileEnvironmentProfileStore(temp.Path);
        var selector = new FileEnvironmentProfileStore(temp.Path);
        var token = TestContext.Current.CancellationToken;
        var replacement = await selector.AddAsync(Fakes.Other, token);

        for (var iteration = 0; iteration < 10; iteration++)
        {
            var saved = await remover.AddAsync(Fakes.Profile, token, use: true);
            await Task.WhenAll(remover.RemoveAsync(saved, token), selector.SetCurrentAsync(replacement, token));
            Assert.Equal(replacement.Name, await remover.GetCurrentNameAsync(token));
        }
    }

    [Theory]
    [InlineData(AppCredentialKind.Federated)]
    [InlineData(AppCredentialKind.Certificate)]
    [InlineData(AppCredentialKind.ClientSecret)]
    public async Task WhoAmIRoutesSavedAppCredentialWithoutUserSignIn(AppCredentialKind kind)
    {
        using var temp = new TemporaryDirectory();
        var store = new FileEnvironmentProfileStore(temp.Path);
        var expected = new AppAuthenticationProfile(kind, Guid.NewGuid(), Guid.NewGuid(), "DEV");
        await store.AddAsync(new EnvironmentProfile(Fakes.Profile.Name, Fakes.Profile.OrganizationUrl, expected),
            TestContext.Current.CancellationToken);
        using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(Fakes.SuccessResponse())));
        var app = Fakes.CreateApplication(store, UnexpectedAuthentication, UnexpectedDataverse, profile =>
        {
            Assert.Equal(expected, profile);
            return new DataverseClient(http, new FakeAuthentication());
        });

        var result = await RunAsync(app, "env whoami --env dev --format json");
        Assert.Equal(0, result.Code);
        Assert.Empty(result.Error);
        using var json = JsonDocument.Parse(result.Output);
        Assert.Equal(Fakes.Identity.UserId, json.RootElement.GetProperty("userId").GetGuid());
        Assert.Equal(2, (await RunAsync(app, "env login --env dev")).Code);
        Assert.Equal(0, (await RunAsync(app, "env test dev")).Code);
    }

    [Fact]
    public async Task AppOnlyUnauthorizedResponseSuggestsCheckingApplicationUser()
    {
        using var temp = new TemporaryDirectory();
        var store = new FileEnvironmentProfileStore(temp.Path);
        var authentication = new AppAuthenticationProfile(AppCredentialKind.Federated, Guid.NewGuid(), Guid.NewGuid(), "DEV");
        await store.AddAsync(new EnvironmentProfile(Fakes.Profile.Name, Fakes.Profile.OrganizationUrl, authentication),
            TestContext.Current.CancellationToken);
        using var http = new HttpClient(new StubHttpHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized))));
        var app = Fakes.CreateApplication(store, UnexpectedAuthentication, UnexpectedDataverse,
            _ => new DataverseClient(http, new FakeAuthentication()));

        var result = await RunAsync(app, "env whoami --env dev --format json");
        Assert.Equal(3, result.Code);
        Assert.Empty(result.Output);
        Assert.Contains("Dataverse user", result.Error);
        Assert.DoesNotContain("env login", result.Error);
    }

    private static async Task<(int Code, string Output, string Error)> RunAsync(CliApplication app, string command,
        CancellationToken? cancellationToken = null) =>
        await RunAsync(app, command.Split(' '), cancellationToken);

    private static async Task<(int Code, string Output, string Error)> RunAsync(CliApplication app, string[] args,
        CancellationToken? cancellationToken = null)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await app.RunAsync(args, output, error, cancellationToken ?? TestContext.Current.CancellationToken, redirected: false);
        return (code, output.ToString(), error.ToString());
    }

    private static CliApplication CreateSqlAndFetchXmlApplication(IEnvironmentProfileStore profiles)
    {
        var profileStore = new Lazy<IEnvironmentProfileStore>(() => profiles);
        var connections = new Lazy<BackendConnections>(() => throw new InvalidOperationException("Unexpected Dataverse connection."));
        var sql = new SqlCommands(profileStore, connections);
        var fetchXml = new FetchXmlRunCommand(profileStore, connections);
        return new CliApplication("1.0.0",
        [
            sql.Group(_ => Task.CompletedTask),
            new CliGroup("fetchxml", "Work with FetchXML queries.", [fetchXml.Command])
        ]);
    }

    private static IEnvironmentAuthentication UnexpectedAuthentication() => throw new InvalidOperationException("Unexpected authentication initialization.");
    private static IDataverseConnection UnexpectedDataverse() => throw new InvalidOperationException("Unexpected Dataverse initialization.");
}
