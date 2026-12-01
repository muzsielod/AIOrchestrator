using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AIOrchestrator.Core.Tests.Persistence;

public sealed class SqliteGitHubRepositorySelectionStoreTests
{
    [Fact]
    public async Task SelectionSurvivesDatabaseRestartAndCanBeCleared()
    {
        var path = Path.Combine(Path.GetTempPath(), "AIOrchestratorTests", Guid.NewGuid().ToString("N"), "orchestrator.db");
        try
        {
            var selected = new GitHubRepositorySelection(
                123, 456, "example-org/private-repo", "main", true, DateTimeOffset.UtcNow);
            var store = new SqliteGitHubRepositorySelectionStore(new SqliteOrchestratorDatabase(path));
            await store.SaveAsync(selected, CancellationToken.None);

            var restarted = new SqliteGitHubRepositorySelectionStore(new SqliteOrchestratorDatabase(path));
            var actual = await restarted.GetAsync(CancellationToken.None);
            Assert.NotNull(actual);
            Assert.Equal(selected.InstallationId, actual.InstallationId);
            Assert.Equal(selected.RepositoryId, actual.RepositoryId);
            Assert.Equal(selected.FullName, actual.FullName);
            Assert.Equal(selected.DefaultBranch, actual.DefaultBranch);
            Assert.Equal(selected.IsPrivate, actual.IsPrivate);
            Assert.Equal(selected.SelectedAt, actual.SelectedAt);

            await restarted.ClearAsync(CancellationToken.None);
            Assert.Null(await store.GetAsync(CancellationToken.None));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            var directory = Path.GetDirectoryName(path)!;
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(0, 123, "org/repo")]
    [InlineData(123, 0, "org/repo")]
    [InlineData(123, 456, "org/repo/extra")]
    [InlineData(123, 456, "../repo")]
    public async Task InvalidSelectionIsRejected(long installationId, long repositoryId, string fullName)
    {
        var path = Path.Combine(Path.GetTempPath(), "AIOrchestratorTests", Guid.NewGuid().ToString("N"), "orchestrator.db");
        try
        {
            var store = new SqliteGitHubRepositorySelectionStore(new SqliteOrchestratorDatabase(path));
            await Assert.ThrowsAnyAsync<ArgumentException>(() => store.SaveAsync(
                new GitHubRepositorySelection(installationId, repositoryId, fullName, "main", false, DateTimeOffset.UtcNow),
                CancellationToken.None));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            var directory = Path.GetDirectoryName(path)!;
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
}
