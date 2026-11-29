using System.Net;
using System.Text;
using AIOrchestrator.Application.Execution;
using AIOrchestrator.Application.Providers;
using AIOrchestrator.Core.Approvals;
using AIOrchestrator.Core.Execution;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Core.Routing;
using AIOrchestrator.Infrastructure.Providers;
using Xunit;

namespace AIOrchestrator.Core.Tests.Application;

public sealed class LocalTaskExecutionServiceTests
{
    [Fact]
    public async Task LocalTextTaskRoutesToOllamaWithoutPaidApproval()
    {
        using var client = new HttpClient(new OllamaHandler());
        using var provider = new OllamaLocalProvider(client);
        var registry = new ProviderRegistry();
        registry.Register(provider);
        var approvals = new InMemoryApprovalService();
        var invocations = new ProviderInvocationCoordinator(registry, approvals);
        var catalog = new LocalProviderCatalogService(provider);
        var service = new LocalTaskExecutionService(catalog, new DefaultProviderRouter(), invocations);
        var requirements = new TaskRequirements(false, false, false, null, "coding");
        var request = new ProviderRequest("qwen2.5-coder:7b", "You are a coding assistant.", "Write hello world.", [], 128);

        var chunks = new List<string>();
        await foreach (var chunk in service.StreamAsync(requirements, request))
            chunks.Add(chunk);

        Assert.Equal(new[] { "Hello from local Ollama." }, chunks);
    }

    [Fact]
    public async Task UnsupportedImageTaskFailsBeforeChatRequest()
    {
        using var client = new HttpClient(new OllamaHandler());
        using var provider = new OllamaLocalProvider(client);
        var registry = new ProviderRegistry();
        registry.Register(provider);
        var service = new LocalTaskExecutionService(
            new LocalProviderCatalogService(provider),
            new DefaultProviderRouter(),
            new ProviderInvocationCoordinator(registry, new InMemoryApprovalService()));
        var requirements = new TaskRequirements(true, false, false, null, "vision");
        var request = new ProviderRequest("qwen2.5-coder:7b", "", "Describe image", [], 128);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in service.StreamAsync(requirements, request)) { }
        });
    }

    private sealed class OllamaHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var response = path switch
            {
                "/api/version" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"version\":\"0.0.test\"}")
                },
                "/api/tags" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"models\":[{\"name\":\"qwen2.5-coder:7b\"}]}")
                },
                "/api/chat" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"message\":{\"content\":\"Hello from local Ollama.\"},\"done\":true}\n",
                        Encoding.UTF8, "application/x-ndjson")
                },
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
            return Task.FromResult(response);
        }
    }
}
