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

public sealed class ChatTaskServiceTests
{
    [Fact]
    public async Task OllamaHealthRateLimitIsNotCollapsedIntoGenericUnavailableState()
    {
        using var provider = new OllamaLocalProvider(new HealthStatusHandler(HttpStatusCode.TooManyRequests));

        var status = await provider.CheckHealthAsync(CancellationToken.None);

        Assert.Equal(ProviderHealth.RateLimited, status.Health);
    }

    [Fact]
    public async Task ExposesOnlyAvailableVerifiedFreeLocalTextModelsAndUsesSelectedModelInJsonMode()
    {
        var handler = new ChatHandler();
        using var provider = new OllamaLocalProvider(handler);
        var registry = new ProviderRegistry();
        registry.Register(provider);
        var catalog = new LocalProviderCatalogService(provider);
        var taskExecutor = new LocalTaskExecutionService(
            catalog,
            new DefaultProviderRouter(),
            new ProviderInvocationCoordinator(registry, new InMemoryApprovalService()));
        var chat = new ChatTaskService(catalog, taskExecutor);

        var models = await chat.GetAvailableModelsAsync(CancellationToken.None);
        Assert.Equal(2, models.Count);
        Assert.All(models, model => Assert.Equal(CostClass.FreeVerified, model.CostClass));

        var request = chat.CreateRequest(
            "qwen2.5-coder:7b",
            [new ChatTranscriptEntry("user", "Earlier question"),
             new ChatTranscriptEntry("assistant", "Earlier answer")],
            "Continue the task");
        var response = await chat.ExecuteAsync(request, CancellationToken.None);

        Assert.True(response.IsStructured);
        Assert.Equal("Local response", response.Text);
        Assert.Null(response.WaitSuggestion);
        Assert.NotNull(handler.ChatRequest);
        using var sent = JsonDocument.Parse(handler.ChatRequest);
        Assert.Equal("qwen2.5-coder:7b", sent.RootElement.GetProperty("model").GetString());
        Assert.Equal("json", sent.RootElement.GetProperty("format").GetString());
        Assert.True(sent.RootElement.GetProperty("stream").GetBoolean());
    }

    [Fact]
    public async Task RejectsFallbackUnlessAnExactOpenRouterFreeModelIsSelected()
    {
        var handler = new ChatHandler();
        using var provider = new OllamaLocalProvider(handler);
        var registry = new ProviderRegistry();
        registry.Register(provider);
        var catalog = new LocalProviderCatalogService(provider);
        var taskExecutor = new LocalTaskExecutionService(
            catalog,
            new DefaultProviderRouter(),
            new ProviderInvocationCoordinator(registry, new InMemoryApprovalService()));
        var chat = new ChatTaskService(catalog, taskExecutor);
        var request = chat.CreateRequest("qwen2.5-coder:7b", [], "Hello");

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            chat.ExecuteAsync(
                request,
                CancellationToken.None,
                requiredProviderId: "ollama-local",
                automaticFallbackProviderId: "unregistered-cloud",
                automaticFallbackModelId: "some-model:free"));

