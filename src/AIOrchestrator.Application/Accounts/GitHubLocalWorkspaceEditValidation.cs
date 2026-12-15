using System.Security.Cryptography;
using System.Text;
using AIOrchestrator.Core.Execution;

namespace AIOrchestrator.Application.Accounts;

/// <summary>
/// A read-only snapshot of the exact preconditions required before a future approved edit.
/// This result is diagnostic data only and never authorizes or performs a write.
/// </summary>
public sealed record GitHubWorktreeEditPrecondition(
    string RelativePath,
    string Operation,
    string? ExpectedSha256,
    bool TargetExists,
    string? CurrentSha256,
    long? CurrentLength,
    string? CurrentContent = null);

public sealed record GitHubWorktreeEditValidation(
    long RepositoryId,
    string RepositoryFullName,
    string WorktreeId,
    string CommitSha,
    IReadOnlyList<GitHubWorktreeEditPrecondition> Edits);

/// <summary>
/// Read-only preflight for bounded implementation proposals. Actual application must
/// repeat every check immediately before writing and consume a separate one-use approval.
/// </summary>
public sealed partial class GitHubLocalWorkspaceService
{
    private const int MaximumProposedEdits = 18;
    private const int MaximumProposedFileCharacters = 4_000;
    private const int MaximumProposedTotalCharacters = 60_000;
    private const int MaximumReplacementFileBytes = 8 * 1024;

