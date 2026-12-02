using System.Net;
using AIOrchestrator.Infrastructure.GoogleCloud;
using Xunit;

namespace AIOrchestrator.Core.Tests.Accounts;

public sealed class GoogleCloudGeminiProjectReadersTests
{
    [Fact]
    public async Task ApiKeyLookupUsesDocumentedReadOnlyEndpointAndReturnsOnlyOwnerProjectNumber()
    {
        const string apiKey = "AIza-test+key/with=query";
        var handler = new CaptureHandler(HttpStatusCode.OK,
            """{"parent":"projects/123456789012/locations/global","name":"projects/123456789012/locations/global/keys/key-123"}""");
        using var reader = new GoogleCloudApiKeyProjectReader(handler);

        var result = await reader.LookupProjectAsync(apiKey, "access-token", CancellationToken.None);

        Assert.Equal("123456789012", result.ProjectNumber);
        Assert.NotNull(handler.LastRequest);
        Assert.Equal(HttpMethod.Get, handler.LastRequest!.Method);
        Assert.Equal("apikeys.googleapis.com", handler.LastRequest.RequestUri!.Host);
        Assert.Equal("/v2/keys:lookupKey", handler.LastRequest.RequestUri.AbsolutePath);
        var query = handler.LastRequest.RequestUri.Query;
        Assert.True(query.StartsWith("?keyString=", StringComparison.Ordinal));
        Assert.Equal(apiKey, Uri.UnescapeDataString(query["?keyString=".Length..]));
        Assert.Equal("Bearer", handler.LastRequest.Headers.Authorization!.Scheme);
        Assert.Equal("access-token", handler.LastRequest.Headers.Authorization.Parameter);
    }

    [Fact]
    public async Task ApiKeyLookupRejectsInconsistentParentAndKeyResource()
    {
        using var reader = new GoogleCloudApiKeyProjectReader(new CaptureHandler(HttpStatusCode.OK,
            """{"parent":"projects/123456789012/locations/global","name":"projects/999999999999/locations/global/keys/key-123"}"""));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            reader.LookupProjectAsync("api-key", "access-token", CancellationToken.None));
    }

    [Fact]
    public async Task ApiKeyLookupDoesNotExposeKeyInErrors()
    {
        using var reader = new GoogleCloudApiKeyProjectReader(new CaptureHandler(
            HttpStatusCode.Forbidden, """{"error":"private-key-must-not-leak"}"""));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reader.LookupProjectAsync("private-key-must-not-leak", "access-token", CancellationToken.None));

        Assert.Contains("apikeys.keys.lookup", exception.Message);
        Assert.DoesNotContain("private-key-must-not-leak", exception.Message);
    }

    [Fact]
    public async Task ProjectIdentityReaderResolvesProjectNumberAndChecksItMatchesRequest()
    {
        var handler = new CaptureHandler(HttpStatusCode.OK,
            """{"projectNumber":"123456789012","projectId":"my-gemini-project","state":"ACTIVE"}""");
        using var reader = new GoogleCloudProjectIdentityReader(handler);

        var result = await reader.GetProjectAsync("123456789012", "access-token", CancellationToken.None);

        Assert.Equal("123456789012", result.ProjectNumber);
        Assert.Equal("my-gemini-project", result.ProjectId);
        Assert.Equal(HttpMethod.Get, handler.LastRequest!.Method);
        Assert.Equal("cloudresourcemanager.googleapis.com", handler.LastRequest.RequestUri!.Host);
        Assert.Equal("/v3/projects/123456789012", handler.LastRequest.RequestUri.AbsolutePath);
        Assert.Equal("Bearer", handler.LastRequest.Headers.Authorization!.Scheme);
    }

    [Theory]
    [InlineData("""{"projectNumber":"999999999999","projectId":"my-gemini-project","state":"ACTIVE"}""")]
    [InlineData("""{"projectNumber":"123456789012","projectId":"my-gemini-project","state":"DELETE_REQUESTED"}""")]
    [InlineData("""{"projectNumber":"123456789012","projectId":"INVALID_PROJECT","state":"ACTIVE"}""")]
    public async Task ProjectIdentityReaderRejectsMismatchedInactiveOrMalformedProject(string response)
    {
        using var reader = new GoogleCloudProjectIdentityReader(
            new CaptureHandler(HttpStatusCode.OK, response));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            reader.GetProjectAsync("123456789012", "access-token", CancellationToken.None));
    }

    private sealed class CaptureHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body)
            });
        }
    }
}
