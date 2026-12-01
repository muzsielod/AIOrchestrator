using AIOrchestrator.Application.Accounts;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Providers;
using Xunit;

namespace AIOrchestrator.Core.Tests.Accounts;

public sealed class SecretStoreProviderCredentialAvailabilityProbeTests
{
    [Fact]
    public async Task ApiKeyAccountIsAvailableOnlyWhenItsVaultReferenceResolves()
    {
        var secrets = new FakeSecretStore();
        var reference = await secrets.StoreAsync("test-api-key", CancellationToken.None);
        var probe = new SecretStoreProviderCredentialAvailabilityProbe(secrets);
        var account = Account(ProviderAuthKind.ApiKey, reference);

        Assert.True(await probe.IsAvailableAsync(account, CancellationToken.None));

        await secrets.DeleteAsync(reference, CancellationToken.None);
        Assert.False(await probe.IsAvailableAsync(account, CancellationToken.None));
    }

    [Fact]
    public async Task MissingCredentialReturnsFalse()
    {
        var probe = new SecretStoreProviderCredentialAvailabilityProbe(new FakeSecretStore());
        var account = Account(ProviderAuthKind.ApiKey, Guid.NewGuid().ToString("N"));

        Assert.False(await probe.IsAvailableAsync(account, CancellationToken.None));
    }

    [Fact]
    public async Task OfficialCliCredentialIsNotInferredFromAnExternalReference()
    {
        var secrets = new FakeSecretStore();
        var probe = new SecretStoreProviderCredentialAvailabilityProbe(secrets);
        var account = Account(ProviderAuthKind.OfficialCli, "copilot-cli:default");

        Assert.False(await probe.IsAvailableAsync(account, CancellationToken.None));
        Assert.Equal(0, secrets.RetrieveCount);
    }

    private static ProviderAccount Account(ProviderAuthKind authenticationKind, string secretReference) =>
        new(Guid.NewGuid(), "test-provider", "Test account", authenticationKind,
            ProviderConnectionState.Connected, EntitlementState.Unknown, BillingState.Unknown,
            secretReference, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);

    private sealed class FakeSecretStore : ISecretStore
    {
        private readonly Dictionary<string, string> _items = new(StringComparer.Ordinal);

        public int RetrieveCount { get; private set; }

        public Task<string> StoreAsync(string secret, CancellationToken cancellationToken)
        {
            var id = Guid.NewGuid().ToString("N");
            _items[id] = secret;
            return Task.FromResult(id);
        }

        public Task<string?> RetrieveAsync(string referenceId, CancellationToken cancellationToken)
        {
            RetrieveCount++;
            return Task.FromResult(_items.GetValueOrDefault(referenceId));
        }

        public Task ReplaceAsync(string referenceId, string secret, CancellationToken cancellationToken)
        {
            if (!_items.ContainsKey(referenceId))
                throw new KeyNotFoundException();
            _items[referenceId] = secret;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string referenceId, CancellationToken cancellationToken)
        {
            _items.Remove(referenceId);
            return Task.CompletedTask;
        }
    }
}