    public async Task<GitHubWorktreeEditValidation> ValidateProposedEditsAsync(
        string worktreeId,
        string expectedCommitSha,
        IReadOnlyList<ProposedFileEdit> edits,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(edits);
        if (!IsCommitId(expectedCommitSha))
            throw new ArgumentException("A valid worktree commit SHA is required.", nameof(expectedCommitSha));
        if (edits.Count is < 1 or > MaximumProposedEdits)
            throw new ArgumentException($"A proposal must contain between 1 and {MaximumProposedEdits} edits.", nameof(edits));

        var workspace = await GetSelectedWorkspaceAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Clone the selected repository locally before validating edits.");
        var worktree = await GetManagedDetachedWorktreeAsync(worktreeId, cancellationToken)
            .ConfigureAwait(false);
        var currentWorkspace = await GetSelectedWorkspaceAsync(cancellationToken).ConfigureAwait(false);
        if (currentWorkspace is null ||
            currentWorkspace.RepositoryId != workspace.RepositoryId ||
            !string.Equals(currentWorkspace.FullName, workspace.FullName, StringComparison.Ordinal) ||
            !string.Equals(currentWorkspace.BareRepositoryPath, workspace.BareRepositoryPath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException("The selected repository changed during edit preflight.");
        if (!worktree.IsDetached)
            throw new InvalidOperationException("Edits are limited to application-managed detached worktrees.");
        if (worktree.IsDirty)
            throw new InvalidOperationException("The selected worktree is dirty. Commit, move, or remove its existing changes before requesting edit approval.");
        if (!string.Equals(worktree.CommitSha, expectedCommitSha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The selected worktree HEAD changed after the proposal was generated.");
        if (workspace.RepositoryId <= 0 || string.IsNullOrWhiteSpace(workspace.FullName))
            throw new InvalidDataException("The selected repository identity is invalid.");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<GitHubWorktreeEditPrecondition>(edits.Count);
        var totalCharacters = 0;

        foreach (var edit in edits)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (edit is null || edit.Content is null ||
                edit.Content.Length > MaximumProposedFileCharacters ||
                edit.Content.Any(character => character == '\0' ||
                    (char.IsControl(character) && character is not ('\r' or '\n' or '\t'))))
                throw new InvalidDataException("A proposed edit contains missing, oversized, or unsupported file content.");

            totalCharacters = checked(totalCharacters + edit.Content.Length);
            if (totalCharacters > MaximumProposedTotalCharacters)
                throw new InvalidDataException("The proposed edits exceed the aggregate content limit.");

            var relativePath = NormalizeSelectedRelativePath(edit.RelativePath);
            var displayPath = relativePath.Replace(Path.DirectorySeparatorChar, '/');
            if (!seen.Add(displayPath))
                throw new InvalidDataException("A proposal contains duplicate target paths.");
            ValidateEditPathSegments(relativePath);
            if (IsSensitiveContextPath(relativePath))
                throw new InvalidDataException("The proposed target is excluded by the sensitive-file policy.");

            if (edit.Operation is not ("replace" or "create"))
                throw new InvalidDataException("The proposed edit operation is unsupported.");

            if (edit.Operation == "replace")
            {
                if (!IsSha256(edit.ExpectedSha256))
                    throw new InvalidDataException("A replacement must include an exact SHA-256 precondition.");
            }
            else if (edit.ExpectedSha256 is not null)
            {
                throw new InvalidDataException("A new-file proposal must not include an existing-file hash.");
            }

            var fullPath = Path.GetFullPath(Path.Combine(worktree.Path, relativePath));
            EnsureContained(worktree.Path, fullPath);
            EnsureSafePath(fullPath);
            var parent = Path.GetDirectoryName(fullPath)
                ?? throw new InvalidDataException("The proposed target has no parent directory.");
            if (!Directory.Exists(parent))
                throw new InvalidDataException("The proposed target's parent directory must already exist.");
            EnsureSafePath(parent);

            if (edit.Operation == "create")
            {
                if (PathEntryExists(fullPath))
                    throw new InvalidOperationException($"The proposed new-file target already exists: {displayPath}");
                results.Add(new GitHubWorktreeEditPrecondition(
                    displayPath, edit.Operation, null, false, null, null));
                continue;
            }

            if (!File.Exists(fullPath))
                throw new InvalidOperationException($"The proposed replacement target no longer exists: {displayPath}");

            var attributes = File.GetAttributes(fullPath);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException("A proposed replacement target is a directory or reparse point.");

            var bytes = await ReadBoundedFileAsync(
                fullPath, MaximumReplacementFileBytes, cancellationToken).ConfigureAwait(false);
            if (bytes is null)
                throw new InvalidDataException("A proposed replacement target exceeds the 8 KiB source-file limit.");

            string existingText;
            try
            {
                existingText = new UTF8Encoding(false, true).GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                throw new InvalidDataException("A proposed replacement target is not strict UTF-8 text.");
            }
            if (existingText.Any(character => character == '\0' ||
                (char.IsControl(character) && character is not ('\r' or '\n' or '\t'))))
                throw new InvalidDataException("A proposed replacement target contains binary or unsupported control characters.");

            EnsureSafePath(fullPath);
            if ((File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("A proposed replacement target became a reparse point.");

            var currentHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            if (!FixedHashEquals(edit.ExpectedSha256!, currentHash))
                throw new InvalidOperationException($"The proposed replacement hash does not match the current file: {displayPath}");

            results.Add(new GitHubWorktreeEditPrecondition(
                displayPath, edit.Operation, edit.ExpectedSha256, true, currentHash, bytes.LongLength, existingText));
        }

        return new GitHubWorktreeEditValidation(
            workspace.RepositoryId, workspace.FullName, worktree.Id, worktree.CommitSha, results);
    }

    private static void ValidateEditPathSegments(string relativePath)
    {
        foreach (var segment in relativePath.Replace('\\', '/').Split('/'))
        {
            if (segment.Length == 0 || segment.EndsWith(' ') || segment.EndsWith('.') ||
                segment.IndexOfAny(['<', '>', '"', '|', '?', '*']) >= 0)
                throw new InvalidDataException("The proposed target contains an invalid Windows path segment.");

            var deviceName = segment.Split('.')[0];
            if (deviceName.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
                deviceName.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
                deviceName.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
                deviceName.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
                (deviceName.Length == 4 &&
                    (deviceName.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                     deviceName.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
                    deviceName[3] is >= '1' and <= '9')
                )
                throw new InvalidDataException("The proposed target uses a reserved Windows device name.");
        }
    }

    private static bool PathEntryExists(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static bool IsSha256(string? value)
    {
        if (value is null || value.Length != 64 || value.Any(character => !Uri.IsHexDigit(character)))
            return false;
        return true;
    }

    private static bool FixedHashEquals(string expected, string actual)
    {
        try
        {
            return CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(expected), Convert.FromHexString(actual));
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
