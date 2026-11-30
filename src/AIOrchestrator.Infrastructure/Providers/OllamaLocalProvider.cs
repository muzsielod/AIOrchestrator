using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AIOrchestrator.Core.Providers;

namespace AIOrchestrator.Infrastructure.Providers;

/// <summary>
/// Local Ollama HTTP adapter. It accepts loopback HTTP endpoints only and never
/// forwards requests to a remote host. Local inference has no cloud API charge,
/// although machine power, hardware, and model licensing still apply.
/// </summary>
public sealed class OllamaLocalProvider : IAiProvider, IDisposable
{
    private readonly HttpClient _httpClient;

    public OllamaLocalProvider(HttpMessageHandler? handler = null, Uri? endpoint = null)
    {
        var localEndpoint = endpoint ?? new Uri("http://127.0.0.1:11434/");
        ValidateEndpoint(localEndpoint);
        var transport = handler ?? new SocketsHttpHandler { AllowAutoRedirect = false };
        _httpClient = new HttpClient(transport, disposeHandler: true)
        {
            BaseAddress = localEndpoint,
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public string ProviderId => "ollama-local";

    public IReadOnlyList<ProviderAuthOption> SupportedAuthentication { get; } =
    [
        new ProviderAuthOption(ProviderAuthKind.LocalEndpoint, "Local Ollama endpoint", true,
            "https://github.com/ollama/ollama/blob/main/docs/api.md")
    ];

    public async Task<IReadOnlyList<ModelDescriptor>> GetModelsAsync(CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync("api/tags", cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<TagsResponse>(cancellationToken: cancellationToken)
            .ConfigureAwait(false) ?? new TagsResponse([]);

        return result.Models
            .Where(model => !string.IsNullOrWhiteSpace(model.Name))
            .Select(model => new ModelDescriptor(
                ProviderId,
                model.Name!,
                model.Name!,
                new ModelCapabilities(
                    TextInput: true,
                    TextOutput: true,
                    Streaming: true,
                    ImageInput: false,
                    FileInput: false,
                    ToolCalling: false,
                    ContextWindowTokens: null),
                CostClass.FreeVerified))
            .OrderBy(model => model.ModelId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<ProviderStatus> CheckHealthAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _httpClient.GetAsync("api/version", cancellationToken).ConfigureAwait(false);
            return new ProviderStatus(
                response.IsSuccessStatusCode ? ProviderHealth.Available : ProviderHealth.Unavailable,
                DateTimeOffset.UtcNow,
                response.IsSuccessStatusCode ? null : $"http-{(int)response.StatusCode}");
        }
        catch (HttpRequestException)
        {
            return new ProviderStatus(ProviderHealth.Unavailable, DateTimeOffset.UtcNow, "ollama-unreachable");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ProviderStatus(ProviderHealth.Unavailable, DateTimeOffset.UtcNow, "ollama-timeout");
        }
    }

    public async IAsyncEnumerable<string> StreamAsync(
        ProviderRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ModelId))
            throw new ArgumentException("Model ID is required.", nameof(request));
        if (request.AttachmentIds.Count > 0)
            throw new NotSupportedException("The initial Ollama adapter supports text-only requests; attachments are not forwarded.");

        var payload = new
        {
            model = request.ModelId,
            stream = true,
            format = request.JsonMode ? "json" : null,
            messages = BuildMessages(request),
            options = request.MaxOutputTokens is int maxTokens
                ? new Dictionary<string, object> { ["num_predict"] = maxTokens }
                : null
        };

        using var message = new HttpRequestMessage(HttpMethod.Post, "api/chat")
        {
            Content = JsonContent.Create(payload)
        };
        using var response = await _httpClient.SendAsync(
            message, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
                yield break;
            if (string.IsNullOrWhiteSpace(line))
                continue;

            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.TryGetProperty("error", out var error))
                throw new InvalidOperationException($"Ollama returned an error: {error.GetString() ?? "unknown"}");

            if (root.TryGetProperty("message", out var messageElement) &&
                messageElement.TryGetProperty("content", out var content) &&
                content.ValueKind == JsonValueKind.String)
            {
                var chunk = content.GetString();
                if (!string.IsNullOrEmpty(chunk))
                    yield return chunk;
            }

            if (root.TryGetProperty("done", out var done) && done.ValueKind == JsonValueKind.True)
                yield break;
        }
    }

    private static object[] BuildMessages(ProviderRequest request)
    {
        var messages = new List<object>();
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
            messages.Add(new { role = "system", content = request.SystemPrompt });
        messages.Add(new { role = "user", content = request.UserPrompt });
        return messages.ToArray();
    }

    private static void ValidateEndpoint(Uri endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!endpoint.IsAbsoluteUri ||
            !string.Equals(endpoint.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
            !IPAddress.TryParse(endpoint.Host, out var address) ||
            !IPAddress.IsLoopback(address) ||
            !string.IsNullOrEmpty(endpoint.UserInfo) ||
            !string.IsNullOrEmpty(endpoint.Query) ||
            !string.IsNullOrEmpty(endpoint.Fragment) ||
            endpoint.AbsolutePath != "/")
        {
            throw new ArgumentException(
                "Ollama endpoint must be an absolute loopback HTTP URI without credentials, query, or fragment.",
                nameof(endpoint));
        }
    }

    public void Dispose() => _httpClient.Dispose();

    private sealed record TagsResponse(List<ModelTag> Models);
    private sealed record ModelTag(string? Name);
}
