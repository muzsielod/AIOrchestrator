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
using AIOrchestrator.Infrastructure.GoogleCloud;
using AIOrchestrator.Infrastructure.GitHub;
using AIOrchestrator.Infrastructure.Git;
using AIOrchestrator.Infrastructure.Execution;
using AIOrchestrator.Infrastructure.BrowserBridge;
using AIOrchestrator.Infrastructure.Persistence;
using AIOrchestrator.Infrastructure.Providers;
using AIOrchestrator.Infrastructure.Security;

namespace AIOrchestrator.Application;

public sealed class OrchestratorRuntime : IDisposable
{
    private readonly JsonlOperationalLogger _operationalLogger;
    private readonly GoogleCloudOAuthDesktopClient _googleCloudOAuth;
    private readonly GoogleCloudProjectBillingReader _googleCloudBillingReader;
    private readonly GoogleCloudApiKeyProjectReader _googleCloudApiKeyProjectReader;
    private readonly GoogleCloudProjectIdentityReader _googleCloudProjectIdentityReader;
    private readonly GoogleCloudGeminiQuotaDiagnosticsReader _googleCloudGeminiQuotaDiagnosticsReader;
    private readonly GitHubAppDeviceFlowClient _githubAppDeviceFlow;
    private readonly GitHubAppTokenLifecycleService _githubAppTokens;
    private readonly GitHubAppRepositoryClient _githubAppRepositoryClient;

