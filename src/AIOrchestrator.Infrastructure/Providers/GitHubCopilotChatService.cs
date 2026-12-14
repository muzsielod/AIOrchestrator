using Microsoft.Copilot;

namespace AIOrchestrator.Infrastructure.Providers;

/// <summary>
/// A single-user, text-only GitHub Copilot SDK chat session.
/// It uses the official Copilot CLI login, selects the account's automatic model,
/// and exposes no tools, filesystem access, agent actions, or MCP servers.
/// </summary>
public sealed class GitHubCopilotChatService : IAsyncDisposable
{
    private static readonly TimeSpan ResponseTimeout = TimeSpan.FromMinutes(2);
    private const int MaximumPromptLength = 12_000;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private CopilotClient? _client;
    private CopilotSession? _session;
    private bool _disposed;\n\n    public string? LastCleanupWarning { get; private set; }

    public async Task<GitHubCopilotChatQuota> ReadQuotaAsync(
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var client = await EnsureClientAsync(cancellationToken).ConfigureAwait(false);
            return await ReadQuotaCoreAsync(client, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsAuthenticationOrRuntimeFailure(exception))
        {
            return GitHubCopilotChatQuota.Unknown(
                "Copilot is not ready. Sign in with the official GitHub Copilot CLI, then refresh. " +
                $"SDK diagnostic: {exception.GetType().Name}.");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Sends one short chat turn only after the user attests that the account is on
    /// Copilot Free and its additional-usage budget is $0. Neither fact is verified
    /// by the quota RPC, so this remains a user attestation.
    /// </summary>
    public async Task<string> SendFreeOnlyAsync(
        string prompt,
        bool freePlanAndAdditionalUsageConfirmed,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        if (prompt.Length > MaximumPromptLength)
            throw new ArgumentOutOfRangeException(nameof(prompt),
                $"Copilot chat prompts are limited to {MaximumPromptLength:N0} characters.");
        if (!freePlanAndAdditionalUsageConfirmed)
            throw new InvalidOperationException(
                "Confirm that this is a Copilot Free account and its additional-usage budget is set to $0 in GitHub Billing.");

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var client = await EnsureClientAsync(cancellationToken).ConfigureAwait(false);
            var quota = await ReadQuotaCoreAsync(client, cancellationToken).ConfigureAwait(false);
            if (!quota.IsKnown || quota.RemainingRequests is not > 0)
                throw new InvalidOperationException(
                    quota.Diagnostic ?? "Copilot did not report a positive, finite chat allowance. No prompt was sent.");

            var chatWorkingDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AIOrchestrator", "CopilotChat");
            Directory.CreateDirectory(chatWorkingDirectory);

            var session = _session ??= await client.CreateSessionAsync(
                new CreateSessionOptions
                {
                    // Copilot Free supports automatic model selection only.
                    Model = "auto",
                    WorkingDirectory = chatWorkingDirectory,
                    EnableConfigDiscovery = false,
                    State = new SessionStateOptions
                    {
                        EnableCrossSessionStore = false,
                        SkipEmbeddingRetrieval = true,
                        EmbeddingCacheStorage = EmbeddingCacheStorageMode.InMemory,
                        InfiniteSessions = new InfiniteSessionConfig { Enabled = false },
                        Memory = new MemoryConfiguration { Enabled = false }
                    },
                    // No tools, MCP servers, plug-ins, or agent-provided capabilities.
                    Tools = new SessionToolOptions { AvailableTools = [] },
                    Mcp = new SessionMcpOptions
                    {
                        Servers = new Dictionary<string, McpServerConfig>(),
                        OauthTokenStorage = McpOAuthTokenStorageMode.InMemory
                    },
                    Plugins = new SessionPluginOptions { Directories = [] }
                },
                cancellationToken).ConfigureAwait(false);

            var response = await session.SendAndWaitAsync(
                new MessageOptions { Prompt = prompt },
                ResponseTimeout,
                cancellationToken).ConfigureAwait(false);

            var text = response?.Data?.Content;
            if (string.IsNullOrWhiteSpace(text))
                throw new InvalidOperationException("Copilot completed the turn without returning an assistant text response.");
            return text;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<CopilotClient> EnsureClientAsync(CancellationToken cancellationToken)
    {
        if (_client is not null)
            return _client;

        cancellationToken.ThrowIfCancellationRequested();
        var client = new CopilotClient(new CopilotClientOptions
        {
            // CodingAgent mode reads the official Copilot CLI credential store.
            // Every session below uses an empty tool allowlist, so no agent tools are exposed.
            Mode = CopilotClientMode.CodingAgent
        });

        try
        {
            await client.StartAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            _client = client;
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<GitHubCopilotChatQuota> ReadQuotaCoreAsync(
        CopilotClient client, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = await client.Rpc.Account.GetQuotaAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        // This UI is specifically for Copilot Chat. A premium-interactions
        // snapshot is not interchangeable with the chat allowance, so fail closed
        // when GitHub does not return the exact chat quota bucket.
        if (!result.QuotaSnapshots.TryGetValue("chat", out var snapshot))
        {
            return GitHubCopilotChatQuota.Unknown(
                "Copilot did not return the chat quota snapshot.");
        }

        var entitlement = Convert.ToInt64(snapshot.EntitlementRequests,
            System.Globalization.CultureInfo.InvariantCulture);
        var used = Convert.ToInt64(snapshot.UsedRequests,
            System.Globalization.CultureInfo.InvariantCulture);
        if (entitlement < 0 || used < 0)
            return GitHubCopilotChatQuota.Unknown(
                "Copilot did not report a finite, non-negative chat entitlement and usage count.");

        var remaining = Math.Max(0, entitlement - used);

        return new GitHubCopilotChatQuota(
            true,
            "chat",
            entitlement,
            used,
            remaining,
            snapshot.ResetDate,
            null);
    }

    private static bool IsAuthenticationOrRuntimeFailure(Exception exception) =>
        exception is not OperationCanceledException &&
        exception is not ObjectDisposedException;

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(GitHubCopilotChatService));
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
                return;
            _disposed = true;
            if (_session is not null)
            {
                if (_client is not null)
                {
                    try
                    {
                        // Copilot SDK persists transcripts to its own session-state store.
                        // Delete this app-owned chat session so closing AI Orchestrator does
                        // not leave an orphaned conversation on disk.
                        await _client.DeleteSessionAsync(_session.SessionId).ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        LastCleanupWarning =
                            $"Copilot SDK session deletion failed ({exception.GetType().Name}); its local transcript may remain on disk.";
                    }
                }

                await _session.DisposeAsync().ConfigureAwait(false);
                _session = null;
            }
            if (_client is not null)
            {
                await _client.DisposeAsync().ConfigureAwait(false);
                _client = null;
            }
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }
}

public sealed record GitHubCopilotChatQuota(
    bool IsKnown,
    string? QuotaType,
    long? EntitlementRequests,
    long? UsedRequests,
    long? RemainingRequests,
    DateTimeOffset? ResetDate,
    string? Diagnostic)
{
    public static GitHubCopilotChatQuota Unknown(string diagnostic) =>
        new(false, null, null, null, null, null, diagnostic);
}
