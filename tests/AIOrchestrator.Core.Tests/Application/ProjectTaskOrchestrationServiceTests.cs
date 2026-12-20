using System.Text.Json;
using AIOrchestrator.Application.Execution;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Core.Routing;
using Xunit;

namespace AIOrchestrator.Core.Tests.Application;

public sealed class ProjectTaskOrchestrationServiceTests
{
    private static readonly ModelDescriptor Planner = Model(
        "planner-provider", "planner-model", CostClass.FreeVerified);
    private static readonly ModelDescriptor WorkerA = Model(
        "worker-a", "worker-a-model", CostClass.FreeVerified);
    private static readonly ModelDescriptor WorkerB = Model(
        "worker-b", "worker-b-model", CostClass.FreeTierWithLimits);
    private static readonly ModelDescriptor Paid = Model(
        "paid-provider", "paid-model", CostClass.Paid);

    [Fact]
    public async Task AssignsIndependentPackagesAcrossProvidersAndWrapsSmallWorkerPool()
    {
        var plan = Plan(
            ("engine", "src/GameEngine.cs"),
            ("screen", "src/GameScreen.kt"),
            ("tests", "tests/GameEngineTests.kt"));
        var gateway = new FakeGateway([Planner, WorkerA, WorkerB, Paid], plan);
        var service = new ProjectTaskOrchestrationService(gateway);

        var result = await service.RunAsync(
            "Create a Snake game.",
            "Android Kotlin project.",
            Planner.ProviderId,
            Planner.ModelId,
            useCopilotPlanner: false,
            copilotFreePlanAndAdditionalUsageConfirmed: false,
            progress: null,
            CancellationToken.None);

        Assert.Equal(3, result.Plan.Tasks.Count);
        Assert.Equal(3, result.Workers.Count);
        Assert.Equal(3, result.CombinedProposal.Edits.Count);
        Assert.Equal(1, gateway.StructuredPlannerCalls);
        Assert.DoesNotContain("\"type\":\"message\"", gateway.SystemPrompts[0]);
        Assert.Equal(new[] { "worker-a", "worker-b", "worker-a" },
            result.Workers.Select(worker => worker.ProviderId));
        Assert.DoesNotContain(gateway.ProviderCalls, call => call.ProviderId == Paid.ProviderId);
        Assert.Equal(4, gateway.ProviderCalls.Count);
    }


