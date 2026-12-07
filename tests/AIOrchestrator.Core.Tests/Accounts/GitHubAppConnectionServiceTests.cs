using System.Net;
using System.Text;
using AIOrchestrator.Application.Accounts;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Infrastructure.GitHub;
using Xunit;

namespace AIOrchestrator.Core.Tests.Accounts;

public sealed class GitHubAppConnectionServiceTests
{
    [Fact]
    public async Task DeviceFlowStoresExpiringTokenBundleAndOnlyPersistsNonSecretAccountMetadata()
    {
        var handler = new QueueHandler(
            Json(HttpStatusCode.OK, """
                {"device_code":"device-code-secret","user_code":"ABCD-EFGH","verification_uri":"https://github.com/login/device","expires_in":900,"interval":1}
                """),
            Json(HttpStatusCode.OK, """
                {"access_token":"access-token-secret","refresh_token":"refresh-token-secret","expires_in":28800,"refresh_token_expires_in":15897600,"token_type":"bearer","scope":""}
                """),
            Json(HttpStatusCode.OK, """{"id":12345,"login":"octocat"}"""));
        using var client = new GitHubAppDeviceFlowClient(handler);
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var service = new GitHubAppConnectionService(accounts, secrets, client);
        GitHubDeviceAuthorizationPrompt? shownPrompt = null;
        var progress = new InlineProgress<GitHubDeviceAuthorizationPrompt>(value => shownPrompt = value);

        var result = await service.ConnectAsync("public-client-id", progress, CancellationToken.None);

        Assert.Equal(12345, result.GitHubUserId);
        Assert.Equal("GitHub · octocat", result.Account.DisplayName);
        Assert.Equal(GitHubAppConnectionService.ProviderId, result.Account.ProviderId);
        Assert.Equal(ProviderAuthKind.OAuthDeviceCode, result.Account.AuthenticationKind);
        Assert.Equal(ProviderConnectionState.Connected, result.Account.ConnectionState);
        Assert.Equal(EntitlementState.Unknown, result.Account.Entitlement);
        Assert.Equal(BillingState.Unknown, result.Account.Billing);
        Assert.Single(accounts.Items);
        Assert.NotNull(shownPrompt);
        Assert.Equal("ABCD-EFGH", shownPrompt!.UserCode);
        Assert.Equal("https://github.com/login/device", shownPrompt.VerificationUri.AbsoluteUri);

        var saved = Assert.Single(secrets.Items).Value;
        Assert.Contains("access-token-secret", saved);
        Assert.Contains("refresh-token-secret", saved);
        Assert.DoesNotContain("access-token-secret", result.Account.DisplayName);
        Assert.DoesNotContain("refresh-token-secret", result.Account.SecretReferenceId);

        // A newly constructed service must recover the public client ID from the same
        // persisted token bundle without requiring the user to paste it again.
        var restartedService = new GitHubAppConnectionService(accounts, secrets, client);
        Assert.Equal("public-client-id",
            await restartedService.GetSavedClientIdAsync(CancellationToken.None));

        Assert.Equal(HttpMethod.Post, handler.Requests[0].Method);
        Assert.Equal("/login/device/code", handler.Requests[0].RequestUri!.AbsolutePath);
        var deviceForm = await handler.RequestBodies[0];
        Assert.Contains("client_id=public-client-id", deviceForm);
        Assert.Contains("scope=offline_access", deviceForm);

        Assert.Equal("/login/oauth/access_token", handler.Requests[1].RequestUri!.AbsolutePath);
        var tokenForm = await handler.RequestBodies[1];
        Assert.Contains("urn%3Aietf%3Aparams%3Aoauth%3Agrant-type%3Adevice_code", tokenForm);
        Assert.DoesNotContain("access-token-secret", tokenForm);
        Assert.Equal(HttpMethod.Get, handler.Requests[2].Method);
        Assert.Equal("/user", handler.Requests[2].RequestUri!.AbsolutePath);
        Assert.Equal("Bearer", handler.Requests[2].Headers.Authorization!.Scheme);
        Assert.Equal("access-token-secret", handler.Requests[2].Headers.Authorization!.Parameter);
    }

    [Fact]
    public async Task DeviceCodeRequestFailureIncludesGitHubOAuthErrorDetailsAndRequestId()
    {
        var response = Json(HttpStatusCode.BadRequest, """
            {
                "error": "device_flow_disabled",
                "error_description": "Device flow has not been enabled for this app.",
                "error_uri": "https://docs.github.com/apps"
            }
            """);
        response.Headers.TryAddWithoutValidation("X-GitHub-Request-Id", "ABC123");
        var handler = new QueueHandler(response);
        using var client = new GitHubAppDeviceFlowClient(handler);
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var service = new GitHubAppConnectionService(accounts, secrets, client);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ConnectAsync("public-client-id", null, CancellationToken.None));

