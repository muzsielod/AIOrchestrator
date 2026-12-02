using System.Net;
using System.Text;
using System.Text.Json;
using AIOrchestrator.Application.Execution;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Execution;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Core.Routing;
using AIOrchestrator.Core.Security;
using AIOrchestrator.Infrastructure.Providers;
using Xunit;

namespace AIOrchestrator.Core.Tests.Application;

public sealed class OpenRouterWaitDependencyProbeTests
{
    private const string ModelId = "test-provider/model-name:free";
    private const string ApiKey = "test-openrouter-key";

    private const string ModelJson = """
        {
          "data": [
            {
              "id": "test-provider/model-name:free",
              "name": "Model Name Free",
              "architecture": {
                "input_modalities": ["text"],
                "output_modalities": ["text"]
              },
              "pricing": {
                "prompt": "0",
                "completion": "0",
                "request": "0"
              },
              "supported_parameters": ["max_tokens", "structured_outputs"],
              "context_length": 8192
            }
          ]
        }
        """;

    [Fact]
    public async Task AvailableProbeRevalidatesExactAccountModelAndVerifiedQuotaWithoutInferencePost()
    {
        var fixture = await CreateFixtureAsync();
        using (fixture.Provider)
        {
            var dependencyId = OpenRouterWaitDependencyProbe.ForAccountModel(fixture.Account, ModelId);
            Assert.Contains(fixture.Account.AccountId.ToString("N"), dependencyId, StringComparison.Ordinal);
            Assert.DoesNotContain(ModelId, dependencyId, StringComparison.Ordinal);
            Assert.DoesNotContain(fixture.Account.SecretReferenceId, dependencyId, StringComparison.Ordinal);

            fixture.Handler.Requests.Clear();
            var probe = new OpenRouterWaitDependencyProbe(
                fixture.Accounts,
                new FixedCredentialAvailability(true),
                fixture.Provider,
                () => true);

            var result = await probe.CheckAsync(CreateWaitingTask(dependencyId), CancellationToken.None);

            Assert.Equal(DependencyAvailability.Available, result.Availability);
            Assert.Null(result.DiagnosticCode);
            Assert.All(fixture.Handler.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
            Assert.Contains(fixture.Handler.Requests, request => request.Uri.AbsolutePath == "/api/v1/key");
            Assert.Contains(fixture.Handler.Requests, request => request.Uri.AbsolutePath == "/api/v1/models");
        }
    }

    [Fact]
    public async Task MissingSessionConsentStopsBeforeAccountOrProviderProbe()
    {
        var fixture = await CreateFixtureAsync();
        using (fixture.Provider)
        {
            fixture.Handler.Requests.Clear();
            var credentialProbe = new FixedCredentialAvailability(true);
            var probe = new OpenRouterWaitDependencyProbe(
                fixture.Accounts, credentialProbe, fixture.Provider, () => false);

            var result = await probe.CheckAsync(
                CreateWaitingTask(OpenRouterWaitDependencyProbe.ForAccountModel(fixture.Account, ModelId)),
                CancellationToken.None);

            Assert.Equal(DependencyAvailability.RequiresUserAction, result.Availability);
            Assert.Equal(OpenRouterWaitDependencyProbe.SessionConsentRequiredCode, result.DiagnosticCode);
            Assert.Equal(0, credentialProbe.CallCount);
            Assert.Empty(fixture.Handler.Requests);
        }
    }

    [Fact]
    public async Task ReplacedAccountCredentialReferenceCannotResumeOldWait()
    {
        var fixture = await CreateFixtureAsync();
        using (fixture.Provider)
        {
            var oldDependency = OpenRouterWaitDependencyProbe.ForAccountModel(fixture.Account, ModelId);
            await fixture.Accounts.SaveAsync(
                fixture.Account with { SecretReferenceId = "vault-ref-replacement-456" },
                CancellationToken.None);
            fixture.Handler.Requests.Clear();

            var probe = new OpenRouterWaitDependencyProbe(
                fixture.Accounts,
                new FixedCredentialAvailability(true),
                fixture.Provider,
                () => true);

            var result = await probe.CheckAsync(CreateWaitingTask(oldDependency), CancellationToken.None);

            Assert.Equal(DependencyAvailability.RequiresUserAction, result.Availability);
            Assert.Equal("openrouter_account_or_credential_changed", result.DiagnosticCode);
            Assert.Empty(fixture.Handler.Requests);
        }
    }

    [Fact]
    public async Task NonFreeTierAccountCannotResumeEvenWithAnExactFreeCatalogModel()
    {
        var fixture = await CreateFixtureAsync(isFreeTier: false);
        using (fixture.Provider)
        {
            var probe = new OpenRouterWaitDependencyProbe(
                fixture.Accounts,
                new FixedCredentialAvailability(true),
                fixture.Provider,
                () => true);

            var result = await probe.CheckAsync(
                CreateWaitingTask(OpenRouterWaitDependencyProbe.ForAccountModel(fixture.Account, ModelId)),
                CancellationToken.None);

            Assert.Equal(DependencyAvailability.RequiresUserAction, result.Availability);
            Assert.Equal("openrouter_free_tier_no_longer_verified", result.DiagnosticCode);
            Assert.DoesNotContain(fixture.Handler.Requests, request => request.Method == HttpMethod.Post);
        }
    }

    [Fact]
    public async Task ZeroDailyAllowanceIsTemporarilyUnavailableNotAnInferencePermission()
    {
        var fixture = await CreateFixtureAsync(remainingRequests: 0);
        using (fixture.Provider)
        {
            var probe = new OpenRouterWaitDependencyProbe(
                fixture.Accounts,
                new FixedCredentialAvailability(true),
                fixture.Provider,
                () => true);

            var result = await probe.CheckAsync(
                CreateWaitingTask(OpenRouterWaitDependencyProbe.ForAccountModel(fixture.Account, ModelId)),
                CancellationToken.None);

            Assert.Equal(DependencyAvailability.TemporarilyUnavailable, result.Availability);
            Assert.Equal("openrouter_free_quota_exhausted", result.DiagnosticCode);
            Assert.DoesNotContain(fixture.Handler.Requests, request => request.Method == HttpMethod.Post);
        }
    }

    [Fact]
    public async Task CloudCheckpointBindsExactAccountCredentialAndModelWithoutStoringRawKey()
    {
        var account = CreateAccount();
        var store = new MemoryCheckpointStore();
        var service = new OpenRouterTaskCheckpointService(store);
        var request = new ProviderRequest(ModelId, "system", "sensitive prompt", [], 128, JsonMode: true);

        var proposal = await service.CreateWaitProposalAsync(
            Guid.NewGuid(),
            new TaskRequirements(false, false, false, null, "chat"),
            request,
            UsagePolicyMode.FreeOnly,
            WaitReason.ProviderRateLimit,
            new LlmWaitSuggestion(TimeSpan.FromSeconds(75), "OpenRouter returned HTTP 429."),
            account,
            CancellationToken.None);

        Assert.Equal(OpenRouterWaitDependencyProbe.ForAccountModel(account, ModelId), proposal.DependencyId);
        Assert.Equal(store.Reference, proposal.CheckpointReferenceId);
        Assert.DoesNotContain(ApiKey, Encoding.UTF8.GetString(store.Payload!));
        using var document = JsonDocument.Parse(store.Payload!);
        var checkpoint = document.RootElement;
        Assert.Equal(OpenRouterProvider.ProviderIdValue, checkpoint.GetProperty("ProviderId").GetString());
        Assert.Equal(account.AccountId, checkpoint.GetProperty("AccountId").GetGuid());
        Assert.Equal(account.SecretReferenceId, checkpoint.GetProperty("CredentialReferenceId").GetString());
        Assert.Equal(ModelId, checkpoint.GetProperty("Request").GetProperty("ModelId").GetString());
        Assert.Equal("sensitive prompt", checkpoint.GetProperty("Request").GetProperty("UserPrompt").GetString());
    }

    [Fact]
    public async Task CloudCheckpointRejectsNonFreeAccountAndPaidOrNonStructuredRequestBeforePersisting()
    {
        var store = new MemoryCheckpointStore();
        var service = new OpenRouterTaskCheckpointService(store);
        var freeAccount = CreateAccount();
        var requirements = new TaskRequirements(false, false, false, null, "chat");
        var suggestion = new LlmWaitSuggestion(TimeSpan.FromMinutes(1), "Rate limited.");

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.CreateWaitProposalAsync(
                Guid.NewGuid(), requirements,
                new ProviderRequest(ModelId, "", "prompt", [], 64, JsonMode: true),
                UsagePolicyMode.FreeOnly, WaitReason.ProviderRateLimit, suggestion,
                freeAccount with { Entitlement = EntitlementState.Unknown, Billing = BillingState.Unknown },
                CancellationToken.None));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.CreateWaitProposalAsync(
                Guid.NewGuid(), requirements,
                new ProviderRequest("test-provider/model-name", "", "prompt", [], 64, JsonMode: true),
                UsagePolicyMode.FreeOnly, WaitReason.ProviderRateLimit, suggestion,
                freeAccount, CancellationToken.None));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateWaitProposalAsync(
                Guid.NewGuid(), requirements,
                new ProviderRequest(ModelId, "", "prompt", [], 64, JsonMode: false),
                UsagePolicyMode.FreeOnly, WaitReason.ProviderRateLimit, suggestion,
                freeAccount, CancellationToken.None));

        Assert.Null(store.Payload);
    }

    private static WaitingTask CreateWaitingTask(string dependencyId) =>
        new(Guid.NewGuid(), Guid.NewGuid(), WaitReason.ProviderRateLimit,
            dependencyId, null, DateTimeOffset.UtcNow, 0, 20, WaitState.Waiting,
            Guid.NewGuid().ToString("N"), null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);

    private static ProviderAccount CreateAccount() => new(
        Guid.NewGuid(),
        OpenRouterProvider.ProviderIdValue,
        "OpenRouter Free account",
        ProviderAuthKind.ApiKey,
        ProviderConnectionState.Connected,
        EntitlementState.Free,
        BillingState.FreeAllowance,
        "vault-ref-opaque-123",
        DateTimeOffset.UtcNow,
        DateTimeOffset.UtcNow,
        DateTimeOffset.UtcNow);

    private static async Task<Fixture> CreateFixtureAsync(
        bool isFreeTier = true,
        int remainingRequests = 47)
    {
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var account = CreateAccount();
        await secrets.StoreAsync(ApiKey, "unused", CancellationToken.None);
        secrets.Set(account.SecretReferenceId, ApiKey);
        await accounts.SaveAsync(account, CancellationToken.None);
        var handler = new ProbeHandler(isFreeTier, remainingRequests);
        var provider = new OpenRouterProvider(accounts, secrets, handler);
        return new Fixture(accounts, secrets, account, handler, provider);
    }

    private sealed record Fixture(
        FakeAccountStore Accounts,
        FakeSecretStore Secrets,
        ProviderAccount Account,
        ProbeHandler Handler,
        OpenRouterProvider Provider);

    private sealed class FixedCredentialAvailability(bool available) : IProviderCredentialAvailabilityProbe
    {
        public int CallCount { get; private set; }

        public Task<bool> IsAvailableAsync(ProviderAccount account, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(available);
        }
    }

    private sealed class ProbeHandler(bool isFreeTier, int remainingRequests) : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri Uri)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri!));
            if (request.RequestUri!.AbsolutePath.EndsWith("/key", StringComparison.Ordinal))
            {
                var used = 50 - remainingRequests;
                var body = JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["data"] = new Dictionary<string, object>
                    {
                        ["is_free_tier"] = isFreeTier,
                        ["free_model_daily_requests"] = new Dictionary<string, int>
                        {
                            ["limit"] = 50,
                            ["used"] = used,
                            ["remaining"] = remainingRequests
                        }
                    }
                });
                return Task.FromResult(Json(HttpStatusCode.OK, body));
            }

            if (request.RequestUri.AbsolutePath.EndsWith("/models", StringComparison.Ordinal))
                return Task.FromResult(Json(HttpStatusCode.OK, ModelJson));

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
    }

    private sealed class FakeAccountStore : IProviderAccountStore
    {
        private readonly Dictionary<Guid, ProviderAccount> _accounts = [];

        public Task<IReadOnlyList<ProviderAccount>> GetAllAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ProviderAccount>>(_accounts.Values.ToArray());

        public Task<ProviderAccount?> GetAsync(Guid accountId, CancellationToken cancellationToken) =>
            Task.FromResult(_accounts.GetValueOrDefault(accountId));

        public Task SaveAsync(ProviderAccount account, CancellationToken cancellationToken)
        {
            _accounts[account.AccountId] = account;
            return Task.CompletedTask;
        }

        public Task<bool> DeleteAsync(Guid accountId, CancellationToken cancellationToken) =>
            Task.FromResult(_accounts.Remove(accountId));
    }

    private sealed class FakeSecretStore : ISecretStore
    {
        private readonly Dictionary<string, string> _secrets = new(StringComparer.Ordinal);

        public void Set(string referenceId, string value) => _secrets[referenceId] = value;

        public Task<string> StoreAsync(string secret, CancellationToken cancellationToken)
        {
            var reference = Guid.NewGuid().ToString("N");
            _secrets[reference] = secret;
            return Task.FromResult(reference);
        }

        public Task<string?> RetrieveAsync(string referenceId, CancellationToken cancellationToken) =>
            Task.FromResult(_secrets.GetValueOrDefault(referenceId));

        public Task DeleteAsync(string referenceId, CancellationToken cancellationToken)
        {
            _secrets.Remove(referenceId);
            return Task.CompletedTask;
        }
    }

    private sealed class MemoryCheckpointStore : ITaskCheckpointStore
    {
        public string Reference { get; } = Guid.NewGuid().ToString("N");
        public byte[]? Payload { get; private set; }

        public Task<string> SaveAsync(ReadOnlyMemory<byte> checkpoint, CancellationToken cancellationToken)
        {
            Payload = checkpoint.ToArray();
            return Task.FromResult(Reference);
        }

        public Task<byte[]?> LoadAsync(string referenceId, CancellationToken cancellationToken) =>
            Task.FromResult(Payload?.ToArray());

        public Task DeleteAsync(string referenceId, CancellationToken cancellationToken)
        {
            if (string.Equals(referenceId, Reference, StringComparison.Ordinal))
                Payload = null;
            return Task.CompletedTask;
        }
    }
}
