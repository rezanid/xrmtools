#nullable enable
namespace XrmTools.Environments;

using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using XrmTools.Authentication;
using XrmTools.Resources;

/// <summary>
/// One deliberate user action, such as a command or a click. Begin it where the user acts and keep it until the action's
/// work has completed; asynchronous work awaited by the action inherits it. A gesture prompts at most once per environment,
/// never after it started sending changes, and never after it was disposed, so fire-and-forget work, timers and event
/// handlers that outlive the action cannot open sign-in UI. Raise notifications under <see cref="Suppress"/>.
/// </summary>
internal sealed class AuthenticationGesture : IDisposable
{
    private static readonly System.Threading.AsyncLocal<AuthenticationGesture?> current = new();
    private static long lastSequence;
    private readonly HashSet<Guid> recovered = [];
    private readonly AuthenticationGesture? previous;
    private readonly bool ambient;
    private int writesStarted;
    private int ended;

    private AuthenticationGesture(string operation, bool ambient)
    {
        Operation = operation;
        Sequence = Interlocked.Increment(ref lastSequence);
        this.ambient = ambient;
        if (ambient)
        {
            previous = current.Value;
            current.Value = this;
        }
    }

    /// <summary>Starts a gesture for the calling flow. <paramref name="operation"/> is shown if sign-in is needed.</summary>
    public static AuthenticationGesture Begin(string operation) => new(operation, ambient: true);

    /// <summary>The calling flow's gesture while its action is still running; otherwise null.</summary>
    internal static AuthenticationGesture? Current => current.Value is { IsActive: true } gesture ? gesture : null;

    /// <summary>
    /// Runs the calling flow without a gesture until disposed. Use it where an action raises events or starts work that is not
    /// part of the action, such as reloads triggered by a selection change.
    /// </summary>
    internal static Suppression Suppress() => new(current.Value);

    internal readonly struct Suppression : IDisposable
    {
        private readonly AuthenticationGesture? previous;

        internal Suppression(AuthenticationGesture? previous)
        {
            this.previous = previous;
            if (previous is not null)
                current.Value = null;
        }

        public void Dispose()
        {
            if (previous is not null && current.Value is null)
                current.Value = previous;
        }
    }
    /// <summary>A gesture for an explicit sign-in command called without one. Never used to permit a recovery prompt.</summary>
    internal static AuthenticationGesture Detached() => new(Strings.Auth_DefaultOperation, ambient: false);
    internal static long LastSequence => Volatile.Read(ref lastSequence);

    public string Operation { get; }
    public long Sequence { get; }
    public bool WritesStarted => Volatile.Read(ref writesStarted) != 0;
    internal bool IsActive => Volatile.Read(ref ended) == 0;

    /// <summary>Records that a request which may change Dataverse was sent. Later sign-in requirements stop the gesture.</summary>
    public void MarkWritesStarted() => Volatile.Write(ref writesStarted, 1);

    internal bool TryStartRecovery(Guid profileId)
    {
        lock (recovered)
            return recovered.Add(profileId);
    }

    public void Dispose()
    {
        Volatile.Write(ref ended, 1);
        if (ambient && ReferenceEquals(current.Value, this))
            current.Value = previous;
    }
}

/// <summary>What the sign-in confirmation shows. The account is a display name from the cache, when known.</summary>
internal sealed record SignInPrompt(string EnvironmentName, string OrganizationUrl, string? Account, string Operation, string? Reason);

internal sealed record SignInWindow(long Owner, bool UseBroker);

/// <summary>Host interaction for authentication. Visual Studio shows a dialog; tests substitute a fake.</summary>
internal interface IAuthenticationHost
{
    /// <summary>Asks whether to start interactive sign-in. Returns false for Cancel or when <paramref name="token"/> is cancelled.</summary>
    Task<bool> ConfirmSignInAsync(SignInPrompt prompt, CancellationToken token);

    /// <summary>The window that owns the provider's sign-in UI, and whether to use the Windows broker.</summary>
    Task<SignInWindow> GetSignInWindowAsync(CancellationToken token);
}

internal enum AuthenticationState { SignInRequired, SignedIn, CredentialsUnavailable }

