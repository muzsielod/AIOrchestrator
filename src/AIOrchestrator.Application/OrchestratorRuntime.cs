using AIOrchestrator.Application.Accounts;
using AIOrchestrator.Application.Approvals;
using AIOrchestrator.Application.Execution;
using AIOrchestrator.Application.Providers;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Approvals;
using AIOrchestrator.Core.Audit;
using AIOrchestrator.Core.Diagnostics;
using AIOrchestrator.Core.Execution;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Core.Routing;
using AIOrchestrator.Infrastructure.Diagnostics;
using AIOrchestrator.Infrastructure.Persistence;
using AIOrchestrator.Infrastructure.Providers;
using AIOrchestrator.Infrastructure.Security;

namespace AIOrchestrator.Application;

public sealed class OrchestratorRuntime : IDisposable
{
    private readonly JsonlOperationalLogger _operationalLogger;

    private OrchestratorRuntime(
        IProviderAccountStore accounts, ISecretStore secrets, IApprovalService approvals,
        IAuditEventStore auditEvents, SqliteOrchestratorDatabase database,
        SqliteWaitingTaskStore waitingTasks, ITaskCheckpointStore checkpoints,
        SqliteTaskResumeExecutionStore resumeExecutions, WaitResumeBackgroundWorker? waitResumeWorker, ProviderRegistry providers, OllamaLocalProvider ollama,
        LocalProviderCatalogService localCatalog, JsonlOperationalLogger operationalLogger,
        ProviderAccountConnectionService? githubCopilotAccountConnection)
    {
        Accounts = accounts;
        Secrets = secrets;
        Approvals = approvals;
        ApprovalInbox = new ApprovalInboxService(approvals);
        AuditEvents = auditEvents;
        Database = database;
        WaitingTasks = waitingTasks;
        WaitProposals = new WaitProposalService(waitingTasks);
        Checkpoints = checkpoints;
        ResumeExecutions = resumeExecutions;
        WaitResumeWorker = waitResumeWorker;
        Providers = providers;
        Router = new DefaultProviderRouter();
        InvocationCoordinator = new ProviderInvocationCoordinator(providers, approvals);
        Ollama = ollama;
        LocalCatalog = localCatalog;
        GitHubCopilotAccountConnection = githubCopilotAccountConnection;
        _operationalLogger = operationalLogger;
        OperationalLogger = operationalLogger;
        LocalTasks = new LocalTaskExecutionService(localCatalog, Router, InvocationCoordinator, operationalLogger);
    }

    public IProviderAccountStore Accounts { get; }
    public ISecretStore Secrets { get; }
    public IApprovalService Approvals { get; }
    public ApprovalInboxService ApprovalInbox { get; }
    public IAuditEventStore AuditEvents { get; }
    public SqliteOrchestratorDatabase Database { get; }
    public SqliteWaitingTaskStore WaitingTasks { get; }
    public WaitProposalService WaitProposals { get; }
    public ITaskCheckpointStore Checkpoints { get; }
    public SqliteTaskResumeExecutionStore ResumeExecutions { get; }
    public WaitResumeBackgroundWorker? WaitResumeWorker { get; }
    public ProviderRegistry Providers { get; }
    public IProviderRouter Router { get; }
    public ProviderInvocationCoordinator InvocationCoordinator { get; }
    public OllamaLocalProvider Ollama { get; }
    public LocalProviderCatalogService LocalCatalog { get; }
    public ProviderAccountConnectionService? GitHubCopilotAccountConnection { get; }
    public LocalTaskExecutionService LocalTasks { get; }
    public IOperationalLogger OperationalLogger { get; }

