using System.Runtime.CompilerServices;
using System.Text.Json;
using AIOrchestrator.Application.Execution;
using AIOrchestrator.Core.Execution;
using AIOrchestrator.Core.Providers;
using Xunit;

namespace AIOrchestrator.Core.Tests.Application;

public sealed class CollaborativeAgentServiceTests
{
    private static readonly ModelDescriptor LocalModel = new(
        "ollama", "qwen-local", "Qwen Local",
        new ModelCapabilities(true, true, true, false, false, false, 8192),
        CostClass.FreeVerified);

    [Fact]
    public async Task RunsPlannerImplementerReviewerTesterInOrderOnOneVerifiedFreeModel()
    {
        var executor = new FakeExecutor(LocalModel,
            "Plan output", ValidProposalJson, "Review findings", "Test matrix");
        var service = new CollaborativeAgentService(executor);

        var turns = await CollectAsync(service.RunAsync("qwen-local", "Build a bounded feature.", CancellationToken.None, "Architecture: modular monolith; .NET 10; local-first."));

        Assert.Equal(new[]
        {
            CollaborativeAgentRole.Planner,
            CollaborativeAgentRole.Implementer,
            CollaborativeAgentRole.Reviewer,
            CollaborativeAgentRole.Tester
        }, turns.Select(turn => turn.Role));
        Assert.Equal(4, executor.Requests.Count);
        Assert.All(turns, turn => Assert.Equal("qwen-local", turn.ModelId));
        Assert.All(turns, turn => Assert.Equal(turns[0].SessionId, turn.SessionId));
        Assert.Equal(new[] { 1, 2, 3, 4 }, turns.Select(turn => turn.Sequence));
        Assert.Contains("Plan output", executor.Requests[1].UserPrompt);
        Assert.Contains("Add a safe feature", executor.Requests[2].UserPrompt);
        Assert.Contains("Review findings", executor.Requests[3].UserPrompt);
        Assert.Contains("Tester role", executor.Requests[3].SystemPrompt);
        Assert.False(executor.Requests[0].JsonMode);
        Assert.True(executor.Requests[1].JsonMode);
        Assert.False(executor.Requests[2].JsonMode);
        Assert.NotNull(turns[1].Proposal);
        Assert.Equal("Add a safe feature", turns[1].Proposal!.Summary);
        Assert.Equal("src/Feature.cs", Assert.Single(turns[1].Proposal.Edits).RelativePath);
        Assert.All(executor.Requests, request => Assert.Contains("Architecture: modular monolith", request.UserPrompt));
        Assert.All(executor.Requests, request => Assert.Contains("sharedProjectContext", request.UserPrompt));
    }

    [Fact]
    public async Task DisablesThinkingOnlyForModelsThatAdvertiseThinkingCapability()
    {
        var thinkingModel = LocalModel with
        {
            Capabilities = LocalModel.Capabilities with { SupportsThinking = true }
        };
        var executor = new FakeExecutor(thinkingModel,
            "Plan output", ValidProposalJson, "Review findings", "Test matrix");
        var service = new CollaborativeAgentService(executor);

        await CollectAsync(service.RunAsync("qwen-local", "Do work.", CancellationToken.None));

        Assert.All(executor.Requests, request => Assert.False(request.Think));
    }

    [Fact]
    public async Task LeavesThinkingPreferenceUnspecifiedForModelsWithUnknownCapability()
    {
        var executor = new FakeExecutor(LocalModel,
            "Plan output", ValidProposalJson, "Review findings", "Test matrix");
        var service = new CollaborativeAgentService(executor);

        await CollectAsync(service.RunAsync("qwen-local", "Do work.", CancellationToken.None));

        Assert.All(executor.Requests, request => Assert.Null(request.Think));
    }

    [Fact]
    public async Task ClampsRoleOutputBudgetToSelectedModelContextWindow()
    {
        var smallContextModel = LocalModel with
        {
            Capabilities = LocalModel.Capabilities with { ContextWindowTokens = 2048 }
        };
        var executor = new FakeExecutor(smallContextModel,
            "Plan output", ValidProposalJson, "Review findings", "Test matrix");
        var service = new CollaborativeAgentService(executor);

        await CollectAsync(service.RunAsync("qwen-local", "Do work.", CancellationToken.None));

        Assert.All(executor.Requests, request => Assert.InRange(request.MaxOutputTokens!.Value, 1, 1536));
    }

