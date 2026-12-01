using AIOrchestrator.Core.Providers;

namespace AIOrchestrator.Core.Accounts;

public enum EntitlementState
{
    Unknown,
    Free,
    Paid,
    Trial
}

public enum BillingState
{
    Unknown,
    NoBillingMethod,
    FreeAllowance,
    PayAsYouGo,
    SpendingDisabled,
    Blocked
}

/// <summary>
/// Non-secret account metadata. Credentials are stored separately and referenced
/// by SecretReferenceId; tokens, API keys, and refresh tokens must never be serialized here.
/// </summary>
public sealed record ProviderAccount(
    Guid AccountId,
    string ProviderId,
    string DisplayName,
    ProviderAuthKind AuthenticationKind,
    ProviderConnectionState ConnectionState,
    EntitlementState Entitlement,
    BillingState Billing,
    string SecretReferenceId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? LastValidatedAt);

public interface IProviderAccountStore
{
    Task<IReadOnlyList<ProviderAccount>> GetAllAsync(CancellationToken cancellationToken);
    Task<ProviderAccount?> GetAsync(Guid accountId, CancellationToken cancellationToken);
    Task SaveAsync(ProviderAccount account, CancellationToken cancellationToken);
    Task<bool> DeleteAsync(Guid accountId, CancellationToken cancellationToken);
}

/// <summary>Platform secret vault abstraction. Implementations must use OS-backed protected storage.</summary>
public interface ISecretStore
{
    Task<string> StoreAsync(string secret, CancellationToken cancellationToken);
    Task<string?> RetrieveAsync(string referenceId, CancellationToken cancellationToken);

    /// <summary>
    /// Atomically replaces the secret stored at an existing opaque reference.
    /// Implementations that cannot safely replace in place must fail closed.
    /// </summary>
    Task ReplaceAsync(string referenceId, string secret, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This secret store does not support in-place secret replacement.");

    Task DeleteAsync(string referenceId, CancellationToken cancellationToken);
}
