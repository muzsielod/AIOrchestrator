namespace AIOrchestrator.Core.Diagnostics;

/// <summary>
/// A deliberately closed operational event schema. It has no free-form message,
/// exception, prompt, payload, credential, path, or user-content fields.
/// </summary>
public sealed record OperationalLogEvent(
    Guid OperationId,
    OperationalEventCode EventCode,
    OperationalOutcome Outcome,
    long? DurationMilliseconds = null,
    OperationalFailureCode? FailureCode = null);

public enum OperationalEventCode
{
    RuntimeInitialized = 1,
    LocalTaskStarted = 2,
    LocalTaskCompleted = 3,
    LocalTaskFailed = 4,
    LocalTaskCancelled = 5,
    WaitResumeTickFailed = 6
}

public enum OperationalOutcome
{
    Succeeded = 1,
    Failed = 2,
    Cancelled = 3,
    Started = 4
}

public enum OperationalFailureCode
{
    UnexpectedFailure = 1,
    ProviderUnavailable = 2,
    PolicyDenied = 3
}