    [Fact]
    public async Task RepairsMalformedWorkerProposalOnceUsingTheSameExactFreeModel()
    {
        var plan = Plan(("sorter", "sorter.py"));
        var gateway = new FakeGateway([Planner, WorkerA], plan);
        gateway.WorkerResponses.Enqueue("I will create the file now.");
        gateway.WorkerResponses.Enqueue(JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            summary = "Create the rainbow sorter.",
            edits = new[]
            {
                new
                {
                    path = "sorter.py",
                    operation = "create",
                    content = "def sort_colors(colors):\\n    return colors"
                }
            }
        }));
        var service = new ProjectTaskOrchestrationService(gateway);

        var result = await service.RunAsync(
            "Create a rainbow color sorter.",
            null,
            Planner.ProviderId,
            Planner.ModelId,
            useCopilotPlanner: false,
            copilotFreePlanAndAdditionalUsageConfirmed: false,
            progress: null,
            CancellationToken.None);

        Assert.Single(result.Workers);
        Assert.Equal("sorter.py", result.CombinedProposal.Edits[0].RelativePath);
        Assert.Equal(3, gateway.ProviderCalls.Count);
        Assert.Equal(gateway.ProviderCalls[1], gateway.ProviderCalls[2]);
        Assert.Contains("correct the rejected worker response", gateway.SystemPrompts[2].ToLowerInvariant());
        Assert.DoesNotContain("outer json message envelope", gateway.SystemPrompts[1].ToLowerInvariant());
        Assert.Contains("host checks that a create target is absent", gateway.SystemPrompts[1].ToLowerInvariant());
        Assert.Contains("block because", gateway.SystemPrompts[1].ToLowerInvariant());
        Assert.Contains("path existence is unknown", gateway.SystemPrompts[1].ToLowerInvariant());
    }

    [Fact]
    public async Task CorrectsWorkerThatReturnsMoreEditsThanItsOwnedPaths()
    {
        var plan = Plan(("sorter", "constants/rainbow_order.py"));
        var gateway = new FakeGateway([Planner, WorkerA], plan);
        gateway.WorkerResponses.Enqueue(JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            summary = "Create rainbow order constants and helper.",
            edits = new[]
            {
                new
                {
                    path = "constants/rainbow_order.py",
                    operation = "create",
                    content = "RAINBOW = ['Red', 'Orange', 'Yellow', 'Green', 'Blue', 'Indigo', 'Violet']"
                },
                new
                {
                    path = "utils/rainbow_rank.py",
                    operation = "create",
                    content = "def rank(color): return 0"
                }
            }
        }));
        gateway.WorkerResponses.Enqueue(JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            summary = "Create rainbow order constants and rank helper in the owned file.",
            edits = new[]
            {
                new
                {
                    path = "constants/rainbow_order.py",
                    operation = "create",
                    content = "RAINBOW = ['Red', 'Orange', 'Yellow', 'Green', 'Blue', 'Indigo', 'Violet']\\nRANK = {color: index for index, color in enumerate(RAINBOW)}\\ndef rank(color): return RANK.get(color)"
                }
            }
        }));
        var service = new ProjectTaskOrchestrationService(gateway);

        var result = await service.RunAsync(
            "Implement the rainbow order constants.",
            null,
            Planner.ProviderId,
            Planner.ModelId,
            useCopilotPlanner: false,
            copilotFreePlanAndAdditionalUsageConfirmed: false,
            progress: null,
            CancellationToken.None);

        Assert.Single(result.Workers);
        Assert.Single(result.CombinedProposal.Edits);
        Assert.Equal("constants/rainbow_order.py", result.CombinedProposal.Edits[0].RelativePath);
        Assert.Equal(3, gateway.ProviderCalls.Count);
        Assert.Equal(gateway.ProviderCalls[1], gateway.ProviderCalls[2]);
        Assert.Contains("exactly one edit for each path",
            gateway.SystemPrompts[1].ToLowerInvariant());
        Assert.Contains("exactly one edit for every path",
            gateway.SystemPrompts[2].ToLowerInvariant());
    }

    [Fact]
    public async Task CopilotIsUsedOnceForPlanningAndNeverAsAWorker()
    {
        var plan = Plan(("engine", "src/GameEngine.cs"), ("ui", "src/GameScreen.kt"));
        var gateway = new FakeGateway([WorkerA, WorkerB, Paid], plan);
        var service = new ProjectTaskOrchestrationService(gateway);

        var result = await service.RunAsync(
            "Create a Snake game.",
            null,
            plannerProviderId: null,
            plannerModelId: null,
            useCopilotPlanner: true,
            copilotFreePlanAndAdditionalUsageConfirmed: true,
            progress: null,
            CancellationToken.None);

        Assert.Equal(1, gateway.CopilotPlannerCalls);
        Assert.Equal(2, gateway.ProviderCalls.Count);
        Assert.All(result.Workers, worker =>
            Assert.NotEqual("github-copilot", worker.ProviderId));
        Assert.DoesNotContain(gateway.ProviderCalls, call => call.ProviderId == Paid.ProviderId);
    }

    [Fact]
    public async Task RejectsMalformedPlanBeforeAnyWorkerIsDispatched()
    {
        const string invalidPlan = """
            {
              "schemaVersion": 1,
              "summary": "Invalid dependency",
              "tasks": [
                {
                  "id": "one",
                  "title": "One",
                  "description": "First task",
                  "acceptanceCriteria": ["done"],
                  "dependsOn": ["missing"],
                  "ownedPaths": ["src/One.cs"]
                }
              ]
            }
            """;
        var gateway = new FakeGateway([Planner, WorkerA], invalidPlan);
        var service = new ProjectTaskOrchestrationService(gateway);

        var exception = await Assert.ThrowsAsync<System.IO.InvalidDataException>(() => service.RunAsync(
            "Build a feature.", null, Planner.ProviderId, Planner.ModelId,
            useCopilotPlanner: false, copilotFreePlanAndAdditionalUsageConfirmed: false,
            progress: null, CancellationToken.None));

        Assert.Contains("after one format-correction attempt", exception.Message);
        Assert.Equal(2, gateway.ProviderCalls.Count);
        Assert.Equal(gateway.ProviderCalls[0], gateway.ProviderCalls[1]);
    }

    [Fact]
    public async Task RepairsMalformedPlannerOutputOnceUsingTheSameExactFreeModel()
    {
        const string invalidPlan = """
            {
              "schemaVersion": 1,
              "summary": "A simple rainbow sorter",
              "tasks": []
            }
            """;
        var gateway = new FakeGateway([Planner, WorkerA], Plan(("sorter", "sorter.py")));
        gateway.PlannerResponses.Enqueue(invalidPlan);
        gateway.PlannerResponses.Enqueue(Plan(("sorter", "sorter.py")));
        var service = new ProjectTaskOrchestrationService(gateway);

        var result = await service.RunAsync(
            "Create a rainbow color sorter.",
            null,
            Planner.ProviderId,
            Planner.ModelId,
            useCopilotPlanner: false,
            copilotFreePlanAndAdditionalUsageConfirmed: false,
            progress: null,
            CancellationToken.None);

        Assert.Single(result.Workers);
        Assert.Equal(2, gateway.StructuredPlannerCalls);
        Assert.Equal(3, gateway.ProviderCalls.Count);
        Assert.Equal(gateway.ProviderCalls[0], gateway.ProviderCalls[1]);
        Assert.Contains("correct the rejected project task plan",
            gateway.SystemPrompts[1].ToLowerInvariant());
        Assert.Contains("create exactly one task",
            gateway.SystemPrompts[0].ToLowerInvariant());
    }

    [Fact]
    public async Task BlocksCopilotPlannerWithoutFreeAndZeroBudgetAttestation()
    {
        var gateway = new FakeGateway([WorkerA], Plan(("one", "src/One.cs")));
        var service = new ProjectTaskOrchestrationService(gateway);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RunAsync(
            "Build a feature.", null, null, null,
            useCopilotPlanner: true, copilotFreePlanAndAdditionalUsageConfirmed: false,
            progress: null, CancellationToken.None));

        Assert.Equal(0, gateway.CopilotPlannerCalls);
        Assert.Empty(gateway.ProviderCalls);
    }

    [Fact]
    public void ParserRejectsCyclesAndOverlappingPathOwnership()
    {
        const string cycle = """
            {
              "schemaVersion": 1,
              "summary": "cycle",
              "tasks": [
                {
                  "id": "a",
                  "title": "A",
                  "description": "Task A",
                  "acceptanceCriteria": ["done"],
                  "dependsOn": ["b"],
                  "ownedPaths": ["src/a.kt"]
                },
                {
                  "id": "b",
                  "title": "B",
                  "description": "Task B",
                  "acceptanceCriteria": ["done"],
                  "dependsOn": ["a"],
                  "ownedPaths": ["src/b.kt"]
                }
              ]
            }
            """;
        const string overlap = """
            {
              "schemaVersion": 1,
              "summary": "overlap",
              "tasks": [
                {
                  "id": "a",
                  "title": "A",
                  "description": "Task A",
                  "acceptanceCriteria": ["done"],
                  "dependsOn": [],
                  "ownedPaths": ["src"]
                },
                {
                  "id": "b",
                  "title": "B",
                  "description": "Task B",
                  "acceptanceCriteria": ["done"],
                  "dependsOn": [],
                  "ownedPaths": ["src/b.kt"]
                }
              ]
            }
            """;

        Assert.Throws<ProjectTaskPlanFormatException>(() => ProjectTaskPlanParser.Parse(cycle));
        Assert.Throws<ProjectTaskPlanFormatException>(() => ProjectTaskPlanParser.Parse(overlap));
    }

    private static ModelDescriptor Model(string provider, string model, CostClass cost) =>
        new(
            provider,
            model,
            provider + " " + model,
            new ModelCapabilities(
                TextInput: true,
                TextOutput: true,
                Streaming: true,
                ImageInput: false,
                FileInput: false,
                ToolCalling: false,
                ContextWindowTokens: 16_384),
            cost);

    private static string Plan(params (string Id, string Path)[] items) =>
        JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            summary = "Implement the Snake Android game.",
            tasks = items.Select(item => new
            {
                id = item.Id,
                title = "Implement " + item.Id,
                description = "Implement the " + item.Id + " part of the game.",
                acceptanceCriteria = new[] { item.Id + " behavior is covered." },
                dependsOn = Array.Empty<string>(),
                ownedPaths = new[] { item.Path }
            })
        });

    private sealed class FakeGateway(
        IReadOnlyList<ModelDescriptor> models,
        string plan) : IProjectTaskModelGateway
    {
        public List<(string ProviderId, string ModelId)> ProviderCalls { get; } = [];
        public List<string> SystemPrompts { get; } = [];
        public Queue<string> WorkerResponses { get; } = new();
        public Queue<string> PlannerResponses { get; } = new();
        public int CopilotPlannerCalls { get; private set; }
        public int StructuredPlannerCalls { get; private set; }

        public Task<IReadOnlyList<ModelDescriptor>> GetAvailableModelsAsync(
            CancellationToken cancellationToken) =>
            Task.FromResult(models);

        public Task<string> ExecuteStructuredProviderAsync(
            ModelDescriptor model,
            string systemPrompt,
            string userPrompt,
            int maximumOutputTokens,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ProviderCalls.Add((model.ProviderId, model.ModelId));
            SystemPrompts.Add(systemPrompt);
            if (string.Equals(model.ModelId, Planner.ModelId, StringComparison.Ordinal))
            {
                StructuredPlannerCalls++;
                return Task.FromResult(PlannerResponses.Count > 0 ? PlannerResponses.Dequeue() : plan);
            }
            if (WorkerResponses.Count > 0)
                return Task.FromResult(WorkerResponses.Dequeue());

            using var document = JsonDocument.Parse(userPrompt);
            var assignedTask = document.RootElement.GetProperty("assignedTask");
            var ownedPaths = assignedTask.GetProperty("ownedPaths");
            var path = ownedPaths[0].GetString()!;
            var proposal = JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                summary = "Worker proposal for " + path,
                edits = new[]
                {
                    new
                    {
                        path,
                        operation = "create",
                        expectedSha256 = (string?)null,
                        content = "// proposed content"
                    }
                }
            });
            return Task.FromResult(proposal);
        }

        public Task<string> ExecuteCopilotPlannerAsync(
            string prompt,
            bool freePlanAndAdditionalUsageConfirmed,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CopilotPlannerCalls++;
            if (!freePlanAndAdditionalUsageConfirmed)
                throw new InvalidOperationException("Copilot attestation missing.");
            return Task.FromResult(plan);
        }
    }
}
