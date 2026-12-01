using AIOrchestrator.Infrastructure.Execution;
using Xunit;

namespace AIOrchestrator.Core.Tests.Accounts;

public sealed class LocalDotnetTestRunnerTests
{
    [Fact]
    public async Task RefusesToRunWhenFixedSolutionFileIsMissing()
    {
        var root = Path.Combine(Path.GetTempPath(), "AIOrchestratorTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var runner = new LocalDotnetTestRunner();
            await Assert.ThrowsAsync<FileNotFoundException>(() => runner.RunAsync(
                root, TimeSpan.FromMinutes(2), CancellationToken.None));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task RejectsTimeoutBeyondConfiguredMaximum()
    {
        var root = Path.Combine(Path.GetTempPath(), "AIOrchestratorTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "AIOrchestrator.sln"), string.Empty);
            var runner = new LocalDotnetTestRunner();
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => runner.RunAsync(
                root, TimeSpan.FromMinutes(25), CancellationToken.None));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
