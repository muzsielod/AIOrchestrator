using System.Text.Json;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Approvals;
using AIOrchestrator.Infrastructure.GitHub;

namespace AIOrchestrator.Application.Accounts;

public interface IGitHubPullRequestContext
{
    Task<GitHubRepositorySelection?> GetSelectedRepositoryAsync(CancellationToken cancellationToken);
    Task<string> GetValidatedAccessTokenForRepositoryWriteAsync(CancellationToken cancellationToken);
}

public sealed record GitHubPullRequestProposal(string HeadBranch, string BaseBranch, string Title);

/// <summary>Proposes and executes only exact, user-approved pull request creation actions.</summary>
public sealed class GitHubApprovedPullRequestService
{
    private static readonly TimeSpan ApprovalLifetime = TimeSpan.FromMinutes(15);
    private static readonly JsonSerializerOptions JsonOptions = new() { MaxDepth = 8 };

    private readonly IGitHubPullRequestContext _context;
    private readonly GitHubAppRepositoryClient _client;
    private readonly IApprovalService _approvals;
    private readonly TimeProvider _timeProvider;

    public GitHubApprovedPullRequestService(
        IGitHubPullRequestContext context,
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
        string title,
        string headBranch,
        string? baseBranch,
        CancellationToken cancellationToken)
    {
        var repository = await _context.GetSelectedRepositoryAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Select a GitHub repository before proposing a pull request.");
        ValidateRepository(repository);

        var effectiveBase = string.IsNullOrWhiteSpace(baseBranch)
            ? repository.DefaultBranch
            : baseBranch.Trim();
        if (string.IsNullOrWhiteSpace(effectiveBase))
            throw new ArgumentException("Enter a base branch; the selected repository has no default branch.", nameof(baseBranch));

        var proposal = new GitHubPullRequestProposal(
            headBranch?.Trim() ?? string.Empty,
            effectiveBase,
            title?.Trim() ?? string.Empty);
        ValidateProposal(proposal);

        var kind = ProposedActionKind.CreatePullRequest;
        var target = repository.FullName;
        var summary = JsonSerializer.Serialize(proposal, JsonOptions);
        var expiresAt = _timeProvider.GetUtcNow().Add(ApprovalLifetime);
        var action = new ProposedAction(Guid.NewGuid(), kind, target, summary,
            ActionFingerprint.Create(kind, target, summary, expiresAt), expiresAt);
        return await _approvals.RequestApprovalAsync(action, cancellationToken).ConfigureAwait(false);
    }

