using AIOrchestrator.Application.Accounts;

namespace AIOrchestrator.Application.Accounts;

/// <summary>
/// Proactively validates the saved GitHub App user authorization while the desktop
/// application is running. Token rotation is delegated to GitHubAppTokenLifecycleService,
/// which persists the complete replacement pair in Windows Credential Manager.
/// Transient errors use bounded backoff; revoked/expired authorization is surfaced but
/// never triggers an unattended interactive login.
/// </summary>
public sealed class GitHubAppTokenRefreshWorker : IAsyncDisposable
{
    private static readonly TimeSpan HealthyInterval = TimeSpan.FromMinutes(45);
    private static readonly TimeSpan ReauthorizationCheckInterval = TimeSpan.FromHours(6);
    private static readonly TimeSpan MaximumBackoff = TimeSpan.FromMinutes(30);
    private readonly GitHubAppTokenLifecycleService _tokens;
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _loop;
    private int _started;
    private int _disposed;

    public GitHubAppTokenRefreshWorker(GitHubAppTokenLifecycleService tokens) =>
        _tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));

    public event Action<GitHubAppCredentialCheckResult>? StatusChanged;

    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _started, 1) != 0)
            return;
        _loop = Task.Run(RunAsync);
    }

    private async Task RunAsync()
    {
        var transientFailures = 0;
        while (!_shutdown.IsCancellationRequested)
        {
            TimeSpan delay;
            try
            {
                var result = await _tokens.ValidateAndRefreshAsync(_shutdown.Token).ConfigureAwait(false);
                try { StatusChanged?.Invoke(result); }
                catch (Exception) { /* Observers must not terminate credential maintenance. */ }

                switch (result.Status)
                {
                    case GitHubAppCredentialStatus.Valid:
                    case GitHubAppCredentialStatus.NotConnected:
                        transientFailures = 0;
                        delay = HealthyInterval;
                        break;
                    case GitHubAppCredentialStatus.ReauthorizationRequired:
                    case GitHubAppCredentialStatus.AccessRestricted:
                        transientFailures = 0;
                        delay = ReauthorizationCheckInterval;
                        break;
                    case GitHubAppCredentialStatus.TemporarilyUnavailable:
                        transientFailures = Math.Min(transientFailures + 1, 5);
                        delay = TimeSpan.FromMinutes(Math.Min(
                            2 * Math.Pow(2, transientFailures - 1),
                            MaximumBackoff.TotalMinutes));
                        break;
                    default:
                        transientFailures = Math.Min(transientFailures + 1, 5);
                        delay = TimeSpan.FromMinutes(5);
                        break;
                }
            }
            catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                transientFailures = Math.Min(transientFailures + 1, 5);
                delay = TimeSpan.FromMinutes(Math.Min(
                    2 * Math.Pow(2, transientFailures - 1),
                    MaximumBackoff.TotalMinutes));
            }

            try
            {
                await Task.Delay(delay, _shutdown.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
            {
                break;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _shutdown.Cancel();
        if (_loop is not null)
        {
            try { await _loop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        _shutdown.Dispose();
    }
}
