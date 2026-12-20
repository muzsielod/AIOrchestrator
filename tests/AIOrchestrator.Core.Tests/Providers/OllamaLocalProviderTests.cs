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
        var handler = new StubHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"models\":[{\"name\":\"qwen2.5-coder:7b\"},{\"name\":\"llama3.2\"}]}")
            });
        using var provider = new OllamaLocalProvider(handler);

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
        var handler = new StubHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"message\":{\"role\":\"assistant\",\"content\":\"Hello \"},\"done\":false}\n" +
                    "{\"message\":{\"role\":\"assistant\",\"content\":\"world\"},\"done\":true}\n",
                    Encoding.UTF8, "application/x-ndjson")
            });
        using var provider = new OllamaLocalProvider(handler);
        var request = new ProviderRequest("llama3.2", "Be concise", "Say hello", [], 64);

        var chunks = new List<string>();
        await foreach (var chunk in provider.StreamAsync(request, CancellationToken.None))
            chunks.Add(chunk);

        Assert.Equal(new[] { "Hello ", "world" }, chunks);
    }

    [Fact]
    public async Task DiscoversThinkingAndContextCapabilitiesFromModelDetails()
    {
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/api/tags", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"models\":[{\"name\":\"qwen3.5:9b\"}]}")
                };

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"thinking\":{\"values\":[true,false],\"default\":true},\"capabilities\":[\"completion\"],\"model_info\":{\"qwen.context_length\":32768}}")
            };
        });
        using var provider = new OllamaLocalProvider(handler);

        var model = Assert.Single(await provider.GetModelsAsync(CancellationToken.None));

        Assert.Equal("qwen3.5:9b", model.ModelId);
        Assert.True(model.Capabilities.SupportsThinking);
        Assert.Equal(32768, model.Capabilities.ContextWindowTokens);
    }

    [Fact]
    public async Task DiscoversSizingQuantizationAndLoadedStateFromOllamaMetadata()
    {
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/api/tags", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {"models":[{"name":"qwen3.5:9b","size":6200000000,"details":{"family":"qwen","parameter_size":"9B","quantization_level":"Q4_K_M"}}]}
                        """)
                };
            if (path.EndsWith("/api/ps", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {"models":[{"name":"qwen3.5:9b","size_vram":4000000000,"context_length":8192}]}
                        """)
                };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"thinking":{"values":[true,false],"default":true},"capabilities":["completion"],"model_info":{"general.parameter_count":9020000000,"qwen.context_length":32768}}
                    """)
            };
        });
        using var provider = new OllamaLocalProvider(handler);

        var model = Assert.Single(await provider.GetModelsAsync(CancellationToken.None));

        Assert.Equal(9_020_000_000, model.RuntimeMetadata!.ParameterCount);
        Assert.Equal("9B", model.RuntimeMetadata.ParameterSize);
        Assert.Equal("qwen", model.RuntimeMetadata.Family);
        Assert.Equal("Q4_K_M", model.RuntimeMetadata.QuantizationLevel);
        Assert.Equal(6_200_000_000, model.RuntimeMetadata.SizeBytes);
        Assert.True(model.RuntimeMetadata.IsLoaded);
        Assert.Equal(4_000_000_000, model.RuntimeMetadata.SizeVramBytes);
        Assert.Equal(8192, model.RuntimeMetadata.LoadedContextWindowTokens);
        Assert.Equal(32768, model.Capabilities.ContextWindowTokens);
        Assert.True(model.Capabilities.SupportsStructuredOutput);
    }

    [Fact]
    public async Task LeavesLoadedStateUnknownWhenOllamaProcessEndpointIsUnavailable()
    {
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/api/tags", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"models":[{"name":"test-model","size":1000}]}""")
                };
            if (path.EndsWith("/api/ps", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"capabilities":["completion"],"model_info":{"general.parameter_count":3000000000,"test.context_length":8192}}
                    """)
            };
        });
        using var provider = new OllamaLocalProvider(handler);

        var model = Assert.Single(await provider.GetModelsAsync(CancellationToken.None));

        Assert.Null(model.RuntimeMetadata!.IsLoaded);
        Assert.Null(model.RuntimeMetadata.SizeVramBytes);
        Assert.Null(model.RuntimeMetadata.LoadedContextWindowTokens);
        Assert.Equal(3_000_000_000, model.RuntimeMetadata.ParameterCount);
        Assert.Equal(8192, model.Capabilities.ContextWindowTokens);
    }

    [Fact]
    public async Task DoesNotExposeEmbeddingOnlyModelsAsTextGenerators()
    {
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/api/tags", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"models":[{"name":"embedding-model"}]}""")
                };
            if (request.RequestUri.AbsolutePath.EndsWith("/api/ps", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"models":[]}""")
                };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"capabilities":["embedding"]}""")
            };
        });
        using var provider = new OllamaLocalProvider(handler);

        var model = Assert.Single(await provider.GetModelsAsync(CancellationToken.None));

        Assert.False(model.Capabilities.TextOutput);
    }

    [Fact]
    public async Task TreatsFalseOnlyThinkingValuesAsNoThinkingSupport()
    {
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/api/tags", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"models\":[{\"name\":\"plain-model\"}]}")
                };

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"thinking\":{\"values\":[false],\"default\":false}}")
            };
        });
        using var provider = new OllamaLocalProvider(handler);

        var model = Assert.Single(await provider.GetModelsAsync(CancellationToken.None));

        Assert.False(model.Capabilities.SupportsThinking);
    }

    [Fact]
    public async Task LeavesThinkingCapabilityUnknownWhenOllamaOmitsThinkingMetadata()
    {
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/api/tags", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"models\":[{\"name\":\"legacy-model\"}]}")
                };

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"capabilities\":[\"completion\"]}")
            };
        });
        using var provider = new OllamaLocalProvider(handler);

        var model = Assert.Single(await provider.GetModelsAsync(CancellationToken.None));

        Assert.Null(model.Capabilities.SupportsThinking);
    }

    [Fact]
    public async Task SendsExplicitThinkingPreferenceOnlyWhenRequested()
    {
        string? body = null;
        var handler = new StubHandler(request =>
        {
            body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"message\":{\"content\":\"answer\"},\"done\":true}\n",
                    Encoding.UTF8, "application/x-ndjson")
            };
        });
        using var provider = new OllamaLocalProvider(handler);
        var request = new ProviderRequest("qwen3.5:9b", "", "test", [], 128, Think: false);

        var chunks = new List<string>();
        await foreach (var chunk in provider.StreamAsync(request, CancellationToken.None))
            chunks.Add(chunk);

        Assert.Equal(new[] { "answer" }, chunks);
        Assert.Contains("\"think\":false", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportsThinkingOnlyCompletionInsteadOfReturningAnEmptyStream()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"message\":{\"thinking\":\"internal reasoning\",\"content\":\"\"},\"done\":true,\"done_reason\":\"length\"}\n",
                Encoding.UTF8, "application/x-ndjson")
        });
        using var provider = new OllamaLocalProvider(handler);
        var request = new ProviderRequest("qwen3.5:9b", "", "test", [], 128);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in provider.StreamAsync(request, CancellationToken.None)) { }
        });

        Assert.Contains("reasoning tokens", exception.Message, StringComparison.Ordinal);
        Assert.Contains("disable thinking (think=false)", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("internal reasoning", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PullModelUsesOnlyTheLoopbackPullEndpointAndReportsProgress()
    {
        string? receivedBody = null;
        Uri? receivedUri = null;
        var handler = new StubHandler(request =>
        {
            receivedUri = request.RequestUri;
            receivedBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"status\":\"pulling manifest\"}\n" +
                    "{\"status\":\"downloading\",\"completed\":50,\"total\":100}\n" +
                    "{\"status\":\"success\"}\n",
                    Encoding.UTF8, "application/x-ndjson")
            };
        });
        using var provider = new OllamaLocalProvider(handler);
        var progress = new RecordingProgress();

        await provider.PullModelAsync("qwen3:8b", progress, CancellationToken.None);

        Assert.Equal(HttpMethod.Post, handler.LastMethod);
        Assert.Equal("http://127.0.0.1:11434/api/pull", receivedUri!.ToString());
        Assert.Contains("\"model\":\"qwen3:8b\"", receivedBody, StringComparison.Ordinal);
        Assert.Contains(progress.Messages, message => message.Contains("50 / 100", StringComparison.Ordinal));
        Assert.Contains("Download completed: qwen3:8b", progress.Messages);
    }

    [Fact]
    public async Task PullModelRejectsInvalidModelIdsBeforeSendingARequest()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("No HTTP request should be sent."));
        using var provider = new OllamaLocalProvider(handler);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            provider.PullModelAsync("../untrusted model", null, CancellationToken.None));
    }

    [Fact]
    public async Task RejectsAttachmentsInsteadOfSilentlyDroppingThem()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("Request should not be sent."));
        using var provider = new OllamaLocalProvider(handler);
        var request = new ProviderRequest("llama3.2", "", "Explain this file", ["file-1"], 64);

        await Assert.ThrowsAsync<NotSupportedException>(async () =>
        {
            await foreach (var _ in provider.StreamAsync(request, CancellationToken.None)) { }
        });
    }


    [Fact]
    public async Task DiscoversToolCallingCapabilityFromOllamaModelDetails()
    {
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/api/tags", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"models":[{"name":"qwen3:4b","size":3000000000}]}""")
                };
            if (path.EndsWith("/api/ps", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"models":[]}""")
                };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"capabilities":["completion","tools"],"model_info":{"general.parameter_count":4000000000}}
                    """)
            };
        });
        using var provider = new OllamaLocalProvider(handler);

        var model = Assert.Single(await provider.GetModelsAsync(CancellationToken.None));

        Assert.True(model.Capabilities.ToolCalling);
        var fastest = await provider.GetFastestToolCallingModelAsync(CancellationToken.None);
        Assert.Equal("qwen3:4b", fastest?.ModelId);
    }

    [Fact]
    public async Task ExecutesNonStreamingToolCallAndDisablesThinkingForFastAgentTurns()
    {
        string? body = null;
        var handler = new StubHandler(request =>
        {
            body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {
                      "message": {
                        "role": "assistant",
                        "content": "",
                        "tool_calls": [
                          {
                            "type": "function",
                            "function": {
                              "name": "read_file",
                              "arguments": {"path":"README.md"}
                            }
                          }
                        ]
                      },
                      "done": true,
                      "done_reason": "stop",
                      "prompt_eval_count": 123,
                      "eval_count": 5
                    }
                    """)
            };
        });
        using var provider = new OllamaLocalProvider(handler);
        using var parameters = System.Text.Json.JsonDocument.Parse("""
            {"type":"object","required":["path"],"properties":{"path":{"type":"string"}}}
            """);
        var tools = new[]
        {
            new OllamaAgentToolDefinition("read_file", "Read a safe project file.", parameters.RootElement.Clone())
        };
        var messages = new[]
        {
            new OllamaAgentChatMessage("system", "You are a coding agent."),
            new OllamaAgentChatMessage("user", "Read README.md.")
        };

        var response = await provider.ChatWithToolsAsync(
            "qwen3:4b", messages, tools, 1024, CancellationToken.None);

        Assert.Single(response.Message.ToolCalls!);
        Assert.Equal("read_file", response.Message.ToolCalls![0].Name);
        Assert.Equal("README.md", response.Message.ToolCalls[0].Arguments.GetProperty("path").GetString());
        Assert.Equal(123, response.PromptTokens);
        Assert.Equal(5, response.CompletionTokens);
        Assert.Contains("\"think\":false", body, StringComparison.Ordinal);
        Assert.Contains("\"stream\":false", body, StringComparison.Ordinal);
        Assert.Contains("\"name\":\"read_file\"", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsMalformedOllamaToolCalls()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                {"message":{"role":"assistant","content":"","tool_calls":[{"function":{"name":"read_file","arguments":"not-an-object"}}]},"done":true}
                """)
        });
        using var provider = new OllamaLocalProvider(handler);
        using var parameters = System.Text.Json.JsonDocument.Parse("""{"type":"object"}""");
        var tools = new[]
        {
            new OllamaAgentToolDefinition("read_file", "Read a safe project file.", parameters.RootElement.Clone())
        };

        await Assert.ThrowsAsync<InvalidDataException>(() => provider.ChatWithToolsAsync(
            "qwen3:4b",
            [new OllamaAgentChatMessage("user", "read")],
            tools, 1024, CancellationToken.None));
    }

    private sealed class RecordingProgress : IProgress<string>
    {
        public List<string> Messages { get; } = [];
        public void Report(string value) => Messages.Add(value);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        public HttpMethod? LastMethod { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastMethod = request.Method;
            return Task.FromResult(responseFactory(request));
        }
    }
}
