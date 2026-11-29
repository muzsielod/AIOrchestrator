using AIOrchestrator.Core.Providers;
using Xunit;

namespace AIOrchestrator.Core.Tests.Providers;

public sealed class ProviderRegistryTests
{
    [Fact]
    public void Register_RejectsDuplicateProviderIdsIgnoringCase()
    {
        var registry = new ProviderRegistry();
        registry.Register(new StubProvider("Example"));

        Assert.Throws<InvalidOperationException>(
            () => registry.Register(new StubProvider("example")));
    }

    [Fact]
    public void GetAll_ReturnsStableSortedSnapshot()
    {
        var registry = new ProviderRegistry();
        registry.Register(new StubProvider("zeta"));
        registry.Register(new StubProvider("alpha"));

        Assert.Equal(new[] { "alpha", "zeta" }, registry.GetAll().Select(item => item.ProviderId));
    }

    [Fact]
    public void Remove_RemovesRegisteredProvider()
    {
        var registry = new ProviderRegistry();
        registry.Register(new StubProvider("local"));

        Assert.True(registry.Remove("LOCAL"));
        Assert.False(registry.TryGet("local", out _));
    }

    private sealed class StubProvider(string providerId) : IAiProvider
    {
        public string ProviderId { get; } = providerId;
        public IReadOnlyList<ProviderAuthOption> SupportedAuthentication => [];

        public Task<IReadOnlyList<ModelDescriptor>> GetModelsAsync(
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ModelDescriptor>>([]);

        public Task<ProviderStatus> CheckHealthAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderStatus(ProviderHealth.Available, DateTimeOffset.UtcNow, null));

        public async IAsyncEnumerable<string> StreamAsync(
            ProviderRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}
