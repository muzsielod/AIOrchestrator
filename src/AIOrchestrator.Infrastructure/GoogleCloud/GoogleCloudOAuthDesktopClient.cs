using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AIOrchestrator.Core.Accounts;

namespace AIOrchestrator.Infrastructure.GoogleCloud;

/// <summary>
/// Google installed-desktop OAuth authorization-code flow using a system browser,
/// loopback callback, state validation, and PKCE S256. Only the refresh token and
/// public client ID are returned; access tokens remain transient.
/// </summary>
public sealed class GoogleCloudOAuthDesktopClient : IGoogleCloudOAuthClient, IDisposable
{
    private const string AuthorizationEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
    private const string TokenEndpoint = "https://oauth2.googleapis.com/token";
    private const string ReadOnlyScopes = "https://www.googleapis.com/auth/cloud-billing.readonly https://www.googleapis.com/auth/cloud-platform.read-only https://www.googleapis.com/auth/monitoring.read";
    private const int MaximumTokenResponseCharacters = 64 * 1024;
    private static readonly TimeSpan AuthorizationTimeout = TimeSpan.FromMinutes(3);
    private readonly HttpClient _httpClient;

    public GoogleCloudOAuthDesktopClient(HttpMessageHandler? handler = null)
    {
        _httpClient = new HttpClient(
            handler ?? new SocketsHttpHandler { AllowAutoRedirect = false },
            disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
    }

    public async Task<GoogleCloudOAuthCredentials> AuthorizeAsync(
        string clientId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        if (clientId.Length > 256 || !clientId.EndsWith(".apps.googleusercontent.com", StringComparison.Ordinal))
            throw new ArgumentException("A Google OAuth Desktop app client ID is required.", nameof(clientId));

        var port = GetAvailableLoopbackPort();
        var redirectUri = $"http://127.0.0.1:{port}";
        var codeVerifier = CreateBase64Url(RandomNumberGenerator.GetBytes(32));
        var codeChallenge = CreateBase64Url(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)));
        var state = CreateBase64Url(RandomNumberGenerator.GetBytes(32));

        var authorizationUri = new Uri(
            $"{AuthorizationEndpoint}?client_id={Uri.EscapeDataString(clientId)}" +
            $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
            "&response_type=code" +
            $"&scope={Uri.EscapeDataString(ReadOnlyScopes)}" +
            "&access_type=offline&prompt=consent" +
            $"&state={Uri.EscapeDataString(state)}" +
            $"&code_challenge={Uri.EscapeDataString(codeChallenge)}" +
            "&code_challenge_method=S256");

        using var listener = new HttpListener();
        listener.Prefixes.Add(redirectUri + "/");
        listener.Start();

