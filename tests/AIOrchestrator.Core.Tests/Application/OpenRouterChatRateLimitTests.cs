using System.Net;
using AIOrchestrator.Application.Execution;
using AIOrchestrator.Application.Providers;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Approvals;
using AIOrchestrator.Core.Execution;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Core.Routing;
using AIOrchestrator.Core.Security;
using AIOrchestrator.Infrastructure.Providers;
using Xunit;

namespace AIOrchestrator.Core.Tests.Application;

public sealed class OpenRouterChatRateLimitTests
{
    [Fact]
    public async Task Http429ReturnsAWaitProposalBoundToTheActualValidatedAccountAndModel()
    {
        var account = new ProviderAccount(
            Guid.NewGuid(),
            OpenRouterProvider.ProviderIdValue,
            "Test OpenRouter account",
            ProviderAuthKind.ApiKey,
            ProviderConnectionState.Connected,
            EntitlementState.Free,
            BillingState.FreeAllowance,
            "vault-ref-openrouter-123",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
        var provider = new RateLimitedAccountBoundProvider(account);
        var accounts = new FakeAccountStore(account);
        var credentials = new FixedCredentialAvailability();
        var registry = new ProviderRegistry();
        registry.Register(provider);
        var catalog = new FixedCatalog(CreateCandidate(account));
        var tasks = new LocalTaskExecutionService(
            catalog,
            new DefaultProviderRouter(),
            new ProviderInvocationCoordinator(registry, new InMemoryApprovalService(), accounts, credentials));
        var chat = new ChatTaskService(catalog, tasks);
        const string modelId = "test-provider/model-name:free";
        var request = new ProviderRequest(modelId, "system", "prompt", [], 64, JsonMode: true);

        var response = await chat.ExecuteAsync(
            request, CancellationToken.None, requiredProviderId: OpenRouterProvider.ProviderIdValue);

        Assert.True(response.IsStructured);
        Assert.Empty(response.Text);
        Assert.NotNull(response.WaitSuggestion);
        Assert.Equal(TimeSpan.FromSeconds(75), response.WaitSuggestion.SuggestedDelay);
        Assert.Equal(WaitReason.ProviderRateLimit, response.WaitReason);
        Assert.Equal(OpenRouterProvider.ProviderIdValue, response.ProviderId);
        Assert.Equal(modelId, response.ModelId);
        Assert.Equal(account.AccountId, response.ProviderAccountId);
        Assert.Equal(account.SecretReferenceId, response.CredentialReferenceId);
        Assert.Equal(account.AccountId, provider.LastAccountId);
        Assert.Equal(1, provider.InvocationCount);
        Assert.Equal(1, credentials.CallCount);
    }

    private static ProviderCandidate CreateCandidate(ProviderAccount account)
    {
        const string modelId = "test-provider/model-name:free";
        var evidence = new ProviderQuotaEvidence(
            account.AccountId,
            OpenRouterProvider.ProviderIdValue,
            modelId,
            47,
            QuotaConfidence.Verified,
            DateTimeOffset.UtcNow,
            null,
            "https://openrouter.ai/docs/api/api-reference/api-keys/get-current-api-key",
            true);
        return new ProviderCandidate(
            new ModelDescriptor(
                OpenRouterProvider.ProviderIdValue,
                modelId,
                "OpenRouter · Test Free",
                new ModelCapabilities(true, true, true, false, false, false, 8192),
                CostClass.FreeTierWithLimits),
            ProviderHealth.Available,
            CredentialAvailable: true,
            UserEnabled: true,
            CapabilityFit: true,
            RemainingQuota: evidence.RemainingQuota,
            QuotaConfidence.Verified)
        {
            Origin = ProviderCandidateOrigin.ConnectedAccount,
            Account = account,
            QuotaEvidence = evidence
        };
    }

    private sealed class FixedCatalog(ProviderCandidate candidate) : IProviderCandidateCatalog
    {
        public Task<IReadOnlyList<ProviderCandidate>> GetCandidatesAsync(
            TaskRequirements requirements,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ProviderCandidate>>([candidate]);

        public bool IsCandidateDispatchAuthorized(ProviderCandidate candidate) => true;
    }

    private sealed class FixedCredentialAvailability : IProviderCredentialAvailabilityProbe
    {
        public int CallCount { get; private set; }

        public Task<bool> IsAvailableAsync(ProviderAccount account, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(true);
        }
    }

    private sealed class FakeAccountStore(ProviderAccount account) : IProviderAccountStore
    {
        private ProviderAccount _account = account;

        public Task<IReadOnlyList<ProviderAccount>> GetAllAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ProviderAccount>>([_account]);

        public Task<ProviderAccount?> GetAsync(Guid accountId, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderAccount?>(_account.AccountId == accountId ? _account : null);

        public Task SaveAsync(ProviderAccount value, CancellationToken cancellationToken)
        {
            if (value.AccountId != _account.AccountId)
                throw new InvalidOperationException("Unexpected account");
            _account = value;
            return Task.CompletedTask;
        }

        public Task<bool> DeleteAsync(Guid accountId, CancellationToken cancellationToken)
        {
            if (_account.AccountId != accountId)
                return Task.FromResult(false);
            _account = _account with { ConnectionState = ProviderConnectionState.Expired };
            return Task.FromResult(true);
        }
    }

    private sealed class RateLimitedAccountBoundProvider(ProviderAccount expectedAccount) :
        IAiProvider,
        IAccountBoundAiProvider,
        IProviderQuotaEvidenceSource
    {
        public int InvocationCount { get; private set; }
        public Guid? LastAccountId { get; private set; }
        public string ProviderId => OpenRouterProvider.ProviderIdValue;
        public IReadOnlyList<ProviderAuthOption> SupportedAuthentication { get; } =
        [
            new ProviderAuthOption(
                ProviderAuthKind.ApiKey,
                "OpenRouter API key",
                true,
                OpenRouterProvider.KeyDocumentationUri)
        ];

        public Task<IReadOnlyList<ModelDescriptor>> GetModelsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ModelDescriptor>>(
            [
                new ModelDescriptor(
                    ProviderId,
                    "test-provider/model-name:free",
                    "OpenRouter · Test Free",
                    new ModelCapabilities(true, true, true, false, false, false, 8192),
                    CostClass.FreeTierWithLimits)
            ]);

        public Task<ProviderStatus> CheckHealthAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderStatus(ProviderHealth.Available, DateTimeOffset.UtcNow, null));

        public Task<ProviderQuotaEvidence?> GetQuotaEvidenceAsync(
            ProviderAccount account,
            string modelId,
            CancellationToken cancellationToken)
        {
            Assert.Equal(expectedAccount.AccountId, account.AccountId);
            Assert.Equal(expectedAccount.SecretReferenceId, account.SecretReferenceId);
            Assert.Equal("test-provider/model-name:free", modelId);
            return Task.FromResult<ProviderQuotaEvidence?>(new ProviderQuotaEvidence(
                account.AccountId,
                ProviderId,
                modelId,
                47,
                QuotaConfidence.Verified,
                DateTimeOffset.UtcNow,
                null,
                "https://openrouter.ai/docs/api/api-reference/api-keys/get-current-api-key",
                true));
        }

        public IAsyncEnumerable<string> StreamAsync(ProviderRequest request, CancellationToken cancellationToken) =>
            throw new UnauthorizedAccessException("Account-bound invocation is required.");

        public IAsyncEnumerable<string> StreamAsync(
            ProviderRequest request,
            ProviderAccount account,
            CancellationToken cancellationToken)
        {
            if (account.AccountId != expectedAccount.AccountId ||
                !string.Equals(account.SecretReferenceId, expectedAccount.SecretReferenceId, StringComparison.Ordinal))
                throw new UnauthorizedAccessException("The selected account changed.");
            LastAccountId = account.AccountId;
            InvocationCount++;
            return RateLimit(cancellationToken);
        }

        private async IAsyncEnumerable<string> RateLimit(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            throw new ProviderInvocationException(
                ProviderId,
                ProviderDispatchState.ResponseReceived,
                ProviderInvocationFailureKind.RateLimited,
                "rate-limited",
                "OpenRouter returned HTTP 429.",
                TimeSpan.FromSeconds(75));
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }
    }
}
