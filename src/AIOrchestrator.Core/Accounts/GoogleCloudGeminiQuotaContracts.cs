namespace AIOrchestrator.Core.Accounts;

public enum GeminiQuotaDiagnosticSourceState
{
    Available = 0,
    NoData = 1,
    Unavailable = 2,
    Incomplete = 3
}

/// <summary>
/// A quota ceiling returned by Service Usage for the exact Gemini API key owner project.
/// EffectiveLimit is a configured ceiling, not a remaining-usage value.
/// </summary>
public sealed record GeminiConfiguredQuotaBucket(
    string QuotaMetric,
    string DisplayName,
    string LimitName,
    string Unit,
    string EffectiveLimit,
    string DefaultLimit,
    bool IsPrecise,
    IReadOnlyDictionary<string, string> Dimensions);

/// <summary>
/// One raw Cloud Monitoring DELTA sample from Gemini's documented per-model Free-tier
/// request-usage metric. Samples are retained raw; the diagnostic does not infer a
/// complete quota-day total or remaining quota from a partial telemetry window.
/// </summary>
public sealed record GeminiQuotaUsageSample(
    string QuotaMetric,
    string Model,
    string LimitName,
    string? Method,
    string Location,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    long Usage);

/// <summary>
/// Read-only diagnostic evidence. Missing or delayed time series are not treated as
/// zero usage, and neither source establishes Free-tier entitlement or route eligibility.
/// </summary>
public sealed record GeminiQuotaDiagnostics(
    DateTimeOffset CheckedAt,
    DateTimeOffset MonitoringWindowStart,
    DateTimeOffset MonitoringWindowEnd,
    GeminiQuotaDiagnosticSourceState ServiceUsageState,
    IReadOnlyList<GeminiConfiguredQuotaBucket> ConfiguredBuckets,
    bool ConfiguredBucketsTruncated,
    string ServiceUsageExplanation,
    GeminiQuotaDiagnosticSourceState MonitoringState,
    IReadOnlyList<GeminiQuotaUsageSample> UsageSamples,
    bool UsageSamplesTruncated,
    string MonitoringExplanation);

public interface IGoogleCloudGeminiQuotaDiagnosticsReader
{
    Task<GeminiQuotaDiagnostics> ReadAsync(
        string projectNumber,
        string projectId,
        string accessToken,
        CancellationToken cancellationToken);
}
