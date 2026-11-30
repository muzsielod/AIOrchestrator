namespace AIOrchestrator.Core.Execution;

/// <summary>
/// Untrusted model output. It contains only a suggested delay and user-facing explanation;
/// task identity, dependency identity, reason, and checkpoint reference are supplied by the host.
/// </summary>
public sealed record LlmWaitSuggestion(TimeSpan SuggestedDelay, string Explanation);
