using AIOrchestrator.Core.Providers;
using AIOrchestrator.Core.Routing;
using Xunit;

namespace AIOrchestrator.Core.Tests.Routing;

public sealed class DefaultProviderRouterTests
{
    private readonly DefaultProviderRouter _router = new();

    [Fact]
    public void Select_PrefersVerifiedFreeOverPaid()
    {
        var free = Candidate("free", CostClass.FreeVerified);
        var paid = Candidate("paid", CostClass.Paid);

        var result = _router.Select(Requirements(), [paid, free], UsagePolicyMode.AskBeforePaid);

        Assert.Equal("free", result.SelectedProviderId);
        Assert.False(result.RequiresPaidApproval);
    }

    [Fact]
    public void Select_RequiresApprovalWhenOnlyPaidRouteIsAvailable()
    {
        var result = _router.Select(
            Requirements(),
            [Candidate("paid", CostClass.Paid)],
            UsagePolicyMode.AskBeforePaid);

        Assert.Equal("paid", result.SelectedProviderId);
        Assert.True(result.RequiresPaidApproval);
    }

    [Fact]
    public void Select_FreeOnlyRejectsPaidAndUnknownRoutes()
    {
        var result = _router.Select(
            Requirements(),
            [Candidate("paid", CostClass.Paid), Candidate("unknown", CostClass.Unknown)],
            UsagePolicyMode.FreeOnly);

        Assert.Null(result.SelectedProviderId);
        Assert.False(result.RequiresPaidApproval);
        Assert.Equal(2, result.RejectedCandidates.Count);
    }

    [Fact]
    public void Select_AllowsLimitedFreeTierOnlyWithVerifiedRemainingQuota()
    {
        var available = Candidate("limited", CostClass.FreeTierWithLimits) with
        {
            RemainingQuota = 5,
            QuotaConfidence = QuotaConfidence.Verified
        };
        var uncertain = Candidate("uncertain", CostClass.FreeTierWithLimits) with
        {
            RemainingQuota = 5,
            QuotaConfidence = QuotaConfidence.Estimated
        };

        var result = _router.Select(
            Requirements(),
            [uncertain, available],
            UsagePolicyMode.FreeOnly);

        Assert.Equal("limited", result.SelectedProviderId);
        Assert.False(result.RequiresPaidApproval);
        Assert.Single(result.RejectedCandidates);
    }

    [Fact]
    public void Select_RequiresApprovalForUnverifiedFreeTier()
    {
        var result = _router.Select(
            Requirements(),
            [Candidate("limited", CostClass.FreeTierWithLimits)],
            UsagePolicyMode.AskBeforePaid);

        Assert.Equal("limited", result.SelectedProviderId);
        Assert.True(result.RequiresPaidApproval);
    }

    [Fact]
    public void Select_RejectsUnavailableOrUncredentialedCandidates()
    {
        var unavailable = Candidate("down", CostClass.FreeVerified) with
        {
            Health = ProviderHealth.Unavailable
        };
        var noCredential = Candidate("no-auth", CostClass.FreeVerified) with
        {
            CredentialAvailable = false
        };

        var result = _router.Select(
            Requirements(),
            [unavailable, noCredential],
            UsagePolicyMode.FreeOnly);

        Assert.Null(result.SelectedProviderId);
        Assert.Equal(2, result.RejectedCandidates.Count);
    }

    [Fact]
    public void Select_RejectsMissingRequiredCapability()
    {
        var imageModel = Candidate("text-only", CostClass.FreeVerified) with
        {
            Model = Model("text-only", CostClass.FreeVerified, imageInput: false)
        };

        var result = _router.Select(
            Requirements(needsImages: true),
            [imageModel],
            UsagePolicyMode.FreeOnly);

        Assert.Null(result.SelectedProviderId);
    }

    [Fact]
    public void Select_RejectsUnknownContextCapacityWhenTaskEstimateIsProvided()
    {
        var unknownContext = Candidate("unknown-context", CostClass.FreeVerified) with
        {
            Model = Model("unknown-context", CostClass.FreeVerified, contextWindowTokens: null)
        };

        var result = _router.Select(
            Requirements(),
            [unknownContext],
            UsagePolicyMode.FreeOnly);

        Assert.Null(result.SelectedProviderId);
    }

    private static TaskRequirements Requirements(bool needsImages = false) =>
        new(needsImages, false, false, 100, "test");

    private static ProviderCandidate Candidate(string providerId, CostClass costClass) =>
        new(
            Model(providerId, costClass),
            ProviderHealth.Available,
            true,
            true,
            true,
            null,
            QuotaConfidence.Unknown);

    private static ModelDescriptor Model(
        string providerId,
        CostClass costClass,
        bool imageInput = true,
        int? contextWindowTokens = 10_000) =>
        new(
            providerId,
            "model",
            providerId,
            new ModelCapabilities(true, true, true, imageInput, true, true, contextWindowTokens),
            costClass);
}
