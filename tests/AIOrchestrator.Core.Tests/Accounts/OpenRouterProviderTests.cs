using System.Net;
using System.Text.Json;
using AIOrchestrator.Application.Accounts;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Execution;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Infrastructure.Providers;
using Xunit;

namespace AIOrchestrator.Core.Tests.Accounts;

public sealed class OpenRouterProviderTests
{
    private const string ApiKeyJson = """
        {
          "data": {
            "is_free_tier": true,
            "free_model_daily_requests": { "limit": 50, "used": 3, "remaining": 47 }
          }
        }
        """;

    private const string PaidCreditKeyJson = """
        {
          "data": {
            "is_free_tier": false,
            "free_model_daily_requests": { "limit": 50, "used": 3, "remaining": 47 }
          }
        }
        """;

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
              "supported_parameters": ["max_tokens"],
              "context_length": 8192
            },
            {
              "id": "openrouter/free",
              "name": "Dynamic free alias",
              "architecture": {
                "input_modalities": ["text"],
                "output_modalities": ["text"]
              },
              "pricing": {
                "prompt": "0",
                "completion": "0",
                "request": "0"
              },
              "context_length": 8192
            }
          ]
        }
        """;

    private const string ZeroPricedEndpointJson = """
        {
          "data": {
            "endpoints": [
              {
                "tag": "provider-a",
                "provider_name": "Provider A",
                "pricing": {
                  "prompt": "0",
                  "completion": "0",
                  "request": "0"
                },
                "supported_parameters": ["max_tokens"],
                "status": 0
              },
              {
                "tag": "provider-paid",
                "provider_name": "Provider Paid",
                "pricing": {
                  "prompt": "0.000001",
                  "completion": "0",
                  "request": "0"
                },
                "status": 0
              }
            ]
          }
        }
        """;

    [Fact]
    public async Task ConnectStoresCredentialAndUsesOnlyReadOnlyMetadataEndpoints()
    {
        const string apiKey = "openrouter-test-key";
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var handler = new OpenRouterHandler();
        using var provider = new OpenRouterProvider(accounts, secrets, handler);
        var connection = new OpenRouterApiConnectionService(accounts, secrets, provider);

        var result = await connection.ConnectAsync(apiKey, CancellationToken.None);

        Assert.Equal(OpenRouterApiConnectionService.ProviderId, result.Account.ProviderId);
        Assert.Equal(ProviderConnectionState.Connected, result.Account.ConnectionState);
        Assert.Equal(ProviderAuthKind.ApiKey, result.Account.AuthenticationKind);
        Assert.Equal(EntitlementState.Free, result.Account.Entitlement);
        Assert.Equal(BillingState.FreeAllowance, result.Account.Billing);
        Assert.Equal(47, result.Inspection.KeyUsage.RemainingFreeModelRequests);
        var model = Assert.Single(result.Inspection.Models);
        Assert.Equal("test-provider/model-name:free", model.ModelId);
        Assert.Equal(CostClass.FreeTierWithLimits, model.CostClass);
        Assert.Equal(apiKey, await secrets.RetrieveAsync(result.Account.SecretReferenceId, CancellationToken.None));

        Assert.All(handler.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
        Assert.DoesNotContain(handler.Requests, request =>
            request.Uri.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal));
    }

    [Fact]
    public async Task QuotaEvidenceIsVerifiedAndBoundToExactAccountAndModel()
    {
        var (provider, accounts, _, account, handler) = await CreateConnectedProviderAsync();
        using (provider)
        {
            handler.Requests.Clear();
            var evidence = await provider.GetQuotaEvidenceAsync(
                account, "test-provider/model-name:free", CancellationToken.None);

            Assert.NotNull(evidence);
            Assert.Equal(account.AccountId, evidence.AccountId);
            Assert.Equal(OpenRouterProvider.ProviderIdValue, evidence.ProviderId);
            Assert.Equal("test-provider/model-name:free", evidence.ModelId);
            Assert.Equal(47, evidence.RemainingQuota);
            Assert.Equal(QuotaConfidence.Verified, evidence.Confidence);
            Assert.True(evidence.IsOfficiallyDocumented);
            Assert.Equal("https", new Uri(evidence.EvidenceUri).Scheme);
            Assert.Equal("/api/v1/key", Assert.Single(handler.Requests).Uri.AbsolutePath);
            Assert.NotNull(await accounts.GetAsync(account.AccountId, CancellationToken.None));
        }
    }

    [Fact]
    public async Task StreamingUsesOnlyZeroPricedProvidersAndDisablesProviderFallbacks()
    {
        var (provider, _, _, account, handler) = await CreateConnectedProviderAsync();
        using (provider)
        {
            handler.Requests.Clear();
            var request = new ProviderRequest(
                "test-provider/model-name:free",
                "You are a test assistant.",
                "Answer with one word.",
                [],
                MaxOutputTokens: 128,
                JsonMode: true);

            var chunks = new List<string>();
            await foreach (var chunk in provider.StreamAsync(request, account, CancellationToken.None))
                chunks.Add(chunk);

            Assert.Equal(new[] { "hello" }, chunks);
            var post = Assert.Single(handler.Requests.Where(item => item.Method == HttpMethod.Post));
            using var body = JsonDocument.Parse(post.Body);
            var root = body.RootElement;
            Assert.Equal("test-provider/model-name:free", root.GetProperty("model").GetString());
            var upstream = root.GetProperty("provider");
            Assert.Equal("provider-a", Assert.Single(upstream.GetProperty("only").EnumerateArray()).GetString());
            Assert.False(upstream.GetProperty("allow_fallbacks").GetBoolean());
            Assert.Equal("json_object", root.GetProperty("response_format").GetProperty("type").GetString());
            Assert.DoesNotContain("openrouter/free", post.Body);
        }
    }

    [Fact]
    public async Task KeyWithoutFreeTierFlagCannotInvokeEvenWhenFreeModelQuotaIsPositive()
    {
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var handler = new OpenRouterHandler(isFreeTier: false);
        using var provider = new OpenRouterProvider(accounts, secrets, handler);
        var connection = new OpenRouterApiConnectionService(accounts, secrets, provider);
        var result = await connection.ConnectAsync("paid-or-unknown-key", CancellationToken.None);

        Assert.Equal(EntitlementState.Unknown, result.Account.Entitlement);
        Assert.Equal(BillingState.Unknown, result.Account.Billing);

        handler.Requests.Clear();
        var request = new ProviderRequest(
            "test-provider/model-name:free", "", "prompt", [], 64);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
        {
            await foreach (var _ in provider.StreamAsync(request, result.Account, CancellationToken.None)) { }
        });

        Assert.DoesNotContain(handler.Requests, item => item.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task PaidUpstreamEndpointIsExcludedEvenWhenModelLevelPriceIsZero()
    {
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var handler = new OpenRouterHandler(allEndpointsZeroPriced: false);
        using var provider = new OpenRouterProvider(accounts, secrets, handler);
        var connection = new OpenRouterApiConnectionService(accounts, secrets, provider);

        var result = await connection.ConnectAsync("free-tier-key", CancellationToken.None);

        Assert.Empty(result.Inspection.Models);
        Assert.DoesNotContain(handler.Requests, item => item.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task ReplacedCredentialReferenceRejectsStaleAccountSnapshot()
    {
        var (provider, accounts, secrets, account, handler) = await CreateConnectedProviderAsync();
        using (provider)
        {
            var replacementReference = await secrets.StoreAsync("replacement-key", CancellationToken.None);
            await accounts.SaveAsync(account with { SecretReferenceId = replacementReference }, CancellationToken.None);
            handler.Requests.Clear();

            await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            {
                await foreach (var _ in provider.StreamAsync(
                    new ProviderRequest("test-provider/model-name:free", "", "prompt", [], 64),
                    account,
                    CancellationToken.None)) { }
            });

            Assert.Empty(handler.Requests);
        }
    }

    private static async Task<(OpenRouterProvider Provider, FakeAccountStore Accounts, FakeSecretStore Secrets, ProviderAccount Account, OpenRouterHandler Handler)>
        CreateConnectedProviderAsync(bool isFreeTier = true)
    {
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var handler = new OpenRouterHandler(isFreeTier: isFreeTier);
        var provider = new OpenRouterProvider(accounts, secrets, handler);
        var connection = new OpenRouterApiConnectionService(accounts, secrets, provider);
        var result = await connection.ConnectAsync("test-openrouter-key", CancellationToken.None);
        return (provider, accounts, secrets, result.Account, handler);
    }

    private sealed class OpenRouterHandler(
        bool isFreeTier = true,
        bool allEndpointsZeroPriced = true) : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new CapturedRequest(
                request.Method,
                request.RequestUri!,
                body,
                request.Headers.Authorization?.ToString()));

            if (request.RequestUri!.AbsolutePath.EndsWith("/key", StringComparison.Ordinal))
            {
                return Json(isFreeTier ? ApiKeyJson : PaidCreditKeyJson);
            }

            if (request.RequestUri.AbsolutePath.EndsWith("/models", StringComparison.Ordinal))
                return Json(ModelJson);

            if (request.RequestUri.AbsolutePath.EndsWith("/endpoints", StringComparison.Ordinal))
            {
                if (allEndpointsZeroPriced)
                    return Json(ZeroPricedEndpointJson);
                const string paidEndpoint = """
                    {
                      "data": {
                        "endpoints": [
                          {
                            "tag": "provider-paid",
                            "provider_name": "Provider Paid",
                            "pricing": {
                              "prompt": "0.000001",
                              "completion": "0",
                              "request": "0"
                            }
                          }
                        ]
                      }
                    }
                    """;
                return Json(paidEndpoint);
            }

            if (request.Method == HttpMethod.Post &&
                request.RequestUri.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "data: {\"choices\":[{\"delta\":{\"content\":\"hello\"}}]}\n\n" +
                        "data: [DONE]\n\n",
                        System.Text.Encoding.UTF8,
                        "text/event-stream")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(content, System.Text.Encoding.UTF8, "application/json")
        };
    }

    private sealed record CapturedRequest(
        HttpMethod Method,
        Uri Uri,
        string Body,
        string? Authorization);

    private sealed class FakeAccountStore : IProviderAccountStore
    {
        public List<ProviderAccount> Items { get; } = [];

        public Task<IReadOnlyList<ProviderAccount>> GetAllAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ProviderAccount>>(Items.ToArray());

        public Task<ProviderAccount?> GetAsync(Guid accountId, CancellationToken cancellationToken) =>
            Task.FromResult(Items.SingleOrDefault(item => item.AccountId == accountId));

        public Task SaveAsync(ProviderAccount account, CancellationToken cancellationToken)
        {
            Items.RemoveAll(item => item.AccountId == account.AccountId);
            Items.Add(account);
            return Task.CompletedTask;
        }

        public Task<bool> DeleteAsync(Guid accountId, CancellationToken cancellationToken) =>
            Task.FromResult(Items.RemoveAll(item => item.AccountId == accountId) > 0);
    }

    private sealed class FakeSecretStore : ISecretStore
    {
        public Dictionary<string, string> Items { get; } = new(StringComparer.Ordinal);

        public Task<string> StoreAsync(string secret, CancellationToken cancellationToken)
        {
            var reference = Guid.NewGuid().ToString("N");
            Items.Add(reference, secret);
            return Task.FromResult(reference);
        }

        public Task<string?> RetrieveAsync(string referenceId, CancellationToken cancellationToken) =>
            Task.FromResult(Items.GetValueOrDefault(referenceId));

        public Task DeleteAsync(string referenceId, CancellationToken cancellationToken)
        {
            Items.Remove(referenceId);
            return Task.CompletedTask;
        }
    }
}
