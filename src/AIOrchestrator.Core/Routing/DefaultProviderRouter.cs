using AIOrchestrator.Core.Providers;

namespace AIOrchestrator.Core.Routing;

/// <summary>
/// Deterministic free-first router. It only returns a billable/uncertain candidate
/// as an approval proposal; callers must obtain approval before invoking it.
/// </summary>
public sealed class DefaultProviderRouter : IProviderRouter
{
    private readonly BillingPolicyEvaluator _billingPolicy;

    public DefaultProviderRouter(BillingPolicyEvaluator? billingPolicy = null)
    {
        _billingPolicy = billingPolicy ?? new BillingPolicyEvaluator();
    }

    public RoutingDecision Select(
        TaskRequirements requirements,
        IReadOnlyList<ProviderCandidate> candidates,
        UsagePolicyMode policy)
    {
        ArgumentNullException.ThrowIfNull(requirements);
        ArgumentNullException.ThrowIfNull(candidates);

        var rejected = new List<string>();
        var eligible = new List<(ProviderCandidate Candidate, BillingEvaluation Billing)>();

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
            if (billing.Disposition == BillingDisposition.Denied)
            {
                rejected.Add($"{candidate.Model.ProviderId}/{candidate.Model.ModelId}: {billing.Reason}");
                continue;
            }

            eligible.Add((candidate, billing));
        }

        var selected = eligible
            .OrderBy(item => item.Billing.Disposition == BillingDisposition.AllowedFree ? 0 : 1)
            .ThenBy(item => CostRank(item.Candidate.Model.CostClass))
            .ThenByDescending(item => item.Candidate.RemainingQuota ?? -1)
            .ThenBy(item => item.Candidate.Model.ProviderId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Candidate.Model.ModelId, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

        if (selected.Candidate is null)
        {
            return new RoutingDecision(
                null,
                null,
                rejected,
                "No eligible provider/model satisfies capability, health, credential, and billing policy requirements.",
                false);
        }

        var needsApproval =
            selected.Billing.Disposition == BillingDisposition.RequiresExplicitApproval;

        return new RoutingDecision(
            selected.Candidate.Model.ProviderId,
            selected.Candidate.Model.ModelId,
            rejected,
            needsApproval
                ? $"Approval required before invocation. {selected.Billing.Reason}"
                : $"Selected verified-free route. {selected.Billing.Reason}",
            needsApproval);
    }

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
             capabilities.ContextWindowTokens is int available &&
             requested > available))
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
