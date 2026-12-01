using AIOrchestrator.Core.Providers;

namespace AIOrchestrator.Core.Accounts;

/// <summary>
/// A provider-reported quota observation bound to one account and one model.
/// It is routing evidence only when the source is officially documented, the observation
/// is fresh, and the remaining allowance is positively verified.
/// </summary>
public sealed record ProviderQuotaEvidence(
    Guid AccountId,
    string ProviderId,
    string ModelId,
    int? RemainingQuota,
    QuotaConfidence Confidence,
    DateTimeOffset ObservedAt,
    DateTimeOffset? ResetsAt,
    string EvidenceUri,
    bool IsOfficiallyDocumented);