    private OrchestratorRuntime(
        IProviderAccountStore accounts, ISecretStore secrets, IApprovalService approvals,
        IAuditEventStore auditEvents, SqliteOrchestratorDatabase database,
        LocalDataBackupService localDataBackups, SqliteWaitingTaskStore waitingTasks, ITaskCheckpointStore checkpoints,
        SqliteTaskResumeExecutionStore resumeExecutions, ITaskResumeResultStore resumeResults,
        WaitResumeBackgroundWorker? waitResumeWorker, ProviderRegistry providers, OllamaLocalProvider ollama,
        LocalProviderCatalogService localCatalog, LocalTaskExecutionService localTasks,
        ChatTaskService chatTasks, GeminiDeveloperApiConnectionService geminiDeveloperApiConnection,
        OpenAiApiConnectionService openAiApiConnection,
        AnthropicApiConnectionService anthropicApiConnection,
        DeepSeekApiConnectionService deepSeekApiConnection,
        OpenRouterApiConnectionService openRouterApiConnection,
        OpenRouterProvider openRouterProvider,
        OpenRouterProviderCandidateCatalog openRouterCandidateCatalog,
        GoogleCloudBillingConnectionService googleCloudBillingConnection,
        GoogleCloudOAuthDesktopClient googleCloudOAuth, GoogleCloudProjectBillingReader googleCloudBillingReader,
        GoogleCloudApiKeyProjectReader googleCloudApiKeyProjectReader,
        GoogleCloudProjectIdentityReader googleCloudProjectIdentityReader,
        GoogleCloudGeminiQuotaDiagnosticsReader googleCloudGeminiQuotaDiagnosticsReader,
        GoogleCloudGeminiProjectVerificationService geminiProjectVerification,
        JsonlOperationalLogger operationalLogger,
        ProviderAccountConnectionService? githubCopilotAccountConnection,
        GitHubAppConnectionService githubAppConnection,
        GitHubAppDeviceFlowClient githubAppDeviceFlow,
        GitHubAppRepositoryClient githubAppRepositoryClient,
        IGitHubRepositorySelectionStore githubRepositorySelectionStore,
        IGitCommandRunner gitCommandRunner,
        ILocalDotnetTestRunner dotnetTestRunner,
        string githubWorkspaceRoot)
    {
        BrowserBridge = new BrowserBridgeService();
        Accounts = accounts;
        Secrets = secrets;
        Approvals = approvals;
        ApprovalInbox = new ApprovalInboxService(approvals);
        PaidCallApprovals = new PaidCallApprovalService(approvals);
        AuditEvents = auditEvents;
        Database = database;
        LocalDataBackups = localDataBackups;
        WaitingTasks = waitingTasks;
        WaitProposals = new WaitProposalService(waitingTasks);
        Checkpoints = checkpoints;
        ResumeExecutions = resumeExecutions;
        ResumeResults = resumeResults;
        LocalTaskCheckpoints = new LocalTaskCheckpointService(checkpoints);
        OpenRouterTaskCheckpoints = new OpenRouterTaskCheckpointService(checkpoints);
        WaitResumeWorker = waitResumeWorker;
        Providers = providers;
        Router = new DefaultProviderRouter();
        InvocationCoordinator = new ProviderInvocationCoordinator(providers, approvals, accounts, new SecretStoreProviderCredentialAvailabilityProbe(secrets));
        Ollama = ollama;
        LocalCatalog = localCatalog;
        GitHubCopilotAccountConnection = githubCopilotAccountConnection;
        _operationalLogger = operationalLogger;
        OperationalLogger = operationalLogger;
        LocalTasks = localTasks;
        ChatTasks = chatTasks;
        var collaborativeLocalTasks = new LocalTaskExecutionService(
            localCatalog, Router, InvocationCoordinator, operationalLogger);
        CollaborativeAgents = new CollaborativeAgentService(
            new LocalCollaborativeAgentModelExecutor(localCatalog, collaborativeLocalTasks));
        ProjectTaskOrchestration = new ProjectTaskOrchestrationService(
            new ChatTaskProjectModelGateway(chatTasks, CopilotPlanner));
        GeminiDeveloperApiConnection = geminiDeveloperApiConnection;
        GeminiInference = new GeminiApprovedInferenceService(geminiDeveloperApiConnection, approvals);
        OpenAiInference = new OpenAiApprovedInferenceService(openAiApiConnection, approvals);
        OpenAiApiConnection = openAiApiConnection;
        AnthropicApiConnection = anthropicApiConnection;
        DeepSeekApiConnection = deepSeekApiConnection;
        OpenRouterApiConnection = openRouterApiConnection;
        OpenRouterProvider = openRouterProvider;
        OpenRouterCandidateCatalog = openRouterCandidateCatalog;
        GoogleCloudBillingConnection = googleCloudBillingConnection;
        GeminiProjectVerification = geminiProjectVerification;
        _googleCloudOAuth = googleCloudOAuth;
        _googleCloudBillingReader = googleCloudBillingReader;
        _googleCloudApiKeyProjectReader = googleCloudApiKeyProjectReader;
        _googleCloudProjectIdentityReader = googleCloudProjectIdentityReader;
        _googleCloudGeminiQuotaDiagnosticsReader = googleCloudGeminiQuotaDiagnosticsReader;
        GitHubAppConnection = githubAppConnection;
        _githubAppDeviceFlow = githubAppDeviceFlow;
        _githubAppTokens = new GitHubAppTokenLifecycleService(accounts, secrets, githubAppDeviceFlow);
        GitHubTokenRefreshWorker = new GitHubAppTokenRefreshWorker(_githubAppTokens);
        _githubAppRepositoryClient = githubAppRepositoryClient;
        GitHubRepositories = new GitHubAppRepositoryDiscoveryService(
            accounts, secrets, _githubAppTokens, _githubAppRepositoryClient, githubRepositorySelectionStore);
        GitHubLocalWorkspaces = new GitHubLocalWorkspaceService(
            GitHubRepositories, gitCommandRunner, githubWorkspaceRoot, dotnetTestRunner);
        var workspacesParent = Path.GetDirectoryName(Path.GetFullPath(githubWorkspaceRoot))
            ?? throw new InvalidOperationException("The GitHub workspace root has no parent directory.");
        LocalGitWorkspaces = new LocalGitWorkspaceService(
            new SqliteLocalGitRepositorySelectionStore(database),
            gitCommandRunner,
            Path.Combine(workspacesParent, "LocalGit"));
        AgentWorktreeCatalog = new CompositeAgentWorktreeCatalog(
            GitHubLocalWorkspaces, LocalGitWorkspaces);
        ProjectBuildTests = new ProjectAwareBuildTestRunner();
        AgentConversationState = new SqliteAgentConversationStateStore(database, checkpoints);
        OllamaAgent = new OllamaToolAgentService(
            ollama, AgentWorktreeCatalog, ProjectBuildTests, AgentConversationState,
            ChatTasks, CodexSpecialist);
        WorkspaceEditApprovals = new WorkspaceEditApprovalService(
            GitHubLocalWorkspaces, checkpoints, approvals);
        WorkspaceEditConsumption = new WorkspaceEditApprovalConsumptionService(
            GitHubLocalWorkspaces, checkpoints, approvals);
        WorkspaceEditApplication = new WorkspaceEditApplicationService(GitHubLocalWorkspaces);
        GitHubPullRequests = new GitHubApprovedPullRequestService(GitHubRepositories, githubAppRepositoryClient, approvals);
        GitHubPushes = new GitHubApprovedPushService(GitHubRepositories, GitHubLocalWorkspaces, approvals);
        GitHubWorkflowDispatches = new GitHubApprovedWorkflowDispatchService(GitHubRepositories, _githubAppRepositoryClient, approvals);
    }

