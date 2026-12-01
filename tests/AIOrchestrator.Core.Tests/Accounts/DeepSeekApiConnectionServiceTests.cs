using System.Net;
using AIOrchestrator.Application.Accounts;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Infrastructure.Providers;
using Xunit;

namespace AIOrchestrator.Core.Tests.Accounts;

public sealed class DeepSeekApiConnectionServiceTests
{
    private const string CatalogJson = """
        {
          "object": "list",
          "data": [
            {
              "id": "deepseek-flash",
              "object": "model",
              "owned_by": "deepseek",
              "name": "DeepSeek Flash",
              "context_window": 1048576,
              "max_output_tokens": 393216,
              "input_modalities": ["text", "image"],
              "output_modalities": ["text"]
            },
            {
              "id": "deepseek-v4-pro",
              "object": "model",
              "owned_by": "deepseek",
              "name": "DeepSeek V4 Pro",
              "context_window": 1048576,
              "input_modalities": ["text"],
              "output_modalities": ["text"]
            }
          ]
        }
        """;

    private const string BalanceJson = """
        {
          "is_available": true,
          "balance_infos": [
            {
              "currency": "USD",
              "total_balance": "12.50",
              "granted_balance": "2.50",
              "topped_up_balance": "10.00"
            },
            {
              "currency": "CNY",
              "total_balance": "80.00",
              "granted_balance": "80.00",
              "topped_up_balance": "0.00"
            }
          ]
        }
        """;

    [Fact]
    public async Task ConnectStoresKeyAndUsesOnlyReadOnlyModelsEndpoint()
    {
        const string apiKey = "test-deepseek-project-key";
        var handler = new CatalogHandler((HttpStatusCode.OK, CatalogJson));
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var service = new DeepSeekApiConnectionService(accounts, secrets, () => handler);

        var result = await service.ConnectAsync(apiKey, CancellationToken.None);

        Assert.Equal(2, result.Models.Count);
        Assert.Equal("deepseek-flash", result.Models[0].ModelId);
        Assert.Equal("DeepSeek Flash", result.Models[0].DisplayName);
        Assert.Equal("deepseek", result.Models[0].OwnedBy);
        Assert.Equal(1_048_576, result.Models[0].ContextWindow);
        Assert.Equal(393_216, result.Models[0].MaximumOutputTokens);
        Assert.Equal(new[] { "text", "image" }, result.Models[0].InputModalities);
        Assert.Equal(new[] { "text" }, result.Models[0].OutputModalities);
        Assert.Equal("deepseek-v4-pro", result.Models[1].ModelId);
        Assert.Equal(DeepSeekApiConnectionService.ProviderId, result.Account.ProviderId);
        Assert.Equal(ProviderAuthKind.ApiKey, result.Account.AuthenticationKind);
        Assert.Equal(ProviderConnectionState.Connected, result.Account.ConnectionState);
        Assert.Equal(EntitlementState.Unknown, result.Account.Entitlement);
        Assert.Equal(BillingState.Unknown, result.Account.Billing);
        Assert.Single(accounts.Items);
        Assert.Equal(apiKey, await secrets.RetrieveAsync(
            result.Account.SecretReferenceId, CancellationToken.None));

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("api.deepseek.com", request.RequestUri!.Host);
        Assert.Equal("/models", request.RequestUri.AbsolutePath);
        Assert.Equal($"Bearer {apiKey}", request.Headers.Authorization?.ToString());
        Assert.Null(request.Content);
        Assert.DoesNotContain(apiKey, request.RequestUri.ToString());
    }

    [Fact]
    public async Task BalanceDiagnosticUsesSeparateReadOnlyEndpointAndDoesNotChangeBillingClassification()
    {
        const string apiKey = "test-deepseek-project-key";
        var modelHandler = new CatalogHandler((HttpStatusCode.OK, CatalogJson));
        var balanceHandler = new CatalogHandler((HttpStatusCode.OK, BalanceJson));
        var handlers = new Queue<HttpMessageHandler>([modelHandler, balanceHandler]);
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var service = new DeepSeekApiConnectionService(accounts, secrets, () => handlers.Dequeue());

        var connected = await service.ConnectAsync(apiKey, CancellationToken.None);
        var balance = await service.GetBalanceAsync(CancellationToken.None);

        Assert.True(balance.IsAvailable);
        Assert.Equal(2, balance.Balances.Count);
        var usd = Assert.Single(balance.Balances, item => item.Currency == "USD");
        Assert.Equal(12.50m, usd.TotalBalance);
        Assert.Equal(2.50m, usd.GrantedBalance);
        Assert.Equal(10.00m, usd.ToppedUpBalance);
        var cny = Assert.Single(balance.Balances, item => item.Currency == "CNY");
        Assert.Equal(80.00m, cny.TotalBalance);
        Assert.Equal(80.00m, cny.GrantedBalance);
        Assert.Equal(0.00m, cny.ToppedUpBalance);

        var request = Assert.Single(balanceHandler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("api.deepseek.com", request.RequestUri!.Host);
        Assert.Equal("/user/balance", request.RequestUri.AbsolutePath);
        Assert.Equal($"Bearer {apiKey}", request.Headers.Authorization?.ToString());
        Assert.Null(request.Content);
        Assert.Equal(EntitlementState.Unknown,
            (await accounts.GetAsync(connected.Account.AccountId, CancellationToken.None))!.Entitlement);
        Assert.Equal(BillingState.Unknown,
            (await accounts.GetAsync(connected.Account.AccountId, CancellationToken.None))!.Billing);
    }

    [Fact]
    public async Task RejectedKeyIsNotPersistedAndLeavesNoAccount()
    {
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var service = new DeepSeekApiConnectionService(
            accounts, secrets, () => new CatalogHandler((HttpStatusCode.Unauthorized, "{}")));

        await Assert.ThrowsAsync<DeepSeekApiException>(() =>
            service.ConnectAsync("invalid-key", CancellationToken.None));

        Assert.Empty(accounts.Items);
        Assert.Empty(secrets.Items);
    }

    [Fact]
    public async Task ReconnectingReplacesExistingKeyWithoutCreatingDuplicateAccount()
    {
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var service = new DeepSeekApiConnectionService(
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
        var service = new DeepSeekApiConnectionService(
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
        var service = new DeepSeekApiConnectionService(
            accounts, secrets, () => new CatalogHandler((HttpStatusCode.OK, """{"data":"not-an-array"}""")));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.ConnectAsync("test-key", CancellationToken.None));

        Assert.Empty(accounts.Items);
        Assert.Empty(secrets.Items);
    }

    [Fact]
    public async Task MalformedBalanceIsRejected()
    {
        var handler = new CatalogHandler((HttpStatusCode.OK,
            """{"is_available":true,"balance_infos":[{"currency":"USD","total_balance":"NaN","granted_balance":"0","topped_up_balance":"0"}]}"""));
        using var client = new DeepSeekApiDiagnosticsClient(
            _ => Task.FromResult<string?>("test-key"), handler);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.GetBalanceAsync(CancellationToken.None));

        var request = Assert.Single(handler.Requests);
        Assert.Equal("/user/balance", request.RequestUri!.AbsolutePath);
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
