using AIOrchestrator.Core.Accounts;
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
        var available = WithQuota(Candidate("limited", CostClass.FreeTierWithLimits), 5, QuotaConfidence.Verified);
        var uncertain = WithQuota(Candidate("uncertain", CostClass.FreeTierWithLimits), 5, QuotaConfidence.Estimated);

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

    [Fact]
    public void Select_RejectsCloudFreeVerifiedModelWhenAccountEntitlementIsUnknown()
    {
        var cloudCandidate = Candidate("cloud-provider", CostClass.FreeVerified);
        var candidate = cloudCandidate with
        {
            Origin = ProviderCandidateOrigin.ConnectedAccount,
            Account = Account("cloud-provider", EntitlementState.Unknown, BillingState.Unknown)
        };

        var result = _router.Select(Requirements(), [candidate], UsagePolicyMode.FreeOnly);

        Assert.Null(result.SelectedProviderId);
        Assert.Single(result.RejectedCandidates);
    }

    private static TaskRequirements Requirements(bool needsImages = false) =>
        new(needsImages, false, false, 100, "test");

    private static ProviderCandidate Candidate(string providerId, CostClass costClass)
    {
        var origin = costClass == CostClass.FreeVerified
            ? ProviderCandidateOrigin.LocalEndpoint
            : ProviderCandidateOrigin.ConnectedAccount;
        var account = origin == ProviderCandidateOrigin.ConnectedAccount
            ? Account(providerId,
                costClass == CostClass.Paid ? EntitlementState.Paid :
                    costClass == CostClass.Unknown ? EntitlementState.Unknown : EntitlementState.Free,
                costClass == CostClass.Paid ? BillingState.PayAsYouGo :
                    costClass == CostClass.Unknown ? BillingState.Unknown : BillingState.NoBillingMethod)
            : null;

        return new ProviderCandidate(
            Model(providerId, costClass),
            ProviderHealth.Available,
            true,
            true,
            true,
            null,
            QuotaConfidence.Unknown)
        {
            Origin = origin,
            Account = account
        };
    }

    private static ProviderCandidate WithQuota(ProviderCandidate candidate, int remaining, QuotaConfidence confidence)
    {
        var evidence = new ProviderQuotaEvidence(
            candidate.Account!.AccountId, candidate.Model.ProviderId, candidate.Model.ModelId,
            remaining, confidence, DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddHours(1), "https://provider.example/api/quota", true);
        return candidate with
        {
            RemainingQuota = remaining,
            QuotaConfidence = confidence,
            QuotaEvidence = evidence
        };
    }

    private static ProviderAccount Account(string providerId, EntitlementState entitlement, BillingState billing)
    {
        var now = DateTimeOffset.UtcNow;
        return new ProviderAccount(Guid.NewGuid(), providerId, "Test account",
            ProviderAuthKind.ApiKey, ProviderConnectionState.Connected,
            entitlement, billing, "vault-ref-123", now.AddDays(-1), now, now.AddMinutes(-1));
    }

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
