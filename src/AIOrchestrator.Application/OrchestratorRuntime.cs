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
        ProviderRegistry providers, OllamaLocalProvider ollama,
        LocalProviderCatalogService localCatalog, JsonlOperationalLogger operationalLogger,
        ProviderAccountConnectionService? githubCopilotAccountConnection)
    {
        Accounts = accounts;
        Secrets = secrets;
        Approvals = approvals;
        ApprovalInbox = new ApprovalInboxService(approvals);
        AuditEvents = auditEvents;
        Database = database;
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
        string? copilotCliExecutablePath = null)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The desktop runtime requires Windows Credential Manager.");

        var root = Path.GetFullPath(dataDirectory ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AIOrchestrator"));
        Directory.CreateDirectory(root);

        var operationalLogger = new JsonlOperationalLogger(Path.Combine(root, "Logs"));
        var database = new SqliteOrchestratorDatabase(Path.Combine(root, "orchestrator.db"));
        var accounts = new SqliteProviderAccountStore(database);
        var approvals = new SqliteApprovalService(database);
        var importer = new SqliteLegacyDataImporter(database, accounts, approvals);
        database.InitializeAsync(CancellationToken.None).GetAwaiter().GetResult();
        importer.ImportIfPresentAsync(root, CancellationToken.None).GetAwaiter().GetResult();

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
            new SqliteAuditEventStore(database), database, providers, ollama, localCatalog, operationalLogger,
            copilotConnection);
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

    public void Dispose()
    {
        Ollama.Dispose();
        _operationalLogger.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
