using System.Net;
using System.Text;
using AIOrchestrator.Infrastructure.GitHub;
using Xunit;

namespace AIOrchestrator.Core.Tests.Accounts;

public sealed class GitHubAppRepositoryClientTests
{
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

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
