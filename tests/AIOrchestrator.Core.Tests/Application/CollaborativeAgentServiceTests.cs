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
        "ollama-local", "qwen-local", "Qwen Local",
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
            Capabilities = LocalModel.Capabilities with { ContextWindowTokens = 8192 }
        };
        var executor = new FakeExecutor(smallContextModel,
            "Plan output", ValidProposalJson, "Review findings", "Test matrix");
        var service = new CollaborativeAgentService(executor);

        await CollectAsync(service.RunAsync("qwen-local", "Do work.", CancellationToken.None));

        Assert.InRange(executor.Requests[0].MaxOutputTokens!.Value, 1, 1536);
        Assert.InRange(executor.Requests[1].MaxOutputTokens!.Value, 1, 3072);
    }

    [Fact]
    public async Task AutomaticallyAssignsLightAndStrongInstalledModelsToDifferentRoles()
    {
        var plannerModel = LocalModel with
        {
            ModelId = "local-3b",
            DisplayName = "Local 3B",
            RuntimeMetadata = new ModelRuntimeMetadata(ParameterCount: 3_000_000_000,
                ParameterSize: "3B", SizeBytes: 2_000_000_000)
        };
        var reviewerModel = LocalModel with
        {
            ModelId = "local-7b",
            DisplayName = "Local 7B",
            RuntimeMetadata = new ModelRuntimeMetadata(ParameterCount: 7_000_000_000,
                ParameterSize: "7B", SizeBytes: 4_500_000_000)
        };
        var implementerModel = LocalModel with
        {
            ModelId = "local-14b",
            DisplayName = "Local 14B",
            RuntimeMetadata = new ModelRuntimeMetadata(ParameterCount: 14_000_000_000,
                ParameterSize: "14B", SizeBytes: 9_000_000_000)
        };
        var executor = new FakeExecutor([plannerModel, reviewerModel, implementerModel],
            "Plan output", ValidProposalJson, "Review findings", "Test matrix");
        var service = new CollaborativeAgentService(executor);

        var turns = await CollectAsync(service.RunAutomaticallyAsync(
            "Build a bounded feature.", CancellationToken.None, fallbackModelId: "local-7b"));

        Assert.Equal(new[] { "local-3b", "local-14b", "local-7b", "local-3b" },
            turns.Select(turn => turn.ModelId));
        Assert.Contains("Smallest compatible", turns[0].ModelSelectionReason, StringComparison.Ordinal);
        Assert.Contains("Largest compatible", turns[1].ModelSelectionReason, StringComparison.Ordinal);
        Assert.Contains("different model", turns[2].ModelSelectionReason, StringComparison.OrdinalIgnoreCase);
        Assert.True(executor.Requests[1].JsonMode);
        Assert.Equal(4, executor.Requests.Count);
    }

    [Fact]
    public async Task AutomaticSelectionUsesFallbackWhenSizingMetadataIsUnknown()
    {
        var executor = new FakeExecutor(
            [LocalModel, LocalModel with { ModelId = "other-local", DisplayName = "Other Local" }],
            "Plan output", ValidProposalJson, "Review findings", "Test matrix");
        var service = new CollaborativeAgentService(executor);

        var turns = await CollectAsync(service.RunAutomaticallyAsync(
            "Do work.", CancellationToken.None, fallbackModelId: "qwen-local"));

        Assert.All(turns.Where(turn => turn.Role != CollaborativeAgentRole.Reviewer),
            turn => Assert.Equal("qwen-local", turn.ModelId));
        Assert.Equal("other-local", turns[2].ModelId);
        Assert.Contains("comparable model-size metadata", turns[0].ModelSelectionReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AutomaticSelectionNeverUsesCloudModels()
    {
        var cloudModel = LocalModel with
        {
            ProviderId = "openrouter",
            ModelId = "cloud-model",
            DisplayName = "Cloud Model"
        };
        var executor = new FakeExecutor([LocalModel, cloudModel],
            "Plan output", ValidProposalJson, "Review findings", "Test matrix");
        var service = new CollaborativeAgentService(executor);

        var turns = await CollectAsync(service.RunAutomaticallyAsync("Do work."));

        Assert.DoesNotContain(turns, turn => turn.ModelId == cloudModel.ModelId);
    }

    [Fact]
    public async Task AutomaticSelectionRejectsModelsWithInsufficientReportedContext()
    {
        var tooSmall = LocalModel with
        {
            ModelId = "tiny-context",
            Capabilities = LocalModel.Capabilities with { ContextWindowTokens = 512 },
            RuntimeMetadata = new ModelRuntimeMetadata(ParameterCount: 1_000_000_000)
        };
        var adequate = LocalModel with
        {
            ModelId = "adequate-context",
            Capabilities = LocalModel.Capabilities with { ContextWindowTokens = 8192 },
            RuntimeMetadata = new ModelRuntimeMetadata(ParameterCount: 7_000_000_000)
        };
        var executor = new FakeExecutor([tooSmall, adequate],
            "Plan output", ValidProposalJson, "Review findings", "Test matrix");
        var service = new CollaborativeAgentService(executor);

        var turns = await CollectAsync(service.RunAutomaticallyAsync("Do work."));

        Assert.All(turns, turn => Assert.Equal("adequate-context", turn.ModelId));
    }

    [Fact]
    public async Task AutomaticSelectionUsesLoadedContextInsteadOfArchitectureMaximum()
    {
        var loadedWithSmallContext = LocalModel with
        {
            ModelId = "loaded-small-context",
            Capabilities = LocalModel.Capabilities with { ContextWindowTokens = 32768 },
            RuntimeMetadata = new ModelRuntimeMetadata(
                ParameterCount: 1_000_000_000,
                IsLoaded: true,
                LoadedContextWindowTokens: 2048)
        };
        var adequate = LocalModel with
        {
            ModelId = "adequate-context",
            Capabilities = LocalModel.Capabilities with { ContextWindowTokens = 8192 },
            RuntimeMetadata = new ModelRuntimeMetadata(ParameterCount: 7_000_000_000)
        };
        var executor = new FakeExecutor([loadedWithSmallContext, adequate],
            "Plan output", ValidProposalJson, "Review findings", "Test matrix");
        var service = new CollaborativeAgentService(executor);

        var turns = await CollectAsync(service.RunAutomaticallyAsync("Do work."));

        Assert.Equal("loaded-small-context", turns[0].ModelId);
        Assert.Equal("adequate-context", turns[1].ModelId);
        Assert.Equal(CollaborativeAgentRole.Implementer, turns[1].Role);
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

    private sealed class FakeExecutor : ICollaborativeAgentModelExecutor
    {
        private readonly IReadOnlyList<ModelDescriptor> _models;
        private readonly string[] _outputs;
        private int _index;

        public FakeExecutor(ModelDescriptor model, params string[] outputs)
            : this([model], outputs) { }

        public FakeExecutor(IReadOnlyList<ModelDescriptor> models, params string[] outputs)
        {
            _models = models;
            _outputs = outputs;
        }

        public List<ProviderRequest> Requests { get; } = [];

        public Task<IReadOnlyList<ModelDescriptor>> GetAvailableModelsAsync(CancellationToken cancellationToken) =>
            Task.FromResult(_models);

        public async IAsyncEnumerable<string> StreamAsync(
            string modelId, ProviderRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Contains(_models, model => model.ModelId == modelId);
            Requests.Add(request);
            var output = _index < _outputs.Length ? _outputs[_index] : "No output configured.";
            _index++;
            await Task.Yield();
            yield return output;
        }
    }
}
