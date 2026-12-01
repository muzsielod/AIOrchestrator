using AIOrchestrator.Infrastructure.Git;
using Xunit;

namespace AIOrchestrator.Core.Tests.Accounts;

public sealed class GitCommandRunnerTests
{
    [Fact]
    public async Task RunsGitWithoutShellAndRedactsTransientAuthorizationHeader()
    {
        var root = Path.Combine(Path.GetTempPath(), "AIOrchestratorTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var runner = new GitCommandRunner();
            const string token = "ghu_test_token_123456";
            var result = await runner.RunAsync(
                root,
                ["config", "--get", "http.https://github.com/.extraheader"],
                token,
                TimeSpan.FromSeconds(15),
                CancellationToken.None);

            Assert.Equal(0, result.ExitCode);
            Assert.Equal("[REDACTED]", result.StandardOutput.Trim());
            Assert.False(result.StandardOutput.Contains(token, StringComparison.Ordinal));
            Assert.False(result.StandardOutput.Contains("x-access-token", StringComparison.OrdinalIgnoreCase));
            Assert.False(result.StandardError.Contains(token, StringComparison.Ordinal));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task RejectsMissingWorkingDirectoryBeforeStartingProcess()
    {
        var runner = new GitCommandRunner();
        var missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing");
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => runner.RunAsync(
            missing, ["--version"], null, TimeSpan.FromSeconds(5), CancellationToken.None));
    }

    [Fact]
    public async Task RejectsInvalidTimeoutBeforeStartingProcess()
    {
        var root = Path.Combine(Path.GetTempPath(), "AIOrchestratorTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var runner = new GitCommandRunner();
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => runner.RunAsync(
                root, ["--version"], null, TimeSpan.FromDays(3), CancellationToken.None));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
