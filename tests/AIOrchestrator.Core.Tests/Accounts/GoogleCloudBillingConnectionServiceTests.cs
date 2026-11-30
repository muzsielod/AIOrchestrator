using System.Net;
using AIOrchestrator.Application.Accounts;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Infrastructure.GoogleCloud;
using Xunit;

namespace AIOrchestrator.Core.Tests.Accounts;

public sealed class GoogleCloudBillingConnectionServiceTests
{
    private const string ClientId = "123456789-testclient.apps.googleusercontent.com";

    [Fact]
    public async Task ConnectStoresRefreshCredentialButKeepsEntitlementAndBillingUnknown()
    {
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var oauth = new FakeOAuthClient();
        var service = new GoogleCloudBillingConnectionService(
            accounts, secrets, oauth, new FakeBillingReader());

        var account = await service.ConnectAsync(ClientId, CancellationToken.None);

        Assert.Equal(GoogleCloudBillingConnectionService.ProviderId, account.ProviderId);
        Assert.Equal(ProviderAuthKind.OAuthAuthorizationCode, account.AuthenticationKind);
        Assert.Equal(ProviderConnectionState.Connected, account.ConnectionState);
        Assert.Equal(EntitlementState.Unknown, account.Entitlement);
        Assert.Equal(BillingState.Unknown, account.Billing);
        Assert.Single(accounts.Items);
        Assert.Single(secrets.Items);
        Assert.DoesNotContain(oauth.TestRefreshToken, accounts.Items.Single().SecretReferenceId);
        var savedSecret = Assert.Single(secrets.Items).Value;
        Assert.Contains(ClientId, savedSecret);
        Assert.Contains(oauth.TestRefreshToken, savedSecret);
    }

    [Fact]
    public async Task BillingInspectionUsesReadOnlyReaderAndDoesNotMutateGeminiEligibility()
    {
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var reader = new FakeBillingReader();
        var oauth = new FakeOAuthClient();
        var service = new GoogleCloudBillingConnectionService(accounts, secrets, oauth, reader);
        var account = await service.ConnectAsync(ClientId, CancellationToken.None);

        var status = await service.InspectProjectBillingAsync("my-gemini-project", CancellationToken.None);

        Assert.Equal("my-gemini-project", status.ProjectId);
        Assert.False(status.BillingEnabled);
        Assert.Equal("access-token-test", reader.LastAccessToken);
        Assert.Equal("my-gemini-project", reader.LastProjectId);
        var unchanged = Assert.Single(accounts.Items);
        Assert.Equal(account.AccountId, unchanged.AccountId);
        Assert.Equal(EntitlementState.Unknown, unchanged.Entitlement);
        Assert.Equal(BillingState.Unknown, unchanged.Billing);
        Assert.Equal(1, oauth.RefreshCalls);
    }

    [Theory]
    [InlineData("../other-project")]
    [InlineData("MY-PROJECT")]
    [InlineData("abc")]
    [InlineData("project/with/slash")]
    public async Task RejectsInvalidProjectIdsBeforeCallingGoogle(string projectId)
    {
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var oauth = new FakeOAuthClient();
        var reader = new FakeBillingReader();
        var service = new GoogleCloudBillingConnectionService(accounts, secrets, oauth, reader);
        await service.ConnectAsync(ClientId, CancellationToken.None);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.InspectProjectBillingAsync(projectId, CancellationToken.None));

