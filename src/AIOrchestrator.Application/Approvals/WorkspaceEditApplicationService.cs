using AIOrchestrator.Application.Accounts;

namespace AIOrchestrator.Application.Approvals;

/// <summary>
/// Minimal filesystem boundary used by the approved workspace-edit transaction.
/// Implementations must create durable files and use same-volume atomic rename/replace.
/// </summary>
public interface IWorkspaceEditFileSystem
{
    byte[]? ReadBoundedFile(string path, int maximumBytes);
    Task WriteDurableFileAsync(string path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken);
    void MoveFile(string source, string destination, bool overwrite);
    void ReplaceFile(string source, string destination, string backup);
    void DeleteFile(string path);
}

/// <summary>Physical filesystem implementation for local managed worktrees.</summary>
public sealed class PhysicalWorkspaceEditFileSystem : IWorkspaceEditFileSystem
{
    public byte[]? ReadBoundedFile(string path, int maximumBytes)
    {
        if (maximumBytes < 0) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 8192, FileOptions.SequentialScan);
        if (stream.Length > maximumBytes) return null;

        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            var read = stream.Read(chunk, 0, chunk.Length);
            if (read == 0) break;
            if (buffer.Length + read > maximumBytes) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    public async Task WriteDurableFileAsync(
        string path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 8192, FileOptions.Asynchronous | FileOptions.WriteThrough);
        await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        stream.Flush(flushToDisk: true);
    }

    public void MoveFile(string source, string destination, bool overwrite) =>
        File.Move(source, destination, overwrite);

    public void ReplaceFile(string source, string destination, string backup) =>
        File.Replace(source, destination, backup, ignoreMetadataErrors: true);

    public void DeleteFile(string path) => File.Delete(path);
}

public sealed record WorkspaceEditApplicationResult(
    string WorktreeId,
    string CommitSha,
    IReadOnlyList<string> AppliedPaths,
    IReadOnlyList<string> CleanupWarnings,
    string? RecoveryDirectory);

/// <summary>
/// Reports a failed apply attempt. The approval plan is consumed in memory and cannot be
/// replayed. Rollback failures and the recovery directory identify any files needing review.
/// </summary>
public sealed class WorkspaceEditApplicationException : IOException
{
    public WorkspaceEditApplicationException(
        string message,
        IReadOnlyList<string> changedPaths,
        IReadOnlyList<string> rollbackFailures,
        IReadOnlyList<string> cleanupWarnings,
        string? recoveryDirectory,
        Exception innerException)
        : base(message, innerException)
    {
        ChangedPaths = changedPaths;
        RollbackFailures = rollbackFailures;
        CleanupWarnings = cleanupWarnings;
        RecoveryDirectory = recoveryDirectory;
    }

    public IReadOnlyList<string> ChangedPaths { get; }
    public IReadOnlyList<string> RollbackFailures { get; }
    public IReadOnlyList<string> CleanupWarnings { get; }
    public string? RecoveryDirectory { get; }
    public bool RollbackCompleted => RollbackFailures.Count == 0;
}

/// <summary>
/// Applies only an in-memory plan returned by the one-use approval consumer. This does not
/// stage, commit, push, create a PR, dispatch a workflow, or execute repository commands.
/// </summary>
public sealed class WorkspaceEditApplicationService
{
    private readonly GitHubLocalWorkspaceService _workspaces;

    public WorkspaceEditApplicationService(GitHubLocalWorkspaceService workspaces) =>
        _workspaces = workspaces ?? throw new ArgumentNullException(nameof(workspaces));

    public Task<WorkspaceEditApplicationResult> ApplyConsumedAsync(
        ConsumedWorkspaceEditPlan plan,
        CancellationToken cancellationToken) =>
        _workspaces.ApplyConsumedWorkspaceEditPlanAsync(plan, cancellationToken);
}
