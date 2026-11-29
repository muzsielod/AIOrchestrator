using AIOrchestrator.Application.Accounts;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Providers;
using Xunit;

namespace AIOrchestrator.Core.Tests.Accounts;

public sealed class ProviderAccountConnectionServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 20, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task SuccessfulAuthenticationPersistsConnectionButNotFreeEntitlement()
    {
        var store = new InMemoryAccountStore();
        var authenticator = new FakeAuthenticator();
        var service = new ProviderAccountConnectionService(store, authenticator, new FixedTimeProvider(Now));

        var account = await service.ConnectAsync(ProviderAuthKind.OfficialCli, null, CancellationToken.None);

        Assert.Equal("github-copilot", account.ProviderId);
        Assert.Equal(ProviderConnectionState.Connected, account.ConnectionState);
        Assert.Equal(EntitlementState.Unknown, account.Entitlement);
        Assert.Equal(BillingState.Unknown, account.Billing);
        Assert.Equal(GitHubCopilotCredentialReference, account.SecretReferenceId);
        Assert.Equal(Now, account.LastValidatedAt);
        Assert.Single(store.Accounts);
    }

    [Fact]
    public async Task ReconnectUpdatesExistingCliAccountWithoutCreatingDuplicate()
    {
        var existingId = Guid.NewGuid();
        var createdAt = Now.AddDays(-5);
        var store = new InMemoryAccountStore
        {
            Accounts =
            [
                new ProviderAccount(existingId, "github-copilot", "GitHub Copilot CLI account",
                    ProviderAuthKind.OfficialCli, ProviderConnectionState.Expired,
                    EntitlementState.Unknown, BillingState.Unknown, GitHubCopilotCredentialReference,
                    createdAt, createdAt, null)
            ]
        };
        var service = new ProviderAccountConnectionService(store, new FakeAuthenticator(), new FixedTimeProvider(Now));

        var account = await service.ConnectAsync(ProviderAuthKind.OfficialCli, null, CancellationToken.None);

        Assert.Single(store.Accounts);
        Assert.Equal(existingId, account.AccountId);
        Assert.Equal(createdAt, account.CreatedAt);
        Assert.Equal(Now, account.UpdatedAt);
        Assert.Equal(EntitlementState.Unknown, account.Entitlement);
    }

    [Fact]
    public async Task UndocumentedAuthenticationMethodIsRejectedBeforeStartingFlow()
    {
        var store = new InMemoryAccountStore();
        var authenticator = new FakeAuthenticator
        {
            SupportedAuthentication =
            [
                new(ProviderAuthKind.OfficialCli, "Unofficial", false, "https://example.com/docs")
            ]
        };
        var service = new ProviderAccountConnectionService(store, authenticator);

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            service.ConnectAsync(ProviderAuthKind.OfficialCli, null, CancellationToken.None));

        Assert.False(authenticator.WasCalled);
        Assert.Empty(store.Accounts);
    }

    [Fact]
    public async Task CredentialLikeReferenceIsRejectedAndNotPersisted()
    {
        var store = new InMemoryAccountStore();
        var authenticator = new FakeAuthenticator { CredentialReference = "gho_secret_token_value" };
        var service = new ProviderAccountConnectionService(store, authenticator);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.ConnectAsync(ProviderAuthKind.OfficialCli, null, CancellationToken.None));

        Assert.Empty(store.Accounts);
    }

    [Fact]
    public async Task ProviderIdentityMismatchIsRejected()
    {
        var store = new InMemoryAccountStore();
        var authenticator = new FakeAuthenticator { ResultProviderId = "different-provider" };
        var service = new ProviderAccountConnectionService(store, authenticator);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.ConnectAsync(ProviderAuthKind.OfficialCli, null, CancellationToken.None));

        Assert.Empty(store.Accounts);
    }


    [Theory]
    [InlineData(-6)]
    [InlineData(2)]
    public async Task StaleOrFutureAuthenticationTimestampIsRejected(int minutesFromNow)
    {
        var store = new InMemoryAccountStore();
        var authenticator = new FakeAuthenticator { AuthenticatedAt = Now.AddMinutes(minutesFromNow) };
        var service = new ProviderAccountConnectionService(store, authenticator, new FixedTimeProvider(Now));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.ConnectAsync(ProviderAuthKind.OfficialCli, null, CancellationToken.None));

        Assert.Empty(store.Accounts);
    }

    private const string GitHubCopilotCredentialReference = "copilot-cli:default";

    private sealed class FakeAuthenticator : IProviderAuthenticator
    {
        public string ProviderId => "github-copilot";
        public string ResultProviderId { get; set; } = "github-copilot";
        public string CredentialReference { get; set; } = GitHubCopilotCredentialReference;
        public DateTimeOffset AuthenticatedAt { get; set; } = Now;
        public bool WasCalled { get; private set; }

        public IReadOnlyList<ProviderAuthOption> SupportedAuthentication { get; set; } =
        [
            new(ProviderAuthKind.OfficialCli, "GitHub Copilot CLI OAuth", true,
                "https://docs.github.com/en/copilot/how-tos/copilot-cli/set-up-copilot-cli/authenticate-copilot-cli")
        ];

        public Task<ProviderAuthenticationResult> AuthenticateAsync(
            ProviderAuthKind authenticationKind, IProgress<string>? userVisibleOutput,
            CancellationToken cancellationToken)
        {
            WasCalled = true;
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new ProviderAuthenticationResult(
                ResultProviderId, "GitHub Copilot CLI account", authenticationKind,
                CredentialReference, AuthenticatedAt));
        }
    }

    private sealed class InMemoryAccountStore : IProviderAccountStore
    {
        public List<ProviderAccount> Accounts { get; set; } = [];

        public Task<IReadOnlyList<ProviderAccount>> GetAllAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<ProviderAccount>>(Accounts.ToArray());
        }

        public Task<ProviderAccount?> GetAsync(Guid accountId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Accounts.FirstOrDefault(x => x.AccountId == accountId));
        }

        public Task SaveAsync(ProviderAccount account, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Accounts.RemoveAll(x => x.AccountId == account.AccountId);
            Accounts.Add(account);
            return Task.CompletedTask;
        }

        public Task<bool> DeleteAsync(Guid accountId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Accounts.RemoveAll(x => x.AccountId == accountId) > 0);
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
