using AIOrchestrator.Infrastructure.Security;
using Xunit;

namespace AIOrchestrator.Core.Tests.Security;

public sealed class WindowsCredentialManagerSecretStoreTests
{
    [Fact]
    public async Task StoreRetrieveAndDeleteRoundTripOnWindows()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var store = new WindowsCredentialManagerSecretStore();
        var secret = "test-secret-" + Guid.NewGuid().ToString("N");
        var reference = await store.StoreAsync(secret, CancellationToken.None);
        try
        {
            Assert.Matches("^[0-9a-f]{32}$", reference);
            Assert.Equal(secret, await store.RetrieveAsync(reference, CancellationToken.None));
        }
        finally
        {
            await store.DeleteAsync(reference, CancellationToken.None);
        }
        Assert.Null(await store.RetrieveAsync(reference, CancellationToken.None));
    }

    [Fact]
    public async Task InvalidReferenceIsRejected()
    {
        var store = new WindowsCredentialManagerSecretStore();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.RetrieveAsync("not-a-reference", CancellationToken.None));
    }
}
