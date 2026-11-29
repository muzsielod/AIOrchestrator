using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Providers;

namespace AIOrchestrator.Application.Accounts;

/// <summary>
/// Runs an official provider authenticator and persists only non-secret connection metadata.
/// Authentication alone never establishes a free entitlement or billing state.
/// </summary>
public sealed class ProviderAccountConnectionService
{
    private readonly IProviderAccountStore _accounts;
    private readonly IProviderAuthenticator _authenticator;
    private readonly TimeProvider _timeProvider;

    public ProviderAccountConnectionService(
        IProviderAccountStore accounts,
        IProviderAuthenticator authenticator,
        TimeProvider? timeProvider = null)
    {
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        _authenticator = authenticator ?? throw new ArgumentNullException(nameof(authenticator));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<ProviderAccount> ConnectAsync(
        ProviderAuthKind authenticationKind,
        IProgress<string>? userVisibleOutput,
        CancellationToken cancellationToken)
    {
        if (!_authenticator.SupportedAuthentication.Any(option =>
            option.Kind == authenticationKind &&
            option.IsOfficiallyDocumented &&
            Uri.TryCreate(option.DocumentationUri, UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps &&
            string.IsNullOrEmpty(uri.UserInfo)))
        {
            throw new NotSupportedException("The requested provider authentication method is not officially documented.");
        }

        var result = await _authenticator.AuthenticateAsync(
            authenticationKind, userVisibleOutput, cancellationToken).ConfigureAwait(false);

        if (!string.Equals(result.ProviderId, _authenticator.ProviderId, StringComparison.Ordinal) ||
            result.AuthenticationKind != authenticationKind ||
            string.IsNullOrWhiteSpace(result.DisplayName) ||
            string.IsNullOrWhiteSpace(result.CredentialReference) ||
            result.CredentialReference.Length > 40 ||
            result.CredentialReference.Contains("Bearer ", StringComparison.OrdinalIgnoreCase) ||
            result.CredentialReference.StartsWith("gho_", StringComparison.OrdinalIgnoreCase) ||
            result.CredentialReference.StartsWith("ghu_", StringComparison.OrdinalIgnoreCase) ||
            result.CredentialReference.StartsWith("github_pat_", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Provider authenticator returned invalid or secret-bearing connection metadata.");
        }

        var now = _timeProvider.GetUtcNow();
        var existing = (await _accounts.GetAllAsync(cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(account =>
                string.Equals(account.ProviderId, result.ProviderId, StringComparison.Ordinal) &&
                account.AuthenticationKind == result.AuthenticationKind);

        var account = new ProviderAccount(
            existing?.AccountId ?? Guid.NewGuid(),
            result.ProviderId,
            result.DisplayName,
            result.AuthenticationKind,
            ProviderConnectionState.Connected,
            EntitlementState.Unknown,
            BillingState.Unknown,
            result.CredentialReference,
            existing?.CreatedAt ?? now,
            now,
            result.AuthenticatedAt);

        await _accounts.SaveAsync(account, cancellationToken).ConfigureAwait(false);
        return account;
    }
}
