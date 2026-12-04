using AIOrchestrator.Core.Accounts;

namespace AIOrchestrator.Core.Providers;

public enum ProviderAuthKind
{
    ApiKey,
    OAuthAuthorizationCode,
    OAuthDeviceCode,
    OfficialCli,
    LocalEndpoint
}

public enum ProviderConnectionState
{
    NotConnected,
    Connecting,
    Connected,
    Expired,
    Invalid,
    TemporarilyUnavailable
}

public enum ProviderHealth
{
    Unknown,
    Available,
    RateLimited,
    Unavailable,
    AuthenticationRequired,
    BillingBlocked
}

public enum CostClass
{
    FreeVerified,
    FreeTierWithLimits,
    Paid,
    Unknown
}

public enum QuotaConfidence
{
    Verified,
    Estimated,
    Unknown
}

public sealed record ProviderAuthOption(
    ProviderAuthKind Kind,
    string ProductName,
    bool IsOfficiallyDocumented,
    string? DocumentationUri);

public sealed record ModelCapabilities(
    bool TextInput,
    bool TextOutput,
    bool Streaming,
    bool ImageInput,
    bool FileInput,
    bool ToolCalling,
    int? ContextWindowTokens,
    bool? SupportsThinking = null,
    bool? SupportsStructuredOutput = null);

/// <summary>
/// Optional runtime facts reported by a local model host. These are selection hints,
/// not a benchmark or a guarantee of model quality.
/// </summary>
public sealed record ModelRuntimeMetadata(
    string? Family = null,
    long? ParameterCount = null,
    string? ParameterSize = null,
    string? QuantizationLevel = null,
    long? SizeBytes = null,
    bool? IsLoaded = null,
    long? SizeVramBytes = null,
    int? LoadedContextWindowTokens = null);

public sealed record ModelDescriptor(
    string ProviderId,
    string ModelId,
    string DisplayName,
    ModelCapabilities Capabilities,
    CostClass CostClass,
    ModelRuntimeMetadata? RuntimeMetadata = null);

public sealed record ProviderUsage(
    long? InputTokens,
    long? OutputTokens,
    decimal? EstimatedCost,
    QuotaConfidence QuotaConfidence,
    string? QuotaDescription);

public sealed record ProviderStatus(
    ProviderHealth Health,
    DateTimeOffset CheckedAt,
    string? DiagnosticCode);

public sealed record ProviderRequest(
    string ModelId,
    string SystemPrompt,
    string UserPrompt,
    IReadOnlyList<string> AttachmentIds,
    int? MaxOutputTokens,
    bool JsonMode = false,
    bool? Think = null);

public sealed record ProviderResponse(
    string Text,
    string ProviderId,
    string ModelId,
    ProviderUsage? Usage);

public interface IAiProvider
{
    string ProviderId { get; }

    /// <summary>
    /// True only for a provider that executes inference against a local endpoint and
    /// does not use a provider-hosted account. Cloud adapters inherit false by default.
    /// </summary>
    bool IsLocalEndpoint => false;

    IReadOnlyList<ProviderAuthOption> SupportedAuthentication { get; }

    Task<IReadOnlyList<ModelDescriptor>> GetModelsAsync(
        CancellationToken cancellationToken);

    Task<ProviderStatus> CheckHealthAsync(
        CancellationToken cancellationToken);

    IAsyncEnumerable<string> StreamAsync(
        ProviderRequest request,
        CancellationToken cancellationToken);
}


/// <summary>
/// Optional stricter invocation contract for cloud providers. The coordinator passes the
/// exact account snapshot whose identity and credential reference it has just revalidated.
/// The adapter must reject a changed account rather than selecting another connected account.
/// </summary>
public interface IAccountBoundAiProvider
{
    IAsyncEnumerable<string> StreamAsync(
        ProviderRequest request,
        ProviderAccount account,
        CancellationToken cancellationToken);
}
