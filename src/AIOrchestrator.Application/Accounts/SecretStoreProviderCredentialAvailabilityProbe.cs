using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Core.Security;

namespace AIOrchestrator.Application.Accounts;

/// <summary>
/// Checks credentials held in the configured OS-backed secret store. Official CLI credentials
/// are deliberately not inferred from a metadata reference; they need a provider-specific probe.
/// </summary>
public sealed class SecretStoreProviderCredentialAvailabilityProbe : IProviderCredentialAvailabilityProbe
{
    private readonly ISecretStore _secrets;

    public SecretStoreProviderCredentialAvailabilityProbe(ISecretStore secrets) =>
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));

    public async Task<bool> IsAvailableAsync(
        ProviderAccount account,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        cancellationToken.ThrowIfCancellationRequested();

        if (!Enum.IsDefined(account.AuthenticationKind))
            return false;

        // Official CLI authentication is externally managed and cannot be verified by
        // reading a Credential Manager reference. Fail closed until an adapter supplies
        // an official, provider-specific, read-only credential probe.
        if (account.AuthenticationKind == ProviderAuthKind.OfficialCli)
            return false;

        var secret = await _secrets.RetrieveAsync(
            account.SecretReferenceId, cancellationToken).ConfigureAwait(false);
        return !string.IsNullOrWhiteSpace(secret);
    }
}
