using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Core.Security;

namespace AIOrchestrator.Core.Routing;

public enum BillingDisposition
{
    AllowedFree,
    RequiresExplicitApproval,
    Denied
}

public sealed record BillingEvaluation(
    BillingDisposition Disposition,
    string Reason);

/// <summary>
/// Enforces no-silent-spend policy independently of provider transport. Local endpoints
/// and connected cloud accounts have distinct trust requirements. A model's FreeVerified
/// classification alone never establishes that a cloud account is eligible for free usage.
/// </summary>
public sealed class BillingPolicyEvaluator
{
    private readonly FreeRouteAccountPolicy _accountPolicy;
    private readonly TimeProvider _timeProvider;

    public BillingPolicyEvaluator(
        FreeRouteAccountPolicy? accountPolicy = null,
        TimeProvider? timeProvider = null)
    {
        _accountPolicy = accountPolicy ?? new FreeRouteAccountPolicy();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public BillingEvaluation Evaluate(
        ProviderCandidate candidate,
        UsagePolicyMode policy)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        if (!Enum.IsDefined(candidate.Origin))
            return Denied("Provider candidate origin is invalid.");

        if (candidate.Origin == ProviderCandidateOrigin.LocalEndpoint)
        {
            if (candidate.Account is not null || candidate.QuotaEvidence is not null)
                return Denied("Local endpoint candidates cannot carry cloud account or quota evidence.");
            if (candidate.Model.CostClass != CostClass.FreeVerified)
                return Denied("Local endpoints must be independently classified as FreeVerified.");
            return Allowed("Local inference has no provider API charge.");
        }

        if (candidate.Account is null)
            return Denied("Connected provider routes require an account-bound eligibility record.");

        var now = _timeProvider.GetUtcNow();
        var accountCheck = _accountPolicy.ValidateConnectedAccount(
            candidate.Account, candidate.Model.ProviderId, candidate.CredentialAvailable, now);
        if (!accountCheck.IsEligible)
            return Denied(accountCheck.Reason);
        if (candidate.Account.Billing == BillingState.Blocked)
            return Denied("Provider account billing is blocked.");

        if (candidate.Model.CostClass is CostClass.FreeVerified or CostClass.FreeTierWithLimits)
        {
            var eligibility = _accountPolicy.Evaluate(
                candidate.Account,
                candidate.Model.ProviderId,
                candidate.CredentialAvailable,
                candidate.Model,
                candidate.QuotaEvidence,
                now);

            if (eligibility.IsEligible)
            {
                if (candidate.Model.CostClass == CostClass.FreeTierWithLimits &&
                    (candidate.QuotaEvidence is null ||
                     candidate.RemainingQuota != candidate.QuotaEvidence.RemainingQuota ||
                     candidate.QuotaConfidence != candidate.QuotaEvidence.Confidence))
                    return Denied("Routing quota fields do not match the account-bound quota evidence.");

                return Allowed(eligibility.Reason);
            }

            if (policy == UsagePolicyMode.AskBeforePaid && CanRequireApproval(eligibility.Failure))
                return RequiresApproval(
                    $"Free eligibility could not be established: {eligibility.Reason} This request may incur charges.");

            return Denied(eligibility.Reason);
        }

        if (policy == UsagePolicyMode.FreeOnly)
        {
            return Denied(candidate.Model.CostClass == CostClass.Paid
                ? "Paid models are disabled by FreeOnly policy."
                : "Unknown-cost models are disabled by FreeOnly policy.");
        }

        if (policy == UsagePolicyMode.AskBeforePaid)
        {
            return RequiresApproval(candidate.Model.CostClass == CostClass.Paid
                ? "This model is paid and requires explicit per-operation approval."
                : "Model pricing or entitlement is unknown and requires explicit approval.");
        }

        return Denied("A configured spending budget is not yet available to validate this request.");
    }

    private static bool CanRequireApproval(AccountEligibilityFailure failure) =>
        failure is AccountEligibilityFailure.EntitlementUnknown or
            AccountEligibilityFailure.PaidEntitlement or
            AccountEligibilityFailure.TrialEntitlement or
            AccountEligibilityFailure.BillingStateUnknown or
            AccountEligibilityFailure.FreeAllowanceUnavailable or
            AccountEligibilityFailure.FreeQuotaEvidenceMissing or
            AccountEligibilityFailure.FreeQuotaEvidenceStale or
            AccountEligibilityFailure.FreeQuotaUnverified or
            AccountEligibilityFailure.FreeQuotaExhausted;

    private static BillingEvaluation Allowed(string reason) =>
        new(BillingDisposition.AllowedFree, reason);

    private static BillingEvaluation RequiresApproval(string reason) =>
        new(BillingDisposition.RequiresExplicitApproval, reason);

    private static BillingEvaluation Denied(string reason) =>
        new(BillingDisposition.Denied, reason);
}
