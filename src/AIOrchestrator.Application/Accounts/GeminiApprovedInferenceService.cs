using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIOrchestrator.Core.Approvals;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Core.Routing;

namespace AIOrchestrator.Application.Accounts;

/// <summary>
/// Creates one-use approvals for Gemini text requests. Prompts are held in memory only;
/// the persisted approval summary contains a SHA-256 request digest, never prompt content.
/// </summary>
public sealed class GeminiApprovedInferenceService
{
    private static readonly TimeSpan ApprovalLifetime = TimeSpan.FromMinutes(10);
    private readonly GeminiDeveloperApiConnectionService _connection;
    private readonly IApprovalService _approvals;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<Guid, PendingGeminiRequest> _pending = new();

    public GeminiApprovedInferenceService(
        GeminiDeveloperApiConnectionService connection,
        IApprovalService approvals,
        TimeProvider? timeProvider = null)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _approvals = approvals ?? throw new ArgumentNullException(nameof(approvals));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<ApprovalRecord> RequestApprovalAsync(
        string modelId,
        string systemPrompt,
        string userPrompt,
        int maxOutputTokens,
        bool jsonMode,
        UsagePolicyMode policy,
        CancellationToken cancellationToken)
    {
        if (policy != UsagePolicyMode.AskBeforePaid)
            throw new UnauthorizedAccessException(
                "Gemini cost and entitlement are Unknown. FreeOnly and UserConfiguredBudget deny this route; select AskBeforePaid to request a one-use approval.");
        if (string.IsNullOrWhiteSpace(modelId) || modelId.Length > 256)
            throw new ArgumentException("Select a valid Gemini model.", nameof(modelId));
        if (string.IsNullOrWhiteSpace(userPrompt) || userPrompt.Length > 64 * 1024 ||
            (systemPrompt?.Length ?? 0) > 64 * 1024)
            throw new ArgumentException("Gemini prompts must contain 1 to 65,536 characters.", nameof(userPrompt));
        if (maxOutputTokens is < 1 or > 8192)
            throw new ArgumentOutOfRangeException(nameof(maxOutputTokens));

        var account = await _connection.GetConnectedAccountAsync(cancellationToken).ConfigureAwait(false);
        if (account is null || account.ConnectionState != Core.Accounts.ProviderConnectionState.Connected)
            throw new UnauthorizedAccessException("Connect a Gemini Developer API account before requesting inference.");
        if (account.Billing != Core.Accounts.BillingState.Unknown ||
            account.Entitlement != Core.Accounts.EntitlementState.Unknown)
            throw new UnauthorizedAccessException("Gemini inference is restricted to accounts whose billing and entitlement remain Unknown.");

        var models = await _connection.GetModelsAsync(cancellationToken).ConfigureAwait(false);
        var model = models.FirstOrDefault(candidate =>
            string.Equals(candidate.ModelId, modelId, StringComparison.Ordinal));
        if (model is null || model.CostClass != CostClass.Unknown ||
            !model.Capabilities.TextInput || !model.Capabilities.TextOutput)
            throw new UnauthorizedAccessException("The selected Gemini model is not currently available for text generation.");

        var request = new ProviderRequest(modelId, systemPrompt ?? string.Empty, userPrompt, [], maxOutputTokens, jsonMode);
        var requestHash = ComputeRequestHash(request);
        var target = $"{GeminiDeveloperApiConnectionService.ProviderId}/{account.AccountId:D}/{modelId}";
        var summary = $"Gemini text generation · request SHA-256 {requestHash} · max output {maxOutputTokens} tokens · cost Unknown";
        var expiresAt = _timeProvider.GetUtcNow().Add(ApprovalLifetime);
        var action = new ProposedAction(
            Guid.NewGuid(), ProposedActionKind.PaidProviderCall, target, summary,
            ActionFingerprint.Create(ProposedActionKind.PaidProviderCall, target, summary, expiresAt),
            expiresAt);

        var approval = await _approvals.RequestApprovalAsync(action, cancellationToken).ConfigureAwait(false);
        _pending[action.Id] = new PendingGeminiRequest(account.AccountId, request, requestHash);
        return approval;
    }

    public async Task<string> ExecuteApprovedAsync(
        ApprovalRecord approval,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(approval);
        if (approval.ActionKind != ProposedActionKind.PaidProviderCall ||
            string.IsNullOrWhiteSpace(approval.Target) ||
            string.IsNullOrWhiteSpace(approval.Summary) ||
            approval.ExpiresAt <= _timeProvider.GetUtcNow())
            throw new UnauthorizedAccessException("The Gemini approval is invalid or expired.");

        if (!_pending.TryGetValue(approval.ActionId, out var pending))
            throw new InvalidOperationException(
                "The exact Gemini prompt is no longer in this app session. Reject this stale approval and prepare a new request.");

        var expectedTarget = $"{GeminiDeveloperApiConnectionService.ProviderId}/{pending.AccountId:D}/{pending.Request.ModelId}";
        var expectedSummary = $"Gemini text generation · request SHA-256 {pending.RequestHash} · max output {pending.Request.MaxOutputTokens} tokens · cost Unknown";
        var action = new ProposedAction(
            approval.ActionId, ProposedActionKind.PaidProviderCall, approval.Target, approval.Summary,
            approval.ActionHash, approval.ExpiresAt);
        if (!ActionFingerprint.IsValid(action) ||
            !string.Equals(approval.Target, expectedTarget, StringComparison.Ordinal) ||
            !string.Equals(approval.Summary, expectedSummary, StringComparison.Ordinal) ||
            !string.Equals(ComputeRequestHash(pending.Request), pending.RequestHash, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("The Gemini approval does not match the exact prepared request.");

        // Revalidate the account and model before consuming the approval. The connection service
        // repeats those checks after consumption immediately before the single generation request.
        var account = await _connection.GetConnectedAccountAsync(cancellationToken).ConfigureAwait(false);
        if (account is null || account.AccountId != pending.AccountId ||
            account.ConnectionState != Core.Accounts.ProviderConnectionState.Connected ||
            account.Billing != Core.Accounts.BillingState.Unknown ||
            account.Entitlement != Core.Accounts.EntitlementState.Unknown)
            throw new UnauthorizedAccessException("The Gemini account or its billing state changed after approval.");

        var models = await _connection.GetModelsAsync(cancellationToken).ConfigureAwait(false);
        if (!models.Any(model => model.ModelId == pending.Request.ModelId && model.CostClass == CostClass.Unknown))
            throw new UnauthorizedAccessException("The approved Gemini model is no longer available.");

        if (!await _approvals.TryConsumeApprovedAsync(
            approval.ActionId, approval.ActionHash, cancellationToken).ConfigureAwait(false))
            throw new UnauthorizedAccessException("The Gemini approval is not approved, has expired, or was already consumed.");

        _pending.TryRemove(approval.ActionId, out _);
        // No retry or failover follows this point. A transport error may be ambiguous.
        return await _connection.GenerateTextOnceAsync(
            pending.AccountId, pending.Request, cancellationToken).ConfigureAwait(false);
    }

    public static string ComputeRequestHash(ProviderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var canonical = JsonSerializer.Serialize(new
        {
            request.ModelId,
            request.SystemPrompt,
            request.UserPrompt,
            request.AttachmentIds,
            request.MaxOutputTokens,
            request.JsonMode
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private sealed record PendingGeminiRequest(
        Guid AccountId,
        ProviderRequest Request,
        string RequestHash);
}