/// <summary>
/// What Visual Studio last observed for an environment, without contacting Dataverse. <see cref="Reason"/> is the backend's
/// <c>signInRequired</c> reason, where <c>noSession</c> means confirmed signed out. <see cref="Message"/> is the sanitized
/// backend message for application credential failures.
/// </summary>
internal sealed record AuthenticationStatus(AuthenticationState State, string? Account = null, string? Reason = null, string? Message = null)
{
    public bool IsSignedOut => State == AuthenticationState.SignInRequired && Reason == "noSession";
}

internal sealed class AuthenticationStateChangedEventArgs(Guid profileId, AuthenticationStatus status, bool interactive = false) : EventArgs
{
    public Guid ProfileId { get; } = profileId;
    public AuthenticationStatus Status { get; } = status;
    public AuthenticationState State => Status.State;
    /// <summary>True after an interactive sign-in, which may have chosen a different account.</summary>
    public bool Interactive { get; } = interactive;
}

/// <summary>
/// Owns every interactive sign-in started by Visual Studio. Silent authentication stays a single backend call. Interaction
/// is only offered to deliberate operations, coalesced per environment, confirmed once and never started by background work.
/// </summary>
[Export]
internal sealed class AuthenticationCoordinator : IDisposable
{
    private readonly ICliBackend backend;
    private readonly IAuthenticationHost host;
    private readonly JoinableTaskFactory factory;
    private readonly CancellationTokenSource shutdown = new();
    private readonly object sync = new();
    private readonly Dictionary<FlightKey, Flight> flights = [];
    private readonly Dictionary<FlightKey, Ended> ended = [];
    // Keyed by profile ID and stamped with the identity settings, so a rename keeps the status and an identity edit drops it.
    private readonly Dictionary<Guid, (string Identity, AuthenticationStatus Status)> statuses = [];
    private readonly bool followsProvider;
    private long selectionVersion;

    [ImportingConstructor]
    public AuthenticationCoordinator(ICliBackend backend, IAuthenticationHost host)
        : this(backend, host, ThreadHelper.JoinableTaskFactory)
    {
        followsProvider = true;
        DataverseEnvironmentProvider.EnvironmentChanged += OnSelectionChanged;
    }

    internal AuthenticationCoordinator(ICliBackend backend, IAuthenticationHost host, JoinableTaskFactory factory)
    {
        this.backend = backend;
        this.host = host;
        this.factory = factory;
    }

    /// <summary>
    /// Raised when the observed status of an environment changes: a background operation finds that sign-in is required,
    /// application credentials fail, silent authentication or a sign-in succeeds, or the user signs out. Always raised after
    /// an interactive sign-in. Handlers run on the calling thread without a gesture and must not block.
    /// </summary>
    public event EventHandler<AuthenticationStateChangedEventArgs>? StateChanged;

    /// <summary>
    /// The last observed status of the environment, or null when unknown. Never authenticates or contacts Dataverse. A status
    /// recorded before an identity-related edit of the profile is not returned.
    /// </summary>
    public AuthenticationStatus? GetStatus(DataverseEnvironment environment)
    {
        if (environment.ProfileId is not { } id)
            return null;
        lock (sync)
            return statuses.TryGetValue(id, out var known) && known.Identity == IdentityOf(environment) ? known.Status : null;
    }

    /// <summary>
    /// Returns a binding for the environment's current identity. Authenticates silently first. When interaction is required,
    /// <paramref name="allowInteraction"/> is true and the call runs inside an <see cref="AuthenticationGesture"/>, asks the
    /// user once per gesture and signs in. Otherwise it reports the requirement through <see cref="StateChanged"/> and
    /// throws <c>signInRequired</c>. A caller without a gesture is treated as background work even when it allows
    /// interaction: automatic work such as code generation on save must never open sign-in UI.
    /// </summary>
    public async Task<string> PrepareAsync(DataverseEnvironment environment, bool allowInteraction, CancellationToken token)
    {
        var id = CliDataverseConnection.RequireProfileId(environment);
        // Capture before the first await so a call already in progress when a sign-in is cancelled does not prompt again.
        var gesture = allowInteraction ? AuthenticationGesture.Current : null;
        var version = Volatile.Read(ref selectionVersion);
        try
        {
            var (binding, account) = await ReadBindingAsync(environment, id, token).ConfigureAwait(false);
            Record(environment, new(AuthenticationState.SignedIn, account));
            return binding;
        }
        catch (CliBackendException error) when (error.Code != "signInRequired" && IsApplication(environment) && IsCredentialFailure(error))
        {
            throw Report(environment, error);
        }
        catch (CliBackendException error) when (error.Code == "signInRequired")
        {
            // The action may have finished while silent authentication ran; work that outlives it is background work.
            if (gesture is not { IsActive: true } || IsApplication(environment))
                throw ReportSignInRequired(environment, error);
            if (gesture.WritesStarted)
                throw RequiredAfterWrites(error);
            var binding = await JoinAsync(environment, id, gesture, error, confirm: true, token).ConfigureAwait(false);
            // The sign-in stands, but never continue an operation for an environment the user has since switched away from.
            if (Volatile.Read(ref selectionVersion) != version)
                throw new CliBackendException("environmentChanged", Strings.Auth_EnvironmentChanged);
            return binding;
        }
    }

