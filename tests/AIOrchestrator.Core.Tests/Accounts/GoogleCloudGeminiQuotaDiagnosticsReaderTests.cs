using System.Net;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Infrastructure.GoogleCloud;
using Xunit;

namespace AIOrchestrator.Core.Tests.Accounts;

public sealed class GoogleCloudGeminiQuotaDiagnosticsReaderTests
{
    private const string QuotaUsageMetric = "serviceruntime.googleapis.com/quota/rate/net_usage";

    [Fact]
    public async Task ReadsModelDimensionedConfiguredLimitSeparatelyFromProjectQuotaUsage()
    {
        var fixedNow = DateTimeOffset.Parse("2026-12-02T12:00:00Z");
        var serviceUsage = new CaptureHandler(
            """{"metrics":[{"metric":"generativelanguage.googleapis.com/generate_content_free_tier_requests","displayName":"Free tier requests","consumerQuotaLimits":[{"name":"GenerateRequestsPerDayPerProjectPerModel-FreeTier","unit":"1/d/{project}","isPrecise":true,"quotaBuckets":[{"effectiveLimit":"20","defaultLimit":"20","dimensions":{"model":"gemini-2.0-flash"}}]}]}]}""");
        var monitoring = new CaptureHandler(
            """{"timeSeries":[{"metric":{"type":"serviceruntime.googleapis.com/quota/rate/net_usage","labels":{"quota_metric":"generativelanguage.googleapis.com/generate_content_free_tier_requests","method":"GenerateContent"}},"resource":{"type":"consumer_quota","labels":{"project_id":"gemini-project","service":"generativelanguage.googleapis.com","location":"global"}},"points":[{"interval":{"startTime":"2026-12-02T11:58:00Z","endTime":"2026-12-02T11:59:00Z"},"value":{"int64Value":"3"}}]}]}""");

        using var reader = new GoogleCloudGeminiQuotaDiagnosticsReader(
            serviceUsage, monitoring, new FixedTimeProvider(fixedNow));

        var result = await reader.ReadAsync(
            "123456789012", "gemini-project", "access-token", CancellationToken.None);

        var bucket = Assert.Single(result.ConfiguredBuckets);
        Assert.Equal("generativelanguage.googleapis.com/generate_content_free_tier_requests", bucket.QuotaMetric);
        Assert.Equal("GenerateRequestsPerDayPerProjectPerModel-FreeTier", bucket.LimitName);
        Assert.Equal("20", bucket.EffectiveLimit);
        Assert.Equal("gemini-2.0-flash", bucket.Dimensions["model"]);
        Assert.Equal(GeminiQuotaDiagnosticSourceState.Available, result.ServiceUsageState);

        var sample = Assert.Single(result.UsageSamples);
        Assert.Equal(3, sample.Usage);
        Assert.Equal("generativelanguage.googleapis.com/generate_content_free_tier_requests", sample.QuotaMetric);
        Assert.Equal(GeminiQuotaDiagnosticSourceState.Available, result.MonitoringState);

        Assert.Equal(HttpMethod.Get, serviceUsage.Requests[0].Method);
        Assert.Equal("serviceusage.googleapis.com", serviceUsage.Requests[0].RequestUri!.Host);
        Assert.Contains("/v1beta1/projects/123456789012/services/generativelanguage.googleapis.com/consumerQuotaMetrics", serviceUsage.Requests[0].RequestUri.AbsolutePath);
        Assert.Contains("view=FULL", serviceUsage.Requests[0].RequestUri.Query);
        Assert.Equal("Bearer", serviceUsage.Requests[0].Headers.Authorization!.Scheme);

        Assert.Equal(HttpMethod.Get, monitoring.Requests[0].Method);
        Assert.Equal("monitoring.googleapis.com", monitoring.Requests[0].RequestUri!.Host);
        Assert.Contains("/v3/projects/gemini-project/timeSeries", monitoring.Requests[0].RequestUri.AbsolutePath);
        var query = Uri.UnescapeDataString(monitoring.Requests[0].RequestUri.Query);
        Assert.Contains(QuotaUsageMetric, query);
        Assert.Contains("resource.labels.service = \"generativelanguage.googleapis.com\"", query);
        Assert.Contains("resource.labels.project_id = \"gemini-project\"", query);
        Assert.Contains("interval.startTime=2026-12-01", query);
        Assert.Contains("interval.endTime=2026-12-02", query);
    }

