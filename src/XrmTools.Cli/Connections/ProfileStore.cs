using System.Text.Json;
using System.Text.Json.Serialization;

namespace XrmTools.Connections;

public interface IEnvironmentProfileStore
{
    Task<ProfileCatalog> ReadCatalogAsync(CancellationToken cancellationToken);
    Task<string?> GetCurrentNameAsync(CancellationToken cancellationToken);
    Task SetCurrentAsync(EnvironmentProfile profile, CancellationToken cancellationToken);
    Task RemoveAsync(EnvironmentProfile profile, CancellationToken cancellationToken);
    Task<EnvironmentProfile> AddAsync(EnvironmentProfile profile, CancellationToken cancellationToken, bool use = false);
    Task RenameAsync(string name, string newName, CancellationToken cancellationToken);
    Task<EnvironmentProfile?> FindAsync(string name, CancellationToken cancellationToken);
    Task<EnvironmentProfile?> FindAsync(Guid id, CancellationToken cancellationToken);
    Task<IReadOnlyList<EnvironmentProfile>> ListAsync(CancellationToken cancellationToken);
}

/// <summary>One row of a bulk save. A null ID adds a new profile; an existing ID edits or renames that profile.</summary>
public readonly record struct ProfileRow(Guid? Id, EnvironmentProfile Profile);

public sealed record ProfileCatalog(Guid Revision, string? Current, EnvironmentProfile[] Profiles)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? VsixImports { get; init; }

    internal EnvironmentProfile? Find(string? name) =>
        Array.Find(Profiles, profile => string.Equals(profile.Name, name, StringComparison.OrdinalIgnoreCase));
}

// Deliberately not the v1 wire shape. An old reader must reject this file rather than
// dropping IDs on its next write. Profiles and Current are read only during migration.
internal sealed class CatalogFile
{
    public required Guid Revision { get; init; }
    public int? Version { get; init; }
    public Guid? CurrentId { get; init; }
    public CatalogEntry[]? Entries { get; init; }
    public string[]? VsixImports { get; init; }
    public EnvironmentProfile[]? Profiles { get; init; }
    public string? Current { get; init; }
}

internal readonly record struct CatalogEntry(Guid Id, [property: JsonRequired] long Generation, EnvironmentProfile Configuration);

