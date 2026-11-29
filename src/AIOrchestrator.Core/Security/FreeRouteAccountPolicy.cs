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
/// or free quota cannot be positively established. Model pricing and account entitlement
/// are evaluated separately; OAuth authentication alone never proves free entitlement.
/// </summary>
public sealed class FreeRouteAccountPolicy
{
    public static readonly TimeSpan DefaultValidationAge = TimeSpan.FromHours(24);
    private readonly TimeSpan _maximumValidationAge;

    public FreeRouteAccountPolicy(TimeSpan? maximumValidationAge = null)
    {
        _maximumValidationAge = maximumValidationAge ?? DefaultValidationAge;
        if (_maximumValidationAge <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(maximumValidationAge));
    }

    public AccountEligibilityDecision Evaluate(
        ProviderAccount account,
        string expectedProviderId,
        bool credentialAvailable,
        ModelDescriptor model,
        int? remainingQuota,
        QuotaConfidence quotaConfidence,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedProviderId);
        ArgumentNullException.ThrowIfNull(model);

        if (!string.Equals(account.ProviderId, expectedProviderId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(model.ProviderId, expectedProviderId, StringComparison.OrdinalIgnoreCase))
            return Deny(AccountEligibilityFailure.ProviderMismatch, "Account and model must match the requested provider.");
        if (account.ConnectionState != ProviderConnectionState.Connected)
            return Deny(AccountEligibilityFailure.NotConnected, "Provider account is not connected.");
        if (!credentialAvailable)
            return Deny(AccountEligibilityFailure.CredentialUnavailable, "No credential is available from the OS-backed secret store.");
        if (account.LastValidatedAt is null)
            return Deny(AccountEligibilityFailure.AccountNotValidated, "Provider account has not been validated.");
        var validationAge = now - account.LastValidatedAt.Value;
        if (validationAge < TimeSpan.Zero || validationAge > _maximumValidationAge)
            return Deny(AccountEligibilityFailure.AccountValidationExpired, "Provider account validation is stale or has a future timestamp.");
        if (account.Entitlement == EntitlementState.Unknown)
            return Deny(AccountEligibilityFailure.EntitlementUnknown, "Provider entitlement is unknown; free use cannot be verified.");
        if (account.Entitlement == EntitlementState.Paid)
            return Deny(AccountEligibilityFailure.PaidEntitlement, "Paid subscription entitlement is not eligible for the free-only route.");
        if (account.Entitlement == EntitlementState.Trial)
            return Deny(AccountEligibilityFailure.TrialEntitlement, "Trial entitlement is not eligible; no trial will be activated or consumed.");
        if (account.Billing == BillingState.Unknown)
            return Deny(AccountEligibilityFailure.BillingStateUnknown, "Billing state is unknown.");
        if (account.Billing == BillingState.Blocked)
            return Deny(AccountEligibilityFailure.BillingBlocked, "Provider account billing is blocked.");

        switch (model.CostClass)
        {
            case CostClass.FreeVerified:
                return Allow("Model is positively classified as verified free and the account has a verified free entitlement.");
            case CostClass.FreeTierWithLimits:
                if (account.Billing == BillingState.PayAsYouGo)
                    return Deny(AccountEligibilityFailure.FreeAllowanceUnavailable,
                        "Pay-as-you-go billing is enabled; a free-tier route is not assumed safe.");
                if (account.Billing is not (BillingState.FreeAllowance or BillingState.NoBillingMethod or BillingState.SpendingDisabled))
                    return Deny(AccountEligibilityFailure.FreeAllowanceUnavailable, "No safe free billing state is established.");
                if (quotaConfidence != QuotaConfidence.Verified)
                    return Deny(AccountEligibilityFailure.FreeQuotaUnverified, "Free-tier quota is not verified.");
                if (remainingQuota is not > 0)
                    return Deny(AccountEligibilityFailure.FreeQuotaExhausted, "Verified free-tier quota is exhausted or unavailable.");
                return Allow("Verified free-tier quota is available for this account.");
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
