using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Audit;
using Kit = nashira_backend.Tests.Security.Integrations.EnforcementTestKit;

namespace nashira_backend.Tests.Security.Integrations;

/// <summary>
/// A fact that runs only against a real Postgres (NASHIRA_TEST_PG names it; the P1 Postgres runner
/// sets it). Skipped everywhere else, so the offline suite stays offline.
/// </summary>
public sealed class PostgresFactAttribute : FactAttribute
{
    public const string Variable = "NASHIRA_TEST_PG";

    public PostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
            Skip = $"needs a real Postgres ({Variable})";
    }
}

/// <summary>A fresh database for one test class, migrated to the latest migration, dropped afterwards.</summary>
public sealed class PostgresDatabase : IAsyncLifetime
{
    private string? _admin;
    public string ConnectionString { get; private set; } = string.Empty;
    public string Name { get; } = "t_" + Guid.NewGuid().ToString("N");

    public AppDbContext NewContext(params Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(ConnectionString).AddInterceptors(interceptors).Options);

    public async Task InitializeAsync()
    {
        _admin = Environment.GetEnvironmentVariable(PostgresFactAttribute.Variable);
        if (string.IsNullOrWhiteSpace(_admin)) return;
        await using (var conn = new NpgsqlConnection(_admin))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand($"CREATE DATABASE \"{Name}\"", conn);
            await cmd.ExecuteNonQueryAsync();
        }
        ConnectionString = new NpgsqlConnectionStringBuilder(_admin) { Database = Name, Pooling = false }.ConnectionString;
        await using var db = NewContext();
        await db.Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        if (string.IsNullOrWhiteSpace(_admin)) return;
        await using var conn = new NpgsqlConnection(_admin);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{Name}\" WITH (FORCE)", conn);
        await cmd.ExecuteNonQueryAsync();
    }
}

// The parts of the per-tool enforcement that only a real Postgres can show: every migration runs up
// (Phase23, Phase24 and Phase25 included) and the enforcement migrations down and up again; the atomic
// consume (one SQL UPDATE ... RETURNING) is one-shot under concurrency and re-checks every bound field,
// with no sentinel standing in for a missing one; the database clock decides expiry, including after a
// statement waited on a row lock; a decision is one conditional update committed with its audit row
// under the chain's lock; and the partial unique indexes (one active manifest, one live grant per
// principal, one shared grant) both hold and allow the supersede and re-grant that update one row and
// insert another in the same save.
public sealed class PostgresTests(PostgresDatabase pg) : IClassFixture<PostgresDatabase>
{
    private const string Phase23 = "20261206030000_Phase23_HybridP0";
    private const string Phase24 = "20261206203849_Phase24_HybridP1Enforcement";
    private const string Phase25 = "20261206230903_Phase25_HybridP1AdminBaseline";

