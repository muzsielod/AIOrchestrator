using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AIOrchestrator.Core.Providers;

namespace AIOrchestrator.Infrastructure.Providers;

/// <summary>
/// Executes one bounded OpenAI Responses API text request. Callers must consume an exact,
/// one-use approval before reaching this client. It never retries or invokes tools.
/// </summary>
public sealed class OpenAiApiInferenceClient : IDisposable
{
    private const int MaximumResponseCharacters = 1_000_000;
    private const int MaximumOutputCharacters = 256 * 1024;
    private const int MaximumPromptCharacters = 64 * 1024;
    private const int MaximumApiKeyCharacters = 2_048;
    private readonly Func<CancellationToken, Task<string?>> _apiKeyProvider;
    private readonly HttpClient _httpClient;

    public OpenAiApiInferenceClient(
        Func<CancellationToken, Task<string?>> apiKeyProvider,
        HttpMessageHandler? handler = null)
    {
        _apiKeyProvider = apiKeyProvider ?? throw new ArgumentNullException(nameof(apiKeyProvider));
        var transport = handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(15)
        };
        _httpClient = new HttpClient(transport, disposeHandler: true)
        {
            BaseAddress = new Uri("https://api.openai.com/"),
            Timeout = TimeSpan.FromMinutes(2)
        };
    }

    /// <summary>
    /// Sends exactly one POST /v1/responses call with no tools and store=false.
    /// A transport failure is treated as ambiguous; callers must not retry it.
    /// </summary>
    public async Task<string> GenerateTextOnceAsync(
        ProviderRequest request,
        CancellationToken cancellationToken)
    {
        ValidateRequest(request);
        var apiKey = await _apiKeyProvider(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(apiKey) ||
            apiKey.Length > MaximumApiKeyCharacters ||
            apiKey.Any(char.IsControl))
            throw new UnauthorizedAccessException("The saved OpenAI API key is unavailable or invalid.");

        var payload = new
        {
            model = request.ModelId,
            instructions = string.IsNullOrWhiteSpace(request.SystemPrompt) ? null : request.SystemPrompt,
            input = request.UserPrompt,
            max_output_tokens = request.MaxOutputTokens,
            store = false,
            tools = Array.Empty<object>(),
            text = request.JsonMode
                ? new { format = new { type = "json_object" } }
                : null
        };

        using var message = new HttpRequestMessage(HttpMethod.Post, "v1/responses");
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        message.Content = new StringContent(
            JsonSerializer.Serialize(payload, new JsonSerializerOptions
            {
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
            }),
            Encoding.UTF8,
            "application/json");

        using var response = await _httpClient.SendAsync(
            message, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new OpenAiApiInferenceException(response.StatusCode);

        var body = await ReadBoundedContentAsync(response.Content, cancellationToken).ConfigureAwait(false);
        using var document = ParseResponse(body);
        var output = ExtractOutputText(document.RootElement);
        if (string.IsNullOrWhiteSpace(output))
            throw new InvalidDataException("OpenAI returned no text output for the approved request.");
        if (output.Length > MaximumOutputCharacters)
            throw new InvalidDataException("OpenAI output exceeded the configured response limit.");

        cancellationToken.ThrowIfCancellationRequested();
        return output;
    }

    private static void ValidateRequest(ProviderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ModelId) ||
            request.ModelId.Length > 256 ||
            request.ModelId.Any(char.IsControl))
            throw new ArgumentException("A valid OpenAI model identifier is required.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.UserPrompt) ||
            request.UserPrompt.Length > MaximumPromptCharacters ||
            (request.SystemPrompt?.Length ?? 0) > MaximumPromptCharacters)
            throw new ArgumentException("OpenAI prompts must contain 1 to 65,536 characters.", nameof(request));
        if (request.AttachmentIds is null || request.AttachmentIds.Count != 0)
            throw new NotSupportedException("OpenAI text generation does not accept attachment identifiers in this milestone.");
        if (request.MaxOutputTokens is not int maximumOutputTokens ||
            maximumOutputTokens is < 1 or > 8192)
            throw new ArgumentOutOfRangeException(nameof(request),
                "Maximum output tokens must be explicitly bounded between 1 and 8192.");
    }

    private static JsonDocument ParseResponse(string body)
    {
        try
        {
            return JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 32 });
        }
        catch (JsonException)
        {
            throw new InvalidDataException("OpenAI returned an invalid Responses API payload.");
        }
    }

    private static string ExtractOutputText(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("output", out var output) ||
            output.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("OpenAI returned an invalid Responses API output.");

        var text = new StringBuilder();
        foreach (var item in output.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !HasStringValue(item, "type", "message") ||
                !HasStringValue(item, "role", "assistant") ||
                !item.TryGetProperty("content", out var content) ||
                content.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind != JsonValueKind.Object ||
                    !HasStringValue(part, "type", "output_text") ||
                    !part.TryGetProperty("text", out var value) ||
                    value.ValueKind != JsonValueKind.String)
                    continue;

                var chunk = value.GetString();
                if (string.IsNullOrEmpty(chunk))
                    continue;
                if (text.Length > MaximumOutputCharacters - chunk.Length)
                    throw new InvalidDataException("OpenAI output exceeded the configured response limit.");
                text.Append(chunk);
            }
        }

        return text.ToString();
    }

    private static bool HasStringValue(JsonElement element, string propertyName, string expected) =>
        element.TryGetProperty(propertyName, out var value) &&
        value.ValueKind == JsonValueKind.String &&
        string.Equals(value.GetString(), expected, StringComparison.Ordinal);

    private static async Task<string> ReadBoundedContentAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > MaximumResponseCharacters)
            throw new InvalidDataException("OpenAI returned an oversized Responses API payload.");

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(
            stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true,
            bufferSize: 8_192, leaveOpen: false);
        var result = new StringBuilder();
        var buffer = new char[8_192];
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
                break;
            if (result.Length > MaximumResponseCharacters - read)
                throw new InvalidDataException("OpenAI returned an oversized Responses API payload.");
            result.Append(buffer, 0, read);
        }
        return result.ToString();
    }

    public void Dispose() => _httpClient.Dispose();
}

public sealed class OpenAiApiInferenceException : Exception
{
    public OpenAiApiInferenceException(HttpStatusCode statusCode)
        : base($"OpenAI Responses API request failed with HTTP {(int)statusCode}.")
    {
        StatusCode = statusCode;
    }

    public HttpStatusCode StatusCode { get; }
}
