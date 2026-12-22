using System.Text.Json;
using AIOrchestrator.Application.Accounts;
using AIOrchestrator.Application.Execution;
using AIOrchestrator.Infrastructure.Execution;
using Xunit;

namespace AIOrchestrator.Core.Tests.Application;

public sealed class LocalWorktreeAgentToolExecutorTests
{
    [Fact]
    public async Task GreenProposalCannotBeAppliedUntilCoordinatorRereadsExactTarget()
    {
        using var sandbox = new TemporaryWorktree();
        var target = Path.Combine(sandbox.Root, "src", "Feature.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await File.WriteAllTextAsync(target, "original content");
        var executor = CreateExecutor(sandbox);
        var conversation = Guid.NewGuid();
        var run = Guid.NewGuid();

        var proposal = await ExecuteAsync(executor, sandbox, conversation, run, "propose_file_change",
            new { path = "src/Feature.cs", content = "approved content", reason = "Implement the requested feature." });
        Assert.StartsWith("GREEN", proposal, StringComparison.Ordinal);
        var proposalId = ExtractProposalId(proposal);
        Assert.Equal("original content", await File.ReadAllTextAsync(target));

        var premature = await ExecuteAsync(executor, sandbox, conversation, run, "approve_file_change",
            new { proposal_id = proposalId, justification = "Looks correct." });
        Assert.StartsWith("YELLOW", premature, StringComparison.Ordinal);
        Assert.Contains("has not re-read", premature, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("original content", await File.ReadAllTextAsync(target));

        var reread = await ExecuteAsync(executor, sandbox, conversation, run, "read_file",
            new { path = "src/Feature.cs" });
        Assert.Equal("original content", reread);

        var applied = await ExecuteAsync(executor, sandbox, conversation, run, "approve_file_change",
            new { proposal_id = proposalId, justification = "The reread baseline and proposed diff are in scope." });
        Assert.StartsWith("GREEN", applied, StringComparison.Ordinal);
        Assert.Contains("Wrote src/Feature.cs", applied, StringComparison.Ordinal);
        Assert.Equal("approved content", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task YellowProposalWaitsForExplicitUserApprovalAndShowsBothVersions()
    {
        using var sandbox = new TemporaryWorktree();
        var target = Path.Combine(sandbox.Root, "Directory.Build.props");
        await File.WriteAllTextAsync(target, "<Project />");
        var executor = CreateExecutor(sandbox);
        AgentFileChangeApprovalRequest? captured = null;
        var approvalCalls = 0;
        executor.SetFileChangeApprovalHandler((request, _) =>
        {
            captured = request;
            approvalCalls++;
            return Task.FromResult(true);
        });
        var conversation = Guid.NewGuid();
        var run = Guid.NewGuid();

        var proposal = await ExecuteAsync(executor, sandbox, conversation, run, "propose_file_change",
            new { path = "Directory.Build.props", content = "<Project><PropertyGroup /></Project>", reason = "Change shared build settings." });
        Assert.StartsWith("YELLOW", proposal, StringComparison.Ordinal);
        var proposalId = ExtractProposalId(proposal);
        Assert.Equal("<Project />", await File.ReadAllTextAsync(target));
        Assert.Equal(0, approvalCalls);

        await ExecuteAsync(executor, sandbox, conversation, run, "read_file",
            new { path = "Directory.Build.props" });
        var result = await ExecuteAsync(executor, sandbox, conversation, run, "approve_file_change",
            new { proposal_id = proposalId, justification = "The user must approve this elevated-risk change." });

        Assert.StartsWith("GREEN", result, StringComparison.Ordinal);
        Assert.Equal(1, approvalCalls);
        Assert.NotNull(captured);
        Assert.Equal("Directory.Build.props", captured.RelativePath);
        Assert.Equal("<Project />", captured.OriginalContent);
        Assert.Equal("<Project><PropertyGroup /></Project>", captured.ProposedContent);
        Assert.Equal("<Project><PropertyGroup /></Project>", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task UserRejectionLeavesYellowTargetUnchanged()
    {
        using var sandbox = new TemporaryWorktree();
        var target = Path.Combine(sandbox.Root, "Directory.Build.props");
        await File.WriteAllTextAsync(target, "original");
        var executor = CreateExecutor(sandbox);
        executor.SetFileChangeApprovalHandler((_, _) => Task.FromResult(false));
        var conversation = Guid.NewGuid();
        var run = Guid.NewGuid();

        var proposal = await ExecuteAsync(executor, sandbox, conversation, run, "propose_file_change",
            new { path = "Directory.Build.props", content = "replacement", reason = "Elevated-risk test change." });
        var proposalId = ExtractProposalId(proposal);
        await ExecuteAsync(executor, sandbox, conversation, run, "read_file",
            new { path = "Directory.Build.props" });

        var result = await ExecuteAsync(executor, sandbox, conversation, run, "approve_file_change",
            new { proposal_id = proposalId, justification = "The user should decide." });

        Assert.Contains("user rejected", result, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("original", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task FinalHashCheckBlocksChangeMadeWhileYellowDialogIsOpen()
    {
        using var sandbox = new TemporaryWorktree();
        var target = Path.Combine(sandbox.Root, "Directory.Build.props");
        await File.WriteAllTextAsync(target, "original");
        var executor = CreateExecutor(sandbox);
        executor.SetFileChangeApprovalHandler((_, _) =>
        {
            File.WriteAllText(target, "changed by another process during approval");
            return Task.FromResult(true);
        });
        var conversation = Guid.NewGuid();
        var run = Guid.NewGuid();

        var proposal = await ExecuteAsync(executor, sandbox, conversation, run, "propose_file_change",
            new { path = "Directory.Build.props", content = "agent replacement", reason = "Elevated-risk test change." });
        var proposalId = ExtractProposalId(proposal);
        await ExecuteAsync(executor, sandbox, conversation, run, "read_file",
            new { path = "Directory.Build.props" });

        var result = await ExecuteAsync(executor, sandbox, conversation, run, "approve_file_change",
            new { proposal_id = proposalId, justification = "User confirmed the exact proposed change." });

        Assert.Contains("stale", result, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("changed by another process during approval", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task ProposalCannotBeApprovedFromAnotherConversation()
    {
        using var sandbox = new TemporaryWorktree();
        var target = Path.Combine(sandbox.Root, "src", "Feature.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await File.WriteAllTextAsync(target, "original");
        var executor = CreateExecutor(sandbox);
        var firstConversation = Guid.NewGuid();
        var firstRun = Guid.NewGuid();

        var proposal = await ExecuteAsync(executor, sandbox, firstConversation, firstRun, "propose_file_change",
            new { path = "src/Feature.cs", content = "replacement", reason = "Scoped proposal test." });
        var proposalId = ExtractProposalId(proposal);
        await ExecuteAsync(executor, sandbox, firstConversation, firstRun, "read_file",
            new { path = "src/Feature.cs" });

        var crossConversation = await ExecuteAsync(executor, sandbox, Guid.NewGuid(), Guid.NewGuid(),
            "approve_file_change",
            new { proposal_id = proposalId, justification = "Attempt cross-conversation approval." });

        Assert.StartsWith("RED", crossConversation, StringComparison.Ordinal);
        Assert.Contains("different conversation", crossConversation, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("original", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task UnknownDirectWriteToolAndPathTraversalCannotModifyWorktree()
    {
        using var sandbox = new TemporaryWorktree();
        await File.WriteAllTextAsync(sandbox.OutsidePath, "outside");
        var executor = CreateExecutor(sandbox);

        var unknownWrite = await ExecuteAsync(executor, sandbox, Guid.NewGuid(), Guid.NewGuid(),
            "write_file", new { path = "inside.txt", content = "not allowed" });
        Assert.Contains("not in the host allowlist", unknownWrite, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(sandbox.Root, "inside.txt")));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ExecuteAsync(executor, sandbox, Guid.NewGuid(), Guid.NewGuid(),
                "propose_file_change",
                new { path = "../outside.txt", content = "overwrite", reason = "Traversal must be blocked." }));
        Assert.Equal("outside", await File.ReadAllTextAsync(sandbox.OutsidePath));
    }

    private static LocalWorktreeAgentToolExecutor CreateExecutor(TemporaryWorktree sandbox) =>
        new(new SingleWorktreeCatalog(sandbox.Worktree), new ProjectAwareBuildTestRunner());

    private static async Task<string> ExecuteAsync(
        LocalWorktreeAgentToolExecutor executor,
        TemporaryWorktree sandbox,
        Guid conversation,
        Guid run,
        string tool,
        object arguments)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(arguments));
        return await executor.ExecuteAsync(
            conversation,
            run,
            sandbox.Worktree.Id,
            tool,
            document.RootElement,
            allowFileEdits: true,
            allowProjectCommands: false,
            controllerModelId: "test-controller",
            progress: null,
            cancellationToken: CancellationToken.None);
    }

    private static string ExtractProposalId(string response)
    {
        const string marker = "Proposal ";
        var start = response.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, "The host did not return a proposal identifier.");
        start += marker.Length;
        var end = response.IndexOf(' ', start);
        Assert.True(end > start, "The host returned a malformed proposal identifier.");
        return response[start..end];
    }

    private sealed class SingleWorktreeCatalog(GitHubDisposableWorktreeInfo worktree) : IAgentWorktreeCatalog
    {
        public Task<IReadOnlyList<GitHubDisposableWorktreeInfo>> ListDisposableWorktreesAsync(
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<GitHubDisposableWorktreeInfo>>([worktree]);

        public Task<GitHubDisposableWorktreeInfo?> FindDisposableWorktreeAsync(
            string worktreeId,
            CancellationToken cancellationToken) =>
            Task.FromResult<GitHubDisposableWorktreeInfo?>(
                string.Equals(worktreeId, worktree.Id, StringComparison.Ordinal) ? worktree : null);
    }

    private sealed class TemporaryWorktree : IDisposable
    {
        private readonly string _sandboxDirectory;

        public TemporaryWorktree()
        {
            _sandboxDirectory = Path.Combine(Path.GetTempPath(), "AIOrchestratorTests",
                Guid.NewGuid().ToString("N"));
            Root = Path.Combine(_sandboxDirectory, "worktree");
            Directory.CreateDirectory(Root);
            Worktree = new GitHubDisposableWorktreeInfo(
                Guid.NewGuid().ToString("N"), Root, "test-commit", true, false,
                "TrafficLightTests", "LocalGit");
        }

        public string Root { get; }
        public string OutsidePath => Path.Combine(_sandboxDirectory, "outside.txt");
        public GitHubDisposableWorktreeInfo Worktree { get; }

        public void Dispose()
        {
            if (Directory.Exists(_sandboxDirectory))
                Directory.Delete(_sandboxDirectory, recursive: true);
        }
    }
}
