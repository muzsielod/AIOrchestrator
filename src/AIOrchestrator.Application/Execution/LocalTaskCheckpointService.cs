using System.Security.Cryptography;
using System.Text.Json;
using AIOrchestrator.Core.Execution;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Core.Routing;

namespace AIOrchestrator.Application.Execution;

/// <summary>
/// Creates a DPAPI-protected, versioned checkpoint for a local text task and binds
/// untrusted LLM wait advice to host-owned task/dependency metadata.
/// </summary>
public sealed class LocalTaskCheckpointService
{
    private const int CurrentSchemaVersion = 1;
    private readonly ITaskCheckpointStore _store;

    public LocalTaskCheckpointService(ITaskCheckpointStore store) =>
        _store = store ?? throw new ArgumentNullException(nameof(store));

    public async Task<WaitProposal> CreateWaitProposalAsync(
        Guid taskId, TaskRequirements requirements, ProviderRequest request,
        UsagePolicyMode policy, WaitReason reason, LlmWaitSuggestion suggestion,
        CancellationToken cancellationToken)
    {
        if (taskId == Guid.Empty) throw new ArgumentException("Task ID is required.", nameof(taskId));
        ArgumentNullException.ThrowIfNull(requirements);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(suggestion);
        if (policy != UsagePolicyMode.FreeOnly)
            throw new InvalidOperationException("Automatic checkpoint replay is restricted to FreeOnly tasks.");
        if (requirements.NeedsImages || requirements.NeedsFileInput || requirements.NeedsToolCalling ||
            request.AttachmentIds is null || request.AttachmentIds.Count != 0)
            throw new InvalidOperationException("Automatic checkpoint replay currently supports local text-only tasks without attachments.");
        if (string.IsNullOrWhiteSpace(request.ModelId) || request.ModelId.Length > 256)
            throw new ArgumentException("A valid local model ID is required.", nameof(request));
        if (suggestion.SuggestedDelay < WaitProposalService.MinimumDelay ||
            suggestion.SuggestedDelay > WaitProposalService.MaximumDelay ||
            string.IsNullOrWhiteSpace(suggestion.Explanation) || suggestion.Explanation.Length > 500)
            throw new ArgumentException("The LLM wait suggestion is outside the accepted bounds.", nameof(suggestion));

        var checkpoint = new LocalTaskCheckpoint(CurrentSchemaVersion, taskId, requirements, request,
            UsagePolicyMode.FreeOnly, DateTimeOffset.UtcNow);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(checkpoint);
        string? reference = null;
        try
        {
            reference = await _store.SaveAsync(bytes, cancellationToken).ConfigureAwait(false);
            return WaitProposalService.BindSuggestion(suggestion, taskId, reason,
                OllamaWaitDependencyProbe.ForModel(request.ModelId), reference);
        }
        catch
        {
            if (reference is not null)
            {
                try { await _store.DeleteAsync(reference, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception) { /* Preserve the original failure; an orphan is still DPAPI-protected. */ }
            }
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    internal static LocalTaskCheckpoint Deserialize(ReadOnlyMemory<byte> payload, Guid expectedTaskId)
    {
        if (payload.IsEmpty || payload.Length > 10 * 1024 * 1024)
            throw new ResumeRequiresAttentionException("The task checkpoint has an invalid size.");
        LocalTaskCheckpoint? checkpoint;
        try { checkpoint = JsonSerializer.Deserialize<LocalTaskCheckpoint>(payload.Span); }
        catch (JsonException) { throw new ResumeRequiresAttentionException("The task checkpoint format is invalid."); }
        if (checkpoint is null || checkpoint.SchemaVersion != CurrentSchemaVersion ||
            checkpoint.TaskId != expectedTaskId || checkpoint.TaskId == Guid.Empty ||
            checkpoint.Requirements is null || checkpoint.Request is null ||
            checkpoint.Policy != UsagePolicyMode.FreeOnly ||
            !Enum.IsDefined(checkpoint.Policy) ||
            string.IsNullOrWhiteSpace(checkpoint.Request.ModelId) ||
            checkpoint.Request.ModelId.Length > 256 ||
            checkpoint.Request.UserPrompt is null || checkpoint.Request.SystemPrompt is null ||
            checkpoint.Request.AttachmentIds is null)
            throw new ResumeRequiresAttentionException("The task checkpoint identity or policy is invalid.");
        if (checkpoint.Requirements.NeedsImages || checkpoint.Requirements.NeedsFileInput ||
            checkpoint.Requirements.NeedsToolCalling || checkpoint.Request.AttachmentIds.Count != 0)
            throw new ResumeRequiresAttentionException("This local checkpoint contains unsupported task capabilities.");
        return checkpoint;
    }
}

public sealed record LocalTaskCheckpoint(
    int SchemaVersion,
    Guid TaskId,
    TaskRequirements Requirements,
    ProviderRequest Request,
    UsagePolicyMode Policy,
    DateTimeOffset CreatedAtUtc);