        Assert.Null(handler.ChatRequest);
    }

    [Fact]
    public async Task RevokedSessionConsentBlocksCloudInvocationAtTheLastMile()
    {
        var provider = new RateLimitedTestProvider();
        var candidate = new ProviderCandidate(
            new ModelDescriptor(provider.ProviderId, "test-model:free", "Test model",
                new ModelCapabilities(true, true, true, false, false, false, 8192),
                CostClass.FreeVerified),
            ProviderHealth.Available,
            CredentialAvailable: true,
            UserEnabled: true,
            CapabilityFit: true,
            RemainingQuota: null,
            QuotaConfidence.Unknown)
        {
            Origin = ProviderCandidateOrigin.LocalEndpoint
        };
        var catalog = new FixedCatalog(candidate) { DispatchAuthorized = false };
        var registry = new ProviderRegistry();
        registry.Register(provider);
        var taskExecutor = new LocalTaskExecutionService(
            catalog,
            new DefaultProviderRouter(),
            new ProviderInvocationCoordinator(registry, new InMemoryApprovalService()));
        var chat = new ChatTaskService(catalog, taskExecutor);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            chat.ExecuteAsync(
                new ProviderRequest("test-model:free", "", "prompt", [], 64, JsonMode: true),
                CancellationToken.None,
                requiredProviderId: OpenRouterProvider.ProviderIdValue));

        Assert.Equal(0, provider.InvocationCount);
    }

    [Fact]
    public async Task CloudRateLimitReturnsManualRetryGuidanceWithoutCreatingWaitSuggestion()
    {
        var provider = new RateLimitedTestProvider();
        var candidate = new ProviderCandidate(
            new ModelDescriptor(provider.ProviderId, "test-model:free", "Test model",
                new ModelCapabilities(true, true, true, false, false, false, 8192),
                CostClass.FreeVerified),
            ProviderHealth.Available,
            CredentialAvailable: true,
            UserEnabled: true,
            CapabilityFit: true,
            RemainingQuota: null,
            QuotaConfidence.Unknown)
        {
            Origin = ProviderCandidateOrigin.LocalEndpoint
        };
        var catalog = new FixedCatalog(candidate);
        var registry = new ProviderRegistry();
        registry.Register(provider);
        var taskExecutor = new LocalTaskExecutionService(
            catalog,
            new DefaultProviderRouter(),
            new ProviderInvocationCoordinator(registry, new InMemoryApprovalService()));
        var chat = new ChatTaskService(catalog, taskExecutor);

        var response = await chat.ExecuteAsync(
            new ProviderRequest("test-model:free", "", "prompt", [], 64, JsonMode: true),
            CancellationToken.None,
            requiredProviderId: OpenRouterProvider.ProviderIdValue);

        Assert.Null(response.WaitSuggestion);
        Assert.Equal(WaitReason.ProviderRateLimit, response.WaitReason);
        Assert.Equal(OpenRouterProvider.ProviderIdValue, response.ProviderId);
        Assert.Contains("retry manually", response.Text.ToLowerInvariant());
        Assert.Contains("never triggers cross-provider fallback", response.Text.ToLowerInvariant());
    }

    [Fact]
    public async Task RefusesToExecuteWhenTheSelectedModelIsNotInstalled()
    {
        var handler = new ChatHandler();
        using var provider = new OllamaLocalProvider(handler);
        var registry = new ProviderRegistry();
        registry.Register(provider);
        var catalog = new LocalProviderCatalogService(provider);
        var taskExecutor = new LocalTaskExecutionService(
            catalog,
            new DefaultProviderRouter(),
            new ProviderInvocationCoordinator(registry, new InMemoryApprovalService()));
        var chat = new ChatTaskService(catalog, taskExecutor);
        var request = chat.CreateRequest("not-installed", [], "Hello");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => chat.ExecuteAsync(request, CancellationToken.None));
        Assert.Null(handler.ChatRequest);
    }

    [Fact]
    public async Task ProviderRateLimitBecomesUserConfirmableWaitWithRetryAfter()
    {
        var handler = new ChatHandler(HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(42));
        using var provider = new OllamaLocalProvider(handler);
        var registry = new ProviderRegistry();
        registry.Register(provider);
        var catalog = new LocalProviderCatalogService(provider);
        var taskExecutor = new LocalTaskExecutionService(
            catalog,
            new DefaultProviderRouter(),
            new ProviderInvocationCoordinator(registry, new InMemoryApprovalService()));
        var chat = new ChatTaskService(catalog, taskExecutor);
        var request = chat.CreateRequest("qwen2.5-coder:7b", [], "Continue");

        var response = await chat.ExecuteAsync(request, CancellationToken.None);

        Assert.True(response.IsStructured);
        Assert.Empty(response.Text);
        Assert.Equal(WaitReason.ProviderRateLimit, response.WaitReason);
        Assert.NotNull(response.WaitSuggestion);
        Assert.Equal(TimeSpan.FromSeconds(42), response.WaitSuggestion.SuggestedDelay);
        Assert.NotNull(handler.ChatRequest);
    }

    private sealed class FixedCatalog(ProviderCandidate candidate) : IProviderCandidateCatalog
    {
        public bool DispatchAuthorized { get; set; } = true;

        public Task<IReadOnlyList<ProviderCandidate>> GetCandidatesAsync(
            TaskRequirements requirements,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ProviderCandidate>>([candidate]);

        public bool IsCandidateDispatchAuthorized(ProviderCandidate candidate) => DispatchAuthorized;
    }

    private sealed class RateLimitedTestProvider : IAiProvider
    {
        public string ProviderId => OpenRouterProvider.ProviderIdValue;
        public bool IsLocalEndpoint => true;
        public int InvocationCount { get; private set; }
        public IReadOnlyList<ProviderAuthOption> SupportedAuthentication => [];

        public Task<IReadOnlyList<ModelDescriptor>> GetModelsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ModelDescriptor>>([]);

        public Task<ProviderStatus> CheckHealthAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderStatus(ProviderHealth.Available, DateTimeOffset.UtcNow, null));

        public async IAsyncEnumerable<string> StreamAsync(
            ProviderRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            if (cancellationToken.IsCancellationRequested)
                yield break;
            InvocationCount++;
            throw new ProviderInvocationException(
                ProviderId,
                ProviderDispatchState.ResponseReceived,
                ProviderInvocationFailureKind.RateLimited,
                "test-rate-limited",
                "The test cloud provider returned a rate limit.",
                TimeSpan.FromSeconds(45));
        }
    }

    private sealed class HealthStatusHandler(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status));
    }

    private sealed class ChatHandler(
        HttpStatusCode chatStatus = HttpStatusCode.OK,
        TimeSpan? retryAfter = null) : HttpMessageHandler
    {
        public string? ChatRequest { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/version")
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"version\":\"0.0.test\"}")
                };

            if (path == "/api/tags")
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"models\":[{\"name\":\"qwen2.5-coder:7b\"},{\"name\":\"llama3.2:3b\"}]}")
                };

            if (path == "/api/chat")
            {
                ChatRequest = await request.Content!.ReadAsStringAsync(cancellationToken);
                var response = new HttpResponseMessage(chatStatus);
                if (chatStatus == HttpStatusCode.TooManyRequests)
                {
                    response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(
                        retryAfter ?? TimeSpan.FromMinutes(1));
                    return response;
                }
                response.Content = new StringContent(
                    "{\"message\":{\"content\":\"{\\\"type\\\":\\\"message\\\",\\\"text\\\":\\\"Local response\\\"}\"},\"done\":true}\n",
                    Encoding.UTF8, "application/x-ndjson");
                return response;
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }
}