    public static OrchestratorRuntime CreateForCurrentUser(
        string? dataDirectory = null, Uri? ollamaEndpoint = null,
        HttpMessageHandler? ollamaHandler = null, bool enableLocalOllama = true,
        string? copilotCliExecutablePath = null,
        IWaitDependencyProbe? waitDependencyProbe = null,
        IWaitingTaskResumer? waitingTaskResumer = null,
        TimeSpan? waitWorkerInterval = null,
        int waitWorkerBatchSize = 20,
        ICheckpointTaskExecutor? checkpointTaskExecutor = null)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The desktop runtime requires Windows Credential Manager.");

        var root = Path.GetFullPath(dataDirectory ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AIOrchestrator"));
        Directory.CreateDirectory(root);

        if (waitingTaskResumer is not null && checkpointTaskExecutor is not null)
            throw new ArgumentException("Configure either a task resumer or a checkpoint task executor, not both.");
        if (waitDependencyProbe is null && (waitingTaskResumer is not null || checkpointTaskExecutor is not null) ||
            waitDependencyProbe is not null && waitingTaskResumer is null && checkpointTaskExecutor is null)
            throw new ArgumentException("A dependency probe and task resumer or checkpoint executor must be configured together.");

        var operationalLogger = new JsonlOperationalLogger(Path.Combine(root, "Logs"));
        var database = new SqliteOrchestratorDatabase(Path.Combine(root, "orchestrator.db"));
        var accounts = new SqliteProviderAccountStore(database);
        var approvals = new SqliteApprovalService(database);
        var importer = new SqliteLegacyDataImporter(database, accounts, approvals);
        database.InitializeAsync(CancellationToken.None).GetAwaiter().GetResult();
        importer.ImportIfPresentAsync(root, CancellationToken.None).GetAwaiter().GetResult();

        var waitingTasks = new SqliteWaitingTaskStore(database);
        var resumeExecutions = new SqliteTaskResumeExecutionStore(database);
        ITaskCheckpointStore checkpoints =
            new WindowsDpapiTaskCheckpointStore(Path.Combine(root, "Checkpoints"));
        var configuredResumer = waitingTaskResumer ??
            (checkpointTaskExecutor is null ? null :
                new ProtectedCheckpointTaskResumer(checkpoints, resumeExecutions, checkpointTaskExecutor));
        WaitResumeBackgroundWorker? waitResumeWorker = null;
        if (waitDependencyProbe is not null && configuredResumer is not null)
        {
            var coordinator = new WaitResumeCoordinator(waitingTasks, waitDependencyProbe, configuredResumer);
            waitResumeWorker = new WaitResumeBackgroundWorker(
                (now, maximumCount, cancellationToken) =>
                    coordinator.ProcessDueAsync(now, maximumCount, cancellationToken),
                operationalLogger, waitWorkerInterval, waitWorkerBatchSize);
        }

        var secrets = new WindowsCredentialManagerSecretStore();
        var providers = new ProviderRegistry();
        var ollama = new OllamaLocalProvider(ollamaHandler, ollamaEndpoint);
        providers.Register(ollama);
        var localCatalog = new LocalProviderCatalogService(ollama, enableLocalOllama);
        var copilotConnection = string.IsNullOrWhiteSpace(copilotCliExecutablePath)
            ? null
            : new ProviderAccountConnectionService(accounts,
                new GitHubCopilotCliAuthenticator(copilotCliExecutablePath));
        var runtime = new OrchestratorRuntime(accounts, secrets, approvals,
            new SqliteAuditEventStore(database), database, waitingTasks, checkpoints, resumeExecutions, waitResumeWorker,
            providers, ollama, localCatalog, operationalLogger, copilotConnection);
        try
        {
            operationalLogger.WriteAsync(new OperationalLogEvent(Guid.NewGuid(),
                OperationalEventCode.RuntimeInitialized, OperationalOutcome.Succeeded)).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            // Diagnostics must not prevent the local runtime from starting.
        }
        return runtime;
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        if (WaitResumeWorker is not null)
            await WaitResumeWorker.DisposeAsync().ConfigureAwait(false);
        Ollama.Dispose();
        await _operationalLogger.DisposeAsync().ConfigureAwait(false);
    }
}
