using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Approvals;
using AIOrchestrator.Core.Audit;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Core.Execution;
using AIOrchestrator.Infrastructure.Approvals;
using AIOrchestrator.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AIOrchestrator.Core.Tests.Persistence;

public sealed class SqlitePersistenceTests
{
    [Fact]
    public async Task MigrationCreatesVersionedSchemaAndRejectsFutureVersion()
    {
        var path = NewDatabasePath();
        try
        {
            var database = new SqliteOrchestratorDatabase(path);
            await database.InitializeAsync(CancellationToken.None);
            await using (var connection = await database.OpenConnectionAsync(CancellationToken.None))
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "PRAGMA user_version;";
                Assert.Equal((long)SqliteOrchestratorDatabase.CurrentSchemaVersion,
                    (long)(await command.ExecuteScalarAsync())!);
            }

            var futurePath = NewDatabasePath();
            Directory.CreateDirectory(Path.GetDirectoryName(futurePath)!);
            try
            {
                await using var future = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = futurePath }.ToString());
                await future.OpenAsync();
                await using var command = future.CreateCommand();
                command.CommandText = "PRAGMA user_version = 999;";
                await command.ExecuteNonQueryAsync();
                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    new SqliteOrchestratorDatabase(futurePath).InitializeAsync(CancellationToken.None));
            }
            finally { DeleteDatabase(futurePath); }
        }
        finally { DeleteDatabase(path); }
    }

    [Fact]
    public async Task WaitQueueListsRecentItemsAndPersistsUserCancellation()
    {
        var path = NewDatabasePath();
        try
        {
            var database = new SqliteOrchestratorDatabase(path);
            var store = new SqliteWaitingTaskStore(database);
            var request = new WaitScheduleRequest(
                Guid.NewGuid(), WaitReason.ProviderRateLimit, "ollama-local:daemon",
                DateTimeOffset.UtcNow.AddMinutes(2), DateTimeOffset.UtcNow.AddMinutes(2),
                20, Guid.NewGuid().ToString("N"), "user_accepted_llm_wait");

            await store.ScheduleAsync(request, CancellationToken.None);
            var recent = await store.GetRecentAsync(10, CancellationToken.None);

            var item = Assert.Single(recent);
            Assert.Equal(request.TaskId, item.TaskId);
            Assert.Equal(WaitState.Waiting, item.State);
            Assert.Equal(request.ExpectedAvailableAt, item.ExpectedAvailableAt);
            await store.CancelAsync(item.WaitId, CancellationToken.None);

            var restarted = new SqliteWaitingTaskStore(new SqliteOrchestratorDatabase(path));
            var persisted = Assert.Single(await restarted.GetRecentAsync(10, CancellationToken.None));
            Assert.Equal(WaitState.Cancelled, persisted.State);
        }
        finally { DeleteDatabase(path); }
    }

    [Fact]
    public async Task OpenRouterWaitCanOnlyBeRequeuedAfterExplicitConsentRecovery()
    {
        var path = NewDatabasePath();
        try
        {
            var database = new SqliteOrchestratorDatabase(path);
            var store = new SqliteWaitingTaskStore(database);
            await store.ScheduleAsync(new WaitScheduleRequest(
                Guid.NewGuid(),
                WaitReason.ProviderRateLimit,
                "openrouter-free:" + Guid.NewGuid().ToString("N") + ":" + new string('A', 64) + ":" + new string('B', 64),
                DateTimeOffset.UtcNow.AddMinutes(1),
                DateTimeOffset.UtcNow.AddMinutes(1),
                20,
                Guid.NewGuid().ToString("N"),
                "user_accepted_openrouter_retry"), CancellationToken.None);

            var item = Assert.Single(await store.GetRecentAsync(10, CancellationToken.None));
            await store.FailAsync(item.WaitId, "openrouter_session_consent_required", needsAttention: true, CancellationToken.None);

            Assert.False(await store.TryRequeueAfterUserActionAsync(
                item.WaitId, "resume_outcome_indeterminate", DateTimeOffset.UtcNow, CancellationToken.None));

            Assert.True(await store.TryRequeueAfterUserActionAsync(
                item.WaitId, "openrouter_session_consent_required", DateTimeOffset.UtcNow, CancellationToken.None));

            var requeued = Assert.Single(await store.GetRecentAsync(10, CancellationToken.None));
            Assert.Equal(WaitState.Waiting, requeued.State);
            Assert.Equal(0, requeued.AttemptCount);
            Assert.Null(requeued.DiagnosticCode);
            Assert.Null(requeued.LeaseExpiresAt);
        }
        finally { DeleteDatabase(path); }
    }

    [Fact]
    public async Task OpenRouterConsentRequeueRejectsLocalWaitsAndIndeterminateResumeFailures()
    {
        var path = NewDatabasePath();
        try
        {
            var store = new SqliteWaitingTaskStore(new SqliteOrchestratorDatabase(path));
            await store.ScheduleAsync(new WaitScheduleRequest(
                Guid.NewGuid(), WaitReason.ProviderRateLimit, "ollama-local:model:qwen",
                null, DateTimeOffset.UtcNow.AddMinutes(1), 20,
                Guid.NewGuid().ToString("N"), "local-wait"), CancellationToken.None);
            await store.ScheduleAsync(new WaitScheduleRequest(
                Guid.NewGuid(), WaitReason.ProviderRateLimit,
                "openrouter-free:" + Guid.NewGuid().ToString("N") + ":" + new string('A', 64) + ":" + new string('B', 64),
                null, DateTimeOffset.UtcNow.AddMinutes(1), 20,
                Guid.NewGuid().ToString("N"), "cloud-wait"), CancellationToken.None);

            var waits = await store.GetRecentAsync(10, CancellationToken.None);
            var local = Assert.Single(waits.Where(item => item.DependencyId.StartsWith("ollama-local:", StringComparison.Ordinal)));
            var cloud = Assert.Single(waits.Where(item => item.DependencyId.StartsWith("openrouter-free:", StringComparison.Ordinal)));
            await store.FailAsync(local.WaitId, "openrouter_session_consent_required", needsAttention: true, CancellationToken.None);
            await store.FailAsync(cloud.WaitId, "resume_outcome_indeterminate", needsAttention: true, CancellationToken.None);

            Assert.False(await store.TryRequeueAfterUserActionAsync(
                local.WaitId, "openrouter_session_consent_required", DateTimeOffset.UtcNow, CancellationToken.None));
            Assert.False(await store.TryRequeueAfterUserActionAsync(
                cloud.WaitId, "openrouter_session_consent_required", DateTimeOffset.UtcNow, CancellationToken.None));
            Assert.All(await store.GetRecentAsync(10, CancellationToken.None),
                item => Assert.Equal(WaitState.NeedsAttention, item.State));
        }
        finally { DeleteDatabase(path); }
    }

    [Fact]
    public async Task ProviderAccountsRoundTripWithoutStoringCredentials()
    {
        var path = NewDatabasePath();
        try
        {
            var database = new SqliteOrchestratorDatabase(path);
            var store = new SqliteProviderAccountStore(database);
            var account = CreateAccount();
            await store.SaveAsync(account, CancellationToken.None);

            var reopened = new SqliteProviderAccountStore(new SqliteOrchestratorDatabase(path));
            Assert.Equal(account, await reopened.GetAsync(account.AccountId, CancellationToken.None));
            Assert.Single(await reopened.GetAllAsync(CancellationToken.None));
            Assert.True(await reopened.DeleteAsync(account.AccountId, CancellationToken.None));
            Assert.Empty(await reopened.GetAllAsync(CancellationToken.None));

        }
        finally { DeleteDatabase(path); }
    }

    [Fact]
    public async Task ProviderAccountStoreRejectsRawCredentialLookingReference()
    {
        var path = NewDatabasePath();
        try
        {
            var account = CreateAccount() with { SecretReferenceId = "sk-" + new string('a', 48) };
            var store = new SqliteProviderAccountStore(new SqliteOrchestratorDatabase(path));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.SaveAsync(account, CancellationToken.None));
        }
        finally { DeleteDatabase(path); }
    }

    [Fact]
    public async Task ApprovalDecisionsAreDurableExactActionBoundAndAudited()
    {
        var path = NewDatabasePath();
        try
        {
            var database = new SqliteOrchestratorDatabase(path);
            var approvals = new SqliteApprovalService(database);
            var action = CreateAction();
            await approvals.RequestApprovalAsync(action, CancellationToken.None);
            await approvals.DecideAsync(action.Id, ApprovalState.Approved, CancellationToken.None);

            var restarted = new SqliteApprovalService(new SqliteOrchestratorDatabase(path));
            Assert.True(await restarted.IsApprovedForExactActionAsync(action.Id, action.ActionHash, CancellationToken.None));
            Assert.False(await restarted.IsApprovedForExactActionAsync(action.Id, new string('0', 64), CancellationToken.None));
            Assert.Empty(await restarted.GetPendingAsync(CancellationToken.None));
            Assert.True(await restarted.TryConsumeApprovedAsync(action.Id, action.ActionHash, CancellationToken.None));
            Assert.False(await restarted.TryConsumeApprovedAsync(action.Id, action.ActionHash, CancellationToken.None));
            Assert.False(await restarted.IsApprovedForExactActionAsync(action.Id, action.ActionHash, CancellationToken.None));

            var audit = new SqliteAuditEventStore(database);
            var events = await audit.QueryAsync(new AuditEventQuery(EventType: "Approval%", Limit: 10), CancellationToken.None);
            Assert.Equal(3, events.Count);
            Assert.Contains(events, item => item.EventType == "ApprovalRequested");
            Assert.Contains(events, item => item.EventType == "ApprovalApproved");
            Assert.Contains(events, item => item.EventType == "ApprovalExecuted");
        }
        finally { DeleteDatabase(path); }
    }

    [Fact]
    public async Task ApprovedWorkspaceEditsCanBeQueriedUntilOneUseConsumption()
    {
        var path = NewDatabasePath();
        try
        {
            var database = new SqliteOrchestratorDatabase(path);
            var approvals = new SqliteApprovalService(database);
            var inbox = new AIOrchestrator.Application.Approvals.ApprovalInboxService(approvals);
            var expires = DateTimeOffset.UtcNow.AddMinutes(10);
            const string target = "github:12345/octo/example;worktree=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa;commit=0123456789abcdef0123456789abcdef01234567;checkpoint=bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
            const string summary = "Workspace edit proposal: Add a file.";
            const ProposedActionKind kind = ProposedActionKind.ModifyWorkspaceFiles;
            var action = new ProposedAction(
                Guid.NewGuid(), kind, target, summary,
                ActionFingerprint.Create(kind, target, summary, expires), expires);
            await approvals.RequestApprovalAsync(action, CancellationToken.None);
            await inbox.ApproveAsync(action.Id, CancellationToken.None);

            var approved = Assert.Single(await inbox.GetApprovedWorkspaceEditsAsync(CancellationToken.None));
            Assert.Equal(action.Id, approved.ActionId);
            Assert.Equal(ApprovalState.Approved, approved.State);

            Assert.True(await approvals.TryConsumeApprovedAsync(
                action.Id, action.ActionHash, CancellationToken.None));
            Assert.Empty(await inbox.GetApprovedWorkspaceEditsAsync(CancellationToken.None));
            var terminal = Assert.Single(await inbox.GetTerminalWorkspaceEditsAsync(CancellationToken.None));
            Assert.Equal(ApprovalState.Executed, terminal.State);
        }
        finally { DeleteDatabase(path); }
    }

    [Fact]
    public async Task ExpiredApprovedWorkspaceEditMovesToTerminalQuery()
    {
        var path = NewDatabasePath();
        try
        {
            var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 3, 8, 0, 0, TimeSpan.Zero));
            var database = new SqliteOrchestratorDatabase(path);
            var approvals = new SqliteApprovalService(database, clock);
            var inbox = new AIOrchestrator.Application.Approvals.ApprovalInboxService(approvals);
            var expires = clock.GetUtcNow().AddMinutes(1);
            const string target = "github:12345/octo/example;worktree=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa;commit=0123456789abcdef0123456789abcdef01234567;checkpoint=bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
            const string summary = "Workspace edit proposal: Add a file.";
            const ProposedActionKind kind = ProposedActionKind.ModifyWorkspaceFiles;
            var action = new ProposedAction(
                Guid.NewGuid(), kind, target, summary,
                ActionFingerprint.Create(kind, target, summary, expires), expires);
            await approvals.RequestApprovalAsync(action, CancellationToken.None);
            await inbox.ApproveAsync(action.Id, CancellationToken.None);
            clock.Advance(TimeSpan.FromMinutes(2));

            Assert.Empty(await inbox.GetApprovedWorkspaceEditsAsync(CancellationToken.None));
            var expired = Assert.Single(await inbox.GetTerminalWorkspaceEditsAsync(CancellationToken.None));
            Assert.Equal(ApprovalState.Expired, expired.State);
        }
        finally { DeleteDatabase(path); }
    }

    [Fact]
    public async Task AuditEventsAreAppendOnlyAtDatabaseLevel()
    {
        var path = NewDatabasePath();
        try
        {
            var database = new SqliteOrchestratorDatabase(path);
            await new SqliteProviderAccountStore(database).SaveAsync(CreateAccount(), CancellationToken.None);
            await using var connection = await database.OpenConnectionAsync(CancellationToken.None);
            await using var update = connection.CreateCommand();
            update.CommandText = "UPDATE audit_events SET summary = 'tampered';";
            await Assert.ThrowsAsync<SqliteException>(() => update.ExecuteNonQueryAsync());

            await using var delete = connection.CreateCommand();
            delete.CommandText = "DELETE FROM audit_events;";
            await Assert.ThrowsAsync<SqliteException>(() => delete.ExecuteNonQueryAsync());
        }
        finally { DeleteDatabase(path); }
    }

    [Fact]
    public async Task LegacyJsonStoresImportIdempotentlyAndPreserveApprovalTimestamps()
    {
        var root = Path.Combine(Path.GetTempPath(), "AIOrchestratorTests", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(root, "orchestrator.db");
        try
        {
            Directory.CreateDirectory(root);
            var account = CreateAccount();
            await new JsonProviderAccountStore(Path.Combine(root, "provider-accounts.json"))
                .SaveAsync(account, CancellationToken.None);

            var action = CreateAction();
            var legacyApprovals = new JsonApprovalService(Path.Combine(root, "approvals.json"));
            await legacyApprovals.RequestApprovalAsync(action, CancellationToken.None);
            var decided = await legacyApprovals.DecideAsync(action.Id, ApprovalState.Approved, CancellationToken.None);

            var database = new SqliteOrchestratorDatabase(path);
            var accounts = new SqliteProviderAccountStore(database);
            var approvals = new SqliteApprovalService(database);
            var importer = new SqliteLegacyDataImporter(database, accounts, approvals);
            await importer.ImportIfPresentAsync(root, CancellationToken.None);
            await importer.ImportIfPresentAsync(root, CancellationToken.None);

            Assert.Equal(account, await accounts.GetAsync(account.AccountId, CancellationToken.None));
            Assert.Empty(await approvals.GetPendingAsync(CancellationToken.None)); // The imported decision is already approved.
            Assert.True(await approvals.IsApprovedForExactActionAsync(action.Id, action.ActionHash, CancellationToken.None));

            var events = await new SqliteAuditEventStore(database)
                .QueryAsync(new AuditEventQuery(SearchText: action.Id.ToString(), Limit: 20), CancellationToken.None);
            Assert.Equal(2, events.Count);
            Assert.Contains(events, item => item.EventType == "ApprovalRequested" && item.OccurredAt == decided.RequestedAt);
            Assert.Contains(events, item => item.EventType == "ApprovalApproved" && item.OccurredAt == decided.DecidedAt);

            Assert.True(await accounts.DeleteAsync(account.AccountId, CancellationToken.None));
            await importer.ImportIfPresentAsync(root, CancellationToken.None);
            Assert.Null(await accounts.GetAsync(account.AccountId, CancellationToken.None));
            var accountEvents = await new SqliteAuditEventStore(database)
                .QueryAsync(new AuditEventQuery(SearchText: account.AccountId.ToString(), Limit: 20), CancellationToken.None);
            Assert.Equal(2, accountEvents.Count); // One import and one deletion; no resurrection or duplicate import event.
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static ProviderAccount CreateAccount() => new(
        Guid.NewGuid(), "test-provider", "Personal", ProviderAuthKind.ApiKey,
        ProviderConnectionState.Connected, EntitlementState.Free, BillingState.FreeAllowance,
        "vault-ref-opaque-123", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);

    private static ProposedAction CreateAction()
    {
        var expires = DateTimeOffset.UtcNow.AddMinutes(10);
        const string target = "provider/model";
        const string summary = "Run one model completion";
        const ProposedActionKind kind = ProposedActionKind.PaidProviderCall;
        return new ProposedAction(Guid.NewGuid(), kind, target, summary,
            ActionFingerprint.Create(kind, target, summary, expires), expires);
    }

    private static string NewDatabasePath() =>
        Path.Combine(Path.GetTempPath(), "AIOrchestratorTests", Guid.NewGuid().ToString("N"), "orchestrator.db");

    private static void DeleteDatabase(string path)
    {
        SqliteConnection.ClearAllPools();
        var directory = Path.GetDirectoryName(path)!;
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }
    private sealed class TestTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan amount) => _now = _now.Add(amount);
    }

}
