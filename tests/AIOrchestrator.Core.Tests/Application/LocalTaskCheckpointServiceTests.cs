using AIOrchestrator.Application.Execution;
using AIOrchestrator.Core.Execution;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Core.Routing;
using Xunit;

namespace AIOrchestrator.Core.Tests.Application;

public sealed class LocalTaskCheckpointServiceTests
{
    [Fact]
    public async Task StoresHostBoundFreeOnlyCheckpointAndReturnsBoundWaitProposal()
    {
        var store = new FakeCheckpointStore();
        var service = new LocalTaskCheckpointService(store);
        var taskId = Guid.NewGuid();
        var request = new ProviderRequest("qwen2.5-coder:7b", "system", "prompt", [], 128);
        var proposal = await service.CreateWaitProposalAsync(taskId,
            new TaskRequirements(false, false, false, null, "coding"), request,
            UsagePolicyMode.FreeOnly, WaitReason.ProviderUnavailable,
            new LlmWaitSuggestion(TimeSpan.FromMinutes(2), "The local model service may recover shortly."),
            CancellationToken.None);

        Assert.Equal(taskId, proposal.TaskId);
        Assert.Equal(OllamaWaitDependencyProbe.ForModel(request.ModelId), proposal.DependencyId);
        Assert.Equal(store.Reference, proposal.CheckpointReferenceId);
        Assert.Equal(TimeSpan.FromMinutes(2), proposal.SuggestedDelay);
        Assert.Contains(taskId.ToString(), System.Text.Encoding.UTF8.GetString(store.Payload!));
    }

    [Fact]
    public async Task RejectsNonFreeOnlyCheckpointBeforePersisting()
    {
        var store = new FakeCheckpointStore();
        var service = new LocalTaskCheckpointService(store);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateWaitProposalAsync(
            Guid.NewGuid(), new TaskRequirements(false, false, false, null, "coding"),
            new ProviderRequest("model", "", "prompt", [], 32), UsagePolicyMode.AskBeforePaid,
            WaitReason.ProviderUnavailable, new LlmWaitSuggestion(TimeSpan.FromMinutes(1), "wait"),
            CancellationToken.None));
        Assert.Null(store.Payload);
    }

    private sealed class FakeCheckpointStore : ITaskCheckpointStore
    {
        public byte[]? Payload { get; private set; }
        public string Reference { get; } = Guid.NewGuid().ToString("N");
        public Task<string> SaveAsync(ReadOnlyMemory<byte> checkpoint, CancellationToken cancellationToken)
        {
            Payload = checkpoint.ToArray();
            return Task.FromResult(Reference);
        }
        public Task<byte[]?> LoadAsync(string referenceId, CancellationToken cancellationToken) =>
            Task.FromResult(Payload?.ToArray());
        public Task DeleteAsync(string referenceId, CancellationToken cancellationToken)
        {
            Payload = null;
            return Task.CompletedTask;
        }
    }
}
