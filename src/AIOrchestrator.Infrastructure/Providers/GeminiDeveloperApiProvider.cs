using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AIOrchestrator.Core.Providers;

namespace AIOrchestrator.Infrastructure.Providers;

/// <summary>
/// Gemini Developer API adapter. Model discovery is read-only. Text generation is available
/// to the application layer, which must gate every request with a one-use explicit approval.
/// All discovered models remain Unknown cost.
/// </summary>
public sealed class GeminiDeveloperApiProvider : IAiProvider, IDisposable
{
    private const string ApiKeyHeader = "x-goog-api-key";
    private const int MaximumCatalogResponseCharacters = 1_000_000;
    private const int MaximumGenerationResponseCharacters = 1_000_000;
    private const int MaximumPromptCharacters = 64 * 1024;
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
            Timeout = TimeSpan.FromMinutes(2)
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
        var apiKey = await GetApiKeyAsync(cancellationToken).ConfigureAwait(false);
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
            .Where(model => IsValidModelResourceName(model.Name) &&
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

    /// <summary>
    /// Performs exactly one non-streaming generateContent request. There are deliberately no
    /// retries: a transport failure can be ambiguous, and repeating it could create another charge.
    /// Callers must obtain and consume a one-use approval before reaching this method.
    /// </summary>
    public async IAsyncEnumerable<string> StreamAsync(
        ProviderRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!IsValidModelResourceName(request.ModelId))
            throw new ArgumentException("The Gemini model resource name is invalid.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.UserPrompt) ||
            request.UserPrompt.Length > MaximumPromptCharacters ||
            request.SystemPrompt.Length > MaximumPromptCharacters)
            throw new ArgumentException("The Gemini prompt is empty or exceeds the supported size.", nameof(request));
        if (request.AttachmentIds.Count != 0)
            throw new NotSupportedException("Gemini text generation does not accept attachment identifiers in this milestone.");
        if (request.MaxOutputTokens is not int maximumOutputTokens ||
            maximumOutputTokens is < 1 or > 8192)
            throw new ArgumentOutOfRangeException(nameof(request), "Maximum output tokens must be explicitly bounded between 1 and 8192.");

        var apiKey = await GetApiKeyAsync(cancellationToken).ConfigureAwait(false);
        var body = new
        {
            systemInstruction = string.IsNullOrWhiteSpace(request.SystemPrompt)
                ? null
                : new { parts = new[] { new { text = request.SystemPrompt } } },
            contents = new[]
            {
                new
                {
                    role = "user",
                    parts = new[] { new { text = request.UserPrompt } }
                }
            },
            generationConfig = new
            {
                maxOutputTokens = request.MaxOutputTokens,
                responseMimeType = request.JsonMode ? "application/json" : null
            }
        };

        using var message = new HttpRequestMessage(
            HttpMethod.Post, $"v1beta/{request.ModelId}:generateContent");
        message.Headers.TryAddWithoutValidation(ApiKeyHeader, apiKey);
        message.Content = new StringContent(
            JsonSerializer.Serialize(body, new JsonSerializerOptions
            {
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
            }),
            Encoding.UTF8,
            "application/json");

        using var response = await _httpClient.SendAsync(
            message, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new GeminiDeveloperApiException(response.StatusCode);

        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (responseBody.Length > MaximumGenerationResponseCharacters)
            throw new InvalidDataException("Gemini returned an oversized generation response.");

        string? text;
        try
        {
            using var document = JsonDocument.Parse(responseBody, new JsonDocumentOptions { MaxDepth = 32 });
            if (!document.RootElement.TryGetProperty("candidates", out var candidates) ||
                candidates.ValueKind != JsonValueKind.Array || candidates.GetArrayLength() == 0)
                throw new InvalidDataException("Gemini returned no generation candidate.");

            var output = new StringBuilder();
            foreach (var candidate in candidates.EnumerateArray().Take(1))
            {
                if (!candidate.TryGetProperty("content", out var content) ||
                    !content.TryGetProperty("parts", out var parts) ||
                    parts.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var part in parts.EnumerateArray())
                {
                    if (part.TryGetProperty("text", out var textPart) &&
                        textPart.ValueKind == JsonValueKind.String)
                    {
                        var chunk = textPart.GetString();
                        if (!string.IsNullOrEmpty(chunk))
                            output.Append(chunk);
                    }
                }
            }

            text = output.ToString();
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Gemini returned an invalid generation response.");
        }

        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidDataException("Gemini returned no text output for the approved request.");

        cancellationToken.ThrowIfCancellationRequested();
        yield return text;
    }

    public void Dispose() => _httpClient.Dispose();

    private async Task<string> GetApiKeyAsync(CancellationToken cancellationToken)
    {
        var apiKey = await _apiKeyProvider(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new UnauthorizedAccessException("No Gemini API key is available from the OS-backed secret store.");
        return apiKey;
    }

    private static bool IsValidModelResourceName(string? name) =>
        !string.IsNullOrWhiteSpace(name) &&
        name.StartsWith("models/", StringComparison.Ordinal) &&
        name.Length is > 7 and <= 256 &&
        name.Skip(7).All(character =>
            character is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '.' or '_' or '-');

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
            "Gemini rejected the API key or the key does not have permission for this operation.",
        HttpStatusCode.TooManyRequests =>
            "Gemini API request is rate limited. Check the project's active limits in Google AI Studio.",
        _ => $"Gemini API request failed with HTTP {(int)statusCode}."
    };
}
