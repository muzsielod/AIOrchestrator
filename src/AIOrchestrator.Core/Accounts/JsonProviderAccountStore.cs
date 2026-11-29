using System.Text.Json;

namespace AIOrchestrator.Core.Accounts;

/// <summary>
/// Atomic JSON persistence for non-secret account metadata. The file is not a
/// credential vault; SecretReferenceId values point to an OS-backed ISecretStore.
/// </summary>
public sealed class JsonProviderAccountStore : IProviderAccountStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = false
    };

    private readonly string _filePath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public JsonProviderAccountStore(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _filePath = Path.GetFullPath(filePath);
    }

    public async Task<IReadOnlyList<ProviderAccount>> GetAllAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var accounts = await ReadCoreAsync(cancellationToken).ConfigureAwait(false);
            return accounts.OrderBy(x => x.ProviderId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        finally { _gate.Release(); }
    }

    public async Task<ProviderAccount?> GetAsync(Guid accountId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var accounts = await ReadCoreAsync(cancellationToken).ConfigureAwait(false);
            return accounts.SingleOrDefault(x => x.AccountId == accountId);
        }
        finally { _gate.Release(); }
    }

    public async Task SaveAsync(ProviderAccount account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (account.AccountId == Guid.Empty)
            throw new ArgumentException("Account ID must not be empty.", nameof(account));
        ArgumentException.ThrowIfNullOrWhiteSpace(account.ProviderId);
        ArgumentException.ThrowIfNullOrWhiteSpace(account.SecretReferenceId);
        if (account.SecretReferenceId.Contains(account.SecretReferenceId, StringComparison.Ordinal) &&
            LooksLikeRawSecret(account.SecretReferenceId))
            throw new ArgumentException("SecretReferenceId must be an opaque vault reference, not a credential.", nameof(account));

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var accounts = await ReadCoreAsync(cancellationToken).ConfigureAwait(false);
            var index = accounts.FindIndex(x => x.AccountId == account.AccountId);
            if (index >= 0) accounts[index] = account;
            else accounts.Add(account);
            await WriteCoreAsync(accounts, cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> DeleteAsync(Guid accountId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var accounts = await ReadCoreAsync(cancellationToken).ConfigureAwait(false);
            var removed = accounts.RemoveAll(x => x.AccountId == accountId) > 0;
            if (removed) await WriteCoreAsync(accounts, cancellationToken).ConfigureAwait(false);
            return removed;
        }
        finally { _gate.Release(); }
    }

    private async Task<List<ProviderAccount>> ReadCoreAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_filePath)) return [];
        await using var stream = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await JsonSerializer.DeserializeAsync<List<ProviderAccount>>(stream, JsonOptions, cancellationToken)
            .ConfigureAwait(false) ?? [];
    }

    private async Task WriteCoreAsync(List<ProviderAccount> accounts, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_filePath)
            ?? throw new InvalidOperationException("Account store path has no parent directory.");
        Directory.CreateDirectory(directory);
        var temporaryPath = _filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 16 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, accounts, JsonOptions, cancellationToken)
                    .ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            File.Move(temporaryPath, _filePath, true);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    private static bool LooksLikeRawSecret(string value) =>
        value.Length > 40 && (value.StartsWith("sk-", StringComparison.OrdinalIgnoreCase) ||
                              value.Contains("Bearer ", StringComparison.OrdinalIgnoreCase));
}