    [Fact]
    public async Task RejectsUnknownOrNotVerifiedFreeModelBeforeStartingAnyRole()
    {
        var paid = LocalModel with { CostClass = CostClass.Paid };
        var executor = new FakeExecutor(paid, "should not run");
        var service = new CollaborativeAgentService(executor);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await CollectAsync(service.RunAsync("qwen-local", "Do work.", CancellationToken.None)));

        Assert.Empty(executor.Requests);
    }

    [Fact]
    public async Task StopsWhenRoleOutputExceedsBoundAndDoesNotStartLaterRoles()
    {
        var executor = new FakeExecutor(LocalModel, new string('x', 8_001), "must not run");
        var service = new CollaborativeAgentService(executor);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await CollectAsync(service.RunAsync("qwen-local", "Do work.", CancellationToken.None)));

        Assert.Single(executor.Requests);
    }

    [Fact]
    public async Task InvalidImplementerJsonStopsBeforeReviewerAndTester()
    {
        var executor = new FakeExecutor(LocalModel, "Plan output", "not JSON", "must not run");
        var service = new CollaborativeAgentService(executor);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await CollectAsync(service.RunAsync("qwen-local", "Do work.", CancellationToken.None)));

        Assert.Contains("structured file-edit proposal", exception.Message, StringComparison.Ordinal);
        Assert.Equal(2, executor.Requests.Count);
        Assert.True(executor.Requests[1].JsonMode);
    }

    [Fact]
    public async Task EnforcesTaskSizeBeforeModelInvocation()
    {
        var executor = new FakeExecutor(LocalModel, "unused");
        var service = new CollaborativeAgentService(executor);

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await CollectAsync(service.RunAsync("qwen-local", new string('x', 8_001), CancellationToken.None)));

        Assert.Empty(executor.Requests);
    }


    [Fact]
    public async Task CancellationAfterPlannerStopsBeforeImplementer()
    {
        var executor = new FakeExecutor(LocalModel, "Plan output", "must not run");
        var service = new CollaborativeAgentService(executor);
        using var cancellation = new CancellationTokenSource();
        await using var iterator = service.RunAsync("qwen-local", "Do work.", cancellation.Token)
            .GetAsyncEnumerator();
        Assert.True(await iterator.MoveNextAsync());
        Assert.Equal(CollaborativeAgentRole.Planner, iterator.Current.Role);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await iterator.MoveNextAsync());
        Assert.Single(executor.Requests);
    }


    [Fact]
    public async Task RejectsOversizedSharedProjectContextBeforeModelInvocation()
    {
        var executor = new FakeExecutor(LocalModel, "unused");
        var service = new CollaborativeAgentService(executor);

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await CollectAsync(service.RunAsync("qwen-local", "Do work.", CancellationToken.None,
                new string('x', 4_001))));

        Assert.Empty(executor.Requests);
    }

    private const string ValidProposalJson = """
        {
          "schemaVersion": 1,
          "summary": "Add a safe feature",
          "edits": [
            {
              "path": "src/Feature.cs",
              "operation": "replace",
              "expectedSha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
              "content": "namespace Example;\\n"
            }
          ]
        }
        """;

    private static async Task<IReadOnlyList<CollaborativeAgentTurn>> CollectAsync(
        IAsyncEnumerable<CollaborativeAgentTurn> stream)
    {
        var turns = new List<CollaborativeAgentTurn>();
        await foreach (var turn in stream) turns.Add(turn);
        return turns;
    }

    private sealed class FakeExecutor(ModelDescriptor model, params string[] outputs)
        : ICollaborativeAgentModelExecutor
    {
        private int _index;
        public List<ProviderRequest> Requests { get; } = [];

        public Task<IReadOnlyList<ModelDescriptor>> GetAvailableModelsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ModelDescriptor>>([model]);

        public async IAsyncEnumerable<string> StreamAsync(
            string modelId, ProviderRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal(model.ModelId, modelId);
            Requests.Add(request);
            var output = _index < outputs.Length ? outputs[_index] : "No output configured.";
            _index++;
            await Task.Yield();
            yield return output;
        }
    }
}
