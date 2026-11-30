using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using AIOrchestrator.Core.Providers;

namespace AIOrchestrator.Infrastructure.Providers;

/// <summary>
/// Read-only Gemini Developer API adapter. This milestone deliberately supports model
/// discovery and credential validation only; inference is not implemented here.
/// Every discovered model remains Unknown cost until a separate account/quota verifier exists.
/// </summary>
public sealed class GeminiDeveloperApiProvider : IAiProvider, IDisposable
{
    private const string ApiKeyHeader = "x-goog-api-key";
    private const int MaximumCatalogResponseCharacters = 1_000_000;
    private readonly Func<CancellationToken, Task<string?>> _apiKeyProvider;
    private readonly HttpClient _httpClient;

    public GeminiDeveloperApiProvider(
        Func<CancellationToken, Task<string?>> apiKeyProvider,
        HttpMessageHandler? handler = null)
    {
        _apiKeyProvider = apiKeyProvider ?? throw new ArgumentNullException(nameof(apiKeyProvider));
        var transport = handler ?? new SocketsHttpHandler { AllowAutoRedirect = false };
        _httpClient = new HttpClient(transport, disposeHandler: true)
        {
            BaseAddress = new Uri("https://generativelanguage.googleapis.com/"),
            Timeout = TimeSpan.FromSeconds(15)
        };
    }

    public string ProviderId => "google-gemini-api";

    public IReadOnlyList<ProviderAuthOption> SupportedAuthentication { get; } =
    [
        new ProviderAuthOption(ProviderAuthKind.ApiKey, "Google Gemini Developer API key", true,
            "https://ai.google.dev/gemini-api/docs/api-key")
    ];

    public async Task<IReadOnlyList<ModelDescriptor>> GetModelsAsync(CancellationToken cancellationToken)
    {
        var apiKey = await _apiKeyProvider(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new UnauthorizedAccessException("No Gemini API key is available from the OS-backed secret store.");

        using var request = new HttpRequestMessage(HttpMethod.Get, "v1beta/models?pageSize=100");
        request.Headers.TryAddWithoutValidation(ApiKeyHeader, apiKey);

        using var response = await _httpClient.SendAsync(request,
            HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new GeminiDeveloperApiException(response.StatusCode);

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (body.Length > MaximumCatalogResponseCharacters)
            throw new InvalidDataException("Gemini returned an oversized model catalog.");

        ModelsEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<ModelsEnvelope>(body);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Gemini returned an invalid model catalog.");
        }

        if (envelope?.Models is null)
            throw new InvalidDataException("Gemini returned an invalid model catalog.");

        return envelope.Models
            .Where(model => !string.IsNullOrWhiteSpace(model.Name) &&
                model.SupportedGenerationMethods?.Contains("generateContent", StringComparer.Ordinal) == true)
            .Select(model => new ModelDescriptor(
                ProviderId,
                model.Name!,
                string.IsNullOrWhiteSpace(model.DisplayName) ? model.Name! : model.DisplayName!,
                new ModelCapabilities(
                    TextInput: true,
                    TextOutput: true,
                    Streaming: false,
                    ImageInput: false,
                    FileInput: false,
                    ToolCalling: false,
                    ContextWindowTokens: model.InputTokenLimit is > 0 ? model.InputTokenLimit : null),
                CostClass.Unknown))
            .OrderBy(model => model.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<ProviderStatus> CheckHealthAsync(CancellationToken cancellationToken)
    {
        try
        {
            var models = await GetModelsAsync(cancellationToken).ConfigureAwait(false);
            return new ProviderStatus(
                models.Count > 0 ? ProviderHealth.Available : ProviderHealth.Unavailable,
                DateTimeOffset.UtcNow,
                models.Count > 0 ? null : "gemini-no-generative-models");
        }
        catch (GeminiDeveloperApiException exception)
        {
            var health = exception.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => ProviderHealth.AuthenticationRequired,
                HttpStatusCode.TooManyRequests => ProviderHealth.RateLimited,
                _ => ProviderHealth.Unavailable
            };
            return new ProviderStatus(health, DateTimeOffset.UtcNow,
                $"gemini-http-{(int)exception.StatusCode}");
        }
        catch (HttpRequestException)
        {
            return new ProviderStatus(ProviderHealth.Unavailable, DateTimeOffset.UtcNow, "gemini-unreachable");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ProviderStatus(ProviderHealth.Unavailable, DateTimeOffset.UtcNow, "gemini-timeout");
        }
        catch (InvalidDataException)
        {
            return new ProviderStatus(ProviderHealth.Unavailable, DateTimeOffset.UtcNow, "gemini-invalid-catalog");
        }
    }

    public IAsyncEnumerable<string> StreamAsync(
        ProviderRequest request,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException(
            "Gemini inference is disabled until account entitlement, billing state, and free quota can be verified.");

    public void Dispose() => _httpClient.Dispose();

    private sealed record ModelsEnvelope(
        [property: JsonPropertyName("models")] List<ModelEntry>? Models);

    private sealed record ModelEntry(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("displayName")] string? DisplayName,
        [property: JsonPropertyName("inputTokenLimit")] int? InputTokenLimit,
        [property: JsonPropertyName("supportedGenerationMethods")] List<string>? SupportedGenerationMethods);
}

public sealed class GeminiDeveloperApiException : Exception
{
    public GeminiDeveloperApiException(HttpStatusCode statusCode)
        : base(CreateSafeMessage(statusCode)) => StatusCode = statusCode;

    public HttpStatusCode StatusCode { get; }

    private static string CreateSafeMessage(HttpStatusCode statusCode) => statusCode switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
            "Gemini rejected the API key or the key does not have permission to list models.",
        HttpStatusCode.TooManyRequests =>
            "Gemini model discovery is rate limited. Check the project's active limits in Google AI Studio.",
        _ => $"Gemini model discovery failed with HTTP {(int)statusCode}."
    };
}