public sealed class FileEnvironmentProfileStore(string directory, AuthenticationRevisionStore? revisions = null,
    string? authenticationDirectory = null) : IEnvironmentProfileStore
{
    private const int CatalogVersion = 2;
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private string CatalogPath => Path.Combine(directory, "catalog.json");

    public async Task<EnvironmentProfile> AddAsync(EnvironmentProfile profile, CancellationToken cancellationToken, bool use = false)
    {
        var saved = profile.AsNew();
        await UpdateAsync(catalog =>
        {
            if (catalog.Find(profile.Name) is not null)
                throw new ProfileConflictException($"Environment '{profile.Name}' already exists.");
            return catalog with
            {
                Current = use || catalog.Profiles.Length == 0 ? saved.Name : catalog.Current,
                Profiles = [.. catalog.Profiles, saved]
            };
        }, cancellationToken).ConfigureAwait(false);
        return saved;
    }

    public Task RemoveAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
        UpdateAsync(catalog =>
        {
            EnsureStored(catalog, profile);
            return catalog with
            {
                Current = Names.Equals(catalog.Current, profile.Name) ? null : catalog.Current,
                Profiles = catalog.Profiles.Where(item => !Names.Equals(item.Name, profile.Name)).ToArray()
            };
        }, cancellationToken);

    public Task SetCurrentAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
        UpdateAsync(catalog =>
        {
            EnsureStored(catalog, profile);
            return catalog.Current == profile.Name ? catalog : catalog with { Current = profile.Name };
        }, cancellationToken);

    public Task RenameAsync(string name, string newName, CancellationToken cancellationToken)
    {
        EnvironmentProfile.ValidateName(name);
        EnvironmentProfile.ValidateName(newName);
        return UpdateAsync(catalog =>
        {
            var profile = catalog.Find(name) ?? throw new ProfileNotFoundException(name);
            if (!Names.Equals(name, newName) && catalog.Find(newName) is not null)
                throw new ProfileConflictException($"Environment '{newName}' already exists.");
            var replacement = profile with { Name = newName };
            return catalog with
            {
                Current = Names.Equals(catalog.Current, name) ? newName : catalog.Current,
                Profiles = catalog.Profiles.Select(item => Names.Equals(item.Name, name) ? replacement : item).ToArray()
            };
        }, cancellationToken);
    }

    /// <summary>
    /// Replaces the catalog with <paramref name="rows"/>. Rows are matched by immutable ID, never by name, URL or position:
    /// a known ID keeps its identity (rename and cosmetic edits preserve sign-in, identity edits rotate it), a row without an
    /// ID is a new profile even if it repeats a removed profile, and an omitted ID is removed.
    /// <paramref name="current"/> is an index into <paramref name="rows"/>; null clears the selection.
    /// </summary>
    public Task SaveAsync(Guid expectedRevision, IReadOnlyList<ProfileRow> rows, int? current, CancellationToken cancellationToken)
    {
        if (current is { } index && (uint)index >= (uint)rows.Count)
            throw InvalidCatalog();
        return UpdateAsync(catalog =>
        {
            if (catalog.Revision != expectedRevision)
                throw new ProfileConflictException("The environment catalog changed. Reload it before saving.");
            var ids = new HashSet<Guid>(rows.Count);
            var saved = new EnvironmentProfile[rows.Count];
            for (int i = 0; i < saved.Length; i++)
            {
                var (id, profile) = rows[i];
                if (id is null)
                {
                    saved[i] = profile.AsNew();
                    continue;
                }
                if (!ids.Add(id.Value))
                    throw InvalidCatalog();
                // The expected revision matched, so an unknown ID is not a concurrent removal but an invalid request.
                var original = Array.Find(catalog.Profiles, item => item.Id == id.Value) ?? throw InvalidCatalog();
                saved[i] = profile with
                {
                    Id = original.Id,
                    AuthenticationGeneration = original.SameConfiguration(profile)
                        ? original.AuthenticationGeneration : checked(original.AuthenticationGeneration + 1)
                };
            }
            return catalog with { Current = current is { } selected ? saved[selected].Name : null, Profiles = saved };
        }, cancellationToken);
    }

    public Task ImportAsync(EnvironmentProfile[] profiles, string? current, CancellationToken cancellationToken)
    {
        ValidateCatalog(new ProfileCatalog(Guid.Empty, current, profiles));
        return UpdateAsync(catalog =>
        {
            var merged = catalog.Profiles.ToList();
            foreach (var profile in profiles)
            {
                var existing = merged.Find(item => Names.Equals(item.Name, profile.Name));
                if (existing is null)
                    merged.Add(profile.AsNew());
                else if (!existing.SameConfiguration(profile))
                    throw new ConnectionConfigurationException($"Environment '{profile.Name}' conflicts with an existing profile.");
            }
            return merged.Count == catalog.Profiles.Length && (current is null || catalog.Current is not null)
                ? catalog
                : catalog with { Current = catalog.Current ?? current, Profiles = [.. merged] };
        }, cancellationToken);
    }

    public async Task<string[]> ImportVsixAsync(string source, EnvironmentProfile[] profiles, string? current, CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(source, "N", out _))
            throw new ConnectionConfigurationException("Expected a Visual Studio settings source identifier.");
        var renamed = new List<string>();
        await UpdateAsync(catalog =>
        {
            if (catalog.VsixImports?.Contains(source, StringComparer.Ordinal) == true)
                return catalog;
            var merged = catalog.Profiles.ToList();
            var selected = catalog.Current;
            foreach (var profile in profiles)
            {
                var name = profile.Name;
                var existing = merged.Find(item => Names.Equals(item.Name, name));
                if (existing is null)
                    merged.Add(profile.AsNew());
                else if (!existing.SameConfiguration(profile))
                {
                    for (var index = 1; ; index++)
                    {
                        var suffix = index == 1 ? " VS" : $" VS {index}";
                        name = profile.Name[..Math.Min(profile.Name.Length, 64 - suffix.Length)].TrimEnd() + suffix;
                        if (!merged.Any(item => Names.Equals(item.Name, name)))
                            break;
                    }
                    merged.Add(new EnvironmentProfile(name, profile.OrganizationUrl, profile.AppAuthentication, profile.UserAuthentication));
                    renamed.Add($"{profile.Name} → {name}");
                }
                if (selected is null && Names.Equals(current, profile.Name))
                    selected = name;
            }
            return catalog with { Current = selected, Profiles = [.. merged], VsixImports = [.. catalog.VsixImports ?? [], source] };
        }, cancellationToken).ConfigureAwait(false);
        return [.. renamed];
    }

    public async Task<EnvironmentProfile?> FindAsync(string name, CancellationToken cancellationToken) =>
        (await ReadCatalogAsync(cancellationToken).ConfigureAwait(false)).Find(EnvironmentProfile.ValidateName(name));

    public async Task<EnvironmentProfile?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        Array.Find((await ReadCatalogAsync(cancellationToken).ConfigureAwait(false)).Profiles, profile => profile.Id == id);

    public async Task<IReadOnlyList<EnvironmentProfile>> ListAsync(CancellationToken cancellationToken) =>
        (await ReadCatalogAsync(cancellationToken).ConfigureAwait(false)).Profiles.OrderBy(profile => profile.Name, Names).ToArray();

    public async Task<string?> GetCurrentNameAsync(CancellationToken cancellationToken) =>
        (await ReadCatalogAsync(cancellationToken).ConfigureAwait(false)).Current;

    public async Task<ProfileCatalog> ReadCatalogAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var file = await ReadFileAsync(cancellationToken).ConfigureAwait(false);
        if (file is { Version: not null })
            return OpenCatalog(file);
        if (file is null)
        {
            try
            {
                if (!Directory.EnumerateFiles(directory, "profile-*.json").Any())
                    return new ProfileCatalog(Guid.Empty, null, []);
            }
            catch (DirectoryNotFoundException) { return new ProfileCatalog(Guid.Empty, null, []); }
        }

        // Another process may have migrated or edited the snapshot while we waited.
        using var mutation = await LockAsync(cancellationToken).ConfigureAwait(false);
        return await ReadLockedAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<CatalogFile?> ReadFileAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await ReadAsync(CatalogPath, ProfileJson.Default.CatalogFile, cancellationToken).ConfigureAwait(false);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (JsonException) { throw InvalidCatalog(); }
    }

    private static ProfileCatalog OpenCatalog(CatalogFile file)
    {
        if (file.Version != CatalogVersion || file.Revision == Guid.Empty || file.Entries is null ||
            file.Profiles is not null || file.Current is not null)
            throw InvalidCatalog();

        var ids = new HashSet<Guid>(file.Entries.Length);
        string? current = null;
        var profiles = new EnvironmentProfile[file.Entries.Length];
        for (int i = 0; i < profiles.Length; i++)
        {
            var entry = file.Entries[i];
            if (entry.Configuration is null || entry.Id == Guid.Empty || !ids.Add(entry.Id) || entry.Generation < 0)
                throw InvalidCatalog();
            profiles[i] = entry.Configuration with { Id = entry.Id, AuthenticationGeneration = entry.Generation };
            if (entry.Id == file.CurrentId)
                current = profiles[i].Name;
        }
        if (file.CurrentId is not null && current is null)
            throw InvalidCatalog();
        var catalog = new ProfileCatalog(file.Revision, current, profiles) { VsixImports = file.VsixImports };
        ValidateCatalog(catalog);
        return catalog;
    }

    private async Task<ProfileCatalog> ReadLockedAsync(CancellationToken cancellationToken)
    {
        var file = await ReadFileAsync(cancellationToken).ConfigureAwait(false);
        if (file is { Version: not null })
            return OpenCatalog(file);

        ProfileCatalog legacy;
        if (file is null)
        {
            legacy = await ReadLegacyFilesAsync(cancellationToken).ConfigureAwait(false);
            if (legacy.Profiles.Length == 0)
                return legacy;
        }
        else
        {
            if (file.Profiles is null || file.Entries is not null || file.CurrentId is not null)
                throw InvalidCatalog();
            legacy = new(file.Revision, file.Current, file.Profiles) { VsixImports = file.VsixImports };
            ValidateCatalog(legacy);
        }
        // Legacy configurations deserialize with fresh identities. Never copy a name-keyed cache.
        return await PublishAsync(legacy, legacy, cancellationToken, migrating: true).ConfigureAwait(false);
    }

    private async Task<ProfileCatalog> ReadLegacyFilesAsync(CancellationToken cancellationToken)
    {
        try
        {
            var profiles = new List<EnvironmentProfile>();
            foreach (var path in Directory.EnumerateFiles(directory, "profile-*.json").Order(StringComparer.Ordinal))
            {
                try
                {
                    var profile = await ReadAsync(path, ProfileJson.Default.EnvironmentProfile, cancellationToken).ConfigureAwait(false);
                    if (Path.GetFileName(path) != $"profile-{profile.Name.ToLowerInvariant()}.json")
                        throw InvalidCatalog();
                    profiles.Add(profile);
                }
                catch (FileNotFoundException) { throw InvalidCatalog(); }
            }
            var current = await ReadLegacyCurrentAsync(cancellationToken).ConfigureAwait(false);
            var catalog = new ProfileCatalog(Guid.Empty, profiles.Find(item => Names.Equals(item.Name, current))?.Name, [.. profiles]);
            ValidateCatalog(catalog);
            return catalog;
        }
        catch (JsonException) { throw InvalidCatalog(); }
    }

    private async Task<string?> ReadLegacyCurrentAsync(CancellationToken cancellationToken)
    {
        try { return await File.ReadAllTextAsync(Path.Combine(directory, "current"), cancellationToken).ConfigureAwait(false); }
        catch (FileNotFoundException) { return null; }
    }

    private async Task UpdateAsync(Func<ProfileCatalog, ProfileCatalog> update, CancellationToken cancellationToken)
    {
        using var mutation = await LockAsync(cancellationToken).ConfigureAwait(false);
        var current = await ReadLockedAsync(cancellationToken).ConfigureAwait(false);
        var updated = update(current);
        if (ReferenceEquals(updated, current))
            return;
        ValidateCatalog(updated);
        await PublishAsync(current, updated, cancellationToken, migrating: false).ConfigureAwait(false);
    }

    private async Task<ProfileCatalog> PublishAsync(ProfileCatalog current, ProfileCatalog updated,
        CancellationToken cancellationToken, bool migrating)
    {
        var selected = updated.Find(updated.Current);
        updated = updated with { Revision = Guid.NewGuid(), Current = selected?.Name };
        var file = new CatalogFile
        {
            Revision = updated.Revision,
            Version = CatalogVersion,
            CurrentId = selected?.Id,
            Entries = Array.ConvertAll(updated.Profiles, profile => new CatalogEntry(profile.Id, profile.AuthenticationGeneration, profile)),
            VsixImports = updated.VsixImports
        };
        var temporary = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        var changes = new List<IDisposable>();
        var retired = new List<EnvironmentProfile>();
        try
        {
            foreach (var previous in current.Profiles.OrderBy(profile => profile.Id))
            {
                if (migrating)
                {
                    if (revisions is null) continue;
                    var legacy = revisions.OpenLegacyRevision(previous.Name, cancellationToken);
                    changes.Add(legacy);
                    changes.Add(await legacy.BeginChangeAsync(cancellationToken).ConfigureAwait(false));
                    continue;
                }
                var next = Array.Find(updated.Profiles, profile => profile.Id == previous.Id);
                // A rename or selection change keeps the identity. Every reference is by ID, so in-flight
                // bindings and sign-in state stay valid. Removal and identity edits retire both.
                if (next is not null && previous.AuthenticationGeneration == next.AuthenticationGeneration) continue;
                retired.Add(previous);
                if (revisions is not null)
                    changes.Add(await revisions.ForProfile(previous).BeginChangeAsync(cancellationToken).ConfigureAwait(false));
            }
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.Asynchronous))
            {
                await JsonSerializer.SerializeAsync(stream, file, ProfileJson.Default.CatalogFile, cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            // On Windows MoveFileEx can deny replacement while another process is reading
            // the old snapshot, even with FileShare.Delete. ReplaceFile allows those readers.
            if (File.Exists(CatalogPath))
                File.Replace(temporary, CatalogPath, destinationBackupFileName: null);
            else
                File.Move(temporary, CatalogPath);
            foreach (var profile in retired)
                RemoveLocalCache(profile);
            return updated;
        }
        finally
        {
            try { File.Delete(temporary); }
            finally
            {
                List<Exception>? failures = null;
                for (int i = changes.Count - 1; i >= 0; i--)
                {
                    try { changes[i].Dispose(); }
                    catch (Exception error) { (failures ??= []).Add(error); }
                }
                if (failures is not null)
                    throw new AggregateException("Could not complete authentication revision updates.", failures);
            }
        }
    }

    private void RemoveLocalCache(EnvironmentProfile profile)
    {
        if (authenticationDirectory is null || profile.AppAuthentication is not null)
            return;
        // A retired partition is unreachable even if the process stops just after the catalog swap.
        try
        {
            var prefix = profile.AuthenticationPartition;
            foreach (var path in Directory.EnumerateFiles(authenticationDirectory, prefix + "*"))
            {
                var name = Path.GetFileName(path);
                if (name.Length <= prefix.Length + 64 || !name.StartsWith(prefix, StringComparison.Ordinal) ||
                    name.AsSpan(prefix.Length, 64).ContainsAnyExcept("0123456789abcdef"))
                    continue;
                if (name[(prefix.Length + 64)..] is ".tenant" or ".wam-account" or ".msal" or ".msal.lockfile" or ".login.lock")
                    File.Delete(path);
            }
        }
        catch (DirectoryNotFoundException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new AuthenticationFailureException(AuthenticationFailureKind.StorageUnavailable,
                "The profile catalog was saved, but some retired local sign-in files could not be removed.");
        }
    }

    private async Task<FileStream> LockAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, ".profiles.lock");
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 40)
            {
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task<T> ReadAsync<T>(string path, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous);
        return await JsonSerializer.DeserializeAsync(stream, type, cancellationToken).ConfigureAwait(false) ?? throw new JsonException();
    }

    private static void EnsureStored(ProfileCatalog catalog, EnvironmentProfile profile)
    {
        if (catalog.Find(profile.Name) != profile)
            throw new ProfileConflictException($"Environment '{profile.Name}' changed or was removed. Retry with a saved profile.");
    }

    private static void ValidateCatalog(ProfileCatalog catalog)
    {
        if (catalog.Profiles is null)
            throw InvalidCatalog();
        var names = new HashSet<string>(catalog.Profiles.Length, Names);
        foreach (var profile in catalog.Profiles)
            if (profile is null || !names.Add(profile.Name))
                throw InvalidCatalog();
        if (catalog.Current is not null && !names.Contains(catalog.Current))
            throw InvalidCatalog();
    }

    private static ConnectionConfigurationException InvalidCatalog() =>
        new("The environment catalog is invalid or unsupported. Check the version, profile names, identities and current selection.");
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CatalogFile))]
[JsonSerializable(typeof(EnvironmentProfile))]
internal sealed partial class ProfileJson : JsonSerializerContext;
