using System.Net;
using AIOrchestrator.Application.Accounts;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Infrastructure.Providers;
using Xunit;

namespace AIOrchestrator.Core.Tests.Accounts;

public sealed class GoogleCloudGeminiProjectVerificationServiceTests
{
    private const string ClientId = "123456789-testclient.apps.googleusercontent.com";

    [Fact]
    public async Task VerificationBindsBillingToKeyOwnerAndLeavesGeminiEligibilityUnknown()
    {
        const string apiKey = "AIza-test-gemini-key";
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var geminiConnection = new GeminiDeveloperApiConnectionService(
            accounts, secrets, () => new GeminiCatalogHandler());
        var gemini = await geminiConnection.ConnectAsync(apiKey, CancellationToken.None);

        var oauth = new FakeOAuthClient();
        var billingReader = new FakeBillingReader();
        var googleCloud = new GoogleCloudBillingConnectionService(accounts, secrets, oauth, billingReader);
        await googleCloud.ConnectAsync(ClientId, CancellationToken.None);

        var keyReader = new FakeKeyProjectReader("123456789012");
        var projectReader = new FakeProjectReader(
            new GoogleCloudProjectIdentity("123456789012", "actual-gemini-project"));
        var quotaReader = new FakeQuotaDiagnosticsReader();
        var service = new GoogleCloudGeminiProjectVerificationService(
            geminiConnection, googleCloud, secrets, keyReader, projectReader, billingReader, quotaReader);

        var result = await service.VerifyAsync(CancellationToken.None);

        Assert.Equal(apiKey, keyReader.LastApiKey);
        Assert.Equal("access-token-test", keyReader.LastAccessToken);
        Assert.Equal("123456789012", projectReader.LastProjectNumber);
        Assert.Equal("actual-gemini-project", billingReader.LastProjectId);
        Assert.Equal("access-token-test", billingReader.LastAccessToken);
        Assert.Equal("123456789012", result.ProjectNumber);
        Assert.Equal("actual-gemini-project", result.ProjectId);
        Assert.Equal("123456789012", quotaReader.LastProjectNumber);
        Assert.Equal("actual-gemini-project", quotaReader.LastProjectId);
        Assert.Equal("access-token-test", quotaReader.LastAccessToken);
        Assert.True(result.BillingEnabled);
        Assert.Equal(GeminiQuotaConfidence.Unknown, result.QuotaConfidence);
        Assert.Contains("AI Studio", result.QuotaExplanation);
        Assert.Equal(GeminiQuotaDiagnosticSourceState.NoData, result.QuotaDiagnostics.ServiceUsageState);
        Assert.Equal(GeminiQuotaDiagnosticSourceState.NoData, result.QuotaDiagnostics.MonitoringState);

        var persistedGemini = await accounts.GetAsync(gemini.Account.AccountId, CancellationToken.None);
        Assert.NotNull(persistedGemini);
        Assert.Equal(EntitlementState.Unknown, persistedGemini!.Entitlement);
        Assert.Equal(BillingState.Unknown, persistedGemini.Billing);
        Assert.Equal(CostClass.Unknown, Assert.Single(gemini.Models).CostClass);
    }

    [Fact]
    public async Task VerificationFailsClosedWhenGoogleCloudAccountIsNotConnected()
    {
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var geminiConnection = new GeminiDeveloperApiConnectionService(
            accounts, secrets, () => new GeminiCatalogHandler());
        await geminiConnection.ConnectAsync("AIza-test-gemini-key", CancellationToken.None);

        var billingReader = new FakeBillingReader();
        var googleCloud = new GoogleCloudBillingConnectionService(
            accounts, secrets, new FakeOAuthClient(), billingReader);
        var keyReader = new FakeKeyProjectReader("123456789012");
        var service = new GoogleCloudGeminiProjectVerificationService(
            geminiConnection, googleCloud, secrets, keyReader,
            new FakeProjectReader(new GoogleCloudProjectIdentity("123456789012", "my-gemini-project")),
            billingReader, new FakeQuotaDiagnosticsReader());

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.VerifyAsync(CancellationToken.None));

