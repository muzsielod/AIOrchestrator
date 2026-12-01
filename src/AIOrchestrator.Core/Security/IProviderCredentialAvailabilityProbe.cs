using AIOrchestrator.Core.Accounts;

namespace AIOrchestrator.Core.Security;

/// <summary>
/// Provider-specific, read-only credential availability check. The implementation must not
/// return, log, or persist the credential. External official-CLI credentials require a
/// provider-specific probe; a missing probe is never interpreted as an available credential.
/// </summary>
public interface IProviderCredentialAvailabilityProbe
{
    Task<bool> IsAvailableAsync(
        ProviderAccount account,
        CancellationToken cancellationToken);
}
