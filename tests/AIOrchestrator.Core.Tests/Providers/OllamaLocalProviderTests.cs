using System.Net;
using System.Text;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Infrastructure.Providers;
using Xunit;

namespace AIOrchestrator.Core.Tests.Providers;

public sealed class OllamaLocalProviderTests
{
    [Fact]
    public void RemoteEndpointIsRejected()
    {
        Assert.Throws<ArgumentException>(() =>
            new OllamaLocalProvider(endpoint: new Uri("http://192.168.1.10:11434/")));
        Assert.Throws<ArgumentException>(() =>
            new OllamaLocalProvider(endpoint: new Uri("https://127.0.0.1:11434/")));
    }

    [Fact]
    public async Task DiscoversLocalModelsAsNonCloudBillable()
    {
        using var client = new HttpClient(new StubHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"models\":[{\"name\":\"qwen2.5-coder:7b\"},{\"name\":\"llama3.2\"}]}")
            }));
        using var provider = new OllamaLocalProvider(client);

        var models = await provider.GetModelsAsync(CancellationToken.None);

        Assert.Equal(2, models.Count);
        Assert.All(models, model =>
        {
            Assert.Equal("ollama-local", model.ProviderId);
            Assert.Equal(CostClass.FreeVerified, model.CostClass);
            Assert.False(model.Capabilities.ToolCalling);
            Assert.False(model.Capabilities.ImageInput);
        });
    }

    [Fact]
    public async Task StreamsOnlyTextFromOllamaNdjson()
    {
        using var client = new HttpClient(new StubHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"message\":{\"role\":\"assistant\",\"content\":\"Hello \"},\"done\":false}\n" +
                    "{\"message\":{\"role\":\"assistant\",\"content\":\"world\"},\"done\":true}\n",
                    Encoding.UTF8, "application/x-ndjson")
            }));
        using var provider = new OllamaLocalProvider(client);
        var request = new ProviderRequest("llama3.2", "Be concise", "Say hello", [], 64);

        var chunks = new List<string>();
        await foreach (var chunk in provider.StreamAsync(request, CancellationToken.None))
            chunks.Add(chunk);

        Assert.Equal(new[] { "Hello ", "world" }, chunks);
    }

    [Fact]
    public async Task RejectsAttachmentsInsteadOfSilentlyDroppingThem()
    {
        using var client = new HttpClient(new StubHandler(_ => throw new InvalidOperationException("Request should not be sent.")));
        using var provider = new OllamaLocalProvider(client);
        var request = new ProviderRequest("llama3.2", "", "Explain this file", ["file-1"], 64);

        await Assert.ThrowsAsync<NotSupportedException>(async () =>
        {
            await foreach (var _ in provider.StreamAsync(request, CancellationToken.None)) { }
        });
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responseFactory(request));
    }
}
