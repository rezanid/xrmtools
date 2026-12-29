#nullable enable
namespace XrmTools.Environments;

using System.Collections.Generic;

/// <summary>
/// The saved environments and the current selection, read together from one catalog read. <see cref="UnresolvedUrl"/> is a
/// solution or project selection that names no saved environment, for example after cloning a repository.
/// </summary>
public sealed record EnvironmentSelectionSnapshot(
    IReadOnlyList<DataverseEnvironment> Environments, DataverseEnvironment? Selected, string? UnresolvedUrl);
#nullable restore
