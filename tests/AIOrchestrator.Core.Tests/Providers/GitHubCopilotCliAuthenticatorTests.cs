using AIOrchestrator.Core.Providers;
using AIOrchestrator.Infrastructure.Providers;
using Xunit;

namespace AIOrchestrator.Core.Tests.Providers;

public sealed class GitHubCopilotCliAuthenticatorTests
{
    [Fact]
    public void RequiresAbsoluteExecutablePath()
    {
        Assert.Throws<ArgumentException>(() => new GitHubCopilotCliAuthenticator("copilot.exe"));
    }

    [Fact]
    public async Task MissingExecutableFailsBeforeStartingAuthentication()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "copilot.exe");
        var authenticator = new GitHubCopilotCliAuthenticator(path);

        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            authenticator.AuthenticateAsync(ProviderAuthKind.OfficialCli, null, CancellationToken.None));
    }

    [Fact]
    public async Task RejectsAuthenticationKindsOtherThanOfficialCli()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "copilot.exe");
        var authenticator = new GitHubCopilotCliAuthenticator(path);

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            authenticator.AuthenticateAsync(ProviderAuthKind.ApiKey, null, CancellationToken.None));
    }

    [Fact]
    public void DeclaresOnlyTheDocumentedOfficialCliOAuthMethod()
    {
        var authenticator = new GitHubCopilotCliAuthenticator(
            Path.Combine(Path.GetTempPath(), "copilot.exe"));

        var option = Assert.Single(authenticator.SupportedAuthentication);
        Assert.Equal(ProviderAuthKind.OfficialCli, option.Kind);
        Assert.True(option.IsOfficiallyDocumented);
        Assert.StartsWith("https://docs.github.com/", option.DocumentationUri);
    }
}