        try
        {
            try
            {
                using var browser = Process.Start(new ProcessStartInfo(authorizationUri.AbsoluteUri)
                {
                    UseShellExecute = true
                });
            }
            catch (Exception)
            {
                throw new InvalidOperationException(
                    "The system browser could not be opened for Google authorization.");
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(AuthorizationTimeout);
            var context = await listener.GetContextAsync().WaitAsync(timeout.Token).ConfigureAwait(false);
            if (context.Request.HttpMethod != "GET" ||
                context.Request.Url?.AbsolutePath != "/" ||
                context.Request.RemoteEndPoint is null ||
                !IPAddress.IsLoopback(context.Request.RemoteEndPoint.Address))
            {
                await RespondAsync(context.Response, HttpStatusCode.BadRequest,
                    "The authorization callback was rejected. Return to AI Orchestrator.", cancellationToken)
                    .ConfigureAwait(false);
                throw new UnauthorizedAccessException("The Google OAuth callback did not originate from the expected loopback endpoint.");
            }

            var returnedState = context.Request.QueryString["state"];
            if (!FixedTimeEquals(state, returnedState))
            {
                await RespondAsync(context.Response, HttpStatusCode.BadRequest,
                    "The authorization response could not be verified. Return to AI Orchestrator.", cancellationToken)
                    .ConfigureAwait(false);
                throw new UnauthorizedAccessException("The Google OAuth state value did not match.");
            }

            var providerError = context.Request.QueryString["error"];
            var authorizationCode = context.Request.QueryString["code"];
            if (!string.IsNullOrWhiteSpace(providerError) || string.IsNullOrWhiteSpace(authorizationCode) ||
                authorizationCode.Length > 4096)
            {
                await RespondAsync(context.Response, HttpStatusCode.BadRequest,
                    "Google authorization was not completed. You may close this browser tab.", cancellationToken)
                    .ConfigureAwait(false);
                throw new InvalidOperationException("Google authorization was denied or did not return a valid code.");
            }

            await RespondAsync(context.Response, HttpStatusCode.OK,
                "Google authorization received. You may close this tab and return to AI Orchestrator.",
                cancellationToken).ConfigureAwait(false);

            var token = await ExchangeAuthorizationCodeAsync(
                clientId, authorizationCode, codeVerifier, redirectUri, cancellationToken)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(token.RefreshToken))
                throw new InvalidOperationException(
                    "Google did not issue an offline refresh token. Revoke the app's access in your Google Account and try connecting again.");

            return new GoogleCloudOAuthCredentials(clientId, token.RefreshToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Google authorization timed out. Start the connection again.");
        }
    }

    public async Task<string> GetAccessTokenAsync(
        GoogleCloudOAuthCredentials credentials,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = credentials.ClientId,
                ["refresh_token"] = credentials.RefreshToken,
                ["grant_type"] = "refresh_token"
            })
        };

        using var response = await _httpClient.SendAsync(request,
            HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var body = await ReadBoundedBodyAsync(response, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"Google access-token refresh failed with HTTP {(int)response.StatusCode}. Reconnect the read-only account if authorization has expired.");

        TokenResponse? token;
        try { token = JsonSerializer.Deserialize<TokenResponse>(body); }
        catch (JsonException) { throw new InvalidDataException("Google returned an invalid token response."); }

        if (string.IsNullOrWhiteSpace(token?.AccessToken))
            throw new InvalidDataException("Google did not return an access token.");
        return token.AccessToken;
    }

    private async Task<TokenResponse> ExchangeAuthorizationCodeAsync(
        string clientId,
        string code,
        string codeVerifier,
        string redirectUri,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["code"] = code,
                ["code_verifier"] = codeVerifier,
                ["grant_type"] = "authorization_code",
                ["redirect_uri"] = redirectUri
            })
        };

        using var response = await _httpClient.SendAsync(request,
            HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var body = await ReadBoundedBodyAsync(response, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"Google authorization-code exchange failed with HTTP {(int)response.StatusCode}.");

        try
        {
            return JsonSerializer.Deserialize<TokenResponse>(body)
                ?? throw new JsonException();
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Google returned an invalid token response.");
        }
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
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (buffer.Length + read > MaximumTokenResponseCharacters)
                throw new InvalidDataException("Google returned an oversized token response.");
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static async Task RespondAsync(
        HttpListenerResponse response,
        HttpStatusCode status,
        string message,
        CancellationToken cancellationToken)
    {
        var html = $"<!doctype html><html><head><meta charset=\"utf-8\"><title>AI Orchestrator</title></head>" +
                   $"<body><p>{message}</p></body></html>";
        var bytes = Encoding.UTF8.GetBytes(html);
        response.StatusCode = (int)status;
        response.ContentType = "text/html; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        response.Close();
    }

    private static int GetAvailableLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string CreateBase64Url(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool FixedTimeEquals(string expected, string? actual)
    {
        if (string.IsNullOrEmpty(actual) || actual.Length != expected.Length) return false;
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(actual));
    }

    public void Dispose() => _httpClient.Dispose();

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken);
}
