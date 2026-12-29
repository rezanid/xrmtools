using XrmTools.Connections;
using System.Diagnostics;

namespace XrmTools.Cli.Tests;

public sealed class AuthenticationRevisionTests
{
    [Fact]
    public async Task InterruptedOtherProcessIsRecoveredWithoutReusingItsRevision()
    {
        using var directory = new TemporaryDirectory();
        using var revisions = new AuthenticationRevisionStore(directory.Path);
        var revision = revisions.ForProfile("Dev");
        var initial = revision.Value;
        using var http = new HttpClient();
        var connection = new DataverseEnvironmentConnection(
            new EnvironmentProfile("Dev", new Uri("https://example.crm.dynamics.com/")),
            new DataverseWebApi(http, new RollingAuthentication()), revisions);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(info.FileName), "dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(typeof(AuthenticationRevisionTests).Assembly.Location);
        info.ArgumentList.Add("-method");
        info.ArgumentList.Add("XrmTools.Cli.Tests.AuthenticationRevisionTests.MutationChild");
        info.Environment["XRMTOOLS_REVISION_TEST_CHILD"] = directory.Path;
        using var child = Process.Start(info) ?? throw new InvalidOperationException("Could not start revision test child.");
        try
        {
            string? line;
            do
            {
                line = await child.StandardOutput.ReadLineAsync(timeout.Token);
                Assert.NotNull(line);
            } while (line != "revision-child-ready");
            Assert.False(AuthenticationRevision.IsStable(revision.Value));
            Assert.False(revision.TryRecover());
            child.Kill();
            await child.WaitForExitAsync(timeout.Token);
            while (true)
            {
                try
                {
                    _ = DataverseMetadata.OpenSession(connection, timeout.Token);
                    break;
                }
                catch (ConnectionException)
                {
                    await Task.Delay(20, timeout.Token);
                }
            }
            Assert.True(AuthenticationRevision.IsStable(revision.Value));
            Assert.NotEqual(initial, revision.Value);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill();
                await child.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    [Fact]
    public async Task MutationChild()
    {
        var directory = Environment.GetEnvironmentVariable("XRMTOOLS_REVISION_TEST_CHILD");
        if (directory is null) return;
        using var revisions = new AuthenticationRevisionStore(directory);
        if (Environment.GetEnvironmentVariable("XRMTOOLS_REVISION_TEST_CREATE") == "1")
        {
            Console.WriteLine("revision-child-ready");
            await Console.Out.FlushAsync(TestContext.Current.CancellationToken);
            await Console.In.ReadLineAsync(TestContext.Current.CancellationToken);
            using (await revisions.ForProfile("Dev").BeginChangeAsync(TestContext.Current.CancellationToken)) { }
            return;
        }
        if (Environment.GetEnvironmentVariable("XRMTOOLS_REVISION_TEST_SIGNOUT") == "1")
        {
            var authentication = new RevisionedEnvironmentAuthentication(new RollingAuthentication(), revisions);
            await authentication.SignOutAsync(Fakes.Profile, TestContext.Current.CancellationToken);
            return;
        }
        using var mutation = await revisions.ForProfile("Dev").BeginChangeAsync(TestContext.Current.CancellationToken);
        Console.WriteLine("revision-child-ready");
        await Console.Out.FlushAsync(TestContext.Current.CancellationToken);
        await Task.Delay(Timeout.InfiniteTimeSpan, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ConcurrentProcessesInitializeTheSameRevision()
    {
        using var directory = new TemporaryDirectory();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var first = StartChild();
        Process? second = null;
        try
        {
            second = StartChild();
            await Task.WhenAll(WaitUntilReadyAsync(first), WaitUntilReadyAsync(second));
            await first.StandardInput.WriteLineAsync("start".AsMemory(), timeout.Token);
            await first.StandardInput.FlushAsync(timeout.Token);
            await second.StandardInput.WriteLineAsync("start".AsMemory(), timeout.Token);
            await second.StandardInput.FlushAsync(timeout.Token);
            await Task.WhenAll(first.WaitForExitAsync(timeout.Token), second.WaitForExitAsync(timeout.Token));
            Assert.Equal(0, first.ExitCode);
            Assert.Equal(0, second.ExitCode);
            using var observer = new AuthenticationRevisionStore(directory.Path);
            Assert.Equal(4, observer.ForProfile("Dev").Value);
        }
        finally
        {
            foreach (var child in second is null ? new[] { first } : new[] { first, second })
                if (!child.HasExited)
                {
                    child.Kill();
                    await child.WaitForExitAsync(CancellationToken.None);
                }
            second?.Dispose();
        }

        Process StartChild()
        {
            var info = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            if (string.Equals(Path.GetFileNameWithoutExtension(info.FileName), "dotnet", StringComparison.OrdinalIgnoreCase))
                info.ArgumentList.Add(typeof(AuthenticationRevisionTests).Assembly.Location);
            info.ArgumentList.Add("-method");
            info.ArgumentList.Add("XrmTools.Cli.Tests.AuthenticationRevisionTests.MutationChild");
            info.Environment["XRMTOOLS_REVISION_TEST_CHILD"] = directory.Path;
            info.Environment["XRMTOOLS_REVISION_TEST_CREATE"] = "1";
            return Process.Start(info) ?? throw new InvalidOperationException("Could not start revision test child.");
        }

        async Task WaitUntilReadyAsync(Process child)
        {
            string? line;
            do
            {
                line = await child.StandardOutput.ReadLineAsync(timeout.Token);
                Assert.NotNull(line);
            } while (line != "revision-child-ready");
        }
    }

    [Fact]
    public async Task ChildProcessSignOutInvalidatesCachedTokenLease()
    {
        using var directory = new TemporaryDirectory();
        using var revisions = new AuthenticationRevisionStore(directory.Path);
        using var http = new HttpClient();
        var authentication = new RollingAuthentication { ExpiryMinutes = 60 };
        var connections = new BackendConnections(http, _ => authentication, revisions);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        Assert.Equal("user:first", (await connections.GetTokenLeaseAsync(Fakes.Profile, timeout.Token)).Principal);
        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(info.FileName), "dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(typeof(AuthenticationRevisionTests).Assembly.Location);
        info.ArgumentList.Add("-method");
        info.ArgumentList.Add("XrmTools.Cli.Tests.AuthenticationRevisionTests.MutationChild");
        info.Environment["XRMTOOLS_REVISION_TEST_CHILD"] = directory.Path;
        info.Environment["XRMTOOLS_REVISION_TEST_SIGNOUT"] = "1";
        using var child = Process.Start(info) ?? throw new InvalidOperationException("Could not start revision test child.");
        try
        {
            await child.WaitForExitAsync(timeout.Token);
            Assert.Equal(0, child.ExitCode);
            authentication.Principal = "user:second";
            Assert.Equal("user:second", (await connections.GetTokenLeaseAsync(Fakes.Profile, timeout.Token)).Principal);
            Assert.Equal(2, authentication.Acquisitions);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill();
                await child.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    [Fact]
    public async Task MutationsAreVisibleAcrossStoresAndIsolatedByProfile()
    {
        using var directory = new TemporaryDirectory();
        using var first = new AuthenticationRevisionStore(directory.Path);
        using var second = new AuthenticationRevisionStore(directory.Path);
        var writer = first.ForProfile("Dev");
        var reader = second.ForProfile("dev");
        var other = second.ForProfile("Other");
        var initial = reader.Value;
        using (await writer.BeginChangeAsync(TestContext.Current.CancellationToken))
        {
            Assert.False(AuthenticationRevision.IsStable(reader.Value));
            Assert.False(reader.TryRecover());
            Assert.Equal(0, other.Value);
        }
        Assert.True(AuthenticationRevision.IsStable(reader.Value));
        Assert.NotEqual(initial, reader.Value);
        Assert.Equal(0, other.Value);
    }

    [Fact]
    public async Task ActiveMutationCompletesAfterStoreDisposal()
    {
        using var directory = new TemporaryDirectory();
        using var observer = new AuthenticationRevisionStore(directory.Path);
        var observed = observer.ForProfile("Dev");
        var initial = observed.Value;
        var store = new AuthenticationRevisionStore(directory.Path);
        var revision = store.ForProfile("Dev");
        var mutation = await revision.BeginChangeAsync(TestContext.Current.CancellationToken);
        store.Dispose();
        Assert.False(AuthenticationRevision.IsStable(observed.Value));
        Assert.False(observed.TryRecover());
        mutation.Dispose();
        Assert.True(AuthenticationRevision.IsStable(observed.Value));
        Assert.NotEqual(initial, observed.Value);
        Assert.Throws<ObjectDisposedException>(() => revision.Value);
        Assert.Throws<ObjectDisposedException>(() => store.ForProfile("Dev"));
        store.Dispose();
    }

    [Fact]
    public void FailedRecoveryClosesTheInitializedMapping()
    {
        using var directory = new TemporaryDirectory();
        using (var seed = new AuthenticationRevisionStore(directory.Path))
            _ = seed.ForProfile("Dev");
        var revisionPath = Directory.GetFiles(directory.Path, "*.revision").Single();
        var lockPath = Directory.GetFiles(directory.Path, "*.lock").Single();
        File.WriteAllBytes(revisionPath, BitConverter.GetBytes(1L));
        File.Delete(lockPath);
        Directory.CreateDirectory(lockPath);
        using var store = new AuthenticationRevisionStore(directory.Path);
        var error = Record.Exception(() => store.ForProfile("Dev"));
        Assert.True(error is IOException or UnauthorizedAccessException);
        File.Move(revisionPath, revisionPath + ".closed");
    }

    [Fact]
    public async Task DisposingStoreCancelsAWriterWaitingForTheLock()
    {
        using var directory = new TemporaryDirectory();
        using var owner = new AuthenticationRevisionStore(directory.Path);
        var waiter = new AuthenticationRevisionStore(directory.Path);
        using var held = await owner.ForProfile("Dev").BeginChangeAsync(TestContext.Current.CancellationToken);
        var pending = waiter.ForProfile("Dev").BeginChangeAsync(TestContext.Current.CancellationToken);
        waiter.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await pending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DisposingStoreCancelsBlockedInitialization()
    {
        using var directory = new TemporaryDirectory();
        using (var seed = new AuthenticationRevisionStore(directory.Path))
            _ = seed.ForProfile("Dev");
        var revisionPath = Directory.GetFiles(directory.Path, "*.revision").Single();
        var lockPath = Directory.GetFiles(directory.Path, "*.lock").Single();
        File.WriteAllBytes(revisionPath, []);
        using var held = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var store = new AuthenticationRevisionStore(directory.Path);
        var initialization = Task.Run(() => store.ForProfile("Dev"), timeout.Token);
        try
        {
            while (true)
            {
                try { using var probe = new FileStream(revisionPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException) { break; }
                await Task.Delay(10, timeout.Token);
            }
            await Task.Run(store.Dispose, timeout.Token).WaitAsync(timeout.Token);
            await Assert.ThrowsAsync<ObjectDisposedException>(async () => await initialization);
        }
        finally { store.Dispose(); }
    }

    [Fact]
    public async Task ConcurrentWritersSerializeAndReadersCannotRecoverActiveMutation()
    {
        using var directory = new TemporaryDirectory();
        using var first = new AuthenticationRevisionStore(directory.Path);
        using var second = new AuthenticationRevisionStore(directory.Path);
        using var observer = new AuthenticationRevisionStore(directory.Path);
        var reader = observer.ForProfile("Dev");
        int active = 0;
        var token = TestContext.Current.CancellationToken;
        await Task.WhenAll(WriteAsync(first.ForProfile("Dev")), WriteAsync(second.ForProfile("Dev")));
        Assert.Equal(64, reader.Value);

        async Task WriteAsync(AuthenticationRevision revision)
        {
            for (int i = 0; i < 16; i++)
            {
                using var change = await revision.BeginChangeAsync(token);
                Assert.Equal(1, Interlocked.Increment(ref active));
                try
                {
                    Assert.False(AuthenticationRevision.IsStable(reader.Value));
                    Assert.False(reader.TryRecover());
                    await Task.Yield();
                }
                finally { Interlocked.Decrement(ref active); }
            }
        }
    }

    [Fact]
    public async Task ProfileEditsOnlyInvalidateChangedProfiles()
    {
        using var directory = new TemporaryDirectory();
        using var revisions = new AuthenticationRevisionStore(Path.Combine(directory.Path, "revisions"));
        var store = new FileEnvironmentProfileStore(Path.Combine(directory.Path, "profiles"), revisions);
        var token = TestContext.Current.CancellationToken;
        await store.AddAsync(Fakes.Profile, token);
        var other = new EnvironmentProfile("Other", Fakes.Profile.OrganizationUrl);
        await store.AddAsync(other, token);
        var devRevision = revisions.ForProfile("Dev").Value;
        var otherRevision = revisions.ForProfile("Other").Value;
        await store.SetCurrentAsync(Fakes.Profile, token);
        Assert.Equal(devRevision, revisions.ForProfile("Dev").Value);
        Assert.Equal(otherRevision, revisions.ForProfile("Other").Value);
        var catalog = await store.ReadCatalogAsync(token);
        var changed = new EnvironmentProfile("Dev", Fakes.Profile.OrganizationUrl,
            userAuthentication: new UserAuthenticationProfile(Guid.NewGuid()));
        await store.SaveAsync(catalog.Revision, [changed, other], catalog.Current, token);
        Assert.NotEqual(devRevision, revisions.ForProfile("Dev").Value);
        Assert.Equal(otherRevision, revisions.ForProfile("Other").Value);
    }

    [Fact]
    public async Task TokenAcquisitionDoesNotPublishAcrossMutation()
    {
        using var directory = new TemporaryDirectory();
        using var revisions = new AuthenticationRevisionStore(directory.Path);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<AccessTokenLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new DelayedAuthentication(started, finish);
        var authentication = new RevisionedEnvironmentAuthentication(inner, revisions);
        var token = TestContext.Current.CancellationToken;
        var pending = authentication.GetTokenLeaseAsync(Fakes.Profile, token);
        await started.Task.WaitAsync(token);
        using (await revisions.ForProfile("Dev").BeginChangeAsync(token)) { }
        finish.SetResult(new("test", DateTimeOffset.UtcNow.AddHours(1)) { Principal = "old" });
        await Assert.ThrowsAsync<AuthenticationChangedException>(() => pending);
    }

    [Fact]
    public async Task TokenLeaseInvalidatesAcrossStoresButSameIdentityRenewalDoesNot()
    {
        using var directory = new TemporaryDirectory();
        using var writer = new AuthenticationRevisionStore(directory.Path);
        using var reader = new AuthenticationRevisionStore(directory.Path);
        using var http = new HttpClient();
        var authentication = new RollingAuthentication();
        var connections = new BackendConnections(http, _ => authentication, reader);
        var revision = reader.ForProfile("Dev");
        var token = TestContext.Current.CancellationToken;
        var initial = revision.Value;
        await connections.GetTokenLeaseAsync(Fakes.Profile, token);
        await connections.GetTokenLeaseAsync(Fakes.Profile, token);
        Assert.Equal(initial, revision.Value);
        authentication.Principal = "user:second";
        await connections.GetTokenLeaseAsync(Fakes.Profile, token);
        Assert.NotEqual(initial, revision.Value);
        var afterSwitch = revision.Value;
        authentication.Principal = "user:third";
        using (await writer.ForProfile("Dev").BeginChangeAsync(token)) { }
        Assert.Equal("user:third", (await connections.GetTokenLeaseAsync(Fakes.Profile, token)).Principal);
        Assert.NotEqual(afterSwitch, revision.Value);
    }

    [Fact]
    public async Task CachedTokenIsDiscardedWhenAnotherStoreChangesIdentity()
    {
        using var directory = new TemporaryDirectory();
        using var writer = new AuthenticationRevisionStore(directory.Path);
        using var reader = new AuthenticationRevisionStore(directory.Path);
        using var http = new HttpClient();
        var authentication = new RollingAuthentication { ExpiryMinutes = 60 };
        var connections = new BackendConnections(http, _ => authentication, reader);
        var token = TestContext.Current.CancellationToken;
        Assert.Equal("user:first", (await connections.GetTokenLeaseAsync(Fakes.Profile, token)).Principal);
        authentication.Principal = "user:second";
        Assert.Equal("user:first", (await connections.GetTokenLeaseAsync(Fakes.Profile, token)).Principal);
        Assert.Equal(1, authentication.Acquisitions);
        using (await writer.ForProfile("Dev").BeginChangeAsync(token)) { }
        Assert.Equal("user:second", (await connections.GetTokenLeaseAsync(Fakes.Profile, token)).Principal);
        Assert.Equal(2, authentication.Acquisitions);
    }

    [Fact]
    public async Task StaleResolvedProfileIsRejectedAfterProfileEdit()
    {
        using var directory = new TemporaryDirectory();
        using var revisions = new AuthenticationRevisionStore(Path.Combine(directory.Path, "revisions"));
        var profiles = new FileEnvironmentProfileStore(Path.Combine(directory.Path, "profiles"), revisions);
        var token = TestContext.Current.CancellationToken;
        await profiles.AddAsync(Fakes.Profile, token);
        var original = (await profiles.FindAsync("Dev", token))!;
        using var http = new HttpClient();
        int checks = 0;
        var authentication = new RollingAuthentication { ExpiryMinutes = 60 };
        var connections = new BackendConnections(http, _ => authentication, revisions, async (profile, ct) =>
        {
            checks++;
            return profile == await profiles.FindAsync(profile.Name, ct);
        });
        await connections.GetTokenLeaseAsync(original, token);
        await connections.GetTokenLeaseAsync(original, token);
        Assert.Equal(1, checks);
        var changed = new EnvironmentProfile("Dev", original.OrganizationUrl,
            userAuthentication: new UserAuthenticationProfile(Guid.NewGuid()));
        var catalog = await profiles.ReadCatalogAsync(token);
        await profiles.SaveAsync(catalog.Revision, [changed], catalog.Current, token);
        await Assert.ThrowsAsync<ProfileConflictException>(() => connections.GetTokenLeaseAsync(original, token));
        await connections.GetTokenLeaseAsync(changed, token);
        Assert.Equal(3, checks);
    }

    [Fact]
    public async Task InFlightHttpResponseIsRejectedAfterIdentityChange()
    {
        using var directory = new TemporaryDirectory();
        using var writer = new AuthenticationRevisionStore(directory.Path);
        using var reader = new AuthenticationRevisionStore(directory.Path);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new StubHttpHandler((_, _) =>
        {
            started.TrySetResult();
            return response.Task;
        }));
        var connections = new BackendConnections(http, _ => new RollingAuthentication(), reader);
        var token = TestContext.Current.CancellationToken;
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/data/v9.2/WhoAmI", UriKind.Relative));
        var pending = connections.SendAsync(Fakes.Profile, request, token, null, null);
        await started.Task.WaitAsync(token);
        using (await writer.ForProfile("Dev").BeginChangeAsync(token)) { }
        response.SetResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        await Assert.ThrowsAsync<AuthenticationChangedException>(() => pending);
    }

    [Fact]
    public async Task IdentityChangeDuringRenewalPreventsHttpSend()
    {
        using var directory = new TemporaryDirectory();
        using var revisions = new AuthenticationRevisionStore(directory.Path);
        using var http = new HttpClient(new StubHttpHandler((_, _) =>
            throw new InvalidOperationException("The changed identity must not send the old request.")));
        var authentication = new RollingAuthentication();
        var connections = new BackendConnections(http, _ => authentication, revisions);
        var token = TestContext.Current.CancellationToken;
        await connections.GetTokenLeaseAsync(Fakes.Profile, token);
        authentication.Principal = "user:second";
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/data/v9.2/WhoAmI", UriKind.Relative));
        await Assert.ThrowsAsync<AuthenticationChangedException>(() => connections.SendAsync(Fakes.Profile, request, token, null, null));
    }

    [Fact]
    public async Task ConcurrentMutationRejectsAnInFlightRenewal()
    {
        using var directory = new TemporaryDirectory();
        using var writer = new AuthenticationRevisionStore(directory.Path);
        using var reader = new AuthenticationRevisionStore(directory.Path);
        using var http = new HttpClient();
        var authentication = new BlockingRenewalAuthentication();
        var connections = new BackendConnections(http, _ => authentication, reader);
        var token = TestContext.Current.CancellationToken;
        await connections.GetTokenLeaseAsync(Fakes.Profile, token);
        var pending = connections.GetTokenLeaseAsync(Fakes.Profile, token);
        await authentication.Started.Task.WaitAsync(token);
        using (await writer.ForProfile("Dev").BeginChangeAsync(token)) { }
        authentication.Finish.SetResult(new("test", DateTimeOffset.UtcNow.AddHours(1)) { Principal = "user:second" });
        await Assert.ThrowsAsync<AuthenticationChangedException>(() => pending);
    }

    [Fact]
    public async Task CanceledWriterDoesNotModifyAnActiveMutation()
    {
        using var directory = new TemporaryDirectory();
        using var first = new AuthenticationRevisionStore(directory.Path);
        using var second = new AuthenticationRevisionStore(directory.Path);
        var writer = first.ForProfile("Dev");
        var contender = second.ForProfile("Dev");
        using var mutation = await writer.BeginChangeAsync(TestContext.Current.CancellationToken);
        var active = writer.Value;
        using var cancellation = new CancellationTokenSource();
        var pending = contender.BeginChangeAsync(cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(active, writer.Value);
        Assert.False(contender.TryRecover());
    }

    private sealed class RollingAuthentication : IEnvironmentAuthentication
    {
        public string Principal { get; set; } = "user:first";
        public int ExpiryMinutes { get; init; } = 1;
        public int Acquisitions { get; private set; }
        public Task SignInAsync(EnvironmentProfile profile, InteractiveSignInMethod method,
            Func<string, Task> showInstructions, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SignOutAsync(EnvironmentProfile profile, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<string> GetAccessTokenAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
            Task.FromResult("test");
        public Task<AccessTokenLease> GetTokenLeaseAsync(EnvironmentProfile profile, CancellationToken cancellationToken)
        {
            Acquisitions++;
            return Task.FromResult(new AccessTokenLease("test", DateTimeOffset.UtcNow.AddMinutes(ExpiryMinutes)) { Principal = Principal });
        }
    }

    private sealed class DelayedAuthentication(TaskCompletionSource started,
        TaskCompletionSource<AccessTokenLease> finish) : IEnvironmentAuthentication
    {
        public Task SignInAsync(EnvironmentProfile profile, InteractiveSignInMethod method,
            Func<string, Task> showInstructions, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SignOutAsync(EnvironmentProfile profile, CancellationToken cancellationToken) => Task.CompletedTask;
        public async Task<string> GetAccessTokenAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
            (await GetTokenLeaseAsync(profile, cancellationToken)).Value;
        public Task<AccessTokenLease> GetTokenLeaseAsync(EnvironmentProfile profile, CancellationToken cancellationToken)
        {
            started.TrySetResult();
            return finish.Task.WaitAsync(cancellationToken);
        }

    }

    private sealed class BlockingRenewalAuthentication : IEnvironmentAuthentication
    {
        private int acquisitions;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<AccessTokenLease> Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task SignInAsync(EnvironmentProfile profile, InteractiveSignInMethod method,
            Func<string, Task> showInstructions, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SignOutAsync(EnvironmentProfile profile, CancellationToken cancellationToken) => Task.CompletedTask;
        public async Task<string> GetAccessTokenAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
            (await GetTokenLeaseAsync(profile, cancellationToken)).Value;
        public Task<AccessTokenLease> GetTokenLeaseAsync(EnvironmentProfile profile, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref acquisitions) == 1)
                return Task.FromResult(new AccessTokenLease("test", DateTimeOffset.UtcNow.AddMinutes(1)) { Principal = "user:first" });
            Started.TrySetResult();
            return Finish.Task.WaitAsync(cancellationToken);
        }
    }
}
