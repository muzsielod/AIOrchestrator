using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AIOrchestrator.Core.Diagnostics;

namespace AIOrchestrator.Infrastructure.Diagnostics;

/// <summary>
/// Local JSON Lines logger with a closed schema, bounded size, and time/size retention.
/// Log records intentionally contain only enums, a correlation GUID, timestamps and duration.
/// </summary>
public sealed class JsonlOperationalLogger : IOperationalLogger, IAsyncDisposable
{
    private const string ActiveFileName = "operational.jsonl";
    private readonly string _directory;
    private readonly string _activePath;
    private readonly long _maximumFileBytes;
    private readonly int _retainedFiles;
    private readonly TimeSpan _retention;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public JsonlOperationalLogger(
        string directory,
        long maximumFileBytes = 5 * 1024 * 1024,
        int retainedFiles = 5,
        TimeSpan? retention = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (maximumFileBytes < 256) throw new ArgumentOutOfRangeException(nameof(maximumFileBytes));
        if (retainedFiles is < 1 or > 20) throw new ArgumentOutOfRangeException(nameof(retainedFiles));
        _directory = Path.GetFullPath(directory);
        _activePath = Path.Combine(_directory, ActiveFileName);
        _maximumFileBytes = maximumFileBytes;
        _retainedFiles = retainedFiles;
        _retention = retention ?? TimeSpan.FromDays(14);
        if (_retention <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(retention));
        Directory.CreateDirectory(_directory);
        PruneExpiredFiles();
    }

    public async Task WriteAsync(OperationalLogEvent entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.OperationId == Guid.Empty) throw new ArgumentException("Operation ID must be non-empty.", nameof(entry));
        if (!Enum.IsDefined(entry.EventCode) || !Enum.IsDefined(entry.Outcome) ||
            (entry.FailureCode is not null && !Enum.IsDefined(entry.FailureCode.Value)))
            throw new ArgumentException("Operational event contains an unsupported code.", nameof(entry));
        if (entry.DurationMilliseconds is < 0)
            throw new ArgumentOutOfRangeException(nameof(entry), "Duration cannot be negative.");
        if (entry.Outcome == OperationalOutcome.Failed && entry.FailureCode is null)
            throw new ArgumentException("Failed events require an allowlisted failure code.", nameof(entry));
        if (entry.Outcome != OperationalOutcome.Failed && entry.FailureCode is not null)
            throw new ArgumentException("Failure code is only valid for failed events.", nameof(entry));

        var record = new PersistedRecord(
            DateTimeOffset.UtcNow, entry.OperationId, entry.EventCode,
            entry.Outcome, entry.DurationMilliseconds, entry.FailureCode);
        var line = JsonSerializer.Serialize(record, _jsonOptions) + Environment.NewLine;
        var bytes = Encoding.UTF8.GetByteCount(line);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_directory);
            var currentLength = File.Exists(_activePath) ? new FileInfo(_activePath).Length : 0;
            if (currentLength > 0 && currentLength + bytes > _maximumFileBytes)
                RotateFiles();
            await File.AppendAllTextAsync(_activePath, line, new UTF8Encoding(false), cancellationToken)
                .ConfigureAwait(false);
            PruneExpiredFiles();
        }
        finally
        {
            _gate.Release();
        }
    }

    private void RotateFiles()
    {
        var oldest = Path.Combine(_directory, $"operational.{_retainedFiles}.jsonl");
        if (File.Exists(oldest)) File.Delete(oldest);
        for (var index = _retainedFiles - 1; index >= 1; index--)
        {
            var source = Path.Combine(_directory, $"operational.{index}.jsonl");
            var destination = Path.Combine(_directory, $"operational.{index + 1}.jsonl");
            if (File.Exists(source)) File.Move(source, destination, true);
        }
        if (File.Exists(_activePath))
            File.Move(_activePath, Path.Combine(_directory, "operational.1.jsonl"), true);
    }

    private void PruneExpiredFiles()
    {
        var cutoff = DateTime.UtcNow - _retention;
        foreach (var file in Directory.EnumerateFiles(_directory, "operational*.jsonl"))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff) File.Delete(file);
            }
            catch (IOException) { /* Retention is best-effort; logging remains available. */ }
            catch (UnauthorizedAccessException) { /* Do not fail application startup for cleanup. */ }
        }
    }

    public ValueTask DisposeAsync()
    {
        _gate.Dispose();
        return ValueTask.CompletedTask;
    }

    private sealed record PersistedRecord(
        DateTimeOffset TimestampUtc,
        Guid OperationId,
        OperationalEventCode EventCode,
        OperationalOutcome Outcome,
        long? DurationMilliseconds,
        OperationalFailureCode? FailureCode);
}
