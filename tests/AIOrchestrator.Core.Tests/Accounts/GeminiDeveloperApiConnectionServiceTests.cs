using System.Net;
using AIOrchestrator.Application.Accounts;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Infrastructure.Providers;
using Xunit;

namespace AIOrchestrator.Core.Tests.Accounts;

public sealed class GeminiDeveloperApiConnectionServiceTests
{
    [Fact]
    public async Task ConnectStoresApiKeyAndUsesReadOnlyModelListWithoutGrantingFreeEntitlement()
    {
        const string apiKey = "test-gemini-api-key";
        var handlers = new List<CatalogHandler>();
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var service = new GeminiDeveloperApiConnectionService(
            accounts, secrets, () =>
            {
                var handler = new CatalogHandler(HttpStatusCode.OK, CatalogJson);
                handlers.Add(handler);
                return handler;
            });

        var result = await service.ConnectAsync(apiKey, CancellationToken.None);

        Assert.Single(result.Models);
        Assert.Equal("models/gemini-3.8-flash", result.Models[0].ModelId);
        Assert.Equal(CostClass.Unknown, result.Models[0].CostClass);
        Assert.Equal(ProviderId, result.Account.ProviderId);
        Assert.Equal(ProviderAuthKind.ApiKey, result.Account.AuthenticationKind);
        Assert.Equal(EntitlementState.Unknown, result.Account.Entitlement);
        Assert.Equal(BillingState.Unknown, result.Account.Billing);
        Assert.Equal(ProviderConnectionState.Connected, result.Account.ConnectionState);
        Assert.Single(accounts.Items);
        Assert.Equal(apiKey, await secrets.RetrieveAsync(result.Account.SecretReferenceId, CancellationToken.None));

        var request = Assert.Single(handlers).LastRequest;
        Assert.NotNull(request);
        Assert.Equal(HttpMethod.Get, request!.Method);
        Assert.Equal("/v1beta/models", request.RequestUri!.AbsolutePath);
        Assert.DoesNotContain(apiKey, request.RequestUri.ToString());
        Assert.Equal(apiKey, request.Headers.GetValues("x-goog-api-key").Single());

        var inferenceHandler = new CatalogHandler(HttpStatusCode.OK,
            """{"candidates":[{"content":{"parts":[{"text":"hello from Gemini"}]}}],"usageMetadata":{"promptTokenCount":3,"candidatesTokenCount":4}}""");
        using var provider = new GeminiDeveloperApiProvider(
            _ => Task.FromResult<string?>(apiKey), inferenceHandler);
        var requestModel = new ProviderRequest(result.Models[0].ModelId, "system", "hello", [], 128);
        var chunks = new List<string>();
        await foreach (var chunk in provider.StreamAsync(requestModel, CancellationToken.None))
            chunks.Add(chunk);

        Assert.Equal(["hello from Gemini"], chunks);
        Assert.Equal(HttpMethod.Post, inferenceHandler.LastRequest!.Method);
        Assert.Equal("/v1beta/models/gemini-3.8-flash:generateContent", inferenceHandler.LastRequest.RequestUri!.AbsolutePath);
        Assert.Equal(apiKey, inferenceHandler.LastRequest.Headers.GetValues("x-goog-api-key").Single());
        Assert.Contains("system", inferenceHandler.LastRequestBody);
        Assert.Contains("hello", inferenceHandler.LastRequestBody);
        Assert.DoesNotContain(apiKey, inferenceHandler.LastRequestBody);
    }

    [Fact]
    public async Task RejectedApiKeyIsNotPersistedAndLeavesNoAccount()
    {
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var service = new GeminiDeveloperApiConnectionService(
            accounts, secrets, () => new CatalogHandler(HttpStatusCode.Forbidden, "{}"));

        await Assert.ThrowsAsync<GeminiDeveloperApiException>(() =>
            service.ConnectAsync("invalid-key", CancellationToken.None));

        Assert.Empty(accounts.Items);
        Assert.Empty(secrets.Items);
    }

    [Fact]
    public async Task DisconnectRemovesAccountAndCredential()
    {
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var service = new GeminiDeveloperApiConnectionService(
            accounts, secrets, () => new CatalogHandler(HttpStatusCode.OK, CatalogJson));
        var connected = await service.ConnectAsync("test-key", CancellationToken.None);

        await service.DisconnectAsync(CancellationToken.None);

        Assert.Empty(accounts.Items);
        Assert.Empty(secrets.Items);
        Assert.Null(await service.GetConnectedAccountAsync(CancellationToken.None));
        Assert.NotNull(connected.Account.SecretReferenceId);
    }

    [Fact]
    public async Task ReconnectingReplacesExistingApiKeyWithoutCreatingDuplicateAccount()
    {
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var service = new GeminiDeveloperApiConnectionService(
            accounts, secrets, () => new CatalogHandler(HttpStatusCode.OK, CatalogJson));
        var first = await service.ConnectAsync("first-key", CancellationToken.None);
        var second = await service.ConnectAsync("second-key", CancellationToken.None);

        Assert.Single(accounts.Items);
        Assert.Equal(first.Account.AccountId, second.Account.AccountId);
        Assert.NotEqual(first.Account.SecretReferenceId, second.Account.SecretReferenceId);
        Assert.Null(await secrets.RetrieveAsync(first.Account.SecretReferenceId, CancellationToken.None));
        Assert.Equal("second-key", await secrets.RetrieveAsync(second.Account.SecretReferenceId, CancellationToken.None));
        Assert.Equal(EntitlementState.Unknown, second.Account.Entitlement);
        Assert.Equal(BillingState.Unknown, second.Account.Billing);
    }

    private const string ProviderId = GeminiDeveloperApiConnectionService.ProviderId;
    private const string CatalogJson = """
        {
          "models": [
            {
              "name": "models/gemini-3.8-flash",
              "displayName": "Gemini 3.8 Flash",
              "inputTokenLimit": 100000,
              "supportedGenerationMethods": ["generateContent", "countTokens"]
            },
            {
              "name": "models/text-embedding",
              "displayName": "Text Embedding",
              "supportedGenerationMethods": ["embedContent"]
            }
          ]
        }
        """;

    private sealed class CatalogHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public string LastRequestBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            LastRequestBody = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(body)
            };
        }
    }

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
