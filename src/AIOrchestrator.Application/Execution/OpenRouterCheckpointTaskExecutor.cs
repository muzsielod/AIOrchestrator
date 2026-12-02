using System.Security.Cryptography;
using System.Text;
using AIOrchestrator.Core.Execution;
using AIOrchestrator.Core.Providers;

namespace AIOrchestrator.Application.Execution;

/// <summary>
/// Replays one protected OpenRouter checkpoint through the normal FreeOnly execution and
/// last-mile account/credential/quota/consent gate. A second 429 is terminal for this retry.
/// </summary>
public sealed class OpenRouterCheckpointTaskExecutor : ICheckpointTaskExecutor
{
    private const int MaximumResultCharacters = 2 * 1024 * 1024;
    private readonly LocalTaskExecutionService _tasks;
    private readonly ITaskResumeResultStore _results;

    public OpenRouterCheckpointTaskExecutor(
        LocalTaskExecutionService tasks,
        ITaskResumeResultStore results)
    {
        _tasks = tasks ?? throw new ArgumentNullException(nameof(tasks));
        _results = results ?? throw new ArgumentNullException(nameof(results));
    }

    public async Task ExecuteAsync(
        Guid taskId,
        string checkpointReferenceId,
        ReadOnlyMemory<byte> checkpoint,
        CancellationToken cancellationToken)
    {
        var task = OpenRouterTaskCheckpointService.Deserialize(checkpoint, taskId);
        var output = new StringBuilder();
        try
        {
            await foreach (var chunk in _tasks.StreamAsync(
                task.Requirements,
                task.Request,
                task.Policy,
                cancellationToken,
                requiredModelId: task.Request.ModelId,
                requiredProviderId: task.ProviderId,
                requiredAccountId: task.AccountId,
                requiredCredentialReferenceId: task.CredentialReferenceId)
                .WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                if (chunk is null || output.Length > MaximumResultCharacters - chunk.Length)
                    throw new ResumeRequiresAttentionException("The OpenRouter replay result exceeded the configured limit.");
                output.Append(chunk);
            }
        }
        catch (ProviderInvocationException exception) when (exception.IsDeferrableRateLimit)
        {
            throw new ResumeRequiresAttentionException(
                "OpenRouter rate-limited the scheduled retry again. No additional automatic retry was scheduled.");
        }

        if (output.Length == 0)
            throw new ResumeRequiresAttentionException("The OpenRouter replay returned an empty result.");

        var bytes = Encoding.UTF8.GetBytes(output.ToString());
        try
        {
            await _results.SaveAsync(taskId, checkpointReferenceId, bytes, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            output.Clear();
        }
    }
}
