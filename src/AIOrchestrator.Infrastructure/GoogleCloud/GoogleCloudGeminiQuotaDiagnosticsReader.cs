using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AIOrchestrator.Core.Accounts;

namespace AIOrchestrator.Infrastructure.GoogleCloud;

/// <summary>
/// Reads configured Gemini quota buckets from Service Usage and raw model-dimensioned
/// Free-tier request-usage samples from Cloud Monitoring. It deliberately does not
/// calculate remaining quota or infer a complete daily usage total from raw DELTA samples.
/// </summary>
public sealed class GoogleCloudGeminiQuotaDiagnosticsReader : IGoogleCloudGeminiQuotaDiagnosticsReader, IDisposable
{
    private const string GeminiService = "generativelanguage.googleapis.com";
    private const string FreeTierRequestUsageMetric =
        "generativelanguage.googleapis.com/quota/generate_content_free_tier_requests/usage";
    private const int MaximumResponseCharacters = 256 * 1024;
    private const int MaximumPages = 4;
    private const int MaximumConfiguredBuckets = 250;
    private const int MaximumUsageSamples = 1000;
    private static readonly Regex ProjectNumberPattern = new(
        @"^[0-9]{1,20}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ProjectIdPattern = new(
        @"^[a-z][a-z0-9-]{4,28}[a-z0-9]$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private readonly HttpClient _serviceUsageClient;
    private readonly HttpClient _monitoringClient;
    private readonly TimeProvider _timeProvider;

    public GoogleCloudGeminiQuotaDiagnosticsReader(
        HttpMessageHandler? serviceUsageHandler = null,
        HttpMessageHandler? monitoringHandler = null,
        TimeProvider? timeProvider = null)
    {
        _serviceUsageClient = CreateClient(
            "https://serviceusage.googleapis.com/", serviceUsageHandler);
        _monitoringClient = CreateClient(
            "https://monitoring.googleapis.com/", monitoringHandler);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    private static HttpClient CreateClient(string baseAddress, HttpMessageHandler? handler) =>
        new(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false }, disposeHandler: true)
        {
            BaseAddress = new Uri(baseAddress, UriKind.Absolute),
            Timeout = TimeSpan.FromSeconds(20)
        };

    public async Task<GeminiQuotaDiagnostics> ReadAsync(
        string projectNumber,
        string projectId,
        string accessToken,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectNumber);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        if (!ProjectNumberPattern.IsMatch(projectNumber))
            throw new ArgumentException("A numeric Google Cloud project number is required.", nameof(projectNumber));
        if (!ProjectIdPattern.IsMatch(projectId))
            throw new ArgumentException("A valid Google Cloud project ID is required.", nameof(projectId));
        if (accessToken.Length > 8192 || accessToken.Any(char.IsControl))
            throw new ArgumentException("The Google access token is invalid.", nameof(accessToken));

        var checkedAt = _timeProvider.GetUtcNow();
        var windowStart = GetPacificQuotaDayStartUtc(checkedAt);

        // These are independent read-only sources. A failure in either one must not
        // discard a successful project-binding/billing verification or the other source.
        var serviceUsageTask = ReadConfiguredBucketsAsync(
            projectNumber, accessToken, cancellationToken);
        var monitoringTask = ReadUsageSamplesAsync(
            projectNumber, projectId, accessToken, windowStart, checkedAt, cancellationToken);
        await Task.WhenAll(serviceUsageTask, monitoringTask).ConfigureAwait(false);

        var configured = await serviceUsageTask.ConfigureAwait(false);
        var usage = await monitoringTask.ConfigureAwait(false);
        return new GeminiQuotaDiagnostics(
            checkedAt,
            windowStart,
            checkedAt,
            configured.State,
            configured.Buckets,
            configured.Truncated,
            configured.Explanation,
            usage.State,
            usage.Samples,
            usage.Truncated,
            usage.Explanation);
    }

