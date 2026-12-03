using System.Collections.Concurrent;

namespace AIOrchestrator.Core.Approvals;

/// <summary>
/// Process-local approval store for the initial foundation. Decisions are immutable,
/// expire automatically, and are bound to a fingerprint of the exact proposed action.
/// Replace with a durable store before relying on approvals across restarts.
/// </summary>
public sealed class InMemoryApprovalService : IApprovalService, IApprovalQueryService
{
    private readonly ConcurrentDictionary<Guid, ApprovalRecord> _records = new();
    private readonly TimeProvider _timeProvider;

    public InMemoryApprovalService(TimeProvider? timeProvider = null) =>
        _timeProvider = timeProvider ?? TimeProvider.System;

    public Task<ApprovalRecord> RequestApprovalAsync(
        ProposedAction action,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(action);

        var now = _timeProvider.GetUtcNow();
        if (action.Id == Guid.Empty)
            throw new ArgumentException("Action ID must not be empty.", nameof(action));
        if (action.ExpiresAt <= now)
            throw new ArgumentException("Approval request must expire in the future.", nameof(action));
        if (!ActionFingerprint.IsValid(action))
            throw new ArgumentException("Action fingerprint does not match the proposed action.", nameof(action));

        var record = new ApprovalRecord(
            action.Id, action.ActionHash, ApprovalState.Pending, null, action.ExpiresAt)
        {
            ActionKind = action.Kind,
            Target = action.Target,
            Summary = action.Summary,
            RequestedAt = now
        };

        if (!_records.TryAdd(action.Id, record))
            throw new InvalidOperationException("An approval request with this action ID already exists.");

        return Task.FromResult(record);
    }

    public Task<IReadOnlyList<ApprovalRecord>> GetPendingAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = _timeProvider.GetUtcNow();
        IReadOnlyList<ApprovalRecord> pending = _records.Values
            .Where(record => record.State == ApprovalState.Pending && record.ExpiresAt > now)
            .OrderBy(record => record.ExpiresAt)
            .ToArray();
        return Task.FromResult(pending);
    }

    public Task<IReadOnlyList<ApprovalRecord>> GetApprovedAsync(
        ProposedActionKind actionKind,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = _timeProvider.GetUtcNow();
        foreach (var record in _records.Values.Where(record =>
            record.ActionKind == actionKind &&
            record.State == ApprovalState.Approved &&
            record.ExpiresAt <= now))
        {
            _records.TryUpdate(record.ActionId, record with { State = ApprovalState.Expired }, record);
        }

        IReadOnlyList<ApprovalRecord> approved = _records.Values
            .Where(record => record.ActionKind == actionKind &&
                record.State == ApprovalState.Approved &&
                record.ExpiresAt > now)
            .OrderBy(record => record.ExpiresAt)
            .ToArray();
        return Task.FromResult(approved);
    }

    public Task<IReadOnlyList<ApprovalRecord>> GetTerminalAsync(
        ProposedActionKind actionKind,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = _timeProvider.GetUtcNow();
        foreach (var record in _records.Values.Where(record =>
            record.ActionKind == actionKind &&
            (record.State is ApprovalState.Pending or ApprovalState.Approved) &&
            record.ExpiresAt <= now))
        {
            _records.TryUpdate(record.ActionId, record with { State = ApprovalState.Expired }, record);
        }

        IReadOnlyList<ApprovalRecord> terminal = _records.Values
            .Where(record => record.ActionKind == actionKind &&
                record.State is ApprovalState.Rejected or ApprovalState.Expired or ApprovalState.Executed)
            .OrderBy(record => record.ExpiresAt)
            .ToArray();
        return Task.FromResult(terminal);
    }

    public Task<bool> IsApprovedForExactActionAsync(
        Guid actionId,
        string actionHash,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(actionHash) ||
            !_records.TryGetValue(actionId, out var record))
            return Task.FromResult(false);

        var valid = record.State == ApprovalState.Approved &&
                    record.ExpiresAt > _timeProvider.GetUtcNow() &&
                    string.Equals(record.ActionHash, actionHash, StringComparison.Ordinal);

        return Task.FromResult(valid);
    }

    public Task<bool> TryConsumeApprovedAsync(
        Guid actionId,
        string actionHash,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (actionId == Guid.Empty || string.IsNullOrWhiteSpace(actionHash))
            return Task.FromResult(false);
        while (true)
        {
            if (!_records.TryGetValue(actionId, out var current) ||
                current.State != ApprovalState.Approved ||
                !string.Equals(current.ActionHash, actionHash, StringComparison.Ordinal))
                return Task.FromResult(false);
            var next = current.ExpiresAt <= _timeProvider.GetUtcNow()
                ? current with { State = ApprovalState.Expired }
                : current with { State = ApprovalState.Executed };
            if (_records.TryUpdate(actionId, next, current))
                return Task.FromResult(next.State == ApprovalState.Executed);
        }
    }

    public Task<ApprovalRecord> DecideAsync(
        Guid actionId,
        ApprovalState decision,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (decision is not (ApprovalState.Approved or ApprovalState.Rejected))
            throw new ArgumentOutOfRangeException(nameof(decision), "Decision must be Approved or Rejected.");

        while (true)
        {
            if (!_records.TryGetValue(actionId, out var current))
                throw new KeyNotFoundException("Approval request was not found.");

            if (current.State != ApprovalState.Pending)
                throw new InvalidOperationException("Approval request has already been decided or expired.");

            var now = _timeProvider.GetUtcNow();
            var next = current.ExpiresAt <= now
                ? current with { State = ApprovalState.Expired }
                : current with { State = decision, DecidedAt = now };

            if (_records.TryUpdate(actionId, next, current))
            {
                if (next.State == ApprovalState.Expired)
                    throw new InvalidOperationException("Approval request has expired.");
                return Task.FromResult(next);
            }
        }
    }
}
