using AIOrchestrator.Core.Providers;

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
/// Enforces the no-silent-spend policy independently of provider transport.
/// Unknown cost and uncertain free-tier quota are never classified as free.
/// </summary>
public sealed class BillingPolicyEvaluator
{
    public BillingEvaluation Evaluate(
        ProviderCandidate candidate,
        UsagePolicyMode policy)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        if (candidate.Model.CostClass == CostClass.FreeVerified)
        {
            return new BillingEvaluation(
                BillingDisposition.AllowedFree,
                "Provider model is classified as verified free.");
        }

        if (candidate.Model.CostClass == CostClass.FreeTierWithLimits)
        {
            if (candidate.QuotaConfidence == QuotaConfidence.Verified &&
                candidate.RemainingQuota is > 0)
            {
                return new BillingEvaluation(
                    BillingDisposition.AllowedFree,
                    "A verified free-tier quota is available.");
            }

            return policy == UsagePolicyMode.FreeOnly
                ? new BillingEvaluation(
                    BillingDisposition.Denied,
                    "Free-tier quota is exhausted or cannot be verified.")
                : new BillingEvaluation(
                    BillingDisposition.RequiresExplicitApproval,
                    "Free-tier availability cannot be verified; this route may incur charges.");
        }

        if (policy == UsagePolicyMode.FreeOnly)
        {
            return new BillingEvaluation(
                BillingDisposition.Denied,
                candidate.Model.CostClass == CostClass.Paid
                    ? "Paid models are disabled by FreeOnly policy."
                    : "Unknown-cost models are disabled by FreeOnly policy.");
        }

        if (policy == UsagePolicyMode.AskBeforePaid)
        {
            return new BillingEvaluation(
                BillingDisposition.RequiresExplicitApproval,
                candidate.Model.CostClass == CostClass.Paid
                    ? "This model is paid and requires explicit per-operation approval."
                    : "Model pricing or entitlement is unknown and requires explicit approval.");
        }

        return new BillingEvaluation(
            BillingDisposition.Denied,
            "A configured spending budget is not yet available to validate this request.");
    }
}
