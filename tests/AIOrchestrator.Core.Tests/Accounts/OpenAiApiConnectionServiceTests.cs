using System.Net;
using AIOrchestrator.Application.Accounts;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Infrastructure.Providers;
using Xunit;

namespace AIOrchestrator.Core.Tests.Accounts;

public sealed class OpenAiApiConnectionServiceTests
{
    private const string CatalogJson = """
        {
          "object": "list",
          "data": [
            {
              "id": "gpt-6.2-astra",
              "object": "model",
              "created": 1790000000,
              "owned_by": "openai",
              "shutdown_date": null
            },
            {
              "id": "ft:custom-model",
              "object": "model",
              "created": 1780000000,
              "owned_by": "project-owner"
            }
          ]
        }
        """;

    [Fact]
    public async Task ConnectStoresKeyAndUsesOnlyReadOnlyModelsEndpoint()
    {
        const string apiKey = "test-openai-project-key";
        var handler = new CatalogHandler(HttpStatusCode.OK, CatalogJson);
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var service = new OpenAiApiConnectionService(accounts, secrets, () => handler);

        var result = await service.ConnectAsync(apiKey, CancellationToken.None);

        Assert.Equal(2, result.Models.Count);
        Assert.Equal("ft:custom-model", result.Models[0].ModelId);
        Assert.Equal("gpt-6.2-astra", result.Models[1].ModelId);
        Assert.Equal("openai", result.Models[1].OwnedBy);
        Assert.Equal(OpenAiApiConnectionService.ProviderId, result.Account.ProviderId);
        Assert.Equal(ProviderAuthKind.ApiKey, result.Account.AuthenticationKind);
        Assert.Equal(ProviderConnectionState.Connected, result.Account.ConnectionState);
        Assert.Equal(EntitlementState.Unknown, result.Account.Entitlement);
        Assert.Equal(BillingState.Unknown, result.Account.Billing);
        Assert.Single(accounts.Items);
        Assert.Equal(apiKey, await secrets.RetrieveAsync(
            result.Account.SecretReferenceId, CancellationToken.None));

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("api.openai.com", request.RequestUri!.Host);
        Assert.Equal("/v1/models", request.RequestUri.AbsolutePath);
        Assert.Null(request.Content);
        Assert.Equal($"Bearer {apiKey}", request.Headers.Authorization?.ToString());
        Assert.DoesNotContain(apiKey, request.RequestUri.ToString());
    }

    [Fact]
    public async Task RejectedKeyIsNotPersistedAndLeavesNoAccount()
    {
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var service = new OpenAiApiConnectionService(
            accounts, secrets, () => new CatalogHandler(HttpStatusCode.Unauthorized, "{}"));

        await Assert.ThrowsAsync<OpenAiApiException>(() =>
            service.ConnectAsync("invalid-key", CancellationToken.None));

        Assert.Empty(accounts.Items);
        Assert.Empty(secrets.Items);
    }

    [Fact]
    public async Task ReconnectingReplacesExistingKeyWithoutCreatingDuplicateAccount()
    {
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var service = new OpenAiApiConnectionService(
            accounts, secrets, () => new CatalogHandler(HttpStatusCode.OK, CatalogJson));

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
        var service = new OpenAiApiConnectionService(
            accounts, secrets, () => new CatalogHandler(HttpStatusCode.OK, CatalogJson));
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
        var service = new OpenAiApiConnectionService(
            accounts, secrets, () => new CatalogHandler(HttpStatusCode.OK, """{"data":"not-an-array"}"""));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.ConnectAsync("test-key", CancellationToken.None));

        Assert.Empty(accounts.Items);
        Assert.Empty(secrets.Items);
    }

    private sealed class CatalogHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body)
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
