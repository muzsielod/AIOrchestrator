using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Providers;
using Xunit;

namespace AIOrchestrator.Core.Tests.Accounts;

public sealed class JsonProviderAccountStoreTests
{
    [Fact]
    public async Task Store_PersistsNonSecretMetadataAndSupportsUpdateDelete()
    {
        var directory = Path.Combine(Path.GetTempPath(), "AIOrchestratorTests", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "accounts.json");
        try
        {
            var store = new JsonProviderAccountStore(path);
            var account = new ProviderAccount(
                Guid.NewGuid(), "provider", "Personal", ProviderAuthKind.ApiKey,
                ProviderConnectionState.Connected, EntitlementState.Free, BillingState.FreeAllowance,
                "vault-ref-123", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);

            await store.SaveAsync(account, CancellationToken.None);
            var reopenedStore = new JsonProviderAccountStore(path);
            var loaded = await reopenedStore.GetAsync(account.AccountId, CancellationToken.None);

            Assert.Equal(account, loaded);
            var json = await File.ReadAllTextAsync(path);
            Assert.Contains("vault-ref-123", json);
            Assert.DoesNotContain("api-key-secret-value", json);

            Assert.True(await reopenedStore.DeleteAsync(account.AccountId, CancellationToken.None));
            Assert.Empty(await reopenedStore.GetAllAsync(CancellationToken.None));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Store_RejectsRawLookingApiKeyAsSecretReference()
    {
        var directory = Path.Combine(Path.GetTempPath(), "AIOrchestratorTests", Guid.NewGuid().ToString("N"));
        var store = new JsonProviderAccountStore(Path.Combine(directory, "accounts.json"));
        var keyLikeValue = "sk-" + new string('a', 48);
        var account = new ProviderAccount(
            Guid.NewGuid(), "provider", "Personal", ProviderAuthKind.ApiKey,
            ProviderConnectionState.Connected, EntitlementState.Unknown, BillingState.Unknown,
            keyLikeValue, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.SaveAsync(account, CancellationToken.None));
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}