    private async Task<ConfiguredBucketsRead> ReadConfiguredBucketsAsync(
        string projectNumber,
        string accessToken,
        CancellationToken cancellationToken)
    {
        var buckets = new List<GeminiConfiguredQuotaBucket>();
        var pageToken = (string?)null;
        var truncated = false;
        try
        {
            for (var page = 0; page < MaximumPages; page++)
            {
                var path =
                    "v1beta1/projects/" + Uri.EscapeDataString(projectNumber) +
                    "/services/" + GeminiService +
                    "/consumerQuotaMetrics?view=FULL&pageSize=100";
                if (!string.IsNullOrEmpty(pageToken))
                    path += "&pageToken=" + Uri.EscapeDataString(pageToken);

                var response = await SendGetAsync(
                    _serviceUsageClient, path, accessToken, cancellationToken).ConfigureAwait(false);
                if (!response.Success)
                {
                    var partial = buckets.Count > 0;
                    return new ConfiguredBucketsRead(
                        partial ? GeminiQuotaDiagnosticSourceState.Incomplete : GeminiQuotaDiagnosticSourceState.Unavailable,
                        buckets.ToArray(), truncated,
                        $"Service Usage quota configuration is unavailable (HTTP {response.StatusCode}); " +
                        "the Google identity needs serviceusage.quotas.get and access to the Service Usage API.");
                }

                using var document = JsonDocument.Parse(response.Body);
                var root = document.RootElement;
                if (root.TryGetProperty("metrics", out var metrics) &&
                    metrics.ValueKind == JsonValueKind.Array)
                {
                    foreach (var metricElement in metrics.EnumerateArray())
                    {
                        var metric = ReadString(metricElement, "metric");
                        if (string.IsNullOrWhiteSpace(metric) ||
                            !metric.StartsWith(GeminiService + "/", StringComparison.Ordinal))
                            continue;

                        var displayName = ReadString(metricElement, "displayName") ?? metric;
                        if (!metricElement.TryGetProperty("consumerQuotaLimits", out var limits) ||
                            limits.ValueKind != JsonValueKind.Array)
                            continue;

                        foreach (var limit in limits.EnumerateArray())
                        {
                            var limitName = ReadString(limit, "name");
                            if (string.IsNullOrWhiteSpace(limitName)) continue;
                            var unit = ReadString(limit, "unit") ?? string.Empty;
                            var isPrecise = limit.TryGetProperty("isPrecise", out var preciseValue) &&
                                            preciseValue.ValueKind == JsonValueKind.True;
                            if (!limit.TryGetProperty("quotaBuckets", out var quotaBuckets) ||
                                quotaBuckets.ValueKind != JsonValueKind.Array)
                                continue;

                            foreach (var bucket in quotaBuckets.EnumerateArray())
                            {
                                if (buckets.Count >= MaximumConfiguredBuckets)
                                {
                                    truncated = true;
                                    break;
                                }

                                var effective = ReadStringOrNumber(bucket, "effectiveLimit");
                                var defaultLimit = ReadStringOrNumber(bucket, "defaultLimit");
                                if (effective is null || defaultLimit is null) continue;
                                buckets.Add(new GeminiConfiguredQuotaBucket(
                                    metric,
                                    displayName,
                                    limitName,
                                    unit,
                                    effective,
                                    defaultLimit,
                                    isPrecise,
                                    ReadDimensions(bucket)));
                            }

                            if (truncated) break;
                        }

                        if (truncated) break;
                    }
                }

                pageToken = ReadString(root, "nextPageToken");
                if (truncated)
                    return new ConfiguredBucketsRead(
                        GeminiQuotaDiagnosticSourceState.Incomplete,
                        buckets.ToArray(), true,
                        "The configured quota bucket list exceeded the local diagnostic bound; only a partial list is shown.");
                if (string.IsNullOrEmpty(pageToken))
                    return new ConfiguredBucketsRead(
                        buckets.Count > 0
                            ? GeminiQuotaDiagnosticSourceState.Available
                            : GeminiQuotaDiagnosticSourceState.NoData,
                        buckets.ToArray(),
                        truncated,
                        buckets.Count > 0
                            ? "Effective Gemini quota ceilings were read from Service Usage. These are configured limits, not remaining quota or proof of Free-tier entitlement."
                            : "Service Usage returned no Gemini quota buckets. This is not interpreted as zero quota or Free-tier eligibility.");

                if (truncated)
                    return new ConfiguredBucketsRead(
                        GeminiQuotaDiagnosticSourceState.Incomplete,
                        buckets.ToArray(), true,
                        "The configured quota bucket list exceeded the local diagnostic bound; only a partial list is shown.");
            }

            return new ConfiguredBucketsRead(
                GeminiQuotaDiagnosticSourceState.Incomplete,
                buckets.ToArray(),
                true,
                "Service Usage pagination exceeded the local diagnostic page bound; the configured quota list is incomplete.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new ConfiguredBucketsRead(
                GeminiQuotaDiagnosticSourceState.Unavailable, buckets.ToArray(), truncated,
                "Service Usage quota configuration timed out. No eligibility was inferred.");
        }
        catch (HttpRequestException)
        {
            return new ConfiguredBucketsRead(
                GeminiQuotaDiagnosticSourceState.Unavailable, buckets.ToArray(), truncated,
                "Service Usage quota configuration could not be reached. No eligibility was inferred.");
        }
        catch (JsonException)
        {
            return new ConfiguredBucketsRead(
                GeminiQuotaDiagnosticSourceState.Unavailable, buckets.ToArray(), truncated,
                "Service Usage returned an invalid quota response. No eligibility was inferred.");
        }
        catch (InvalidDataException)
        {
            return new ConfiguredBucketsRead(
                GeminiQuotaDiagnosticSourceState.Unavailable, buckets.ToArray(), truncated,
                "Service Usage returned an oversized quota response. No eligibility was inferred.");
        }
    }

