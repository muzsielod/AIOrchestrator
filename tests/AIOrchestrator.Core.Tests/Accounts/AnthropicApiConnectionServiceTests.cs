using System.Net;
using AIOrchestrator.Application.Accounts;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Infrastructure.Providers;
using Xunit;

namespace AIOrchestrator.Core.Tests.Accounts;

public sealed class AnthropicApiConnectionServiceTests
{
    private const string CatalogJson = """
        {
          "data": [
            {
              "type": "model",
              "id": "claude-model-zeta",
              "display_name": "Claude Model Zeta",
              "created_at": "2026-10-15T00:00:00Z",
              "lifecycle": "active",
              "retires_at": null
            },
            {
              "type": "model",
              "id": "claude-model-alpha",
              "display_name": "Claude Model Alpha",
              "created_at": "2026-08-20T00:00:00Z",
              "lifecycle": "deprecated",
              "retires_at": "2027-05-01T00:00:00Z"
            }
          ],
          "first_id": "claude-model-zeta",
          "last_id": "claude-model-alpha",
          "has_more": false
        }
        """;

    [Fact]
    public async Task ConnectStoresKeyAndUsesOnlyVersionedReadOnlyModelsEndpoint()
    {
        const string apiKey = "test-anthropic-workspace-key";
        var handler = new CatalogHandler((HttpStatusCode.OK, CatalogJson));
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var service = new AnthropicApiConnectionService(accounts, secrets, () => handler);

        var result = await service.ConnectAsync(apiKey, CancellationToken.None);

        Assert.Equal(2, result.Models.Count);
        Assert.Equal("claude-model-zeta", result.Models[0].ModelId);
        Assert.Equal("Claude Model Zeta", result.Models[0].DisplayName);
        Assert.Equal("active", result.Models[0].Lifecycle);
        Assert.Equal("claude-model-alpha", result.Models[1].ModelId);
        Assert.Equal("deprecated", result.Models[1].Lifecycle);
        Assert.Equal("2027-05-01T00:00:00Z", result.Models[1].RetiresAt);
        Assert.Equal(AnthropicApiConnectionService.ProviderId, result.Account.ProviderId);
        Assert.Equal(ProviderAuthKind.ApiKey, result.Account.AuthenticationKind);
        Assert.Equal(ProviderConnectionState.Connected, result.Account.ConnectionState);
        Assert.Equal(EntitlementState.Unknown, result.Account.Entitlement);
        Assert.Equal(BillingState.Unknown, result.Account.Billing);
        Assert.Single(accounts.Items);
        Assert.Equal(apiKey, await secrets.RetrieveAsync(
            result.Account.SecretReferenceId, CancellationToken.None));

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("api.anthropic.com", request.RequestUri!.Host);
        Assert.Equal("/v1/models", request.RequestUri.AbsolutePath);
        Assert.Equal("?limit=1000", request.RequestUri.Query);
        Assert.Null(request.Content);
        Assert.Equal($"Bearer {apiKey}", request.Headers.Authorization?.ToString());
        Assert.Equal("2026-10-21", request.Headers.GetValues("anthropic-version").Single());
        Assert.DoesNotContain(apiKey, request.RequestUri.ToString());
    }

    [Fact]
    public async Task ModelCatalogUsesBoundedCursorPagination()
    {
        var secondPage = """
            {
              "data": [
                {
                  "type": "model",
                  "id": "claude-model-second-page",
                  "display_name": "Second page",
                  "created_at": "2026-07-01T00:00:00Z",
                  "lifecycle": "active",
                  "retires_at": null
                }
              ],
              "first_id": "claude-model-second-page",
              "last_id": "claude-model-second-page",
              "has_more": false
            }
            """;
        var firstPage = """
            {
              "data": [
                {
                  "type": "model",
                  "id": "claude-model-first-page",
                  "display_name": "First page",
                  "created_at": "2026-10-01T00:00:00Z",
                  "lifecycle": "active",
                  "retires_at": null
                }
              ],
              "first_id": "claude-model-first-page",
              "last_id": "claude-model-first-page",
              "has_more": true
            }
            """;
        var handler = new CatalogHandler(
            (HttpStatusCode.OK, firstPage),
            (HttpStatusCode.OK, secondPage));
        using var client = new AnthropicApiModelCatalogClient(
            _ => Task.FromResult<string?>("test-key"), handler);

        var models = await client.GetModelsAsync(CancellationToken.None);

        Assert.Equal(2, models.Count);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("after_id=claude-model-first-page", handler.Requests[1].RequestUri!.Query);
        Assert.Equal("2026-10-21", handler.Requests[1].Headers.GetValues("anthropic-version").Single());
    }

    [Fact]
    public async Task RejectedKeyIsNotPersistedAndLeavesNoAccount()
    {
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var service = new AnthropicApiConnectionService(
            accounts, secrets, () => new CatalogHandler((HttpStatusCode.Unauthorized, "{}")));

        await Assert.ThrowsAsync<AnthropicApiException>(() =>
            service.ConnectAsync("invalid-key", CancellationToken.None));

        Assert.Empty(accounts.Items);
        Assert.Empty(secrets.Items);
    }

    [Fact]
    public async Task ReconnectingReplacesExistingKeyWithoutCreatingDuplicateAccount()
    {
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var service = new AnthropicApiConnectionService(
            accounts, secrets, () => new CatalogHandler((HttpStatusCode.OK, CatalogJson)));

        var first = await service.ConnectAsync("first-key", CancellationToken.None);
        var second = await service.ConnectAsync("second-key", CancellationToken.None);

        Assert.Single(accounts.Items);
        Assert.Equal(first.Account.AccountId, second.Account.AccountId);
        Assert.NotEqual(first.Account.SecretReferenceId, second.Account.SecretReferenceId);
        Assert.Null(await secrets.RetrieveAsync(first.Account.SecretReferenceId, CancellationToken.None));
        Assert.Equal("second-key", await secrets.RetrieveAsync(
            second.Account.SecretReferenceId, CancellationToken.None));
        Assert.Equal(EntitlementState.Unknown, second.Account.Entitlement);
        Assert.Equal(BillingState.Unknown, second.Account.Billing);
    }

    [Fact]
    public async Task DisconnectRemovesLocalAccountAndCredential()
    {
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var service = new AnthropicApiConnectionService(
            accounts, secrets, () => new CatalogHandler((HttpStatusCode.OK, CatalogJson)));
        var connected = await service.ConnectAsync("test-key", CancellationToken.None);

        await service.DisconnectAsync(CancellationToken.None);

        Assert.Empty(accounts.Items);
        Assert.Empty(secrets.Items);
        Assert.Null(await service.GetConnectedAccountAsync(CancellationToken.None));
        Assert.NotNull(connected.Account.SecretReferenceId);
    }

    [Fact]
    public async Task MalformedCatalogDoesNotPersistCredentialOrAccount()
    {
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var service = new AnthropicApiConnectionService(
            accounts, secrets, () => new CatalogHandler((HttpStatusCode.OK, """{"data":"not-an-array"}""")));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.ConnectAsync("test-key", CancellationToken.None));

        Assert.Empty(accounts.Items);
        Assert.Empty(secrets.Items);
    }

    private sealed class CatalogHandler(params (HttpStatusCode Status, string Body)[] responses)
        : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new(responses);

        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (_responses.Count == 0)
                throw new InvalidOperationException("The test HTTP handler has no queued response.");

            var response = _responses.Dequeue();
            return Task.FromResult(new HttpResponseMessage(response.Status)
            {
                Content = new StringContent(response.Body)
            });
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