        Assert.Contains("HTTP status: 400 Bad Request", exception.Message);
        Assert.Contains("GitHub OAuth error: device_flow_disabled", exception.Message);
        Assert.Contains("Device flow has not been enabled for this app.", exception.Message);
        Assert.Contains("GitHub request ID: ABC123", exception.Message);
        Assert.DoesNotContain("access-token", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("refresh-token", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(accounts.Items);
        Assert.Empty(secrets.Items);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task DeviceTokenExchangeFailureIncludesOAuthErrorWithoutRawResponse()
    {
        var handler = new QueueHandler(
            Json(HttpStatusCode.OK, """
                {"device_code":"device-code","user_code":"ABCD-EFGH","verification_uri":"https://github.com/login/device","expires_in":900,"interval":1}
                """),
            Json(HttpStatusCode.BadRequest, """
                {"error":"incorrect_client_credentials","error_description":"The supplied client ID is not recognized.","error_uri":"https://docs.github.com/apps"}
                """));
        using var client = new GitHubAppDeviceFlowClient(handler);
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var service = new GitHubAppConnectionService(accounts, secrets, client);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ConnectAsync("public-client-id", null, CancellationToken.None));

        Assert.Contains("GitHub device token exchange failed.", exception.Message);
        Assert.Contains("GitHub OAuth error: incorrect_client_credentials", exception.Message);
        Assert.Contains("The supplied client ID is not recognized.", exception.Message);
        Assert.DoesNotContain("device-code", exception.Message);
        Assert.Empty(accounts.Items);
        Assert.Empty(secrets.Items);
    }

    [Fact]
    public async Task DeviceFlowDeniedDoesNotCreateAccountOrStoreSecret()
    {
        var handler = new QueueHandler(
            Json(HttpStatusCode.OK, """
                {"device_code":"device-code","user_code":"ABCD-EFGH","verification_uri":"https://github.com/login/device","expires_in":900,"interval":1}
                """),
            Json(HttpStatusCode.OK, """{"error":"access_denied"}"""));
        using var client = new GitHubAppDeviceFlowClient(handler);
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var service = new GitHubAppConnectionService(accounts, secrets, client);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.ConnectAsync("public-client-id", null, CancellationToken.None));

        Assert.Empty(accounts.Items);
        Assert.Empty(secrets.Items);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task InvalidGitHubIdentityDoesNotPersistTokenBundle()
    {
        var handler = new QueueHandler(
            Json(HttpStatusCode.OK, """
                {"device_code":"device-code","user_code":"ABCD-EFGH","verification_uri":"https://github.com/login/device","expires_in":900,"interval":1}
                """),
            Json(HttpStatusCode.OK, """
                {"access_token":"access-token-secret","refresh_token":"refresh-token-secret","expires_in":28800,"refresh_token_expires_in":15897600}
                """),
            Json(HttpStatusCode.OK, """{"id":0,"login":"octocat"}"""));
        using var client = new GitHubAppDeviceFlowClient(handler);
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var service = new GitHubAppConnectionService(accounts, secrets, client);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.ConnectAsync("public-client-id", null, CancellationToken.None));

        Assert.Empty(accounts.Items);
        Assert.Empty(secrets.Items);
    }

    [Fact]
    public async Task DisconnectDeletesLocalCredentialAndAccountMetadata()
    {
        var handler = new QueueHandler(
            Json(HttpStatusCode.OK, """
                {"device_code":"device-code","user_code":"ABCD-EFGH","verification_uri":"https://github.com/login/device","expires_in":900,"interval":1}
                """),
            Json(HttpStatusCode.OK, """
                {"access_token":"access-token-secret","refresh_token":"refresh-token-secret","expires_in":28800,"refresh_token_expires_in":15897600}
                """),
            Json(HttpStatusCode.OK, """{"id":12345,"login":"octocat"}"""));
        using var client = new GitHubAppDeviceFlowClient(handler);
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var service = new GitHubAppConnectionService(accounts, secrets, client);
        await service.ConnectAsync("public-client-id", null, CancellationToken.None);

        await service.DisconnectAsync(CancellationToken.None);

        Assert.Empty(accounts.Items);
        Assert.Empty(secrets.Items);
        Assert.Null(await service.GetConnectedAccountAsync(CancellationToken.None));
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class QueueHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new(responses);
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<Task<string>> RequestBodies { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            RequestBodies.Add(request.Content?.ReadAsStringAsync(cancellationToken) ?? Task.FromResult(string.Empty));
            if (_responses.Count == 0)
                throw new InvalidOperationException("Unexpected HTTP request.");
            return Task.FromResult(_responses.Dequeue());
        }
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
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
