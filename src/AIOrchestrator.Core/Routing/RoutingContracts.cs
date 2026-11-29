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

public sealed record RoutingDecision(
    string? SelectedProviderId,
    string? SelectedModelId,
    IReadOnlyList<string> RejectedCandidates,
    string Explanation,
    bool RequiresPaidApproval);

public interface IProviderRouter
{
    RoutingDecision Select(
        TaskRequirements requirements,
        IReadOnlyList<ProviderCandidate> candidates,
        UsagePolicyMode policy);
}
