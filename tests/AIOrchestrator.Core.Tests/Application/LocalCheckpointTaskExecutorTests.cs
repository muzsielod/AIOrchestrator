using System.Net;
using System.Text;
using System.Text.Json;
using AIOrchestrator.Application.Execution;
using AIOrchestrator.Application.Providers;
using AIOrchestrator.Core.Approvals;
using AIOrchestrator.Core.Execution;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Core.Routing;
using AIOrchestrator.Infrastructure.Providers;
using Xunit;

namespace AIOrchestrator.Core.Tests.Application;

public sealed class LocalCheckpointTaskExecutorTests
{
    [Fact]
    public async Task ReplaysOnlyThroughLocalTaskServiceAndPersistsProtectedResult()
    {
        using var provider = new OllamaLocalProvider(new OllamaHandler());
        var registry = new ProviderRegistry();
        registry.Register(provider);
        var tasks = new LocalTaskExecutionService(
            new LocalProviderCatalogService(provider), new DefaultProviderRouter(),
            new ProviderInvocationCoordinator(registry, new InMemoryApprovalService()));
        var results = new FakeResultStore();
        var executor = new LocalCheckpointTaskExecutor(tasks, results);
        var taskId = Guid.NewGuid();
        const string checkpoint = "0123456789abcdef0123456789abcdef";
        var payload = JsonSerializer.SerializeToUtf8Bytes(new LocalTaskCheckpoint(1, taskId,
            new TaskRequirements(false, false, false, null, "coding"),
            new ProviderRequest("qwen2.5-coder:7b", "system", "prompt", [], 128),
            UsagePolicyMode.FreeOnly, DateTimeOffset.UtcNow));

        await executor.ExecuteAsync(taskId, checkpoint, payload, CancellationToken.None);

        Assert.Equal(taskId, results.TaskId);
        Assert.Equal(checkpoint, results.CheckpointReference);
        Assert.Equal("Hello from local Ollama.", Encoding.UTF8.GetString(results.Result!));
    }

    [Fact]
    public async Task RejectsCheckpointTaskIdentityMismatchBeforeProviderInvocation()
    {
        var handler = new OllamaHandler();
        using var provider = new OllamaLocalProvider(handler);
        var registry = new ProviderRegistry();
        registry.Register(provider);
        var tasks = new LocalTaskExecutionService(
            new LocalProviderCatalogService(provider), new DefaultProviderRouter(),
            new ProviderInvocationCoordinator(registry, new InMemoryApprovalService()));
        var results = new FakeResultStore();
        var executor = new LocalCheckpointTaskExecutor(tasks, results);
        var embeddedTaskId = Guid.NewGuid();
        var payload = JsonSerializer.SerializeToUtf8Bytes(new LocalTaskCheckpoint(1, embeddedTaskId,
            new TaskRequirements(false, false, false, null, "coding"),
            new ProviderRequest("qwen2.5-coder:7b", "system", "prompt", [], 128),
            UsagePolicyMode.FreeOnly, DateTimeOffset.UtcNow));

        await Assert.ThrowsAsync<ResumeRequiresAttentionException>(() =>
            executor.ExecuteAsync(Guid.NewGuid(), "0123456789abcdef0123456789abcdef", payload, CancellationToken.None));

        Assert.Equal(0, handler.ChatRequests);
        Assert.Null(results.Result);
    }

    private sealed class FakeResultStore : ITaskResumeResultStore
    {
        public Guid TaskId { get; private set; }
        public string? CheckpointReference { get; private set; }
        public byte[]? Result { get; private set; }

        public Task SaveAsync(Guid taskId, string checkpointReferenceId, ReadOnlyMemory<byte> result,
            CancellationToken cancellationToken)
        {
            TaskId = taskId;
            CheckpointReference = checkpointReferenceId;
            Result = result.ToArray();
            return Task.CompletedTask;
        }

        public Task<byte[]?> LoadAsync(Guid taskId, string checkpointReferenceId, CancellationToken cancellationToken) =>
            Task.FromResult(Result?.ToArray());
    }

    private sealed class OllamaHandler : HttpMessageHandler
    {
        public int ChatRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = request.RequestUri!.AbsolutePath switch
            {
                "/api/version" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"version\":\"0.0.test\"}")
                },
                "/api/tags" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"models\":[{\"name\":\"qwen2.5-coder:7b\"}]}")
                },
                "/api/chat" => ChatResponse(),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
            return Task.FromResult(response);
        }

        private HttpResponseMessage ChatResponse()
        {
            ChatRequests++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"message\":{\"content\":\"Hello from local Ollama.\"},\"done\":true}\n",
                    Encoding.UTF8, "application/x-ndjson")
            };
        }
    }
}
