using System.Security.Cryptography;
using System.Text;
using AIOrchestrator.Infrastructure.Security;
using Xunit;

namespace AIOrchestrator.Core.Tests.Security;

public sealed class WindowsDpapiTaskCheckpointStoreTests
{
    [Fact]
    public async Task SaveAndLoadRoundTripsWithoutWritingPlaintextToDisk()
    {
        if (!OperatingSystem.IsWindows()) return;

        var directory = CreateDirectory();
        var store = new WindowsDpapiTaskCheckpointStore(directory);
        var content = Encoding.UTF8.GetBytes("private checkpoint payload");
        var reference = await store.SaveAsync(content, CancellationToken.None);

        Assert.Matches("^[0-9a-f]{32}$", reference);
        var files = Directory.GetFiles(directory, "*.dpapi");
        var file = Assert.Single(files);
        var encrypted = await File.ReadAllBytesAsync(file);
        Assert.NotEqual(content, encrypted);
        Assert.DoesNotContain(content, encrypted);
        var restored = await store.LoadAsync(reference, CancellationToken.None);
        Assert.Equal(content, restored);

        CryptographicOperations.ZeroMemory(restored!);
        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public async Task TamperedCiphertextCannotBeLoaded()
    {
        if (!OperatingSystem.IsWindows()) return;

        var directory = CreateDirectory();
        var store = new WindowsDpapiTaskCheckpointStore(directory);
        var reference = await store.SaveAsync(Encoding.UTF8.GetBytes("checkpoint"), CancellationToken.None);
        var path = Directory.GetFiles(directory, "*.dpapi").Single();
        var encrypted = await File.ReadAllBytesAsync(path);
        encrypted[^1] ^= 0x5A;
        await File.WriteAllBytesAsync(path, encrypted);

        await Assert.ThrowsAsync<System.ComponentModel.Win32Exception>(
            () => store.LoadAsync(reference, CancellationToken.None));
        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public async Task MissingCheckpointReturnsNullAndDeleteIsIdempotent()
    {
        if (!OperatingSystem.IsWindows()) return;

        var directory = CreateDirectory();
        var store = new WindowsDpapiTaskCheckpointStore(directory);
        var reference = Guid.NewGuid().ToString("N");

        Assert.Null(await store.LoadAsync(reference, CancellationToken.None));
        await store.DeleteAsync(reference, CancellationToken.None);
        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public async Task InvalidReferenceIsRejected()
    {
        if (!OperatingSystem.IsWindows()) return;

        var store = new WindowsDpapiTaskCheckpointStore(CreateDirectory());
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.LoadAsync("../outside", CancellationToken.None));
    }

    [Fact]
    public async Task EmptyCheckpointIsRejected()
    {
        if (!OperatingSystem.IsWindows()) return;

        var store = new WindowsDpapiTaskCheckpointStore(CreateDirectory());
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.SaveAsync(ReadOnlyMemory<byte>.Empty, CancellationToken.None));
    }

    private static string CreateDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "AIOrchestrator-CheckpointTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
