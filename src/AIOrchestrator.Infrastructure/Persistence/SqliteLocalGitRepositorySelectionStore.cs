using System.Globalization;
using AIOrchestrator.Core.Accounts;
using Microsoft.Data.Sqlite;

namespace AIOrchestrator.Infrastructure.Persistence;

/// <summary>
/// Persists the selected local Git root path. The path is configuration metadata only;
/// repository contents and credentials are never copied into SQLite.
/// </summary>
public sealed class SqliteLocalGitRepositorySelectionStore : ILocalGitRepositorySelectionStore
{
    private readonly SqliteOrchestratorDatabase _database;

    public SqliteLocalGitRepositorySelectionStore(SqliteOrchestratorDatabase database) =>
        _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task<LocalGitRepositorySelection?> GetAsync(CancellationToken cancellationToken)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT repository_root, selected_at
            FROM local_git_repository_selection
            WHERE selection_id = 1;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            return null;

        var root = reader.GetString(0);
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            throw new InvalidDataException("The saved local Git repository path is invalid.");
        if (!DateTimeOffset.TryParse(reader.GetString(1), CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var selectedAt))
            throw new InvalidDataException("The saved local Git repository timestamp is invalid.");
        return new LocalGitRepositorySelection(Path.GetFullPath(root), selectedAt);
    }

    public async Task SaveAsync(
        LocalGitRepositorySelection selection,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (string.IsNullOrWhiteSpace(selection.RepositoryRoot) ||
            !Path.IsPathFullyQualified(selection.RepositoryRoot) ||
            selection.RepositoryRoot.Length > 2048 ||
            selection.RepositoryRoot.Any(char.IsControl))
            throw new ArgumentException("The local Git repository path must be an absolute, bounded path.", nameof(selection));

        var root = Path.GetFullPath(selection.RepositoryRoot);
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            INSERT INTO local_git_repository_selection(selection_id, repository_root, selected_at)
            VALUES(1, $root, $selected)
            ON CONFLICT(selection_id) DO UPDATE SET
                repository_root = excluded.repository_root,
                selected_at = excluded.selected_at;
            """;
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$selected",
            selection.SelectedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await SqliteAuditEventStore.InsertAsync(connection, (SqliteTransaction)transaction,
            "LocalGitRepositorySelected", "LocalGitRepository", root,
            "Selected a local Git repository for isolated agent worktrees.",
            cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ClearAsync(CancellationToken cancellationToken)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        int changed;
        string? previousRoot = null;
        await using (var read = connection.CreateCommand())
        {
            read.Transaction = (SqliteTransaction)transaction;
            read.CommandText = """
                SELECT repository_root FROM local_git_repository_selection WHERE selection_id = 1;
                """;
            previousRoot = await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        }
        await using (var delete = connection.CreateCommand())
        {
            delete.Transaction = (SqliteTransaction)transaction;
            delete.CommandText = "DELETE FROM local_git_repository_selection WHERE selection_id = 1;";
            changed = await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        if (changed > 0)
            await SqliteAuditEventStore.InsertAsync(connection, (SqliteTransaction)transaction,
                "LocalGitRepositoryCleared", "LocalGitRepository", previousRoot ?? "selected",
                "Cleared the selected local Git repository. Existing detached worktrees were not deleted.",
                cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
}
