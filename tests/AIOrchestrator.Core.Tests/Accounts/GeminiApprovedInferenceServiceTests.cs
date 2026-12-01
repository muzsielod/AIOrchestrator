using System.Net;
using AIOrchestrator.Application.Accounts;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Approvals;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Core.Routing;
using Xunit;

namespace AIOrchestrator.Core.Tests.Accounts;

public sealed class GeminiApprovedInferenceServiceTests
{
    private const string Catalog = """{"models":[{"name":"models/gemini-3.8-flash","displayName":"Gemini 3.8 Flash","inputTokenLimit":100000,"supportedGenerationMethods":["generateContent"]}]}""";

    [Fact]
    public async Task UnknownCostRequestRequiresApprovalAndExecutesExactlyOnce()
    {
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var handlers = new List<GeminiHandler>();
        var connection = new GeminiDeveloperApiConnectionService(accounts, secrets, () =>
        {
            var handler = new GeminiHandler();
            handlers.Add(handler);
            return handler;
        });
        await connection.ConnectAsync("test-api-key", CancellationToken.None);
        var approvals = new FakeApprovalService();
        var inference = new GeminiApprovedInferenceService(connection, approvals);

        var pending = await inference.RequestApprovalAsync(
            "models/gemini-3.8-flash", "", "private prompt content", 256, false,
            UsagePolicyMode.AskBeforePaid, CancellationToken.None);

        Assert.Equal(ApprovalState.Pending, pending.State);
        Assert.Equal(ProposedActionKind.PaidProviderCall, pending.ActionKind);
        Assert.Contains("request SHA-256", pending.Summary);
        Assert.DoesNotContain("private prompt content", pending.Summary);
        Assert.DoesNotContain("private prompt content", approvals.LastAction!.Summary);

        var approved = await approvals.DecideAsync(pending.ActionId, ApprovalState.Approved, CancellationToken.None);
        var output = await inference.ExecuteApprovedAsync(approved, CancellationToken.None);

        Assert.Equal("approved response", output);
        Assert.Equal(1, handlers[^1].GenerationCalls);
        Assert.Equal(ApprovalState.Executed, (await approvals.GetStateAsync(pending.ActionId)));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            inference.ExecuteApprovedAsync(approved, CancellationToken.None));
        Assert.Equal(1, handlers[^1].GenerationCalls);
    }

    [Fact]
    public async Task FreeOnlyRejectsUnknownCostBeforeCreatingApproval()
    {
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var connection = new GeminiDeveloperApiConnectionService(
            accounts, secrets, () => new GeminiHandler());
        await connection.ConnectAsync("test-api-key", CancellationToken.None);
        var approvals = new FakeApprovalService();
        var inference = new GeminiApprovedInferenceService(connection, approvals);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            inference.RequestApprovalAsync("models/gemini-3.8-flash", "", "prompt", 128, false,
                UsagePolicyMode.FreeOnly, CancellationToken.None));

        Assert.Null(approvals.LastAction);
    }

    [Fact]
    public async Task AccountDisconnectAfterApprovalPreventsInference()
    {
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var connection = new GeminiDeveloperApiConnectionService(
            accounts, secrets, () => new GeminiHandler());
        await connection.ConnectAsync("test-api-key", CancellationToken.None);
        var approvals = new FakeApprovalService();
        var inference = new GeminiApprovedInferenceService(connection, approvals);
        var pending = await inference.RequestApprovalAsync(
            "models/gemini-3.8-flash", "", "prompt", 128, false,
            UsagePolicyMode.AskBeforePaid, CancellationToken.None);
        var approved = await approvals.DecideAsync(pending.ActionId, ApprovalState.Approved, CancellationToken.None);

        await connection.DisconnectAsync(CancellationToken.None);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            inference.ExecuteApprovedAsync(approved, CancellationToken.None));
        Assert.Equal(ApprovalState.Approved, await approvals.GetStateAsync(pending.ActionId));
    }

    private sealed class GeminiHandler : HttpMessageHandler
    {
        public int GenerationCalls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Catalog) });

            if (request.Method == HttpMethod.Post)
            {
                GenerationCalls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"candidates":[{"content":{"parts":[{"text":"approved response"}]}}]}""")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.MethodNotAllowed));
        }
    }

    private sealed class FakeAccountStore : IProviderAccountStore
    {
        public List<ProviderAccount> Items { get; } = [];
        public Task<IReadOnlyList<ProviderAccount>> GetAllAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ProviderAccount>>(Items.ToArray());
        public Task<ProviderAccount?> GetAsync(Guid accountId, CancellationToken cancellationToken) =>
            Task.FromResult(Items.SingleOrDefault(x => x.AccountId == accountId));
        public Task SaveAsync(ProviderAccount account, CancellationToken cancellationToken)
        {
            Items.RemoveAll(x => x.AccountId == account.AccountId);
            Items.Add(account);
            return Task.CompletedTask;
        }
        public Task<bool> DeleteAsync(Guid accountId, CancellationToken cancellationToken) =>
            Task.FromResult(Items.RemoveAll(x => x.AccountId == accountId) > 0);
    }

    private sealed class FakeSecretStore : ISecretStore
    {
        private readonly Dictionary<string, string> _items = new(StringComparer.Ordinal);
        public Task<string> StoreAsync(string secret, CancellationToken cancellationToken)
        {
            var id = Guid.NewGuid().ToString("N");
            _items.Add(id, secret);
            return Task.FromResult(id);
        }
        public Task<string?> RetrieveAsync(string referenceId, CancellationToken cancellationToken) =>
            Task.FromResult(_items.GetValueOrDefault(referenceId));
        public Task DeleteAsync(string referenceId, CancellationToken cancellationToken)
        {
            _items.Remove(referenceId);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeApprovalService : IApprovalService
    {
        private readonly Dictionary<Guid, ApprovalRecord> _records = [];
        public ProposedAction? LastAction { get; private set; }

        public Task<ApprovalRecord> RequestApprovalAsync(ProposedAction action, CancellationToken cancellationToken)
        {
            LastAction = action;
            var record = new ApprovalRecord(action.Id, action.ActionHash, ApprovalState.Pending,
                null, action.ExpiresAt)
            {
                ActionKind = action.Kind,
                Target = action.Target,
                Summary = action.Summary,
                RequestedAt = DateTimeOffset.UtcNow
            };
            _records.Add(action.Id, record);
            return Task.FromResult(record);
        }

        public Task<IReadOnlyList<ApprovalRecord>> GetPendingAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ApprovalRecord>>(_records.Values.Where(x => x.State == ApprovalState.Pending).ToArray());

        public Task<bool> IsApprovedForExactActionAsync(Guid actionId, string actionHash, CancellationToken cancellationToken) =>
            Task.FromResult(_records.TryGetValue(actionId, out var item) &&
                item.State == ApprovalState.Approved && item.ActionHash == actionHash);

        public Task<bool> TryConsumeApprovedAsync(Guid actionId, string actionHash, CancellationToken cancellationToken)
        {
            if (!_records.TryGetValue(actionId, out var item) ||
                item.State != ApprovalState.Approved || item.ActionHash != actionHash ||
                item.ExpiresAt <= DateTimeOffset.UtcNow)
                return Task.FromResult(false);
            _records[actionId] = item with { State = ApprovalState.Executed };
            return Task.FromResult(true);
        }

        public Task<ApprovalRecord> DecideAsync(Guid actionId, ApprovalState decision, CancellationToken cancellationToken)
        {
            var item = _records[actionId];
            var updated = item with { State = decision, DecidedAt = DateTimeOffset.UtcNow };
            _records[actionId] = updated;
            return Task.FromResult(updated);
        }

        public Task<ApprovalState> GetStateAsync(Guid actionId) => Task.FromResult(_records[actionId].State);
    }
}
