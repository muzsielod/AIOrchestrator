using System.Security.Cryptography;
using System.Text.Json;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Execution;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Core.Routing;
using AIOrchestrator.Infrastructure.Providers;

namespace AIOrchestrator.Application.Execution;

/// <summary>
/// Creates a protected checkpoint for exactly one user-approved OpenRouter Free-tier retry.
/// Credentials are never copied into the checkpoint; only the account ID and opaque vault
/// reference are retained so the same connection can be revalidated before replay.
/// </summary>
public sealed class OpenRouterTaskCheckpointService
{
    private const int CurrentSchemaVersion = 1;
    private const int MaximumPromptCharacters = 768 * 1024;
    private readonly ITaskCheckpointStore _store;

    public OpenRouterTaskCheckpointService(ITaskCheckpointStore store) =>
        _store = store ?? throw new ArgumentNullException(nameof(store));

    public async Task<WaitProposal> CreateWaitProposalAsync(
        Guid taskId,
        TaskRequirements requirements,
        ProviderRequest request,
        UsagePolicyMode policy,
        WaitReason reason,
        LlmWaitSuggestion suggestion,
        ProviderAccount account,
        CancellationToken cancellationToken)
    {
        if (taskId == Guid.Empty)
            throw new ArgumentException("Task ID is required.", nameof(taskId));
        ArgumentNullException.ThrowIfNull(requirements);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(suggestion);
        ArgumentNullException.ThrowIfNull(account);

        if (policy != UsagePolicyMode.FreeOnly || reason != WaitReason.ProviderRateLimit)
            throw new InvalidOperationException("Only a FreeOnly OpenRouter rate-limit response can create a cloud retry checkpoint.");
        if (account.AccountId == Guid.Empty ||
            !string.Equals(account.ProviderId, OpenRouterProvider.ProviderIdValue, StringComparison.Ordinal) ||
            account.AuthenticationKind != ProviderAuthKind.ApiKey ||
            account.ConnectionState != ProviderConnectionState.Connected ||
            account.Entitlement != EntitlementState.Free ||
            account.Billing != BillingState.FreeAllowance ||
            string.IsNullOrWhiteSpace(account.SecretReferenceId) ||
            account.SecretReferenceId.Length > 256 ||
            account.SecretReferenceId.Any(char.IsControl))
            throw new UnauthorizedAccessException("The selected OpenRouter account binding is invalid.");
        if (!OpenRouterProvider.IsEligibleFreeModelId(request.ModelId) ||
            request.ModelId.Equals("openrouter/free", StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Only the exact selected OpenRouter :free model can be checkpointed.");
        if (requirements.NeedsImages || requirements.NeedsFileInput || requirements.NeedsToolCalling ||
            request.AttachmentIds is null || request.AttachmentIds.Count != 0 ||
            !request.JsonMode)
            throw new InvalidOperationException("OpenRouter retry checkpoints support structured text-only requests without attachment IDs.");
        if (string.IsNullOrWhiteSpace(request.UserPrompt) ||
            request.UserPrompt.Length > MaximumPromptCharacters ||
            (request.SystemPrompt?.Length ?? 0) > 32_768 ||
            request.MaxOutputTokens is not int outputTokens || outputTokens is < 1 or > 8192)
            throw new ArgumentException("The OpenRouter request is outside the checkpoint bounds.", nameof(request));
        if (suggestion.SuggestedDelay < WaitProposalService.MinimumDelay ||
            suggestion.SuggestedDelay > WaitProposalService.MaximumDelay ||
            string.IsNullOrWhiteSpace(suggestion.Explanation) ||
            suggestion.Explanation.Length > 500)
            throw new ArgumentException("The provider retry delay is outside the accepted bounds.", nameof(suggestion));

        var checkpoint = new OpenRouterTaskCheckpoint(
            CurrentSchemaVersion,
            taskId,
            OpenRouterProvider.ProviderIdValue,
            account.AccountId,
            account.SecretReferenceId,
            requirements,
            request,
            UsagePolicyMode.FreeOnly,
            DateTimeOffset.UtcNow);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(checkpoint);
        string? reference = null;
        try
        {
            reference = await _store.SaveAsync(bytes, cancellationToken).ConfigureAwait(false);
            return WaitProposalService.BindSuggestion(
                suggestion,
                taskId,
                reason,
                OpenRouterWaitDependencyProbe.ForAccountModel(account, request.ModelId),
                reference);
        }
        catch
        {
            if (reference is not null)
            {
                try { await _store.DeleteAsync(reference, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception) { /* Preserve the original failure; the orphan remains DPAPI-protected. */ }
            }
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    internal static OpenRouterTaskCheckpoint Deserialize(
        ReadOnlyMemory<byte> payload,
        Guid expectedTaskId)
    {
        if (payload.IsEmpty || payload.Length > 10 * 1024 * 1024)
            throw new ResumeRequiresAttentionException("The OpenRouter checkpoint has an invalid size.");

        OpenRouterTaskCheckpoint? checkpoint;
        try { checkpoint = JsonSerializer.Deserialize<OpenRouterTaskCheckpoint>(payload.Span); }
        catch (JsonException)
        {
            throw new ResumeRequiresAttentionException("The OpenRouter checkpoint format is invalid.");
        }

        if (checkpoint is null ||
            checkpoint.SchemaVersion != CurrentSchemaVersion ||
            checkpoint.TaskId != expectedTaskId ||
            checkpoint.TaskId == Guid.Empty ||
            !string.Equals(checkpoint.ProviderId, OpenRouterProvider.ProviderIdValue, StringComparison.Ordinal) ||
            checkpoint.AccountId == Guid.Empty ||
            string.IsNullOrWhiteSpace(checkpoint.CredentialReferenceId) ||
            checkpoint.CredentialReferenceId.Length > 256 ||
            checkpoint.CredentialReferenceId.Any(char.IsControl) ||
            checkpoint.Requirements is null ||
            checkpoint.Request is null ||
            checkpoint.Policy != UsagePolicyMode.FreeOnly ||
            !Enum.IsDefined(checkpoint.Policy) ||
            !OpenRouterProvider.IsEligibleFreeModelId(checkpoint.Request.ModelId) ||
            string.IsNullOrWhiteSpace(checkpoint.Request.UserPrompt) ||
            checkpoint.Request.UserPrompt.Length > MaximumPromptCharacters ||
            checkpoint.Request.SystemPrompt is null ||
            checkpoint.Request.SystemPrompt.Length > 32_768 ||
            checkpoint.Request.MaxOutputTokens is not int outputTokens || outputTokens is < 1 or > 8192 ||
            checkpoint.Request.AttachmentIds is null ||
            checkpoint.Request.AttachmentIds.Count != 0 ||
            !checkpoint.Request.JsonMode)
            throw new ResumeRequiresAttentionException("The OpenRouter checkpoint identity, account binding, or FreeOnly policy is invalid.");

        if (checkpoint.Requirements.NeedsImages ||
            checkpoint.Requirements.NeedsFileInput ||
            checkpoint.Requirements.NeedsToolCalling)
            throw new ResumeRequiresAttentionException("The OpenRouter checkpoint contains unsupported task capabilities.");

        return checkpoint;
    }
}

public sealed record OpenRouterTaskCheckpoint(
    int SchemaVersion,
    Guid TaskId,
    string ProviderId,
    Guid AccountId,
    string CredentialReferenceId,
    TaskRequirements Requirements,
    ProviderRequest Request,
    UsagePolicyMode Policy,
    DateTimeOffset CreatedAtUtc);
