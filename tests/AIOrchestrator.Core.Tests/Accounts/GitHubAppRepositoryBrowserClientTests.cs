using System.Net;
using System.Text;
using AIOrchestrator.Infrastructure.GitHub;
using Xunit;

namespace AIOrchestrator.Core.Tests.Accounts;

public sealed class GitHubAppRepositoryBrowserClientTests
{
    [Fact]
    public async Task DirectoryListingUsesEncodedReadOnlyContentsEndpoint()
    {
        HttpRequestMessage? captured = null;
        using var client = new GitHubAppRepositoryClient(new StubHandler(request =>
        {
            captured = request;
            return Json(HttpStatusCode.OK, """
                [
                  {"name":"docs","path":"src/docs","type":"dir","size":0,"sha":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"},
                  {"name":"README.md","path":"src/README.md","type":"file","size":12,"sha":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"}
                ]
                """);
        }));

        var entries = await client.ListRepositoryDirectoryAsync(
            "valid-token", "example-org/project", "src/Hello World", CancellationToken.None);

        Assert.Equal(2, entries.Count);
        Assert.Equal("dir", entries[0].Type);
        Assert.Equal("README.md", entries[1].Name);
        Assert.Equal(HttpMethod.Get, captured!.Method);
        Assert.Equal("/repos/example-org/project/contents/src/Hello%20World", captured.RequestUri!.AbsolutePath);
        Assert.Equal("valid-token", captured.Headers.Authorization!.Parameter);
    }

    [Fact]
    public async Task ReadsBoundedUtf8TextFileWithoutExecutingIt()
    {
        const string text = "hello\nworld\n";
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        using var client = new GitHubAppRepositoryClient(new StubHandler(_ => Json(HttpStatusCode.OK,
            $$"""
            {
              "name":"README.md",
              "path":"README.md",
              "type":"file",
              "size":{{Encoding.UTF8.GetByteCount(text)}},
              "sha":"cccccccccccccccccccccccccccccccccccccccc",
              "encoding":"base64",
              "content":"{{encoded}}"
            }
            """)));

        var file = await client.ReadRepositoryFileAsync(
            "valid-token", "example-org/project", "README.md", CancellationToken.None);

        Assert.Equal(text, file.TextContent);
        Assert.Equal("README.md", file.Path);
        Assert.Equal(Encoding.UTF8.GetByteCount(text), file.Size);
    }

    [Fact]
    public async Task RejectsBinaryContentContainingNullBytes()
    {
        var encoded = Convert.ToBase64String([0, 1, 2, 3]);
        using var client = new GitHubAppRepositoryClient(new StubHandler(_ => Json(HttpStatusCode.OK,
            $$"""
            {
              "name":"blob.bin","path":"blob.bin","type":"file","size":4,
              "sha":"dddddddddddddddddddddddddddddddddddddddd",
              "encoding":"base64","content":"{{encoded}}"
            }
            """)));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.ReadRepositoryFileAsync("valid-token", "example-org/project", "blob.bin", CancellationToken.None));
    }

    [Fact]
    public async Task RejectsOversizedFileBeforeDecodingContent()
    {
        using var client = new GitHubAppRepositoryClient(new StubHandler(_ => Json(HttpStatusCode.OK, """
            {
              "name":"large.txt","path":"large.txt","type":"file","size":262145,
              "sha":"eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee",
              "encoding":"base64","content":""
            }
            """)));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.ReadRepositoryFileAsync("valid-token", "example-org/project", "large.txt", CancellationToken.None));
    }

    [Fact]
    public async Task RejectsTraversalPathBeforeNetworkRequest()
    {
        using var client = new GitHubAppRepositoryClient(
            new StubHandler(_ => throw new InvalidOperationException("Network must not be called.")));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.ListRepositoryDirectoryAsync("valid-token", "example-org/project", "../secrets", CancellationToken.None));
    }

    [Fact]
    public async Task EmptyTextFileIsSupported()
    {
        using var client = new GitHubAppRepositoryClient(new StubHandler(_ => Json(HttpStatusCode.OK, """
            {
              "name":"empty.txt","path":"empty.txt","type":"file","size":0,
              "sha":"ffffffffffffffffffffffffffffffffffffffff",
              "encoding":"base64","content":""
            }
            """)));

        var file = await client.ReadRepositoryFileAsync(
            "valid-token", "example-org/project", "empty.txt", CancellationToken.None);
        Assert.Empty(file.TextContent);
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
