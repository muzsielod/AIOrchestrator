using System.Text.Json;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Infrastructure.GitHub;

namespace AIOrchestrator.Application.Accounts;

/// <summary>
/// Lists only installations and repositories the connected user token can access.
/// Every discovery page is preceded by a fresh GET /user token-lifecycle validation.
/// </summary>
public sealed class GitHubAppRepositoryDiscoveryService : IGitHubRepositoryCloneContext, IGitHubPullRequestContext, IGitHubWorkflowDispatchContext
{
    private const int MaximumPages = 20;
    private readonly IProviderAccountStore _accounts;
    private readonly ISecretStore _secrets;
    private readonly GitHubAppTokenLifecycleService _lifecycle;
    private readonly GitHubAppRepositoryClient _client;
    private readonly IGitHubRepositorySelectionStore _selectionStore;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public GitHubAppRepositoryDiscoveryService(
        IProviderAccountStore accounts,
        ISecretStore secrets,
        GitHubAppTokenLifecycleService lifecycle,
        GitHubAppRepositoryClient client,
        IGitHubRepositorySelectionStore selectionStore,
        TimeProvider? timeProvider = null)
    {
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _lifecycle = lifecycle ?? throw new ArgumentNullException(nameof(lifecycle));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _selectionStore = selectionStore ?? throw new ArgumentNullException(nameof(selectionStore));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<IReadOnlyList<GitHubAppInstallation>> ListInstallationsAsync(
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var results = new List<GitHubAppInstallation>();
            var ids = new HashSet<long>();
            for (var page = 1; page <= MaximumPages; page++)
            {
                var token = await GetValidatedAccessTokenAsync(cancellationToken).ConfigureAwait(false);
                var items = await _client.ListInstallationsPageAsync(token, page, cancellationToken)
                    .ConfigureAwait(false);
                foreach (var item in items)
                    if (!ids.Add(item.Id))
                        throw new InvalidDataException("GitHub returned a duplicate installation.");
                    else
                        results.Add(item);
                if (items.Count < 100) return results;
            }
            throw new InvalidDataException("GitHub returned more than 2,000 installations; narrow the account scope before continuing.");
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<GitHubAppRepository>> ListRepositoriesAsync(
        long installationId,
        CancellationToken cancellationToken)
    {
        if (installationId <= 0) throw new ArgumentOutOfRangeException(nameof(installationId));
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var results = new List<GitHubAppRepository>();
            var ids = new HashSet<long>();
            for (var page = 1; page <= MaximumPages; page++)
            {
                var token = await GetValidatedAccessTokenAsync(cancellationToken).ConfigureAwait(false);
                var items = await _client.ListRepositoriesPageAsync(token, installationId, page, cancellationToken)
                    .ConfigureAwait(false);
                foreach (var item in items)
                    if (!ids.Add(item.Id))
                        throw new InvalidDataException("GitHub returned a duplicate repository.");
                    else
                        results.Add(item);
                if (items.Count < 100) return results;
            }
            throw new InvalidDataException("GitHub returned more than 2,000 repositories for this installation; use the GitHub App settings to narrow repository access.");
        }
        finally { _gate.Release(); }
    }

    public Task<GitHubRepositorySelection?> GetSelectedRepositoryAsync(CancellationToken cancellationToken) =>
        _selectionStore.GetAsync(cancellationToken);

    /// <summary>
    /// Returns a freshly lifecycle-validated GitHub App user token for one immediate
    /// HTTPS clone. Callers must keep it in memory only and never persist or log it.
    /// </summary>
    public Task<string> GetValidatedAccessTokenForGitCloneAsync(CancellationToken cancellationToken) =>
        GetValidatedAccessTokenAsync(cancellationToken);

    /// <summary>Validates identity and returns the transient token for one approved remote write.</summary>
    public Task<string> GetValidatedAccessTokenForRepositoryWriteAsync(CancellationToken cancellationToken) =>
        GetValidatedAccessTokenAsync(cancellationToken);

    public async Task<GitHubRepositorySelection> SelectRepositoryAsync(
        long installationId, GitHubAppRepository repository, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        var accessible = await ListRepositoriesAsync(installationId, cancellationToken).ConfigureAwait(false);
        var verified = accessible.FirstOrDefault(item =>
            item.Id == repository.Id &&
            string.Equals(item.FullName, repository.FullName, StringComparison.OrdinalIgnoreCase));
        if (verified is null)
            throw new InvalidOperationException("The selected repository is no longer accessible through this GitHub App installation.");

        var selection = new GitHubRepositorySelection(
            installationId, verified.Id, verified.FullName, verified.DefaultBranch,
            verified.IsPrivate, _timeProvider.GetUtcNow());
        await _selectionStore.SaveAsync(selection, cancellationToken).ConfigureAwait(false);
        return selection;
    }

    public Task ClearSelectedRepositoryAsync(CancellationToken cancellationToken) =>
        _selectionStore.ClearAsync(cancellationToken);

    public async Task<IReadOnlyList<GitHubRepositoryContentEntry>> ListSelectedRepositoryDirectoryAsync(
        string path, CancellationToken cancellationToken)
    {
        var selection = await _selectionStore.GetAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Select a GitHub repository before browsing.");
        var token = await GetValidatedAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        return await _client.ListRepositoryDirectoryAsync(
            token, selection.FullName, path, cancellationToken).ConfigureAwait(false);
    }

    public async Task<GitHubRepositoryFile> ReadSelectedRepositoryFileAsync(
        string path, CancellationToken cancellationToken)
    {
        var selection = await _selectionStore.GetAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Select a GitHub repository before browsing.");
        var token = await GetValidatedAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        return await _client.ReadRepositoryFileAsync(
            token, selection.FullName, path, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> GetValidatedAccessTokenAsync(CancellationToken cancellationToken)
    {
        var validation = await _lifecycle.ValidateAndRefreshAsync(cancellationToken).ConfigureAwait(false);
        if (validation.Status != GitHubAppCredentialStatus.Valid)
            throw new InvalidOperationException(
                $"GitHub repository discovery is blocked because account validation returned {validation.Status} ({validation.DiagnosticCode}).");

        var account = (await _accounts.GetAllAsync(cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(item =>
                string.Equals(item.ProviderId, GitHubAppConnectionService.ProviderId, StringComparison.Ordinal) &&
                item.AuthenticationKind == ProviderAuthKind.OAuthDeviceCode);
        if (account is null || account.ConnectionState != ProviderConnectionState.Connected)
            throw new InvalidOperationException("The GitHub account is no longer connected.");

        var serialized = await _secrets.RetrieveAsync(account.SecretReferenceId, cancellationToken)
            .ConfigureAwait(false);
        GitHubAppUserCredential? credential;
        try { credential = string.IsNullOrWhiteSpace(serialized)
            ? null : JsonSerializer.Deserialize<GitHubAppUserCredential>(serialized); }
        catch (JsonException) { credential = null; }

        if (credential is null || credential.GitHubUserId <= 0 ||
            string.IsNullOrWhiteSpace(credential.AccessToken) ||
            credential.AccessTokenExpiresAt <= _timeProvider.GetUtcNow())
            throw new InvalidOperationException("The validated GitHub access token is missing or expired. Repository discovery is blocked.");
        return credential.AccessToken;
    }
}
