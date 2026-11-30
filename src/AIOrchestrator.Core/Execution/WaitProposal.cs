namespace AIOrchestrator.Core.Execution;

/// <summary>
/// A model-generated suggestion only. It has no scheduling effect until the user explicitly accepts it.
/// </summary>
public sealed record WaitProposal(
    Guid TaskId,
    WaitReason Reason,
    string DependencyId,
    TimeSpan SuggestedDelay,
    string CheckpointReferenceId,
    string Explanation);