        Assert.Null(keyReader.LastApiKey);
        Assert.Null(billingReader.LastProjectId);
    }

    [Fact]
    public async Task VerificationRejectsChangedGeminiKeyDuringRemoteChecks()
    {
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var geminiConnection = new GeminiDeveloperApiConnectionService(
            accounts, secrets, () => new GeminiCatalogHandler());
        await geminiConnection.ConnectAsync("AIza-test-gemini-key", CancellationToken.None);
        var geminiAccount = await geminiConnection.GetConnectedAccountAsync(CancellationToken.None);
        Assert.NotNull(geminiAccount);

        var billingReader = new FakeBillingReader();
        var googleCloud = new GoogleCloudBillingConnectionService(
            accounts, secrets, new FakeOAuthClient(), billingReader);
        await googleCloud.ConnectAsync(ClientId, CancellationToken.None);

        var keyReader = new FakeKeyProjectReader("123456789012")
        {
            OnLookup = () => secrets.StoreReplacementAsync(
                geminiAccount!.SecretReferenceId, "AIza-replaced-key")
        };
        var service = new GoogleCloudGeminiProjectVerificationService(
            geminiConnection, googleCloud, secrets, keyReader,
            new FakeProjectReader(new GoogleCloudProjectIdentity("123456789012", "my-gemini-project")),
            billingReader, new FakeQuotaDiagnosticsReader());

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.VerifyAsync(CancellationToken.None));
    }

    private sealed class GeminiCatalogHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"models":[{"name":"models/gemini-3.8-flash","displayName":"Gemini Flash","supportedGenerationMethods":["generateContent"]}]}""")
            });
    }

    private sealed class FakeKeyProjectReader(string projectNumber) : IGoogleCloudApiKeyProjectReader
    {
        public string? LastApiKey { get; private set; }
        public string? LastAccessToken { get; private set; }
        public Func<Task>? OnLookup { get; init; }

        public async Task<GoogleCloudApiKeyProjectBinding> LookupProjectAsync(
            string apiKey, string accessToken, CancellationToken cancellationToken)
        {
            LastApiKey = apiKey;
            LastAccessToken = accessToken;
            if (OnLookup is not null) await OnLookup();
            return new GoogleCloudApiKeyProjectBinding(projectNumber);
        }
    }

    private sealed class FakeProjectReader(GoogleCloudProjectIdentity project) : IGoogleCloudProjectIdentityReader
    {
        public string? LastProjectNumber { get; private set; }

        public Task<GoogleCloudProjectIdentity> GetProjectAsync(
            string projectNumber, string accessToken, CancellationToken cancellationToken)
        {
            LastProjectNumber = projectNumber;
            return Task.FromResult(project);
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
            return Task.FromResult(new GoogleCloudProjectBillingStatus(
                projectId, true, DateTimeOffset.Parse("2026-12-02T10:00:00Z")));
        }
    }

    private sealed class FakeQuotaDiagnosticsReader : IGoogleCloudGeminiQuotaDiagnosticsReader
    {
        public string? LastProjectNumber { get; private set; }
        public string? LastProjectId { get; private set; }
        public string? LastAccessToken { get; private set; }

        public Task<GeminiQuotaDiagnostics> ReadAsync(
            string projectNumber, string projectId, string accessToken, CancellationToken cancellationToken)
        {
            LastProjectNumber = projectNumber;
            LastProjectId = projectId;
            LastAccessToken = accessToken;
            var now = DateTimeOffset.Parse("2026-12-02T10:00:00Z");
            return Task.FromResult(new GeminiQuotaDiagnostics(
                now, now.AddHours(-24), now,
                GeminiQuotaDiagnosticSourceState.NoData, [], false,
                "No configured quota buckets.",
                GeminiQuotaDiagnosticSourceState.NoData, [], false,
                "No quota usage samples."));
        }
    }

    private sealed class FakeOAuthClient : IGoogleCloudOAuthClient
    {
        public Task<GoogleCloudOAuthCredentials> AuthorizeAsync(
            string clientId, CancellationToken cancellationToken) =>
            Task.FromResult(new GoogleCloudOAuthCredentials(clientId, "refresh-token-test"));

        public Task<string> GetAccessTokenAsync(
            GoogleCloudOAuthCredentials credentials, CancellationToken cancellationToken) =>
            Task.FromResult("access-token-test");
    }

    private sealed class FakeAccountStore : IProviderAccountStore
    {
        private readonly List<ProviderAccount> _items = [];

        public Task<IReadOnlyList<ProviderAccount>> GetAllAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ProviderAccount>>(_items.ToArray());

        public Task<ProviderAccount?> GetAsync(Guid accountId, CancellationToken cancellationToken) =>
            Task.FromResult(_items.SingleOrDefault(item => item.AccountId == accountId));

        public Task SaveAsync(ProviderAccount account, CancellationToken cancellationToken)
        {
            _items.RemoveAll(item => item.AccountId == account.AccountId);
            _items.Add(account);
            return Task.CompletedTask;
        }

        public Task<bool> DeleteAsync(Guid accountId, CancellationToken cancellationToken) =>
            Task.FromResult(_items.RemoveAll(item => item.AccountId == accountId) > 0);
    }

    private sealed class FakeSecretStore : ISecretStore
    {
        private readonly Dictionary<string, string> _items = new(StringComparer.Ordinal);

        public Task<string> StoreAsync(string secret, CancellationToken cancellationToken)
        {
            var reference = Guid.NewGuid().ToString("N");
            _items.Add(reference, secret);
            return Task.FromResult(reference);
        }

        public Task<string?> RetrieveAsync(string referenceId, CancellationToken cancellationToken) =>
            Task.FromResult(_items.GetValueOrDefault(referenceId));

        public Task DeleteAsync(string referenceId, CancellationToken cancellationToken)
        {
            _items.Remove(referenceId);
            return Task.CompletedTask;
        }

        public Task StoreReplacementAsync(string referenceId, string secret)
        {
            _items[referenceId] = secret;
            return Task.CompletedTask;
        }
    }
}