    public BrowserBridgeService BrowserBridge { get; }
    public IProviderAccountStore Accounts { get; }
    public ISecretStore Secrets { get; }
    public IApprovalService Approvals { get; }
    public ApprovalInboxService ApprovalInbox { get; }
    public PaidCallApprovalService PaidCallApprovals { get; }
    public WorkspaceEditApprovalService WorkspaceEditApprovals { get; }
    public WorkspaceEditApprovalConsumptionService WorkspaceEditConsumption { get; }
    public WorkspaceEditApplicationService WorkspaceEditApplication { get; }
    public IAuditEventStore AuditEvents { get; }
    public SqliteOrchestratorDatabase Database { get; }
    public LocalDataBackupService LocalDataBackups { get; }
    public SqliteWaitingTaskStore WaitingTasks { get; }
    public WaitProposalService WaitProposals { get; }
    public ITaskCheckpointStore Checkpoints { get; }
    public SqliteTaskResumeExecutionStore ResumeExecutions { get; }
    public ITaskResumeResultStore ResumeResults { get; }
    public LocalTaskCheckpointService LocalTaskCheckpoints { get; }
    public OpenRouterTaskCheckpointService OpenRouterTaskCheckpoints { get; }
    public WaitResumeBackgroundWorker? WaitResumeWorker { get; }
    public ProviderRegistry Providers { get; }
    public IProviderRouter Router { get; }
    public ProviderInvocationCoordinator InvocationCoordinator { get; }
    public OllamaLocalProvider Ollama { get; }
    public LocalProviderCatalogService LocalCatalog { get; }
    public ProviderAccountConnectionService? GitHubCopilotAccountConnection { get; }
    public GitHubAppConnectionService GitHubAppConnection { get; }
    public GitHubAppTokenLifecycleService GitHubAppTokens => _githubAppTokens;
    public GitHubAppTokenRefreshWorker GitHubTokenRefreshWorker { get; }
    public GitHubAppRepositoryDiscoveryService GitHubRepositories { get; }
    public GitHubLocalWorkspaceService GitHubLocalWorkspaces { get; }
    public LocalGitWorkspaceService LocalGitWorkspaces { get; }
    public IAgentWorktreeCatalog AgentWorktreeCatalog { get; }
    public ProjectAwareBuildTestRunner ProjectBuildTests { get; }
    public IAgentConversationCollectionStore AgentConversationState { get; }
    public OllamaToolAgentService OllamaAgent { get; }
    public CodexCliSpecialistService CodexSpecialist { get; } = new();
    public GitHubApprovedPullRequestService GitHubPullRequests { get; }
    public GitHubApprovedPushService GitHubPushes { get; }
    public GitHubApprovedWorkflowDispatchService GitHubWorkflowDispatches { get; }
    public LocalTaskExecutionService LocalTasks { get; }
    public ChatTaskService ChatTasks { get; }
    public CollaborativeAgentService CollaborativeAgents { get; }
    public ProjectTaskOrchestrationService ProjectTaskOrchestration { get; }
    public GeminiDeveloperApiConnectionService GeminiDeveloperApiConnection { get; }
    public GeminiApprovedInferenceService GeminiInference { get; }
    public OpenAiApprovedInferenceService OpenAiInference { get; }
    public OpenAiApiConnectionService OpenAiApiConnection { get; }
    public AnthropicApiConnectionService AnthropicApiConnection { get; }
    public DeepSeekApiConnectionService DeepSeekApiConnection { get; }
    public OpenRouterApiConnectionService OpenRouterApiConnection { get; }
    public OpenRouterProvider OpenRouterProvider { get; }
    public OpenRouterProviderCandidateCatalog OpenRouterCandidateCatalog { get; }
    public GoogleCloudBillingConnectionService GoogleCloudBillingConnection { get; }
    public GoogleCloudGeminiProjectVerificationService GeminiProjectVerification { get; }
    public IOperationalLogger OperationalLogger { get; }
    public GitHubCopilotQuotaReader CopilotQuota { get; } = new();
    public GitHubCopilotPlanningService CopilotPlanner { get; } = new();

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
        if ((waitDependencyProbe is null) != (waitingTaskResumer is null && checkpointTaskExecutor is null))
            throw new ArgumentException("A dependency probe and task resumer or checkpoint executor must be configured together.");

