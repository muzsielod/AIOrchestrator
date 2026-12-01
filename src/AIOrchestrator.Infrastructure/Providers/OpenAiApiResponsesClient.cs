using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AIOrchestrator.Core.Providers;

namespace AIOrchestrator.Infrastructure.Providers;

/// <summary>
/// Sends one explicitly approved OpenAI Responses API text request. This client has no retry,
/// streaming, tools, file uploads, background mode, or server-side response storage.
/// </summary>
public sealed class OpenAiApiResponsesClient : IDisposable
{
    private const int MaximumPromptCharacters = 64 * 1024;
    private const int MaximumResponseCharacters = 1_000_000;
    private const int MaximumOutputCharacters = 256 * 1024;
    private readonly Func<CancellationToken, Task<string?>> _apiKeyProvider;
    private readonly HttpClient _httpClient;

    public OpenAiApiResponsesClient(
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
    /// Makes exactly one non-streaming Responses API request. A transport or provider failure is
    /// treated as ambiguous; callers must not automatically retry or fail over.
    /// </summary>
    public async Task<string> GenerateTextOnceAsync(
        ProviderRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ModelId) ||
            request.ModelId.Length > 256 ||
            request.ModelId.Any(char.IsControl))
            throw new ArgumentException("Select a valid OpenAI model ID.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.UserPrompt) ||
            request.UserPrompt.Length > MaximumPromptCharacters ||
            (request.SystemPrompt?.Length ?? 0) > MaximumPromptCharacters)
            throw new ArgumentException("OpenAI prompts must contain 1 to 65,536 characters.", nameof(request));
        if (request.AttachmentIds is null || request.AttachmentIds.Count != 0)
            throw new NotSupportedException("OpenAI approved text generation does not accept attachment identifiers.");
        if (request.MaxOutputTokens is not int maximumOutputTokens ||
            maximumOutputTokens is < 1 or > 8192)
            throw new ArgumentOutOfRangeException(nameof(request),
                "Maximum output tokens must be explicitly bounded between 1 and 8192.");

        var apiKey = await GetApiKeyAsync(cancellationToken).ConfigureAwait(false);
        var body = new Dictionary<string, object?>
        {
            ["model"] = request.ModelId,
            ["input"] = request.UserPrompt,
            ["max_output_tokens"] = maximumOutputTokens,
            ["store"] = false
        };
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
            body["instructions"] = request.SystemPrompt;
        if (request.JsonMode)
            body["text"] = new { format = new { type = "json_object" } };

        using var message = new HttpRequestMessage(HttpMethod.Post, "v1/responses");
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        message.Content = new StringContent(
            JsonSerializer.Serialize(body),
            Encoding.UTF8,
            "application/json");

        // Deliberately no retry: the request may have been accepted and billed even if the
        // response is lost. No request body or response body is logged or persisted.
        using var response = await _httpClient.SendAsync(
            message, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new OpenAiApiInferenceException(response.StatusCode);

        var responseBody = await ReadBoundedContentAsync(
            response.Content, cancellationToken).ConfigureAwait(false);
        return ParseOutputText(responseBody);
    }

    private static string ParseOutputText(string responseBody)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(responseBody, new JsonDocumentOptions { MaxDepth = 32 });
        }
        catch (JsonException)
        {
            throw new InvalidDataException("OpenAI returned an invalid Responses API payload.");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("OpenAI returned an invalid Responses API payload.");
            if (root.TryGetProperty("status", out var status) &&
                status.ValueKind == JsonValueKind.String &&
                !string.Equals(status.GetString(), "completed", StringComparison.Ordinal))
                throw new InvalidDataException("OpenAI did not complete the approved response.");

            if (!root.TryGetProperty("output", out var output) ||
                output.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("OpenAI returned no response output.");

            var text = new StringBuilder();
            foreach (var item in output.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("type", out var itemType) ||
                    itemType.ValueKind != JsonValueKind.String ||
                    !string.Equals(itemType.GetString(), "message", StringComparison.Ordinal) ||
                    !item.TryGetProperty("content", out var content) ||
                    content.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var part in content.EnumerateArray())
                {
                    if (part.ValueKind != JsonValueKind.Object ||
                        !part.TryGetProperty("type", out var partType) ||
                        partType.ValueKind != JsonValueKind.String ||
                        !string.Equals(partType.GetString(), "output_text", StringComparison.Ordinal) ||
                        !part.TryGetProperty("text", out var textElement) ||
                        textElement.ValueKind != JsonValueKind.String)
                        continue;

                    var chunk = textElement.GetString();
                    if (string.IsNullOrEmpty(chunk))
                        continue;
                    if (text.Length > MaximumOutputCharacters - chunk.Length)
                        throw new InvalidDataException("OpenAI output exceeded the configured response limit.");
                    text.Append(chunk);
                }
            }

            if (text.Length == 0)
                throw new InvalidDataException("OpenAI returned no text output for the approved request.");
            return text.ToString();
        }
    }

    private static async Task<string> ReadBoundedContentAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > MaximumResponseCharacters)
            throw new InvalidDataException("OpenAI returned an oversized generation response.");

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(
            stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true,
            bufferSize: 8_192, leaveOpen: false);
        var output = new StringBuilder();
        var buffer = new char[8_192];

        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
                break;
            if (output.Length > MaximumResponseCharacters - read)
                throw new InvalidDataException("OpenAI returned an oversized generation response.");
            output.Append(buffer, 0, read);
        }

        return output.ToString();
    }

    private async Task<string> GetApiKeyAsync(CancellationToken cancellationToken)
    {
        var apiKey = await _apiKeyProvider(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(apiKey) ||
            apiKey.Length > 2_048 ||
            apiKey.Any(char.IsControl))
            throw new InvalidOperationException("The saved OpenAI API key is unavailable or invalid.");
        return apiKey;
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
