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

public sealed record GitHubRepositoryContentEntry(
    string Name, string Path, string Type, long Size, string Sha);

public sealed record GitHubRepositoryFile(
    string Name, string Path, string Sha, long Size, string TextContent);

public sealed class GitHubWorkflowDispatchValidationException : InvalidOperationException
{
    public GitHubWorkflowDispatchValidationException() : base("GitHub rejected the workflow dispatch request. Confirm the workflow has a workflow_dispatch trigger and the selected ref exists.") { }
}

public sealed record GitHubPullRequestCreationResult(
    int Number, string HtmlUrl, string Title, string HeadBranch, string BaseBranch);

/// <summary>GitHub App repository discovery, browsing, and approval-gated pull request creation using a user access token.</summary>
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

    /// <summary>
    /// Creates a pull request in the explicitly selected repository. This is the only
    /// remote write in this milestone and must be preceded by an exact one-use approval.
    /// </summary>
    public async Task<GitHubPullRequestCreationResult> CreatePullRequestAsync(
        string accessToken,
        string repositoryFullName,
        string title,
        string headBranch,
        string baseBranch,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(accessToken) || accessToken.Length > 4096 ||
            accessToken.Any(ch => ch < '!' || ch > '~'))
            throw new InvalidDataException("The GitHub access token is invalid.");
        if (string.IsNullOrWhiteSpace(repositoryFullName) || repositoryFullName.Length > 300)
            throw new ArgumentException("Repository full name is invalid.", nameof(repositoryFullName));
        var repositoryParts = repositoryFullName.Split('/');
        if (repositoryParts.Length != 2 || repositoryParts.Any(part =>
                string.IsNullOrWhiteSpace(part) || part.Length > 100 ||
                !part.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.')))
            throw new ArgumentException("Repository full name must be a valid owner/repository identifier.", nameof(repositoryFullName));
        if (string.IsNullOrWhiteSpace(title) || title.Length > 256 || title.Any(char.IsControl))
            throw new ArgumentException("Pull request title is invalid.", nameof(title));
        ValidateBranchName(headBranch, nameof(headBranch));
        ValidateBranchName(baseBranch, nameof(baseBranch));

        var path = $"/repos/{Uri.EscapeDataString(repositoryParts[0])}/{Uri.EscapeDataString(repositoryParts[1])}/pulls";
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("https://api.github.com" + path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = new StringContent(
            JsonSerializer.Serialize(new { title, head = headBranch, @base = baseBranch }),
            Encoding.UTF8, "application/json");

        using var response = await _http.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var body = await ReadBoundedAsync(response, cancellationToken, 128 * 1024).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new GitHubRepositoryUnauthorizedException();
        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            if (response.Headers.RetryAfter is not null ||
                (response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) &&
                 remaining.Any(value => value == "0")))
                throw new HttpRequestException("GitHub rate-limited the pull request request. The one-use approval was consumed; inspect the repository before requesting another attempt.");
            throw new GitHubRepositoryWritePermissionException();
        }
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new GitHubRepositoryNotFoundException();
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
            throw new GitHubPullRequestValidationException();
        if ((int)response.StatusCode == 429 || (int)response.StatusCode >= 500)
            throw new HttpRequestException($"GitHub pull request creation is temporarily unavailable (HTTP {(int)response.StatusCode}). The one-use approval was consumed; inspect the repository before requesting another attempt.");
        if (response.StatusCode != HttpStatusCode.Created)
            throw new InvalidOperationException($"GitHub pull request creation failed (HTTP {(int)response.StatusCode}).");

        using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
        var root = document.RootElement;
        if (!root.TryGetProperty("number", out var numberValue) ||
            !numberValue.TryGetInt32(out var number) || number <= 0)
            throw new InvalidDataException("GitHub returned an invalid pull request number.");
        var htmlUrl = RequiredString(root, "html_url", 2048);
        if (!Uri.TryCreate(htmlUrl, UriKind.Absolute, out var uri))
            throw new InvalidDataException("GitHub returned an invalid pull request URL.");
        var expectedPath = $"/{repositoryParts[0]}/{repositoryParts[1]}/pull/{number}";
        if (uri.Scheme != Uri.UriSchemeHttps ||
            !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) ||
            uri.UserInfo.Length != 0 || !string.Equals(uri.AbsolutePath, expectedPath, StringComparison.Ordinal))
            throw new InvalidDataException("GitHub returned an unexpected pull request URL.");

        var returnedTitle = RequiredString(root, "title", 256);
        var head = root.TryGetProperty("head", out var headValue) &&
            headValue.ValueKind == JsonValueKind.Object
            ? RequiredString(headValue, "ref", 255)
            : throw new InvalidDataException("GitHub returned no pull request head branch.");
        var baseRef = root.TryGetProperty("base", out var baseValue) &&
            baseValue.ValueKind == JsonValueKind.Object
            ? RequiredString(baseValue, "ref", 255)
            : throw new InvalidDataException("GitHub returned no pull request base branch.");

        if (!string.Equals(returnedTitle, title, StringComparison.Ordinal) ||
            !string.Equals(head, headBranch, StringComparison.Ordinal) ||
            !string.Equals(baseRef, baseBranch, StringComparison.Ordinal))
            throw new InvalidDataException("GitHub returned pull request metadata that did not match the approved request.");

        return new GitHubPullRequestCreationResult(number, uri.AbsoluteUri, returnedTitle, head, baseRef);
    }


    /// <summary>
    /// Dispatches a workflow by its file name to one explicitly selected branch or tag.
    /// The caller must consume a one-use approval before invoking this remote write.
    /// </summary>
    public async Task DispatchWorkflowAsync(
        string accessToken,
        string repositoryFullName,
        string workflowFile,
        string gitRef,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(accessToken) || accessToken.Length > 4096 ||
            accessToken.Any(ch => ch < '!' || ch > '~'))
            throw new InvalidDataException("The GitHub access token is invalid.");
        var repositoryParts = ValidateRepositoryFullName(repositoryFullName);
        var workflowName = ValidateWorkflowFile(workflowFile);
        ValidateBranchName(gitRef, nameof(gitRef));

        var path = $"/repos/{Uri.EscapeDataString(repositoryParts[0])}/{Uri.EscapeDataString(repositoryParts[1])}/actions/workflows/{Uri.EscapeDataString(workflowName)}/dispatches";
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("https://api.github.com" + path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = new StringContent(
            JsonSerializer.Serialize(new { @ref = gitRef }),
            Encoding.UTF8, "application/json");

        using var response = await _http.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new GitHubRepositoryUnauthorizedException();
        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            if (response.Headers.RetryAfter is not null ||
                (response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) &&
                 remaining.Any(value => value == "0")))
                throw new HttpRequestException("GitHub rate-limited the workflow dispatch request. The one-use approval was consumed; inspect Actions before requesting another attempt.");
            throw new GitHubRepositoryWritePermissionException();
        }
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new GitHubRepositoryNotFoundException();
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
            throw new GitHubWorkflowDispatchValidationException();
        if ((int)response.StatusCode == 429 || (int)response.StatusCode >= 500)
            throw new HttpRequestException($"GitHub workflow dispatch is temporarily unavailable (HTTP {(int)response.StatusCode}). The one-use approval was consumed; inspect Actions before requesting another attempt.");
        if (response.StatusCode != HttpStatusCode.NoContent)
            throw new InvalidOperationException($"GitHub workflow dispatch failed (HTTP {(int)response.StatusCode}).");
    }

    private static string[] ValidateRepositoryFullName(string? repositoryFullName)
    {
        if (string.IsNullOrWhiteSpace(repositoryFullName) || repositoryFullName.Length > 300)
            throw new ArgumentException("Repository full name is invalid.", nameof(repositoryFullName));
        var parts = repositoryFullName.Split('/');
        if (parts.Length != 2 || parts.Any(part =>
                string.IsNullOrWhiteSpace(part) || part.Length > 100 ||
                !part.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.')))
            throw new ArgumentException("Repository full name must be a valid owner/repository identifier.", nameof(repositoryFullName));
        return parts;
    }

    private static string ValidateWorkflowFile(string? workflowFile)
    {
        const string prefix = ".github/workflows/";
        if (string.IsNullOrWhiteSpace(workflowFile) ||
            !workflowFile.StartsWith(prefix, StringComparison.Ordinal) ||
            workflowFile.Length > 200)
            throw new ArgumentException("Use a workflow file under .github/workflows/.", nameof(workflowFile));
        var fileName = workflowFile[prefix.Length..];
        if (fileName.Contains('/') || fileName.Contains('\\') ||
            !(fileName.EndsWith(".yml", StringComparison.OrdinalIgnoreCase) ||
              fileName.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)) ||
            fileName.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.')) ||
            fileName.StartsWith(".", StringComparison.Ordinal) ||
            fileName.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException("Workflow must be a single .yml or .yaml file directly under .github/workflows/.", nameof(workflowFile));
        return fileName;
    }

    private static void ValidateBranchName(string? branchName, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(branchName) || branchName.Length > 255 ||
            branchName.StartsWith("-", StringComparison.Ordinal) ||
            branchName.EndsWith("/", StringComparison.Ordinal) ||
            branchName.EndsWith(".", StringComparison.Ordinal) ||
            branchName.Contains("..", StringComparison.Ordinal) ||
            branchName.Contains("//", StringComparison.Ordinal) ||
            branchName.Contains("@{", StringComparison.Ordinal) ||
            branchName.Split('/').Any(part => string.IsNullOrEmpty(part) ||
                part.StartsWith(".", StringComparison.Ordinal) ||
                part.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)) ||
            branchName.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.' or '/')))
            throw new ArgumentException("Branch name is invalid or contains unsupported characters.", parameterName);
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
            throw new GitHubRepositoryUnauthorizedException(
                FormatGitHubApiFailure("GitHub repository authentication", response, body));
        if (response.StatusCode == HttpStatusCode.Forbidden)
            throw new GitHubRepositoryAccessException(
                FormatGitHubApiFailure("GitHub repository authorization", response, body));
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

    public async Task<IReadOnlyList<GitHubRepositoryContentEntry>> ListRepositoryDirectoryAsync(
        string accessToken, string repositoryFullName, string path, CancellationToken cancellationToken)
    {
        var requestPath = BuildContentsApiPath(repositoryFullName, path);
        var body = await GetJsonBodyAsync(accessToken, requestPath, 512 * 1024, cancellationToken)
            .ConfigureAwait(false);
        using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 32 });
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The selected GitHub path is not a directory.");

        var results = new List<GitHubRepositoryContentEntry>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (results.Count >= 100)
                throw new InvalidDataException("GitHub returned more than 100 directory entries.");
            var name = RequiredString(item, "name", 255);
            var entryPath = RequiredString(item, "path", 1024);
            var type = RequiredString(item, "type", 16);
            if (type is not ("file" or "dir"))
                continue;
            var size = RequiredInt64AllowZero(item, "size");
            var sha = RequiredString(item, "sha", 64);
            results.Add(new GitHubRepositoryContentEntry(name, entryPath, type, size, sha));
        }
        return results.OrderBy(item => item.Type == "dir" ? 0 : 1)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public async Task<GitHubRepositoryFile> ReadRepositoryFileAsync(
        string accessToken, string repositoryFullName, string path, CancellationToken cancellationToken)
    {
        var requestPath = BuildContentsApiPath(repositoryFullName, path);
        var body = await GetJsonBodyAsync(accessToken, requestPath, 512 * 1024, cancellationToken)
            .ConfigureAwait(false);
        using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
        var item = document.RootElement;
        if (RequiredString(item, "type", 16) != "file")
            throw new InvalidDataException("The selected GitHub path is not a file.");

        var name = RequiredString(item, "name", 255);
        var returnedPath = RequiredString(item, "path", 1024);
        var sha = RequiredString(item, "sha", 64);
        var size = RequiredInt64AllowZero(item, "size");
        if (size > 256 * 1024)
            throw new InvalidDataException("This file exceeds the 256 KiB preview limit.");
        if (OptionalString(item, "encoding", 16) != "base64")
            throw new InvalidDataException("GitHub did not return a supported base64 text-file representation.");
        var encoded = OptionalString(item, "content", 400 * 1024)
            ?? throw new InvalidDataException("GitHub did not return file content.");
        var compact = string.Concat(encoded.Where(ch => !char.IsWhiteSpace(ch)));
        byte[] bytes;
        try { bytes = Convert.FromBase64String(compact); }
        catch (FormatException) { throw new InvalidDataException("GitHub returned malformed file content."); }
        if (bytes.Length > 256 * 1024 || bytes.LongLength != size)
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
            throw new InvalidDataException("GitHub returned file content with an unexpected size.");
        }

        try
        {
            if (bytes.AsSpan().Contains((byte)0))
                throw new InvalidDataException("Binary files cannot be previewed in the text browser.");
            string text;
            try { text = new UTF8Encoding(false, true).GetString(bytes); }
            catch (DecoderFallbackException)
            { throw new InvalidDataException("Only valid UTF-8 text files can be previewed."); }
            if (text.Any(character => char.IsControl(character) && character is not ('\r' or '\n' or '\t')))
                throw new InvalidDataException("Text files containing unsupported control characters cannot be previewed.");
            return new GitHubRepositoryFile(name, returnedPath, sha, size, text);
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
    }

    private async Task<string> GetJsonBodyAsync(
        string accessToken, string path, int maximumBytes, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(accessToken) || accessToken.Length > 4096 ||
            accessToken.Any(ch => ch < '!' || ch > '~'))
            throw new InvalidDataException("The GitHub access token is invalid.");

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("https://api.github.com" + path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await _http.SendAsync(request,
            HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var body = await ReadBoundedAsync(response, cancellationToken, maximumBytes).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new GitHubRepositoryUnauthorizedException(
                FormatGitHubApiFailure("GitHub repository authentication", response, body));
        if (response.StatusCode == HttpStatusCode.Forbidden)
            throw new GitHubRepositoryAccessException(
                FormatGitHubApiFailure("GitHub repository authorization", response, body));
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new GitHubRepositoryNotFoundException();
        if ((int)response.StatusCode == 429 || (int)response.StatusCode >= 500)
            throw new HttpRequestException($"GitHub repository browsing is temporarily unavailable (HTTP {(int)response.StatusCode}).");
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"GitHub repository browsing failed (HTTP {(int)response.StatusCode}).");
        return body;
    }

    private static string FormatGitHubApiFailure(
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

        try
        {
            using var document = JsonDocument.Parse(responseBody);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                AddGitHubErrorField(document.RootElement, "message", "GitHub message", details);
                AddGitHubErrorField(document.RootElement, "documentation_url", "GitHub documentation", details);
            }
        }
        catch (JsonException)
        {
            if (!string.IsNullOrWhiteSpace(responseBody))
                details.Add("GitHub returned a non-JSON error body; raw content was omitted.");
        }

        if (response.Headers.TryGetValues("X-GitHub-Request-Id", out var requestIds))
            details.Add("GitHub request ID: " + SanitizeGitHubErrorText(requestIds.FirstOrDefault() ?? "unavailable", 128));
        if (response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining))
            details.Add("Rate-limit remaining: " + SanitizeGitHubErrorText(remaining.FirstOrDefault() ?? "unknown", 32));
        if (response.Headers.RetryAfter is { } retryAfter)
            details.Add("Retry-After: " + (retryAfter.Delta?.ToString() ?? retryAfter.Date?.ToString("O") ?? "present"));

        return string.Join(Environment.NewLine, details);
    }

    private static void AddGitHubErrorField(
        JsonElement root,
        string propertyName,
        string label,
        ICollection<string> details)
    {
        if (root.TryGetProperty(propertyName, out var property) &&
            property.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(property.GetString()))
            details.Add(label + ": " + SanitizeGitHubErrorText(property.GetString()!, 2048));
    }

    private static string SanitizeGitHubErrorText(string value, int maximumLength)
    {
        var safe = new string(value.Where(character =>
            !char.IsControl(character) || character == (char)13 ||
            character == (char)10 || character == (char)9).ToArray());
        return safe.Length <= maximumLength
            ? safe
            : safe[..maximumLength] + " … (truncated)";
    }

    private static string BuildContentsApiPath(string repositoryFullName, string path)
    {
        if (string.IsNullOrWhiteSpace(repositoryFullName) || repositoryFullName.Length > 300 ||
            repositoryFullName.Any(char.IsControl))
            throw new ArgumentException("Repository full name is invalid.", nameof(repositoryFullName));
        var repositoryParts = repositoryFullName.Split('/');
        if (repositoryParts.Length != 2 ||
            repositoryParts.Any(part => string.IsNullOrWhiteSpace(part) || part is "." or ".."))
            throw new ArgumentException("Repository full name must be owner/repository.", nameof(repositoryFullName));

        var result = $"/repos/{Uri.EscapeDataString(repositoryParts[0])}/{Uri.EscapeDataString(repositoryParts[1])}/contents";
        if (string.IsNullOrEmpty(path)) return result;
        if (path.Length > 1024 || path.StartsWith("/", StringComparison.Ordinal) ||
            path.Contains('\\') || path.Any(char.IsControl))
            throw new ArgumentException("Repository path is invalid.", nameof(path));
        var segments = path.Split('/');
        if (segments.Any(segment => string.IsNullOrWhiteSpace(segment) || segment is "." or ".."))
            throw new ArgumentException("Repository path contains an invalid segment.", nameof(path));
        return result + "/" + string.Join("/", segments.Select(Uri.EscapeDataString));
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

    private static long RequiredInt64AllowZero(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value) || !value.TryGetInt64(out var number) || number < 0)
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

    private static async Task<string> ReadBoundedAsync(HttpResponseMessage response, CancellationToken cancellationToken, int maximumBytes = MaximumResponseBytes)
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
                if (output.Length + count > maximumBytes)
                    throw new InvalidDataException("GitHub returned an oversized response.");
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
    public GitHubRepositoryUnauthorizedException(string? diagnostic = null)
        : base("GitHub rejected the user access token. Validate or reconnect the GitHub account." +
            (string.IsNullOrWhiteSpace(diagnostic) ? string.Empty : Environment.NewLine + diagnostic)) { }
}
public sealed class GitHubRepositoryAccessException : Exception
{
    public GitHubRepositoryAccessException(string? diagnostic = null)
        : base("GitHub denied access. Check the GitHub App installation, the requested repository scope, and the authenticated user's own repository access." +
            (string.IsNullOrWhiteSpace(diagnostic) ? string.Empty : Environment.NewLine + diagnostic)) { }
}
public sealed class GitHubRepositoryNotFoundException : Exception
{
    public GitHubRepositoryNotFoundException() : base("The GitHub installation or repository list was not found or is no longer accessible.") { }
}

public sealed class GitHubRepositoryWritePermissionException : Exception
{
    public GitHubRepositoryWritePermissionException()
        : base("GitHub denied the pull request write. The one-use approval was consumed. Verify the authenticated user has write access to the source repository and that the GitHub App has Pull requests: write; approve any installation permission change in GitHub, then request a new approval.") { }
}

public sealed class GitHubPullRequestValidationException : Exception
{
    public GitHubPullRequestValidationException()
        : base("GitHub rejected the pull request details. Check that the source and base branches exist and that an equivalent open pull request does not already exist. The one-use approval was consumed; inspect the repository before requesting another attempt.") { }
}
