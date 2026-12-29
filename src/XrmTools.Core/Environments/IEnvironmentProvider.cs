#nullable enable
namespace XrmTools.Environments;

using System.Collections.Generic;
using System.Threading.Tasks;

public interface IEnvironmentProvider
{
    Task<DataverseEnvironment?> GetActiveEnvironmentAsync(bool allowInteraction);
    Task<IList<DataverseEnvironment>> GetAvailableEnvironmentsAsync();
    /// <summary>Persists and announces the selection. Local only: it never authenticates or contacts Dataverse.</summary>
    Task SetActiveEnvironmentAsync(DataverseEnvironment environment);
}
#nullable restore