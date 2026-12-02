using System.Net;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Infrastructure.GoogleCloud;
using Xunit;

namespace AIOrchestrator.Core.Tests.Accounts;

public sealed class GoogleCloudGeminiQuotaDiagnosticsReaderTests
{
    private const string QuotaUsageMetric =
        "generativelanguage.googleapis.com/quota/generate_content_free_tier_requests/usage";

    [Fact]
    public async Task ReadsModelDimensionedConfiguredLimitSeparatelyFromProjectQuotaUsage()
    {
        var fixedNow = DateTimeOffset.Parse("2026-12-02T12:00:00Z");
        var serviceUsage = new CaptureHandler(
            """{"metrics":[{"metric":"generativelanguage.googleapis.com/generate_content_free_tier_requests","displayName":"Free tier requests","consumerQuotaLimits":[{"name":"GenerateRequestsPerDayPerProjectPerModel-FreeTier","unit":"1/d/{project}","isPrecise":true,"quotaBuckets":[{"effectiveLimit":"20","defaultLimit":"20","dimensions":{"model":"gemini-2.0-flash"}}]}]}]}""");
        var monitoring = new CaptureHandler(
            """{"timeSeries":[{"metric":{"type":"generativelanguage.googleapis.com/quota/generate_content_free_tier_requests/usage","labels":{"model":"gemini-2.0-flash","limit_name":"GenerateRequestsPerDayPerProjectPerModel-FreeTier","method":"GenerateContent"}},"resource":{"type":"generativelanguage.googleapis.com/Location","labels":{"resource_container":"gemini-project","location":"global"}},"points":[{"interval":{"startTime":"2026-12-02T11:58:00Z","endTime":"2026-12-02T11:59:00Z"},"value":{"int64Value":"3"}}]}]}""");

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
        Assert.Equal(QuotaUsageMetric, sample.QuotaMetric);
        Assert.Equal("gemini-2.0-flash", sample.Model);
        Assert.Equal("GenerateRequestsPerDayPerProjectPerModel-FreeTier", sample.LimitName);
        Assert.Equal("GenerateContent", sample.Method);
        Assert.Equal("global", sample.Location);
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
        Assert.Contains("resource.type = \"generativelanguage.googleapis.com/Location\"", query);
        Assert.Contains("interval.startTime=2026-12-02T08:00:00.0000000+00:00", query);
        Assert.Contains("interval.endTime=2026-12-02T12:00:00.0000000+00:00", query);
    }

    [Fact]
    public async Task QueryStartsAtPacificMidnightDuringDaylightSavingTime()
    {
        var now = DateTimeOffset.Parse("2026-07-02T12:00:00Z");
        var monitoring = new CaptureHandler("""{"timeSeries":[]}""");
        using var reader = new GoogleCloudGeminiQuotaDiagnosticsReader(
            new CaptureHandler("""{"metrics":[]}"""),
            monitoring,
            new FixedTimeProvider(now));

        var result = await reader.ReadAsync(
            "123456789012", "gemini-project", "access-token", CancellationToken.None);

        Assert.Equal(DateTimeOffset.Parse("2026-07-02T07:00:00Z"), result.MonitoringWindowStart);
        var query = Uri.UnescapeDataString(monitoring.Requests[0].RequestUri!.Query);
        Assert.Contains("interval.startTime=2026-07-02T07:00:00.0000000+00:00", query);
        Assert.Equal(GeminiQuotaDiagnosticSourceState.NoData, result.MonitoringState);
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
        Assert.Equal(DateTimeOffset.Parse("2026-12-02T08:00:00Z"), result.MonitoringWindowStart);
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
        Assert.Contains("billing-disabled", result.MonitoringExplanation);
    }

    [Fact]
    public async Task RejectsUnexpectedMetricTypeEvenWhenProjectMatches()
    {
        var monitoring = new CaptureHandler(
            """{"timeSeries":[{"metric":{"type":"generativelanguage.googleapis.com/quota/other_requests/usage","labels":{"model":"gemini-2.0-flash","limit_name":"FreeTierRpd"}},"resource":{"type":"generativelanguage.googleapis.com/Location","labels":{"resource_container":"gemini-project","location":"global"}},"points":[{"interval":{"startTime":"2026-12-02T11:58:00Z","endTime":"2026-12-02T11:59:00Z"},"value":{"int64Value":"7"}}]}]}""");
        using var reader = new GoogleCloudGeminiQuotaDiagnosticsReader(
            new CaptureHandler("""{"metrics":[]}"""),
            monitoring,
            new FixedTimeProvider(DateTimeOffset.Parse("2026-12-02T12:00:00Z")));

        var result = await reader.ReadAsync(
            "123456789012", "gemini-project", "access-token", CancellationToken.None);

        Assert.Empty(result.UsageSamples);
        Assert.Equal(GeminiQuotaDiagnosticSourceState.NoData, result.MonitoringState);
    }

    [Fact]
    public async Task RejectsIncorrectProjectSeriesReturnedByMonitoring()
    {
        var monitoring = new CaptureHandler(
            """{"timeSeries":[{"metric":{"type":"generativelanguage.googleapis.com/quota/generate_content_free_tier_requests/usage","labels":{"model":"gemini-2.0-flash","limit_name":"FreeTierRpd"}},"resource":{"type":"generativelanguage.googleapis.com/Location","labels":{"resource_container":"other-project","location":"global"}},"points":[{"interval":{"startTime":"2026-12-02T11:58:00Z","endTime":"2026-12-02T11:59:00Z"},"value":{"int64Value":"7"}}]}]}""");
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
