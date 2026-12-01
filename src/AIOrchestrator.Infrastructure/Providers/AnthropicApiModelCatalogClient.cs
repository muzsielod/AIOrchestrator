using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace AIOrchestrator.Infrastructure.Providers;

public sealed class AnthropicApiModelCatalogClient : IDisposable
{
    private const string ApiVersion = "2026-10-21";
    private const int PageSize = 1_000;
    private const int MaximumPages = 5;
    private const int MaximumCatalogCharacters = 1_000_000;
    private readonly Func<CancellationToken, Task<string?>> _apiKeyProvider;
    private readonly HttpClient _httpClient;

    public AnthropicApiModelCatalogClient(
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
            BaseAddress = new Uri("https://api.anthropic.com/"),
            Timeout = TimeSpan.FromSeconds(30)
        };
    }

    public async Task<IReadOnlyList<AnthropicApiModel>> GetModelsAsync(
        CancellationToken cancellationToken)
    {
        var apiKey = await _apiKeyProvider(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(apiKey) ||
            apiKey.Length > 2_048 ||
            apiKey.Any(char.IsControl))
            throw new InvalidOperationException("The saved Anthropic API key is unavailable or invalid.");

        var models = new List<AnthropicApiModel>();
        var modelIds = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? afterId = null;

        for (var page = 0; page < MaximumPages; page++)
        {
            var relativeUri = $"v1/models?limit={PageSize}";
            if (afterId is not null)
                relativeUri += $"&after_id={Uri.EscapeDataString(afterId)}";

            using var request = new HttpRequestMessage(HttpMethod.Get, relativeUri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            if (!request.Headers.TryAddWithoutValidation("anthropic-version", ApiVersion))
                throw new InvalidOperationException("Could not set the required Anthropic API version header.");

            using var response = await _httpClient.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new AnthropicApiException(response.StatusCode);

            var body = await ReadBoundedContentAsync(response.Content, cancellationToken).ConfigureAwait(false);
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 32 });
            }
            catch (JsonException)
            {
                throw new InvalidDataException("Anthropic returned an invalid model catalog.");
            }

            using (document)
            {
                if (document.RootElement.ValueKind != JsonValueKind.Object ||
                    !document.RootElement.TryGetProperty("data", out var data) ||
                    data.ValueKind != JsonValueKind.Array ||
                    !document.RootElement.TryGetProperty("has_more", out var hasMoreElement) ||
                    (hasMoreElement.ValueKind != JsonValueKind.True &&
                     hasMoreElement.ValueKind != JsonValueKind.False))
                    throw new InvalidDataException("Anthropic returned an invalid model catalog.");

                if (data.GetArrayLength() > PageSize)
                    throw new InvalidDataException("Anthropic returned more models than the requested page limit.");

                foreach (var item in data.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object ||
                        !item.TryGetProperty("id", out var idElement) ||
                        idElement.ValueKind != JsonValueKind.String)
                        throw new InvalidDataException("Anthropic returned an invalid model catalog entry.");

                    var modelId = idElement.GetString();
                    if (string.IsNullOrWhiteSpace(modelId) ||
                        modelId.Length > 256 ||
                        modelId.Any(char.IsControl))
                        throw new InvalidDataException("Anthropic returned an invalid model identifier.");

                    if (!modelIds.Add(modelId))
                        continue;

                    models.Add(new AnthropicApiModel(
                        modelId,
                        ReadOptionalString(item, "display_name", 256),
                        ReadOptionalString(item, "created_at", 80),
                        ReadOptionalString(item, "lifecycle", 32),
                        ReadOptionalString(item, "retires_at", 80)));

                    if (models.Count > PageSize * MaximumPages)
                        throw new InvalidDataException("The Anthropic model catalog exceeded the supported entry limit.");
                }

                if (!hasMoreElement.GetBoolean())
                    return models;

                if (!document.RootElement.TryGetProperty("last_id", out var lastIdElement) ||
                    lastIdElement.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("Anthropic indicated more model pages but omitted its pagination cursor.");

                var nextCursor = lastIdElement.GetString();
                if (string.IsNullOrWhiteSpace(nextCursor) ||
                    nextCursor.Length > 256 ||
                    !cursors.Add(nextCursor))
                    throw new InvalidDataException("Anthropic returned an invalid or repeated model pagination cursor.");

                if (data.GetArrayLength() == 0)
                    throw new InvalidDataException("Anthropic returned an empty page while indicating more models.");

                afterId = nextCursor;
            }
        }

        throw new InvalidDataException(
            $"Anthropic model discovery exceeded the safety limit of {MaximumPages} pages.");
    }

    private static string? ReadOptionalString(JsonElement element, string propertyName, int maximumLength)
    {
        if (!element.TryGetProperty(propertyName, out var value) ||
            value.ValueKind == JsonValueKind.Null)
            return null;

        if (value.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"Anthropic returned an invalid {propertyName} value.");

        var result = value.GetString();
        if (result is not null &&
            (result.Length > maximumLength || result.Any(char.IsControl)))
            throw new InvalidDataException($"Anthropic returned an invalid {propertyName} value.");

        return result;
    }

    private static async Task<string> ReadBoundedContentAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > MaximumCatalogCharacters)
            throw new InvalidDataException("Anthropic returned an oversized model catalog page.");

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
            if (output.Length > MaximumCatalogCharacters - read)
                throw new InvalidDataException("Anthropic returned an oversized model catalog page.");
            output.Append(buffer, 0, read);
        }

        return output.ToString();
    }

    public void Dispose() => _httpClient.Dispose();
}

public sealed record AnthropicApiModel(
    string ModelId,
    string? DisplayName,
    string? CreatedAt,
    string? Lifecycle,
    string? RetiresAt);

public sealed class AnthropicApiException : Exception
{
    public AnthropicApiException(HttpStatusCode statusCode)
        : base($"Anthropic model catalog request failed with HTTP {(int)statusCode}.")
    {
        StatusCode = statusCode;
    }

    public HttpStatusCode StatusCode { get; }
}