    [PostgresFact]
    public async Task Every_migration_runs_and_the_p1_migrations_go_down_and_up_again()
    {
        await using var db = pg.NewContext();
        Assert.Equal(Phase25, (await db.Database.GetAppliedMigrationsAsync()).Last());
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());

        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Phase23);
        Assert.Equal(Phase23, (await db.Database.GetAppliedMigrationsAsync()).Last());
        await migrator.MigrateAsync(Phase24);
        Assert.Equal(Phase24, (await db.Database.GetAppliedMigrationsAsync()).Last());
        await migrator.MigrateAsync(Phase25);
        Assert.Equal(Phase25, (await db.Database.GetAppliedMigrationsAsync()).Last());

        // Existing rows (and any insert that does not say) are legacy: the column default in the database.
        await using var conn = new NpgsqlConnection(pg.ConnectionString);
        await conn.OpenAsync();
        foreach (var table in new[] { "mcp_servers", "integrations" })
        {
            await using var cmd = new NpgsqlCommand(
                "SELECT column_default FROM information_schema.columns WHERE table_name = @t AND column_name = 'Origin'", conn);
            cmd.Parameters.AddWithValue("t", table);
            Assert.StartsWith("'legacy'", (string?)await cmd.ExecuteScalarAsync());
        }
    }

    // ── the atomic consume ─────────────────────────────────────────────────

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static ApprovalBinding Binding(Guid user, Guid connection, string args = "a") => new(
        user, Guid.Parse("11111111-1111-1111-1111-111111111111"), null, null, ConnectionKind.Mcp, connection,
        "credential:x", "create_vm", new string('t', 64), new string(args[0], 64), ToolRiskTier.Write);

    private async Task<(Guid ApprovalId, ApprovalBinding Binding)> ApprovedAsync(DateTime expiresAt,
        Action<CallApproval>? shape = null, ApprovalBinding? binding = null)
    {
        var b = binding ?? Binding(Guid.NewGuid(), Guid.NewGuid());
        await using var db = pg.NewContext();
        var row = new CallApproval
        {
            ApprovalId = Guid.NewGuid(), RequesterUserId = b.RequesterUserId, ConversationId = b.ConversationId,
            RunId = b.RunId, StepSeq = b.StepSeq,
            ConnectionKind = b.ConnectionKind, ConnectionId = b.ConnectionId, CredentialBindingId = b.CredentialBindingId,
            ToolName = b.ToolName, ToolSha256 = b.ToolSha256, ArgsSha256 = b.ArgsSha256, Tier = b.Tier,
            CreatedAt = DateTime.UtcNow, ExpiresAt = expiresAt, Status = CallApprovalStatus.Approved, DecidedAt = DateTime.UtcNow,
            ApproverUserId = b.RequesterUserId,
        };
        shape?.Invoke(row);
        db.CallApprovals.Add(row);
        await db.SaveChangesAsync();
        return (row.ApprovalId, b);
    }

    private CallApprovalService Service(AppDbContext db, Guid user, DateTimeOffset? now = null) =>
        new(db, new Kit.User(user), Kit.Audit(db, new Kit.User(user)), new FixedClock(now ?? DateTimeOffset.UtcNow));

    [PostgresFact]
    public async Task SR15_two_concurrent_consumes_of_one_approval_give_exactly_one_success()
    {
        for (var round = 0; round < 10; round++)
        {
            var (id, b) = await ApprovedAsync(DateTime.UtcNow.AddMinutes(10));
            await using var db1 = pg.NewContext();
            await using var db2 = pg.NewContext();
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = Task.Run(async () => { await start.Task; return await Service(db1, b.RequesterUserId).ConsumeAsync(id, b, default); });
            var second = Task.Run(async () => { await start.Task; return await Service(db2, b.RequesterUserId).ConsumeAsync(id, b, default); });
            start.SetResult();
            var results = await Task.WhenAll(first, second);
            Assert.Equal(1, results.Count(r => r));
        }
    }

    [PostgresFact]
    public async Task The_sql_consume_rechecks_every_bound_field_the_expiry_and_one_shot()
    {
        var (id, b) = await ApprovedAsync(DateTime.UtcNow.AddMinutes(10));
        await using var db = pg.NewContext();
        var service = Service(db, b.RequesterUserId);

        Assert.False(await service.ConsumeAsync(id, b with { ArgsSha256 = new string('z', 64) }, default));
        Assert.False(await service.ConsumeAsync(id, b with { ConversationId = Guid.NewGuid() }, default));
        Assert.False(await service.ConsumeAsync(id, b with { ConversationId = null }, default));
        Assert.False(await service.ConsumeAsync(id, b with { CredentialBindingId = "credential:other" }, default));
        Assert.False(await service.ConsumeAsync(id, b with { CredentialBindingId = null }, default));
        Assert.False(await service.ConsumeAsync(id, b with { ToolSha256 = new string('u', 64) }, default));
        Assert.False(await service.ConsumeAsync(id, b with { Tier = ToolRiskTier.Read }, default));
        Assert.False(await service.ConsumeAsync(id, b with { RequesterUserId = Guid.NewGuid() }, default));
        Assert.False(await service.ConsumeAsync(id, b with { ToolName = "other" }, default));
        Assert.False(await service.ConsumeAsync(id, b with { RunId = Guid.NewGuid() }, default));
        Assert.False(await service.ConsumeAsync(id, b with { StepSeq = 1 }, default));

        Assert.True(await service.ConsumeAsync(id, b, default));
        Assert.False(await service.ConsumeAsync(id, b, default));

        var (expiredId, eb) = await ApprovedAsync(DateTime.UtcNow.AddMinutes(10));
        await using var later = pg.NewContext();
        Assert.False(await Service(later, eb.RequesterUserId, DateTimeOffset.UtcNow.AddMinutes(11)).ConsumeAsync(expiredId, eb, default));
    }

    [PostgresFact]
    public async Task The_sql_consume_needs_an_approver_and_for_a_destructive_call_the_typed_confirmation()
    {
        var (noApprover, b1) = await ApprovedAsync(DateTime.UtcNow.AddMinutes(10), r => r.ApproverUserId = null);
        await using (var db = pg.NewContext())
            Assert.False(await Service(db, b1.RequesterUserId).ConsumeAsync(noApprover, b1, default));

        var destructive = Binding(Guid.NewGuid(), Guid.NewGuid()) with { Tier = ToolRiskTier.Destructive };
        var (unconfirmed, _) = await ApprovedAsync(DateTime.UtcNow.AddMinutes(10), r => r.ConfirmTextSha256 = null, destructive);
        var (wrong, _) = await ApprovedAsync(DateTime.UtcNow.AddMinutes(10),
            r => r.ConfirmTextSha256 = CallApprovalService.Sha256("something else"), destructive);
        var (confirmed, _) = await ApprovedAsync(DateTime.UtcNow.AddMinutes(10),
            r => r.ConfirmTextSha256 = CallApprovalService.Sha256("create_vm"), destructive);
        await using var check = pg.NewContext();
        var service = Service(check, destructive.RequesterUserId);
        Assert.False(await service.ConsumeAsync(unconfirmed, destructive, default));
        Assert.False(await service.ConsumeAsync(wrong, destructive, default));
        Assert.True(await service.ConsumeAsync(confirmed, destructive, default));
    }

    // None stays none: no value a caller can send (all-zero id, -1, empty text) stands in for a missing one.
    [PostgresFact]
    public async Task The_sql_consume_never_matches_a_missing_binding_with_a_sentinel()
    {
        var b = Binding(Guid.NewGuid(), Guid.NewGuid()) with { ConversationId = null, RunId = null, StepSeq = null, CredentialBindingId = null };
        var (id, _) = await ApprovedAsync(DateTime.UtcNow.AddMinutes(10), binding: b);
        await using var db = pg.NewContext();
        var service = Service(db, b.RequesterUserId);

        Assert.False(await service.ConsumeAsync(id, b with { ConversationId = Guid.Empty }, default));
        Assert.False(await service.ConsumeAsync(id, b with { RunId = Guid.Empty }, default));
        Assert.False(await service.ConsumeAsync(id, b with { StepSeq = -1 }, default));
        Assert.False(await service.ConsumeAsync(id, b with { StepSeq = 0 }, default));
        Assert.False(await service.ConsumeAsync(id, b with { CredentialBindingId = "" }, default));
        Assert.True(await service.ConsumeAsync(id, b, default));
    }

    // The service's clock may run behind the database's (or the call may wait on a lock): the
    // database clock decides as well.
    [PostgresFact]
    public async Task The_sql_consume_refuses_an_approval_the_database_clock_has_expired()
    {
        var (id, b) = await ApprovedAsync(DateTime.UtcNow.AddSeconds(-30));
        await using var db = pg.NewContext();
        var behind = Service(db, b.RequesterUserId, DateTimeOffset.UtcNow.AddMinutes(-5));

        Assert.False(await behind.ConsumeAsync(id, b, default));
        await using var check = pg.NewContext();
        Assert.Null((await check.CallApprovals.AsNoTracking().SingleAsync(a => a.ApprovalId == id)).ConsumedAt);
    }

    // ── the atomic decision ────────────────────────────────────────────────

    private async Task<(Guid ApprovalId, Guid Requester)> PendingOnHubAsync(TimeSpan? expiresIn = null)
    {
        var requester = Guid.NewGuid();
        await using var db = pg.NewContext();
        var server = new McpServer
        {
            McpServerId = Guid.NewGuid(), Name = "pg-" + Guid.NewGuid().ToString("N")[..8], Url = "https://mcp.example/mcp",
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = requester, Visibility = ConnectionVisibility.Shared,
        };
        db.McpServers.Add(server);
        var b = Binding(requester, server.McpServerId);
        var row = new CallApproval
        {
            ApprovalId = Guid.NewGuid(), RequesterUserId = requester, ConversationId = b.ConversationId,
            ConnectionKind = b.ConnectionKind, ConnectionId = b.ConnectionId, CredentialBindingId = b.CredentialBindingId,
            ToolName = b.ToolName, ToolSha256 = b.ToolSha256, ArgsSha256 = b.ArgsSha256, Tier = b.Tier,
            CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow + (expiresIn ?? TimeSpan.FromMinutes(10)), Status = CallApprovalStatus.Pending,
        };
        db.CallApprovals.Add(row);
        await db.SaveChangesAsync();
        return (row.ApprovalId, requester);
    }

    [PostgresFact]
    public async Task An_approve_and_a_deny_racing_on_one_approval_give_exactly_one_decision()
    {
        for (var round = 0; round < 10; round++)
        {
            var (id, requester) = await PendingOnHubAsync();
            await using var db1 = pg.NewContext();
            await using var db2 = pg.NewContext();
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<string?> Decide(AppDbContext db, bool approve)
            {
                await start.Task;
                try
                {
                    return (await Service(db, requester).DecideAsync(id, approve, null, default)).Status;
                }
                catch (nashira_backend.Exceptions.ValidationException ex) when (ex.Code == CallApprovalService.NotPendingCode)
                {
                    return null;
                }
            }
            var approving = Task.Run(() => Decide(db1, true));
            var denying = Task.Run(() => Decide(db2, false));
            start.SetResult();
            var results = await Task.WhenAll(approving, denying);

            var winner = Assert.Single(results, r => r is not null);
            await using var check = pg.NewContext();
            var row = await check.CallApprovals.AsNoTracking().SingleAsync(a => a.ApprovalId == id);
            Assert.Equal(winner, row.Status);
            var decisions = await check.AuditEvents.AsNoTracking()
                .Where(e => e.EntityType == HybridAuditEvents.Approval.EntityType && e.EntityId == id
                            && (e.Action == HybridAuditEvents.Approval.Approved || e.Action == HybridAuditEvents.Approval.Denied))
                .ToListAsync();
            Assert.Equal(winner, Assert.Single(decisions).Action);
        }
    }

    [PostgresFact]
    public async Task A_decision_whose_audit_fails_leaves_the_approval_pending()
    {
        var (id, requester) = await PendingOnHubAsync();
        await using var db = pg.NewContext();
        var service = new CallApprovalService(db, new Kit.User(requester), new Kit.FailingAudit(), TimeProvider.System);

        await Assert.ThrowsAnyAsync<Exception>(() => service.DecideAsync(id, true, null, default));

        await using var check = pg.NewContext();
        var row = await check.CallApprovals.AsNoTracking().SingleAsync(a => a.ApprovalId == id);
        Assert.Equal(CallApprovalStatus.Pending, row.Status);
        Assert.Null(row.ApproverUserId);
    }

    // A decision and other required audit writes at the same moment: the chain's lock is held until the
    // decision commits, so no writer takes a sequence number another uncommitted one already holds.
    [PostgresFact]
    public async Task A_decision_racing_other_audit_writes_commits_with_an_intact_chain()
    {
        for (var round = 0; round < 10; round++)
        {
            var (id, requester) = await PendingOnHubAsync();
            await using var db1 = pg.NewContext();
            await using var db2 = pg.NewContext();
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var deciding = Task.Run(async () => { await start.Task; return await Service(db1, requester).DecideAsync(id, true, null, default); });
            var writing = Task.Run(async () =>
            {
                await start.Task;
                var other = new Kit.User(Guid.NewGuid());
                for (var i = 0; i < 5; i++)
                    await Kit.Audit(db2, other).LogRequiredAsync("probe", Guid.NewGuid(), "written", new { i });
            });
            start.SetResult();
            await Task.WhenAll(deciding, writing);

            Assert.Equal(CallApprovalStatus.Approved, (await deciding).Status);
        }
        await using var check = pg.NewContext();
        var sequences = await check.AuditEvents.AsNoTracking().OrderBy(e => e.Sequence).Select(e => e.Sequence).ToListAsync();
        Assert.Equal(Enumerable.Range(1, sequences.Count).Select(i => (long)i), sequences);
    }

    // Holds a decision's commit, after its audit row is saved, until another writer has started its own
    // write; then gives that writer a bounded moment to read the chain's last sequence. Holding the chain's
    // lock through the commit, it cannot: the commit goes first and the writer reads after it. Without
    // that, it reads the stale sequence before the commit, and its own append fails.
    private sealed class HeldCommit : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
    {
        public TaskCompletionSource AuditSaved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource OtherWriterStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource OtherWriterReadSequence { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool ObservedWaiting { get; private set; }
        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult> TransactionCommittingAsync(
            System.Data.Common.DbTransaction transaction, Microsoft.EntityFrameworkCore.Diagnostics.TransactionEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult result, CancellationToken cancellationToken = default)
        {
            AuditSaved.TrySetResult();
            await OtherWriterStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            // Released only once the other writer is observed waiting for the chain's lock, or has read the
            // chain's last sequence (which it can only do when the lock is not held through this commit).
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (AuditLogger.WaitingForChain == 0 && !OtherWriterReadSequence.Task.IsCompleted)
            {
                if (DateTime.UtcNow > deadline) throw new TimeoutException("the other writer neither waited for the lock nor read the sequence");
                await Task.Delay(5, cancellationToken);
            }
            ObservedWaiting = AuditLogger.WaitingForChain > 0;
            return result;
        }
    }

    // Deterministic: while the decision's audit row is written but not committed, another required audit
    // write starts. Holding the chain's lock through the commit makes it wait and append after; releasing
    // the lock first would let it take the same sequence number and fail.
    [PostgresFact]
    public async Task Another_audit_write_during_a_decisions_commit_waits_and_appends_after_it()
    {
        var (id, requester) = await PendingOnHubAsync();
        var held = new HeldCommit();
        await using var db1 = pg.NewContext(held);
        await using var db2 = pg.NewContext();

        var deciding = Task.Run(() => Service(db1, requester).DecideAsync(id, true, null, default));
        await held.AuditSaved.Task;
        // The other writer starts while the decision is still uncommitted; the decision commits only then.
        AuditLogger.BeforeChainLock = () => held.OtherWriterStarted.TrySetResult();
        AuditLogger.ChainSequenceRead = () => held.OtherWriterReadSequence.TrySetResult();
        try
        {
            await Kit.Audit(db2, new Kit.User(Guid.NewGuid())).LogRequiredAsync("probe", Guid.NewGuid(), "written", new { during = true });
        }
        finally
        {
            AuditLogger.BeforeChainLock = null;
            AuditLogger.ChainSequenceRead = null;
        }
        Assert.True(held.OtherWriterStarted.Task.IsCompleted);
        Assert.True(held.ObservedWaiting);
        Assert.Equal(CallApprovalStatus.Approved, (await deciding).Status);

        await using var check = pg.NewContext();
        var sequences = await check.AuditEvents.AsNoTracking().OrderBy(e => e.Sequence).Select(e => e.Sequence).ToListAsync();
        Assert.Equal(Enumerable.Range(1, sequences.Count).Select(i => (long)i), sequences);
        var decision = await check.AuditEvents.AsNoTracking().SingleAsync(e => e.EntityId == id && e.Action == HybridAuditEvents.Approval.Approved);
        var probe = await check.AuditEvents.AsNoTracking().SingleAsync(e => e.EntityType == "probe" && e.AfterJson!.Contains("during"));
        Assert.True(probe.Sequence > decision.Sequence);
    }

    // A row lock held elsewhere makes the statement wait past the expiry; the database clock decides.
    private async Task<NpgsqlTransaction> LockAsync(NpgsqlConnection connection, Guid approvalId)
    {
        await connection.OpenAsync();
        var tx = await connection.BeginTransactionAsync();
        await using var cmd = new NpgsqlCommand("SELECT 1 FROM call_approvals WHERE \"ApprovalId\" = @id FOR UPDATE", connection, tx);
        cmd.Parameters.AddWithValue("id", approvalId);
        await cmd.ExecuteScalarAsync();
        return tx;
    }

    [PostgresFact]
    public async Task A_decision_held_up_past_the_expiry_by_the_database_leaves_the_approval_expired()
    {
        var (id, requester) = await PendingOnHubAsync(TimeSpan.FromSeconds(2));
        await using var locker = new NpgsqlConnection(pg.ConnectionString);
        var tx = await LockAsync(locker, id);
        await using var db = pg.NewContext();
        var deciding = Task.Run(() => Service(db, requester).DecideAsync(id, true, null, default));

        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.False(deciding.IsCompleted);
        await tx.RollbackAsync();

        var refused = await Assert.ThrowsAsync<nashira_backend.Exceptions.ValidationException>(() => deciding);
        Assert.Equal(CallApprovalService.ExpiredCode, refused.Code);
        await using var check = pg.NewContext();
        var row = await check.CallApprovals.AsNoTracking().SingleAsync(a => a.ApprovalId == id);
        Assert.Equal(CallApprovalStatus.Expired, row.Status);
        Assert.Null(row.ApproverUserId);
    }

    [PostgresFact]
    public async Task A_consume_held_up_past_the_expiry_by_the_database_authorizes_nothing()
    {
        var (id, b) = await ApprovedAsync(DateTime.UtcNow.AddSeconds(2));
        await using var locker = new NpgsqlConnection(pg.ConnectionString);
        var tx = await LockAsync(locker, id);
        await using var db = pg.NewContext();
        var consuming = Task.Run(() => Service(db, b.RequesterUserId).ConsumeAsync(id, b, default));

        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.False(consuming.IsCompleted);
        await tx.RollbackAsync();

        Assert.False(await consuming);
        await using var check = pg.NewContext();
        Assert.Null((await check.CallApprovals.AsNoTracking().SingleAsync(a => a.ApprovalId == id)).ConsumedAt);
    }

    private sealed class FailingAuditInsert : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            eventData.Context!.ChangeTracker.Entries<AuditEvent>().Any(e => e.State == EntityState.Added)
                ? throw new InvalidOperationException("audit store unavailable")
                : base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    private sealed class CancelledAuditInsert : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            eventData.Context!.ChangeTracker.Entries<AuditEvent>().Any(e => e.State == EntityState.Added)
                ? throw new OperationCanceledException("cancelled while recording")
                : base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    [PostgresFact]
    public async Task A_decision_cancelled_while_recorded_stays_pending_and_frees_the_chain()
    {
        var (id, requester) = await PendingOnHubAsync();
        await using (var db = pg.NewContext(new CancelledAuditInsert()))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service(db, requester).DecideAsync(id, true, null, default));

        await using var check = pg.NewContext();
        var row = await check.CallApprovals.AsNoTracking().SingleAsync(a => a.ApprovalId == id);
        Assert.Equal(CallApprovalStatus.Pending, row.Status);
        Assert.Null(row.ApproverUserId);
        var next = Kit.Audit(check, new Kit.User(Guid.NewGuid())).LogRequiredAsync("probe", Guid.NewGuid(), "after_cancel", new { });
        Assert.Same(next, await Task.WhenAny(next, Task.Delay(TimeSpan.FromSeconds(5))));
        await next;
    }

    [PostgresFact]
    public async Task A_decision_whose_audit_row_fails_to_save_leaves_the_approval_pending()
    {
        var (id, requester) = await PendingOnHubAsync();
        await using var db = pg.NewContext(new FailingAuditInsert());

        await Assert.ThrowsAsync<InvalidOperationException>(() => Service(db, requester).DecideAsync(id, true, null, default));

        await using var check = pg.NewContext();
        var row = await check.CallApprovals.AsNoTracking().SingleAsync(a => a.ApprovalId == id);
        Assert.Equal(CallApprovalStatus.Pending, row.Status);
        Assert.Null(row.ApproverUserId);
        Assert.Null(row.DecidedAt);
    }

    // ── partial unique indexes ─────────────────────────────────────────────

    [PostgresFact]
    public async Task Superseding_a_manifest_and_re_granting_after_a_change_work_against_the_unique_indexes()
    {
        await using var db = pg.NewContext();
        var owner = Kit.NewUser();
        var server = new McpServer
        {
            McpServerId = Guid.NewGuid(), Name = "pg-" + Guid.NewGuid().ToString("N")[..8], Url = "https://mcp.example/mcp",
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = owner.UserId, Visibility = ConnectionVisibility.Shared,
        };
        db.McpServers.Add(server);
        await db.SaveChangesAsync();

        await Kit.PinAsync(db, ConnectionKind.Mcp, server.McpServerId, ("create_vm", null, ToolRiskTier.Write));
        var grants = new ToolGrantService(db, owner, Kit.Audit(db, owner));
        await grants.SetGrantAsync(server.McpServerId, "create_vm", owner.UserId, true, default);

        await Kit.PinAsync(db, ConnectionKind.Mcp, server.McpServerId, ("create_vm", "now different", ToolRiskTier.Write));
        await grants.SetGrantAsync(server.McpServerId, "create_vm", owner.UserId, true, default);

        await using var check = pg.NewContext();
        var manifests = await check.ToolManifests.AsNoTracking().Where(m => m.ConnectionId == server.McpServerId).ToListAsync();
        Assert.Equal(2, manifests.Count);
        Assert.Single(manifests, m => m.Status == ToolManifestStatus.Active);
        var rows = await check.ToolGrants.AsNoTracking().Where(g => g.ConnectionId == server.McpServerId).ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.Single(rows, g => g.RevokedAt == null);
    }

    [PostgresFact]
    public async Task The_database_refuses_a_second_active_manifest_or_a_second_live_grant()
    {
        var connection = Guid.NewGuid();
        await using (var db = pg.NewContext())
        {
            db.ToolManifests.Add(new ToolManifest { ToolManifestId = Guid.NewGuid(), ConnectionKind = ConnectionKind.Mcp, ConnectionId = connection, VersionSeq = 1, ManifestSha256 = "a" });
            await db.SaveChangesAsync();
            db.ToolManifests.Add(new ToolManifest { ToolManifestId = Guid.NewGuid(), ConnectionKind = ConnectionKind.Mcp, ConnectionId = connection, VersionSeq = 2, ManifestSha256 = "b" });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }

        var user = Guid.NewGuid();
        ToolGrant Grant(Guid? principal) => new()
        {
            ToolGrantId = Guid.NewGuid(), ConnectionKind = ConnectionKind.Mcp, ConnectionId = connection, ToolName = "t",
            PrincipalUserId = principal, GrantedBy = user, GrantedToolSha256 = "h",
        };
        await using (var db = pg.NewContext())
        {
            db.ToolGrants.Add(Grant(user));
            db.ToolGrants.Add(Grant(null));
            await db.SaveChangesAsync();
        }
        await using (var db = pg.NewContext())
        {
            db.ToolGrants.Add(Grant(user));
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }
        await using (var db = pg.NewContext())
        {
            db.ToolGrants.Add(Grant(null));
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }
    }
}
