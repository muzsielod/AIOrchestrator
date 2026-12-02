using System.Text.Json;
using AIOrchestrator.Core.Execution;

namespace AIOrchestrator.Application.Execution;

/// <summary>
/// Selects a provider-specific checkpoint executor from the protected checkpoint envelope.
/// Local legacy checkpoints have no ProviderId and remain pinned to Ollama.
/// </summary>
public sealed class CompositeCheckpointTaskExecutor : ICheckpointTaskExecutor
{
    private readonly ICheckpointTaskExecutor _local;
    private readonly ICheckpointTaskExecutor _openRouter;

    public CompositeCheckpointTaskExecutor(
        ICheckpointTaskExecutor local,
        ICheckpointTaskExecutor openRouter)
    {
        _local = local ?? throw new ArgumentNullException(nameof(local));
        _openRouter = openRouter ?? throw new ArgumentNullException(nameof(openRouter));
    }

    public Task ExecuteAsync(
        Guid taskId,
        string checkpointReferenceId,
        ReadOnlyMemory<byte> checkpoint,
        CancellationToken cancellationToken)
    {
        if (checkpoint.IsEmpty || checkpoint.Length > 10 * 1024 * 1024)
            throw new ResumeRequiresAttentionException("The protected task checkpoint has an invalid size.");

        try
        {
            using var document = JsonDocument.Parse(checkpoint);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new ResumeRequiresAttentionException("The protected task checkpoint envelope is invalid.");

            if (!root.TryGetProperty("ProviderId", out var providerId))
                return _local.ExecuteAsync(taskId, checkpointReferenceId, checkpoint, cancellationToken);

            if (providerId.ValueKind == JsonValueKind.String &&
                string.Equals(providerId.GetString(), "openrouter", StringComparison.Ordinal))
                return _openRouter.ExecuteAsync(taskId, checkpointReferenceId, checkpoint, cancellationToken);

            throw new ResumeRequiresAttentionException("The checkpoint names an unsupported provider.");
        }
        catch (JsonException)
        {
            throw new ResumeRequiresAttentionException("The protected task checkpoint format is invalid.");
        }
    }
}
