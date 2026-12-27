using System.Text.Json;
using System.Text.Json.Serialization;

namespace XrmTools.Connections;

public interface IEnvironmentProfileStore
{
    Task<string?> GetCurrentNameAsync(CancellationToken cancellationToken);
    Task SetCurrentAsync(EnvironmentProfile profile, CancellationToken cancellationToken);
    Task RemoveAsync(EnvironmentProfile profile, CancellationToken cancellationToken);
    Task AddAsync(EnvironmentProfile profile, CancellationToken cancellationToken);
    Task RenameAsync(string name, string newName, CancellationToken cancellationToken);
    Task<EnvironmentProfile?> FindAsync(string name, CancellationToken cancellationToken);
    Task<IReadOnlyList<EnvironmentProfile>> ListAsync(CancellationToken cancellationToken);
}

public sealed record ProfileCatalog(Guid Revision, string? Current, EnvironmentProfile[] Profiles)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? VsixImports { get; init; }
}

public sealed class FileEnvironmentProfileStore(string directory, AuthenticationRevisionStore? revisions = null) : IEnvironmentProfileStore
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private string CatalogPath => Path.Combine(directory, "catalog.json");

    public Task AddAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
        UpdateAsync(catalog =>
        {
            if (Find(catalog, profile.Name) is not null)
                throw new ConnectionConfigurationException($"Environment '{profile.Name}' already exists.");
            return catalog with { Profiles = [.. catalog.Profiles, profile] };
        }, cancellationToken);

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
            return catalog with { Current = profile.Name };
        }, cancellationToken);

    public Task RenameAsync(string name, string newName, CancellationToken cancellationToken)
    {
        EnvironmentProfile.ValidateName(name);
        EnvironmentProfile.ValidateName(newName);
        return UpdateAsync(catalog =>
        {
            var profile = Find(catalog, name)
                ?? throw new ConnectionConfigurationException($"Environment '{name}' does not exist.");
            if (!Names.Equals(name, newName) && Find(catalog, newName) is not null)
                throw new ConnectionConfigurationException($"Environment '{newName}' already exists.");
            var replacement = new EnvironmentProfile(newName, profile.OrganizationUrl, profile.AppAuthentication, profile.UserAuthentication);
            return catalog with
            {
                Current = Names.Equals(catalog.Current, name) ? newName : catalog.Current,
                Profiles = catalog.Profiles.Select(item => Names.Equals(item.Name, name) ? replacement : item).ToArray()
            };
        }, cancellationToken);
    }

    public Task SaveAsync(Guid expectedRevision, EnvironmentProfile[] profiles, string? current, CancellationToken cancellationToken) =>
        UpdateAsync(catalog =>
        {
            if (catalog.Revision != expectedRevision)
                throw new ConnectionConfigurationException("The environment catalog changed. Reload it before saving.");
            return catalog with { Current = current, Profiles = profiles };
        }, cancellationToken);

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
                    merged.Add(profile);
                else if (existing.OrganizationUrl != profile.OrganizationUrl ||
                    existing.AppAuthentication != profile.AppAuthentication || existing.UserAuthentication != profile.UserAuthentication)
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
                    merged.Add(profile);
                else if (existing.OrganizationUrl != profile.OrganizationUrl ||
                    existing.AppAuthentication != profile.AppAuthentication || existing.UserAuthentication != profile.UserAuthentication)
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
        Find(await ReadCatalogAsync(cancellationToken).ConfigureAwait(false), EnvironmentProfile.ValidateName(name));

    public async Task<IReadOnlyList<EnvironmentProfile>> ListAsync(CancellationToken cancellationToken) =>
        (await ReadCatalogAsync(cancellationToken).ConfigureAwait(false)).Profiles.OrderBy(profile => profile.Name, Names).ToArray();

    public async Task<string?> GetCurrentNameAsync(CancellationToken cancellationToken) =>
        (await ReadCatalogAsync(cancellationToken).ConfigureAwait(false)).Current;

    public async Task<ProfileCatalog> ReadCatalogAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var catalog = await ReadAsync(CatalogPath, ProfileJson.Default.ProfileCatalog, cancellationToken).ConfigureAwait(false);
            ValidateCatalog(catalog);
            return catalog;
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (JsonException) { throw InvalidCatalog(); }

        // Retain the old files as a recovery copy. The first successful write publishes the new catalog atomically.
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
                catch (FileNotFoundException) { }
            }
            var current = await ReadLegacyCurrentAsync(cancellationToken).ConfigureAwait(false);
            var catalog = new ProfileCatalog(Guid.Empty, profiles.Find(item => Names.Equals(item.Name, current))?.Name, [.. profiles]);
            ValidateCatalog(catalog);
            return catalog;
        }
        catch (DirectoryNotFoundException) { return new ProfileCatalog(Guid.Empty, null, []); }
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
        var current = await ReadCatalogAsync(cancellationToken).ConfigureAwait(false);
        var updated = update(current);
        if (ReferenceEquals(updated, current))
            return;
        ValidateCatalog(updated);
        updated = updated with { Revision = Guid.NewGuid(), Current = Find(updated, updated.Current)?.Name };
        var temporary = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        var changes = new List<IDisposable>();
        try
        {
            if (revisions is not null)
            {
                var names = current.Profiles.Select(profile => profile.Name)
                    .Concat(updated.Profiles.Select(profile => profile.Name))
                    .Distinct(Names)
                    .Where(name => Find(current, name) != Find(updated, name))
                    .OrderBy(name => name, Names);
                foreach (var name in names)
                    changes.Add(await revisions.ForProfile(name).BeginChangeAsync(cancellationToken).ConfigureAwait(false));
            }
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.Asynchronous))
                await JsonSerializer.SerializeAsync(stream, updated, ProfileJson.Default.ProfileCatalog, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, CatalogPath, overwrite: true);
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

    private static EnvironmentProfile? Find(ProfileCatalog catalog, string? name) =>
        Array.Find(catalog.Profiles, profile => Names.Equals(profile.Name, name));

    private static void EnsureStored(ProfileCatalog catalog, EnvironmentProfile profile)
    {
        if (Find(catalog, profile.Name) != profile)
            throw new ConnectionConfigurationException($"Environment '{profile.Name}' changed or was removed. Retry with a saved profile.");
    }

    private static void ValidateCatalog(ProfileCatalog catalog)
    {
        var names = new HashSet<string>(Names);
        if (catalog.Profiles is null || catalog.Profiles.Any(profile => profile is null || !names.Add(profile.Name)) ||
            (catalog.Current is not null && !names.Contains(catalog.Current)))
            throw InvalidCatalog();
    }

    private static ConnectionConfigurationException InvalidCatalog() =>
        new("The environment catalog is invalid. Check for duplicate names, malformed profiles, or a missing current profile.");
}

[JsonSerializable(typeof(ProfileCatalog))]
[JsonSerializable(typeof(EnvironmentProfile))]
internal sealed partial class ProfileJson : JsonSerializerContext;
