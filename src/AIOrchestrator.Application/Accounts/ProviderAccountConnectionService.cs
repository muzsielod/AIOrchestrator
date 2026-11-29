using System.Text.RegularExpressions;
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

        var credentialReference = result.CredentialReference;
        if (!string.Equals(result.ProviderId, _authenticator.ProviderId, StringComparison.Ordinal) ||
            result.AuthenticationKind != authenticationKind ||
            string.IsNullOrWhiteSpace(result.DisplayName) ||
            result.DisplayName.Length > 128 ||
            result.DisplayName.Any(char.IsControl) ||
            credentialReference is null ||
            !Regex.IsMatch(credentialReference, @"^[A-Za-z0-9][A-Za-z0-9._:-]{0,39}$"))
        {
            throw new InvalidDataException("Provider authenticator returned invalid or secret-bearing connection metadata.");
        }

        var now = _timeProvider.GetUtcNow();
        if (result.AuthenticatedAt > now.AddMinutes(1) ||
            result.AuthenticatedAt < now.AddMinutes(-5))
            throw new InvalidDataException("Provider authenticator returned a stale or future authentication timestamp.");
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
            credentialReference,
            existing?.CreatedAt ?? now,
            now,
            result.AuthenticatedAt);

        await _accounts.SaveAsync(account, cancellationToken).ConfigureAwait(false);
        return account;
    }
}
