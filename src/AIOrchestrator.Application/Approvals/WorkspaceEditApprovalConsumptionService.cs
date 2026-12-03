using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIOrchestrator.Application.Accounts;
using AIOrchestrator.Core.Approvals;
using AIOrchestrator.Core.Execution;

namespace AIOrchestrator.Application.Approvals;

public sealed record ApprovedWorkspaceEdit(
    string RelativePath, string Operation, string? ExpectedSha256, string ProposedSha256,
    string Content, bool TargetExists, string? CurrentSha256, string? CurrentContent);

public sealed record WorkspaceEditPreviewEdit(
    string RelativePath,
    string Operation,
    string? OriginalSha256,
    string ProposedSha256,
    string? OriginalContent,
    string ProposedContent);

public sealed record WorkspaceEditApprovalPreview(
    long RepositoryId,
    string RepositoryFullName,
    string WorktreeId,
    string CommitSha,
    string Summary,
    IReadOnlyList<WorkspaceEditPreviewEdit> Edits);

/// <summary>
/// In-memory result of consuming an exact workspace-edit approval. This is not a write
/// operation; a later apply service must revalidate all file preconditions immediately
/// before performing any filesystem mutation.
/// </summary>
public sealed class ConsumedWorkspaceEditPlan
{
    private int _applyState;

    internal ConsumedWorkspaceEditPlan(
        long repositoryId, string repositoryFullName, string worktreeId, string commitSha,
        string summary, IReadOnlyList<ApprovedWorkspaceEdit> edits)
    {
        RepositoryId = repositoryId;
        RepositoryFullName = repositoryFullName;
        WorktreeId = worktreeId;
        CommitSha = commitSha;
        Summary = summary;
        Edits = Array.AsReadOnly(edits.ToArray());
    }

    public long RepositoryId { get; }
    public string RepositoryFullName { get; }
    public string WorktreeId { get; }
    public string CommitSha { get; }
    public string Summary { get; }
    public IReadOnlyList<ApprovedWorkspaceEdit> Edits { get; }

    internal bool TryBeginApply() =>
        Interlocked.CompareExchange(ref _applyState, 1, 0) == 0;
}

/// <summary>
/// Validates the persisted approval and DPAPI checkpoint, repeats read-only workspace
/// preflight, then atomically consumes the one-use approval. It never writes files.
/// </summary>
public sealed class WorkspaceEditApprovalConsumptionService
{
    private static readonly JsonDocumentOptions DocumentOptions = new() { MaxDepth = 8 };
    private readonly IWorkspaceEditPreflight _preflight;
    private readonly ITaskCheckpointStore _checkpoints;
    private readonly IApprovalService _approvals;
    private readonly TimeProvider _clock;

