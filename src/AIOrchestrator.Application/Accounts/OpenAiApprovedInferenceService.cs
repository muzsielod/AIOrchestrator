using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Approvals;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Core.Routing;

namespace AIOrchestrator.Application.Accounts;

/// <summary>
/// Creates one-use approvals for OpenAI Responses API text requests. Prompts stay in memory;
/// persisted approval metadata contains only a SHA-256 request fingerprint.
/// </summary>
public sealed class OpenAiApprovedInferenceService
{
    private static readonly TimeSpan ApprovalLifetime = TimeSpan.FromMinutes(10);
    private const int MaximumPendingRequests = 16;
    private readonly OpenAiApiConnectionService _connection;
    private readonly IApprovalService _approvals;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<Guid, PendingOpenAiRequest> _pending = new();

    public OpenAiApprovedInferenceService(
        OpenAiApiConnectionService connection,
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
                "OpenAI API billing, entitlement, and remaining credits are Unknown. FreeOnly and UserConfiguredBudget deny this route; select AskBeforePaid to request a one-use approval.");
        if (string.IsNullOrWhiteSpace(modelId) || modelId.Length > 256 || modelId.Any(char.IsControl))
            throw new ArgumentException("Select a valid OpenAI model.", nameof(modelId));
        if (string.IsNullOrWhiteSpace(userPrompt) || userPrompt.Length > 64 * 1024 ||
            (systemPrompt?.Length ?? 0) > 64 * 1024)
            throw new ArgumentException("OpenAI prompts must contain 1 to 65,536 characters.", nameof(userPrompt));
        if (maxOutputTokens is < 1 or > 8192)
            throw new ArgumentOutOfRangeException(nameof(maxOutputTokens));

        var now = _timeProvider.GetUtcNow();
        foreach (var item in _pending)
        {
            if (item.Value.ExpiresAt <= now)
                _pending.TryRemove(item.Key, out _);
        }
        if (_pending.Count >= MaximumPendingRequests)
            throw new InvalidOperationException(
                "Too many OpenAI approvals are pending in this app session. Reject or allow an existing approval to expire before preparing another request.");

        var account = await _connection.GetConnectedAccountAsync(cancellationToken).ConfigureAwait(false);
        if (account is null || account.ConnectionState != ProviderConnectionState.Connected)
            throw new UnauthorizedAccessException("Connect an OpenAI project API key before requesting inference.");
        if (account.Billing != BillingState.Unknown || account.Entitlement != EntitlementState.Unknown)
            throw new UnauthorizedAccessException(
                "This OpenAI inference path is restricted to accounts whose billing and entitlement remain Unknown.");

        var models = await _connection.GetModelsAsync(cancellationToken).ConfigureAwait(false);
        if (!models.Any(model => string.Equals(model.ModelId, modelId, StringComparison.Ordinal)))
            throw new UnauthorizedAccessException("The selected OpenAI model is not present in the current read-only model catalog.");

        var request = new ProviderRequest(modelId, systemPrompt ?? string.Empty, userPrompt, [], maxOutputTokens, jsonMode);
        var requestHash = ComputeRequestHash(request);
        var target = $"{OpenAiApiConnectionService.ProviderId}/{account.AccountId:D}/{modelId}";
        var summary = $"OpenAI Responses API text generation · request SHA-256 {requestHash} · max output {maxOutputTokens} tokens · cost Unknown";
        var expiresAt = now.Add(ApprovalLifetime);
        var action = new ProposedAction(
            Guid.NewGuid(), ProposedActionKind.PaidProviderCall, target, summary,
            ActionFingerprint.Create(ProposedActionKind.PaidProviderCall, target, summary, expiresAt),
            expiresAt);

        var approval = await _approvals.RequestApprovalAsync(action, cancellationToken).ConfigureAwait(false);
        _pending[action.Id] = new PendingOpenAiRequest(
            account.AccountId, account.SecretReferenceId, request, requestHash, expiresAt);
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
            throw new UnauthorizedAccessException("The OpenAI approval is invalid or expired.");

        if (!_pending.TryGetValue(approval.ActionId, out var pending))
            throw new InvalidOperationException(
                "The exact OpenAI prompt is no longer in this app session. Reject this stale approval and prepare a new request.");

        var expectedTarget = $"{OpenAiApiConnectionService.ProviderId}/{pending.AccountId:D}/{pending.Request.ModelId}";
        var expectedSummary = $"OpenAI Responses API text generation · request SHA-256 {pending.RequestHash} · max output {pending.Request.MaxOutputTokens} tokens · cost Unknown";
        var action = new ProposedAction(
            approval.ActionId, ProposedActionKind.PaidProviderCall, approval.Target, approval.Summary,
            approval.ActionHash, approval.ExpiresAt);
        if (!ActionFingerprint.IsValid(action) ||
            !string.Equals(approval.Target, expectedTarget, StringComparison.Ordinal) ||
            !string.Equals(approval.Summary, expectedSummary, StringComparison.Ordinal) ||
            !string.Equals(ComputeRequestHash(pending.Request), pending.RequestHash, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("The OpenAI approval does not match the exact prepared request.");

        var account = await _connection.GetConnectedAccountAsync(cancellationToken).ConfigureAwait(false);
        if (account is null || account.AccountId != pending.AccountId ||
            !string.Equals(account.SecretReferenceId, pending.SecretReferenceId, StringComparison.Ordinal) ||
            account.ConnectionState != ProviderConnectionState.Connected ||
            account.Billing != BillingState.Unknown ||
            account.Entitlement != EntitlementState.Unknown)
            throw new UnauthorizedAccessException("The OpenAI account or API credential changed after approval.");

        var models = await _connection.GetModelsAsync(cancellationToken).ConfigureAwait(false);
        if (!models.Any(model => model.ModelId == pending.Request.ModelId))
            throw new UnauthorizedAccessException("The approved OpenAI model is no longer available.");

        if (!await _approvals.TryConsumeApprovedAsync(
            approval.ActionId, approval.ActionHash, cancellationToken).ConfigureAwait(false))
            throw new UnauthorizedAccessException("The OpenAI approval is not approved, has expired, or was already consumed.");

        _pending.TryRemove(approval.ActionId, out _);
        // No retry or failover follows this point. A transport error may be ambiguous.
        return await _connection.GenerateTextOnceAsync(
            pending.AccountId, pending.SecretReferenceId, pending.Request, cancellationToken).ConfigureAwait(false);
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

    private sealed record PendingOpenAiRequest(
        Guid AccountId,
        string SecretReferenceId,
        ProviderRequest Request,
        string RequestHash,
        DateTimeOffset ExpiresAt);
}
