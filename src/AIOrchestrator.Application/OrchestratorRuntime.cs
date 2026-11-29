using AIOrchestrator.Application.Approvals;
using AIOrchestrator.Application.Execution;
using AIOrchestrator.Application.Providers;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Execution;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Core.Routing;
using AIOrchestrator.Infrastructure.Approvals;
using AIOrchestrator.Infrastructure.Providers;
using AIOrchestrator.Infrastructure.Security;

namespace AIOrchestrator.Application;

/// <summary>
/// Explicit composition root for the local-first runtime. It does not start
/// network listeners, create credentials, or enable cloud providers.
/// </summary>
public sealed class OrchestratorRuntime : IDisposable
{
    private OrchestratorRuntime(
        IProviderAccountStore accounts,
        ISecretStore secrets,
        JsonApprovalService approvals,
        ProviderRegistry providers,
        OllamaLocalProvider ollama,
        LocalProviderCatalogService localCatalog)
    {
        Accounts = accounts;
        Secrets = secrets;
        Approvals = approvals;
        ApprovalInbox = new ApprovalInboxService(approvals);
        Providers = providers;
        Router = new DefaultProviderRouter();
        InvocationCoordinator = new ProviderInvocationCoordinator(providers, approvals);
        Ollama = ollama;
        LocalCatalog = localCatalog;
        LocalTasks = new LocalTaskExecutionService(localCatalog, Router, InvocationCoordinator);
    }

    public IProviderAccountStore Accounts { get; }
    public ISecretStore Secrets { get; }
    public JsonApprovalService Approvals { get; }
    public ApprovalInboxService ApprovalInbox { get; }
    public ProviderRegistry Providers { get; }
    public IProviderRouter Router { get; }
    public ProviderInvocationCoordinator InvocationCoordinator { get; }
    public OllamaLocalProvider Ollama { get; }
    public LocalProviderCatalogService LocalCatalog { get; }
    public LocalTaskExecutionService LocalTasks { get; }

    public static OrchestratorRuntime CreateForCurrentUser(
        string? dataDirectory = null,
        Uri? ollamaEndpoint = null,
        HttpMessageHandler? ollamaHandler = null,
        bool enableLocalOllama = true)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The desktop runtime requires Windows Credential Manager.");

        var root = Path.GetFullPath(dataDirectory ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AIOrchestrator"));
        Directory.CreateDirectory(root);

        var accounts = new JsonProviderAccountStore(Path.Combine(root, "provider-accounts.json"));
        var approvals = new JsonApprovalService(Path.Combine(root, "approvals.json"));
        var secrets = new WindowsCredentialManagerSecretStore();
        var providers = new ProviderRegistry();
        var ollama = new OllamaLocalProvider(ollamaHandler, ollamaEndpoint);
        providers.Register(ollama);

        var localCatalog = new LocalProviderCatalogService(ollama, enableLocalOllama);
        return new OrchestratorRuntime(accounts, secrets, approvals, providers, ollama, localCatalog);
    }

    public void Dispose() => Ollama.Dispose();
}
