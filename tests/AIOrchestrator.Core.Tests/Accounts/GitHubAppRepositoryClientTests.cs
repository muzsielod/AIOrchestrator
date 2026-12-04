using System.Net;
using System.Text;
using AIOrchestrator.Infrastructure.GitHub;
using Xunit;

namespace AIOrchestrator.Core.Tests.Accounts;

public sealed class GitHubAppRepositoryClientTests
{
    [Fact]
    public async Task CreatesPullRequestOnlyThroughTheExpectedAuthenticatedWriteEndpoint()
    {
        HttpMethod? capturedMethod = null;
        Uri? capturedUri = null;
        string? capturedToken = null;
        string? capturedBody = null;
        using var client = new GitHubAppRepositoryClient(new StubHandler(request =>
        {
            capturedMethod = request.Method;
            capturedUri = request.RequestUri;
            capturedToken = request.Headers.Authorization?.Parameter;
            capturedBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return Json(HttpStatusCode.Created, """
                {
                  "number": 42,
                  "html_url": "https://github.com/example-org/project/pull/42",
                  "title": "Add feature",
                  "head": { "ref": "feature/approved" },
                  "base": { "ref": "main" }
                }
                """);
        }));

        var result = await client.CreatePullRequestAsync(
            "valid-token", "example-org/project", "Add feature",
            "feature/approved", "main", CancellationToken.None);

        Assert.Equal(42, result.Number);
        Assert.Equal("https://github.com/example-org/project/pull/42", result.HtmlUrl);
        Assert.Equal(HttpMethod.Post, capturedMethod);
        Assert.Equal("/repos/example-org/project/pulls", capturedUri!.AbsolutePath);
        Assert.Equal("valid-token", capturedToken);
        using var body = System.Text.Json.JsonDocument.Parse(capturedBody!);
        Assert.Equal("Add feature", body.RootElement.GetProperty("title").GetString());
        Assert.Equal("feature/approved", body.RootElement.GetProperty("head").GetString());
        Assert.Equal("main", body.RootElement.GetProperty("base").GetString());
    }

    [Fact]
    public async Task PullRequestWriteRequiresExplicitGitHubAppPermission()
    {
        using var client = new GitHubAppRepositoryClient(new StubHandler(_ =>
            Json(HttpStatusCode.Forbidden, """{"message":"Resource not accessible by integration"}""")));
        await Assert.ThrowsAsync<GitHubRepositoryWritePermissionException>(() =>
            client.CreatePullRequestAsync("valid-token", "example-org/project", "Add feature",
                "feature/approved", "main", CancellationToken.None));
    }

