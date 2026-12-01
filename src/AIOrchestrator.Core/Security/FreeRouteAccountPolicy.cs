using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Providers;

namespace AIOrchestrator.Core.Security;

public enum AccountEligibilityFailure
{
    None,
    ProviderMismatch,
    NotConnected,
    CredentialUnavailable,
    AccountNotValidated,
    AccountValidationExpired,
    EntitlementUnknown,
    PaidEntitlement,
    TrialEntitlement,
    BillingStateUnknown,
    BillingBlocked,
    FreeAllowanceUnavailable,
    FreeQuotaEvidenceMissing,
    FreeQuotaEvidenceAccountMismatch,
    FreeQuotaEvidenceRouteMismatch,
    FreeQuotaEvidenceSourceInvalid,
    FreeQuotaEvidenceStale,
    FreeQuotaEvidenceFutureDated,
    FreeQuotaUnverified,
    FreeQuotaExhausted,
    ModelCostUnknownOrPaid
}

public sealed record AccountEligibilityDecision(
    bool IsEligible,
    AccountEligibilityFailure Failure,
    string Reason);

/// <summary>
/// Fails closed when account identity, connection, entitlement, validation freshness,
/// or model-specific free quota cannot be positively established. Account identity and
/// model pricing are evaluated separately; OAuth authentication alone never proves free entitlement.
/// </summary>
public sealed class FreeRouteAccountPolicy
{
    public static readonly TimeSpan DefaultValidationAge = TimeSpan.FromHours(24);
    public static readonly TimeSpan DefaultQuotaEvidenceAge = TimeSpan.FromMinutes(5);

    private readonly TimeSpan _maximumValidationAge;
    private readonly TimeSpan _maximumQuotaEvidenceAge;

    public FreeRouteAccountPolicy(
        TimeSpan? maximumValidationAge = null,
        TimeSpan? maximumQuotaEvidenceAge = null)
    {
        _maximumValidationAge = maximumValidationAge ?? DefaultValidationAge;
        _maximumQuotaEvidenceAge = maximumQuotaEvidenceAge ?? DefaultQuotaEvidenceAge;
        if (_maximumValidationAge <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(maximumValidationAge));
        if (_maximumQuotaEvidenceAge <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(maximumQuotaEvidenceAge));
    }

    /// <summary>
    /// Checks the provider/account binding and authentication freshness for any connected route.
    /// Paid routes still require their separate approval; this method does not authorize usage.
    /// </summary>
    public AccountEligibilityDecision ValidateConnectedAccount(
        ProviderAccount account,
        string expectedProviderId,
        bool credentialAvailable,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedProviderId);

        if (!string.Equals(account.ProviderId, expectedProviderId, StringComparison.OrdinalIgnoreCase))
            return Deny(AccountEligibilityFailure.ProviderMismatch,
                "Connected account does not belong to the requested provider.");
        if (account.ConnectionState != ProviderConnectionState.Connected)
            return Deny(AccountEligibilityFailure.NotConnected, "Provider account is not connected.");
        if (!credentialAvailable)
            return Deny(AccountEligibilityFailure.CredentialUnavailable,
                "No credential is available from the OS-backed secret store.");
        if (account.LastValidatedAt is null)
            return Deny(AccountEligibilityFailure.AccountNotValidated,
                "Provider account has not been validated.");
        var validationAge = now - account.LastValidatedAt.Value;
        if (validationAge < TimeSpan.Zero || validationAge > _maximumValidationAge)
            return Deny(AccountEligibilityFailure.AccountValidationExpired,
                "Provider account validation is stale or has a future timestamp.");

