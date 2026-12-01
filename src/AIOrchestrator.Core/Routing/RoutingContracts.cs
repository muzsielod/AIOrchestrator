using AIOrchestrator.Core.Providers;

namespace AIOrchestrator.Core.Routing;

public enum UsagePolicyMode
{
    FreeOnly,
    AskBeforePaid,
    UserConfiguredBudget
}

public sealed record TaskRequirements(
    bool NeedsImages,
    bool NeedsFileInput,
    bool NeedsToolCalling,
    int? EstimatedContextTokens,
    string TaskCategory);

public sealed record ProviderCandidate(
    ModelDescriptor Model,
    ProviderHealth Health,
    bool CredentialAvailable,
    bool UserEnabled,
    bool CapabilityFit,
    int? RemainingQuota,
    QuotaConfidence QuotaConfidence);

/// <summary>
/// A candidate that passed non-billing eligibility checks and was classified by the
/// billing policy evaluator. Approval-required candidates are never automatic fallbacks.
/// </summary>
public sealed record RoutingCandidateOption(
    ProviderCandidate Candidate,
    BillingEvaluation Billing);

/// <summary>
/// A deterministic route plan. AutomaticFallbackCandidates contains only routes that
/// the selected policy positively classified as free. ApprovalRequiredCandidates are
/// proposals only and must never be attempted by automatic failover.
/// </summary>
public sealed record RoutingPlan(
    UsagePolicyMode Policy,
    IReadOnlyList<RoutingCandidateOption> AutomaticFallbackCandidates,
    IReadOnlyList<RoutingCandidateOption> ApprovalRequiredCandidates,
    IReadOnlyList<string> RejectedCandidates,
    string Explanation);

public sealed record RoutingDecision(
    string? SelectedProviderId,
    string? SelectedModelId,
    IReadOnlyList<string> RejectedCandidates,
    string Explanation,
    bool RequiresPaidApproval);

public interface IProviderRouter
{
    RoutingPlan Plan(
        TaskRequirements requirements,
        IReadOnlyList<ProviderCandidate> candidates,
        UsagePolicyMode policy);

    RoutingDecision Select(
        TaskRequirements requirements,
        IReadOnlyList<ProviderCandidate> candidates,
        UsagePolicyMode policy);
}
