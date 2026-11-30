using AIOrchestrator.Core.Execution;

namespace AIOrchestrator.Application.Execution;

/// <summary>
/// Converts an explicitly user-accepted LLM wait suggestion into a durable schedule.
/// Merely receiving or parsing a proposal never schedules work.
/// </summary>
public sealed class WaitProposalService
{
    public static readonly TimeSpan MinimumDelay = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan MaximumDelay = TimeSpan.FromDays(7);
    private const int MaximumAttempts = 20;

    private readonly IWaitingTaskStore _store;

    public WaitProposalService(IWaitingTaskStore store) =>
        _store = store ?? throw new ArgumentNullException(nameof(store));

    public static WaitProposal BindSuggestion(
        LlmWaitSuggestion suggestion, Guid taskId, WaitReason reason,
        string dependencyId, string checkpointReferenceId)
    {
        ArgumentNullException.ThrowIfNull(suggestion);
        var proposal = new WaitProposal(taskId, reason, dependencyId,
            suggestion.SuggestedDelay, checkpointReferenceId, suggestion.Explanation);
        Validate(proposal);
        return proposal;
    }

    public static DateTimeOffset CalculateRetryAt(WaitProposal proposal, DateTimeOffset? now = null)
    {
        Validate(proposal);
        var acceptedAt = (now ?? DateTimeOffset.UtcNow).ToUniversalTime();
        return acceptedAt.Add(proposal.SuggestedDelay);
    }

    public async Task<DateTimeOffset> AcceptAsync(WaitProposal proposal, CancellationToken cancellationToken)
    {
        var retryAt = CalculateRetryAt(proposal);
        await _store.ScheduleAsync(new WaitScheduleRequest(
            proposal.TaskId,
            proposal.Reason,
            proposal.DependencyId,
            retryAt,
            retryAt,
            MaximumAttempts,
            proposal.CheckpointReferenceId,
            "user_accepted_llm_wait"), cancellationToken).ConfigureAwait(false);
        return retryAt;
    }

    private static void Validate(WaitProposal proposal)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        if (proposal.TaskId == Guid.Empty)
            throw new ArgumentException("Task ID is required.", nameof(proposal));
        if (!Enum.IsDefined(proposal.Reason))
            throw new ArgumentOutOfRangeException(nameof(proposal), "Wait reason is invalid.");
        ArgumentException.ThrowIfNullOrWhiteSpace(proposal.DependencyId);
        if (proposal.DependencyId.Length > 256 || proposal.DependencyId.Any(char.IsControl))
            throw new ArgumentException("Dependency identifier is invalid.", nameof(proposal));
        if (proposal.SuggestedDelay < MinimumDelay || proposal.SuggestedDelay > MaximumDelay)
            throw new ArgumentOutOfRangeException(nameof(proposal), "Suggested wait must be between five seconds and seven days.");
        if (!Guid.TryParseExact(proposal.CheckpointReferenceId, "N", out _))
            throw new ArgumentException("A valid protected checkpoint reference is required.", nameof(proposal));
        if (string.IsNullOrWhiteSpace(proposal.Explanation) || proposal.Explanation.Length > 500)
            throw new ArgumentException("A short explanation (1–500 characters) is required.", nameof(proposal));
    }
}
