namespace AIOrchestrator.Core.Accounts;

/// <summary>Identifies the Google Cloud project which owns a Gemini API key.</summary>
public sealed record GoogleCloudApiKeyProjectBinding(string ProjectNumber);

public interface IGoogleCloudApiKeyProjectReader
{
    Task<GoogleCloudApiKeyProjectBinding> LookupProjectAsync(
        string apiKey, string accessToken, CancellationToken cancellationToken);
}

/// <summary>Minimal identity for the project that owns a Gemini API key.</summary>
public sealed record GoogleCloudProjectIdentity(string ProjectNumber, string ProjectId);

public interface IGoogleCloudProjectIdentityReader
{
    Task<GoogleCloudProjectIdentity> GetProjectAsync(
        string projectNumber, string accessToken, CancellationToken cancellationToken);
}

public enum GeminiQuotaConfidence
{
    Unknown = 0
}

/// <summary>
/// Read-only account-bound observations. These never represent Free-tier entitlement,
/// model pricing, remaining quota, or permission to invoke Gemini.
/// </summary>
public sealed record GoogleCloudGeminiProjectVerificationResult(
    string ProjectNumber,
    string ProjectId,
    bool BillingEnabled,
    DateTimeOffset CheckedAt,
    GeminiQuotaConfidence QuotaConfidence,
    string QuotaExplanation,
    GeminiQuotaDiagnostics QuotaDiagnostics);
