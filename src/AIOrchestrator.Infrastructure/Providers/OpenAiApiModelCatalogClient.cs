using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace AIOrchestrator.Infrastructure.Providers;

/// <summary>
/// Read-only OpenAI API model catalog client. This class deliberately exposes no
/// inference method and is not registered as an IAiProvider.
/// </summary>
public sealed class OpenAiApiModelCatalogClient : IDisposable
{
    private const int MaximumCatalogCharacters = 1_000_000;
    private const int MaximumModelCount = 1_000;
    private readonly Func<CancellationToken, Task<string?>> _apiKeyProvider;
    private readonly HttpClient _httpClient;

    public OpenAiApiModelCatalogClient(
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
            Timeout = TimeSpan.FromSeconds(30)
        };
    }

    public async Task<IReadOnlyList<OpenAiApiModel>> GetModelsAsync(
        CancellationToken cancellationToken)
    {
        var apiKey = await _apiKeyProvider(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(apiKey) ||
            apiKey.Length > 2_048 ||
            apiKey.Any(char.IsControl))
            throw new InvalidOperationException("The saved OpenAI API key is unavailable or invalid.");

        using var request = new HttpRequestMessage(HttpMethod.Get, "v1/models");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using var response = await _httpClient.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new OpenAiApiException(response.StatusCode);

        var body = await ReadBoundedContentAsync(response.Content, cancellationToken).ConfigureAwait(false);
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
        }
        catch (JsonException)
        {
            throw new InvalidDataException("OpenAI returned an invalid model catalog.");
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("data", out var data) ||
                data.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("OpenAI returned an invalid model catalog.");

            if (data.GetArrayLength() > MaximumModelCount)
                throw new InvalidDataException("The OpenAI model catalog exceeded the supported entry limit.");

            var models = new List<OpenAiApiModel>(data.GetArrayLength());
            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("id", out var idElement) ||
                    idElement.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("OpenAI returned an invalid model catalog entry.");

                var modelId = idElement.GetString();
                if (string.IsNullOrWhiteSpace(modelId) ||
                    modelId.Length > 256 ||
                    modelId.Any(char.IsControl))
                    throw new InvalidDataException("OpenAI returned an invalid model identifier.");

                long? created = null;
                if (item.TryGetProperty("created", out var createdElement) &&
                    createdElement.ValueKind == JsonValueKind.Number &&
                    createdElement.TryGetInt64(out var createdValue))
                    created = createdValue;

                var ownedBy = ReadOptionalString(item, "owned_by");
                var shutdownDate = ReadOptionalString(item, "shutdown_date");
                models.Add(new OpenAiApiModel(modelId, created, ownedBy, shutdownDate));
            }

            return models
                .DistinctBy(model => model.ModelId, StringComparer.Ordinal)
                .OrderBy(model => model.ModelId, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }

    private static string? ReadOptionalString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var value) &&
            value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
    }

    private static async Task<string> ReadBoundedContentAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > MaximumCatalogCharacters)
            throw new InvalidDataException("OpenAI returned an oversized model catalog.");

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
                throw new InvalidDataException("OpenAI returned an oversized model catalog.");
            output.Append(buffer, 0, read);
        }

        return output.ToString();
    }

    public void Dispose() => _httpClient.Dispose();
}

public sealed record OpenAiApiModel(
    string ModelId,
    long? CreatedAtUnixSeconds,
    string? OwnedBy,
    string? ShutdownDate);

public sealed class OpenAiApiException : Exception
{
    public OpenAiApiException(HttpStatusCode statusCode)
        : base($"OpenAI model catalog request failed with HTTP {(int)statusCode}.")
    {
        StatusCode = statusCode;
    }

    public HttpStatusCode StatusCode { get; }
}
