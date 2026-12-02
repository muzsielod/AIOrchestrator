using AIOrchestrator.Core.Execution;

namespace AIOrchestrator.Application.Execution;

/// <summary>
/// Routes only recognized local Ollama and account-bound OpenRouter dependency identifiers.
/// Unknown dependency strings are never sent to a provider probe.
/// </summary>
public sealed class CompositeWaitDependencyProbe : IWaitDependencyProbe
{
    private readonly IWaitDependencyProbe _ollama;
    private readonly IWaitDependencyProbe _openRouter;

    public CompositeWaitDependencyProbe(
        IWaitDependencyProbe ollama,
        IWaitDependencyProbe openRouter)
    {
        _ollama = ollama ?? throw new ArgumentNullException(nameof(ollama));
        _openRouter = openRouter ?? throw new ArgumentNullException(nameof(openRouter));
    }

    public Task<DependencyProbeResult> CheckAsync(
        WaitingTask waitingTask,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(waitingTask);
        if (string.Equals(waitingTask.DependencyId, OllamaWaitDependencyProbe.DaemonDependencyId, StringComparison.Ordinal) ||
            waitingTask.DependencyId.StartsWith("ollama-local:model:", StringComparison.Ordinal))
            return _ollama.CheckAsync(waitingTask, cancellationToken);

        if (waitingTask.DependencyId.StartsWith(OpenRouterWaitDependencyProbe.DependencyPrefix, StringComparison.Ordinal))
            return _openRouter.CheckAsync(waitingTask, cancellationToken);

        return Task.FromResult(new DependencyProbeResult(
            DependencyAvailability.RequiresUserAction, null, "unsupported_dependency"));
    }
}
