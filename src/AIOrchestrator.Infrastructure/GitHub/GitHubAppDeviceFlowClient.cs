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
    string ClientId,
    long GitHubUserId,
    string Login,
    string AccessToken,
    string RefreshToken,
    DateTimeOffset AccessTokenExpiresAt,
    DateTimeOffset RefreshTokenExpiresAt);

public sealed record GitHubAppAuthenticatedUser(long Id, string Login, GitHubAppUserCredential Credential);

public enum GitHubIdentityValidationStatus
{
    Valid,
    Unauthorized,
    Forbidden,
    TemporarilyUnavailable
}

public sealed record GitHubIdentityValidationResult(
    GitHubIdentityValidationStatus Status,
    long? UserId = null,
    string? Login = null);

public sealed class GitHubRefreshTokenInvalidException : Exception
{
    public GitHubRefreshTokenInvalidException()
        : base("The GitHub refresh token is invalid or expired. Reconnect the GitHub App account.")
    {
    }
}

/// <summary>
/// Official GitHub App OAuth device flow and user-token lifecycle operations.
/// Tokens are returned to the caller for OS-vault storage only.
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
        if (clientId.Length > 256 || clientId.Any(ch => char.IsControl(ch) || char.IsWhiteSpace(ch)))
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
            throw new InvalidOperationException(FormatHttpFailure(
                "GitHub device authorization request", deviceResponse, deviceBody));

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
                    throw new InvalidOperationException(FormatHttpFailure(
                        "GitHub device token exchange", tokenResponse, tokenBody));
            }
        }

        if (token is null)
            throw new TimeoutException("The GitHub device code expired before authorization completed.");
        var accessToken = token.AccessToken;
        var refreshToken = token.RefreshToken;
        if (!IsSafeToken(accessToken) || !IsSafeToken(refreshToken) ||
            token.ExpiresIn is < 60 or > 86400 ||
            token.RefreshTokenExpiresIn is < 3600 or > 31536000)
            throw new InvalidDataException("GitHub did not issue the expected expiring user and refresh tokens. Check the GitHub App offline access configuration.");

        var validatedAccessToken = accessToken!;
        var validatedRefreshToken = refreshToken!;
        using var userRequest = new HttpRequestMessage(HttpMethod.Get, UserEndpoint);
        userRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", validatedAccessToken);
        using var userResponse = await _http.SendAsync(userRequest,
            HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var userBody = await ReadBoundedAsync(userResponse, cancellationToken).ConfigureAwait(false);
        if (!userResponse.IsSuccessStatusCode)
            throw new InvalidOperationException(FormatHttpFailure(
                "GitHub identity verification", userResponse, userBody));
        var user = Deserialize<UserResponse>(userBody, "GitHub returned an invalid user profile.");
        ValidateUser(user);

        var now = _timeProvider.GetUtcNow();
        var credential = new GitHubAppUserCredential(
            clientId, user.Id, user.Login!, validatedAccessToken, validatedRefreshToken,
            now.AddSeconds(token.ExpiresIn), now.AddSeconds(token.RefreshTokenExpiresIn));

        return new GitHubAppAuthenticatedUser(user.Id, user.Login!, credential);
    }

    /// <summary>
    /// Exchanges a device-flow refresh token. GitHub invalidates the previous access
    /// and refresh tokens on success, so callers must persist the complete replacement pair.
    /// </summary>
    public async Task<GitHubAppUserCredential> RefreshUserCredentialAsync(
        GitHubAppUserCredential current,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (string.IsNullOrWhiteSpace(current.ClientId) ||
            current.ClientId.Length > 256 ||
            current.ClientId.Any(ch => char.IsControl(ch) || char.IsWhiteSpace(ch)) ||
            !IsSafeToken(current.RefreshToken))
            throw new InvalidDataException("The stored GitHub refresh credentials are incomplete.");

        using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = current.ClientId,
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = current.RefreshToken
            })
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await _http.SendAsync(request,
            HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var body = await ReadBoundedAsync(response, cancellationToken).ConfigureAwait(false);
        var token = Deserialize<TokenResponse>(body, "GitHub returned an invalid token refresh response.");

        if (string.Equals(token.Error, "bad_refresh_token", StringComparison.Ordinal))
            throw new GitHubRefreshTokenInvalidException();
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(FormatHttpFailure(
                "GitHub user-token refresh", response, body));
        if (!string.IsNullOrWhiteSpace(token.Error))
            throw new InvalidOperationException(FormatHttpFailure(
                "GitHub user-token refresh", response, body));

        if (!IsSafeToken(token.AccessToken) || !IsSafeToken(token.RefreshToken) ||
            token.ExpiresIn is < 60 or > 86400 ||
            token.RefreshTokenExpiresIn is < 3600 or > 31536000)
            throw new InvalidDataException("GitHub did not return a complete rotated token pair.");

        var now = _timeProvider.GetUtcNow();
        return current with
        {
            AccessToken = token.AccessToken!,
            RefreshToken = token.RefreshToken!,
            AccessTokenExpiresAt = now.AddSeconds(token.ExpiresIn),
            RefreshTokenExpiresAt = now.AddSeconds(token.RefreshTokenExpiresIn)
        };
    }

    /// <summary>Performs only GET /user and classifies authentication vs service/permission failures.</summary>
    public async Task<GitHubIdentityValidationResult> ValidateIdentityAsync(
        string accessToken,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, UserEndpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await _http.SendAsync(request,
            HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
            return new GitHubIdentityValidationResult(GitHubIdentityValidationStatus.Unauthorized);
        if (response.StatusCode == HttpStatusCode.Forbidden)
            return new GitHubIdentityValidationResult(GitHubIdentityValidationStatus.Forbidden);
        if ((int)response.StatusCode == 429 || (int)response.StatusCode >= 500)
            return new GitHubIdentityValidationResult(GitHubIdentityValidationStatus.TemporarilyUnavailable);
        if (!response.IsSuccessStatusCode)
            return new GitHubIdentityValidationResult(GitHubIdentityValidationStatus.TemporarilyUnavailable);

        var body = await ReadBoundedAsync(response, cancellationToken).ConfigureAwait(false);
        var user = Deserialize<UserResponse>(body, "GitHub returned an invalid user profile.");
        ValidateUser(user);
        return new GitHubIdentityValidationResult(
            GitHubIdentityValidationStatus.Valid, user.Id, user.Login);
    }

    private static string FormatHttpFailure(
        string operation,
        HttpResponseMessage response,
        string responseBody)
    {
        var requestUri = response.RequestMessage?.RequestUri;
        var details = new List<string>
        {
            operation + " failed.",
            "Endpoint: " + (requestUri is null
                ? "unknown"
                : requestUri.GetLeftPart(UriPartial.Path)),
            $"HTTP status: {(int)response.StatusCode} {response.ReasonPhrase}".Trim()
        };

        var recognizedJson = false;
        try
        {
            using var document = JsonDocument.Parse(responseBody);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                AddResponseField(document.RootElement, "error", "GitHub OAuth error", details, ref recognizedJson);
                AddResponseField(document.RootElement, "error_description", "GitHub explanation", details, ref recognizedJson);
                AddResponseField(document.RootElement, "message", "GitHub message", details, ref recognizedJson);
                AddResponseField(document.RootElement, "error_uri", "Error documentation", details, ref recognizedJson);
                AddResponseField(document.RootElement, "documentation_url", "GitHub documentation", details, ref recognizedJson);
            }
        }
        catch (JsonException)
        {
            // Gateways and proxies can return HTML or plain text rather than JSON.
        }

        if (!recognizedJson && !string.IsNullOrWhiteSpace(responseBody))
        {
            details.Add(responseBody.TrimStart().StartsWith('{') || responseBody.TrimStart().StartsWith('[')
                ? "Response body: JSON received, but raw JSON was omitted to avoid exposing credential fields."
                : "Response body: non-JSON content was omitted; use the request ID below when reporting the failure.");
        }

        if (response.Content.Headers.ContentType is { } contentType)
            details.Add("Content type: " + SanitizeDiagnosticText(contentType.ToString(), 256));
        if (response.Headers.TryGetValues("X-GitHub-Request-Id", out var requestIds))
            details.Add("GitHub request ID: " + SanitizeDiagnosticText(requestIds.FirstOrDefault() ?? "unavailable", 128));

        return string.Join(Environment.NewLine, details);
    }

    private static void AddResponseField(
        JsonElement root,
        string propertyName,
        string label,
        ICollection<string> details,
        ref bool recognized)
    {
        if (!root.TryGetProperty(propertyName, out var property) ||
            property.ValueKind != JsonValueKind.String)
            return;

        var value = property.GetString();
        if (string.IsNullOrWhiteSpace(value))
            return;

        details.Add(label + ": " + SanitizeDiagnosticText(value, 2048));
        recognized = true;
    }

    private static string SanitizeDiagnosticText(string value, int maximumLength)
    {
        var safe = new string(value.Where(character =>
            !char.IsControl(character) || character == (char)13 ||
            character == (char)10 || character == (char)9).ToArray());
        return safe.Length <= maximumLength
            ? safe
            : safe[..maximumLength] + " … (truncated)";
    }

    private static bool IsSafeToken(string? value) =>
        !string.IsNullOrEmpty(value) && value.Length <= 4096 &&
        value.All(ch => ch is >= '!' and <= '~');

    private static void ValidateUser(UserResponse user)
    {
        if (user.Id <= 0 || string.IsNullOrWhiteSpace(user.Login) || user.Login.Length > 39 ||
            user.Login.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch == '-')))
            throw new InvalidDataException("GitHub returned an invalid user identity.");
    }

    private static async Task<string> ReadBoundedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[4096];
        try
        {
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
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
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
        [property: JsonPropertyName("error")] string? Error,
        [property: JsonPropertyName("error_description")] string? ErrorDescription,
        [property: JsonPropertyName("error_uri")] string? ErrorUri,
        [property: JsonPropertyName("documentation_url")] string? DocumentationUrl,
        [property: JsonPropertyName("message")] string? Message);

    private sealed record UserResponse(
        [property: JsonPropertyName("id")] long Id,
        [property: JsonPropertyName("login")] string? Login);
}
