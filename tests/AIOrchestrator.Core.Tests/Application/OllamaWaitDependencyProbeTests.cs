using System.Net;
using AIOrchestrator.Application.Execution;
using AIOrchestrator.Core.Execution;
using AIOrchestrator.Infrastructure.Providers;
using Xunit;

namespace AIOrchestrator.Core.Tests.Application;

public sealed class OllamaWaitDependencyProbeTests
{
    [Fact]
    public async Task DaemonIsAvailableWhenLocalApiResponds()
    {
        using var provider = Provider(_ => Ok("{\"version\":\"0.5.0\"}"));
        var result = await new OllamaWaitDependencyProbe(provider).CheckAsync(CreateWaitingTask(OllamaWaitDependencyProbe.DaemonDependencyId), CancellationToken.None);
        Assert.Equal(DependencyAvailability.Available, result.Availability);
    }

    [Fact]
    public async Task InstalledModelIsAvailableUsingTagsEndpoint()
    {
        var paths = new List<string>();
        using var provider = Provider(req => { paths.Add(req.RequestUri!.AbsolutePath); return Ok(req.RequestUri.AbsolutePath.EndsWith("version", StringComparison.Ordinal) ? "{\"version\":\"0.5.0\"}" : "{\"models\":[{\"name\":\"qwen2.5-coder:7b\"}]}"); });
        var result = await new OllamaWaitDependencyProbe(provider).CheckAsync(CreateWaitingTask(OllamaWaitDependencyProbe.ForModel("qwen2.5-coder:7b")), CancellationToken.None);
        Assert.Equal(DependencyAvailability.Available, result.Availability);
        Assert.Equal(new[] { "/api/version", "/api/tags", "/api/ps", "/api/show" }, paths);
    }

    [Fact]
    public async Task MissingModelRequiresUserActionAndNeverPulls()
    {
        var methods = new List<string>();
        using var provider = Provider(req => { methods.Add(req.Method + ":" + req.RequestUri!.AbsolutePath); return Ok(req.RequestUri.AbsolutePath.EndsWith("version", StringComparison.Ordinal) ? "{\"version\":\"0.5.0\"}" : "{\"models\":[]}"); });
        var result = await new OllamaWaitDependencyProbe(provider).CheckAsync(CreateWaitingTask(OllamaWaitDependencyProbe.ForModel("llama3.2")), CancellationToken.None);
        Assert.Equal(DependencyAvailability.RequiresUserAction, result.Availability);
        Assert.Equal("ollama_model_not_installed", result.DiagnosticCode);
        Assert.All(methods, value => Assert.StartsWith("GET:", value));
        Assert.DoesNotContain(methods, value => value.Contains("pull", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task UnreachableDaemonIsTemporarilyUnavailable()
    {
        using var provider = Provider(_ => throw new HttpRequestException());
        var result = await new OllamaWaitDependencyProbe(provider).CheckAsync(CreateWaitingTask(OllamaWaitDependencyProbe.DaemonDependencyId), CancellationToken.None);
        Assert.Equal(DependencyAvailability.TemporarilyUnavailable, result.Availability);
    }

    [Fact]
    public async Task UnknownDependencyRequiresUserAttentionBeforeNetworkRequest()
    {
        var called = false;
        using var provider = Provider(_ => { called = true; return Ok("{}"); });
        var result = await new OllamaWaitDependencyProbe(provider).CheckAsync(CreateWaitingTask("remote-host:thing"), CancellationToken.None);
        Assert.Equal(DependencyAvailability.RequiresUserAction, result.Availability);
        Assert.False(called);
    }

    private static WaitingTask CreateWaitingTask(string dependency) => new(Guid.NewGuid(), Guid.NewGuid(), WaitReason.ExternalDependencyUnavailable, dependency, null, DateTimeOffset.UtcNow, 0, 5, WaitState.Waiting, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);
    private static OllamaLocalProvider Provider(Func<HttpRequestMessage, HttpResponseMessage> handler) => new(new StubHandler(handler));
    private static HttpResponseMessage Ok(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => System.Threading.Tasks.Task.FromResult(handler(request));
    }
}