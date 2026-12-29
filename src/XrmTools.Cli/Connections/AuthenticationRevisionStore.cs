using System.IO.MemoryMappedFiles;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace XrmTools.Connections;

/// <summary>Shares opaque, per-profile authentication revisions between local processes.</summary>
public sealed class AuthenticationRevisionStore(string directory) : IDisposable
{
    private readonly Dictionary<string, AuthenticationRevision> revisions =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly object gate = new();
    private readonly CancellationTokenSource shutdown = new();
    private int disposalStarted;

    public AuthenticationRevision ForProfile(string profileName)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposalStarted) != 0, this);
            EnvironmentProfile.ValidateName(profileName);
            if (!revisions.TryGetValue(profileName, out var revision))
            {
                try { revision = new AuthenticationRevision(directory, profileName, shutdown.Token); }
                catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
                {
                    throw new ObjectDisposedException(nameof(AuthenticationRevisionStore));
                }
                revisions.Add(profileName, revision);
            }
            return revision;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposalStarted, 1) != 0) return;
        try { shutdown.Cancel(); }
        finally
        {
            try
            {
                lock (gate)
                {
                    foreach (var revision in revisions.Values)
                        revision.Dispose();
                    revisions.Clear();
                }
            }
            finally { shutdown.Dispose(); }
        }
    }
}

/// <summary>
/// A mapped revision can be read without opening files. Odd values indicate an
/// authentication or profile mutation in progress and must not be used for metadata.
/// </summary>
public sealed class AuthenticationRevision : IDisposable
{
    private const int Size = sizeof(long);
    private readonly string lockPath;
    private readonly MemoryMappedFile mapping;
    private readonly MemoryMappedViewAccessor view;
    private readonly SafeMemoryMappedViewHandle handle;
    private readonly long pointerOffset;
    private readonly object gate = new();
    private readonly CancellationTokenSource shutdown = new();
    private int activeOperations;
    private bool disposed;

    internal AuthenticationRevision(string directory, string profileName, CancellationToken initializationToken)
    {
        Directory.CreateDirectory(directory);
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(profileName.ToUpperInvariant())));
        var path = Path.Combine(directory, key + ".revision");
        lockPath = Path.Combine(directory, key + ".lock");
        using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        if (file.Length == 0)
        {
            using var initialization = AcquireLockAsync(initializationToken).GetAwaiter().GetResult();
            if (file.Length == 0)
            {
                file.SetLength(Size);
                file.Flush(flushToDisk: true);
            }
        }
        if (file.Length != Size)
            throw new AuthenticationFailureException(AuthenticationFailureKind.StorageUnavailable,
                "The authentication revision file is invalid.");

        var createdMapping = MemoryMappedFile.CreateFromFile(file, null, Size, MemoryMappedFileAccess.ReadWrite,
            HandleInheritability.None, leaveOpen: false);
        MemoryMappedViewAccessor? createdView = null;
        try
        {
            createdView = createdMapping.CreateViewAccessor(0, Size, MemoryMappedFileAccess.ReadWrite);
            mapping = createdMapping;
            view = createdView;
            handle = view.SafeMemoryMappedViewHandle;
            pointerOffset = view.PointerOffset;
            if (!IsStable(ReadValue()))
                TryRecover();
        }
        catch
        {
            try { createdView?.Dispose(); }
            finally
            {
                try { createdMapping.Dispose(); }
                finally { shutdown.Dispose(); }
            }
            throw;
        }
    }

    /// <summary>A stable revision is even; an odd revision must fail closed.</summary>
    public long Value
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed), this);
            return ReadValue();
        }
    }

    private unsafe long ReadValue()
    {
        byte* pointer = null;
        handle.AcquirePointer(ref pointer);
        try { return Volatile.Read(ref *(long*)(pointer + pointerOffset)); }
        finally { handle.ReleasePointer(); }
    }

    public static bool IsStable(long value) => (value & 1) == 0;

    /// <summary>
    /// Marks the profile unavailable before a mutation and publishes a new stable
    /// revision when the returned lease is disposed, including on failure.
    /// </summary>
    public async Task<IDisposable> BeginChangeAsync(CancellationToken cancellationToken, long? expectedRevision = null)
    {
        Retain();
        FileStream? writer = null;
        try
        {
            using var pending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, shutdown.Token);
            writer = await AcquireLockAsync(pending.Token).ConfigureAwait(false);
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed), this);
            RecoverLocked();
            if (expectedRevision is not null && ReadValue() != expectedRevision)
                throw new AuthenticationChangedException("The environment authentication changed. Retry the request.");
            Advance();
            return new Mutation(this, writer);
        }
        catch
        {
            try { writer?.Dispose(); }
            finally { Release(); }
            throw;
        }
    }

    /// <summary>Recovers an interrupted mutation only after its exclusive lock is released.</summary>
    public bool TryRecover()
    {
        Retain();
        try
        {
            if (IsStable(ReadValue()))
                return true;
            try
            {
                using var writer = OpenLock();
                RecoverLocked();
                return true;
            }
            catch (IOException error) when (IsLockConflict(error)) { return false; }
        }
        finally { Release(); }
    }

    private void RecoverLocked()
    {
        if (!IsStable(ReadValue()))
            Advance();
    }

    private unsafe void Advance()
    {
        byte* pointer = null;
        handle.AcquirePointer(ref pointer);
        try { Interlocked.Increment(ref *(long*)(pointer + pointerOffset)); }
        finally { handle.ReleasePointer(); }
        view.Flush();
    }

    private async Task<FileStream> AcquireLockAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { return OpenLock(); }
            catch (IOException error) when (IsLockConflict(error))
            {
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private FileStream OpenLock() => new(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    private static bool IsLockConflict(IOException error)
    {
        var code = error.HResult & 0xffff;
        return OperatingSystem.IsWindows() ? code is 32 or 33
            : OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD() ? code == 35 : code == 11;
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            Volatile.Write(ref disposed, true);
            // Keep resources alive while cancellation completes outside the lock.
            activeOperations++;
        }
        try { shutdown.Cancel(); }
        finally { Release(); }
    }

    private void Retain()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            activeOperations++;
        }
    }

    private void Release()
    {
        lock (gate)
        {
            if (--activeOperations == 0 && disposed)
                DisposeMapping();
        }
    }

    private void DisposeMapping()
    {
        try { view.Dispose(); }
        finally
        {
            try { mapping.Dispose(); }
            finally { shutdown.Dispose(); }
        }
    }

    private sealed class Mutation(AuthenticationRevision revision, FileStream writer) : IDisposable
    {
        private int disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            try { revision.Advance(); }
            finally
            {
                try { writer.Dispose(); }
                finally { revision.Release(); }
            }
        }
    }
}
