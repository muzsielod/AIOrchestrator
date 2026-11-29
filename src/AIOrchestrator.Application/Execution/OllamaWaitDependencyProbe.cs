using AIOrchestrator.Core.Execution;
using AIOrchestrator.Infrastructure.Providers;
using AIOrchestrator.Core.Providers;

namespace AIOrchestrator.Application.Execution;

/// <summary>Read-only, bounded availability checks against the configured loopback-only Ollama adapter.</summary>
public sealed class OllamaWaitDependencyProbe : IWaitDependencyProbe
{
    public const string DaemonDependencyId = "ollama-local:daemon";
    private const string ModelPrefix = "ollama-local:model:";
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(4);
    private readonly OllamaLocalProvider _ollama;

    public OllamaWaitDependencyProbe(OllamaLocalProvider ollama) =>
        _ollama = ollama ?? throw new ArgumentNullException(nameof(ollama));

    public async Task<DependencyProbeResult> CheckAsync(WaitingTask waitingTask, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(waitingTask);
        string? modelId = null;
        if (waitingTask.DependencyId == DaemonDependencyId) { }
        else if (waitingTask.DependencyId.StartsWith(ModelPrefix, StringComparison.Ordinal))
        {
            modelId = waitingTask.DependencyId[ModelPrefix.Length..];
            if (string.IsNullOrWhiteSpace(modelId) || modelId.Length > 256 || modelId != modelId.Trim())
                return new(DependencyAvailability.PermanentlyUnavailable, null, "invalid_ollama_model_dependency");
        }
        else return new(DependencyAvailability.PermanentlyUnavailable, null, "unsupported_dependency");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProbeTimeout);
        try
        {
            var health = await _ollama.CheckHealthAsync(timeout.Token).ConfigureAwait(false);
            if (health.Health != ProviderHealth.Available)
                return new(DependencyAvailability.TemporarilyUnavailable, null, "ollama_unavailable");
            if (modelId is null) return new(DependencyAvailability.Available, null, null);
            var models = await _ollama.GetModelsAsync(timeout.Token).ConfigureAwait(false);
            return models.Any(m => string.Equals(m.ModelId, modelId, StringComparison.OrdinalIgnoreCase))
                ? new(DependencyAvailability.Available, null, null)
                : new(DependencyAvailability.RequiresUserAction, null, "ollama_model_not_installed");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return new(DependencyAvailability.TemporarilyUnavailable, null, "ollama_probe_timeout"); }
        catch (HttpRequestException) { return new(DependencyAvailability.TemporarilyUnavailable, null, "ollama_unavailable"); }
        catch (System.Text.Json.JsonException) { return new(DependencyAvailability.TemporarilyUnavailable, null, "ollama_invalid_response"); }
    }

    public static string ForModel(string modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId) || modelId.Length > 256 || modelId != modelId.Trim())
            throw new ArgumentException("A valid Ollama model ID is required.", nameof(modelId));
        return ModelPrefix + modelId;
    }
}