using System.Text;
using AIOrchestrator.Infrastructure.Execution;

namespace AIOrchestrator.Application.Accounts;

public sealed record GitHubLocalDiffPreview(
    string WorktreeId,
    string CommitSha,
    int ChangedFileCount,
    int AddedLines,
    int DeletedLines,
    string PatchText,
    IReadOnlyList<string> SkippedFiles,
    bool IsTruncated);

/// <summary>
/// Adds bounded local review operations to the GitHub workspace.
/// Nothing in this service writes to the remote repository.
/// </summary>
public sealed partial class GitHubLocalWorkspaceService
{
    private const int MaximumDiffCharacters = 512 * 1024;
    private const int MaximumUntrackedFiles = 100;
    private const int MaximumUntrackedFileBytes = 64 * 1024;
    private const int MaximumUntrackedTotalBytes = 256 * 1024;

    private readonly ILocalDotnetTestRunner? _dotnetTestRunner;

    public async Task<GitHubLocalDiffPreview> PreviewWorktreeDiffAsync(
        string worktreeId, CancellationToken cancellationToken)
    {
        var worktree = await GetManagedDetachedWorktreeAsync(worktreeId, cancellationToken)
            .ConfigureAwait(false);

        var tracked = await _git.RunAsync(
            _workspaceRoot,
            ["-C", worktree.Path, "diff", "--no-ext-diff", "--no-color", "--no-renames",
             "--no-textconv", "--unified=3", "HEAD", "--"],
            null, LocalCommandTimeout, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(tracked, "Git diff", accessToken: null);

        var untracked = await _git.RunAsync(
            _workspaceRoot,
            ["-C", worktree.Path, "ls-files", "--others", "--exclude-standard", "-z"],
            null, LocalCommandTimeout, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(untracked, "Git untracked-file listing", accessToken: null);

        var patch = new StringBuilder(Math.Min(tracked.StandardOutput.Length, MaximumDiffCharacters));
        var truncated = false;
        AppendBounded(patch, tracked.StandardOutput, ref truncated);

        var addedLines = 0;
        var deletedLines = 0;
        var trackedFiles = 0;
        CountDiffLines(tracked.StandardOutput, ref trackedFiles, ref addedLines, ref deletedLines);

        var skipped = new List<string>();
        var untrackedBytes = 0;
        var untrackedFiles = untracked.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        foreach (var relativePath in untrackedFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (truncated || patch.Length >= MaximumDiffCharacters)
            {
                truncated = true;
                break;
            }
            if (trackedFiles >= MaximumUntrackedFiles)
            {
                skipped.Add("[additional untracked files omitted: file-count limit]");
                truncated = true;
                break;
            }

            try
            {
                var fullPath = Path.GetFullPath(Path.Combine(worktree.Path, relativePath));
                EnsureContained(worktree.Path, fullPath);
                EnsureSafePath(fullPath);
                if (!File.Exists(fullPath))
                {
                    AddSkipped(skipped, relativePath);
                    continue;
                }

                var attributes = File.GetAttributes(fullPath);
                if ((attributes & FileAttributes.ReparsePoint) != 0 ||
                    (attributes & FileAttributes.Directory) != 0)
                {
                    AddSkipped(skipped, relativePath);
                    continue;
                }

                var remainingBytes = MaximumUntrackedTotalBytes - untrackedBytes;
                var fileLimit = Math.Min(MaximumUntrackedFileBytes, remainingBytes);
                if (fileLimit <= 0)
                {
                    AddSkipped(skipped, relativePath);
                    truncated = true;
                    continue;
                }

                var bytes = await ReadBoundedFileAsync(fullPath, fileLimit, cancellationToken)
                    .ConfigureAwait(false);
                if (bytes is null)
                {
                    AddSkipped(skipped, relativePath);
                    continue;
                }

                string content;
                try
                {
                    content = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                        .GetString(bytes);
                }
                catch (DecoderFallbackException)
                {
                    AddSkipped(skipped, relativePath);
                    continue;
                }

                if (content.Any(character =>
                    character == '\0' ||
                    (char.IsControl(character) && character is not ('\r' or '\n' or '\t'))))
                {
                    AddSkipped(skipped, relativePath);
                    continue;
                }

                untrackedBytes += bytes.Length;
                var normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal)
                    .Replace('\r', '\n');
                var lines = normalized.Split('\n');
                if (lines.Length > 0 && lines[^1].Length == 0)
                    lines = lines[..^1];

                var safePath = EscapePatchPath(relativePath);
                var filePatch = new StringBuilder();
                filePatch.Append("diff --git a/").Append(safePath).Append(" b/").Append(safePath).Append('\n');
                filePatch.Append("new file mode 100644\n");
                filePatch.Append("--- /dev/null\n");
                filePatch.Append("+++ b/").Append(safePath).Append('\n');
                filePatch.Append("@@ -0,0 +1,").Append(lines.Length).Append(" @@\n");
                foreach (var line in lines)
                    filePatch.Append('+').Append(line).Append('\n');

                var beforeLength = patch.Length;
                AppendBounded(patch, filePatch.ToString(), ref truncated);
                if (patch.Length > beforeLength)
                {
                    trackedFiles++;
                    addedLines += lines.Length;
                }
            }
            catch (InvalidDataException)
            {
                AddSkipped(skipped, relativePath);
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                AddSkipped(skipped, relativePath);
            }
        }

        return new GitHubLocalDiffPreview(
            worktree.Id,
            worktree.CommitSha,
            trackedFiles,
            addedLines,
            deletedLines,
            patch.ToString(),
            skipped,
            truncated);
    }

    /// <summary>
    /// Runs only the fixed AIOrchestrator solution test command in a registered detached worktree.
    /// The caller must obtain explicit user confirmation before invoking this method.
    /// </summary>
    public async Task<DotnetTestRunResult> RunWorktreeTestsAsync(
        string worktreeId, CancellationToken cancellationToken)
    {
        if (_dotnetTestRunner is null)
            throw new InvalidOperationException("The local .NET test runner is not configured.");

        var worktree = await GetManagedDetachedWorktreeAsync(worktreeId, cancellationToken)
            .ConfigureAwait(false);
        var solutionPath = Path.Combine(worktree.Path, "AIOrchestrator.sln");
        if (!File.Exists(solutionPath))
            throw new FileNotFoundException(
                "AIOrchestrator.sln was not found in the selected worktree. Only the repository's fixed solution is supported.",
                solutionPath);
        EnsureSafePath(solutionPath);
        if ((File.GetAttributes(solutionPath) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("The solution file is a symbolic link or reparse point; test execution is blocked.");

        return await _dotnetTestRunner.RunAsync(
            worktree.Path, TimeSpan.FromMinutes(15), cancellationToken).ConfigureAwait(false);
    }

    private async Task<GitHubDisposableWorktreeInfo> GetManagedDetachedWorktreeAsync(
        string worktreeId, CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(worktreeId, "N", out _))
            throw new ArgumentException("The worktree identifier is invalid.", nameof(worktreeId));

        var worktrees = await ListDisposableWorktreesAsync(cancellationToken).ConfigureAwait(false);
        var worktree = worktrees.FirstOrDefault(item =>
            string.Equals(item.Id, worktreeId, StringComparison.Ordinal));
        if (worktree is null)
            throw new InvalidOperationException("The requested worktree is not registered under the selected repository.");
        if (!worktree.IsDetached)
            throw new InvalidOperationException("Diff preview and test execution are limited to detached disposable worktrees.");
        if (!Directory.Exists(worktree.Path))
            throw new DirectoryNotFoundException("The selected worktree directory is missing.");

        EnsureSafePath(worktree.Path);
        return worktree;
    }

    private static void CountDiffLines(
        string diff, ref int fileCount, ref int addedLines, ref int deletedLines)
    {
        foreach (var line in diff.Split('\n'))
        {
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
                fileCount++;
            else if (line.StartsWith("+++ ", StringComparison.Ordinal) ||
                     line.StartsWith("--- ", StringComparison.Ordinal))
                continue;
            else if (line.StartsWith('+'))
                addedLines++;
            else if (line.StartsWith('-'))
                deletedLines++;
        }
    }

    private static void AppendBounded(StringBuilder target, string value, ref bool truncated)
    {
        const string marker = "\n[diff preview truncated at the application size limit]\n";
        var remaining = MaximumDiffCharacters - target.Length;
        if (remaining <= 0)
        {
            if (value.Length > 0) truncated = true;
            return;
        }
        if (value.Length <= remaining)
        {
            target.Append(value);
            return;
        }

        var take = Math.Max(0, remaining - marker.Length);
        if (take > 0)
        {
            var lastNewLine = value.LastIndexOf('\n', take - 1, take);
            if (lastNewLine >= 0) take = lastNewLine + 1;
            target.Append(value.AsSpan(0, take));
        }
        if (marker.Length <= MaximumDiffCharacters - target.Length)
            target.Append(marker);
        truncated = true;
    }

    private static async Task<byte[]?> ReadBoundedFileAsync(
        string path, int maximumBytes, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 8192, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length > maximumBytes) return null;

        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (buffer.Length + read > maximumBytes) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static string EscapePatchPath(string path) =>
        new string(path.Replace('\\', '/').Select(character =>
            char.IsControl(character) ? '?' : character).ToArray());

    private static void AddSkipped(List<string> skipped, string path)
    {
        if (skipped.Count >= 100) return;
        skipped.Add(EscapePatchPath(path));
    }
}
