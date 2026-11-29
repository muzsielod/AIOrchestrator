namespace AIOrchestrator.Core.Diagnostics;

/// <summary>
/// Writes allowlisted, metadata-only operational events. Implementations must not
/// accept or persist arbitrary messages, exception objects, prompts, or payloads.
/// </summary>
public interface IOperationalLogger
{
    Task WriteAsync(OperationalLogEvent entry, CancellationToken cancellationToken = default);
}
