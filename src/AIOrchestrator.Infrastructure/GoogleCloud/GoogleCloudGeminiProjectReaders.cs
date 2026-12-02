using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AIOrchestrator.Core.Accounts;

namespace AIOrchestrator.Infrastructure.GoogleCloud;

/// <summary>
/// Resolves an API key's owner using Google's read-only keys.lookupKey endpoint.
/// Google requires keyString in the query string; never log this request URI.
/// </summary>
public sealed class GoogleCloudApiKeyProjectReader : IGoogleCloudApiKeyProjectReader, IDisposable
{
    private const int MaximumResponseCharacters = 32 * 1024;
    private static readonly Regex ParentPattern = new(
        @"^projects/(?<project>[0-9]{1,20})/locations/global$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex KeyResourcePattern = new(
        @"^projects/(?<project>[0-9]{1,20})/locations/global/keys/[A-Za-z0-9_-]{1,128}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private readonly HttpClient _httpClient;

    public GoogleCloudApiKeyProjectReader(HttpMessageHandler? handler = null)
    {
        _httpClient = new HttpClient(
            handler ?? new SocketsHttpHandler { AllowAutoRedirect = false }, disposeHandler: true)
        {
            BaseAddress = new Uri("https://apikeys.googleapis.com/"),
            Timeout = TimeSpan.FromSeconds(15)
        };
    }

    public async Task<GoogleCloudApiKeyProjectBinding> LookupProjectAsync(
        string apiKey, string accessToken, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        if (apiKey.Length > 2048 || apiKey.Any(char.IsControl))
            throw new ArgumentException("The Gemini API key is invalid.", nameof(apiKey));
        if (accessToken.Length > 8192 || accessToken.Any(char.IsControl))
            throw new ArgumentException("The Google access token is invalid.", nameof(accessToken));

        // keyString is a documented query parameter for this Google endpoint.
        // The URI remains transient and must not be logged, persisted, or displayed.
        using var request = new HttpRequestMessage(HttpMethod.Get,
            "v2/keys:lookupKey?keyString=" + Uri.EscapeDataString(apiKey));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await _httpClient.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var body = await ReadBoundedBodyAsync(response, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var reason = response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "Google rejected the read-only access token. Reconnect the Google Cloud account.",
                HttpStatusCode.Forbidden => "Google denied API-key project lookup. The account needs apikeys.keys.lookup permission on the key's project.",
                HttpStatusCode.NotFound => "Google could not resolve this API key to an active API-key resource.",
                _ => $"Google API-key project lookup failed with HTTP {(int)response.StatusCode}."
            };
            throw new InvalidOperationException(reason);
        }

        string? parent;
        string? name;
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            parent = root.TryGetProperty("parent", out var parentValue) &&
                     parentValue.ValueKind == JsonValueKind.String ? parentValue.GetString() : null;
            name = root.TryGetProperty("name", out var nameValue) &&
                   nameValue.ValueKind == JsonValueKind.String ? nameValue.GetString() : null;
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Google returned an invalid API-key project lookup response.");
        }

        var parentMatch = ParentPattern.Match(parent ?? string.Empty);
        var keyMatch = KeyResourcePattern.Match(name ?? string.Empty);
        if (!parentMatch.Success || !keyMatch.Success ||
            !string.Equals(parentMatch.Groups["project"].Value,
                keyMatch.Groups["project"].Value, StringComparison.Ordinal))
            throw new InvalidDataException(
                "Google did not return a consistent, active API-key resource and owning project.");

        return new GoogleCloudApiKeyProjectBinding(parentMatch.Groups["project"].Value);
    }

    private static async Task<string> ReadBoundedBodyAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (buffer.Length + read > MaximumResponseCharacters)
                throw new InvalidDataException("Google returned an oversized API-key project response.");
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    public void Dispose() => _httpClient.Dispose();
}

/// <summary>Resolves a project number to its immutable ID using Resource Manager v3.</summary>
public sealed class GoogleCloudProjectIdentityReader : IGoogleCloudProjectIdentityReader, IDisposable
{
    private const int MaximumResponseCharacters = 64 * 1024;
    private static readonly Regex ProjectNumberPattern = new(
        @"^[0-9]{1,20}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ProjectIdPattern = new(
        @"^[a-z][a-z0-9-]{4,28}[a-z0-9]$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private readonly HttpClient _httpClient;

    public GoogleCloudProjectIdentityReader(HttpMessageHandler? handler = null)
    {
        _httpClient = new HttpClient(
            handler ?? new SocketsHttpHandler { AllowAutoRedirect = false }, disposeHandler: true)
        {
            BaseAddress = new Uri("https://cloudresourcemanager.googleapis.com/"),
            Timeout = TimeSpan.FromSeconds(15)
        };
    }

    public async Task<GoogleCloudProjectIdentity> GetProjectAsync(
        string projectNumber, string accessToken, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectNumber);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        if (!ProjectNumberPattern.IsMatch(projectNumber))
            throw new ArgumentException("A numeric Google Cloud project number is required.", nameof(projectNumber));
        if (accessToken.Length > 8192 || accessToken.Any(char.IsControl))
            throw new ArgumentException("The Google access token is invalid.", nameof(accessToken));

        using var request = new HttpRequestMessage(
            HttpMethod.Get, "v3/projects/" + Uri.EscapeDataString(projectNumber));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await _httpClient.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var body = await ReadBoundedBodyAsync(response, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var reason = response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "Google rejected the read-only access token. Reconnect the Google Cloud account.",
                HttpStatusCode.Forbidden => "The Google account cannot read metadata for the Gemini key's owning project.",
                HttpStatusCode.NotFound => "The project number returned for the Gemini API key could not be resolved.",
                _ => $"Google Cloud project identity lookup failed with HTTP {(int)response.StatusCode}."
            };
            throw new InvalidOperationException(reason);
        }

        string? returnedNumber;
        string? projectId;
        string? state;
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            returnedNumber = ReadStringOrNumber(root, "projectNumber");
            projectId = root.TryGetProperty("projectId", out var idValue) &&
                        idValue.ValueKind == JsonValueKind.String ? idValue.GetString() : null;
            state = root.TryGetProperty("state", out var stateValue) &&
                    stateValue.ValueKind == JsonValueKind.String ? stateValue.GetString() : null;
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Google returned an invalid project identity response.");
        }

        if (!string.Equals(returnedNumber, projectNumber, StringComparison.Ordinal) ||
            !ProjectIdPattern.IsMatch(projectId ?? string.Empty) ||
            (!string.IsNullOrEmpty(state) && !string.Equals(state, "ACTIVE", StringComparison.Ordinal)))
            throw new InvalidDataException(
                "Google returned project metadata that did not match the API key's owning project.");

        return new GoogleCloudProjectIdentity(projectNumber, projectId!);
    }

    private static string? ReadStringOrNumber(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    private static async Task<string> ReadBoundedBodyAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (buffer.Length + read > MaximumResponseCharacters)
                throw new InvalidDataException("Google returned an oversized project identity response.");
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    public void Dispose() => _httpClient.Dispose();
}
