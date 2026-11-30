using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AIOrchestrator.Infrastructure.GitHub;

public sealed record GitHubDeviceAuthorizationPrompt(
    Uri VerificationUri,
    string UserCode,
    DateTimeOffset ExpiresAt);

public sealed record GitHubAppUserCredential(
    string AccessToken,
    string RefreshToken,
    DateTimeOffset AccessTokenExpiresAt,
    DateTimeOffset RefreshTokenExpiresAt);

public sealed record GitHubAppAuthenticatedUser(long Id, string Login, GitHubAppUserCredential Credential);

/// <summary>
/// Official GitHub App OAuth device flow for a native desktop client. The app must have
/// device flow enabled. Tokens are returned to the caller for OS-vault storage only.
/// </summary>
public sealed class GitHubAppDeviceFlowClient : IDisposable
{
    private static readonly Uri DeviceCodeEndpoint = new("https://github.com/login/device/code");
    private static readonly Uri TokenEndpoint = new("https://github.com/login/oauth/access_token");
    private static readonly Uri UserEndpoint = new("https://api.github.com/user");
    private const int MaximumResponseBytes = 64 * 1024;
    private readonly HttpClient _http;
    private readonly TimeProvider _timeProvider;

    public GitHubAppDeviceFlowClient(HttpMessageHandler? handler = null, TimeProvider? timeProvider = null)
    {
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false }, true)
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("AIOrchestrator/1.0");
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<GitHubAppAuthenticatedUser> AuthenticateAsync(
        string clientId,
        IProgress<GitHubDeviceAuthorizationPrompt>? prompt,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        if (clientId.Length > 256 || clientId.Any(char.IsControl))
            throw new ArgumentException("The GitHub App client ID is invalid.", nameof(clientId));

        using var deviceRequest = new HttpRequestMessage(HttpMethod.Post, DeviceCodeEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["scope"] = "offline_access"
            })
        };
        deviceRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var deviceResponse = await _http.SendAsync(deviceRequest,
            HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var deviceBody = await ReadBoundedAsync(deviceResponse, cancellationToken).ConfigureAwait(false);
        if (!deviceResponse.IsSuccessStatusCode)
            throw new InvalidOperationException($"GitHub device authorization could not start (HTTP {(int)deviceResponse.StatusCode}).");

        var device = Deserialize<DeviceCodeResponse>(deviceBody, "GitHub returned an invalid device authorization response.");
        if (string.IsNullOrWhiteSpace(device.DeviceCode) || device.DeviceCode.Length > 512 ||
            string.IsNullOrWhiteSpace(device.UserCode) || device.UserCode.Length > 32 ||
            !Uri.TryCreate(device.VerificationUri, UriKind.Absolute, out var verificationUri) ||
            verificationUri.Scheme != Uri.UriSchemeHttps ||
            !string.Equals(verificationUri.Host, "github.com", StringComparison.OrdinalIgnoreCase) ||
            device.ExpiresIn is < 60 or > 1800 || device.Interval is < 1 or > 60)
            throw new InvalidDataException("GitHub returned invalid device authorization parameters.");

        var expiresAt = _timeProvider.GetUtcNow().AddSeconds(device.ExpiresIn);
        prompt?.Report(new GitHubDeviceAuthorizationPrompt(verificationUri, device.UserCode, expiresAt));

        var interval = TimeSpan.FromSeconds(device.Interval);
        TokenResponse? token = null;
        while (_timeProvider.GetUtcNow() < expiresAt)
        {
            await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
            using var tokenRequest = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = clientId,
                    ["device_code"] = device.DeviceCode,
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code"
                })
            };
            tokenRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var tokenResponse = await _http.SendAsync(tokenRequest,
                HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            var tokenBody = await ReadBoundedAsync(tokenResponse, cancellationToken).ConfigureAwait(false);
            var parsed = Deserialize<TokenResponse>(tokenBody, "GitHub returned an invalid device token response.");

            if (tokenResponse.IsSuccessStatusCode && !string.IsNullOrWhiteSpace(parsed.AccessToken))
            {
                token = parsed;
                break;
            }

            switch (parsed.Error)
            {
                case "authorization_pending":
                    continue;
                case "slow_down":
                    interval += TimeSpan.FromSeconds(5);
                    continue;
                case "access_denied":
                    throw new UnauthorizedAccessException("GitHub device authorization was denied.");
                case "expired_token":
                    throw new TimeoutException("The GitHub device code expired. Start a new connection.");
                default:
                    throw new InvalidOperationException("GitHub device authorization failed. Check the GitHub App configuration and try again.");
            }
        }

        if (token is null)
            throw new TimeoutException("The GitHub device code expired before authorization completed.");
        var accessToken = token.AccessToken;
        var refreshToken = token.RefreshToken;
        if (string.IsNullOrWhiteSpace(accessToken) || string.IsNullOrWhiteSpace(refreshToken) ||
            token.ExpiresIn is < 60 or > 86400 ||
            token.RefreshTokenExpiresIn is < 3600 or > 31536000)
            throw new InvalidDataException("GitHub did not issue the expected expiring user and refresh tokens. Check the GitHub App offline access configuration.");

        var credential = new GitHubAppUserCredential(
            accessToken,
            refreshToken,
            _timeProvider.GetUtcNow().AddSeconds(token.ExpiresIn),
            _timeProvider.GetUtcNow().AddSeconds(token.RefreshTokenExpiresIn));

        using var userRequest = new HttpRequestMessage(HttpMethod.Get, UserEndpoint);
        userRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.AccessToken);
        using var userResponse = await _http.SendAsync(userRequest,
            HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var userBody = await ReadBoundedAsync(userResponse, cancellationToken).ConfigureAwait(false);
        if (!userResponse.IsSuccessStatusCode)
            throw new InvalidOperationException($"GitHub identity verification failed (HTTP {(int)userResponse.StatusCode}).");
        var user = Deserialize<UserResponse>(userBody, "GitHub returned an invalid user profile.");
        if (user.Id <= 0 || string.IsNullOrWhiteSpace(user.Login) || user.Login.Length > 39 ||
            user.Login.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch == '-')))
            throw new InvalidDataException("GitHub returned an invalid user identity.");

        return new GitHubAppAuthenticatedUser(user.Id, user.Login, credential);
    }

    private static async Task<string> ReadBoundedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[4096];
        while (true)
        {
            var count = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (count == 0) break;
            if (output.Length + count > MaximumResponseBytes)
                throw new InvalidDataException("GitHub returned an oversized authorization response.");
            await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
        }
        return Encoding.UTF8.GetString(output.ToArray());
    }

    private static T Deserialize<T>(string json, string error)
    {
        try { return JsonSerializer.Deserialize<T>(json) ?? throw new JsonException(); }
        catch (JsonException) { throw new InvalidDataException(error); }
    }

    public void Dispose() => _http.Dispose();

    private sealed record DeviceCodeResponse(
        [property: JsonPropertyName("device_code")] string? DeviceCode,
        [property: JsonPropertyName("user_code")] string? UserCode,
        [property: JsonPropertyName("verification_uri")] string? VerificationUri,
        [property: JsonPropertyName("expires_in")] int ExpiresIn,
        [property: JsonPropertyName("interval")] int Interval);

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn,
        [property: JsonPropertyName("refresh_token_expires_in")] int RefreshTokenExpiresIn,
        [property: JsonPropertyName("error")] string? Error);

    private sealed record UserResponse(
        [property: JsonPropertyName("id")] long Id,
        [property: JsonPropertyName("login")] string? Login);
}