    /// <summary>
    /// Explicit Sign in and Switch account commands. Opens the account picker without a confirmation, or joins a sign-in
    /// already in progress for the environment. Application credentials never fall back to delegated sign-in.
    /// </summary>
    public Task<string> SignInAsync(DataverseEnvironment environment, CancellationToken token)
    {
        var id = CliDataverseConnection.RequireProfileId(environment);
        if (IsApplication(environment))
            throw new CliBackendException("applicationCredentials", string.Format(Strings.Auth_ApplicationProfile, environment.Name));
        return JoinAsync(environment, id, AuthenticationGesture.Current ?? AuthenticationGesture.Detached(), null, confirm: false, token);
    }

    /// <summary>
    /// Records, without prompting, that work outside a user gesture found sign-in required, and returns the error to throw.
    /// Delegated profiles get a message naming the explicit Sign in command; application profiles keep the original error,
    /// because interactive sign-in cannot fix them.
    /// </summary>
    internal CliBackendException ReportSignInRequired(DataverseEnvironment environment, CliBackendException error)
    {
        if (environment.ProfileId is null)
            return error;
        if (IsApplication(environment))
        {
            Record(environment, new(AuthenticationState.CredentialsUnavailable, Message: error.Message));
            return error;
        }
        Record(environment, new(AuthenticationState.SignInRequired, error.Account, error.Reason));
        return new(error.Code, string.Format(Strings.Auth_SignInRequiredBackground, environment.Name))
        {
            Outcome = error.Outcome, HttpStatus = error.HttpStatus, CorrelationId = error.CorrelationId,
            Reason = error.Reason, Account = error.Account, InputConsumed = error.InputConsumed
        };
    }

    /// <summary>
    /// Records an authentication or credential failure that any consumer observed, and returns the exception to throw. Other
    /// failures are returned unchanged and recorded nowhere.
    /// </summary>
    internal Exception Report(DataverseEnvironment environment, Exception failure)
    {
        if (FindBackendError(failure) is not { } error)
            return failure;
        if (error.Code == "signInRequired")
            return ReportSignInRequired(environment, error);
        if (IsApplication(environment) && IsCredentialFailure(error) && environment.ProfileId is not null)
            Record(environment, new(AuthenticationState.CredentialsUnavailable, Message: error.Message));
        return failure;
    }

    /// <summary>True for sign-in requirements and application credential failures: conditions the user resolves, not bugs.</summary>
    internal static bool IsAuthenticationFailure(Exception failure) =>
        FindBackendError(failure) is { } error && (error.Code == "signInRequired" || IsCredentialFailure(error));

    internal static CliBackendException? FindBackendError(Exception? failure)
    {
        // An AggregateException's InnerException is its first inner exception.
        for (var current = failure; current is not null; current = current.InnerException)
        {
            if (current is CliBackendException error)
                return error;
        }
        return null;
    }

    private static bool IsCredentialFailure(CliBackendException error) =>
        error.Code is "missingCredential" or "authenticationFailed" || error.Code == "tokenRejected" && error.HttpStatus == 401;

    /// <summary>
    /// Clears the environment's local sign-in and records it as signed out. Other environments are unaffected. Application
    /// credentials are stored outside Xrm Tools and are never deleted.
    /// </summary>
    public async Task SignOutAsync(DataverseEnvironment environment, CancellationToken token)
    {
        var id = CliDataverseConnection.RequireProfileId(environment);
        await backend.CallAsync("auth.signOut", new { profileId = id }, null, token).ConfigureAwait(false);
        Record(environment, new(AuthenticationState.SignInRequired, Reason: "noSession"));
    }