    public async Task<GitHubPullRequestCreationResult> ExecuteApprovedAsync(
        ApprovalRecord approval,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(approval);
        if (approval.ActionKind != ProposedActionKind.CreatePullRequest ||
            approval.State != ApprovalState.Approved ||
            approval.ActionId == Guid.Empty ||
            string.IsNullOrWhiteSpace(approval.Target) ||
            string.IsNullOrWhiteSpace(approval.Summary))
            throw new InvalidOperationException("The approval record is not an approved pull request action.");

        var action = new ProposedAction(approval.ActionId, ProposedActionKind.CreatePullRequest,
            approval.Target, approval.Summary, approval.ActionHash, approval.ExpiresAt);
        if (!ActionFingerprint.IsValid(action))
            throw new InvalidDataException("The pull request proposal fingerprint is invalid.");

        GitHubPullRequestProposal? proposal;
        try { proposal = JsonSerializer.Deserialize<GitHubPullRequestProposal>(approval.Summary, JsonOptions); }
        catch (JsonException) { proposal = null; }
        if (proposal is null)
            throw new InvalidDataException("The approved pull request proposal could not be read.");
        ValidateProposal(proposal);

        // Consume one attempt first. Even a repository, credential, or network failure
        // requires a new explicit approval, preventing a stale delayed write.
        if (!await _approvals.TryConsumeApprovedAsync(
                approval.ActionId, approval.ActionHash, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("The approval is expired, already consumed, rejected, or does not match this exact action.");

        var repository = await _context.GetSelectedRepositoryAsync(cancellationToken).ConfigureAwait(false);
        if (repository is null)
            throw new InvalidOperationException("The one-use approval was consumed, but the selected repository was cleared. Select it again and request a new approval.");
        ValidateRepository(repository);
        if (!string.Equals(repository.FullName, approval.Target, StringComparison.Ordinal))
            throw new InvalidOperationException("The one-use approval was consumed, but the selected repository changed after approval. Select the intended repository and request a new approval.");

        string accessToken;
        try
        {
            accessToken = await _context.GetValidatedAccessTokenForRepositoryWriteAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                "The one-use approval was consumed, but GitHub identity validation failed. No pull request write was sent. Reconnect or validate the GitHub App account, then request a new approval.",
                exception);
        }

        var currentRepository = await _context.GetSelectedRepositoryAsync(cancellationToken).ConfigureAwait(false);
        if (currentRepository is null ||
            !string.Equals(currentRepository.FullName, approval.Target, StringComparison.Ordinal))
            throw new InvalidOperationException("The one-use approval was consumed, but the selected repository changed during token validation. No GitHub write was sent; request a new approval.");

        try
        {
            return await _client.CreatePullRequestAsync(accessToken, repository.FullName,
                proposal.Title, proposal.HeadBranch, proposal.BaseBranch, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                "The one-use approval was consumed and the request was canceled. Inspect the repository's Pull requests before requesting another attempt.");
        }
        catch (GitHubRepositoryUnauthorizedException exception)
        {
            throw new InvalidOperationException(
                "The one-use approval was consumed, but GitHub rejected the access token. Validate or reconnect the GitHub App account, then request a new approval.",
                exception);
        }
        catch (GitHubRepositoryWritePermissionException exception)
        {
            throw new InvalidOperationException(exception.Message, exception);
        }
        catch (GitHubPullRequestValidationException exception)
        {
            throw new InvalidOperationException(exception.Message, exception);
        }
        catch (HttpRequestException exception)
        {
            throw new InvalidOperationException(
                "The one-use approval was consumed, but GitHub did not return a confirmed result. The request may have completed. Inspect the repository's Pull requests before requesting another attempt.",
                exception);
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                "The one-use approval was consumed, but the pull request result could not be confirmed. Inspect the repository's Pull requests before requesting another attempt.",
                exception);
        }
    }

    public static string FormatApprovalSummary(ApprovalRecord record)
    {
        if (record.ActionKind != ProposedActionKind.CreatePullRequest)
            return record.Summary ?? "No summary supplied.";
        try
        {
            var proposal = JsonSerializer.Deserialize<GitHubPullRequestProposal>(record.Summary ?? string.Empty, JsonOptions);
            return proposal is null
                ? "Invalid pull request proposal."
                : $"Create pull request “{proposal.Title}” from “{proposal.HeadBranch}” into “{proposal.BaseBranch}”.";
        }
        catch (JsonException) { return "Invalid pull request proposal."; }
    }

    private static void ValidateRepository(GitHubRepositorySelection repository)
    {
        var parts = repository.FullName?.Split('/') ?? [];
        if (repository.InstallationId <= 0 || repository.RepositoryId <= 0 ||
            parts.Length != 2 || parts.Any(part => string.IsNullOrWhiteSpace(part) ||
                part.Length > 100 ||
                !part.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.')))
            throw new InvalidDataException("The selected GitHub repository metadata is invalid.");
    }

    private static void ValidateProposal(GitHubPullRequestProposal proposal)
    {
        if (string.IsNullOrWhiteSpace(proposal.Title) || proposal.Title.Length > 256 ||
            proposal.Title.Any(char.IsControl))
            throw new ArgumentException("Pull request title must contain 1–256 non-control characters.");
        ValidateBranch(proposal.HeadBranch, nameof(proposal.HeadBranch));
        ValidateBranch(proposal.BaseBranch, nameof(proposal.BaseBranch));
    }

    private static void ValidateBranch(string? branch, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(branch) || branch.Length > 255 ||
            branch.StartsWith("-", StringComparison.Ordinal) ||
            branch.EndsWith("/", StringComparison.Ordinal) ||
            branch.EndsWith(".", StringComparison.Ordinal) ||
            branch.Contains("..", StringComparison.Ordinal) ||
            branch.Contains("//", StringComparison.Ordinal) ||
            branch.Contains("@{", StringComparison.Ordinal) ||
            branch.Split('/').Any(part => string.IsNullOrEmpty(part) ||
                part.StartsWith(".", StringComparison.Ordinal) ||
                part.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)) ||
            branch.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.' or '/')))
            throw new ArgumentException("Branch name is invalid or contains unsupported characters.", parameterName);
    }
}
