using AIOrchestrator.Infrastructure.Providers;
using Xunit;

namespace AIOrchestrator.Core.Tests.Providers;

public sealed class GitHubCopilotSpecialistServiceTests
{
    [Fact]
    public async Task DoesNotDispatchWhenSessionConsentIsMissing()
    {
        await using var service = new GitHubCopilotSpecialistService();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.ReviewAsync("security review", "Review the authentication boundary.", CancellationToken.None));
    }

    [Fact]
    public async Task FreePlanAttestationIsRequiredInAdditionToSessionConsent()
    {
        await using var service = new GitHubCopilotSpecialistService();
        service.SetSessionConsent(enabled: true, freePlanAndZeroBudgetConfirmed: false);

        Assert.False(service.IsSessionConsentEnabled);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.ReviewAsync("security review", "Review the authentication boundary.", CancellationToken.None));
    }

    [Fact]
    public async Task SessionConsentIsEnabledOnlyWhenBothExplicitSwitchesAreTrue()
    {
        await using var service = new GitHubCopilotSpecialistService();

        service.SetSessionConsent(enabled: false, freePlanAndZeroBudgetConfirmed: true);
        Assert.False(service.IsSessionConsentEnabled);
        Assert.True(service.IsFreePlanAndZeroBudgetAttested);

        service.SetSessionConsent(enabled: true, freePlanAndZeroBudgetConfirmed: true);
        Assert.True(service.IsSessionConsentEnabled);

        service.SetSessionConsent(enabled: false, freePlanAndZeroBudgetConfirmed: false);
        Assert.False(service.IsSessionConsentEnabled);
        Assert.False(service.IsFreePlanAndZeroBudgetAttested);
    }

    [Fact]
    public async Task AmbientTokenOverrideBlocksQuotaCheckBeforeLaunchingCopilotSdk()
    {
        await WithCleanCopilotEnvironmentAsync(async () =>
        {
            Environment.SetEnvironmentVariable("COPILOT_GITHUB_TOKEN", "test-token-override");
            await using var service = new GitHubCopilotSpecialistService();

            var quota = await service.ReadQuotaAsync(CancellationToken.None);

            Assert.False(quota.IsKnown);
            Assert.Contains("COPILOT_GITHUB_TOKEN", quota.Diagnostic, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task AmbientTokenOverrideBlocksInferenceBeforeStartingASession()
    {
        await WithCleanCopilotEnvironmentAsync(async () =>
        {
            Environment.SetEnvironmentVariable("GITHUB_TOKEN", "test-token-override");
            await using var service = new GitHubCopilotSpecialistService();
            service.SetSessionConsent(enabled: true, freePlanAndZeroBudgetConfirmed: true);

            var exception = await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                service.ReviewAsync("security review", "Review the authentication boundary.", CancellationToken.None));

            Assert.Contains("GITHUB_TOKEN", exception.Message, StringComparison.Ordinal);
        });
    }

    private static async Task WithCleanCopilotEnvironmentAsync(Func<Task> action)
    {
        var names = new[] { "COPILOT_GITHUB_TOKEN", "GH_TOKEN", "GITHUB_TOKEN" };
        var original = names.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var name in names) Environment.SetEnvironmentVariable(name, null);
            await action();
        }
        finally
        {
            foreach (var pair in original)
                Environment.SetEnvironmentVariable(pair.Key, pair.Value);
        }
    }
}