    [Fact]
    public async Task InvalidPullRequestBranchIsRejectedBeforeNetworkRequest()
    {
        using var client = new GitHubAppRepositoryClient(new StubHandler(_ =>
            throw new InvalidOperationException("Network must not be called.")));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.CreatePullRequestAsync("valid-token", "example-org/project", "Add feature",
                "--upload-pack", "main", CancellationToken.None));
    }

    [Fact]
    public async Task ListsOnlyInstallationsAccessibleToUserTokenAndParsesReadPermissions()
    {
        HttpRequestMessage? captured = null;
        using var client = new GitHubAppRepositoryClient(new StubHandler(request =>
        {
            captured = request;
            return Json(HttpStatusCode.OK, """
                {
                  "total_count": 1,
                  "installations": [{
                    "id": 123,
                    "account": {"login": "example-org", "type": "Organization"},
                    "target_type": "Organization",
                    "repository_selection": "selected",
                    "permissions": {"metadata": "read", "contents": "read"}
                  }]
                }
                """);
        }));

        var results = await client.ListInstallationsPageAsync("valid-token", 2, CancellationToken.None);

        var installation = Assert.Single(results);
        Assert.Equal(123, installation.Id);
        Assert.Equal("example-org", installation.AccountLogin);
        Assert.Equal("Organization", installation.AccountType);
        Assert.Equal("Read", installation.MetadataPermission);
        Assert.Equal("Read", installation.ContentsPermission);
        Assert.Equal(HttpMethod.Get, captured!.Method);
        Assert.Equal("/user/installations", captured.RequestUri!.AbsolutePath);
        Assert.Equal("per_page=100&page=2", captured.RequestUri.Query.TrimStart('?'));
        Assert.Equal("valid-token", captured.Headers.Authorization!.Parameter);
    }

    [Fact]
    public async Task ListsOnlyRepositoriesAvailableToInstallationAndParsesPrivateFlag()
    {
        HttpRequestMessage? captured = null;
        using var client = new GitHubAppRepositoryClient(new StubHandler(request =>
        {
            captured = request;
            return Json(HttpStatusCode.OK, """
                {
                  "total_count": 1,
                  "repositories": [{
                    "id": 456,
                    "name": "private-project",
                    "full_name": "example-org/private-project",
                    "private": true,
                    "description": "Internal source",
                    "default_branch": "main"
                  }]
                }
                """);
        }));

        var results = await client.ListRepositoriesPageAsync("valid-token", 123, 1, CancellationToken.None);

        var repository = Assert.Single(results);
        Assert.Equal(456, repository.Id);
        Assert.Equal("example-org/private-project", repository.FullName);
        Assert.True(repository.IsPrivate);
        Assert.Equal("main", repository.DefaultBranch);
        Assert.Equal("/user/installations/123/repositories", captured!.RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task RejectsNonPositiveInstallationIdsBeforeNetworkRequest()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("Network must not be called."));
        using var client = new GitHubAppRepositoryClient(handler);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            client.ListRepositoriesPageAsync("valid-token", 0, 1, CancellationToken.None));
    }

    [Fact]
    public async Task ForbiddenResponseIsClassifiedAsAccessRestriction()
    {
        using var client = new GitHubAppRepositoryClient(new StubHandler(_ => Json(HttpStatusCode.Forbidden, "{}")));
        await Assert.ThrowsAsync<GitHubRepositoryAccessException>(() =>
            client.ListInstallationsPageAsync("valid-token", 1, CancellationToken.None));
    }

    [Fact]
    public async Task UnauthorizedResponseIsClassifiedSeparately()
    {
        using var client = new GitHubAppRepositoryClient(new StubHandler(_ => Json(HttpStatusCode.Unauthorized, "{}")));
        await Assert.ThrowsAsync<GitHubRepositoryUnauthorizedException>(() =>
            client.ListInstallationsPageAsync("valid-token", 1, CancellationToken.None));
    }

    [Fact]
    public async Task ForbiddenInstallationDiscoveryIncludesGitHubPermissionMessageAndRequestId()
    {
        var response = Json(HttpStatusCode.Forbidden, """
            {
                "message": "Resource not accessible by integration",
                "documentation_url": "https://docs.github.com/rest/apps/installations"
            }
            """);
        response.Headers.TryAddWithoutValidation("X-GitHub-Request-Id", "REQ403");
        using var client = new GitHubAppRepositoryClient(new StubHandler(_ => response));

        var exception = await Assert.ThrowsAsync<GitHubRepositoryAccessException>(() =>
            client.ListInstallationsPageAsync("secret-token-do-not-display", 1, CancellationToken.None));

        Assert.Contains("HTTP status: 403 Forbidden", exception.Message);
        Assert.Contains("Resource not accessible by integration", exception.Message);
        Assert.Contains("GitHub request ID: REQ403", exception.Message);
        Assert.DoesNotContain("secret-token-do-not-display", exception.Message);
    }

    [Fact]
    public async Task UnauthorizedInstallationDiscoveryIncludesGitHubMessageWithoutToken()
    {
        var response = Json(HttpStatusCode.Unauthorized, """
            {"message":"Bad credentials"}
            """);
        response.Headers.TryAddWithoutValidation("X-GitHub-Request-Id", "REQ401");
        using var client = new GitHubAppRepositoryClient(new StubHandler(_ => response));

        var exception = await Assert.ThrowsAsync<GitHubRepositoryUnauthorizedException>(() =>
            client.ListInstallationsPageAsync("secret-token-do-not-display", 1, CancellationToken.None));

        Assert.Contains("HTTP status: 401 Unauthorized", exception.Message);
        Assert.Contains("GitHub message: Bad credentials", exception.Message);
        Assert.Contains("GitHub request ID: REQ401", exception.Message);
        Assert.DoesNotContain("secret-token-do-not-display", exception.Message);
    }

    [Fact]
    public async Task InvalidRepositoryVisibilityFailsClosed()
    {
        using var client = new GitHubAppRepositoryClient(new StubHandler(_ => Json(HttpStatusCode.OK, """
            {"repositories":[{"id":456,"name":"repo","full_name":"org/repo"}]}
            """)));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.ListRepositoriesPageAsync("valid-token", 123, 1, CancellationToken.None));
    }

    [Fact]
    public async Task InvalidAccessTokenIsRejectedBeforeNetworkRequest()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("Network must not be called."));
        using var client = new GitHubAppRepositoryClient(handler);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.ListInstallationsPageAsync("bad\ntoken", 1, CancellationToken.None));
    }


    [Fact]
    public async Task DispatchesOneWorkflowRefUsingActionsEndpointAndNoInputs()
    {
        HttpMethod? capturedMethod = null;
        string? capturedPath = null;
        string? capturedToken = null;
        string? capturedBody = null;
        using var client = new GitHubAppRepositoryClient(new StubHandler(request =>
        {
            capturedMethod = request.Method;
            capturedPath = request.RequestUri!.AbsolutePath;
            capturedToken = request.Headers.Authorization?.Parameter;
            capturedBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }));

        await client.DispatchWorkflowAsync("valid-token", "example-org/project",
            ".github/workflows/ci.yml", "feature/dispatch", CancellationToken.None);

        Assert.Equal(HttpMethod.Post, capturedMethod);
        Assert.Equal("/repos/example-org/project/actions/workflows/ci.yml/dispatches", capturedPath);
        Assert.Equal("valid-token", capturedToken);
        using var body = System.Text.Json.JsonDocument.Parse(capturedBody!);
        Assert.Equal("feature/dispatch", body.RootElement.GetProperty("ref").GetString());
        Assert.Single(body.RootElement.EnumerateObject());
    }

    [Fact]
    public async Task WorkflowDispatchRequiresActionsWritePermission()
    {
        using var client = new GitHubAppRepositoryClient(new StubHandler(_ =>
            Json(HttpStatusCode.Forbidden, """{"message":"Resource not accessible by integration"}""")));
        await Assert.ThrowsAsync<GitHubRepositoryWritePermissionException>(() =>
            client.DispatchWorkflowAsync("valid-token", "example-org/project",
                ".github/workflows/ci.yml", "main", CancellationToken.None));
    }

    [Theory]
    [InlineData("../workflow.yml", "main")]
    [InlineData(".github/workflows/nested/ci.yml", "main")]
    [InlineData(".github/workflows/ci.txt", "main")]
    [InlineData(".github/workflows/ci.yml", "../main")]
    [InlineData(".github/workflows/ci.yml", "-main")]
    public async Task InvalidWorkflowOrRefIsRejectedBeforeNetworkRequest(string workflow, string gitRef)
    {
        using var client = new GitHubAppRepositoryClient(new StubHandler(_ =>
            throw new InvalidOperationException("Network must not be called.")));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.DispatchWorkflowAsync("valid-token", "example-org/project",
                workflow, gitRef, CancellationToken.None));
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