        Assert.Equal(0, oauth.RefreshCalls);
        Assert.Null(reader.LastProjectId);
    }

    [Fact]
    public async Task ReconnectReplacesRefreshCredentialAndDisconnectDeletesOnlyLocalCopy()
    {
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var oauth = new FakeOAuthClient();
        var service = new GoogleCloudBillingConnectionService(
            accounts, secrets, oauth, new FakeBillingReader());

        var first = await service.ConnectAsync(ClientId, CancellationToken.None);
        oauth.TestRefreshToken = "replacement-refresh-token";
        var second = await service.ConnectAsync(ClientId, CancellationToken.None);

        Assert.Single(accounts.Items);
        Assert.Equal(first.AccountId, second.AccountId);
        Assert.NotEqual(first.SecretReferenceId, second.SecretReferenceId);
        Assert.Null(await secrets.RetrieveAsync(first.SecretReferenceId, CancellationToken.None));
        var replacementSecret = await secrets.RetrieveAsync(second.SecretReferenceId, CancellationToken.None);
        Assert.NotNull(replacementSecret);
        Assert.Contains("replacement-refresh-token", replacementSecret);

        await service.DisconnectAsync(CancellationToken.None);
        Assert.Empty(accounts.Items);
        Assert.Empty(secrets.Items);
    }

    [Fact]
    public async Task BillingReaderUsesGetAndBearerHeaderAndKeepsBillingAccountIdOutOfResult()
    {
        var handler = new BillingHandler(HttpStatusCode.OK,
            """{"name":"projects/my-gemini-project/billingInfo","projectId":"my-gemini-project","billingEnabled":false,"billingAccountName":"billingAccounts/secret-id"}""");
        using var reader = new GoogleCloudProjectBillingReader(handler);

        var result = await reader.GetBillingStatusAsync(
            "my-gemini-project", "short-lived-access-token", CancellationToken.None);

        Assert.False(result.BillingEnabled);
        Assert.Equal("my-gemini-project", result.ProjectId);
        Assert.NotNull(handler.LastRequest);
        Assert.Equal(HttpMethod.Get, handler.LastRequest!.Method);
        Assert.Equal("cloudbilling.googleapis.com", handler.LastRequest.RequestUri!.Host);
        Assert.Equal("/v1/projects/my-gemini-project/billingInfo", handler.LastRequest.RequestUri.AbsolutePath);
        Assert.Equal("Bearer", handler.LastRequest.Headers.Authorization!.Scheme);
        Assert.Equal("short-lived-access-token", handler.LastRequest.Headers.Authorization.Parameter);
        Assert.DoesNotContain("short-lived-access-token", handler.LastRequest.RequestUri.ToString());
    }

    [Fact]
    public async Task BillingReaderDoesNotExposeErrorResponseBody()
    {
        var handler = new BillingHandler(HttpStatusCode.Forbidden, """{"error":"private-project-secret"}""");
        using var reader = new GoogleCloudProjectBillingReader(handler);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reader.GetBillingStatusAsync("my-gemini-project", "access-token", CancellationToken.None));

        Assert.Contains("lacks permission", exception.Message);
        Assert.DoesNotContain("private-project-secret", exception.Message);
        Assert.DoesNotContain("access-token", exception.Message);
    }

    private sealed class FakeOAuthClient : IGoogleCloudOAuthClient
    {
        public string TestRefreshToken { get; set; } = "refresh-token-test";
        public int RefreshCalls { get; private set; }

        public Task<GoogleCloudOAuthCredentials> AuthorizeAsync(
            string clientId, CancellationToken cancellationToken) =>
            Task.FromResult(new GoogleCloudOAuthCredentials(clientId, TestRefreshToken));

        public Task<string> GetAccessTokenAsync(
            GoogleCloudOAuthCredentials credentials, CancellationToken cancellationToken)
        {
            RefreshCalls++;
            Assert.Equal(TestRefreshToken, credentials.RefreshToken);
            return Task.FromResult("access-token-test");
        }
    }

    private sealed class FakeBillingReader : IGoogleCloudProjectBillingReader
    {
        public string? LastProjectId { get; private set; }
        public string? LastAccessToken { get; private set; }

        public Task<GoogleCloudProjectBillingStatus> GetBillingStatusAsync(
            string projectId, string accessToken, CancellationToken cancellationToken)
        {
            LastProjectId = projectId;
            LastAccessToken = accessToken;
            return Task.FromResult(new GoogleCloudProjectBillingStatus(projectId, false, DateTimeOffset.UtcNow));
        }
    }

    private sealed class BillingHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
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
