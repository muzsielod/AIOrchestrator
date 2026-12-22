using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using AIOrchestrator.Core.Providers;

namespace AIOrchestrator.Infrastructure.Providers;

/// <summary>
/// Local Ollama HTTP adapter. It accepts loopback HTTP endpoints only and never
/// forwards requests to a remote host. Local inference has no cloud API charge,
/// although machine power, hardware, and model licensing still apply.
/// </summary>
public sealed class OllamaLocalProvider : IAiProvider, IDisposable
{
    private static readonly TimeSpan ModelCatalogCacheLifetime = TimeSpan.FromSeconds(30);
    private readonly HttpClient _httpClient;
    private readonly SemaphoreSlim _modelsGate = new(1, 1);
    private IReadOnlyList<ModelDescriptor>? _modelsCache;
    private DateTimeOffset _modelsCacheExpiresAt;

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

    public bool IsLocalEndpoint => true;

    public IReadOnlyList<ProviderAuthOption> SupportedAuthentication { get; } =
    [
        new ProviderAuthOption(ProviderAuthKind.LocalEndpoint, "Local Ollama endpoint", true,
            "https://github.com/ollama/ollama/blob/main/docs/api.md")
    ];

    public async Task<IReadOnlyList<ModelDescriptor>> GetModelsAsync(CancellationToken cancellationToken)
    {
        await _modelsGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_modelsCache is not null && DateTimeOffset.UtcNow < _modelsCacheExpiresAt)
                return _modelsCache;

            using var response = await _httpClient.GetAsync("api/tags", cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<TagsResponse>(cancellationToken: cancellationToken)
                .ConfigureAwait(false) ?? new TagsResponse([]);

            var runningModels = await GetRunningModelsAsync(cancellationToken).ConfigureAwait(false);
            using var detailsGate = new SemaphoreSlim(4, 4);
            var descriptorTasks = result.Models
                .Where(model => !string.IsNullOrWhiteSpace(model.Name))
                .Select(async model =>
                {
                    await detailsGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        var (capabilities, parameterCount) = await GetModelCapabilitiesAsync(
                            model.Name!, cancellationToken).ConfigureAwait(false);
                        RunningModel? running = null;
                        bool? isLoaded = runningModels is null
                            ? null
                            : runningModels.TryGetValue(model.Name!, out running);
                        var metadata = new ModelRuntimeMetadata(
                            Family: model.Details?.Family,
                            ParameterCount: parameterCount,
                            ParameterSize: model.Details?.ParameterSize,
                            QuantizationLevel: model.Details?.QuantizationLevel,
                            SizeBytes: model.Size,
                            IsLoaded: isLoaded,
                            SizeVramBytes: running?.SizeVramBytes,
                            LoadedContextWindowTokens: running?.ContextLength);
                        return new ModelDescriptor(
                            ProviderId, model.Name!, model.Name!, capabilities,
                            CostClass.FreeVerified, metadata);
                    }
                    finally
                    {
                        detailsGate.Release();
                    }
                })
                .ToArray();

