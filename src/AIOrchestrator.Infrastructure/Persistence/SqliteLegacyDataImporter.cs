using System.Text.Json;
using System.Text.Json.Serialization;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Approvals;

namespace AIOrchestrator.Infrastructure.Persistence;

/// <summary>Idempotently imports the previous JSON metadata stores into SQLite; source files are retained as backups.</summary>
public sealed class SqliteLegacyDataImporter
{
    private static readonly JsonSerializerOptions AccountOptions = new() { PropertyNameCaseInsensitive = false };
    private static readonly JsonSerializerOptions ApprovalOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly SqliteOrchestratorDatabase _database;
    private readonly SqliteProviderAccountStore _accounts;
    private readonly SqliteApprovalService _approvals;

    public SqliteLegacyDataImporter(SqliteOrchestratorDatabase database, SqliteProviderAccountStore accounts, SqliteApprovalService approvals)
    {
        _database = database;
        _accounts = accounts;
        _approvals = approvals;
    }

    public async Task ImportIfPresentAsync(string dataDirectory, CancellationToken cancellationToken)
    {
        var accountPath = Path.Combine(dataDirectory, "provider-accounts.json");
        const string accountSource = "provider-accounts.json";
        if (File.Exists(accountPath) &&
            !await _database.IsLegacyImportCompletedAsync(accountSource, cancellationToken).ConfigureAwait(false))
        {
            var accounts = JsonSerializer.Deserialize<List<ProviderAccount>>(
                await File.ReadAllTextAsync(accountPath, cancellationToken).ConfigureAwait(false), AccountOptions) ?? [];
            await _accounts.ImportLegacyAsync(accounts, cancellationToken).ConfigureAwait(false);
            await _database.MarkLegacyImportCompletedAsync(accountSource, cancellationToken).ConfigureAwait(false);
        }

        var approvalPath = Path.Combine(dataDirectory, "approvals.json");
        const string approvalSource = "approvals.json";
        if (File.Exists(approvalPath) &&
            !await _database.IsLegacyImportCompletedAsync(approvalSource, cancellationToken).ConfigureAwait(false))
        {
            var document = JsonSerializer.Deserialize<LegacyApprovalDocument>(
                await File.ReadAllTextAsync(approvalPath, cancellationToken).ConfigureAwait(false), ApprovalOptions)
                ?? throw new InvalidDataException("Legacy approval store is empty.");
            if (document.SchemaVersion != 1 || document.Records is null)
                throw new InvalidDataException("Legacy approval store schema is unsupported.");
            await _approvals.ImportLegacyAsync(document.Records, cancellationToken).ConfigureAwait(false);
            await _database.MarkLegacyImportCompletedAsync(approvalSource, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed record LegacyApprovalDocument(int SchemaVersion, ApprovalRecord[] Records);
}
