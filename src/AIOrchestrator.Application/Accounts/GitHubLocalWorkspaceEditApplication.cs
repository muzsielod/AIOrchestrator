using System.Security.Cryptography;
using System.Text;
using AIOrchestrator.Application.Approvals;
using AIOrchestrator.Core.Execution;

namespace AIOrchestrator.Application.Accounts;

/// <summary>
/// Applies a consumed, one-use approval plan to one registered detached worktree.
/// Transaction files live beside (not inside) the worktree so the final clean-state
/// preflight remains meaningful. Each target replacement is atomic; a failed multi-file
/// operation rolls back completed replacements where it is still safe to do so.
/// </summary>
public sealed partial class GitHubLocalWorkspaceService
{
    private const int MaximumAppliedFileCharacters = 4_000;
    private const int MaximumAppliedFileBytes = 12 * 1024;
    private const int MaximumAppliedTotalBytes = 256 * 1024;
    private static readonly UTF8Encoding StrictWorkspaceUtf8 = new(false, true);

    public async Task<WorkspaceEditApplicationResult> ApplyConsumedWorkspaceEditPlanAsync(
        ConsumedWorkspaceEditPlan plan,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var gateKey = plan.RepositoryId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + plan.WorktreeId;
        var gate = _workspaceEditApplyGates.GetOrAdd(gateKey, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ApplyConsumedWorkspaceEditPlanCoreAsync(plan, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<WorkspaceEditApplicationResult> ApplyConsumedWorkspaceEditPlanCoreAsync(
        ConsumedWorkspaceEditPlan plan,
        CancellationToken cancellationToken)
    {
        if (!plan.TryBeginApply())
            throw new InvalidOperationException("This consumed workspace-edit plan has already been used.");

        if (plan.RepositoryId <= 0 ||
            string.IsNullOrWhiteSpace(plan.RepositoryFullName) ||
            plan.RepositoryFullName.Length > 202 ||
            plan.RepositoryFullName.Any(char.IsControl) ||
            !IsCommitId(plan.CommitSha) ||
            !Guid.TryParseExact(plan.WorktreeId, "N", out _) ||
            string.IsNullOrWhiteSpace(plan.Summary) ||
            plan.Summary.Length > 500 ||
            plan.Summary.Any(char.IsControl) ||
            plan.Edits is null || plan.Edits.Count is < 1 or > MaximumProposedEdits)
            throw new InvalidDataException("The consumed workspace-edit plan is invalid or exceeds the supported bounds.");

        var proposalEdits = new ProposedFileEdit[plan.Edits.Count];
        var proposedBytes = new byte[plan.Edits.Count][];
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var totalBytes = 0;

        try
        {
            for (var index = 0; index < plan.Edits.Count; index++)
            {
                var edit = plan.Edits[index];
                if (edit is null || edit.Content is null ||
                    edit.Content.Length > MaximumAppliedFileCharacters ||
                    edit.Content.Any(character => character == '\0' ||
                        (char.IsControl(character) && character is not ('\r' or '\n' or '\t'))))
                    throw new InvalidDataException("An approved edit contains missing, oversized, or unsupported text content.");

                var relativePath = NormalizeSelectedRelativePath(edit.RelativePath);
                var displayPath = relativePath.Replace(Path.DirectorySeparatorChar, '/');
                if (!string.Equals(displayPath, edit.RelativePath, StringComparison.Ordinal) ||
                    !seenPaths.Add(displayPath))
                    throw new InvalidDataException("The approved edit paths are not canonical or contain duplicates.");

                ValidateEditPathSegments(relativePath);
                if (IsSensitiveContextPath(relativePath))
                    throw new InvalidDataException("The approved edit targets a path excluded by the sensitive-file policy.");

                if (edit.Operation == "create")
                {
                    if (edit.ExpectedSha256 is not null || edit.TargetExists || edit.CurrentSha256 is not null)
                        throw new InvalidDataException("The approved create operation contains an invalid absence precondition.");
                }
                else if (edit.Operation == "replace")
                {
                    if (!edit.TargetExists ||
                        !IsSha256(edit.ExpectedSha256) ||
                        !IsSha256(edit.CurrentSha256) ||
                        !FixedHashEquals(edit.ExpectedSha256!, edit.CurrentSha256!))
                        throw new InvalidDataException("The approved replacement operation contains an invalid file-hash precondition.");
                }
                else
                {
                    throw new InvalidDataException("The approved workspace-edit operation is unsupported.");
                }

                byte[] contentBytes;
                try
                {
                    contentBytes = StrictWorkspaceUtf8.GetBytes(edit.Content);
                }
                catch (EncoderFallbackException exception)
                {
                    throw new InvalidDataException("An approved edit contains text that cannot be encoded as strict UTF-8.", exception);
                }

                if (contentBytes.Length > MaximumAppliedFileBytes ||
                    (totalBytes = checked(totalBytes + contentBytes.Length)) > MaximumAppliedTotalBytes)
                {
                    CryptographicOperations.ZeroMemory(contentBytes);
                    throw new InvalidDataException("The approved edits exceed the supported UTF-8 byte limit.");
                }

                var contentHash = Convert.ToHexString(SHA256.HashData(contentBytes)).ToLowerInvariant();
                if (!IsSha256(edit.ProposedSha256) ||
                    !FixedHashEquals(edit.ProposedSha256, contentHash))
                {
                    CryptographicOperations.ZeroMemory(contentBytes);
                    throw new InvalidDataException("An approved edit's content no longer matches its approved SHA-256 hash.");
                }

                proposedBytes[index] = contentBytes;
                proposalEdits[index] = new ProposedFileEdit(
                    displayPath, edit.Operation, edit.ExpectedSha256, edit.Content);
            }

            // Revalidate the exact repository, detached worktree, HEAD, cleanliness and all
            // original target hashes before creating any transaction material.
            var preflight = await ValidateProposedEditsAsync(
                plan.WorktreeId, plan.CommitSha, proposalEdits, cancellationToken).ConfigureAwait(false);
            VerifyApplicationPreflight(plan, preflight);

            var selection = await GetSelectionAsync(cancellationToken).ConfigureAwait(false);
            if (selection.RepositoryId != plan.RepositoryId ||
                !string.Equals(selection.FullName, plan.RepositoryFullName, StringComparison.Ordinal))
                throw new InvalidOperationException("The selected repository changed before the approved edits could be applied.");

            var workspace = await GetSelectedWorkspaceAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The selected repository's local clone is missing.");
            if (workspace.RepositoryId != plan.RepositoryId ||
                !string.Equals(workspace.FullName, plan.RepositoryFullName, StringComparison.Ordinal))
                throw new InvalidOperationException("The current local clone does not match the approved repository.");

            var paths = GetPaths(selection);
            var worktree = await GetManagedDetachedWorktreeAsync(plan.WorktreeId, cancellationToken)
                .ConfigureAwait(false);
            var expectedWorktreePath = Path.GetFullPath(Path.Combine(paths.WorktreeRoot, plan.WorktreeId));
            if (!worktree.IsDetached ||
                worktree.IsDirty ||
                !string.Equals(worktree.CommitSha, plan.CommitSha, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetFullPath(worktree.Path), expectedWorktreePath, _pathComparison))
                throw new InvalidOperationException("The approved worktree is no longer the same clean, detached worktree.");

            EnsureSafePath(workspace.RepositoryDirectory);
            var transactionDirectory = Path.Combine(
                workspace.RepositoryDirectory, ".aiorchestrator-edit-" + Guid.NewGuid().ToString("N"));
            EnsureContained(workspace.RepositoryDirectory, transactionDirectory);
            if (PathEntryExists(transactionDirectory))
                throw new IOException("The generated workspace-edit transaction path already exists.");

            Directory.CreateDirectory(transactionDirectory);
            EnsureSafePath(transactionDirectory);

            var prepared = new List<PreparedWorkspaceEdit>(plan.Edits.Count);
            var preserveRecovery = false;
            try
            {
                // Prepare and durably flush every proposed file outside the Git worktree.
                // This keeps the worktree clean until the final pre-write validation passes.
                for (var index = 0; index < plan.Edits.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var edit = plan.Edits[index];
                    var relativePath = NormalizeSelectedRelativePath(edit.RelativePath);
                    var fullPath = Path.GetFullPath(Path.Combine(worktree.Path, relativePath));
                    EnsureContained(worktree.Path, fullPath);
                    EnsureSafePath(fullPath);

                    var parent = Path.GetDirectoryName(fullPath)
                        ?? throw new InvalidDataException("An approved target has no parent directory.");
                    if (!Directory.Exists(parent))
                        throw new InvalidDataException("An approved target's parent directory no longer exists.");
                    EnsureSafePath(parent);

                    if (edit.Operation == "create")
                    {
                        if (PathEntryExists(fullPath))
                            throw new InvalidOperationException($"The approved create target now exists: {edit.RelativePath}");
                    }
                    else
                    {
                        EnsureRegularWorkspaceFile(fullPath);
                        var currentBytes = _workspaceEditFileSystem.ReadBoundedFile(
                            fullPath, MaximumReplacementFileBytes);
                        if (currentBytes is null)
                            throw new InvalidDataException($"The replacement target exceeds the 8 KiB source-file limit: {edit.RelativePath}");
                        try
                        {
                            EnsureStrictWorkspaceText(currentBytes, edit.RelativePath);
                            var currentHash = Convert.ToHexString(SHA256.HashData(currentBytes)).ToLowerInvariant();
                            if (!FixedHashEquals(edit.CurrentSha256!, currentHash))
                                throw new InvalidOperationException($"A replacement target changed after approval: {edit.RelativePath}");
                        }
                        finally
                        {
                            CryptographicOperations.ZeroMemory(currentBytes);
                        }
                    }

                    var temporaryPath = Path.Combine(
                        transactionDirectory, "proposed-" + index.ToString("D2") + "-" +
                        Guid.NewGuid().ToString("N") + ".tmp");
                    EnsureContained(transactionDirectory, temporaryPath);
                    EnsureSafePath(temporaryPath);
                    if (PathEntryExists(temporaryPath))
                        throw new IOException("A generated workspace-edit temporary file already exists.");

                    await _workspaceEditFileSystem.WriteDurableFileAsync(
                        temporaryPath, proposedBytes[index], cancellationToken).ConfigureAwait(false);
                    EnsureRegularWorkspaceFile(temporaryPath);
                    var stagedBytes = _workspaceEditFileSystem.ReadBoundedFile(
                        temporaryPath, proposedBytes[index].Length);
                    if (stagedBytes is null)
                        throw new InvalidDataException("A staged workspace-edit file exceeds its approved size.");
                    try
                    {
                        var stagedHash = Convert.ToHexString(SHA256.HashData(stagedBytes)).ToLowerInvariant();
                        if (!FixedHashEquals(plan.Edits[index].ProposedSha256, stagedHash))
                            throw new InvalidDataException("A staged workspace-edit file does not match its approved content hash.");
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(stagedBytes);
                    }

                    prepared.Add(new PreparedWorkspaceEdit(
                        edit.RelativePath, edit.Operation, edit.ExpectedSha256,
                        edit.CurrentSha256, edit.ProposedSha256, proposedBytes[index],
                        fullPath, temporaryPath));
                }

                // Staging is outside the worktree. Repeat Git/HEAD/cleanliness and file
                // preflight after all temporary files have been flushed, immediately before
                // the transaction begins.
                var finalPreflight = await ValidateProposedEditsAsync(
                    plan.WorktreeId, plan.CommitSha, proposalEdits, cancellationToken).ConfigureAwait(false);
                VerifyApplicationPreflight(plan, finalPreflight);
                cancellationToken.ThrowIfCancellationRequested();

                var changedPaths = new List<string>();
                try
                {
                    // Once the first atomic mutation starts, finish or roll back without
                    // honoring cancellation halfway through the file set.
                    for (var index = 0; index < prepared.Count; index++)
                    {
                        var item = prepared[index];
                        EnsureSafePath(worktree.Path);
                        EnsureSafePath(transactionDirectory);
                        EnsureSafePath(item.FullPath);
                        var parent = Path.GetDirectoryName(item.FullPath)
                            ?? throw new InvalidDataException("An approved target has no parent directory.");
                        EnsureSafePath(parent);

                        if (item.Operation == "create")
                        {
                            if (PathEntryExists(item.FullPath))
                                throw new InvalidOperationException($"The approved create target appeared before its atomic write: {item.RelativePath}");
                            _workspaceEditFileSystem.MoveFile(item.TemporaryPath, item.FullPath, overwrite: false);
                            item.WasApplied = true;
                        }
                        else
                        {
                            EnsureRegularWorkspaceFile(item.FullPath);
                            var currentBytes = _workspaceEditFileSystem.ReadBoundedFile(
                                item.FullPath, MaximumReplacementFileBytes);
                            if (currentBytes is null)
                                throw new InvalidDataException($"The replacement target exceeds the 8 KiB source-file limit: {item.RelativePath}");
                            try
                            {
                                EnsureStrictWorkspaceText(currentBytes, item.RelativePath);
                                var currentHash = Convert.ToHexString(SHA256.HashData(currentBytes)).ToLowerInvariant();
                                if (!FixedHashEquals(item.CurrentSha256!, currentHash))
                                    throw new InvalidOperationException($"A replacement target changed immediately before its atomic write: {item.RelativePath}");
                            }
                            finally
                            {
                                CryptographicOperations.ZeroMemory(currentBytes);
                            }

                            item.BackupPath = Path.Combine(
                                transactionDirectory, "backup-" + index.ToString("D2") + "-" +
                                Guid.NewGuid().ToString("N") + ".bak");
                            EnsureContained(transactionDirectory, item.BackupPath);
                            EnsureSafePath(item.BackupPath);
                            _workspaceEditFileSystem.ReplaceFile(
                                item.TemporaryPath, item.FullPath, item.BackupPath);
                            item.WasApplied = true;

                            // File.Replace atomically installs the approved file and moves the
                            // previous directory entry to the backup. Verify the backup is the
                            // exact expected source before treating this step as valid.
                            if (!PathEntryExists(item.BackupPath))
                                throw new IOException($"The original file backup was not created: {item.RelativePath}");
                            var backupAttributes = File.GetAttributes(item.BackupPath);
                            if ((backupAttributes & FileAttributes.Directory) != 0)
                                throw new InvalidDataException($"The original file backup is not a regular file: {item.RelativePath}");
                            if ((backupAttributes & FileAttributes.ReparsePoint) == 0)
                            {
                                var backupBytes = _workspaceEditFileSystem.ReadBoundedFile(
                                    item.BackupPath, MaximumReplacementFileBytes);
                                if (backupBytes is null)
                                    throw new InvalidDataException($"The original file backup exceeds its expected size: {item.RelativePath}");
                                try
                                {
                                    item.BackupSha256 = Convert.ToHexString(SHA256.HashData(backupBytes)).ToLowerInvariant();
                                    if (!FixedHashEquals(item.CurrentSha256!, item.BackupSha256))
                                        throw new InvalidOperationException($"A replacement target changed during atomic replacement: {item.RelativePath}");
                                }
                                finally
                                {
                                    CryptographicOperations.ZeroMemory(backupBytes);
                                }
                            }
                            else
                            {
                                // Preserve an unexpected reparse-point entry by moving it back
                                // during rollback; never open or follow it.
                                item.BackupWasReparsePoint = true;
                                throw new InvalidDataException($"A replacement target became a reparse point during apply: {item.RelativePath}");
                            }
                        }

                        EnsureRegularWorkspaceFile(item.FullPath);
                        var resultBytes = _workspaceEditFileSystem.ReadBoundedFile(
                            item.FullPath, item.ProposedBytes.Length);
                        if (resultBytes is null)
                            throw new InvalidDataException($"The applied file exceeds its approved content size: {item.RelativePath}");
                        try
                        {
                            var resultHash = Convert.ToHexString(SHA256.HashData(resultBytes)).ToLowerInvariant();
                            if (!FixedHashEquals(item.ProposedSha256, resultHash))
                                throw new InvalidDataException($"The applied file does not match its approved content hash: {item.RelativePath}");
                        }
                        finally
                        {
                            CryptographicOperations.ZeroMemory(resultBytes);
                        }

                        changedPaths.Add(item.RelativePath);
                    }
                }
                catch (Exception applyException)
                {
                    // Account for an atomic operation that completed but threw before its
                    // success was observed by the caller.
                    ReconcilePossiblyCompletedOperations(prepared);
                    var rollbackFailures = RollbackWorkspaceEdits(prepared);
                    preserveRecovery = rollbackFailures.Count > 0;
                    var failureCleanupWarnings = preserveRecovery
                        ? Array.Empty<string>()
                        : CleanupTransactionDirectory(transactionDirectory);
                    if (failureCleanupWarnings.Count > 0)
                        preserveRecovery = true;

                    var recoveryDirectory = preserveRecovery ? transactionDirectory : null;
                    var changed = prepared.Where(item => item.WasApplied)
                        .Select(item => item.RelativePath).Distinct(StringComparer.Ordinal).ToArray();
                    var message = rollbackFailures.Count > 0
                        ? "Applying the approved workspace edits failed and rollback was incomplete. Review the recovery directory before continuing."
                        : failureCleanupWarnings.Count > 0
                            ? "Applying the approved workspace edits failed. Workspace files were rolled back, but temporary transaction cleanup was incomplete; review the recovery directory."
                            : "Applying the approved workspace edits failed. All workspace files changed by this attempt were rolled back.";
                    throw new WorkspaceEditApplicationException(
                        message, changed, rollbackFailures, failureCleanupWarnings, recoveryDirectory, applyException);
                }

                var cleanupWarnings = CleanupTransactionDirectory(transactionDirectory);
                preserveRecovery = cleanupWarnings.Count > 0;
                return new WorkspaceEditApplicationResult(
                    plan.WorktreeId, plan.CommitSha,
                    prepared.Select(item => item.RelativePath).ToArray(),
                    cleanupWarnings,
                    preserveRecovery ? transactionDirectory : null);
            }
            finally
            {
                // Proposed content is already in the DPAPI checkpoint and is held in memory
                // only for this one apply attempt. Clear the byte buffers before returning.
                foreach (var item in prepared)
                    CryptographicOperations.ZeroMemory(item.ProposedBytes);
                if (!preserveRecovery)
                    _ = CleanupTransactionDirectory(transactionDirectory);
            }
        }
        finally
        {
            foreach (var bytes in proposedBytes)
                if (bytes is not null)
                    CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static void VerifyApplicationPreflight(
        ConsumedWorkspaceEditPlan plan,
        GitHubWorktreeEditValidation validation)
    {
        if (validation.RepositoryId != plan.RepositoryId ||
            !string.Equals(validation.RepositoryFullName, plan.RepositoryFullName, StringComparison.Ordinal) ||
            !string.Equals(validation.WorktreeId, plan.WorktreeId, StringComparison.Ordinal) ||
            !string.Equals(validation.CommitSha, plan.CommitSha, StringComparison.OrdinalIgnoreCase) ||
            validation.Edits.Count != plan.Edits.Count)
            throw new InvalidDataException("The current workspace does not match the exact approved plan.");

        for (var index = 0; index < plan.Edits.Count; index++)
        {
            var expected = plan.Edits[index];
            var actual = validation.Edits[index];
            if (!string.Equals(expected.RelativePath, actual.RelativePath, StringComparison.Ordinal) ||
                !string.Equals(expected.Operation, actual.Operation, StringComparison.Ordinal) ||
                !string.Equals(expected.ExpectedSha256, actual.ExpectedSha256, StringComparison.OrdinalIgnoreCase) ||
                expected.TargetExists != actual.TargetExists ||
                !string.Equals(expected.CurrentSha256, actual.CurrentSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("A workspace file no longer matches its approved preconditions.");
        }
    }

    private void EnsureRegularWorkspaceFile(string path)
    {
        EnsureSafePath(path);
        if (!PathEntryExists(path))
            throw new FileNotFoundException("An approved workspace file is missing.", path);
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("An approved workspace target is a directory or reparse point.");
    }

    private static void EnsureStrictWorkspaceText(byte[] bytes, string relativePath)
    {
        string content;
        try
        {
            content = StrictWorkspaceUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException($"The replacement target is not strict UTF-8 text: {relativePath}", exception);
        }

        if (content.Any(character => character == '\0' ||
            (char.IsControl(character) && character is not ('\r' or '\n' or '\t'))))
            throw new InvalidDataException($"The replacement target contains binary or unsupported control characters: {relativePath}");
    }

    private void ReconcilePossiblyCompletedOperations(IReadOnlyList<PreparedWorkspaceEdit> prepared)
    {
        foreach (var item in prepared.Where(item => !item.WasApplied))
        {
            try
            {
                if (item.Operation == "replace" &&
                    item.BackupPath is not null &&
                    PathEntryExists(item.BackupPath))
                {
                    item.WasApplied = true;
                    continue;
                }

                if (item.Operation == "create" &&
                    !PathEntryExists(item.TemporaryPath) &&
                    PathEntryExists(item.FullPath))
                {
                    EnsureRegularWorkspaceFile(item.FullPath);
                    var bytes = _workspaceEditFileSystem.ReadBoundedFile(item.FullPath, item.ProposedBytes.Length);
                    if (bytes is null) continue;
                    try
                    {
                        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                        item.WasApplied = FixedHashEquals(item.ProposedSha256, hash);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(bytes);
                    }
                }
            }
            catch
            {
                // The rollback pass below will report any path whose state cannot be
                // reconciled safely. Do not overwrite an uncertain target.
            }
        }
    }

    private IReadOnlyList<string> RollbackWorkspaceEdits(IReadOnlyList<PreparedWorkspaceEdit> prepared)
    {
        var failures = new List<string>();
        foreach (var item in prepared.Reverse().Where(item => item.WasApplied))
        {
            string? capturedPath = null;
            var captureMoved = false;
            try
            {
                EnsureSafePath(item.FullPath);
                var parent = Path.GetDirectoryName(item.FullPath)
                    ?? throw new InvalidDataException("The rollback target has no parent directory.");
                EnsureSafePath(parent);

                if (PathEntryExists(item.FullPath))
                {
                    // Atomically move the current target aside before deciding whether it
                    // still contains our proposed bytes. This prevents a read/hash/delete
                    // race from destroying an intervening user edit.
                    var transactionDirectory = Path.GetDirectoryName(item.TemporaryPath)
                        ?? throw new InvalidDataException("The transaction directory is missing.");
                    capturedPath = Path.Combine(
                        transactionDirectory, "rollback-capture-" + Guid.NewGuid().ToString("N") + ".tmp");
                    EnsureContained(transactionDirectory, capturedPath);
                    EnsureSafePath(capturedPath);
                    _workspaceEditFileSystem.MoveFile(item.FullPath, capturedPath, overwrite: false);
                    captureMoved = true;
                }

                if (item.Operation == "create")
                {
                    if (!captureMoved)
                        continue;

                    var capturedAttributes = File.GetAttributes(capturedPath!);
                    if ((capturedAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    {
                        _workspaceEditFileSystem.MoveFile(capturedPath!, item.FullPath, overwrite: false);
                        captureMoved = false;
                        throw new InvalidDataException("The created target became a directory or reparse point; it was restored without being followed.");
                    }

                    var captured = _workspaceEditFileSystem.ReadBoundedFile(
                        capturedPath!, item.ProposedBytes.Length);
                    if (captured is null)
                    {
                        _workspaceEditFileSystem.MoveFile(capturedPath!, item.FullPath, overwrite: false);
                        captureMoved = false;
                        throw new InvalidDataException("The created target changed size after apply; it was restored without deletion.");
                    }
                    var isOurContent = false;
                    try
                    {
                        var hash = Convert.ToHexString(SHA256.HashData(captured)).ToLowerInvariant();
                        isOurContent = FixedHashEquals(item.ProposedSha256, hash);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(captured);
                    }

                    if (!isOurContent)
                    {
                        _workspaceEditFileSystem.MoveFile(capturedPath!, item.FullPath, overwrite: false);
                        captureMoved = false;
                        throw new InvalidOperationException("The created target changed after apply; the intervening file was restored and not deleted.");
                    }

                    _workspaceEditFileSystem.DeleteFile(capturedPath!);
                    captureMoved = false;
                    if (PathEntryExists(capturedPath!))
                        throw new IOException("The created file capture remains after rollback deletion.");
                }
                else
                {
                    if (captureMoved)
                    {
                        var capturedAttributes = File.GetAttributes(capturedPath!);
                        if ((capturedAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                        {
                            _workspaceEditFileSystem.MoveFile(capturedPath!, item.FullPath, overwrite: false);
                            captureMoved = false;
                            throw new InvalidDataException("The replacement target became a directory or reparse point; it was restored without being followed.");
                        }

                        var captured = _workspaceEditFileSystem.ReadBoundedFile(
                            capturedPath!, item.ProposedBytes.Length);
                        if (captured is null)
                        {
                            _workspaceEditFileSystem.MoveFile(capturedPath!, item.FullPath, overwrite: false);
                            captureMoved = false;
                            throw new InvalidDataException("The replacement target changed size after apply; it was restored.");
                        }
                        var isOurContent = false;
                        try
                        {
                            var hash = Convert.ToHexString(SHA256.HashData(captured)).ToLowerInvariant();
                            isOurContent = FixedHashEquals(item.ProposedSha256, hash);
                        }
                        finally
                        {
                            CryptographicOperations.ZeroMemory(captured);
                        }

                        if (!isOurContent)
                        {
                            _workspaceEditFileSystem.MoveFile(capturedPath!, item.FullPath, overwrite: false);
                            captureMoved = false;
                            throw new InvalidOperationException("The replacement target changed after apply; the intervening file was restored and not overwritten.");
                        }
                    }

                    if (item.BackupPath is null || !PathEntryExists(item.BackupPath))
                        throw new FileNotFoundException("The original replacement backup is missing.");

                    var backupAttributes = File.GetAttributes(item.BackupPath);
                    if ((backupAttributes & FileAttributes.Directory) != 0)
                        throw new InvalidDataException("The original replacement backup is a directory.");

                    try
                    {
                        _workspaceEditFileSystem.MoveFile(item.BackupPath, item.FullPath, overwrite: false);
                    }
                    catch
                    {
                        if (captureMoved && capturedPath is not null &&
                            !PathEntryExists(item.FullPath))
                        {
                            _workspaceEditFileSystem.MoveFile(capturedPath, item.FullPath, overwrite: false);
                            captureMoved = false;
                        }
                        throw;
                    }

                    if (!PathEntryExists(item.FullPath))
                        throw new IOException("The original replacement file was not restored.");
                    var restoredAttributes = File.GetAttributes(item.FullPath);
                    if ((restoredAttributes & FileAttributes.Directory) != 0)
                        throw new InvalidDataException("The restored replacement target is a directory.");
                    if (!item.BackupWasReparsePoint && item.BackupSha256 is not null &&
                        (restoredAttributes & FileAttributes.ReparsePoint) == 0)
                    {
                        var restored = _workspaceEditFileSystem.ReadBoundedFile(
                            item.FullPath, MaximumReplacementFileBytes);
                        if (restored is null)
                            throw new InvalidDataException("The restored replacement target exceeds its expected size.");
                        try
                        {
                            var restoredHash = Convert.ToHexString(SHA256.HashData(restored)).ToLowerInvariant();
                            if (!FixedHashEquals(item.BackupSha256, restoredHash))
                                throw new InvalidDataException("The restored replacement target does not match its backup.");
                        }
                        finally
                        {
                            CryptographicOperations.ZeroMemory(restored);
                        }
                    }

                    if (captureMoved && capturedPath is not null)
                    {
                        _workspaceEditFileSystem.DeleteFile(capturedPath);
                        captureMoved = false;
                        if (PathEntryExists(capturedPath))
                            throw new IOException("The proposed replacement capture remains after rollback.");
                    }
                }
            }
            catch (Exception exception)
            {
                // A failed capture restore remains in the transaction directory for manual
                // recovery. Do not delete it or overwrite a target whose state is uncertain.
                failures.Add(item.RelativePath + ": " + exception.Message);
            }
        }

        return failures;
    }

    private IReadOnlyList<string> CleanupTransactionDirectory(string transactionDirectory)
    {
        var warnings = new List<string>();
        try
        {
            EnsureSafePath(transactionDirectory);
            if (!Directory.Exists(transactionDirectory))
                return warnings;

            foreach (var entry in Directory.EnumerateFileSystemEntries(transactionDirectory))
            {
                try
                {
                    EnsureSafePath(entry);
                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.Directory) != 0 &&
                        (attributes & FileAttributes.ReparsePoint) == 0)
                        Directory.Delete(entry, recursive: false);
                    else
                        _workspaceEditFileSystem.DeleteFile(entry);
                }
                catch (Exception exception)
                {
                    warnings.Add(Path.GetFileName(entry) + ": " + exception.Message);
                }
            }

            if (Directory.Exists(transactionDirectory) &&
                !Directory.EnumerateFileSystemEntries(transactionDirectory).Any())
                Directory.Delete(transactionDirectory, recursive: false);
            if (Directory.Exists(transactionDirectory))
                warnings.Add("The transaction directory is not empty and could not be removed.");
        }
        catch (Exception exception)
        {
            warnings.Add("Transaction cleanup failed: " + exception.Message);
        }

        return warnings;
    }

    private sealed class PreparedWorkspaceEdit(
        string relativePath,
        string operation,
        string? expectedSha256,
        string? currentSha256,
        string proposedSha256,
        byte[] proposedBytes,
        string fullPath,
        string temporaryPath)
    {
        public string RelativePath { get; } = relativePath;
        public string Operation { get; } = operation;
        public string? ExpectedSha256 { get; } = expectedSha256;
        public string? CurrentSha256 { get; } = currentSha256;
        public string ProposedSha256 { get; } = proposedSha256;
        public byte[] ProposedBytes { get; } = proposedBytes;
        public string FullPath { get; } = fullPath;
        public string TemporaryPath { get; } = temporaryPath;
        public string? BackupPath { get; set; }
        public string? BackupSha256 { get; set; }
        public bool BackupWasReparsePoint { get; set; }
        public bool WasApplied { get; set; }
    }
}
