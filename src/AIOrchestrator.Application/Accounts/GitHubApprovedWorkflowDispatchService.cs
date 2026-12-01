using System.Text.Json;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Approvals;
using AIOrchestrator.Infrastructure.GitHub;

namespace AIOrchestrator.Application.Accounts;

/// <summary>Context for approval-controlled GitHub workflow dispatch.</summary>
public interface IGitHubWorkflowDispatchContext
{
    Task<GitHubRepositorySelection?> GetSelectedRepositoryAsync(CancellationToken cancellationToken);
    Task<string> GetValidatedAccessTokenForRepositoryWriteAsync(CancellationToken cancellationToken);
}

public sealed record GitHubWorkflowDispatchProposal(string WorkflowFile, string Ref);

/// <summary>
/// Dispatches only a user-selected workflow/ref pair after a durable, exact, one-use approval.
/// Inputs are intentionally unsupported: this prevents secrets or arbitrary payloads from
/// being persisted in the approval ledger.
/// </summary>
public sealed class GitHubApprovedWorkflowDispatchService
{
    private static readonly TimeSpan ApprovalLifetime = TimeSpan.FromMinutes(15);
    private static readonly JsonSerializerOptions JsonOptions = new() { MaxDepth = 8 };
    private readonly IGitHubWorkflowDispatchContext _context;
    private readonly GitHubAppRepositoryClient _client;
    private readonly IApprovalService _approvals;
    private readonly TimeProvider _timeProvider;

    public GitHubApprovedWorkflowDispatchService(
        IGitHubWorkflowDispatchContext context,
        GitHubAppRepositoryClient client,
        IApprovalService approvals,
        TimeProvider? timeProvider = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _approvals = approvals ?? throw new ArgumentNullException(nameof(approvals));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<ApprovalRecord> RequestApprovalAsync(
        string workflowFile, string gitRef, CancellationToken cancellationToken)
    {
        var repository = await _context.GetSelectedRepositoryAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Select a GitHub repository before proposing a workflow dispatch.");
        ValidateRepository(repository);
        var proposal = new GitHubWorkflowDispatchProposal(
            workflowFile?.Trim() ?? string.Empty, gitRef?.Trim() ?? string.Empty);
        ValidateProposal(proposal);

        var kind = ProposedActionKind.DispatchWorkflow;
        var target = repository.FullName;
        var summary = JsonSerializer.Serialize(proposal, JsonOptions);
        var expiresAt = _timeProvider.GetUtcNow().Add(ApprovalLifetime);
        var action = new ProposedAction(Guid.NewGuid(), kind, target, summary,
            ActionFingerprint.Create(kind, target, summary, expiresAt), expiresAt);
        return await _approvals.RequestApprovalAsync(action, cancellationToken).ConfigureAwait(false);
    }

    public async Task ExecuteApprovedAsync(ApprovalRecord approval, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(approval);
        if (approval.ActionKind != ProposedActionKind.DispatchWorkflow ||
            approval.State != ApprovalState.Approved || approval.ActionId == Guid.Empty ||
            string.IsNullOrWhiteSpace(approval.Target) || string.IsNullOrWhiteSpace(approval.Summary))
            throw new InvalidOperationException("The approval record is not an approved workflow dispatch action.");

        var action = new ProposedAction(approval.ActionId, ProposedActionKind.DispatchWorkflow,
            approval.Target, approval.Summary, approval.ActionHash, approval.ExpiresAt);
        if (!ActionFingerprint.IsValid(action))
            throw new InvalidDataException("The workflow dispatch proposal fingerprint is invalid.");

        GitHubWorkflowDispatchProposal? proposal;
        try { proposal = JsonSerializer.Deserialize<GitHubWorkflowDispatchProposal>(approval.Summary, JsonOptions); }
        catch (JsonException) { proposal = null; }
        if (proposal is null) throw new InvalidDataException("The workflow dispatch proposal could not be read.");
        ValidateProposal(proposal);

        if (!await _approvals.TryConsumeApprovedAsync(
                approval.ActionId, approval.ActionHash, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("The approval is expired, already consumed, rejected, or does not match this exact action.");

        var repository = await _context.GetSelectedRepositoryAsync(cancellationToken).ConfigureAwait(false);
        if (repository is null)
            throw new InvalidOperationException("The one-use approval was consumed, but the selected repository was cleared. Select it again and request a new approval.");
        ValidateRepository(repository);
        if (!string.Equals(repository.FullName, approval.Target, StringComparison.Ordinal))
            throw new InvalidOperationException("The one-use approval was consumed, but the selected repository changed after approval. Request a new approval.");

        string accessToken;
        try
        {
            accessToken = await _context.GetValidatedAccessTokenForRepositoryWriteAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                "The one-use approval was consumed, but GitHub identity validation failed. No workflow dispatch was sent. Validate the GitHub App account and request a new approval.",
                exception);
        }

        try
        {
            await _client.DispatchWorkflowAsync(accessToken, repository.FullName,
                proposal.WorkflowFile, proposal.Ref, cancellationToken).ConfigureAwait(false);
        }
        catch (GitHubRepositoryUnauthorizedException exception)
        {
            throw new InvalidOperationException(
                "The one-use approval was consumed, but GitHub rejected the account. No confirmed workflow dispatch was received; validate the GitHub App account before another attempt.",
                exception);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                "The one-use approval was consumed and the dispatch result is unknown. Inspect GitHub Actions before requesting another attempt.");
        }
        catch (GitHubRepositoryWritePermissionException exception)
        {
            throw new InvalidOperationException(
                "The one-use approval was consumed, but GitHub denied the write. Configure and approve Actions: write for the GitHub App, then request a new approval.",
                exception);
        }
        catch (GitHubWorkflowDispatchValidationException exception)
        {
            throw new InvalidOperationException(
                "The one-use approval was consumed, but GitHub rejected the dispatch. Confirm the workflow declares workflow_dispatch and the selected ref exists, then request a new approval.",
                exception);
        }
        catch (GitHubRepositoryNotFoundException exception)
        {
            throw new InvalidOperationException(
                "The one-use approval was consumed, but GitHub could not find the repository or workflow. Verify the selected repository and workflow file, then request a new approval.",
                exception);
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                "The one-use approval was consumed, but the workflow dispatch result could not be confirmed. Inspect GitHub Actions before requesting another attempt.",
                exception);
        }
    }

