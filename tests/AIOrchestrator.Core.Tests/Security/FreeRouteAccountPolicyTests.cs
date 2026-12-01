using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Core.Security;
using Xunit;

namespace AIOrchestrator.Core.Tests.Security;

public sealed class FreeRouteAccountPolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
    private readonly FreeRouteAccountPolicy _policy = new();

    [Fact]
    public void AllowsVerifiedFreeModelWithFreshFreeEntitlement()
    {
        var result = Evaluate(Account(), Model(CostClass.FreeVerified), null);
        Assert.True(result.IsEligible);
        Assert.Equal(AccountEligibilityFailure.None, result.Failure);
    }

    [Fact]
    public void AllowsLimitedFreeModelOnlyWithFreshVerifiedAccountBoundQuotaEvidence()
    {
        var account = Account(billing: BillingState.FreeAllowance);
        var allowed = Evaluate(account, Model(CostClass.FreeTierWithLimits),
            Evidence(account, remaining: 1));
        var unknown = Evaluate(account, Model(CostClass.FreeTierWithLimits),
            Evidence(account, remaining: 10, confidence: QuotaConfidence.Estimated));
        var exhausted = Evaluate(account, Model(CostClass.FreeTierWithLimits),
            Evidence(account, remaining: 0));
        var paygAccount = Account(billing: BillingState.PayAsYouGo);
        var payg = Evaluate(paygAccount, Model(CostClass.FreeTierWithLimits),
            Evidence(paygAccount, remaining: 10));

        Assert.True(allowed.IsEligible);
        Assert.Equal(AccountEligibilityFailure.FreeQuotaUnverified, unknown.Failure);
        Assert.Equal(AccountEligibilityFailure.FreeQuotaExhausted, exhausted.Failure);
        Assert.Equal(AccountEligibilityFailure.FreeAllowanceUnavailable, payg.Failure);
    }

    [Theory]
    [InlineData(EntitlementState.Unknown, AccountEligibilityFailure.EntitlementUnknown)]
    [InlineData(EntitlementState.Paid, AccountEligibilityFailure.PaidEntitlement)]
    [InlineData(EntitlementState.Trial, AccountEligibilityFailure.TrialEntitlement)]
    public void DeniesUnknownPaidAndTrialEntitlements(
        EntitlementState entitlement, AccountEligibilityFailure expected)
    {
        var result = Evaluate(Account(entitlement: entitlement), Model(CostClass.FreeVerified), null);
        Assert.False(result.IsEligible);
        Assert.Equal(expected, result.Failure);
    }

    [Fact]
    public void DeniesStaleUnvalidatedDisconnectedAndMissingCredentialAccounts()
    {
        Assert.Equal(AccountEligibilityFailure.AccountNotValidated,
            Evaluate(Account(unvalidated: true), Model(CostClass.FreeVerified), null, credential: true).Failure);
        Assert.Equal(AccountEligibilityFailure.AccountValidationExpired,
            Evaluate(Account(validated: Now.AddHours(-25)), Model(CostClass.FreeVerified), null).Failure);
        Assert.Equal(AccountEligibilityFailure.NotConnected,
            Evaluate(Account(state: ProviderConnectionState.Expired), Model(CostClass.FreeVerified), null).Failure);
        Assert.Equal(AccountEligibilityFailure.CredentialUnavailable,
            Evaluate(Account(), Model(CostClass.FreeVerified), null, credential: false).Failure);
    }

    [Fact]
    public void DeniesUnknownBillingAndPaidOrUnknownModelCosts()
    {
        Assert.Equal(AccountEligibilityFailure.BillingStateUnknown,
            Evaluate(Account(billing: BillingState.Unknown), Model(CostClass.FreeVerified), null).Failure);
        Assert.Equal(AccountEligibilityFailure.ModelCostUnknownOrPaid,
            Evaluate(Account(), Model(CostClass.Paid), null).Failure);
        Assert.Equal(AccountEligibilityFailure.ModelCostUnknownOrPaid,
            Evaluate(Account(), Model(CostClass.Unknown), null).Failure);
    }

    [Fact]
    public void RejectsQuotaEvidenceForAnotherAccountProviderOrModel()
    {
        var account = Account(billing: BillingState.FreeAllowance);
        var model = Model(CostClass.FreeTierWithLimits);
        var otherAccount = Evidence(account, remaining: 5) with { AccountId = Guid.NewGuid() };
        var otherProvider = Evidence(account, remaining: 5) with { ProviderId = "other-provider" };
        var otherModel = Evidence(account, remaining: 5) with { ModelId = "another-model" };

        Assert.Equal(AccountEligibilityFailure.FreeQuotaEvidenceAccountMismatch,
            Evaluate(account, model, otherAccount).Failure);
        Assert.Equal(AccountEligibilityFailure.FreeQuotaEvidenceRouteMismatch,
            Evaluate(account, model, otherProvider).Failure);
        Assert.Equal(AccountEligibilityFailure.FreeQuotaEvidenceRouteMismatch,
            Evaluate(account, model, otherModel).Failure);
    }

    [Fact]
    public void RejectsStaleFutureDatedAndNonHttpsQuotaEvidence()
    {
        var account = Account(billing: BillingState.FreeAllowance);
        var model = Model(CostClass.FreeTierWithLimits);
        var fresh = Evidence(account, remaining: 5);

        Assert.Equal(AccountEligibilityFailure.FreeQuotaEvidenceStale,
            Evaluate(account, model, fresh with { ObservedAt = Now.AddMinutes(-6) }).Failure);
        Assert.Equal(AccountEligibilityFailure.FreeQuotaEvidenceFutureDated,
            Evaluate(account, model, fresh with { ObservedAt = Now.AddSeconds(1) }).Failure);
        Assert.Equal(AccountEligibilityFailure.FreeQuotaEvidenceSourceInvalid,
            Evaluate(account, model, fresh with { EvidenceUri = "http://provider.example/quota" }).Failure);
        Assert.Equal(AccountEligibilityFailure.FreeQuotaEvidenceSourceInvalid,
            Evaluate(account, model, fresh with { IsOfficiallyDocumented = false }).Failure);
        Assert.Equal(AccountEligibilityFailure.FreeQuotaEvidenceStale,
            Evaluate(account, model, fresh with { ResetsAt = Now.AddSeconds(-1) }).Failure);
    }

    [Fact]
    public void DeniesProviderMismatchAndFutureAccountValidationTimestamp()
    {
        var account = Account();
        Assert.Equal(AccountEligibilityFailure.ProviderMismatch,
            _policy.Evaluate(account, "another-provider", true,
                Model(CostClass.FreeVerified), null, Now).Failure);
        Assert.Equal(AccountEligibilityFailure.AccountValidationExpired,
            Evaluate(Account(validated: Now.AddMinutes(1)), Model(CostClass.FreeVerified), null).Failure);
    }

    private AccountEligibilityDecision Evaluate(
        ProviderAccount account,
        ModelDescriptor model,
        ProviderQuotaEvidence? evidence,
        bool credential = true) =>
        _policy.Evaluate(account, "sample-provider", credential, model, evidence, Now);

    private ProviderAccount Account(
        EntitlementState entitlement = EntitlementState.Free,
        BillingState billing = BillingState.NoBillingMethod,
        ProviderConnectionState state = ProviderConnectionState.Connected,
        DateTimeOffset? validated = null,
        bool unvalidated = false) =>
        new(Guid.NewGuid(), "sample-provider", "Test account", ProviderAuthKind.ApiKey, state,
            entitlement, billing, "vault-ref-123", Now.AddDays(-2), Now.AddHours(-1),
            unvalidated ? null : validated ?? Now.AddHours(-1));

    private ProviderQuotaEvidence Evidence(
        ProviderAccount account,
        int remaining,
        QuotaConfidence confidence = QuotaConfidence.Verified) =>
        new(account.AccountId, account.ProviderId, "sample-model", remaining, confidence,
            Now.AddMinutes(-1), Now.AddHours(1), "https://provider.example/api/quota", true);

    private static ModelDescriptor Model(CostClass cost) =>
        new("sample-provider", "sample-model", "Sample model",
            new ModelCapabilities(true, true, true, false, false, false, 8192), cost);
}
