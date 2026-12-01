using AIOrchestrator.Infrastructure.Providers;
using System.Net;
using System.Text.Json;
using AIOrchestrator.Application.Accounts;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Approvals;
using AIOrchestrator.Core.Routing;
using Xunit;

namespace AIOrchestrator.Core.Tests.Accounts;

public sealed class OpenAiApprovedInferenceServiceTests
{
    private const string Catalog = """{"object":"list","data":[{"id":"model-test","object":"model","owned_by":"openai"}]}""";
    private const string Response = """{"id":"resp_test","status":"completed","output":[{"type":"message","content":[{"type":"output_text","text":"approved OpenAI response"}]}]}""";

    [Fact]
    public async Task UnknownCostRequestRequiresExactOneUseApprovalAndDisablesResponseStorage()
    {
        var traffic = new Traffic();
        var (connection, _, _) = await CreateConnectedConnectionAsync(traffic);
        var approvals = new FakeApprovalService();
        var inference = new OpenAiApprovedInferenceService(connection, approvals);

        var pending = await inference.RequestApprovalAsync(
            "model-test", "system instruction", "private prompt content", 512, false,
            UsagePolicyMode.AskBeforePaid, CancellationToken.None);

        Assert.Equal(ApprovalState.Pending, pending.State);
        Assert.Equal(ProposedActionKind.PaidProviderCall, pending.ActionKind);
        Assert.Contains("request SHA-256", pending.Summary);
        Assert.DoesNotContain("private prompt content", pending.Summary);
        Assert.DoesNotContain("private prompt content", approvals.LastAction!.Summary);
        Assert.Equal(0, traffic.PostCount);

        var approved = await approvals.DecideAsync(
            pending.ActionId, ApprovalState.Approved, CancellationToken.None);
        var output = await inference.ExecuteApprovedAsync(approved, CancellationToken.None);

        Assert.Equal("approved OpenAI response", output);
        Assert.Equal(1, traffic.PostCount);
        Assert.Equal(ApprovalState.Executed, await approvals.GetStateAsync(pending.ActionId));

        var post = Assert.Single(traffic.Requests.Where(item => item.Method == HttpMethod.Post));
        Assert.Equal("api.openai.com", post.Uri.Host);
        Assert.Equal("/v1/responses", post.Uri.AbsolutePath);
        Assert.Equal("Bearer test-openai-key", post.Authorization);
        using (var body = JsonDocument.Parse(post.Body))
        {
            Assert.Equal("model-test", body.RootElement.GetProperty("model").GetString());
            Assert.Equal("private prompt content", body.RootElement.GetProperty("input").GetString());
            Assert.Equal("system instruction", body.RootElement.GetProperty("instructions").GetString());
            Assert.Equal(512, body.RootElement.GetProperty("max_output_tokens").GetInt32());
            Assert.False(body.RootElement.GetProperty("store").GetBoolean());
            Assert.False(body.RootElement.TryGetProperty("tools", out _));
            Assert.False(body.RootElement.TryGetProperty("background", out _));
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            inference.ExecuteApprovedAsync(approved, CancellationToken.None));
        Assert.Equal(1, traffic.PostCount);
    }

    [Fact]
    public async Task FreeOnlyRejectsUnknownCostBeforeCreatingApproval()
    {
        var traffic = new Traffic();
        var (connection, _, _) = await CreateConnectedConnectionAsync(traffic);
        var approvals = new FakeApprovalService();
        var inference = new OpenAiApprovedInferenceService(connection, approvals);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            inference.RequestApprovalAsync("model-test", "", "prompt", 128, false,
                UsagePolicyMode.FreeOnly, CancellationToken.None));

