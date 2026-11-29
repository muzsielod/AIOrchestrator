using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Providers;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace AIOrchestrator.Infrastructure.Persistence;

public sealed class SqliteProviderAccountStore : IProviderAccountStore
{
    private readonly SqliteOrchestratorDatabase _database;
    public SqliteProviderAccountStore(SqliteOrchestratorDatabase database) =>
        _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task<IReadOnlyList<ProviderAccount>> GetAllAsync(CancellationToken cancellationToken)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT account_id, provider_id, display_name, authentication_kind, connection_state, entitlement, billing, secret_reference_id, created_at, updated_at, last_validated_at FROM provider_accounts ORDER BY provider_id COLLATE NOCASE, display_name COLLATE NOCASE;";
        var result = new List<ProviderAccount>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            result.Add(ReadAccount(reader));
        return result;
    }

    public async Task<ProviderAccount?> GetAsync(Guid accountId, CancellationToken cancellationToken)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT account_id, provider_id, display_name, authentication_kind, connection_state, entitlement, billing, secret_reference_id, created_at, updated_at, last_validated_at FROM provider_accounts WHERE account_id = $id;";
        command.Parameters.AddWithValue("$id", accountId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadAccount(reader) : null;
    }

    public async Task SaveAsync(ProviderAccount account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (account.AccountId == Guid.Empty) throw new ArgumentException("Account ID must not be empty.", nameof(account));
        ArgumentException.ThrowIfNullOrWhiteSpace(account.ProviderId);
        ArgumentException.ThrowIfNullOrWhiteSpace(account.DisplayName);
        if (!Enum.IsDefined(account.AuthenticationKind) || !Enum.IsDefined(account.ConnectionState) ||
            !Enum.IsDefined(account.Entitlement) || !Enum.IsDefined(account.Billing))
            throw new ArgumentException("Provider account contains an unsupported enum value.", nameof(account));
        ArgumentException.ThrowIfNullOrWhiteSpace(account.SecretReferenceId);
        if (account.SecretReferenceId.Length > 40 &&
            (account.SecretReferenceId.StartsWith("sk-", StringComparison.OrdinalIgnoreCase) ||
             account.SecretReferenceId.Contains("Bearer ", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("SecretReferenceId must be an opaque vault reference, not a credential.", nameof(account));

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = """
                INSERT INTO provider_accounts(account_id, provider_id, display_name, authentication_kind, connection_state, entitlement, billing, secret_reference_id, created_at, updated_at, last_validated_at)
                VALUES ($id, $provider, $name, $auth, $state, $entitlement, $billing, $secret, $created, $updated, $validated)
                ON CONFLICT(account_id) DO UPDATE SET
                    provider_id=excluded.provider_id, display_name=excluded.display_name,
                    authentication_kind=excluded.authentication_kind, connection_state=excluded.connection_state,
                    entitlement=excluded.entitlement, billing=excluded.billing,
                    secret_reference_id=excluded.secret_reference_id, updated_at=excluded.updated_at,
                    last_validated_at=excluded.last_validated_at;
                """;
            BindAccount(command, account);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        await SqliteAuditEventStore.InsertAsync(connection, (SqliteTransaction)transaction,
            "ProviderAccountSaved", "ProviderAccount", account.AccountId.ToString("D"),
            "Provider account metadata saved.", cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> DeleteAsync(Guid accountId, CancellationToken cancellationToken)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        int changed;
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = "DELETE FROM provider_accounts WHERE account_id = $id;";
            command.Parameters.AddWithValue("$id", accountId.ToString("D"));
            changed = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        if (changed > 0)
            await SqliteAuditEventStore.InsertAsync(connection, (SqliteTransaction)transaction,
                "ProviderAccountDeleted", "ProviderAccount", accountId.ToString("D"),
                "Provider account metadata deleted.", cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return changed > 0;
    }

    public async Task ImportLegacyAsync(IEnumerable<ProviderAccount> accounts, CancellationToken cancellationToken)
    {
        foreach (var account in accounts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(account);
            if (account.AccountId == Guid.Empty) throw new InvalidDataException("Legacy account metadata has an empty account ID.");
            ArgumentException.ThrowIfNullOrWhiteSpace(account.ProviderId);
            ArgumentException.ThrowIfNullOrWhiteSpace(account.DisplayName);
            ArgumentException.ThrowIfNullOrWhiteSpace(account.SecretReferenceId);
            if (!Enum.IsDefined(account.AuthenticationKind) || !Enum.IsDefined(account.ConnectionState) ||
                !Enum.IsDefined(account.Entitlement) || !Enum.IsDefined(account.Billing))
                throw new InvalidDataException("Legacy account metadata contains an unsupported enum value.");
            if (account.SecretReferenceId.Length > 40 &&
                (account.SecretReferenceId.StartsWith("sk-", StringComparison.OrdinalIgnoreCase) ||
                 account.SecretReferenceId.Contains("Bearer ", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Legacy account metadata contains a credential instead of an opaque secret reference.");
            await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            int inserted;
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = (SqliteTransaction)transaction;
                command.CommandText = """
                    INSERT OR IGNORE INTO provider_accounts(account_id, provider_id, display_name, authentication_kind, connection_state, entitlement, billing, secret_reference_id, created_at, updated_at, last_validated_at)
                    VALUES ($id, $provider, $name, $auth, $state, $entitlement, $billing, $secret, $created, $updated, $validated);
                    """;
                BindAccount(command, account);
                inserted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            if (inserted > 0)
                await SqliteAuditEventStore.InsertHistoricalAsync(connection, (SqliteTransaction)transaction,
                    "ProviderAccountImported", "ProviderAccount", account.AccountId.ToString("D"),
                    "Imported legacy provider-account metadata.", account.UpdatedAt, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static void BindAccount(SqliteCommand command, ProviderAccount account)
    {
        command.Parameters.AddWithValue("$id", account.AccountId.ToString("D"));
        command.Parameters.AddWithValue("$provider", account.ProviderId);
        command.Parameters.AddWithValue("$name", account.DisplayName);
        command.Parameters.AddWithValue("$auth", (int)account.AuthenticationKind);
        command.Parameters.AddWithValue("$state", (int)account.ConnectionState);
        command.Parameters.AddWithValue("$entitlement", (int)account.Entitlement);
        command.Parameters.AddWithValue("$billing", (int)account.Billing);
        command.Parameters.AddWithValue("$secret", account.SecretReferenceId);
        command.Parameters.AddWithValue("$created", account.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$updated", account.UpdatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$validated", account.LastValidatedAt is null ? DBNull.Value : account.LastValidatedAt.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
    }

    private static ProviderAccount ReadAccount(SqliteDataReader reader) => new(
        Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2),
        (ProviderAuthKind)reader.GetInt32(3), (ProviderConnectionState)reader.GetInt32(4),
        (EntitlementState)reader.GetInt32(5), (BillingState)reader.GetInt32(6), reader.GetString(7),
        DateTimeOffset.Parse(reader.GetString(8), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
        DateTimeOffset.Parse(reader.GetString(9), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
        reader.IsDBNull(10) ? null : DateTimeOffset.Parse(reader.GetString(10), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
}