    [Fact]
    public async Task MissingTimeSeriesIsUnknownEvidenceAndNeverZeroUsage()
    {
        var now = DateTimeOffset.Parse("2026-12-02T12:00:00Z");
        using var reader = new GoogleCloudGeminiQuotaDiagnosticsReader(
            new CaptureHandler("""{"metrics":[]}"""),
            new CaptureHandler("""{"timeSeries":[]}"""),
            new FixedTimeProvider(now));

        var result = await reader.ReadAsync(
            "123456789012", "gemini-project", "access-token", CancellationToken.None);

        Assert.Equal(GeminiQuotaDiagnosticSourceState.NoData, result.ServiceUsageState);
        Assert.Equal(GeminiQuotaDiagnosticSourceState.NoData, result.MonitoringState);
        Assert.Empty(result.UsageSamples);
        Assert.Contains("not treated as zero", result.MonitoringExplanation);
    }

    [Fact]
    public async Task MonitoringFailureDoesNotDiscardConfiguredLimits()
    {
        var serviceUsage = new CaptureHandler(
            """{"metrics":[{"metric":"generativelanguage.googleapis.com/free_requests","displayName":"Free requests","consumerQuotaLimits":[{"name":"FreeRequestsPerDay","unit":"1/d/{project}","isPrecise":true,"quotaBuckets":[{"effectiveLimit":"10","defaultLimit":"10","dimensions":{"model":"gemini-test"}}]}]}]}""");
        var monitoring = new CaptureHandler(HttpStatusCode.Forbidden, """{"error":{"message":"do not surface"}}""");
        using var reader = new GoogleCloudGeminiQuotaDiagnosticsReader(
            serviceUsage, monitoring, new FixedTimeProvider(DateTimeOffset.Parse("2026-12-02T12:00:00Z")));

        var result = await reader.ReadAsync(
            "123456789012", "gemini-project", "access-token", CancellationToken.None);

        Assert.Single(result.ConfiguredBuckets);
        Assert.Equal(GeminiQuotaDiagnosticSourceState.Available, result.ServiceUsageState);
        Assert.Equal(GeminiQuotaDiagnosticSourceState.Unavailable, result.MonitoringState);
        Assert.DoesNotContain("do not surface", result.MonitoringExplanation);
        Assert.Contains("HTTP 403", result.MonitoringExplanation);
    }

    [Fact]
    public async Task RejectsIncorrectProjectSeriesReturnedByMonitoring()
    {
        var monitoring = new CaptureHandler(
            """{"timeSeries":[{"metric":{"type":"serviceruntime.googleapis.com/quota/rate/net_usage","labels":{"quota_metric":"some/metric"}},"resource":{"type":"consumer_quota","labels":{"project_id":"other-project","service":"generativelanguage.googleapis.com"}},"points":[{"interval":{"startTime":"2026-12-02T11:58:00Z","endTime":"2026-12-02T11:59:00Z"},"value":{"int64Value":"7"}}]}]}""");
        using var reader = new GoogleCloudGeminiQuotaDiagnosticsReader(
            new CaptureHandler("""{"metrics":[]}"""),
            monitoring,
            new FixedTimeProvider(DateTimeOffset.Parse("2026-12-02T12:00:00Z")));

        var result = await reader.ReadAsync(
            "123456789012", "gemini-project", "access-token", CancellationToken.None);

        Assert.Empty(result.UsageSamples);
        Assert.Equal(GeminiQuotaDiagnosticSourceState.NoData, result.MonitoringState);
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses;

        public CaptureHandler(string body)
            : this([new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }])
        {
        }

        public CaptureHandler(HttpStatusCode status, string body)
            : this([new HttpResponseMessage(status) { Content = new StringContent(body) }])
        {
        }

        private CaptureHandler(IEnumerable<HttpResponseMessage> responses) =>
            _responses = new Queue<HttpResponseMessage>(responses);

        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (_responses.Count == 0)
                throw new InvalidOperationException("No fake HTTP response was configured.");
            return Task.FromResult(_responses.Dequeue());
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
