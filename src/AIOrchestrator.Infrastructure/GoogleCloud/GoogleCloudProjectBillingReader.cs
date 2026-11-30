using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AIOrchestrator.Core.Accounts;

namespace AIOrchestrator.Infrastructure.GoogleCloud;

/// <summary>
/// Read-only reader for Cloud Billing projects.getBillingInfo. Only the billingEnabled
/// boolean is retained; the billing account identifier and other response fields are ignored.
/// </summary>
public sealed class GoogleCloudProjectBillingReader : IGoogleCloudProjectBillingReader, IDisposable
{
    private const int MaximumResponseCharacters = 64 * 1024;
    private static readonly Regex ProjectIdPattern = new(
        @"^[a-z][a-z0-9-]{4,28}[a-z0-9]$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private readonly HttpClient _httpClient;
    private readonly TimeProvider _timeProvider;

    public GoogleCloudProjectBillingReader(
        HttpMessageHandler? handler = null,
        TimeProvider? timeProvider = null)
    {
        _httpClient = new HttpClient(
            handler ?? new SocketsHttpHandler { AllowAutoRedirect = false },
            disposeHandler: true)
        {
            BaseAddress = new Uri("https://cloudbilling.googleapis.com/"),
            Timeout = TimeSpan.FromSeconds(15)
        };
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<GoogleCloudProjectBillingStatus> GetBillingStatusAsync(
        string projectId,
        string accessToken,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        var normalizedProjectId = projectId.Trim();
        if (!ProjectIdPattern.IsMatch(normalizedProjectId))
            throw new ArgumentException("A valid Google Cloud project ID is required.", nameof(projectId));
        if (accessToken.Length > 8192 || accessToken.Any(char.IsControl))
            throw new ArgumentException("The Google access token is invalid.", nameof(accessToken));

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"v1/projects/{Uri.EscapeDataString(normalizedProjectId)}/billingInfo");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using var response = await _httpClient.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var body = await ReadBoundedBodyAsync(response, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var reason = response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "Google Cloud rejected the read-only access token.",
                HttpStatusCode.Forbidden => "The Google account lacks permission to read billing information for this project.",
                HttpStatusCode.NotFound => "The Google Cloud project was not found or is not visible to this account.",
                _ => $"Google Cloud billing inspection failed with HTTP {(int)response.StatusCode}."
            };
            throw new InvalidOperationException(reason);
        }

        BillingInfoResponse? result;
        try { result = JsonSerializer.Deserialize<BillingInfoResponse>(body); }
        catch (JsonException) { throw new InvalidDataException("Google Cloud returned an invalid billing response."); }

        if (result?.BillingEnabled is not bool billingEnabled)
            throw new InvalidDataException("Google Cloud did not return the billingEnabled field.");

        return new GoogleCloudProjectBillingStatus(
            normalizedProjectId, billingEnabled, _timeProvider.GetUtcNow());
    }

    private static async Task<string> ReadBoundedBodyAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (buffer.Length + read > MaximumResponseCharacters)
                throw new InvalidDataException("Google Cloud returned an oversized billing response.");
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    public void Dispose() => _httpClient.Dispose();

    private sealed record BillingInfoResponse(
        [property: JsonPropertyName("billingEnabled")] bool? BillingEnabled);
}
