using AIOrchestrator.Application.Approvals;
using AIOrchestrator.Core.Approvals;
using Xunit;

namespace AIOrchestrator.Core.Tests.Application;

public sealed class PaidCallApprovalServiceTests
{
    [Fact]
    public async Task RequestCreatesPendingExactPaidActionWithoutExecutingProvider()
    {
        var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        var clock = new FixedTimeProvider(now);
        var approvals = new InMemoryApprovalService(clock);
        var service = new PaidCallApprovalService(approvals, clock);

        var record = await service.RequestAsync("Gemini", "model-x", "Need higher context",
            0.25m, "USD", CancellationToken.None);

        Assert.Equal(ApprovalState.Pending, record.State);
        Assert.Equal(ProposedActionKind.PaidProviderCall, record.ActionKind);
        Assert.Equal("Gemini/model-x", record.Target);
        Assert.Contains("0.25 USD", record.Summary);
        Assert.Contains("estimate only", record.Summary);
        Assert.Equal(now.AddMinutes(5), record.ExpiresAt);
        Assert.False(await approvals.IsApprovedForExactActionAsync(
            record.ActionId, record.ActionHash, CancellationToken.None));
        Assert.False(string.IsNullOrWhiteSpace(record.ActionHash));
    }

    [Fact]
    public async Task UnknownEstimateIsExplicitlyNotFree()
    {
        var service = new PaidCallApprovalService(new InMemoryApprovalService());
        var record = await service.RequestAsync("Provider", "model", "Pricing not published",
            null, null, CancellationToken.None);

        Assert.Contains("UNKNOWN", record.Summary);
        Assert.Contains("not a free route", record.Summary);
    }

    [Fact]
    public async Task RequestRejectsNegativeEstimateAndInvalidCurrency()
    {
        var service = new PaidCallApprovalService(new InMemoryApprovalService());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            service.RequestAsync("P", "M", "Reason", -0.01m, "USD", CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.RequestAsync("P", "M", "Reason", 1m, "US", CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.RequestAsync("P", "M", "Reason", 1m, "U$D", CancellationToken.None));
    }

    [Fact]
    public async Task RequestRejectsControlCharactersAndBlankFields()
    {
        var service = new PaidCallApprovalService(new InMemoryApprovalService());
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.RequestAsync("P", "M", "bad\nreason", null, null, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.RequestAsync(" ", "M", "reason", null, null, CancellationToken.None));
    }

    [Fact]
    public async Task RequestRejectsOverlongMetadata()
    {
        var service = new PaidCallApprovalService(new InMemoryApprovalService());
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.RequestAsync(new string('P', 81), "M", "reason", null, null, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.RequestAsync("P", "M", new string('R', 501), null, null, CancellationToken.None));
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
