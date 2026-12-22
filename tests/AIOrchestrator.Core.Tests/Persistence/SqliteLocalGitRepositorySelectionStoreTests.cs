using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AIOrchestrator.Core.Tests.Persistence;

public sealed class SqliteLocalGitRepositorySelectionStoreTests
{
    [Fact]
    public async Task SelectionSurvivesDatabaseRestartAndCanBeCleared()
    {
        var path = Path.Combine(Path.GetTempPath(), "AIOrchestratorTests",
            Guid.NewGuid().ToString("N"), "orchestrator.db");
        try
        {
            var selected = new LocalGitRepositorySelection(
                Path.Combine(Path.GetTempPath(), "Projects", "ExampleRepo"),
                DateTimeOffset.UtcNow);
            var store = new SqliteLocalGitRepositorySelectionStore(new SqliteOrchestratorDatabase(path));
            await store.SaveAsync(selected, CancellationToken.None);

            var restarted = new SqliteLocalGitRepositorySelectionStore(new SqliteOrchestratorDatabase(path));
            var actual = await restarted.GetAsync(CancellationToken.None);
            Assert.NotNull(actual);
            Assert.Equal(Path.GetFullPath(selected.RepositoryRoot), actual.RepositoryRoot);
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
    [InlineData("")]
    [InlineData("relative/path")]
    [InlineData("contains\nnewline")]
    public async Task InvalidRepositoryPathIsRejected(string repositoryRoot)
    {
        var path = Path.Combine(Path.GetTempPath(), "AIOrchestratorTests",
            Guid.NewGuid().ToString("N"), "orchestrator.db");
        try
        {
            var store = new SqliteLocalGitRepositorySelectionStore(new SqliteOrchestratorDatabase(path));
            await Assert.ThrowsAnyAsync<ArgumentException>(() => store.SaveAsync(
                new LocalGitRepositorySelection(repositoryRoot, DateTimeOffset.UtcNow),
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