    internal void OnSelectionChanged(DataverseEnvironment _) => Interlocked.Increment(ref selectionVersion);

    /// <summary>The number of interactive sign-ins still running.</summary>
    internal int ActiveSignIns
    {
        get
        {
            lock (sync)
                return flights.Count;
        }
    }

    /// <summary>A profile with an application secret or certificate signs in without a user. It never gets a picker.</summary>
    internal static bool IsApplication(DataverseEnvironment environment) =>
        environment.ConnectionString is { } connection && AuthenticationParameters.TryParse(connection, out var settings) &&
        (!string.IsNullOrWhiteSpace(settings.ClientSecret) || !string.IsNullOrWhiteSpace(settings.CertificateThumbprint));

    private async Task<string> JoinAsync(DataverseEnvironment environment, Guid id, AuthenticationGesture gesture,
        CliBackendException? requirement, bool confirm, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var key = new FlightKey(id, Normalize(environment.Url));
        Flight flight;
        var recovered = false;
        lock (sync)
        {
            if (!flights.TryGetValue(key, out flight!))
            {
                if (confirm)
                {
                    // A gesture that began before the last sign-in ended shares that result; a later action may prompt again.
                    if (ended.TryGetValue(key, out var last) && gesture.Sequence <= last.Watermark)
                        last.Failure.Throw();
                    recovered = !gesture.TryStartRecovery(id);
                }
                if (!recovered)
                {
                    var prompt = new SignInPrompt(environment.Name ?? "", environment.Url ?? "", requirement?.Account, gesture.Operation,
                        requirement?.Reason);
                    flight = new Flight(key, environment, prompt, confirm, CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token));
                    flights.Add(key, flight);
                    // The flight is shared by every waiter and must not carry the leader's gesture into its own work.
                    using (AuthenticationGesture.Suppress())
                        flight.Task = factory.RunAsync(() => RunAsync(flight));
                }
            }
            else
                gesture.TryStartRecovery(id);
            if (!recovered)
                flight.Waiters++;
        }
        // This action already had its sign-in, which may have succeeded after this call's silent attempt failed. Check once
        // more instead of reporting a stale requirement; never open a second picker for the same action.
        if (recovered)
        {
            var (binding, account) = await ReadBindingAsync(environment, id, token).ConfigureAwait(false);
            Record(environment, new(AuthenticationState.SignedIn, account));
            return binding;
        }
        try { return await flight.Task!.JoinAsync(token).ConfigureAwait(false); }
        finally
        {
            bool abandon;
            lock (sync)
                abandon = --flight.Waiters == 0 && !flight.Done;
            // Stop the shared sign-in once nobody is waiting for it, for example when every caller was cancelled.
            if (abandon)
            {
                try { flight.Cancellation.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task<string> RunAsync(Flight flight)
    {
        // Always leave the lock and the caller's context before any work, even if the backend completes synchronously.
        await TaskScheduler.Default.SwitchTo(alwaysYield: true);
        var token = flight.Cancellation.Token;
        ExceptionDispatchInfo? failure = null;
        try
        {
            var prompt = flight.Prompt;
            if (flight.Confirm)
            {
                // Another flight, process or the CLI may have signed in since the caller's own attempt.
                try
                {
                    var (binding, account) = await ReadBindingAsync(flight.Environment, flight.Key.ProfileId, token).ConfigureAwait(false);
                    flight.Account = account;
                    return binding;
                }
                catch (CliBackendException error) when (error.Code == "signInRequired")
                {
                    prompt = prompt with { Account = error.Account ?? prompt.Account, Reason = error.Reason ?? prompt.Reason };
                }
                if (!await host.ConfirmSignInAsync(prompt, token).ConfigureAwait(false))
                    throw new SignInCancelledException();
            }
            var window = await host.GetSignInWindowAsync(token).ConfigureAwait(false);
            try { return await SignInAsync(flight, window.UseBroker ? "wam" : "browser", window.Owner, token).ConfigureAwait(false); }
            catch (CliBackendException error) when (error.Code == "wamUnavailable")
            {
                return await SignInAsync(flight, "browser", window.Owner, token).ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            failure = ExceptionDispatchInfo.Capture(error);
            throw;
        }
        finally
        {
            lock (sync)
            {
                flight.Done = true;
                flights.Remove(flight.Key);
                if (failure is null)
                    ended.Remove(flight.Key);
                else
                    ended[flight.Key] = new(AuthenticationGesture.LastSequence, failure);
            }
            flight.Cancellation.Dispose();
            if (failure is null)
                Record(flight.Environment, new(AuthenticationState.SignedIn, flight.Account), interactive: flight.Interactive);
        }
    }

    private async Task<string> SignInAsync(Flight flight, string method, long owner, CancellationToken token)
    {
        var reply = await backend.CallAsync("auth.signIn", new
        {
            profileId = flight.Key.ProfileId, organizationUrl = flight.Environment.Url, signInMethod = method, ownerWindow = owner
        }, null, token).ConfigureAwait(false);
        flight.Interactive = true;
        flight.Account = AccountOf(reply);
        // The sign-in reply carries the new binding and account, so no separate identity request follows.
        return reply.GetProperty("binding").GetString()!;
    }

    private async Task<(string Binding, string? Account)> ReadBindingAsync(DataverseEnvironment environment, Guid id, CancellationToken token)
    {
        var reply = await backend.CallAsync("auth.prepare", new { profileId = id, organizationUrl = environment.Url }, null, token)
            .ConfigureAwait(false);
        return (reply.GetProperty("binding").GetString()!, AccountOf(reply));
    }

    private static string? AccountOf(System.Text.Json.JsonElement reply) =>
        reply.TryGetProperty("account", out var account) && account.ValueKind == System.Text.Json.JsonValueKind.String
            ? account.GetString()
            : null;

    // Identity settings only: URL, client, tenant and credential references. The display name is excluded.
    private static string IdentityOf(DataverseEnvironment environment) => environment.ConnectionString ?? "";

    /// <summary>Stores the status and raises <see cref="StateChanged"/> only when it changed, or after an interactive sign-in.</summary>
    private void Record(DataverseEnvironment environment, AuthenticationStatus status, bool interactive = false)
    {
        if (environment.ProfileId is not { } id)
            return;
        var identity = IdentityOf(environment);
        bool changed;
        lock (sync)
        {
            var known = statuses.TryGetValue(id, out var old) && old.Identity == identity;
            // A silent success may reuse a token that carries no account name; keep the account already known.
            if (!interactive && known && status is { State: AuthenticationState.SignedIn, Account: null } &&
                old.Status.State == AuthenticationState.SignedIn)
                status = old.Status;
            changed = interactive || !known || old.Status != status;
            statuses[id] = (identity, status);
        }
        if (changed)
            RaiseStateChanged(id, status, interactive);
    }

    // Handlers may start recovery work, such as reloading Explorer. That work belongs to no user action.
    private void RaiseStateChanged(Guid id, AuthenticationStatus status, bool interactive)
    {
        using (AuthenticationGesture.Suppress())
            StateChanged?.Invoke(this, new(id, status, interactive));
    }

    internal static CliBackendException RequiredAfterWrites(CliBackendException error) =>
        new(error.Code, Strings.Auth_RequiredAfterWrites)
        {
            Outcome = error.Outcome,
            HttpStatus = error.HttpStatus,
            CorrelationId = error.CorrelationId,
            Reason = error.Reason,
            Account = error.Account,
            InputConsumed = error.InputConsumed
        };

    private static string Normalize(string? url) => (url ?? "").TrimEnd('/').ToLowerInvariant();

    public void Dispose()
    {
        if (followsProvider)
            DataverseEnvironmentProvider.EnvironmentChanged -= OnSelectionChanged;
        shutdown.Cancel();
    }

    private readonly record struct FlightKey(Guid ProfileId, string OrganizationUrl);

    private sealed record Ended(long Watermark, ExceptionDispatchInfo Failure);

    private sealed class Flight(FlightKey key, DataverseEnvironment environment, SignInPrompt prompt, bool confirm,
        CancellationTokenSource cancellation)
    {
        public FlightKey Key { get; } = key;
        public DataverseEnvironment Environment { get; } = environment;
        public SignInPrompt Prompt { get; } = prompt;
        public bool Confirm { get; } = confirm;
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public JoinableTask<string>? Task { get; set; }
        public int Waiters { get; set; }
        public bool Done { get; set; }
        public bool Interactive { get; set; }
        public string? Account { get; set; }
    }
}

/// <summary>The user dismissed a sign-in. Callers treat it like any cancellation and report nothing further.</summary>
internal sealed class SignInCancelledException() : OperationCanceledException(Strings.Auth_SignInCancelled);
