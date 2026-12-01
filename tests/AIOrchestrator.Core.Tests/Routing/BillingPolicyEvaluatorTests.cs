using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Core.Routing;
using Xunit;

namespace AIOrchestrator.Core.Tests.Routing;

public sealed class BillingPolicyEvaluatorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private readonly BillingPolicyEvaluator _evaluator = new(
        timeProvider: new FixedTimeProvider(Now));

    [Fact]
    public void LocalVerifiedFreeEndpointRemainsEligibleWithoutCloudAccount()
    {
        var candidate = Candidate("ollama-local", CostClass.FreeVerified) with
        {
            Origin = ProviderCandidateOrigin.LocalEndpoint
        };

        var result = _evaluator.Evaluate(candidate, UsagePolicyMode.FreeOnly);

        Assert.Equal(BillingDisposition.AllowedFree, result.Disposition);
    }

    [Fact]
    public void CloudFreeVerifiedModelRequiresConnectedAccountWithVerifiedFreeEntitlement()
    {
        var unknown = Candidate("cloud-provider", CostClass.FreeVerified, Account(
            "cloud-provider", EntitlementState.Unknown, BillingState.Unknown));
        var verified = Candidate("cloud-provider", CostClass.FreeVerified, Account(
            "cloud-provider", EntitlementState.Free, BillingState.NoBillingMethod));

        Assert.Equal(BillingDisposition.Denied,
            _evaluator.Evaluate(unknown, UsagePolicyMode.FreeOnly).Disposition);
        Assert.Equal(BillingDisposition.RequiresExplicitApproval,
            _evaluator.Evaluate(unknown, UsagePolicyMode.AskBeforePaid).Disposition);
        Assert.Equal(BillingDisposition.AllowedFree,
            _evaluator.Evaluate(verified, UsagePolicyMode.FreeOnly).Disposition);
    }

    [Fact]
    public void ConnectedCandidateWithoutAccountCannotBeClassifiedAsFree()
    {
        var candidate = Candidate("cloud-provider", CostClass.FreeVerified);

        Assert.Equal(BillingDisposition.Denied,
            _evaluator.Evaluate(candidate, UsagePolicyMode.FreeOnly).Disposition);
    }

    [Fact]
    public void LimitedFreeTierRequiresQuotaEvidenceBoundToSameAccountAndModel()
    {
        var account = Account("cloud-provider", EntitlementState.Free, BillingState.FreeAllowance);
        var evidence = Evidence(account.AccountId, "cloud-provider", "model-a", 4);
        var candidate = Candidate("cloud-provider", CostClass.FreeTierWithLimits, account) with
        {
            RemainingQuota = evidence.RemainingQuota,
            QuotaConfidence = evidence.Confidence,
            QuotaEvidence = evidence
        };

        Assert.Equal(BillingDisposition.AllowedFree,
            _evaluator.Evaluate(candidate, UsagePolicyMode.FreeOnly).Disposition);

        var wrongAccount = candidate with
        {
            QuotaEvidence = Evidence(Guid.NewGuid(), "cloud-provider", "model-a", 4)
        };
        Assert.Equal(BillingDisposition.Denied,
            _evaluator.Evaluate(wrongAccount, UsagePolicyMode.FreeOnly).Disposition);
    }

    [Fact]
    public void LimitedFreeTierRejectsPayAsYouGoEvenWithPositiveQuota()
    {
        var account = Account("cloud-provider", EntitlementState.Free, BillingState.PayAsYouGo);
        var evidence = Evidence(account.AccountId, "cloud-provider", "model-a", 4);
        var candidate = Candidate("cloud-provider", CostClass.FreeTierWithLimits, account) with
        {
            RemainingQuota = evidence.RemainingQuota,
            QuotaConfidence = evidence.Confidence,
            QuotaEvidence = evidence
        };

        Assert.Equal(BillingDisposition.Denied,
            _evaluator.Evaluate(candidate, UsagePolicyMode.FreeOnly).Disposition);
        Assert.Equal(BillingDisposition.RequiresExplicitApproval,
            _evaluator.Evaluate(candidate, UsagePolicyMode.AskBeforePaid).Disposition);
    }

    [Fact]
    public void StaleOrMismatchedQuotaFieldsCannotAuthorizeFreeTier()
    {
        var account = Account("cloud-provider", EntitlementState.Free, BillingState.FreeAllowance);
        var stale = Evidence(account.AccountId, "cloud-provider", "model-a", 4) with
        {
            ObservedAt = Now.AddMinutes(-6)
        };
        var staleCandidate = Candidate("cloud-provider", CostClass.FreeTierWithLimits, account) with
        {
            RemainingQuota = stale.RemainingQuota,
            QuotaConfidence = stale.Confidence,
            QuotaEvidence = stale
        };
        var inconsistentCandidate = Candidate("cloud-provider", CostClass.FreeTierWithLimits, account) with
        {
            RemainingQuota = 99,
            QuotaConfidence = QuotaConfidence.Verified,
            QuotaEvidence = Evidence(account.AccountId, "cloud-provider", "model-a", 4)
        };

        Assert.Equal(BillingDisposition.Denied,
            _evaluator.Evaluate(staleCandidate, UsagePolicyMode.FreeOnly).Disposition);
        Assert.Equal(BillingDisposition.Denied,
            _evaluator.Evaluate(inconsistentCandidate, UsagePolicyMode.FreeOnly).Disposition);
    }

    [Fact]
    public void BlockedBillingCannotBeOverriddenByPaidApprovalPolicy()
    {
        var candidate = Candidate("cloud-provider", CostClass.Paid,
            Account("cloud-provider", EntitlementState.Paid, BillingState.Blocked));

        Assert.Equal(BillingDisposition.Denied,
            _evaluator.Evaluate(candidate, UsagePolicyMode.AskBeforePaid).Disposition);
    }

    private static ProviderCandidate Candidate(
        string providerId,
        CostClass costClass,
        ProviderAccount? account = null) =>
        new(
            new ModelDescriptor(providerId, "model-a", "Model A",
                new ModelCapabilities(true, true, true, false, false, false, 8192), costClass),
            ProviderHealth.Available,
            CredentialAvailable: true,
            UserEnabled: true,
            CapabilityFit: true,
            RemainingQuota: null,
            QuotaConfidence.Unknown)
        {
            Origin = ProviderCandidateOrigin.ConnectedAccount,
            Account = account
        };

    private static ProviderAccount Account(
        string providerId,
        EntitlementState entitlement,
        BillingState billing)
    {
        var now = Now;
        return new ProviderAccount(Guid.NewGuid(), providerId, "Test account",
            ProviderAuthKind.ApiKey, ProviderConnectionState.Connected,
            entitlement, billing, "vault-ref-123", now.AddDays(-1), now, now.AddMinutes(-1));
    }

    private static ProviderQuotaEvidence Evidence(
        Guid accountId, string providerId, string modelId, int remaining) =>
        new(accountId, providerId, modelId, remaining, QuotaConfidence.Verified,
            Now.AddMinutes(-1), Now.AddHours(1), "https://api.example.test/v1/quota", true);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
