using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace AIOrchestrator.Infrastructure.Providers;

/// <summary>
/// Read-only DeepSeek Developer API diagnostics. This client exposes only model
/// discovery and balance inspection; it has no inference or credit-management methods.
/// </summary>
public sealed class DeepSeekApiDiagnosticsClient : IDisposable
{
    private const int MaximumCatalogCharacters = 1_000_000;
    private const int MaximumModelCount = 1_000;
    private const int MaximumBalanceCurrencies = 10;
    private readonly Func<CancellationToken, Task<string?>> _apiKeyProvider;
    private readonly HttpClient _httpClient;

    public DeepSeekApiDiagnosticsClient(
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
            BaseAddress = new Uri("https://api.deepseek.com/"),
            Timeout = TimeSpan.FromSeconds(30)
        };
    }

    public async Task<IReadOnlyList<DeepSeekApiModel>> GetModelsAsync(
        CancellationToken cancellationToken)
    {
        using var response = await SendGetAsync("models", cancellationToken).ConfigureAwait(false);
        var body = await ReadBoundedContentAsync(response.Content, cancellationToken).ConfigureAwait(false);
        using var document = ParseJson(body, "model catalog");

        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("DeepSeek returned an invalid model catalog.");

        if (data.GetArrayLength() > MaximumModelCount)
            throw new InvalidDataException("DeepSeek returned more models than the supported catalog limit.");

        var models = new List<DeepSeekApiModel>(data.GetArrayLength());
        var modelIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("id", out var idElement) ||
                idElement.ValueKind != JsonValueKind.String ||
                !item.TryGetProperty("owned_by", out var ownerElement) ||
                ownerElement.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("DeepSeek returned an invalid model catalog entry.");

            var modelId = ReadRequiredString(idElement, "model id", 256);
            var ownedBy = ReadRequiredString(ownerElement, "model owner", 128);
            if (!modelIds.Add(modelId))
                continue;

            models.Add(new DeepSeekApiModel(
                modelId,
                ReadOptionalString(item, "name", 256),
                ownedBy,
                ReadOptionalPositiveInt32(item, "context_window"),
                ReadOptionalPositiveInt32(item, "max_output_tokens"),
                ReadOptionalStringArray(item, "input_modalities", 8, 32),
                ReadOptionalStringArray(item, "output_modalities", 8, 32)));
        }

        return models
            .OrderBy(model => model.ModelId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<DeepSeekApiBalance> GetBalanceAsync(CancellationToken cancellationToken)
    {
        using var response = await SendGetAsync("user/balance", cancellationToken).ConfigureAwait(false);
        var body = await ReadBoundedContentAsync(response.Content, cancellationToken).ConfigureAwait(false);
        using var document = ParseJson(body, "balance");

        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("is_available", out var isAvailableElement) ||
            (isAvailableElement.ValueKind != JsonValueKind.True &&
             isAvailableElement.ValueKind != JsonValueKind.False) ||
            !document.RootElement.TryGetProperty("balance_infos", out var balancesElement) ||
            balancesElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("DeepSeek returned an invalid balance response.");

        if (balancesElement.GetArrayLength() > MaximumBalanceCurrencies)
            throw new InvalidDataException("DeepSeek returned too many currency balances.");

        var balances = new List<DeepSeekApiBalanceInfo>(balancesElement.GetArrayLength());
        var currencies = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in balancesElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("DeepSeek returned an invalid currency balance.");

            var currency = ReadRequiredPropertyString(item, "currency", 3);
            if (currency is not ("USD" or "CNY"))
                throw new InvalidDataException("DeepSeek returned an unsupported balance currency.");
            if (!currencies.Add(currency))
                throw new InvalidDataException("DeepSeek returned a duplicate currency balance.");

            balances.Add(new DeepSeekApiBalanceInfo(
                currency,
                ReadRequiredNonNegativeDecimal(item, "total_balance"),
                ReadRequiredNonNegativeDecimal(item, "granted_balance"),
                ReadRequiredNonNegativeDecimal(item, "topped_up_balance")));
        }

        return new DeepSeekApiBalance(isAvailableElement.GetBoolean(), balances);
    }

    private async Task<HttpResponseMessage> SendGetAsync(
        string relativePath,
        CancellationToken cancellationToken)
    {
        var apiKey = await _apiKeyProvider(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(apiKey) ||
            apiKey.Length > 2_048 ||
            apiKey.Any(char.IsControl))
            throw new InvalidOperationException("The saved DeepSeek API key is unavailable or invalid.");

        using var request = new HttpRequestMessage(HttpMethod.Get, relativePath);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        var response = await _httpClient.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var statusCode = response.StatusCode;
            response.Dispose();
            throw new DeepSeekApiException(statusCode);
        }

        return response;
    }

    private static JsonDocument ParseJson(string body, string description)
    {
        try
        {
            return JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 32 });
        }
        catch (JsonException)
        {
            throw new InvalidDataException($"DeepSeek returned invalid {description} JSON.");
        }
    }

    private static string ReadRequiredPropertyString(JsonElement element, string propertyName, int maximumLength)
    {
        if (!element.TryGetProperty(propertyName, out var value) ||
            value.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"DeepSeek returned an invalid {propertyName} value.");

        return ReadRequiredString(value, propertyName, maximumLength);
    }

    private static string ReadRequiredString(JsonElement value, string description, int maximumLength)
    {
        var result = value.GetString();
        if (string.IsNullOrWhiteSpace(result) ||
            result.Length > maximumLength ||
            result.Any(char.IsControl))
            throw new InvalidDataException($"DeepSeek returned an invalid {description}.");

        return result;
    }

    private static string? ReadOptionalString(JsonElement element, string propertyName, int maximumLength)
    {
        if (!element.TryGetProperty(propertyName, out var value) ||
            value.ValueKind == JsonValueKind.Null)
            return null;

        if (value.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"DeepSeek returned an invalid {propertyName} value.");

        var result = value.GetString();
        if (result is not null &&
            (result.Length > maximumLength || result.Any(char.IsControl)))
            throw new InvalidDataException($"DeepSeek returned an invalid {propertyName} value.");

        return result;
    }

    private static int? ReadOptionalPositiveInt32(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value) ||
            value.ValueKind == JsonValueKind.Null)
            return null;

        if (value.ValueKind != JsonValueKind.Number ||
            !value.TryGetInt32(out var result) ||
            result <= 0)
            throw new InvalidDataException($"DeepSeek returned an invalid {propertyName} value.");

        return result;
    }

    private static IReadOnlyList<string> ReadOptionalStringArray(
        JsonElement element,
        string propertyName,
        int maximumItems,
        int maximumItemLength)
    {
        if (!element.TryGetProperty(propertyName, out var value) ||
            value.ValueKind == JsonValueKind.Null)
            return [];

        if (value.ValueKind != JsonValueKind.Array ||
            value.GetArrayLength() > maximumItems)
            throw new InvalidDataException($"DeepSeek returned an invalid {propertyName} value.");

        var items = new List<string>(value.GetArrayLength());
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                throw new InvalidDataException($"DeepSeek returned an invalid {propertyName} value.");

            items.Add(ReadRequiredString(item, propertyName, maximumItemLength));
        }

        return items.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static decimal ReadRequiredNonNegativeDecimal(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value) ||
            value.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"DeepSeek returned an invalid {propertyName} value.");

        var raw = value.GetString();
        if (string.IsNullOrWhiteSpace(raw) ||
            raw.Length > 64 ||
            !decimal.TryParse(raw, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var result) ||
            result < 0)
            throw new InvalidDataException($"DeepSeek returned an invalid {propertyName} value.");

        return result;
    }

    private static async Task<string> ReadBoundedContentAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > MaximumCatalogCharacters)
            throw new InvalidDataException("DeepSeek returned an oversized API response.");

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
                throw new InvalidDataException("DeepSeek returned an oversized API response.");
            output.Append(buffer, 0, read);
        }

        return output.ToString();
    }

    public void Dispose() => _httpClient.Dispose();
}

public sealed record DeepSeekApiModel(
    string ModelId,
    string? DisplayName,
    string OwnedBy,
    int? ContextWindow,
    int? MaximumOutputTokens,
    IReadOnlyList<string> InputModalities,
    IReadOnlyList<string> OutputModalities);

public sealed record DeepSeekApiBalance(
    bool IsAvailable,
    IReadOnlyList<DeepSeekApiBalanceInfo> Balances);

public sealed record DeepSeekApiBalanceInfo(
    string Currency,
    decimal TotalBalance,
    decimal GrantedBalance,
    decimal ToppedUpBalance);

public sealed class DeepSeekApiException : Exception
{
    public DeepSeekApiException(HttpStatusCode statusCode)
        : base($"DeepSeek API request failed with HTTP {(int)statusCode}.")
    {
        StatusCode = statusCode;
    }

    public HttpStatusCode StatusCode { get; }
}
