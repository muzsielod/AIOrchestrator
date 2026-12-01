using AIOrchestrator.Core.Providers;

namespace AIOrchestrator.Core.Routing;

/// <summary>
/// Deterministic free-first router. Plans an ordered set of verified-free fallback
/// candidates while keeping paid or uncertain-cost routes in a separate approval-only
/// collection. Select never turns an approval proposal into an automatic route.
/// </summary>
public sealed class DefaultProviderRouter : IProviderRouter
{
    private readonly BillingPolicyEvaluator _billingPolicy;

    public DefaultProviderRouter(BillingPolicyEvaluator? billingPolicy = null)
    {
        _billingPolicy = billingPolicy ?? new BillingPolicyEvaluator();
    }

    public RoutingPlan Plan(
        TaskRequirements requirements,
        IReadOnlyList<ProviderCandidate> candidates,
        UsagePolicyMode policy)
    {
        ArgumentNullException.ThrowIfNull(requirements);
        ArgumentNullException.ThrowIfNull(candidates);

        var rejected = new List<string>();
        var automatic = new List<RoutingCandidateOption>();
        var approvalRequired = new List<RoutingCandidateOption>();

        foreach (var candidate in candidates)
        {
            if (candidate is null)
                continue;

            var reason = GetEligibilityFailure(requirements, candidate);
            if (reason is not null)
            {
                rejected.Add($"{candidate.Model.ProviderId}/{candidate.Model.ModelId}: {reason}");
                continue;
            }

            var billing = _billingPolicy.Evaluate(candidate, policy);
            var option = new RoutingCandidateOption(candidate, billing);
            switch (billing.Disposition)
            {
                case BillingDisposition.AllowedFree:
                    automatic.Add(option);
                    break;

                case BillingDisposition.RequiresExplicitApproval:
                    approvalRequired.Add(option);
                    break;

                case BillingDisposition.Denied:
                    rejected.Add($"{candidate.Model.ProviderId}/{candidate.Model.ModelId}: {billing.Reason}");
                    break;

                default:
                    rejected.Add($"{candidate.Model.ProviderId}/{candidate.Model.ModelId}: unsupported billing disposition");
                    break;
            }
        }

        var orderedAutomatic = OrderCandidates(automatic);
        var orderedApprovalRequired = OrderCandidates(approvalRequired);

        var explanation = orderedAutomatic.Count > 0
            ? $"Found {orderedAutomatic.Count} automatic free route(s). Paid or uncertain-cost candidates are kept separate and cannot be automatic fallbacks."
            : orderedApprovalRequired.Count > 0
                ? $"No verified-free route is available. {orderedApprovalRequired.Count} candidate(s) require explicit approval and are not automatic fallbacks."
                : "No eligible route satisfies the task capabilities, provider health, credential, and billing policy requirements.";

        return new RoutingPlan(
            policy,
            orderedAutomatic,
            orderedApprovalRequired,
            rejected,
            explanation);
    }

    public RoutingDecision Select(
        TaskRequirements requirements,
        IReadOnlyList<ProviderCandidate> candidates,
        UsagePolicyMode policy)
    {
        var plan = Plan(requirements, candidates, policy);
        var selected = plan.AutomaticFallbackCandidates.FirstOrDefault();
        var requiresApproval = false;

        if (selected is null && policy == UsagePolicyMode.AskBeforePaid)
        {
            selected = plan.ApprovalRequiredCandidates.FirstOrDefault();
            requiresApproval = selected is not null;
        }

        if (selected is null)
        {
            return new RoutingDecision(
                null,
                null,
                plan.RejectedCandidates,
                plan.Explanation,
                false);
        }

        var candidate = selected.Candidate;
        return new RoutingDecision(
            candidate.Model.ProviderId,
            candidate.Model.ModelId,
            plan.RejectedCandidates,
            requiresApproval
                ? $"Approval required before invocation. {selected.Billing.Reason}"
                : $"Selected verified-free route. {selected.Billing.Reason}",
            requiresApproval);
    }

    private static IReadOnlyList<RoutingCandidateOption> OrderCandidates(
        IEnumerable<RoutingCandidateOption> candidates) =>
        candidates
            .OrderBy(item => CostRank(item.Candidate.Model.CostClass))
            .ThenByDescending(item => item.Candidate.RemainingQuota ?? -1)
            .ThenBy(item => item.Candidate.Model.ProviderId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Candidate.Model.ModelId, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static string? GetEligibilityFailure(
        TaskRequirements requirements,
        ProviderCandidate candidate)
    {
        if (!candidate.UserEnabled)
            return "provider is disabled by the user";

        if (!candidate.CredentialAvailable)
            return "no usable credential is available";

        if (candidate.Health != ProviderHealth.Available)
            return $"provider health is {candidate.Health}, not Available";

        var capabilities = candidate.Model.Capabilities;
        if (!candidate.CapabilityFit ||
            (requirements.NeedsImages && !capabilities.ImageInput) ||
            (requirements.NeedsFileInput && !capabilities.FileInput) ||
            (requirements.NeedsToolCalling && !capabilities.ToolCalling) ||
            (requirements.EstimatedContextTokens is int requested &&
             (capabilities.ContextWindowTokens is not int available || requested > available)))
        {
            return "model does not satisfy the task requirements";
        }

        return null;
    }

    private static int CostRank(CostClass costClass) => costClass switch
    {
        CostClass.FreeVerified => 0,
        CostClass.FreeTierWithLimits => 1,
        CostClass.Paid => 2,
        CostClass.Unknown => 3,
        _ => 4
    };
}
