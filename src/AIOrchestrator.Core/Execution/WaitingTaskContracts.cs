namespace AIOrchestrator.Core.Execution;

public enum WaitReason
{
    ProviderQuotaReset,
    ProviderRateLimit,
    ProviderUnavailable,
    ModelUnavailable,
    ToolUnavailable,
    CapabilityUnavailable,
    ExternalDependencyUnavailable,
    UserRequested
}

public enum WaitState
{
    Waiting,
    ReadyToResume,
    Resuming,
    Completed,
    Cancelled,
    Failed,
    NeedsAttention
}

/// <summary>
/// Durable, non-sensitive scheduling metadata for a suspended task. Task content and
/// credentials are deliberately excluded; CheckpointReferenceId points to protected
/// local state managed by a separate store.
/// </summary>
public sealed record WaitingTask(
    Guid WaitId,
    Guid TaskId,
    WaitReason Reason,
    string DependencyId,
    DateTimeOffset? ExpectedAvailableAt,
    DateTimeOffset NextCheckAt,
    int AttemptCount,
    int MaximumAttempts,
    WaitState State,
    string? CheckpointReferenceId,
    string? DiagnosticCode,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? LeaseExpiresAt);

public sealed record WaitScheduleRequest(
    Guid TaskId,
    WaitReason Reason,
    string DependencyId,
    DateTimeOffset? ExpectedAvailableAt,
    DateTimeOffset NextCheckAt,
    int MaximumAttempts,
    string? CheckpointReferenceId,
    string? DiagnosticCode);

public interface IWaitingTaskStore
{
    Task ScheduleAsync(WaitScheduleRequest request, CancellationToken cancellationToken);
    Task<IReadOnlyList<WaitingTask>> GetRecentAsync(int maximumCount, CancellationToken cancellationToken);
    Task<IReadOnlyList<WaitingTask>> GetDueAsync(DateTimeOffset now, int maximumCount, CancellationToken cancellationToken);
    Task<bool> TryAcquireResumeLeaseAsync(Guid waitId, DateTimeOffset now, TimeSpan leaseDuration, CancellationToken cancellationToken);
    Task MarkReadyAsync(Guid waitId, DateTimeOffset nextCheckAt, string? diagnosticCode, CancellationToken cancellationToken);
    Task MarkResumingAsync(Guid waitId, CancellationToken cancellationToken);
    Task CompleteAsync(Guid waitId, CancellationToken cancellationToken);
    Task CancelAsync(Guid waitId, CancellationToken cancellationToken);
    Task FailAsync(Guid waitId, string diagnosticCode, bool needsAttention, CancellationToken cancellationToken);

    /// <summary>
    /// Requeues only a NeedsAttention item with the exact expected diagnostic after the user
    /// satisfies a provider-consent requirement. Implementations must not requeue an
    /// indeterminate resume outcome.
    /// </summary>
    Task<bool> TryRequeueAfterUserActionAsync(
        Guid waitId,
        string expectedDiagnosticCode,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        Task.FromResult(false);
}