    public WorkspaceEditApprovalConsumptionService(
        IWorkspaceEditPreflight preflight, ITaskCheckpointStore checkpoints,
        IApprovalService approvals, TimeProvider? clock = null)
    {
        _preflight = preflight ?? throw new ArgumentNullException(nameof(preflight));
        _checkpoints = checkpoints ?? throw new ArgumentNullException(nameof(checkpoints));
        _approvals = approvals ?? throw new ArgumentNullException(nameof(approvals));
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// Loads the exact protected before/after snapshot for human review without consuming
    /// or changing the approval. The snapshot is the one captured when the request was made;
    /// final application still performs fresh workspace and file-hash validation.
    /// </summary>
    public async Task<WorkspaceEditApprovalPreview> GetPreviewAsync(
        ApprovalRecord approval, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(approval);
        if (approval.ActionKind != ProposedActionKind.ModifyWorkspaceFiles ||
            approval.State is not (ApprovalState.Pending or ApprovalState.Approved) ||
            approval.ActionId == Guid.Empty ||
            approval.ExpiresAt <= _clock.GetUtcNow() ||
            string.IsNullOrWhiteSpace(approval.Target) ||
            string.IsNullOrWhiteSpace(approval.Summary) ||
            string.IsNullOrWhiteSpace(approval.ActionHash))
            throw new InvalidOperationException("The workspace-edit approval is not available for review.");

        var action = new ProposedAction(approval.ActionId, ProposedActionKind.ModifyWorkspaceFiles,
            approval.Target, approval.Summary, approval.ActionHash, approval.ExpiresAt);
        if (!ActionFingerprint.IsValid(action))
            throw new InvalidDataException("The approval fingerprint does not match its persisted action metadata.");

        var target = ParseTarget(approval.Target);
        var checkpointBytes = await _checkpoints.LoadAsync(target.CheckpointReference, cancellationToken)
            .ConfigureAwait(false) ?? throw new InvalidDataException("The protected workspace-edit review snapshot is missing.");

        try
        {
            var plan = ParseCheckpoint(checkpointBytes);
            if (plan.RepositoryId != target.RepositoryId ||
                !string.Equals(plan.RepositoryFullName, target.RepositoryFullName, StringComparison.Ordinal) ||
                !string.Equals(plan.WorktreeId, target.WorktreeId, StringComparison.Ordinal) ||
                !string.Equals(plan.CommitSha, target.CommitSha, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The protected review snapshot does not match the approved repository, worktree, or commit.");

            var expectedSummary = BuildApprovalSummary(plan.Summary, plan.Edits);
            if (!string.Equals(expectedSummary, approval.Summary, StringComparison.Ordinal))
                throw new InvalidDataException("The protected review snapshot does not match the exact approval summary.");

            return new WorkspaceEditApprovalPreview(
                plan.RepositoryId,
                plan.RepositoryFullName,
                plan.WorktreeId,
                plan.CommitSha,
                plan.Summary,
                plan.Edits.Select(edit => new WorkspaceEditPreviewEdit(
                    edit.RelativePath,
                    edit.Operation,
                    edit.CurrentSha256,
                    edit.ProposedSha256,
                    edit.CurrentContent,
                    edit.Content)).ToArray());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(checkpointBytes);
        }
    }

    public async Task<ConsumedWorkspaceEditPlan> ConsumeApprovedAsync(
        ApprovalRecord approval, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(approval);
        if (approval.ActionKind != ProposedActionKind.ModifyWorkspaceFiles ||
            approval.State != ApprovalState.Approved ||
            approval.ActionId == Guid.Empty ||
            approval.ExpiresAt <= _clock.GetUtcNow() ||
            string.IsNullOrWhiteSpace(approval.Target) ||
            string.IsNullOrWhiteSpace(approval.Summary))
            throw new InvalidOperationException("The workspace-edit approval is not in an executable approved state.");

        var action = new ProposedAction(approval.ActionId, ProposedActionKind.ModifyWorkspaceFiles,
            approval.Target, approval.Summary, approval.ActionHash, approval.ExpiresAt);
        if (!ActionFingerprint.IsValid(action))
            throw new InvalidDataException("The approval fingerprint does not match its persisted action metadata.");

        var target = ParseTarget(approval.Target);
        var checkpointBytes = await _checkpoints.LoadAsync(target.CheckpointReference, cancellationToken)
            .ConfigureAwait(false) ?? throw new InvalidDataException("The protected workspace-edit checkpoint is missing.");

        try
        {
            var plan = ParseCheckpoint(checkpointBytes);
            if (plan.RepositoryId != target.RepositoryId ||
                !string.Equals(plan.RepositoryFullName, target.RepositoryFullName, StringComparison.Ordinal) ||
                !string.Equals(plan.WorktreeId, target.WorktreeId, StringComparison.Ordinal) ||
                !string.Equals(plan.CommitSha, target.CommitSha, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The protected checkpoint does not match the approved repository, worktree, or commit.");

            var expectedSummary = BuildApprovalSummary(plan.Summary, plan.Edits);
            if (!string.Equals(expectedSummary, approval.Summary, StringComparison.Ordinal))
                throw new InvalidDataException("The protected proposal does not match the exact approved summary.");

            var edits = plan.Edits.Select(edit =>
                new ProposedFileEdit(edit.RelativePath, edit.Operation, edit.ExpectedSha256, edit.Content)).ToArray();
            var validation = await _preflight.ValidateProposedEditsAsync(
                plan.WorktreeId, plan.CommitSha, edits, cancellationToken).ConfigureAwait(false);
            VerifyPreflight(plan, validation);

            cancellationToken.ThrowIfCancellationRequested();
            if (!await _approvals.TryConsumeApprovedAsync(
                    approval.ActionId, approval.ActionHash, cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("The exact workspace-edit approval is expired, changed, or already consumed.");

            return plan;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(checkpointBytes);
        }
    }

    internal static (long RepositoryId, string RepositoryFullName, string WorktreeId,
        string CommitSha, string CheckpointReference) ParseTarget(string value)
    {
        const string prefix = "github:";
        if (!value.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidDataException("The workspace-edit approval target is malformed.");
        var parts = value[prefix.Length..].Split(';');
        if (parts.Length != 4 || !parts[0].Contains('/'))
            throw new InvalidDataException("The workspace-edit approval target is malformed.");
        var identity = parts[0].Split('/', 2);
        var repo = identity[1];
        var idText = identity[0];
        if (!long.TryParse(idText, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var repositoryId) || repositoryId <= 0 ||
            repo.Length is < 3 or > 201 || repo.Split('/').Length != 2)
            throw new InvalidDataException("The workspace-edit approval repository identity is invalid.");
        var worktree = ReadTargetValue(parts[1], "worktree=");
        var commit = ReadTargetValue(parts[2], "commit=");
        var checkpoint = ReadTargetValue(parts[3], "checkpoint=");
        if (!Guid.TryParseExact(worktree, "N", out _) ||
            commit.Length is not (40 or 64) || !commit.All(Uri.IsHexDigit) ||
            !Guid.TryParseExact(checkpoint, "N", out _))
            throw new InvalidDataException("The workspace-edit approval target contains an invalid identifier.");
        return (repositoryId, repo, worktree, commit, checkpoint);
    }

    private static string ReadTargetValue(string part, string prefix) =>
        part.StartsWith(prefix, StringComparison.Ordinal) && part.Length > prefix.Length
            ? part[prefix.Length..]
            : throw new InvalidDataException("The workspace-edit approval target is malformed.");

    private static ConsumedWorkspaceEditPlan ParseCheckpoint(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes, DocumentOptions);
        var root = document.RootElement;
        RequireProperties(root, "schemaVersion", "repositoryId", "repositoryFullName",
            "worktreeId", "commitSha", "summary", "edits");
        if (root.GetProperty("schemaVersion").GetInt32() != 2)
            throw new InvalidDataException("The protected workspace-edit checkpoint version is unsupported.");
        var repositoryId = root.GetProperty("repositoryId").GetInt64();
        var repository = RequiredString(root, "repositoryFullName", 202);
        var worktree = RequiredString(root, "worktreeId", 32);
        var commit = RequiredString(root, "commitSha", 64);
        var summary = RequiredString(root, "summary", 500);
        var array = root.GetProperty("edits");
        if (repositoryId <= 0 || !Guid.TryParseExact(worktree, "N", out _) ||
            commit.Length is not (40 or 64) || !commit.All(Uri.IsHexDigit) ||
            array.ValueKind != JsonValueKind.Array || array.GetArrayLength() is < 1 or > 3)
            throw new InvalidDataException("The protected workspace-edit checkpoint metadata is invalid.");

        var edits = new List<ApprovedWorkspaceEdit>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var totalCharacters = 0;
        foreach (var item in array.EnumerateArray())
        {
            RequireProperties(item, "relativePath", "operation", "expectedSha256",
                "proposedSha256", "content", "targetExists", "currentSha256", "currentContent");
            var path = RequiredString(item, "relativePath", 240);
            var operation = RequiredString(item, "operation", 7);
            var proposedHash = RequiredString(item, "proposedSha256", 64);
            var content = RequiredContent(item, "content", 4_000);
            var expectedHash = OptionalString(item, "expectedSha256", 64);
            var currentHash = OptionalString(item, "currentSha256", 64);
            var currentContent = OptionalContent(item, "currentContent", 8_192);
            var targetExists = item.GetProperty("targetExists").GetBoolean();
            totalCharacters = checked(totalCharacters + content.Length);
            if (totalCharacters > 10_000 || !paths.Add(path) ||
                operation is not ("create" or "replace") ||
                proposedHash.Length != 64 || !proposedHash.All(Uri.IsHexDigit) ||
                (operation == "create" && (expectedHash is not null || targetExists || currentHash is not null || currentContent is not null)) ||
                (operation == "replace" && (expectedHash is null || currentHash is null || currentContent is null || !targetExists ||
                    expectedHash.Length != 64 || currentHash.Length != 64 ||
                    !expectedHash.All(Uri.IsHexDigit) || !currentHash.All(Uri.IsHexDigit) ||
                    !FixedHashEquals(expectedHash, currentHash))))
                throw new InvalidDataException("The protected workspace-edit checkpoint contains an invalid edit.");
            var contentHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
            if (!FixedHashEquals(proposedHash, contentHash))
                throw new InvalidDataException("A proposed file-content hash does not match the protected checkpoint.");

            if (currentContent is not null)
            {
                var currentBytes = new UTF8Encoding(false, true).GetBytes(currentContent);
                try
                {
                    if (currentBytes.Length > 8 * 1024 ||
                        !FixedHashEquals(currentHash!, Convert.ToHexString(SHA256.HashData(currentBytes))))
                        throw new InvalidDataException("The original file snapshot does not match its protected SHA-256 hash.");
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(currentBytes);
                }
            }

            edits.Add(new ApprovedWorkspaceEdit(path, operation, expectedHash, proposedHash,
                content, targetExists, currentHash, currentContent));
        }
        return new ConsumedWorkspaceEditPlan(repositoryId, repository, worktree, commit, summary, edits);
    }

    private static void VerifyPreflight(
        ConsumedWorkspaceEditPlan plan, GitHubWorktreeEditValidation validation)
    {
        if (validation.RepositoryId != plan.RepositoryId ||
            !string.Equals(validation.RepositoryFullName, plan.RepositoryFullName, StringComparison.Ordinal) ||
            !string.Equals(validation.WorktreeId, plan.WorktreeId, StringComparison.Ordinal) ||
            !string.Equals(validation.CommitSha, plan.CommitSha, StringComparison.OrdinalIgnoreCase) ||
            validation.Edits.Count != plan.Edits.Count)
            throw new InvalidDataException("The current workspace no longer matches the approved proposal.");
        for (var i = 0; i < plan.Edits.Count; i++)
        {
            var expected = plan.Edits[i];
            var actual = validation.Edits[i];
            if (!string.Equals(expected.RelativePath, actual.RelativePath, StringComparison.Ordinal) ||
                !string.Equals(expected.Operation, actual.Operation, StringComparison.Ordinal) ||
                !string.Equals(expected.ExpectedSha256, actual.ExpectedSha256, StringComparison.OrdinalIgnoreCase) ||
                expected.TargetExists != actual.TargetExists ||
                !string.Equals(expected.CurrentSha256, actual.CurrentSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("A workspace file changed after the proposal was approved.");
        }
    }

    private static string BuildApprovalSummary(string summary, IReadOnlyList<ApprovedWorkspaceEdit> edits)
    {
        var lines = edits.Select(edit =>
            $"{edit.Operation.ToUpperInvariant()} {edit.RelativePath}; before={(edit.CurrentSha256 ?? "ABSENT")}; after={edit.ProposedSha256}");
        return $"Workspace edit proposal: {summary}. Exact changes: {string.Join(" | ", lines)}";
    }

    private static string RequiredString(JsonElement element, string name, int maximum)
    {
        var property = element.GetProperty(name);
        if (property.ValueKind != JsonValueKind.String) throw new InvalidDataException("Checkpoint text field is invalid.");
        var value = property.GetString()!;
        if (value.Length > maximum || value.Any(char.IsControl))
            throw new InvalidDataException("Checkpoint text field exceeds its bounds.");
        return value;
    }

    private static string RequiredContent(JsonElement element, string name, int maximum)
    {
        var property = element.GetProperty(name);
        if (property.ValueKind != JsonValueKind.String) throw new InvalidDataException("Checkpoint content field is invalid.");
        var value = property.GetString()!;
        if (value.Length > maximum || value.Any(character =>
            character == '\0' || (char.IsControl(character) && character is not ('\r' or '\n' or '\t'))))
            throw new InvalidDataException("Checkpoint content field exceeds its bounds.");
        return value;
    }

    private static string? OptionalContent(JsonElement element, string name, int maximum)
    {
        var property = element.GetProperty(name);
        if (property.ValueKind == JsonValueKind.Null) return null;
        if (property.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("Checkpoint original-content field is invalid.");
        var value = property.GetString()!;
        if (value.Length > maximum || value.Any(character =>
            character == '\\0' || (char.IsControl(character) && character is not ('\\r' or '\\n' or '\\t'))))
            throw new InvalidDataException("Checkpoint original-content field exceeds its bounds.");
        return value;
    }

    private static string? OptionalString(JsonElement element, string name, int maximum)
    {
        var property = element.GetProperty(name);
        if (property.ValueKind == JsonValueKind.Null) return null;
        if (property.ValueKind != JsonValueKind.String) throw new InvalidDataException("Checkpoint hash field is invalid.");
        var value = property.GetString()!;
        if (value.Length > maximum || value.Any(char.IsControl)) throw new InvalidDataException("Checkpoint hash field is invalid.");
        return value;
    }

    private static void RequireProperties(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Checkpoint object is invalid.");
        var expected = new HashSet<string>(names, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            if (!expected.Contains(property.Name) || !seen.Add(property.Name))
                throw new InvalidDataException("Checkpoint contains unknown or duplicate fields.");
        if (seen.Count != expected.Count) throw new InvalidDataException("Checkpoint is missing required fields.");
    }

    private static bool FixedHashEquals(string expected, string actual)
    {
        try { return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(expected), Convert.FromHexString(actual)); }
        catch (FormatException) { return false; }
    }
}
