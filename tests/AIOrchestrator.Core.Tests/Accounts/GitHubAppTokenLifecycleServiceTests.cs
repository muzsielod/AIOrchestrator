using System.Net;
using System.Text;
using System.Text.Json;
using AIOrchestrator.Application.Accounts;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Infrastructure.GitHub;
using Xunit;

namespace AIOrchestrator.Core.Tests.Accounts;

public sealed class GitHubAppTokenLifecycleServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task NearExpiryRefreshRotatesCredentialInPlaceBeforeIdentityValidation()
    {
        var credential = Credential(Now.AddMinutes(1));
        var setup = Create(credential,
            Json(HttpStatusCode.OK, """
                {"access_token":"new-access","refresh_token":"new-refresh","expires_in":28800,"refresh_token_expires_in":15897600}
                """),
            Json(HttpStatusCode.OK, """{"id":12345,"login":"octocat"}"""));
        using var client = setup.Client;
        using var service = new GitHubAppTokenLifecycleService(
            setup.Accounts, setup.Secrets, client, setup.Clock);

        var result = await service.ValidateAndRefreshAsync(CancellationToken.None);

        Assert.Equal(GitHubAppCredentialStatus.Valid, result.Status);
        Assert.Equal("octocat", result.Login);
        Assert.Equal(Now.AddSeconds(28800), result.AccessTokenExpiresAt);
        Assert.Equal(Now.AddSeconds(15897600), result.RefreshTokenExpiresAt);
        Assert.Equal(ProviderConnectionState.Connected, Assert.Single(setup.Accounts.Items).ConnectionState);
        Assert.Equal(Now, setup.Accounts.Items[0].LastValidatedAt);

        var stored = Assert.Single(setup.Secrets.Items).Value;
        Assert.Contains("new-access", stored);
        Assert.Contains("new-refresh", stored);
        Assert.DoesNotContain("old-access", stored);
        Assert.DoesNotContain("old-refresh", stored);

        Assert.Equal(2, setup.Handler.Requests.Count);
        Assert.Equal(HttpMethod.Post, setup.Handler.Requests[0].Method);
        Assert.Equal("/login/oauth/access_token", setup.Handler.Requests[0].RequestUri!.AbsolutePath);
        var refreshForm = await setup.Handler.RequestBodies[0];
        Assert.Contains("client_id=github-client-id", refreshForm);
        Assert.Contains("grant_type=refresh_token", refreshForm);
        Assert.Contains("refresh_token=old-refresh", refreshForm);
        Assert.DoesNotContain("client_secret", refreshForm);

        Assert.Equal(HttpMethod.Get, setup.Handler.Requests[1].Method);
        Assert.Equal("/user", setup.Handler.Requests[1].RequestUri!.AbsolutePath);
        Assert.Equal("new-access", setup.Handler.Requests[1].Headers.Authorization!.Parameter);
    }

    [Fact]
    public async Task BadRefreshTokenMarksAccountInvalidAndRequiresDeviceFlowReconnect()
    {
        var setup = Create(Credential(Now.AddMinutes(1)),
            Json(HttpStatusCode.BadRequest, """{"error":"bad_refresh_token"}"""));
        using var client = setup.Client;
        using var service = new GitHubAppTokenLifecycleService(
            setup.Accounts, setup.Secrets, client, setup.Clock);

        var result = await service.ValidateAndRefreshAsync(CancellationToken.None);

        Assert.Equal(GitHubAppCredentialStatus.ReauthorizationRequired, result.Status);
        Assert.Equal("github_refresh_token_rejected", result.DiagnosticCode);
        Assert.Equal(ProviderConnectionState.Invalid, Assert.Single(setup.Accounts.Items).ConnectionState);
        Assert.Single(setup.Handler.Requests);
        Assert.Contains("old-access", setup.Secrets.Items.Values.Single());
        Assert.Contains("old-refresh", setup.Secrets.Items.Values.Single());
    }

    [Fact]
    public async Task UnauthorizedAccessTokenAttemptsRefreshThenValidatesNewToken()
    {
        var setup = Create(Credential(Now.AddHours(2)),
            Json(HttpStatusCode.Unauthorized, ""),
            Json(HttpStatusCode.OK, """
                {"access_token":"rotated-access","refresh_token":"rotated-refresh","expires_in":28800,"refresh_token_expires_in":15897600}
                """),
            Json(HttpStatusCode.OK, """{"id":12345,"login":"octocat"}"""));
        using var client = setup.Client;
        using var service = new GitHubAppTokenLifecycleService(
            setup.Accounts, setup.Secrets, client, setup.Clock);

        var result = await service.ValidateAndRefreshAsync(CancellationToken.None);

        Assert.Equal(GitHubAppCredentialStatus.Valid, result.Status);
        Assert.Equal(3, setup.Handler.Requests.Count);
        Assert.Equal("/user", setup.Handler.Requests[0].RequestUri!.AbsolutePath);
        Assert.Equal("/login/oauth/access_token", setup.Handler.Requests[1].RequestUri!.AbsolutePath);
        Assert.Equal("/user", setup.Handler.Requests[2].RequestUri!.AbsolutePath);
        Assert.Equal("rotated-access", setup.Handler.Requests[2].Headers.Authorization!.Parameter);
        Assert.Contains("rotated-refresh", setup.Secrets.Items.Values.Single());
    }

    [Fact]
    public async Task IdentityMismatchBlocksCredentialAndRequiresReconnect()
    {
        var setup = Create(Credential(Now.AddHours(2)),
            Json(HttpStatusCode.OK, """{"id":99999,"login":"someone-else"}"""));
        using var client = setup.Client;
        using var service = new GitHubAppTokenLifecycleService(
            setup.Accounts, setup.Secrets, client, setup.Clock);

        var result = await service.ValidateAndRefreshAsync(CancellationToken.None);

        Assert.Equal(GitHubAppCredentialStatus.ReauthorizationRequired, result.Status);
        Assert.Equal("github_identity_mismatch", result.DiagnosticCode);
        Assert.Equal(ProviderConnectionState.Invalid, Assert.Single(setup.Accounts.Items).ConnectionState);
    }

    [Fact]
    public async Task TemporaryGitHubFailureDoesNotMarkCredentialInvalidOrRotateToken()
    {
        var credential = Credential(Now.AddHours(2));
        var setup = Create(credential, Json(HttpStatusCode.ServiceUnavailable, ""));
        using var client = setup.Client;
        using var service = new GitHubAppTokenLifecycleService(
            setup.Accounts, setup.Secrets, client, setup.Clock);

        var result = await service.ValidateAndRefreshAsync(CancellationToken.None);

        Assert.Equal(GitHubAppCredentialStatus.TemporarilyUnavailable, result.Status);
        Assert.Equal(ProviderConnectionState.TemporarilyUnavailable,
            Assert.Single(setup.Accounts.Items).ConnectionState);
        Assert.Contains("old-access", setup.Secrets.Items.Values.Single());
        Assert.Contains("old-refresh", setup.Secrets.Items.Values.Single());
    }


    [Fact]
    public async Task ForbiddenIdentityCheckIsAccessRestrictedNotRevoked()
    {
        var setup = Create(Credential(Now.AddHours(2)), Json(HttpStatusCode.Forbidden, ""));
        using var client = setup.Client;
        using var service = new GitHubAppTokenLifecycleService(
            setup.Accounts, setup.Secrets, client, setup.Clock);

        var result = await service.ValidateAndRefreshAsync(CancellationToken.None);

        Assert.Equal(GitHubAppCredentialStatus.AccessRestricted, result.Status);
        Assert.Equal("github_identity_access_restricted", result.DiagnosticCode);
        Assert.Equal(ProviderConnectionState.TemporarilyUnavailable,
            Assert.Single(setup.Accounts.Items).ConnectionState);
        Assert.Single(setup.Handler.Requests);
        Assert.Contains("old-access", setup.Secrets.Items.Values.Single());
    }

    [Fact]
    public async Task FailedVaultReplacementAfterSuccessfulRotationMarksAccountInvalid()
    {
        var setup = Create(Credential(Now.AddMinutes(1)),
            Json(HttpStatusCode.OK, """
                {"access_token":"new-access","refresh_token":"new-refresh","expires_in":28800,"refresh_token_expires_in":15897600}
                """));
        setup.Secrets.FailReplace = true;
        using var client = setup.Client;
        using var service = new GitHubAppTokenLifecycleService(
            setup.Accounts, setup.Secrets, client, setup.Clock);

        var result = await service.ValidateAndRefreshAsync(CancellationToken.None);

        Assert.Equal(GitHubAppCredentialStatus.ReauthorizationRequired, result.Status);
        Assert.Equal("github_rotated_credentials_could_not_be_saved", result.DiagnosticCode);
        Assert.Equal(ProviderConnectionState.Invalid, Assert.Single(setup.Accounts.Items).ConnectionState);
        Assert.Single(setup.Handler.Requests);
        Assert.Contains("old-refresh", setup.Secrets.Items.Values.Single());
    }

    [Fact]
    public async Task ExpiredRefreshTokenMarksAccountExpiredWithoutNetworkRequest()
    {
        var credential = Credential(Now.AddMinutes(-1)) with
        {
            RefreshTokenExpiresAt = Now.AddSeconds(-1)
        };
        var setup = Create(credential);
        using var client = setup.Client;
        using var service = new GitHubAppTokenLifecycleService(
            setup.Accounts, setup.Secrets, client, setup.Clock);

        var result = await service.ValidateAndRefreshAsync(CancellationToken.None);

        Assert.Equal(GitHubAppCredentialStatus.ReauthorizationRequired, result.Status);
        Assert.Equal("github_refresh_token_expired", result.DiagnosticCode);
        Assert.Equal(ProviderConnectionState.Expired, Assert.Single(setup.Accounts.Items).ConnectionState);
        Assert.Empty(setup.Handler.Requests);
    }

    [Fact]
    public async Task MissingVaultCredentialMarksAccountInvalid()
    {
        var setup = Create(Credential(Now.AddHours(2)), Json(HttpStatusCode.OK, """{"id":12345,"login":"octocat"}"""));
        setup.Secrets.Items.Clear();
        using var client = setup.Client;
        using var service = new GitHubAppTokenLifecycleService(
            setup.Accounts, setup.Secrets, client, setup.Clock);

        var result = await service.ValidateAndRefreshAsync(CancellationToken.None);

        Assert.Equal(GitHubAppCredentialStatus.ReauthorizationRequired, result.Status);
        Assert.Equal("github_credential_missing", result.DiagnosticCode);
        Assert.Equal(ProviderConnectionState.Invalid, Assert.Single(setup.Accounts.Items).ConnectionState);
        Assert.Empty(setup.Handler.Requests);
    }

    private static GitHubAppUserCredential Credential(DateTimeOffset accessExpiry) =>
        new("github-client-id", 12345, "octocat", "old-access", "old-refresh",
            accessExpiry, Now.AddDays(90));

    private static SetupState Create(
        GitHubAppUserCredential credential,
        params HttpResponseMessage[] responses)
    {
        var handler = new QueueHandler(responses);
        var client = new GitHubAppDeviceFlowClient(handler, new FixedTimeProvider(Now));
        var accounts = new FakeAccountStore();
        var secretReference = Guid.NewGuid().ToString("N");
        accounts.Items.Add(new ProviderAccount(
            Guid.NewGuid(), GitHubAppConnectionService.ProviderId, "GitHub · octocat",
            ProviderAuthKind.OAuthDeviceCode, ProviderConnectionState.Connected,
            EntitlementState.Unknown, BillingState.Unknown, secretReference,
            Now, Now, null));
        var secrets = new FakeSecretStore();
        secrets.Items.Add(secretReference, JsonSerializer.Serialize(credential));
        return new SetupState(handler, client, accounts, secrets, new FixedTimeProvider(Now));
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed record SetupState(
        QueueHandler Handler,
        GitHubAppDeviceFlowClient Client,
        FakeAccountStore Accounts,
        FakeSecretStore Secrets,
        FixedTimeProvider Clock);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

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
        public bool FailReplace { get; set; }

        public Task<string> StoreAsync(string secret, CancellationToken cancellationToken)
        {
            var reference = Guid.NewGuid().ToString("N");
            Items.Add(reference, secret);
            return Task.FromResult(reference);
        }

        public Task<string?> RetrieveAsync(string referenceId, CancellationToken cancellationToken) =>
            Task.FromResult(Items.GetValueOrDefault(referenceId));

        public Task ReplaceAsync(string referenceId, string secret, CancellationToken cancellationToken)
        {
            if (FailReplace)
                throw new IOException("Simulated vault write failure.");
            if (!Items.ContainsKey(referenceId))
                throw new KeyNotFoundException("Credential reference not found.");
            Items[referenceId] = secret;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string referenceId, CancellationToken cancellationToken)
        {
            Items.Remove(referenceId);
            return Task.CompletedTask;
        }
    }
}