            var descriptors = (await Task.WhenAll(descriptorTasks).ConfigureAwait(false))
                .OrderBy(model => model.ModelId, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            _modelsCache = descriptors;
            _modelsCacheExpiresAt = DateTimeOffset.UtcNow.Add(ModelCatalogCacheLifetime);
            return descriptors;
        }
        finally
        {
            _modelsGate.Release();
        }
    }

    /// <summary>
    /// Selects the lowest-latency local controller candidate from installed models.
    /// Smaller model parameter count and disk size are preferred; a loaded model wins
    /// only when sizing metadata is unavailable or tied.
    /// </summary>
    public async Task<ModelDescriptor?> GetFastestToolCallingModelAsync(
        CancellationToken cancellationToken)
    {
        var models = await GetModelsAsync(cancellationToken).ConfigureAwait(false);
        return models
            .Where(model => model.Capabilities.TextInput &&
                model.Capabilities.TextOutput && model.Capabilities.ToolCalling)
            .OrderBy(model => model.RuntimeMetadata?.ParameterCount ?? long.MaxValue)
            .ThenBy(model => model.RuntimeMetadata?.SizeBytes ?? long.MaxValue)
            .ThenByDescending(model => model.RuntimeMetadata?.IsLoaded == true)
            .ThenBy(model => model.ModelId, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    private async Task<IReadOnlyDictionary<string, RunningModel>?> GetRunningModelsAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _httpClient.GetAsync("api/ps", cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            var result = await response.Content.ReadFromJsonAsync<RunningModelsResponse>(
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (result?.Models is null)
                return null;

            return result.Models
                .Where(model => !string.IsNullOrWhiteSpace(model.Name))
                .GroupBy(model => model.Name!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(),
                    StringComparer.OrdinalIgnoreCase);
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<(ModelCapabilities Capabilities, long? ParameterCount)> GetModelCapabilitiesAsync(
        string modelId, CancellationToken cancellationToken)
    {
        bool? supportsThinking = null;
        int? contextWindowTokens = null;
        long? parameterCount = null;
        bool? textOutput = null;
        var toolCalling = false;
        try
        {
            using var response = await _httpClient.PostAsJsonAsync(
                "api/show", new { model = modelId }, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return (CreateTextCapabilities(), null);

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var root = document.RootElement;

            if (root.TryGetProperty("capabilities", out var modelCapabilities) &&
                modelCapabilities.ValueKind == JsonValueKind.Array)
            {
                var capabilityNames = modelCapabilities.EnumerateArray()
                    .Where(value => value.ValueKind == JsonValueKind.String)
                    .Select(value => value.GetString())
                    .Where(value => !string.IsNullOrWhiteSpace(value))
                    .ToArray();
                toolCalling = capabilityNames.Any(value =>
                    string.Equals(value, "tools", StringComparison.OrdinalIgnoreCase));
                if (capabilityNames.Any(value => string.Equals(value, "embedding", StringComparison.OrdinalIgnoreCase)) &&
                    !capabilityNames.Any(value => string.Equals(value, "completion", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(value, "tools", StringComparison.OrdinalIgnoreCase)))
                    textOutput = false;
            }

            // Ollama exposes per-model thinking controls in the top-level "thinking"
            // object. Unknown metadata stays unknown; the general capabilities array
            // describes other features such as completion, tools, and vision.
            if (root.TryGetProperty("thinking", out var thinking) &&
                thinking.ValueKind == JsonValueKind.Object &&
                thinking.TryGetProperty("values", out var thinkingValues) &&
                thinkingValues.ValueKind == JsonValueKind.Array)
            {
                var supportedValues = thinkingValues.EnumerateArray().ToArray();
                if (supportedValues.Length > 0)
                {
                    supportsThinking = supportedValues.Any(value =>
                        value.ValueKind == JsonValueKind.True ||
                        (value.ValueKind == JsonValueKind.String &&
                         !string.IsNullOrWhiteSpace(value.GetString())));
                }
            }

            if (root.TryGetProperty("model_info", out var modelInfo) &&
                modelInfo.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in modelInfo.EnumerateObject())
                {
                    if (property.Name.EndsWith("context_length", StringComparison.OrdinalIgnoreCase) &&
                        property.Value.TryGetInt32(out var value) && value > 0)
                    {
                        contextWindowTokens = contextWindowTokens is int current
                            ? Math.Max(current, value)
                            : value;
                    }
                    if (string.Equals(property.Name, "general.parameter_count", StringComparison.OrdinalIgnoreCase) &&
                        property.Value.TryGetInt64(out var count) && count > 0)
                        parameterCount = count;
                }
            }
        }
        catch (HttpRequestException)
        {
            // Older Ollama versions may not expose model details; unknown capabilities are safe defaults.
        }
        catch (JsonException)
        {
            // Treat malformed/unsupported detail metadata as unknown, not as model incompatibility.
        }

        return (CreateTextCapabilities(contextWindowTokens, supportsThinking, textOutput, toolCalling), parameterCount);
    }

    private static ModelCapabilities CreateTextCapabilities(
        int? contextWindowTokens = null, bool? supportsThinking = null, bool? textOutput = null, bool toolCalling = false) =>
        new(
            TextInput: true,
            TextOutput: textOutput ?? true,
            Streaming: true,
            ImageInput: false,
            FileInput: false,
            ToolCalling: toolCalling,
            ContextWindowTokens: contextWindowTokens,
            SupportsThinking: supportsThinking,
            SupportsStructuredOutput: true);

    public async Task<ProviderStatus> CheckHealthAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _httpClient.GetAsync("api/version", cancellationToken).ConfigureAwait(false);
            var health = response.StatusCode switch
            {
                HttpStatusCode.TooManyRequests => ProviderHealth.RateLimited,
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => ProviderHealth.AuthenticationRequired,
                _ when response.IsSuccessStatusCode => ProviderHealth.Available,
                _ => ProviderHealth.Unavailable
            };
            return new ProviderStatus(
                health,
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

    /// <summary>
    /// Executes one non-streaming Ollama tool-call turn. Tool calls are returned as
    /// untrusted structured data; the application must validate names and arguments
    /// against its own allowlist before executing any operation.
    /// </summary>
    public async Task<OllamaAgentChatResponse> ChatWithToolsAsync(
        string modelId,
        IReadOnlyList<OllamaAgentChatMessage> messages,
        IReadOnlyList<OllamaAgentToolDefinition> tools,
        int maximumOutputTokens,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(tools);
        if (modelId.Length > 256)
            throw new ArgumentException("Model ID is too long.", nameof(modelId));
        if (messages.Count is < 1 or > 128)
            throw new ArgumentOutOfRangeException(nameof(messages), "Agent context must contain 1 to 128 messages.");
        if (messages.Sum(message => (long)(message?.Content?.Length ?? 0)) > 2 * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(messages), "Agent conversation content exceeds the 2 MiB request limit.");
        if (tools.Count is < 1 or > 16)
            throw new ArgumentOutOfRangeException(nameof(tools), "The agent must expose 1 to 16 host-defined tools.");
        if (maximumOutputTokens is < 64 or > 8192)
            throw new ArgumentOutOfRangeException(nameof(maximumOutputTokens));

        var serializedMessages = new List<object>(messages.Count);
        foreach (var item in messages)
        {
            if (item is null || item.Role is not ("system" or "user" or "assistant" or "tool") ||
                item.Content is null || item.Content.Length > 256 * 1024 ||
                (item.Role == "tool" && string.IsNullOrWhiteSpace(item.ToolName)))
                throw new InvalidDataException("The agent supplied an invalid or oversized conversation message.");

            var message = new Dictionary<string, object?>
            {
                ["role"] = item.Role,
                ["content"] = item.Content
            };
            if (item.Role == "tool")
                message["tool_name"] = item.ToolName;
            if (item.Role == "assistant" && item.ToolCalls is { Count: > 0 })
            {
                if (item.ToolCalls.Count > 8)
                    throw new InvalidDataException("The assistant returned too many tool calls in one turn.");
                message["tool_calls"] = item.ToolCalls.Select(call => new
                {
                    type = "function",
                    function = new { name = call.Name, arguments = call.Arguments }
                }).ToArray();
            }
            serializedMessages.Add(message);
        }

        var serializedTools = tools.Select(tool =>
        {
            if (tool is null || string.IsNullOrWhiteSpace(tool.Name) || tool.Name.Length > 64 ||
                tool.Name.Any(character => !(char.IsAsciiLetterOrDigit(character) || character == '_')) ||
                string.IsNullOrWhiteSpace(tool.Description) || tool.Description.Length > 512 ||
                tool.Parameters.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("A host tool definition is invalid.", nameof(tools));
            return new
            {
                type = "function",
                function = new
                {
                    name = tool.Name,
                    description = tool.Description,
                    parameters = tool.Parameters
                }
            };
        }).ToArray();

        var payload = new Dictionary<string, object?>
        {
            ["model"] = modelId,
            ["messages"] = serializedMessages,
            ["tools"] = serializedTools,
            ["stream"] = false,
            ["think"] = false,
            ["keep_alive"] = "10m",
            ["options"] = new { num_predict = maximumOutputTokens, temperature = 0.1 }
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, "api/chat")
        {
            Content = JsonContent.Create(payload)
        };

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(8));
        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        }
        catch (HttpRequestException exception)
        {
            throw new ProviderInvocationException(
                ProviderId, ProviderDispatchState.MayHaveBeenDispatched,
                ProviderInvocationFailureKind.Transient, "ollama_agent_transport_ambiguous",
                "The local Ollama agent request failed after dispatch may have occurred; it was not automatically replayed.",
                innerException: exception);
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The Ollama agent model did not complete its tool-call turn within eight minutes.", exception);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var failure = (int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.RequestTimeout;
                throw new ProviderInvocationException(
                    ProviderId, ProviderDispatchState.MayHaveBeenDispatched,
                    failure ? ProviderInvocationFailureKind.Transient : ProviderInvocationFailureKind.Permanent,
                    "ollama_agent_http_error",
                    $"Ollama returned HTTP {(int)response.StatusCode} for the agent turn.");
            }

            var responseBody = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            if (responseBody.Length > 2 * 1024 * 1024)
                throw new InvalidDataException("Ollama returned an agent response larger than 2 MiB.");

            using var document = JsonDocument.Parse(responseBody, new JsonDocumentOptions { MaxDepth = 48 });
            var root = document.RootElement;
            if (root.TryGetProperty("error", out var error))
                throw new InvalidOperationException("Ollama agent error: " +
                    (error.ValueKind == JsonValueKind.String ? error.GetString() : "model request failed."));

            if (!root.TryGetProperty("message", out var messageElement) ||
                messageElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Ollama returned an agent response without a message.");

            var messageContent = messageElement.TryGetProperty("content", out var contentElement) &&
                contentElement.ValueKind == JsonValueKind.String
                    ? contentElement.GetString() ?? string.Empty
                    : string.Empty;

            var calls = new List<OllamaAgentToolCall>();
            if (messageElement.TryGetProperty("tool_calls", out var callsElement) &&
                callsElement.ValueKind == JsonValueKind.Array)
            {
                if (callsElement.GetArrayLength() > 8)
                    throw new InvalidDataException("Ollama returned more than eight tool calls in one turn.");

                var index = 0;
                foreach (var callElement in callsElement.EnumerateArray())
                {
                    if (!callElement.TryGetProperty("function", out var functionElement) ||
                        functionElement.ValueKind != JsonValueKind.Object ||
                        !functionElement.TryGetProperty("name", out var nameElement) ||
                        nameElement.ValueKind != JsonValueKind.String ||
                        !functionElement.TryGetProperty("arguments", out var argumentsElement) ||
                        argumentsElement.ValueKind != JsonValueKind.Object)
                        throw new InvalidDataException("Ollama returned a malformed function call.");
                    var name = nameElement.GetString();
                    if (string.IsNullOrWhiteSpace(name) || name.Length > 64)
                        throw new InvalidDataException("Ollama returned an invalid function name.");
                    calls.Add(new OllamaAgentToolCall(name, argumentsElement.Clone(), index++));
                }
            }

            if (string.IsNullOrWhiteSpace(messageContent) && calls.Count == 0)
                throw new InvalidDataException("Ollama returned neither final text nor a tool call.");

            var doneReason = root.TryGetProperty("done_reason", out var reasonElement) &&
                reasonElement.ValueKind == JsonValueKind.String
                    ? reasonElement.GetString()
                    : null;
            long? promptTokens = root.TryGetProperty("prompt_eval_count", out var promptCount) &&
                promptCount.TryGetInt64(out var promptValue) ? promptValue : null;
            long? completionTokens = root.TryGetProperty("eval_count", out var completionCount) &&
                completionCount.TryGetInt64(out var completionValue) ? completionValue : null;

            return new OllamaAgentChatResponse(
                new OllamaAgentChatMessage("assistant", messageContent, calls),
                doneReason, promptTokens, completionTokens);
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

        var payload = new Dictionary<string, object?>
        {
            ["model"] = request.ModelId,
            ["stream"] = true,
            ["format"] = request.JsonMode ? "json" : null,
            ["messages"] = BuildMessages(request),
            ["options"] = request.MaxOutputTokens is int maxTokens
                ? new Dictionary<string, object> { ["num_predict"] = maxTokens }
                : null
        };
        if (request.Think is bool think)
            payload["think"] = think;

        using var message = new HttpRequestMessage(HttpMethod.Post, "api/chat")
        {
            Content = JsonContent.Create(payload)
        };
        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(
                message, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException exception) when (
            exception.HttpRequestError == HttpRequestError.NameResolutionError)
        {
            throw new ProviderInvocationException(
                ProviderId, ProviderDispatchState.NotDispatched, ProviderInvocationFailureKind.Transient,
                "ollama_dns_pre_dispatch",
                "The Ollama endpoint could not be resolved before request dispatch.", innerException: exception);
        }
        catch (HttpRequestException exception)
        {
            throw new ProviderInvocationException(
                ProviderId, ProviderDispatchState.MayHaveBeenDispatched, ProviderInvocationFailureKind.Transient,
                "ollama_transport_ambiguous",
                "The Ollama transport failed; request dispatch may have occurred, so automatic retry is disabled.",
                innerException: exception);
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ProviderInvocationException(
                ProviderId, ProviderDispatchState.MayHaveBeenDispatched, ProviderInvocationFailureKind.Transient,
                "ollama_timeout_ambiguous",
                "The Ollama request timed out; request dispatch may have occurred, so automatic retry is disabled.",
                innerException: exception);
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                throw new ProviderInvocationException(
                    ProviderId, ProviderDispatchState.ResponseReceived, ProviderInvocationFailureKind.RateLimited,
                    "ollama_rate_limited",
                    "Ollama explicitly rate-limited the request.",
                    ParseRetryAfter(response));
            }

            if (!response.IsSuccessStatusCode)
            {
                var isServerFailure = (int)response.StatusCode >= 500 ||
                    response.StatusCode == HttpStatusCode.RequestTimeout;
                throw new ProviderInvocationException(
                    ProviderId,
                    ProviderDispatchState.MayHaveBeenDispatched,
                    isServerFailure ? ProviderInvocationFailureKind.Transient : ProviderInvocationFailureKind.Permanent,
                    $"ollama_http_{(int)response.StatusCode}",
                    "Ollama returned an unsuccessful response; automatic retry is disabled unless non-dispatch is proven.");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var reader = new StreamReader(stream);
            var receivedFinalContent = false;
            var receivedThinking = false;
            var receivedCompletionMarker = false;
            string? completionReason = null;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    if (!receivedCompletionMarker)
                        throw new InvalidDataException(
                            "Ollama ended the generation stream without a completion marker.");
                    break;
                }
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (root.TryGetProperty("error", out _))
                    throw new ProviderInvocationException(
                        ProviderId, ProviderDispatchState.MayHaveBeenDispatched,
                        ProviderInvocationFailureKind.Permanent, "ollama_stream_error",
                        "Ollama returned a model execution error after request dispatch.");

                if (root.TryGetProperty("message", out var messageElement))
                {
                    if (messageElement.TryGetProperty("thinking", out var thinking) &&
                        thinking.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrEmpty(thinking.GetString()))
                        receivedThinking = true;

                    if (messageElement.TryGetProperty("content", out var content) &&
                        content.ValueKind == JsonValueKind.String)
                    {
                        var chunk = content.GetString();
                        if (!string.IsNullOrEmpty(chunk))
                        {
                            receivedFinalContent = true;
                            yield return chunk;
                        }
                    }
                }

                if (root.TryGetProperty("done_reason", out var reason) &&
                    reason.ValueKind == JsonValueKind.String)
                    completionReason = reason.GetString();

                if (root.TryGetProperty("done", out var done) && done.ValueKind == JsonValueKind.True)
                {
                    receivedCompletionMarker = true;
                    break;
                }
            }

            if (!receivedFinalContent)
            {
                var detail = receivedThinking && completionReason == "length" && request.Think != false
                    ? "The model exhausted its output-token budget while still producing reasoning tokens. " +
                      "For project work, disable thinking (think=false) or increase the output-token limit."
                    : receivedThinking && completionReason == "length"
                        ? "The model reached its output-token limit without producing final content even though " +
                          "thinking was explicitly disabled. Increase the output-token limit or select a model " +
                          "better suited to structured coding output."
                        : receivedThinking
                            ? "The model emitted reasoning tokens but no final content."
                            : "The model completed without emitting final content.";
                throw new InvalidOperationException(
                    $"Ollama returned no usable final answer (done_reason: {completionReason ?? "unknown"}). {detail}");
            }
        }
    }

    /// <summary>
    /// Explicitly downloads one model through the configured loopback Ollama daemon.
    /// The caller must obtain user confirmation before invoking this method.
    /// </summary>
    public async Task PullModelAsync(
        string modelId,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        var normalizedModelId = modelId.Trim();
        if (normalizedModelId.Length > 128 ||
            !char.IsAsciiLetterOrDigit(normalizedModelId[0]) ||
            normalizedModelId.Any(character =>
                !char.IsAsciiLetterOrDigit(character) &&
                character is not ('.' or '_' or '-' or ':' or '/')))
        {
            throw new ArgumentException(
                "Model ID contains unsupported characters or exceeds 128 characters.",
                nameof(modelId));
        }

        cancellationToken.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/pull")
        {
            Content = JsonContent.Create(new { model = normalizedModelId, stream = true })
        };
        using var response = await _httpClient.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        var completed = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (line.Length > 16 * 1024)
                throw new InvalidDataException("Ollama returned an oversized model-download progress record.");

            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.TryGetProperty("error", out var errorElement))
            {
                var message = errorElement.ValueKind == JsonValueKind.String
                    ? errorElement.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(message))
                    message = "Ollama returned an unspecified model-download error.";
                if (message.Length > 512) message = message[..512];
                throw new InvalidOperationException("Ollama model download failed: " + message);
            }

            var status = root.TryGetProperty("status", out var statusElement) &&
                statusElement.ValueKind == JsonValueKind.String
                    ? statusElement.GetString()
                    : null;
            if (string.Equals(status, "success", StringComparison.OrdinalIgnoreCase))
            {
                completed = true;
                progress?.Report($"Download completed: {normalizedModelId}");
                continue;
            }

            if (root.TryGetProperty("completed", out var completedElement) &&
                root.TryGetProperty("total", out var totalElement) &&
                completedElement.TryGetInt64(out var completedBytes) &&
                totalElement.TryGetInt64(out var totalBytes) && totalBytes > 0)
            {
                var percentage = Math.Clamp(completedBytes / (double)totalBytes, 0d, 1d);
                progress?.Report(
                    $"{status ?? "Downloading model"} — {completedBytes:N0} / {totalBytes:N0} bytes ({percentage:P0})");
            }
            else if (!string.IsNullOrWhiteSpace(status))
            {
                progress?.Report(status);
            }
        }

        if (!completed)
            throw new InvalidDataException("Ollama ended the model-download stream before reporting success.");
    }

    private static TimeSpan? ParseRetryAfter(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is TimeSpan delta)
            return delta < TimeSpan.Zero ? TimeSpan.Zero : delta > ProviderInvocationException.MaximumRetryAfter
                ? ProviderInvocationException.MaximumRetryAfter
                : delta;

        if (retryAfter?.Date is DateTimeOffset date)
        {
            var remaining = date - DateTimeOffset.UtcNow;
            return remaining < TimeSpan.Zero ? TimeSpan.Zero :
                remaining > ProviderInvocationException.MaximumRetryAfter
                    ? ProviderInvocationException.MaximumRetryAfter
                    : remaining;
        }

        return null;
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
    private sealed record ModelTag(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("size")] long? Size,
        [property: JsonPropertyName("details")] ModelTagDetails? Details);
    private sealed record ModelTagDetails(
        [property: JsonPropertyName("family")] string? Family,
        [property: JsonPropertyName("parameter_size")] string? ParameterSize,
        [property: JsonPropertyName("quantization_level")] string? QuantizationLevel);
    private sealed record RunningModelsResponse(List<RunningModel>? Models);
    private sealed record RunningModel(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("size_vram")] long? SizeVramBytes,
        [property: JsonPropertyName("context_length")] int? ContextLength);
}
