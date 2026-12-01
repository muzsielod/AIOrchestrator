using AIOrchestrator.Core.Providers;
using AIOrchestrator.Core.Routing;

namespace AIOrchestrator.Application.Providers;

/// <summary>
/// Supplies current provider candidates to the router. Implementations must not mark
/// credentials, health, capabilities, quota, or cost as verified without positive evidence.
/// </summary>
public interface IProviderCandidateCatalog
{
    Task<IReadOnlyList<ProviderCandidate>> GetCandidatesAsync(
        TaskRequirements requirements,
        CancellationToken cancellationToken);
}