        var operationalLogger = new JsonlOperationalLogger(Path.Combine(root, "Logs"));
        var database = new SqliteOrchestratorDatabase(Path.Combine(root, "orchestrator.db"));
        var localDataBackups = new LocalDataBackupService(database, root);
        try
        {
            localDataBackups.ApplyPendingRestoreOnStartupAsync(CancellationToken.None).GetAwaiter().GetResult();
            var accounts = new SqliteProviderAccountStore(database);
            var approvals = new SqliteApprovalService(database);
            var importer = new SqliteLegacyDataImporter(database, accounts, approvals);
            database.InitializeAsync(CancellationToken.None).GetAwaiter().GetResult();
            importer.ImportIfPresentAsync(root, CancellationToken.None).GetAwaiter().GetResult();
    
            var waitingTasks = new SqliteWaitingTaskStore(database);
            var resumeExecutions = new SqliteTaskResumeExecutionStore(database);
            ITaskCheckpointStore checkpoints =
                new WindowsDpapiTaskCheckpointStore(Path.Combine(root, "Checkpoints"));
            ITaskResumeResultStore resumeResults =
                new SqliteProtectedTaskResumeResultStore(database, checkpoints);
    
            var secrets = new WindowsCredentialManagerSecretStore();
            var providers = new ProviderRegistry();
            var ollama = new OllamaLocalProvider(ollamaHandler, ollamaEndpoint);
            providers.Register(ollama);
            var localCatalog = new LocalProviderCatalogService(ollama, enableLocalOllama);
            var openRouterProvider = new OpenRouterProvider(accounts, secrets);
            providers.Register(openRouterProvider);
            var credentialAvailability = new SecretStoreProviderCredentialAvailabilityProbe(secrets);
            var openRouterCandidateCatalog = new OpenRouterProviderCandidateCatalog(
                localCatalog, openRouterProvider, accounts, credentialAvailability);
            var openRouterApiConnection = new OpenRouterApiConnectionService(
                accounts, secrets, openRouterProvider);
            var router = new DefaultProviderRouter();
            var invocations = new ProviderInvocationCoordinator(
                providers, approvals, accounts, credentialAvailability);
            var localTasks = new LocalTaskExecutionService(
                openRouterCandidateCatalog, router, invocations, operationalLogger);
            var chatTasks = new ChatTaskService(openRouterCandidateCatalog, localTasks);
            var geminiDeveloperApiConnection = new GeminiDeveloperApiConnectionService(accounts, secrets);
            var openAiApiConnection = new OpenAiApiConnectionService(accounts, secrets);
            var anthropicApiConnection = new AnthropicApiConnectionService(accounts, secrets);
            var deepSeekApiConnection = new DeepSeekApiConnectionService(accounts, secrets);
            var googleCloudOAuth = new GoogleCloudOAuthDesktopClient();
            var googleCloudBillingReader = new GoogleCloudProjectBillingReader();
            var googleCloudApiKeyProjectReader = new GoogleCloudApiKeyProjectReader();
            var googleCloudProjectIdentityReader = new GoogleCloudProjectIdentityReader();
            var googleCloudGeminiQuotaDiagnosticsReader = new GoogleCloudGeminiQuotaDiagnosticsReader();
            var googleCloudBillingConnection = new GoogleCloudBillingConnectionService(
                accounts, secrets, googleCloudOAuth, googleCloudBillingReader);
            var geminiProjectVerification = new GoogleCloudGeminiProjectVerificationService(
                geminiDeveloperApiConnection, googleCloudBillingConnection, secrets,
                googleCloudApiKeyProjectReader, googleCloudProjectIdentityReader, googleCloudBillingReader,
                googleCloudGeminiQuotaDiagnosticsReader);
            var githubAppDeviceFlow = new GitHubAppDeviceFlowClient();
            var githubAppConnection = new GitHubAppConnectionService(accounts, secrets, githubAppDeviceFlow);
            var githubAppRepositoryClient = new GitHubAppRepositoryClient();
            var githubRepositorySelectionStore = new SqliteGitHubRepositorySelectionStore(database);
            IGitCommandRunner gitCommandRunner = new GitCommandRunner();
            ILocalDotnetTestRunner dotnetTestRunner = new LocalDotnetTestRunner();
    
            // Default replay supports only local Ollama and explicitly approved, account-bound
            // OpenRouter :free retries. Both probes are read-only; both executors re-enter the
            // normal FreeOnly routing and last-mile invocation gate.
            var effectiveProbe = waitDependencyProbe;
            var effectiveResumer = waitingTaskResumer;
            var effectiveExecutor = checkpointTaskExecutor;
            if (effectiveProbe is null)
            {
                var openRouterWaitProbe = new OpenRouterWaitDependencyProbe(
                    accounts, credentialAvailability, openRouterProvider,
                    () => openRouterCandidateCatalog.IsSessionConsentEnabled);
                var openRouterCheckpointExecutor = new OpenRouterCheckpointTaskExecutor(localTasks, resumeResults);
                if (enableLocalOllama)
                {
                    effectiveProbe = new CompositeWaitDependencyProbe(
                        new OllamaWaitDependencyProbe(ollama), openRouterWaitProbe);
                    effectiveExecutor = new CompositeCheckpointTaskExecutor(
                        new LocalCheckpointTaskExecutor(localTasks, resumeResults),
                        openRouterCheckpointExecutor);
                }
                else
                {
                    effectiveProbe = openRouterWaitProbe;
                    effectiveExecutor = openRouterCheckpointExecutor;
                }
            }
    
            var configuredResumer = effectiveResumer ??
                (effectiveExecutor is null ? null :
                    new ProtectedCheckpointTaskResumer(checkpoints, resumeExecutions, effectiveExecutor));
            WaitResumeBackgroundWorker? waitResumeWorker = null;
            if (effectiveProbe is not null && configuredResumer is not null)
            {
                var coordinator = new WaitResumeCoordinator(waitingTasks, effectiveProbe, configuredResumer);
                waitResumeWorker = new WaitResumeBackgroundWorker(
                    (now, maximumCount, cancellationToken) =>
                        coordinator.ProcessDueAsync(now, maximumCount, cancellationToken),
                    operationalLogger, waitWorkerInterval, waitWorkerBatchSize);
            }
    
            var resolvedCopilotCliPath = string.IsNullOrWhiteSpace(copilotCliExecutablePath)
                ? GitHubCopilotCliAuthenticator.TryFindExecutable()
                : copilotCliExecutablePath;
            var copilotConnection = string.IsNullOrWhiteSpace(resolvedCopilotCliPath)
                ? null
                : new ProviderAccountConnectionService(accounts,
                    new GitHubCopilotCliAuthenticator(resolvedCopilotCliPath));
            var runtime = new OrchestratorRuntime(accounts, secrets, approvals,
                new SqliteAuditEventStore(database), database, localDataBackups, waitingTasks, checkpoints, resumeExecutions,
                resumeResults, waitResumeWorker, providers, ollama, localCatalog, localTasks, chatTasks,
                geminiDeveloperApiConnection, openAiApiConnection, anthropicApiConnection, deepSeekApiConnection,
                openRouterApiConnection, openRouterProvider, openRouterCandidateCatalog,
                googleCloudBillingConnection, googleCloudOAuth,
                googleCloudBillingReader, googleCloudApiKeyProjectReader, googleCloudProjectIdentityReader,
                googleCloudGeminiQuotaDiagnosticsReader, geminiProjectVerification, operationalLogger, copilotConnection,
                githubAppConnection, githubAppDeviceFlow, githubAppRepositoryClient, githubRepositorySelectionStore,
                gitCommandRunner, dotnetTestRunner, Path.Combine(root, "Workspaces", "GitHub"));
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
        catch
        {
            localDataBackups.Dispose();
            throw;
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        try
        {
            await BrowserBridge.DisposeAsync().ConfigureAwait(false);
            if (WaitResumeWorker is not null)
                await WaitResumeWorker.DisposeAsync().ConfigureAwait(false);
            await GitHubTokenRefreshWorker.DisposeAsync().ConfigureAwait(false);
            await CopilotPlanner.DisposeAsync().ConfigureAwait(false);
            CodexSpecialist.Dispose();
            Ollama.Dispose();
            OpenRouterProvider.Dispose();
            _googleCloudOAuth.Dispose();
            _googleCloudBillingReader.Dispose();
            _googleCloudApiKeyProjectReader.Dispose();
            _googleCloudProjectIdentityReader.Dispose();
            _googleCloudGeminiQuotaDiagnosticsReader.Dispose();
            _githubAppTokens.Dispose();
            _githubAppRepositoryClient.Dispose();
            _githubAppDeviceFlow.Dispose();
            await _operationalLogger.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            LocalDataBackups.Dispose();
        }
    }
}
