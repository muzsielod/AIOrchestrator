using AIOrchestrator.Core.Providers;
using AIOrchestrator.Core.Routing;
using Xunit;

namespace AIOrchestrator.Core.Tests.Routing;

public sealed class ProviderRoutingPlanTests
{
    private readonly DefaultProviderRouter _router = new();

    [Fact]
    public void FreeOnly_PlanReturnsOnlyVerifiedFreeCandidatesAsAutomaticFallbacks()
    {
        var freePrimary = Candidate("ollama-a", "model-a", CostClass.FreeVerified);
        var freeFallback = Candidate("ollama-b", "model-b", CostClass.FreeVerified);
        var paid = Candidate("anthropic", "claude-x", CostClass.Paid);
        var unknown = Candidate("deepseek", "deepseek-x", CostClass.Unknown);

        var plan = _router.Plan(
            Requirements(),
            [unknown, paid, freeFallback, freePrimary],
            UsagePolicyMode.FreeOnly);

        Assert.Equal(
            new[] { "ollama-a/model-a", "ollama-b/model-b" },
            plan.AutomaticFallbackCandidates
                .Select(option => $"{option.Candidate.Model.ProviderId}/{option.Candidate.Model.ModelId}"));
        Assert.Empty(plan.ApprovalRequiredCandidates);
        Assert.Equal(2, plan.RejectedCandidates.Count);
        Assert.All(plan.AutomaticFallbackCandidates,
            option => Assert.Equal(BillingDisposition.AllowedFree, option.Billing.Disposition));
    }

    [Fact]
    public void AskBeforePaid_KeepsPaidAndUnknownRoutesOutOfAutomaticFallbacks()
    {
        var free = Candidate("ollama", "local", CostClass.FreeVerified);
        var paid = Candidate("anthropic", "paid-model", CostClass.Paid);
        var unknown = Candidate("deepseek", "unknown-model", CostClass.Unknown);

        var plan = _router.Plan(
            Requirements(),
            [unknown, paid, free],
            UsagePolicyMode.AskBeforePaid);

        var automatic = Assert.Single(plan.AutomaticFallbackCandidates);
        Assert.Equal("ollama", automatic.Candidate.Model.ProviderId);
        Assert.Equal(2, plan.ApprovalRequiredCandidates.Count);
        Assert.All(plan.ApprovalRequiredCandidates,
            option => Assert.Equal(BillingDisposition.RequiresExplicitApproval, option.Billing.Disposition));
        Assert.DoesNotContain(plan.AutomaticFallbackCandidates,
            option => option.Candidate.Model.CostClass is CostClass.Paid or CostClass.Unknown);
    }

    [Fact]
    public void AskBeforePaid_PrioritizesVerifiedFreeTierQuotaBeforePaidProposals()
    {
        var verifiedFreeTier = Candidate("free-tier", "model", CostClass.FreeTierWithLimits) with
        {
            RemainingQuota = 3,
            QuotaConfidence = QuotaConfidence.Verified
        };
        var uncertainFreeTier = Candidate("uncertain-tier", "model", CostClass.FreeTierWithLimits) with
        {
            RemainingQuota = 50,
            QuotaConfidence = QuotaConfidence.Estimated
        };
        var paid = Candidate("paid", "model", CostClass.Paid);

        var plan = _router.Plan(
            Requirements(),
            [paid, uncertainFreeTier, verifiedFreeTier],
            UsagePolicyMode.AskBeforePaid);

        var automatic = Assert.Single(plan.AutomaticFallbackCandidates);
        Assert.Equal("free-tier", automatic.Candidate.Model.ProviderId);
        Assert.Single(plan.ApprovalRequiredCandidates);
        Assert.Equal("paid", plan.ApprovalRequiredCandidates[0].Candidate.Model.ProviderId);
        Assert.Single(plan.RejectedCandidates);
        Assert.Contains("cannot be verified", plan.RejectedCandidates[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UserConfiguredBudget_DoesNotConvertPaidOrUnknownCandidatesIntoApprovalRoutes()
    {
        var free = Candidate("free", "model", CostClass.FreeVerified);
        var paid = Candidate("paid", "model", CostClass.Paid);
        var unknown = Candidate("unknown", "model", CostClass.Unknown);

        var plan = _router.Plan(
            Requirements(),
            [paid, unknown, free],
            UsagePolicyMode.UserConfiguredBudget);

        Assert.Single(plan.AutomaticFallbackCandidates);
        Assert.Empty(plan.ApprovalRequiredCandidates);
        Assert.Equal(2, plan.RejectedCandidates.Count);
    }

    [Fact]
    public void HealthOrCredentialUncertaintyExcludesCandidateFromEveryRouteList()
    {
        var unknownHealth = Candidate("unknown-health", "model", CostClass.FreeVerified) with
        {
            Health = ProviderHealth.Unknown
        };
        var missingCredential = Candidate("missing-key", "model", CostClass.FreeVerified) with
        {
            CredentialAvailable = false
        };

        var plan = _router.Plan(
            Requirements(),
            [unknownHealth, missingCredential],
            UsagePolicyMode.FreeOnly);

        Assert.Empty(plan.AutomaticFallbackCandidates);
        Assert.Empty(plan.ApprovalRequiredCandidates);
        Assert.Equal(2, plan.RejectedCandidates.Count);
    }

    [Fact]
    public void SelectionMatchesFirstAutomaticFallbackAndNeverSelectsApprovalProposalAheadOfFree()
    {
        var free = Candidate("free", "model", CostClass.FreeVerified);
        var paid = Candidate("paid", "model", CostClass.Paid);

        var decision = _router.Select(
            Requirements(),
            [paid, free],
            UsagePolicyMode.AskBeforePaid);

        Assert.Equal("free", decision.SelectedProviderId);
        Assert.False(decision.RequiresPaidApproval);
    }

    [Fact]
    public void AskBeforePaidSelectsApprovalProposalOnlyWhenNoAutomaticFreeRouteExists()
    {
        var unknown = Candidate("unknown", "model", CostClass.Unknown);

        var decision = _router.Select(
            Requirements(),
            [unknown],
            UsagePolicyMode.AskBeforePaid);

        Assert.Equal("unknown", decision.SelectedProviderId);
        Assert.True(decision.RequiresPaidApproval);
    }

    private static TaskRequirements Requirements() =>
        new(false, false, false, 100, "test");

    private static ProviderCandidate Candidate(
        string providerId,
        string modelId,
        CostClass costClass) =>
        new(
            new ModelDescriptor(
                providerId,
                modelId,
                modelId,
                new ModelCapabilities(true, true, true, true, true, true, 10_000),
                costClass),
            ProviderHealth.Available,
            CredentialAvailable: true,
            UserEnabled: true,
            CapabilityFit: true,
            RemainingQuota: null,
            QuotaConfidence: QuotaConfidence.Unknown);
}
