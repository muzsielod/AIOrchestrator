using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace AIOrchestrator.Infrastructure.GitHub;

public sealed record GitHubAppInstallation(
    long Id, string AccountLogin, string AccountType, string TargetType,
    string RepositorySelection, string MetadataPermission, string ContentsPermission);

public sealed record GitHubAppRepository(
    long Id, string Name, string FullName, bool IsPrivate,
    string? Description, string? DefaultBranch);

/// <summary>Read-only GitHub App installation and repository discovery using a user access token.</summary>
public sealed class GitHubAppRepositoryClient : IDisposable
{
    private const int MaximumResponseBytes = 1024 * 1024;
    private readonly HttpClient _http;

    public GitHubAppRepositoryClient(HttpMessageHandler? handler = null)
    {
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false }, true)
        { Timeout = TimeSpan.FromSeconds(20) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("AIOrchestrator/1.0");
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        _http.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2026-03-10");
    }

    public Task<IReadOnlyList<GitHubAppInstallation>> ListInstallationsPageAsync(
        string accessToken, int page, CancellationToken cancellationToken) =>
        GetPageAsync(accessToken, $"/user/installations?per_page=100&page={page}",
            "installations", ParseInstallation, cancellationToken);

    public Task<IReadOnlyList<GitHubAppRepository>> ListRepositoriesPageAsync(
        string accessToken, long installationId, int page, CancellationToken cancellationToken)
    {
        if (installationId <= 0) throw new ArgumentOutOfRangeException(nameof(installationId));
        return GetPageAsync(accessToken,
            $"/user/installations/{installationId}/repositories?per_page=100&page={page}",
            "repositories", ParseRepository, cancellationToken);
    }

    private async Task<IReadOnlyList<T>> GetPageAsync<T>(
        string accessToken, string path, string collectionName,
        Func<JsonElement, T> parse, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(accessToken) || accessToken.Length > 4096 ||
            accessToken.Any(ch => ch < '!' || ch > '~'))
            throw new InvalidDataException("The GitHub access token is invalid.");

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("https://api.github.com" + path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await _http.SendAsync(request,
            HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var body = await ReadBoundedAsync(response, cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new GitHubRepositoryUnauthorizedException();
        if (response.StatusCode == HttpStatusCode.Forbidden)
            throw new GitHubRepositoryAccessException();
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new GitHubRepositoryNotFoundException();
        if ((int)response.StatusCode == 429 || (int)response.StatusCode >= 500)
            throw new HttpRequestException($"GitHub repository discovery is temporarily unavailable (HTTP {(int)response.StatusCode}).");
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"GitHub repository discovery failed (HTTP {(int)response.StatusCode}).");

        using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 32 });
        if (!document.RootElement.TryGetProperty(collectionName, out var collection) ||
            collection.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("GitHub returned an unexpected repository discovery response.");

        var results = new List<T>();
        foreach (var item in collection.EnumerateArray())
        {
            if (results.Count >= 100)
                throw new InvalidDataException("GitHub returned more than 100 items on one page.");
            results.Add(parse(item));
        }
        return results;
    }

    private static GitHubAppInstallation ParseInstallation(JsonElement item)
    {
        var id = RequiredInt64(item, "id");
        if (!item.TryGetProperty("account", out var account) || account.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("GitHub returned an installation without an account.");
        var login = RequiredString(account, "login", 39);
        var accountType = OptionalString(account, "type", 32) ?? "Unknown";
        var targetType = OptionalString(item, "target_type", 32) ?? "Unknown";
        var selection = OptionalString(item, "repository_selection", 16) ?? "Unknown";
        var metadata = ReadPermission(item, "metadata");
        var contents = ReadPermission(item, "contents");
        return new GitHubAppInstallation(id, login, accountType, targetType, selection, metadata, contents);
    }

    private static GitHubAppRepository ParseRepository(JsonElement item)
    {
        var id = RequiredInt64(item, "id");
        var name = RequiredString(item, "name", 100);
        var fullName = RequiredString(item, "full_name", 300);
        if (!item.TryGetProperty("private", out var privateValue) ||
            privateValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("GitHub returned an invalid repository visibility flag.");
        var isPrivate = privateValue.GetBoolean();
        var description = OptionalString(item, "description", 1000);
        var defaultBranch = OptionalString(item, "default_branch", 255);
        return new GitHubAppRepository(id, name, fullName, isPrivate, description, defaultBranch);
    }

    private static string ReadPermission(JsonElement item, string permission)
    {
        if (!item.TryGetProperty("permissions", out var permissions) ||
            permissions.ValueKind != JsonValueKind.Object ||
            !permissions.TryGetProperty(permission, out var value) ||
            value.ValueKind != JsonValueKind.String)
            return "Not granted";
        return value.GetString() switch
        {
            "read" => "Read",
            "write" => "Write",
            "admin" => "Admin",
            _ => "Not granted"
        };
    }

    private static long RequiredInt64(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value) || !value.TryGetInt64(out var number) || number <= 0)
            throw new InvalidDataException($"GitHub returned an invalid {name}.");
        return number;
    }

    private static string RequiredString(JsonElement item, string name, int maximumLength)
    {
        var value = OptionalString(item, name, maximumLength);
        return !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidDataException($"GitHub returned an invalid {name}.");
    }

    private static string? OptionalString(JsonElement item, string name, int maximumLength)
    {
        if (!item.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"GitHub returned an invalid {name}.");
        var text = value.GetString();
        if (text is not null && (text.Length > maximumLength || text.Any(char.IsControl)))
            throw new InvalidDataException($"GitHub returned an invalid {name}.");
        return text;
    }

    private static async Task<string> ReadBoundedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        try
        {
            while (true)
            {
                var count = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (count == 0) break;
                if (output.Length + count > MaximumResponseBytes)
                    throw new InvalidDataException("GitHub returned an oversized discovery response.");
                await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
            }
            return Encoding.UTF8.GetString(output.ToArray());
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(buffer); }
    }

    public void Dispose() => _http.Dispose();
}

public sealed class GitHubRepositoryUnauthorizedException : Exception
{
    public GitHubRepositoryUnauthorizedException() : base("GitHub rejected the user access token. Validate or reconnect the GitHub account.") { }
}
public sealed class GitHubRepositoryAccessException : Exception
{
    public GitHubRepositoryAccessException() : base("GitHub denied access. Check the GitHub App installation and its Metadata: read permission.") { }
}
public sealed class GitHubRepositoryNotFoundException : Exception
{
    public GitHubRepositoryNotFoundException() : base("The GitHub installation or repository list was not found or is no longer accessible.") { }
}
