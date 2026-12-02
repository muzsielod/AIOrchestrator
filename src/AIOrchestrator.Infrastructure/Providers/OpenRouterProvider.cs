using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Providers;

namespace AIOrchestrator.Infrastructure.Providers;

public sealed record OpenRouterKeyUsage(
    bool IsFreeTier,
    int UsedFreeModelRequests,
    int FreeModelRequestLimit,
    int RemainingFreeModelRequests);

public sealed record OpenRouterCredentialInspection(
    OpenRouterKeyUsage KeyUsage,
    IReadOnlyList<ModelDescriptor> Models);

/// <summary>
/// OpenRouter adapter limited to explicitly suffixed :free text models and upstream endpoints
/// whose complete published price map is zero. It never uses the dynamic openrouter/free alias.
/// </summary>
public sealed class OpenRouterProvider :
    IAiProvider,
    IAccountBoundAiProvider,
    IProviderQuotaEvidenceSource,
    IDisposable
{
    public const string ProviderIdValue = "openrouter";
    public const string KeyDocumentationUri =
        "https://openrouter.ai/docs/api/api-reference/api-keys/get-current-api-key";
    public const string ModelDocumentationUri =
        "https://openrouter.ai/docs/api/api-reference/models/list-all-models-and-their-properties";
    public const string EndpointDocumentationUri =
        "https://openrouter.ai/docs/api/api-reference/endpoints/list-all-endpoints-for-a-model";

    private const int MaximumApiKeyCharacters = 2_048;
    private const int MaximumMetadataResponseCharacters = 8 * 1024 * 1024;
    private const int MaximumPromptCharacters = 768 * 1024;
    private const int MaximumOutputCharacters = 256 * 1024;
    private const int MaximumInspectedModels = 40;

    private static readonly Regex ProviderTagPattern = new(
        "^[a-z0-9][a-z0-9_-]{0,63}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly IProviderAccountStore _accounts;
    private readonly ISecretStore _secrets;
    private readonly HttpClient _httpClient;
    private readonly TimeProvider _timeProvider;

    public OpenRouterProvider(
        IProviderAccountStore accounts,
        ISecretStore secrets,
        HttpMessageHandler? handler = null,
        TimeProvider? timeProvider = null)
    {
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _timeProvider = timeProvider ?? TimeProvider.System;
        var transport = handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(15)
        };
        _httpClient = new HttpClient(transport, disposeHandler: true)
        {
            BaseAddress = new Uri("https://openrouter.ai/api/v1/"),
            Timeout = TimeSpan.FromMinutes(2)
        };
    }

    public string ProviderId => ProviderIdValue;

    public IReadOnlyList<ProviderAuthOption> SupportedAuthentication { get; } =
    [
        new ProviderAuthOption(
            ProviderAuthKind.ApiKey,
            "OpenRouter API key",
            true,
            "https://openrouter.ai/docs/api/reference/authentication")
    ];

    /// <summary>
    /// Validates a newly entered key with read-only key, model and per-model-endpoint requests.
    /// No inference request is made by this method.
    /// </summary>
    public async Task<OpenRouterCredentialInspection> InspectApiKeyAsync(
        string apiKey,
        CancellationToken cancellationToken)
    {
        ValidateApiKey(apiKey);
        var usage = await ReadKeyUsageAsync(apiKey, cancellationToken).ConfigureAwait(false);
        var models = await ReadFreeTextModelsAsync(apiKey, cancellationToken).ConfigureAwait(false);
        return new OpenRouterCredentialInspection(usage, models);
    }

    public async Task<OpenRouterCredentialInspection> InspectConnectedAccountAsync(
        ProviderAccount account,
        CancellationToken cancellationToken)
    {
        var current = await RequireCurrentAccountAsync(account, cancellationToken).ConfigureAwait(false);
        var key = await ReadCredentialAsync(current, cancellationToken).ConfigureAwait(false);
        return await InspectApiKeyAsync(key, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ModelDescriptor>> GetModelsAsync(
        CancellationToken cancellationToken)
    {
        var account = await GetConnectedAccountAsync(cancellationToken).ConfigureAwait(false);
        if (account is null)
            return [];

        var inspection = await InspectConnectedAccountAsync(account, cancellationToken).ConfigureAwait(false);
        return inspection.Models;
    }

    public async Task<ProviderStatus> CheckHealthAsync(CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();
        try
        {
            var account = await GetConnectedAccountAsync(cancellationToken).ConfigureAwait(false);
            if (account is null || account.ConnectionState != ProviderConnectionState.Connected)
                return new ProviderStatus(ProviderHealth.AuthenticationRequired, now, "account-not-connected");

            var key = await ReadCredentialAsync(account, cancellationToken).ConfigureAwait(false);
            var usage = await ReadKeyUsageAsync(key, cancellationToken).ConfigureAwait(false);
            if (!usage.IsFreeTier)
                return new ProviderStatus(ProviderHealth.BillingBlocked, now, "free-tier-not-verified");
            if (usage.RemainingFreeModelRequests <= 0)
                return new ProviderStatus(ProviderHealth.RateLimited, now, "free-daily-quota-exhausted");

            return new ProviderStatus(ProviderHealth.Available, now, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException exception) when (exception.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return new ProviderStatus(ProviderHealth.AuthenticationRequired, now, "credential-rejected");
        }
        catch (HttpRequestException exception) when ((int?)exception.StatusCode == 429)
        {
            return new ProviderStatus(ProviderHealth.RateLimited, now, "key-preflight-rate-limited");
        }
        catch (Exception)
        {
            return new ProviderStatus(ProviderHealth.Unavailable, now, "openrouter-preflight-unavailable");
        }
    }

    /// <summary>
    /// Refreshes the provider's account-wide free-model daily request allowance and binds
    /// that observation to the exact model requested by the router.
    /// </summary>
    public async Task<ProviderQuotaEvidence?> GetQuotaEvidenceAsync(
        ProviderAccount account,
        string modelId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (!IsEligibleFreeModelId(modelId))
            return null;

        var current = await RequireCurrentAccountAsync(account, cancellationToken).ConfigureAwait(false);
        var key = await ReadCredentialAsync(current, cancellationToken).ConfigureAwait(false);
        var usage = await ReadKeyUsageAsync(key, cancellationToken).ConfigureAwait(false);
        return CreateQuotaEvidence(current, modelId, usage);
    }

    /// <summary>
    /// Batch form used while building a candidate list. One official /key observation is
    /// shared by the exact model-bound evidence records; the last-mile gate always refreshes it.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, ProviderQuotaEvidence?>> GetQuotaEvidenceForModelsAsync(
        ProviderAccount account,
        IReadOnlyList<string> modelIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(modelIds);
        var current = await RequireCurrentAccountAsync(account, cancellationToken).ConfigureAwait(false);
        var key = await ReadCredentialAsync(current, cancellationToken).ConfigureAwait(false);
        var usage = await ReadKeyUsageAsync(key, cancellationToken).ConfigureAwait(false);
        var result = new Dictionary<string, ProviderQuotaEvidence?>(StringComparer.Ordinal);
        foreach (var modelId in modelIds.Distinct(StringComparer.Ordinal))
            result[modelId] = IsEligibleFreeModelId(modelId)
                ? CreateQuotaEvidence(current, modelId, usage)
                : null;
        return result;
    }

    /// <summary>
    /// Direct invocation without a coordinator-supplied account snapshot is prohibited.
    /// </summary>
    public async IAsyncEnumerable<string> StreamAsync(
        ProviderRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        throw new UnauthorizedAccessException(
            "OpenRouter inference requires the account-bound invocation coordinator.");
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    public async IAsyncEnumerable<string> StreamAsync(
        ProviderRequest request,
        ProviderAccount account,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(account);
        ValidateRequest(request);

        var current = await RequireCurrentAccountAsync(account, cancellationToken).ConfigureAwait(false);
        var key = await ReadCredentialAsync(current, cancellationToken).ConfigureAwait(false);
        var usage = await ReadKeyUsageAsync(key, cancellationToken).ConfigureAwait(false);
        if (!usage.IsFreeTier)
            throw new UnauthorizedAccessException(
                "OpenRouter no longer reports this key as eligible for its Free tier. No inference request was sent.");
        if (usage.RemainingFreeModelRequests <= 0)
            throw new UnauthorizedAccessException(
                "The OpenRouter free-model daily request allowance is exhausted. No inference request was sent.");

        var freeModels = await ReadFreeTextModelsAsync(key, cancellationToken).ConfigureAwait(false);
        var selectedModel = freeModels.FirstOrDefault(model =>
            string.Equals(model.ModelId, request.ModelId, StringComparison.Ordinal));
        if (selectedModel is null)
            throw new UnauthorizedAccessException(
                "The exact OpenRouter model is no longer listed as a zero-priced :free text model.");

        var providerTags = await ReadZeroPricedEndpointTagsAsync(key, request.ModelId, cancellationToken)
            .ConfigureAwait(false);
        if (providerTags.Count == 0)
            throw new UnauthorizedAccessException(
                "No upstream endpoint currently has a complete zero-priced model price map.");

        var messages = new List<object>();
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
            messages.Add(new { role = "system", content = request.SystemPrompt });
        messages.Add(new { role = "user", content = request.UserPrompt });

        var body = new Dictionary<string, object?>
        {
            ["model"] = request.ModelId,
            ["messages"] = messages,
            ["max_tokens"] = request.MaxOutputTokens,
            ["stream"] = true,
            ["provider"] = new
            {
                only = providerTags,
                allow_fallbacks = false
            }
        };
        if (request.JsonMode)
            body["response_format"] = new { type = "json_object" };

        using var message = new HttpRequestMessage(HttpMethod.Post, "chat/completions");
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        message.Content = new StringContent(
            JsonSerializer.Serialize(body),
            Encoding.UTF8,
            "application/json");

        // A 429 is a provider response that can be presented as a wait. Every other
        // response/transport failure is treated as ambiguous; there is no retry or fallback.
        using var response = await _httpClient.SendAsync(
            message, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

        if ((int)response.StatusCode == 429)
        {
            throw new ProviderInvocationException(
                ProviderId,
                ProviderDispatchState.ResponseReceived,
                ProviderInvocationFailureKind.RateLimited,
                "rate-limited",
                "OpenRouter returned a rate-limit response.",
                GetRetryAfter(response));
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new ProviderInvocationException(
                ProviderId,
                ProviderDispatchState.MayHaveBeenDispatched,
                ProviderInvocationFailureKind.Unknown,
                "http-error",
                $"OpenRouter returned HTTP {(int)response.StatusCode}.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var emittedCharacters = 0;
        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
                yield break;
            if (!line.StartsWith("data:", StringComparison.Ordinal))
                continue;

            var data = line[5..].Trim();
            if (string.Equals(data, "[DONE]", StringComparison.Ordinal))
                yield break;
            if (data.Length == 0)
                continue;

            string? chunk = null;
            try
            {
                using var document = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 32 });
                var root = document.RootElement;
                if (root.TryGetProperty("choices", out var choices) &&
                    choices.ValueKind == JsonValueKind.Array &&
                    choices.GetArrayLength() > 0)
                {
                    var first = choices[0];
                    if (first.TryGetProperty("delta", out var delta) &&
                        delta.ValueKind == JsonValueKind.Object &&
                        delta.TryGetProperty("content", out var content) &&
                        content.ValueKind == JsonValueKind.String)
                        chunk = content.GetString();
                }
            }
            catch (JsonException)
            {
                throw new InvalidDataException("OpenRouter returned an invalid streaming response chunk.");
            }

            if (string.IsNullOrEmpty(chunk))
                continue;
            if (emittedCharacters > MaximumOutputCharacters - chunk.Length)
                throw new InvalidDataException("OpenRouter output exceeded the configured response limit.");
            emittedCharacters += chunk.Length;
            yield return chunk;
        }
    }

    private async Task<ProviderAccount?> GetConnectedAccountAsync(CancellationToken cancellationToken)
    {
        var accounts = await _accounts.GetAllAsync(cancellationToken).ConfigureAwait(false);
        return accounts.FirstOrDefault(account =>
            string.Equals(account.ProviderId, ProviderId, StringComparison.Ordinal) &&
            account.AuthenticationKind == ProviderAuthKind.ApiKey);
    }

    private async Task<ProviderAccount> RequireCurrentAccountAsync(
        ProviderAccount expected,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(expected.ProviderId, ProviderId, StringComparison.Ordinal) ||
            expected.AuthenticationKind != ProviderAuthKind.ApiKey)
            throw new UnauthorizedAccessException("The selected account is not an OpenRouter API-key account.");

        var current = await _accounts.GetAsync(expected.AccountId, cancellationToken).ConfigureAwait(false);
        if (current is null ||
            current.ConnectionState != ProviderConnectionState.Connected ||
            current.AuthenticationKind != ProviderAuthKind.ApiKey ||
            !string.Equals(current.ProviderId, ProviderId, StringComparison.Ordinal) ||
            !string.Equals(current.SecretReferenceId, expected.SecretReferenceId, StringComparison.Ordinal))
            throw new UnauthorizedAccessException(
                "The OpenRouter account or credential reference changed before dispatch.");
        return current;
    }

    private async Task<string> ReadCredentialAsync(
        ProviderAccount account,
        CancellationToken cancellationToken)
    {
        var key = await _secrets.RetrieveAsync(account.SecretReferenceId, cancellationToken)
            .ConfigureAwait(false);
        ValidateApiKey(key);
        return key!;
    }

    private async Task<OpenRouterKeyUsage> ReadKeyUsageAsync(
        string apiKey,
        CancellationToken cancellationToken)
    {
        var json = await GetJsonAsync("key", apiKey, cancellationToken).ConfigureAwait(false);
        using var document = ParseJson(json, "OpenRouter returned invalid key metadata.");
        var root = document.RootElement;
        if (!root.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("is_free_tier", out var freeTier) ||
            freeTier.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            !data.TryGetProperty("free_model_daily_requests", out var daily) ||
            daily.ValueKind != JsonValueKind.Object ||
            !TryGetInt32(daily, "used", out var used) ||
            !TryGetInt32(daily, "limit", out var limit) ||
            !TryGetInt32(daily, "remaining", out var remaining) ||
            used < 0 || limit <= 0 || remaining < 0 ||
            used > limit || remaining > limit || used + remaining > limit)
            throw new InvalidDataException("OpenRouter key metadata did not contain a valid free-model daily allowance.");

        return new OpenRouterKeyUsage(freeTier.GetBoolean(), used, limit, remaining);
    }

    private async Task<IReadOnlyList<ModelDescriptor>> ReadFreeTextModelsAsync(
        string apiKey,
        CancellationToken cancellationToken)
    {
        var json = await GetJsonAsync("models", apiKey, cancellationToken).ConfigureAwait(false);
        using var document = ParseJson(json, "OpenRouter returned an invalid model catalog.");
        if (!document.RootElement.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("OpenRouter model catalog did not contain a model array.");

        var potentialModels = new List<(string Id, string Name, int? Context)>();
        foreach (var item in data.EnumerateArray())
        {
            if (potentialModels.Count >= MaximumInspectedModels)
                break;
            if (item.ValueKind != JsonValueKind.Object ||
                !TryGetString(item, "id", out var id) ||
                !IsEligibleFreeModelId(id) ||
                !TryGetString(item, "name", out var name) ||
                !HasTextModalities(item) ||
                !HasZeroPriceMap(item, requireRequestPrice: true))
                continue;

            int? context = null;
            if (item.TryGetProperty("context_length", out var contextElement) &&
                contextElement.ValueKind == JsonValueKind.Number &&
                contextElement.TryGetInt32(out var contextValue) &&
                contextValue is > 0 and <= 2_000_000)
                context = contextValue;

            potentialModels.Add((id, name, context));
        }

        var verified = new List<ModelDescriptor>();
        foreach (var model in potentialModels)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var providerTags = await ReadZeroPricedEndpointTagsAsync(apiKey, model.Id, cancellationToken)
                .ConfigureAwait(false);
            if (providerTags.Count == 0)
                continue;

            verified.Add(new ModelDescriptor(
                ProviderId,
                model.Id,
                $"OpenRouter · {model.Name} · Free",
                new ModelCapabilities(
                    TextInput: true,
                    TextOutput: true,
                    Streaming: true,
                    ImageInput: false,
                    FileInput: false,
                    ToolCalling: false,
                    ContextWindowTokens: model.Context),
                CostClass.FreeTierWithLimits));
        }

        return verified
            .OrderBy(model => model.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private async Task<IReadOnlyList<string>> ReadZeroPricedEndpointTagsAsync(
        string apiKey,
        string modelId,
        CancellationToken cancellationToken)
    {
        if (!TryBuildEndpointPath(modelId, out var path))
            return [];

        var json = await GetJsonAsync(path, apiKey, cancellationToken).ConfigureAwait(false);
        using var document = ParseJson(json, "OpenRouter returned invalid endpoint pricing metadata.");
        if (!document.RootElement.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("endpoints", out var endpoints) ||
            endpoints.ValueKind != JsonValueKind.Array)
            return [];

        var tags = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var endpoint in endpoints.EnumerateArray())
        {
            if (endpoint.ValueKind != JsonValueKind.Object ||
                !TryGetString(endpoint, "tag", out var tag) ||
                !ProviderTagPattern.IsMatch(tag) ||
                !HasMaxTokensParameter(endpoint) ||
                !endpoint.TryGetProperty("pricing", out var pricing) ||
                !IsZeroPriceMap(pricing, requireRequestPrice: true))
                continue;
            tags.Add(tag);
        }

        return tags.ToArray();
    }


    private static bool HasMaxTokensParameter(JsonElement endpoint)
    {
        if (!endpoint.TryGetProperty("supported_parameters", out var parameters) ||
            parameters.ValueKind != JsonValueKind.Array)
            return false;
        return parameters.EnumerateArray().Any(item =>
            item.ValueKind == JsonValueKind.String &&
            string.Equals(item.GetString(), "max_tokens", StringComparison.Ordinal));
    }

    private async Task<string> GetJsonAsync(
        string relativePath,
        string apiKey,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, relativePath);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using var response = await _httpClient.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"OpenRouter metadata endpoint returned HTTP {(int)response.StatusCode}.",
                null,
                response.StatusCode);
        return await ReadBoundedContentAsync(
            response.Content, MaximumMetadataResponseCharacters, cancellationToken).ConfigureAwait(false);
    }

    private static bool HasTextModalities(JsonElement model)
    {
        if (!model.TryGetProperty("architecture", out var architecture) ||
            architecture.ValueKind != JsonValueKind.Object ||
            !architecture.TryGetProperty("input_modalities", out var inputs) ||
            inputs.ValueKind != JsonValueKind.Array ||
            !architecture.TryGetProperty("output_modalities", out var outputs) ||
            outputs.ValueKind != JsonValueKind.Array)
            return false;

        if (!ContainsText(inputs) || !ContainsText(outputs) ||
            !model.TryGetProperty("supported_parameters", out var parameters) ||
            parameters.ValueKind != JsonValueKind.Array)
            return false;

        // The adapter sends one bounded max_tokens field; models that do not advertise it
        // are excluded rather than relying on provider-specific implicit defaults.
        return parameters.EnumerateArray().Any(item =>
            item.ValueKind == JsonValueKind.String &&
            string.Equals(item.GetString(), "max_tokens", StringComparison.Ordinal));
    }

    private static bool ContainsText(JsonElement modalities) =>
        modalities.EnumerateArray().Any(item =>
            item.ValueKind == JsonValueKind.String &&
            string.Equals(item.GetString(), "text", StringComparison.OrdinalIgnoreCase));

    private static bool HasZeroPriceMap(JsonElement model, bool requireRequestPrice) =>
        model.TryGetProperty("pricing", out var pricing) &&
        IsZeroPriceMap(pricing, requireRequestPrice);

    private static bool IsZeroPriceMap(JsonElement pricing, bool requireRequestPrice)
    {
        if (pricing.ValueKind != JsonValueKind.Object ||
            !TryGetZeroPrice(pricing, "prompt") ||
            !TryGetZeroPrice(pricing, "completion") ||
            requireRequestPrice && !TryGetZeroPrice(pricing, "request"))
            return false;

        // Any additional published charge component (image, audio, cache, etc.) must also be
        // present as a numeric zero. Unknown or newly introduced price fields fail closed.
        foreach (var property in pricing.EnumerateObject())
        {
            if (!TryReadDecimal(property.Value, out var price) || price != decimal.Zero)
                return false;
        }
        return true;
    }

    private static bool TryGetZeroPrice(JsonElement pricing, string propertyName) =>
        pricing.TryGetProperty(propertyName, out var value) &&
        TryReadDecimal(value, out var parsed) &&
        parsed == decimal.Zero;

    private static bool TryReadDecimal(JsonElement value, out decimal parsed)
    {
        parsed = decimal.MaxValue;
        if (value.ValueKind == JsonValueKind.Number)
            return value.TryGetDecimal(out parsed);
        if (value.ValueKind == JsonValueKind.String)
            return decimal.TryParse(
                value.GetString(),
                NumberStyles.Number,
                CultureInfo.InvariantCulture,
                out parsed);
        return false;
    }

    private static bool TryBuildEndpointPath(string modelId, out string path)
    {
        path = string.Empty;
        var separator = modelId.IndexOf('/');
        if (separator <= 0 || separator == modelId.Length - 1 ||
            modelId.IndexOf('/', separator + 1) >= 0)
            return false;

        var author = modelId[..separator];
        var slug = modelId[(separator + 1)..];
        if (author.Any(char.IsControl) || slug.Any(char.IsControl))
            return false;
        path = $"models/{Uri.EscapeDataString(author)}/{Uri.EscapeDataString(slug)}/endpoints";
        return true;
    }

    private static bool IsEligibleFreeModelId(string modelId) =>
        !string.IsNullOrWhiteSpace(modelId) &&
        modelId.Length <= 256 &&
        !modelId.Any(char.IsControl) &&
        modelId.EndsWith(":free", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(modelId, "openrouter/free", StringComparison.OrdinalIgnoreCase);

    private static bool TryGetString(JsonElement element, string property, out string value)
    {
        value = string.Empty;
        if (!element.TryGetProperty(property, out var propertyValue) ||
            propertyValue.ValueKind != JsonValueKind.String)
            return false;
        value = propertyValue.GetString() ?? string.Empty;
        return !string.IsNullOrWhiteSpace(value) && value.Length <= 512 && !value.Any(char.IsControl);
    }

    private static bool TryGetInt32(JsonElement element, string property, out int value)
    {
        value = 0;
        return element.TryGetProperty(property, out var propertyValue) &&
            propertyValue.ValueKind == JsonValueKind.Number &&
            propertyValue.TryGetInt32(out value);
    }

    private static JsonDocument ParseJson(string json, string message)
    {
        try
        {
            return JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 48 });
        }
        catch (JsonException)
        {
            throw new InvalidDataException(message);
        }
    }

    private static async Task<string> ReadBoundedContentAsync(
        HttpContent content,
        int maximumCharacters,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is long length && length > maximumCharacters)
            throw new InvalidDataException("OpenRouter returned an oversized response.");

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(
            stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 8_192);
        var output = new StringBuilder();
        var buffer = new char[8_192];
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
                break;
            if (output.Length > maximumCharacters - read)
                throw new InvalidDataException("OpenRouter returned an oversized response.");
            output.Append(buffer, 0, read);
        }
        return output.ToString();
    }

    private ProviderQuotaEvidence? CreateQuotaEvidence(
        ProviderAccount account,
        string modelId,
        OpenRouterKeyUsage usage)
    {
        if (!usage.IsFreeTier)
            return null;

        return new ProviderQuotaEvidence(
            account.AccountId,
            ProviderIdValue,
            modelId,
            usage.RemainingFreeModelRequests,
            QuotaConfidence.Verified,
            _timeProvider.GetUtcNow(),
            null,
            "https://openrouter.ai/docs/api/api-reference/api-keys/get-current-api-key",
            true);
    }

    private static TimeSpan? GetRetryAfter(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is TimeSpan delta && delta >= TimeSpan.Zero)
            return delta;
        if (retryAfter?.Date is DateTimeOffset date)
        {
            var remaining = date - DateTimeOffset.UtcNow;
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
        return null;
    }

    private static void ValidateApiKey(string? apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey) ||
            apiKey.Length > MaximumApiKeyCharacters ||
            apiKey.Any(char.IsControl) ||
            Encoding.UTF8.GetByteCount(apiKey) > 2_560)
            throw new InvalidOperationException("The OpenRouter API key is unavailable or invalid.");
    }

    private static void ValidateRequest(ProviderRequest request)
    {
        if (!IsEligibleFreeModelId(request.ModelId))
            throw new UnauthorizedAccessException("Only exact :free OpenRouter model IDs are supported.");
        if (string.IsNullOrWhiteSpace(request.UserPrompt) ||
            request.UserPrompt.Length > MaximumPromptCharacters ||
            (request.SystemPrompt?.Length ?? 0) > 32_768)
            throw new ArgumentException("OpenRouter prompts are empty or exceed the configured size limit.", nameof(request));
        if (request.AttachmentIds is null || request.AttachmentIds.Count != 0)
            throw new NotSupportedException("OpenRouter accepts only bounded text prompt content; attachment identifiers are not supported.");
        if (request.MaxOutputTokens is not int maximumOutputTokens ||
            maximumOutputTokens is < 1 or > 8192)
            throw new ArgumentOutOfRangeException(nameof(request),
                "OpenRouter output tokens must be explicitly bounded between 1 and 8192.");
    }

    public void Dispose() => _httpClient.Dispose();
}