    private async Task<UsageSamplesRead> ReadUsageSamplesAsync(
        string projectNumber,
        string projectId,
        string accessToken,
        DateTimeOffset windowStart,
        DateTimeOffset windowEnd,
        CancellationToken cancellationToken)
    {
        var samples = new List<GeminiQuotaUsageSample>();
        var filter =
            $"metric.type = \"{FreeTierRequestUsageMetric}\" AND " +
            $"resource.type = \"{GeminiService}/Location\"";
        var interval =
            "&interval.startTime=" + Uri.EscapeDataString(windowStart.ToString("O", CultureInfo.InvariantCulture)) +
            "&interval.endTime=" + Uri.EscapeDataString(windowEnd.ToString("O", CultureInfo.InvariantCulture));
        var pageToken = (string?)null;
        var truncated = false;
        try
        {
            for (var page = 0; page < MaximumPages; page++)
            {
                var path =
                    "v3/projects/" + Uri.EscapeDataString(projectId) +
                    "/timeSeries?filter=" + Uri.EscapeDataString(filter) +
                    interval +
                    "&view=FULL&pageSize=500";
                if (!string.IsNullOrEmpty(pageToken))
                    path += "&pageToken=" + Uri.EscapeDataString(pageToken);

                var response = await SendGetAsync(
                    _monitoringClient, path, accessToken, cancellationToken).ConfigureAwait(false);
                if (!response.Success)
                {
                    var partial = samples.Count > 0;
                    return new UsageSamplesRead(
                        partial ? GeminiQuotaDiagnosticSourceState.Incomplete : GeminiQuotaDiagnosticSourceState.Unavailable,
                        samples.ToArray(), truncated,
                        $"Cloud Monitoring Free-tier request usage is unavailable (HTTP {response.StatusCode}); " +
                        "check that the Monitoring API is enabled, the Google identity has monitoring.timeSeries.list permission, " +
                        "and the read-only monitoring.read OAuth scope was granted. Some billing-disabled projects may receive 403 for this metric; this is unavailable evidence, not zero usage.");
                }

                using var document = JsonDocument.Parse(response.Body);
                var root = document.RootElement;
                if (root.TryGetProperty("timeSeries", out var seriesArray) &&
                    seriesArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var series in seriesArray.EnumerateArray())
                    {
                        if (!IsExpectedGeminiSeries(series, projectId, projectNumber)) continue;
                        var metric = series.TryGetProperty("metric", out var metricElement)
                            ? metricElement : default;
                        var model = ReadLabel(metric, "model");
                        var limitName = ReadLabel(metric, "limit_name");
                        if (string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(limitName))
                        {
                            truncated = true;
                            continue;
                        }
                        var method = ReadLabel(metric, "method");
                        var resource = series.TryGetProperty("resource", out var resourceElement)
                            ? resourceElement : default;
                        var location = ReadLabel(resource, "location") ?? "unknown";

                        if (!series.TryGetProperty("points", out var points) ||
                            points.ValueKind != JsonValueKind.Array)
                            continue;

                        foreach (var point in points.EnumerateArray())
                        {
                            if (samples.Count >= MaximumUsageSamples)
                            {
                                truncated = true;
                                break;
                            }

                            if (!point.TryGetProperty("interval", out var pointInterval) ||
                                !TryReadTimestamp(pointInterval, "startTime", out var start) ||
                                !TryReadTimestamp(pointInterval, "endTime", out var end) ||
                                !point.TryGetProperty("value", out var valueElement) ||
                                !TryReadInt64(valueElement, "int64Value", out var value))
                                continue;

                            // Google's model-specific Free-tier request usage metric is
                            // DELTA. Preserve each model/limit/method interval sample as-is.
                            samples.Add(new GeminiQuotaUsageSample(
                                FreeTierRequestUsageMetric, model, limitName, method, location,
                                start, end, value));
                        }

                        if (truncated) break;
                    }
                }

                pageToken = ReadString(root, "nextPageToken");
                if (truncated)
                    return new UsageSamplesRead(
                        GeminiQuotaDiagnosticSourceState.Incomplete,
                        samples.OrderBy(sample => sample.EndTime).ToArray(),
                        true,
                        "Cloud Monitoring returned more quota samples than the local diagnostic bound; only a partial sample set is shown.");
                if (string.IsNullOrEmpty(pageToken))
                    return new UsageSamplesRead(
                        samples.Count > 0
                            ? GeminiQuotaDiagnosticSourceState.Available
                            : GeminiQuotaDiagnosticSourceState.NoData,
                        samples.OrderBy(sample => sample.EndTime).ToArray(),
                        truncated,
                        samples.Count > 0
                            ? "Raw model-specific Gemini Free-tier request-usage DELTA samples were returned since midnight Pacific. The metric is sampled every 60 seconds and can take up to 150 seconds to appear; samples are observations, not a certified complete daily total or remaining-quota value."
                            : "Cloud Monitoring returned no model-specific Gemini Free-tier request-usage samples since midnight Pacific. NoData remains unknown and is not treated as zero usage or proof of quota remaining. Google may return 403 for this metric on some billing-disabled projects.");

                if (truncated)
                    return new UsageSamplesRead(
                        GeminiQuotaDiagnosticSourceState.Incomplete,
                        samples.OrderBy(sample => sample.EndTime).ToArray(),
                        true,
                        "Cloud Monitoring returned more quota samples than the local diagnostic bound; only a partial sample set is shown.");
            }

            return new UsageSamplesRead(
                GeminiQuotaDiagnosticSourceState.Incomplete,
                samples.OrderBy(sample => sample.EndTime).ToArray(),
                true,
                "Cloud Monitoring pagination exceeded the local diagnostic page bound; the quota sample set is incomplete.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new UsageSamplesRead(
                GeminiQuotaDiagnosticSourceState.Unavailable, samples.ToArray(), truncated,
                "Cloud Monitoring quota usage lookup timed out. No eligibility was inferred.");
        }
        catch (HttpRequestException)
        {
            return new UsageSamplesRead(
                GeminiQuotaDiagnosticSourceState.Unavailable, samples.ToArray(), truncated,
                "Cloud Monitoring quota usage could not be reached. No eligibility was inferred.");
        }
        catch (JsonException)
        {
            return new UsageSamplesRead(
                GeminiQuotaDiagnosticSourceState.Unavailable, samples.ToArray(), truncated,
                "Cloud Monitoring returned an invalid quota response. No eligibility was inferred.");
        }
        catch (InvalidDataException)
        {
            return new UsageSamplesRead(
                GeminiQuotaDiagnosticSourceState.Unavailable, samples.ToArray(), truncated,
                "Cloud Monitoring returned an oversized quota response. No eligibility was inferred.");
        }
    }

    private static bool IsExpectedGeminiSeries(
        JsonElement series, string projectId, string projectNumber)
    {
        // Do not rely solely on the server-side filter: validate the returned metric
        // type before preserving its points as Gemini Free-tier usage evidence.
        if (!series.TryGetProperty("metric", out var metric) ||
            !string.Equals(
                ReadString(metric, "type"),
                FreeTierRequestUsageMetric,
                StringComparison.Ordinal))
            return false;

        if (!series.TryGetProperty("resource", out var resource) ||
            !resource.TryGetProperty("type", out var typeValue) ||
            typeValue.ValueKind != JsonValueKind.String ||
            !string.Equals(typeValue.GetString(), GeminiService + "/Location", StringComparison.Ordinal))
            return false;

        if (!resource.TryGetProperty("labels", out var labels) ||
            labels.ValueKind != JsonValueKind.Object)
            return false;

        var resourceContainer = ReadString(labels, "resource_container");
        if (string.IsNullOrWhiteSpace(resourceContainer)) return false;
        return string.Equals(resourceContainer, projectId, StringComparison.Ordinal) ||
               string.Equals(resourceContainer, projectNumber, StringComparison.Ordinal) ||
               string.Equals(resourceContainer, "projects/" + projectId, StringComparison.Ordinal) ||
               string.Equals(resourceContainer, "projects/" + projectNumber, StringComparison.Ordinal);
    }

    private static DateTimeOffset GetPacificQuotaDayStartUtc(DateTimeOffset checkedAt)
    {
        TimeZoneInfo pacific;
        try
        {
            pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        }
        catch (TimeZoneNotFoundException)
        {
            pacific = TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time");
        }
        var pacificNow = TimeZoneInfo.ConvertTime(checkedAt, pacific);
        var pacificMidnight = DateTime.SpecifyKind(
            pacificNow.Date, DateTimeKind.Unspecified);
        var utcMidnight = TimeZoneInfo.ConvertTimeToUtc(pacificMidnight, pacific);
        return new DateTimeOffset(utcMidnight, TimeSpan.Zero);
    }

    private static Dictionary<string, string> ReadDimensions(JsonElement bucket)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!bucket.TryGetProperty("dimensions", out var dimensions) ||
            dimensions.ValueKind != JsonValueKind.Object)
            return result;
        foreach (var property in dimensions.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String)
                result[property.Name] = property.Value.GetString() ?? string.Empty;
        }
        return result;
    }

    private static string? ReadLabel(JsonElement metric, string name)
    {
        if (metric.ValueKind != JsonValueKind.Object ||
            !metric.TryGetProperty("labels", out var labels))
            return null;
        return ReadString(labels, name);
    }

    private static string? ReadString(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(propertyName, out var value))
            return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static string? ReadStringOrNumber(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(propertyName, out var value))
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    private static bool TryReadTimestamp(
        JsonElement element, string propertyName, out DateTimeOffset value)
    {
        value = default;
        var timestamp = ReadString(element, propertyName);
        return DateTimeOffset.TryParse(
            timestamp,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal,
            out value);
    }

    private static bool TryReadInt64(
        JsonElement element, string propertyName, out long value)
    {
        value = default;
        var raw = ReadStringOrNumber(element, propertyName);
        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static async Task<HttpReadResult> SendGetAsync(
        HttpClient client,
        string path,
        string accessToken,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var body = await ReadBoundedBodyAsync(response, cancellationToken).ConfigureAwait(false);
        return new HttpReadResult(response.IsSuccessStatusCode, (int)response.StatusCode, body);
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
            var read = await stream.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (buffer.Length + read > MaximumResponseCharacters)
                throw new InvalidDataException("Google returned an oversized quota diagnostic response.");
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    public void Dispose()
    {
        _serviceUsageClient.Dispose();
        _monitoringClient.Dispose();
    }

    private sealed record HttpReadResult(bool Success, int StatusCode, string Body);
    private sealed record ConfiguredBucketsRead(
        GeminiQuotaDiagnosticSourceState State,
        IReadOnlyList<GeminiConfiguredQuotaBucket> Buckets,
        bool Truncated,
        string Explanation);
    private sealed record UsageSamplesRead(
        GeminiQuotaDiagnosticSourceState State,
        IReadOnlyList<GeminiQuotaUsageSample> Samples,
        bool Truncated,
        string Explanation);
}
