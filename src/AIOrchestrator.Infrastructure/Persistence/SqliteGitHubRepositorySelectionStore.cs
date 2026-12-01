using System.Globalization;
using AIOrchestrator.Core.Accounts;
using Microsoft.Data.Sqlite;

namespace AIOrchestrator.Infrastructure.Persistence;

public sealed class SqliteGitHubRepositorySelectionStore : IGitHubRepositorySelectionStore
{
    private readonly SqliteOrchestratorDatabase _database;

    public SqliteGitHubRepositorySelectionStore(SqliteOrchestratorDatabase database) =>
        _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task<GitHubRepositorySelection?> GetAsync(CancellationToken cancellationToken)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT installation_id, repository_id, full_name, default_branch, is_private, selected_at
            FROM github_repository_selection WHERE selection_id = 1;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
        return new GitHubRepositorySelection(
            reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.GetInt64(4) == 1,
            DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
    }

    public async Task SaveAsync(GitHubRepositorySelection selection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (selection.InstallationId <= 0 || selection.RepositoryId <= 0)
            throw new ArgumentOutOfRangeException(nameof(selection), "GitHub installation and repository IDs must be positive.");
        var nameParts = selection.FullName?.Split('/');
        if (string.IsNullOrWhiteSpace(selection.FullName) || selection.FullName.Length > 300 ||
            selection.FullName.Any(char.IsControl) || nameParts is null || nameParts.Length != 2 ||
            nameParts.Any(part => string.IsNullOrWhiteSpace(part) || part is "." or ".."))
            throw new ArgumentException("Repository full name must be a valid owner/repository value.", nameof(selection));
        if (selection.DefaultBranch is { Length: > 255 } ||
            selection.DefaultBranch?.Any(char.IsControl) == true)
            throw new ArgumentException("Default branch is invalid.", nameof(selection));

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            INSERT INTO github_repository_selection(
                selection_id, installation_id, repository_id, full_name, default_branch, is_private, selected_at)
            VALUES (1, $installation, $repository, $fullName, $branch, $private, $selectedAt)
            ON CONFLICT(selection_id) DO UPDATE SET
                installation_id=excluded.installation_id,
                repository_id=excluded.repository_id,
                full_name=excluded.full_name,
                default_branch=excluded.default_branch,
                is_private=excluded.is_private,
                selected_at=excluded.selected_at;
            """;
        command.Parameters.AddWithValue("$installation", selection.InstallationId);
        command.Parameters.AddWithValue("$repository", selection.RepositoryId);
        command.Parameters.AddWithValue("$fullName", selection.FullName);
        command.Parameters.AddWithValue("$branch", (object?)selection.DefaultBranch ?? DBNull.Value);
        command.Parameters.AddWithValue("$private", selection.IsPrivate ? 1 : 0);
        command.Parameters.AddWithValue("$selectedAt", selection.SelectedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await SqliteAuditEventStore.InsertAsync(connection, (SqliteTransaction)transaction,
            "GitHubRepositorySelected", "GitHubRepository", selection.RepositoryId.ToString(CultureInfo.InvariantCulture),
            $"Selected {selection.FullName} for GitHub App installation {selection.InstallationId}.",
            cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ClearAsync(CancellationToken cancellationToken)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        int changed;
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = "DELETE FROM github_repository_selection WHERE selection_id = 1;";
            changed = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        if (changed > 0)
            await SqliteAuditEventStore.InsertAsync(connection, (SqliteTransaction)transaction,
                "GitHubRepositorySelectionCleared", "GitHubRepository", "selected",
                "Cleared the selected GitHub repository.", cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
}