        return Allow("Connected provider account and credential are current.");
    }

    public AccountEligibilityDecision Evaluate(
        ProviderAccount account,
        string expectedProviderId,
        bool credentialAvailable,
        ModelDescriptor model,
        ProviderQuotaEvidence? quotaEvidence,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedProviderId);
        ArgumentNullException.ThrowIfNull(model);

        var accountCheck = ValidateConnectedAccount(account, expectedProviderId, credentialAvailable, now);
        if (!accountCheck.IsEligible)
            return accountCheck;

        if (!string.Equals(model.ProviderId, expectedProviderId, StringComparison.OrdinalIgnoreCase))
            return Deny(AccountEligibilityFailure.ProviderMismatch,
                "Account and model must match the requested provider.");
        if (!Enum.IsDefined(account.Entitlement))
            return Deny(AccountEligibilityFailure.EntitlementUnknown,
                "Provider entitlement has an unrecognized value and cannot be verified.");
        if (account.Entitlement == EntitlementState.Unknown)
            return Deny(AccountEligibilityFailure.EntitlementUnknown,
                "Provider entitlement is unknown; free use cannot be verified.");
        if (account.Entitlement == EntitlementState.Paid)
            return Deny(AccountEligibilityFailure.PaidEntitlement,
                "Paid subscription entitlement is not eligible for the free-only route.");
        if (account.Entitlement == EntitlementState.Trial)
            return Deny(AccountEligibilityFailure.TrialEntitlement,
                "Trial entitlement is not eligible for the free-only route.");
        if (!Enum.IsDefined(account.Billing))
            return Deny(AccountEligibilityFailure.BillingStateUnknown,
                "Billing state has an unrecognized value and cannot be verified.");
        if (account.Billing == BillingState.Unknown)
            return Deny(AccountEligibilityFailure.BillingStateUnknown, "Billing state is unknown.");
        if (account.Billing == BillingState.Blocked)
            return Deny(AccountEligibilityFailure.BillingBlocked, "Provider account billing is blocked.");

        switch (model.CostClass)
        {
            case CostClass.FreeVerified:
                return Allow(
                    "Model is positively classified as verified free and the connected account has a verified free entitlement.");

            case CostClass.FreeTierWithLimits:
                if (account.Billing == BillingState.PayAsYouGo)
                    return Deny(AccountEligibilityFailure.FreeAllowanceUnavailable,
                        "Pay-as-you-go billing is enabled; a limited free-tier route is not assumed safe.");
                if (account.Billing is not (BillingState.FreeAllowance or BillingState.NoBillingMethod or BillingState.SpendingDisabled))
                    return Deny(AccountEligibilityFailure.FreeAllowanceUnavailable,
                        "No safe free billing state is established.");

                if (quotaEvidence is null)
                    return Deny(AccountEligibilityFailure.FreeQuotaEvidenceMissing,
                        "No model-specific quota observation is available.");
                if (quotaEvidence.AccountId != account.AccountId)
                    return Deny(AccountEligibilityFailure.FreeQuotaEvidenceAccountMismatch,
                        "Quota evidence belongs to a different provider account.");
                if (!string.Equals(quotaEvidence.ProviderId, expectedProviderId, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(quotaEvidence.ModelId, model.ModelId, StringComparison.Ordinal))
                    return Deny(AccountEligibilityFailure.FreeQuotaEvidenceRouteMismatch,
                        "Quota evidence is not bound to the exact provider and model.");
                if (!quotaEvidence.IsOfficiallyDocumented ||
                    !Uri.TryCreate(quotaEvidence.EvidenceUri, UriKind.Absolute, out var sourceUri) ||
                    sourceUri.Scheme != Uri.UriSchemeHttps ||
                    !string.IsNullOrEmpty(sourceUri.UserInfo) ||
                    quotaEvidence.EvidenceUri.Length > 2048 ||
                    quotaEvidence.EvidenceUri.Any(char.IsControl))
                    return Deny(AccountEligibilityFailure.FreeQuotaEvidenceSourceInvalid,
                        "Quota evidence must identify an official HTTPS source.");
                if (quotaEvidence.ResetsAt is DateTimeOffset resetsAt &&
                    (resetsAt <= now || resetsAt < quotaEvidence.ObservedAt))
                    return Deny(AccountEligibilityFailure.FreeQuotaEvidenceStale,
                        "The quota observation has passed or contains an inconsistent reset timestamp.");
                var quotaAge = now - quotaEvidence.ObservedAt;
                if (quotaAge < TimeSpan.Zero)
                    return Deny(AccountEligibilityFailure.FreeQuotaEvidenceFutureDated,
                        "Quota evidence has a future observation timestamp.");
                if (quotaAge > _maximumQuotaEvidenceAge)
                    return Deny(AccountEligibilityFailure.FreeQuotaEvidenceStale,
                        "Quota evidence is older than the permitted freshness window.");
                if (quotaEvidence.Confidence != QuotaConfidence.Verified)
                    return Deny(AccountEligibilityFailure.FreeQuotaUnverified,
                        "Free-tier quota is estimated or unknown.");
                if (quotaEvidence.RemainingQuota is not > 0)
                    return Deny(AccountEligibilityFailure.FreeQuotaExhausted,
                        "Verified free-tier quota is exhausted or unavailable.");

                return Allow("A fresh, account-bound, model-specific verified free-tier quota is available.");

            default:
                return Deny(AccountEligibilityFailure.ModelCostUnknownOrPaid,
                    "Paid or unknown-cost models are not eligible for free-only execution.");
        }
    }

    private static AccountEligibilityDecision Allow(string reason) =>
        new(true, AccountEligibilityFailure.None, reason);

    private static AccountEligibilityDecision Deny(AccountEligibilityFailure failure, string reason) =>
        new(false, failure, reason);
}

/// <summary>
/// Permits only authentication methods explicitly declared by the provider adapter
/// and backed by an HTTPS documentation reference. This does not implement OAuth.
/// </summary>
public static class OfficialAuthenticationPolicy
{
    public static bool IsSupported(IAiProvider provider, ProviderAuthKind requestedKind)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return provider.SupportedAuthentication.Any(option =>
            option.Kind == requestedKind &&
            option.IsOfficiallyDocumented &&
            Uri.TryCreate(option.DocumentationUri, UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps &&
            string.IsNullOrEmpty(uri.UserInfo));
    }
}