    public static string FormatApprovalSummary(ApprovalRecord record)
    {
        if (record.ActionKind != ProposedActionKind.DispatchWorkflow)
            return record.Summary ?? "No summary supplied.";
        try
        {
            var proposal = JsonSerializer.Deserialize<GitHubWorkflowDispatchProposal>(record.Summary ?? string.Empty, JsonOptions);
            return proposal is null ? "Invalid workflow dispatch proposal." :
                $"Dispatch workflow “{proposal.WorkflowFile}” on ref “{proposal.Ref}”.";
        }
        catch (JsonException) { return "Invalid workflow dispatch proposal."; }
    }

    private static void ValidateRepository(GitHubRepositorySelection repository)
    {
        var parts = repository.FullName?.Split('/') ?? [];
        if (repository.InstallationId <= 0 || repository.RepositoryId <= 0 ||
            parts.Length != 2 || parts.Any(part => string.IsNullOrWhiteSpace(part) ||
                part.Length > 100 || !part.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.')))
            throw new InvalidDataException("The selected GitHub repository metadata is invalid.");
    }

    private static void ValidateProposal(GitHubWorkflowDispatchProposal proposal)
    {
        var file = proposal.WorkflowFile;
        const string prefix = ".github/workflows/";
        if (string.IsNullOrWhiteSpace(file) || !file.StartsWith(prefix, StringComparison.Ordinal) ||
            file.Length > 200)
            throw new ArgumentException("Workflow must be a file under .github/workflows/.");
        var name = file[prefix.Length..];
        if (name.Contains('/') || name.Contains('\\') ||
            !(name.EndsWith(".yml", StringComparison.OrdinalIgnoreCase) ||
              name.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)) ||
            name.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.')) ||
            name.StartsWith(".", StringComparison.Ordinal) || name.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException("Workflow must be a single .yml or .yaml file directly under .github/workflows/.");
        var branch = proposal.Ref;
        if (string.IsNullOrWhiteSpace(branch) || branch.Length > 255 ||
            branch.StartsWith("-", StringComparison.Ordinal) || branch.EndsWith("/", StringComparison.Ordinal) ||
            branch.EndsWith(".", StringComparison.Ordinal) || branch.Contains("..", StringComparison.Ordinal) ||
            branch.Contains("//", StringComparison.Ordinal) || branch.Contains("@{", StringComparison.Ordinal) ||
            branch.Split('/').Any(part => string.IsNullOrEmpty(part) || part.StartsWith(".", StringComparison.Ordinal) ||
                part.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)) ||
            branch.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.' or '/')))
            throw new ArgumentException("Workflow ref must be a valid branch or tag name.");
    }
}
