namespace AIOrchestrator.Core.Execution;

/// <summary>
/// Host-bound proposal combining an untrusted LLM delay suggestion with trusted task and checkpoint metadata. It has no scheduling effect until the user explicitly accepts it.
/// </summary>
public sealed record WaitProposal(
    Guid TaskId,
    WaitReason Reason,
    string DependencyId,
    TimeSpan SuggestedDelay,
    string CheckpointReferenceId,
    string Explanation);