        Assert.Null(approvals.LastAction);
        Assert.Equal(0, traffic.PostCount);
    }

    [Fact]
    public async Task AccountDisconnectAfterApprovalPreventsInference()
    {
        var traffic = new Traffic();
        var (connection, _, _) = await CreateConnectedConnectionAsync(traffic);
        var approvals = new FakeApprovalService();
        var inference = new OpenAiApprovedInferenceService(connection, approvals);
        var pending = await inference.RequestApprovalAsync(
            "model-test", "", "prompt", 128, false,
            UsagePolicyMode.AskBeforePaid, CancellationToken.None);
        var approved = await approvals.DecideAsync(
            pending.ActionId, ApprovalState.Approved, CancellationToken.None);

        await connection.DisconnectAsync(CancellationToken.None);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            inference.ExecuteApprovedAsync(approved, CancellationToken.None));

        Assert.Equal(ApprovalState.Approved, await approvals.GetStateAsync(pending.ActionId));
        Assert.Equal(0, traffic.PostCount);
    }

    [Fact]
    public async Task ReconnectingWithAReplacementKeyAfterApprovalPreventsDispatch()
    {
        var traffic = new Traffic();
        var (connection, _, secrets) = await CreateConnectedConnectionAsync(traffic);
        var approvals = new FakeApprovalService();
        var inference = new OpenAiApprovedInferenceService(connection, approvals);
        var pending = await inference.RequestApprovalAsync(
            "model-test", "", "prompt", 128, false,
            UsagePolicyMode.AskBeforePaid, CancellationToken.None);
        var approved = await approvals.DecideAsync(
            pending.ActionId, ApprovalState.Approved, CancellationToken.None);

        await connection.ConnectAsync("replacement-openai-key", CancellationToken.None);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            inference.ExecuteApprovedAsync(approved, CancellationToken.None));

        Assert.Equal(0, traffic.PostCount);
        Assert.Equal(ApprovalState.Approved, await approvals.GetStateAsync(pending.ActionId));
        Assert.Contains("replacement-openai-key", secrets.Items.Values);
    }

    [Fact]
    public async Task ModifiedApprovalDoesNotDispatch()
    {
        var traffic = new Traffic();
        var (connection, _, _) = await CreateConnectedConnectionAsync(traffic);
        var approvals = new FakeApprovalService();
        var inference = new OpenAiApprovedInferenceService(connection, approvals);
        var pending = await inference.RequestApprovalAsync(
            "model-test", "", "prompt", 128, false,
            UsagePolicyMode.AskBeforePaid, CancellationToken.None);
        var approved = await approvals.DecideAsync(
            pending.ActionId, ApprovalState.Approved, CancellationToken.None);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            inference.ExecuteApprovedAsync(approved with { Summary = approved.Summary + " modified" },
                CancellationToken.None));

        Assert.Equal(0, traffic.PostCount);
        Assert.Equal(ApprovalState.Approved, await approvals.GetStateAsync(pending.ActionId));
    }

    [Fact]
    public async Task AmbiguousHttpFailureIsNeverRetried()
    {
        var traffic = new Traffic { PostStatus = HttpStatusCode.ServiceUnavailable };
        var (connection, _, _) = await CreateConnectedConnectionAsync(traffic);
        var approvals = new FakeApprovalService();
        var inference = new OpenAiApprovedInferenceService(connection, approvals);
        var pending = await inference.RequestApprovalAsync(
            "model-test", "", "prompt", 128, false,
            UsagePolicyMode.AskBeforePaid, CancellationToken.None);
        var approved = await approvals.DecideAsync(
            pending.ActionId, ApprovalState.Approved, CancellationToken.None);

        await Assert.ThrowsAsync<OpenAiApiInferenceException>(() =>
            inference.ExecuteApprovedAsync(approved, CancellationToken.None));

        Assert.Equal(1, traffic.PostCount);
        Assert.Equal(ApprovalState.Executed, await approvals.GetStateAsync(pending.ActionId));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            inference.ExecuteApprovedAsync(approved, CancellationToken.None));
        Assert.Equal(1, traffic.PostCount);
    }

    [Fact]
    public async Task CatalogEntryDisappearingBeforeApprovalExecutionPreventsDispatch()
    {
        var traffic = new Traffic();
        var (connection, _, _) = await CreateConnectedConnectionAsync(traffic);
        var approvals = new FakeApprovalService();
        var inference = new OpenAiApprovedInferenceService(connection, approvals);
        var pending = await inference.RequestApprovalAsync(
            "model-test", "", "prompt", 128, false,
            UsagePolicyMode.AskBeforePaid, CancellationToken.None);
        var approved = await approvals.DecideAsync(
            pending.ActionId, ApprovalState.Approved, CancellationToken.None);
        traffic.CatalogBody = """{"object":"list","data":[]}""";

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            inference.ExecuteApprovedAsync(approved, CancellationToken.None));

        Assert.Equal(0, traffic.PostCount);
        Assert.Equal(ApprovalState.Approved, await approvals.GetStateAsync(pending.ActionId));
    }

    private static async Task<(OpenAiApiConnectionService Connection, FakeAccountStore Accounts, FakeSecretStore Secrets)>
        CreateConnectedConnectionAsync(Traffic traffic)
    {
        var accounts = new FakeAccountStore();
        var secrets = new FakeSecretStore();
        var connection = new OpenAiApiConnectionService(
            accounts, secrets, () => new FakeHandler(traffic));
        await connection.ConnectAsync("test-openai-key", CancellationToken.None);
        return (connection, accounts, secrets);
    }

    private sealed class Traffic
    {
        public List<RequestSnapshot> Requests { get; } = [];
        public string CatalogBody { get; set; } = Catalog;
        public HttpStatusCode PostStatus { get; set; } = HttpStatusCode.OK;
        public int PostCount => Requests.Count(item => item.Method == HttpMethod.Post);
    }

    private sealed record RequestSnapshot(
        HttpMethod Method,
        Uri Uri,
        string? Authorization,
        string Body);

    private sealed class FakeHandler(Traffic traffic) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            traffic.Requests.Add(new RequestSnapshot(
                request.Method, request.RequestUri!,
                request.Headers.Authorization?.ToString(), body));

            if (request.Method == HttpMethod.Get)
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(traffic.CatalogBody)
                };
            if (request.Method == HttpMethod.Post)
                return new HttpResponseMessage(traffic.PostStatus)
                {
                    Content = new StringContent(traffic.PostStatus == HttpStatusCode.OK
                        ? Response
                        : """{"error":{"message":"not included in app diagnostics"}}""")
                };
            return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
        }
    }

    private sealed class FakeAccountStore : IProviderAccountStore
    {
        public List<ProviderAccount> Items { get; } = [];

        public Task<IReadOnlyList<ProviderAccount>> GetAllAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ProviderAccount>>(Items.ToArray());

        public Task<ProviderAccount?> GetAsync(Guid accountId, CancellationToken cancellationToken) =>
            Task.FromResult(Items.SingleOrDefault(item => item.AccountId == accountId));

        public Task SaveAsync(ProviderAccount account, CancellationToken cancellationToken)
        {
            Items.RemoveAll(item => item.AccountId == account.AccountId);
            Items.Add(account);
            return Task.CompletedTask;
        }

        public Task<bool> DeleteAsync(Guid accountId, CancellationToken cancellationToken) =>
            Task.FromResult(Items.RemoveAll(item => item.AccountId == accountId) > 0);
    }

    private sealed class FakeSecretStore : ISecretStore
    {
        private readonly Dictionary<string, string> _items = new(StringComparer.Ordinal);

        public Task<string> StoreAsync(string secret, CancellationToken cancellationToken)
        {
            var reference = Guid.NewGuid().ToString("N");
            _items.Add(reference, secret);
            return Task.FromResult(reference);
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

        public Task<ApprovalRecord> RequestApprovalAsync(
            ProposedAction action, CancellationToken cancellationToken)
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
            Task.FromResult<IReadOnlyList<ApprovalRecord>>(
                _records.Values.Where(item => item.State == ApprovalState.Pending).ToArray());

        public Task<bool> IsApprovedForExactActionAsync(
            Guid actionId, string actionHash, CancellationToken cancellationToken) =>
            Task.FromResult(_records.TryGetValue(actionId, out var item) &&
                item.State == ApprovalState.Approved && item.ActionHash == actionHash);

        public Task<bool> TryConsumeApprovedAsync(
            Guid actionId, string actionHash, CancellationToken cancellationToken)
        {
            if (!_records.TryGetValue(actionId, out var item) ||
                item.State != ApprovalState.Approved || item.ActionHash != actionHash ||
                item.ExpiresAt <= DateTimeOffset.UtcNow)
                return Task.FromResult(false);
            _records[actionId] = item with { State = ApprovalState.Executed };
            return Task.FromResult(true);
        }

        public Task<ApprovalRecord> DecideAsync(
            Guid actionId, ApprovalState decision, CancellationToken cancellationToken)
        {
            var item = _records[actionId];
            var updated = item with { State = decision, DecidedAt = DateTimeOffset.UtcNow };
            _records[actionId] = updated;
            return Task.FromResult(updated);
        }

        public Task<ApprovalState> GetStateAsync(Guid actionId) =>
            Task.FromResult(_records[actionId].State);
    }
}
