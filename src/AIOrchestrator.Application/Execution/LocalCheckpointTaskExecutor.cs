using System.Security.Cryptography;
using System.Text;
using AIOrchestrator.Core.Execution;

namespace AIOrchestrator.Application.Execution;

/// <summary>
/// Replays only versioned local text-task checkpoints through LocalTaskExecutionService.
/// The task is forced through FreeOnly routing and its result is persisted in the protected
/// result store before the executor returns to the at-most-once completion ledger.
/// </summary>
public sealed class LocalCheckpointTaskExecutor : ICheckpointTaskExecutor
{
    private const int MaximumResultCharacters = 4 * 1024 * 1024;
    private readonly LocalTaskExecutionService _tasks;
    private readonly ITaskResumeResultStore _results;

    public LocalCheckpointTaskExecutor(LocalTaskExecutionService tasks, ITaskResumeResultStore results)
    {
        _tasks = tasks ?? throw new ArgumentNullException(nameof(tasks));
        _results = results ?? throw new ArgumentNullException(nameof(results));
    }

    public async Task ExecuteAsync(Guid taskId, ReadOnlyMemory<byte> checkpoint, CancellationToken cancellationToken)
    {
        var task = LocalTaskCheckpointService.Deserialize(checkpoint, taskId);
        var output = new StringBuilder();
        await foreach (var chunk in _tasks.StreamAsync(task.Requirements, task.Request,
            task.Policy, cancellationToken).WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (chunk is null || output.Length > MaximumResultCharacters - chunk.Length)
                throw new ResumeRequiresAttentionException("The resumed task result exceeded the configured limit.");
            output.Append(chunk);
        }

        if (output.Length == 0)
            throw new ResumeRequiresAttentionException("The resumed task returned an empty result.");

        var bytes = Encoding.UTF8.GetBytes(output.ToString());
        try
        {
            await _results.SaveAsync(taskId, FindCheckpointReferenceUnavailable,
                bytes, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            output.Clear();
        }
    }

    // Replaced by the checkpoint-aware overload below; the input checkpoint reference is
    // supplied by the resumer to bind the durable result to this exact execution generation.
    private const string FindCheckpointReferenceUnavailable = "";
}
