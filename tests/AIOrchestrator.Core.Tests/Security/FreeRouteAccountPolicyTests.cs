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
        var result = Evaluate(Account(), Model(CostClass.FreeVerified), true, null, QuotaConfidence.Unknown);
        Assert.True(result.IsEligible);
        Assert.Equal(AccountEligibilityFailure.None, result.Failure);
    }

    [Fact]
    public void AllowsLimitedFreeModelOnlyWithVerifiedPositiveQuotaAndSafeBilling()
    {
        var allowed = Evaluate(Account(billing: BillingState.FreeAllowance),
            Model(CostClass.FreeTierWithLimits), true, 1, QuotaConfidence.Verified);
        var unknown = Evaluate(Account(billing: BillingState.FreeAllowance),
            Model(CostClass.FreeTierWithLimits), true, 10, QuotaConfidence.Estimated);
        var exhausted = Evaluate(Account(billing: BillingState.FreeAllowance),
            Model(CostClass.FreeTierWithLimits), true, 0, QuotaConfidence.Verified);
        var payg = Evaluate(Account(billing: BillingState.PayAsYouGo),
            Model(CostClass.FreeTierWithLimits), true, 10, QuotaConfidence.Verified);

        Assert.True(allowed.IsEligible);
        Assert.Equal(AccountEligibilityFailure.FreeQuotaUnverified, unknown.Failure);
        Assert.Equal(AccountEligibilityFailure.FreeQuotaExhausted, exhausted.Failure);
        Assert.Equal(AccountEligibilityFailure.FreeAllowanceUnavailable, payg.Failure);
    }

    [Theory]
    [InlineData(EntitlementState.Unknown, AccountEligibilityFailure.EntitlementUnknown)]
    [InlineData(EntitlementState.Paid, AccountEligibilityFailure.PaidEntitlement)]
    [InlineData(EntitlementState.Trial, AccountEligibilityFailure.TrialEntitlement)]
    public void DeniesUnknownPaidAndTrialEntitlements(EntitlementState entitlement, AccountEligibilityFailure expected)
    {
        var result = Evaluate(Account(entitlement: entitlement), Model(CostClass.FreeVerified), true, null, QuotaConfidence.Unknown);
        Assert.False(result.IsEligible);
        Assert.Equal(expected, result.Failure);
    }

    [Fact]
    public void DeniesStaleUnvalidatedDisconnectedAndMissingCredentialAccounts()
    {
        Assert.Equal(AccountEligibilityFailure.AccountNotValidated,
            Evaluate(Account(unvalidated: true), Model(CostClass.FreeVerified), true, null, QuotaConfidence.Unknown).Failure);
        Assert.Equal(AccountEligibilityFailure.AccountValidationExpired,
            Evaluate(Account(validated: Now.AddHours(-25)), Model(CostClass.FreeVerified), true, null, QuotaConfidence.Unknown).Failure);
        Assert.Equal(AccountEligibilityFailure.NotConnected,
            Evaluate(Account(state: ProviderConnectionState.Expired), Model(CostClass.FreeVerified), true, null, QuotaConfidence.Unknown).Failure);
        Assert.Equal(AccountEligibilityFailure.CredentialUnavailable,
            Evaluate(Account(), Model(CostClass.FreeVerified), false, null, QuotaConfidence.Unknown).Failure);
    }

    [Fact]
    public void DeniesUnknownBillingAndPaidOrUnknownModelCosts()
    {
        Assert.Equal(AccountEligibilityFailure.BillingStateUnknown,
            Evaluate(Account(billing: BillingState.Unknown), Model(CostClass.FreeVerified), true, null, QuotaConfidence.Unknown).Failure);
        Assert.Equal(AccountEligibilityFailure.ModelCostUnknownOrPaid,
            Evaluate(Account(), Model(CostClass.Paid), true, null, QuotaConfidence.Unknown).Failure);
        Assert.Equal(AccountEligibilityFailure.ModelCostUnknownOrPaid,
            Evaluate(Account(), Model(CostClass.Unknown), true, null, QuotaConfidence.Unknown).Failure);
    }

    [Fact]
    public void DeniesProviderMismatchAndFutureValidationTimestamp()
    {
        Assert.Equal(AccountEligibilityFailure.ProviderMismatch,
            _policy.Evaluate(Account(), "another-provider", true, Model(CostClass.FreeVerified), null, QuotaConfidence.Unknown, Now).Failure);
        Assert.Equal(AccountEligibilityFailure.AccountValidationExpired,
            Evaluate(Account(validated: Now.AddMinutes(1)), Model(CostClass.FreeVerified), true, null, QuotaConfidence.Unknown).Failure);
    }

    private AccountEligibilityDecision Evaluate(ProviderAccount account, ModelDescriptor model,
        bool credential, int? quota, QuotaConfidence confidence) =>
        _policy.Evaluate(account, "sample-provider", credential, model, quota, confidence, Now);

    private static ProviderAccount Account(
        EntitlementState entitlement = EntitlementState.Free,
        BillingState billing = BillingState.NoBillingMethod,
        ProviderConnectionState state = ProviderConnectionState.Connected,
        DateTimeOffset? validated = null, bool unvalidated = false) =>
        new(Guid.NewGuid(), "sample-provider", "Test account", ProviderAuthKind.ApiKey, state,
            entitlement, billing, "vault-ref-123", Now.AddDays(-2), Now.AddHours(-1), unvalidated ? null : validated ?? Now.AddHours(-1));

    private static ModelDescriptor Model(CostClass cost) =>
        new("sample-provider", "sample-model", "Sample model",
            new ModelCapabilities(true, true, true, false, false, false, 8192), cost);
}
