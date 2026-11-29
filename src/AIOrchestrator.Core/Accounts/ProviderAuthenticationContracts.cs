using AIOrchestrator.Core.Providers;

namespace AIOrchestrator.Core.Accounts;

public sealed record ProviderAuthenticationResult(
    string ProviderId,
    string DisplayName,
    ProviderAuthKind AuthenticationKind,
    string CredentialReference,
    DateTimeOffset AuthenticatedAt);

/// <summary>
/// Performs one provider-published authentication flow. Implementations must not return
/// access tokens or secrets; credentials remain with the provider's supported credential store.
/// </summary>
public interface IProviderAuthenticator
{
    string ProviderId { get; }
    IReadOnlyList<ProviderAuthOption> SupportedAuthentication { get; }

    Task<ProviderAuthenticationResult> AuthenticateAsync(
        ProviderAuthKind authenticationKind,
        IProgress<string>? userVisibleOutput,
        CancellationToken cancellationToken);
}
