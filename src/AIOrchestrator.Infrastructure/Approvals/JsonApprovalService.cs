using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AIOrchestrator.Core.Approvals;

namespace AIOrchestrator.Infrastructure.Approvals;

/// <summary>
/// Durable, cross-process serialized approval store. Only action metadata and
/// fingerprints are persisted; request payloads and provider credentials are not.
/// Corrupt or unreadable state fails closed rather than resetting approvals.
/// </summary>
public sealed class JsonApprovalService : IApprovalService, IApprovalQueryService
{
    private const int CurrentSchemaVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };
    private readonly string _filePath;
    private readonly string _mutexName;
    private readonly TimeProvider _timeProvider;

    public JsonApprovalService(string filePath, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _filePath = Path.GetFullPath(filePath);
        _timeProvider = timeProvider ?? TimeProvider.System;
        var mutexPath = OperatingSystem.IsWindows() ? _filePath.ToUpperInvariant() : _filePath;
        var pathHash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(mutexPath)))[..24];
        _mutexName = "AIOrchestrator.Approvals." + pathHash;
    }

    public Task<ApprovalRecord> RequestApprovalAsync(ProposedAction action, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(action);
        var now = _timeProvider.GetUtcNow();
        if (action.Id == Guid.Empty)
            throw new ArgumentException("Action ID must not be empty.", nameof(action));
        if (action.ExpiresAt <= now)
            throw new ArgumentException("Approval request must expire in the future.", nameof(action));
        if (!ActionFingerprint.IsValid(action))
            throw new ArgumentException("Action fingerprint does not match the proposed action.", nameof(action));

        return WithLockAsync(records =>
        {
            if (records.ContainsKey(action.Id))
                throw new InvalidOperationException("An approval request with this action ID already exists.");
            var record = new ApprovalRecord(action.Id, action.ActionHash, ApprovalState.Pending, null, action.ExpiresAt)
            {
                ActionKind = action.Kind,
                Target = action.Target,
                Summary = action.Summary,
                RequestedAt = now
            };
            records.Add(action.Id, record);
            return (record, true);
        }, cancellationToken);
    }

    public Task<IReadOnlyList<ApprovalRecord>> GetPendingAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return WithLockAsync(records =>
        {
            var now = _timeProvider.GetUtcNow();
            var changed = false;
            foreach (var id in records.Keys.ToArray())
            {
                var record = records[id];
                if (record.State == ApprovalState.Pending && record.ExpiresAt <= now)
                {
                    records[id] = record with { State = ApprovalState.Expired };
                    changed = true;
                }
            }

            IReadOnlyList<ApprovalRecord> pending = records.Values
                .Where(record => record.State == ApprovalState.Pending)
                .OrderBy(record => record.ExpiresAt)
                .ToArray();
            return (pending, changed);
        }, cancellationToken);
    }

    public Task<IReadOnlyList<ApprovalRecord>> GetApprovedAsync(
        ProposedActionKind actionKind,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return WithLockAsync(records =>
        {
            var now = _timeProvider.GetUtcNow();
            var changed = false;
            foreach (var id in records.Keys.ToArray())
            {
                var record = records[id];
                if (record.ActionKind == actionKind &&
                    record.State == ApprovalState.Approved &&
                    record.ExpiresAt <= now)
                {
                    records[id] = record with { State = ApprovalState.Expired };
                    changed = true;
                }
            }

            IReadOnlyList<ApprovalRecord> approved = records.Values
                .Where(record => record.ActionKind == actionKind &&
                    record.State == ApprovalState.Approved &&
                    record.ExpiresAt > now)
                .OrderBy(record => record.ExpiresAt)
                .ToArray();
            return (approved, changed);
        }, cancellationToken);
    }

    public Task<IReadOnlyList<ApprovalRecord>> GetTerminalAsync(
        ProposedActionKind actionKind,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return WithLockAsync(records =>
        {
            var now = _timeProvider.GetUtcNow();
            var changed = false;
            foreach (var id in records.Keys.ToArray())
            {
                var record = records[id];
                if (record.ActionKind == actionKind &&
                    (record.State is ApprovalState.Pending or ApprovalState.Approved) &&
                    record.ExpiresAt <= now)
                {
                    records[id] = record with { State = ApprovalState.Expired };
                    changed = true;
                }
            }

            IReadOnlyList<ApprovalRecord> terminal = records.Values
                .Where(record => record.ActionKind == actionKind &&
                    record.State is ApprovalState.Rejected or ApprovalState.Expired or ApprovalState.Executed)
                .OrderBy(record => record.ExpiresAt)
                .ToArray();
            return (terminal, changed);
        }, cancellationToken);
    }

    public Task<bool> IsApprovedForExactActionAsync(Guid actionId, string actionHash, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(actionHash))
            return Task.FromResult(false);

        return WithLockAsync(records =>
        {
            if (!records.TryGetValue(actionId, out var record))
                return (false, false);
            if (record.State == ApprovalState.Approved && record.ExpiresAt <= _timeProvider.GetUtcNow())
            {
                records[actionId] = record with { State = ApprovalState.Expired };
                return (false, true);
            }
            var approved = record.State == ApprovalState.Approved &&
                record.ExpiresAt > _timeProvider.GetUtcNow() &&
                string.Equals(record.ActionHash, actionHash, StringComparison.Ordinal);
            return (approved, false);
        }, cancellationToken);
    }

    public Task<bool> TryConsumeApprovedAsync(
        Guid actionId,
        string actionHash,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (actionId == Guid.Empty || string.IsNullOrWhiteSpace(actionHash))
            return Task.FromResult(false);
        return WithLockAsync(records =>
        {
            if (!records.TryGetValue(actionId, out var current) ||
                current.State != ApprovalState.Approved ||
                !string.Equals(current.ActionHash, actionHash, StringComparison.Ordinal))
                return (false, false);
            if (current.ExpiresAt <= _timeProvider.GetUtcNow())
            {
                records[actionId] = current with { State = ApprovalState.Expired };
                return (false, true);
            }
            records[actionId] = current with { State = ApprovalState.Executed };
            return (true, true);
        }, cancellationToken);
    }

    public async Task<ApprovalRecord> DecideAsync(Guid actionId, ApprovalState decision, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (decision is not (ApprovalState.Approved or ApprovalState.Rejected))
            throw new ArgumentOutOfRangeException(nameof(decision), "Decision must be Approved or Rejected.");

        var result = await WithLockCoreAsync(records =>
        {
            if (!records.TryGetValue(actionId, out var current))
                throw new KeyNotFoundException("Approval request was not found.");
            if (current.State != ApprovalState.Pending)
                throw new InvalidOperationException("Approval request has already been decided or expired.");

            var now = _timeProvider.GetUtcNow();
            if (current.ExpiresAt <= now)
            {
                var expired = current with { State = ApprovalState.Expired };
                records[actionId] = expired;
                return (expired, true);
            }

            var next = current with { State = decision, DecidedAt = now };
            records[actionId] = next;
            return (next, true);
        }, cancellationToken).ConfigureAwait(false);

        if (result.State == ApprovalState.Expired)
            throw new InvalidOperationException("Approval request has expired.");
        return result;
    }

    private Task<T> WithLockAsync<T>(Func<Dictionary<Guid, ApprovalRecord>, (T Result, bool Changed)> operation,
        CancellationToken cancellationToken) =>
        WithLockCoreAsync(operation, cancellationToken);

    private Task<T> WithLockCoreAsync<T>(Func<Dictionary<Guid, ApprovalRecord>, (T Result, bool Changed)> operation,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var mutex = new Mutex(false, _mutexName);
        var ownsMutex = false;
        try
        {
            try { ownsMutex = mutex.WaitOne(); }
            catch (AbandonedMutexException) { ownsMutex = true; }

            cancellationToken.ThrowIfCancellationRequested();
            var records = ReadRecords();
            var (result, changed) = operation(records);
            if (changed)
                WriteRecords(records);
            return Task.FromResult(result);
        }
        finally
        {
            if (ownsMutex)
                mutex.ReleaseMutex();
        }
    }

    private Dictionary<Guid, ApprovalRecord> ReadRecords()
    {
        if (!File.Exists(_filePath))
            return new Dictionary<Guid, ApprovalRecord>();

        try
        {
            using var stream = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var document = JsonSerializer.Deserialize<ApprovalDocument>(stream, JsonOptions)
                ?? throw new InvalidDataException("Approval store is empty.");
            if (document.SchemaVersion != CurrentSchemaVersion || document.Records is null)
                throw new InvalidDataException("Approval store schema is unsupported.");
            var records = new Dictionary<Guid, ApprovalRecord>();
            foreach (var record in document.Records)
            {
                if (record is null || record.ActionId == Guid.Empty || !IsValidRecord(record) || !records.TryAdd(record.ActionId, record))
                    throw new InvalidDataException("Approval store contains an invalid or duplicate record.");
            }
            return records;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Approval store is corrupt; approvals are unavailable.", exception);
        }
    }

    private static bool IsValidRecord(ApprovalRecord record) =>
        !string.IsNullOrEmpty(record.ActionHash) &&
        record.ActionHash.Length == 64 &&
        record.ActionHash.All(Uri.IsHexDigit) &&
        record.ExpiresAt != default &&
        record.RequestedAt is not null &&
        record.RequestedAt <= record.ExpiresAt &&
        record.ActionKind is not null &&
        Enum.IsDefined(record.ActionKind.Value) &&
        !string.IsNullOrWhiteSpace(record.Target) &&
        !string.IsNullOrWhiteSpace(record.Summary) &&
        (record.State switch
        {
            ApprovalState.Pending => record.DecidedAt is null,
            ApprovalState.Approved or ApprovalState.Rejected =>
                record.DecidedAt is not null &&
                record.DecidedAt >= record.RequestedAt &&
                record.DecidedAt < record.ExpiresAt,
            ApprovalState.Expired => record.DecidedAt is null ||
                (record.DecidedAt >= record.RequestedAt && record.DecidedAt < record.ExpiresAt),
            ApprovalState.Executed => record.DecidedAt is not null &&
                record.DecidedAt >= record.RequestedAt && record.DecidedAt < record.ExpiresAt,
            _ => false
        });

    private void WriteRecords(Dictionary<Guid, ApprovalRecord> records)
    {
        var directory = Path.GetDirectoryName(_filePath)!;
        Directory.CreateDirectory(directory);
        var tempPath = _filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(stream,
                    new ApprovalDocument(CurrentSchemaVersion, records.Values.OrderBy(r => r.ActionId).ToArray()),
                    JsonOptions);
                stream.Flush(true);
            }
            File.Move(tempPath, _filePath, true);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    private sealed record ApprovalDocument(int SchemaVersion, ApprovalRecord[] Records);
}
