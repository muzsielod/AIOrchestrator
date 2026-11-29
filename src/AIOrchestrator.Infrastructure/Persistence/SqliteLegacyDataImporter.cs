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

    private readonly SqliteProviderAccountStore _accounts;
    private readonly SqliteApprovalService _approvals;

    public SqliteLegacyDataImporter(SqliteProviderAccountStore accounts, SqliteApprovalService approvals)
    {
        _accounts = accounts;
        _approvals = approvals;
    }

    public async Task ImportIfPresentAsync(string dataDirectory, CancellationToken cancellationToken)
    {
        var accountPath = Path.Combine(dataDirectory, "provider-accounts.json");
        if (File.Exists(accountPath))
        {
            var accounts = JsonSerializer.Deserialize<List<ProviderAccount>>(
                await File.ReadAllTextAsync(accountPath, cancellationToken).ConfigureAwait(false), AccountOptions) ?? [];
            await _accounts.ImportLegacyAsync(accounts, cancellationToken).ConfigureAwait(false);
        }

        var approvalPath = Path.Combine(dataDirectory, "approvals.json");
        if (File.Exists(approvalPath))
        {
            var document = JsonSerializer.Deserialize<LegacyApprovalDocument>(
                await File.ReadAllTextAsync(approvalPath, cancellationToken).ConfigureAwait(false), ApprovalOptions)
                ?? throw new InvalidDataException("Legacy approval store is empty.");
            if (document.SchemaVersion != 1 || document.Records is null)
                throw new InvalidDataException("Legacy approval store schema is unsupported.");
            await _approvals.ImportLegacyAsync(document.Records, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed record LegacyApprovalDocument(int SchemaVersion, ApprovalRecord[] Records);
}
