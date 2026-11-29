namespace AIOrchestrator.Core.Audit;

/// <summary>Safe operational metadata only. Never place prompts, source content, tokens, or request bodies here.</summary>
public sealed record AuditEvent(
    Guid EventId,
    DateTimeOffset OccurredAt,
    string EventType,
    string EntityType,
    string EntityId,
    string Summary);

public sealed record AuditEventQuery(
    string? SearchText = null,
    string? EventType = null,
    DateTimeOffset? From = null,
    DateTimeOffset? To = null,
    int Limit = 200);

public interface IAuditEventStore
{
    Task<IReadOnlyList<AuditEvent>> QueryAsync(AuditEventQuery query, CancellationToken cancellationToken);
}
