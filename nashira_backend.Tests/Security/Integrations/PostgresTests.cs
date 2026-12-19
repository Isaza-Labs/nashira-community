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
    private const string Phase26 = "20261209090000_Phase26_HybridP1ConnectionUniqueness";

    [PostgresFact]
    public async Task Every_migration_runs_and_the_p1_migrations_go_down_and_up_again()
    {
        await using var db = pg.NewContext();
        Assert.Equal(Phase26, (await db.Database.GetAppliedMigrationsAsync()).Last());
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());

        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Phase23);
        Assert.Equal(Phase23, (await db.Database.GetAppliedMigrationsAsync()).Last());
        await migrator.MigrateAsync(Phase24);
        Assert.Equal(Phase24, (await db.Database.GetAppliedMigrationsAsync()).Last());
        await migrator.MigrateAsync(Phase25);
        Assert.Equal(Phase25, (await db.Database.GetAppliedMigrationsAsync()).Last());
        await migrator.MigrateAsync(Phase26);
        Assert.Equal(Phase26, (await db.Database.GetAppliedMigrationsAsync()).Last());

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

    // Holds a decision's commit, after its audit row is saved, until the test's other writer has started its
    // own write; then until that writer is waiting for the chain's lock, or has read the chain's last sequence.
    // Holding the chain's lock through the commit, it cannot read it: the commit goes first and the writer reads
    // after it. Without that, it reads the stale sequence before the commit, and its own append fails. Only the
    // test's own writer counts (the audit hooks say which context is writing): any other audit write in the
    // process, here a decoy writer, is ignored. Release lets the commit go whatever happened (the test's cleanup).
    private sealed class HeldCommit : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
    {
        public TaskCompletionSource AuditSaved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<AppDbContext> OtherWriterStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<AppDbContext> OtherWriterWaiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<AppDbContext> OtherWriterReadSequence { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool ObservedWaiting { get; private set; }
        public void Release() => _released.TrySetResult();
        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult> TransactionCommittingAsync(
            System.Data.Common.DbTransaction transaction, Microsoft.EntityFrameworkCore.Diagnostics.TransactionEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult result, CancellationToken cancellationToken = default)
        {
            AuditSaved.TrySetResult();
            await Task.WhenAny(OtherWriterStarted.Task, _released.Task).WaitAsync(cancellationToken);
            // Released only once the writer is observed waiting for the chain's lock, or has read the chain's last
            // sequence (which it can only do when the lock is not held through this commit), or by the cleanup.
            await Task.WhenAny(OtherWriterWaiting.Task, OtherWriterReadSequence.Task, _released.Task).WaitAsync(cancellationToken);
            ObservedWaiting = OtherWriterWaiting.Task.IsCompleted;
            return result;
        }
    }

    // Deterministic: while the decision's audit row is written but not committed, another required audit
    // write starts. Holding the chain's lock through the commit makes it wait and append after; releasing
    // the lock first would let it take the same sequence number and fail. Every task is started inside one
    // cleanup scope, under one deadline, and has finished (the held commit released) before the contexts are
    // disposed or the hooks cleared.
    [PostgresFact]
    public async Task Another_audit_write_during_a_decisions_commit_waits_and_appends_after_it()
    {
        using var deadline = Deadline();
        var (id, requester) = await PendingOnHubAsync();
        var held = new HeldCommit();
        await using var db1 = pg.NewContext(held);
        await using var db2 = pg.NewContext();
        await using var decoy = pg.NewContext();
        var decoyWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Only the test's own writer (db2) moves the held commit; the decoy is only watched for.
        bool Ours(AppDbContext writer) => ReferenceEquals(writer, db2);
        Task<CallApproval>? deciding = null;
        Task? decoyWrite = null;
        Task? probeWrite = null;
        try
        {
            deciding = Task.Run(() => Service(db1, requester).DecideAsync(id, true, null, deadline.Token));
            await held.AuditSaved.Task.WaitAsync(deadline.Token);
            AuditLogger.BeforeChainLock = writer => { if (Ours(writer)) held.OtherWriterStarted.TrySetResult(writer); };
            AuditLogger.WaitingForChainChanged = (writer, waiting) =>
            {
                if (waiting && ReferenceEquals(writer, decoy)) decoyWaiting.TrySetResult();
                if (waiting && Ours(writer)) held.OtherWriterWaiting.TrySetResult(writer);
            };
            AuditLogger.ChainSequenceRead = writer => { if (Ours(writer)) held.OtherWriterReadSequence.TrySetResult(writer); };
            // An unrelated audit write first, while the decision is still uncommitted: it waits for the chain's
            // lock, and must not release the held commit.
            decoyWrite = Kit.Audit(decoy, new Kit.User(Guid.NewGuid())).LogRequiredAsync("decoy", Guid.NewGuid(), "written", new { decoy = true }, deadline.Token);
            await decoyWaiting.Task.WaitAsync(deadline.Token);
            Assert.False(held.OtherWriterStarted.Task.IsCompleted);
            Assert.False(deciding.IsCompleted);
            // The test's writer starts while the decision is still uncommitted; the decision commits only then.
            probeWrite = Kit.Audit(db2, new Kit.User(Guid.NewGuid())).LogRequiredAsync("probe", Guid.NewGuid(), "written", new { during = true }, deadline.Token);
            await probeWrite.WaitAsync(deadline.Token);
            await decoyWrite.WaitAsync(deadline.Token);
            await deciding.WaitAsync(deadline.Token);
        }
        finally
        {
            held.Release();
            await SettleAsync(deadline, deciding, decoyWrite, probeWrite);
            AuditLogger.BeforeChainLock = null;
            AuditLogger.WaitingForChainChanged = null;
            AuditLogger.ChainSequenceRead = null;
        }
        Assert.Same(db2, await held.OtherWriterStarted.Task);
        Assert.True(held.ObservedWaiting);
        Assert.Same(db2, await held.OtherWriterWaiting.Task);
        Assert.Equal(CallApprovalStatus.Approved, (await deciding).Status);

        await using var check = pg.NewContext();
        var sequences = await check.AuditEvents.AsNoTracking().OrderBy(e => e.Sequence).Select(e => e.Sequence).ToListAsync();
        Assert.Equal(Enumerable.Range(1, sequences.Count).Select(i => (long)i), sequences);
        var decision = await check.AuditEvents.AsNoTracking().SingleAsync(e => e.EntityId == id && e.Action == HybridAuditEvents.Approval.Approved);
        var probe = await check.AuditEvents.AsNoTracking().SingleAsync(e => e.EntityType == "probe" && e.AfterJson!.Contains("during"));
        Assert.True(probe.Sequence > decision.Sequence);
    }

    // ── held up past the expiry by a row lock ───────────────────────────────

    // One deadline for a whole test: the lock, every probe and the operation under test.
    private static CancellationTokenSource Deadline() => new(TimeSpan.FromSeconds(60));

    // A row lock held elsewhere, so that the statement under test waits on it.
    private static async Task<NpgsqlTransaction> LockAsync(NpgsqlConnection connection, Guid approvalId, CancellationToken ct)
    {
        await connection.OpenAsync(ct);
        var tx = await connection.BeginTransactionAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT 1 FROM call_approvals WHERE \"ApprovalId\" = @id FOR UPDATE", connection, tx);
        cmd.Parameters.AddWithValue("id", approvalId);
        await cmd.ExecuteScalarAsync(ct);
        return tx;
    }

    // The expiry, set from the database's own clock (committed, before anything is locked): far enough ahead that
    // the setup is done well before it, near enough that the test does not wait long.
    private async Task ExpireByDatabaseClockInAsync(Guid approvalId, int seconds, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(pg.ConnectionString);
        await connection.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(
            "UPDATE call_approvals SET \"ExpiresAt\" = clock_timestamp() + make_interval(secs => @s) WHERE \"ApprovalId\" = @id", connection);
        cmd.Parameters.AddWithValue("s", seconds);
        cmd.Parameters.AddWithValue("id", approvalId);
        Assert.Equal(1, await cmd.ExecuteNonQueryAsync(ct));
    }

    // The backend the operation under test will run its statements on (the context keeps this connection open).
    private static async Task<int> BackendOfAsync(AppDbContext db, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        return ((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID;
    }

    // Until the operation's own backend is running its UPDATE of call_approvals and is blocked by the locker,
    // observed together with the database clock in one statement: the precondition is that this happens while
    // the approval is still unexpired, so the update passed its own WHERE clause before the expiry and only the
    // check after its wait can refuse it. Anything else (expired first, or the operation finished without
    // waiting) is a failed setup, and the test fails rather than passing on the ordinary expiry path.
    private async Task WaitUntilBlockedWhileUnexpiredAsync(int operationPid, int lockerPid, Guid approvalId, Task operation, CancellationToken ct)
    {
        await using var probe = new NpgsqlConnection(pg.ConnectionString);
        await probe.OpenAsync(ct);
        while (true)
        {
            await using var cmd = new NpgsqlCommand("""
                SELECT EXISTS (SELECT 1 FROM pg_stat_activity
                                WHERE pid = @op AND @locker = ANY(pg_blocking_pids(pid)) AND query ILIKE '%UPDATE call_approvals%'),
                       (SELECT "ExpiresAt" > clock_timestamp() FROM call_approvals WHERE "ApprovalId" = @id)
                """, probe);
            cmd.Parameters.AddWithValue("op", operationPid);
            cmd.Parameters.AddWithValue("locker", lockerPid);
            cmd.Parameters.AddWithValue("id", approvalId);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            var (blocked, unexpired) = (reader.GetBoolean(0), reader.GetBoolean(1));
            if (blocked && unexpired) return;
            if (!unexpired) Assert.Fail("setup: the approval expired before its update was seen waiting on the lock");
            if (operation.IsCompleted) Assert.Fail("setup: the operation finished without waiting on the lock");
            await Task.Delay(25, ct);
        }
    }

    // Until the database's own clock is past the approval's expiry (read without the row lock).
    private async Task WaitUntilExpiredByDatabaseClockAsync(Guid approvalId, CancellationToken ct)
    {
        await using var probe = new NpgsqlConnection(pg.ConnectionString);
        await probe.OpenAsync(ct);
        while (true)
        {
            await using var cmd = new NpgsqlCommand(
                "SELECT \"ExpiresAt\" <= clock_timestamp() FROM call_approvals WHERE \"ApprovalId\" = @id", probe);
            cmd.Parameters.AddWithValue("id", approvalId);
            if ((bool)(await cmd.ExecuteScalarAsync(ct))!) return;
            await Task.Delay(25, ct);
        }
    }

    // Every task the test started has finished before its contexts are disposed or its hooks cleared: waited
    // for (bounded), and if one overruns, the test's deadline is cancelled and it is waited for again (bounded).
    // Their outcomes are asserted by the test, or were the reason it is leaving early.
    private static async Task SettleAsync(CancellationTokenSource deadline, params Task?[] started)
    {
        var tasks = started.OfType<Task>().ToArray();
        if (tasks.Length == 0) return;
        var all = Task.WhenAll(tasks);
        if (await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(15))) != all)
        {
            await deadline.CancelAsync();
            await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(15)));
        }
        _ = all.Exception;
    }

    [PostgresFact]
    public async Task A_decision_held_up_past_the_expiry_by_the_database_leaves_the_approval_expired()
    {
        using var deadline = Deadline();
        var (id, requester) = await PendingOnHubAsync();
        await ExpireByDatabaseClockInAsync(id, 5, deadline.Token);
        await using var locker = new NpgsqlConnection(pg.ConnectionString);
        await using var db = pg.NewContext();
        var pid = await BackendOfAsync(db, deadline.Token);
        // The service's own clock is fixed now, before the expiry: only the database's clock can see it pass.
        var service = Service(db, requester);
        NpgsqlTransaction? tx = null;
        Task<CallApproval>? deciding = null;
        try
        {
            tx = await LockAsync(locker, id, deadline.Token);
            deciding = Task.Run(() => service.DecideAsync(id, true, null, deadline.Token));
            // The decision's update is waiting on the row lock while the approval is unexpired, and still
            // waiting once the database clock is past the expiry.
            await WaitUntilBlockedWhileUnexpiredAsync(pid, locker.ProcessID, id, deciding, deadline.Token);
            await WaitUntilExpiredByDatabaseClockAsync(id, deadline.Token);
            Assert.False(deciding.IsCompleted);
        }
        finally
        {
            if (tx is not null) await tx.RollbackAsync();
            await SettleAsync(deadline, deciding);
        }

        var refused = await Assert.ThrowsAsync<nashira_backend.Exceptions.ValidationException>(() => deciding!);
        Assert.Equal(CallApprovalService.ExpiredCode, refused.Code);
        await using var check = pg.NewContext();
        var row = await check.CallApprovals.AsNoTracking().SingleAsync(a => a.ApprovalId == id);
        Assert.Equal(CallApprovalStatus.Expired, row.Status);
        Assert.Null(row.ApproverUserId);
    }

    [PostgresFact]
    public async Task A_consume_held_up_past_the_expiry_by_the_database_authorizes_nothing()
    {
        using var deadline = Deadline();
        var (id, b) = await ApprovedAsync(DateTime.UtcNow.AddMinutes(10));
        await ExpireByDatabaseClockInAsync(id, 5, deadline.Token);
        await using var locker = new NpgsqlConnection(pg.ConnectionString);
        await using var db = pg.NewContext();
        var pid = await BackendOfAsync(db, deadline.Token);
        var service = Service(db, b.RequesterUserId);
        NpgsqlTransaction? tx = null;
        Task<bool>? consuming = null;
        try
        {
            tx = await LockAsync(locker, id, deadline.Token);
            consuming = Task.Run(() => service.ConsumeAsync(id, b, deadline.Token));
            // The consume's update is waiting on the row lock while the approval is unexpired, and still waiting
            // once the database clock is past the expiry.
            await WaitUntilBlockedWhileUnexpiredAsync(pid, locker.ProcessID, id, consuming, deadline.Token);
            await WaitUntilExpiredByDatabaseClockAsync(id, deadline.Token);
            Assert.False(consuming.IsCompleted);
        }
        finally
        {
            if (tx is not null) await tx.RollbackAsync();
            await SettleAsync(deadline, consuming);
        }

        Assert.False(await consuming!);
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

    // ── connection names and slugs: unique per audience ────────────────────

    // Rows everyone can see are unique among themselves (names among live rows, slugs among all); an
    // owner-only hub row is unique among its owner's own; a name or slug held privately is free to anyone
    // else, and to the owner when the other row is visible to everyone.
    [PostgresFact]
    public async Task Connection_names_and_slugs_are_unique_per_audience()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var tag = Guid.NewGuid().ToString("N")[..8];
        Data.Models.Integration Row(string name, string slug, string origin, string visibility, Guid? owner, bool active = true)
        {
            var row = new Data.Models.Integration
            {
                IntegrationId = Guid.NewGuid(), Name = name + tag, Slug = slug + tag, Type = "generic", BaseUrl = "https://x.example.test",
                IsActive = active, Enabled = true, Origin = origin, OwnerUserId = owner, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            row.Visibility = visibility;
            return row;
        }
        async Task<bool> Saves(params Data.Models.Integration[] rows)
        {
            await using var db = pg.NewContext();
            db.Integrations.AddRange(rows);
            try { await db.SaveChangesAsync(); return true; }
            catch (DbUpdateException) { return false; }
        }
        const string hub = ConnectionOrigin.Hub, legacy = ConnectionOrigin.Legacy;
        const string own = ConnectionVisibility.OwnerOnly, shared = ConnectionVisibility.Shared;
        try
        {

        // Someone's private name and slug, then everyone else's row with the same name and slug: both stand.
        Assert.True(await Saves(Row("Billing", "billing", hub, own, a)));
        Assert.True(await Saves(Row("Billing", "billing", legacy, shared, b)));
        // Another owner's private row with that name and slug: stands too.
        Assert.True(await Saves(Row("Billing", "billing", hub, own, b)));
        // The same owner twice, privately: refused (name, then slug).
        Assert.False(await Saves(Row("Billing", "billing-2", hub, own, a)));
        Assert.False(await Saves(Row("Billing 2", "billing", hub, own, a)));
        // Twice for everyone (legacy, or a shared hub row): refused.
        Assert.False(await Saves(Row("Billing", "billing-3", hub, shared, a)));
        Assert.False(await Saves(Row("Billing 3", "billing", legacy, shared, null)));
        // A deleted row frees its name but keeps its slug (an import matches on it).
        Assert.True(await Saves(Row("Gone", "gone", legacy, shared, null, active: false)));
        Assert.True(await Saves(Row("Gone", "gone-2", legacy, shared, null)));
        Assert.False(await Saves(Row("Gone 2", "gone", legacy, shared, null)));

        // MCP servers: names, the same way.
        async Task<bool> Server(string name, string origin, string visibility, Guid? owner)
        {
            await using var db = pg.NewContext();
            var row = new McpServer
            {
                McpServerId = Guid.NewGuid(), Name = name + tag, Transport = McpServer.TransportHttp, Url = "https://mcp.example.test", IsActive = true, Enabled = true,
                Origin = origin, OwnerUserId = owner, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            row.Visibility = visibility;
            db.McpServers.Add(row);
            try { await db.SaveChangesAsync(); return true; }
            catch (DbUpdateException) { return false; }
        }
        Assert.True(await Server("srv", hub, own, a));
        Assert.True(await Server("srv", legacy, shared, null));
        Assert.True(await Server("srv", hub, own, b));
        Assert.False(await Server("srv", hub, own, a));
        Assert.False(await Server("srv", hub, shared, b));
        }
        finally
        {
            // The rows shared across audiences would stop the migrations going down (by design), and the
            // database is shared with the other tests here.
            await using var db = pg.NewContext();
            db.Integrations.RemoveRange(await db.Integrations.Where(i => i.Name.EndsWith(tag)).ToListAsync());
            db.McpServers.RemoveRange(await db.McpServers.Where(s => s.Name.EndsWith(tag)).ToListAsync());
            await db.SaveChangesAsync();
        }
    }

    // ── a lost race on a name answers 409 with the caller's own name ───────

    // Inserts a row (with another context) just before the controller's first save of a connection, as a
    // concurrent request would, after the controller's own check passed.
    private sealed class RaceOnSave(Func<Task> before) : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        private bool _fired;
        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_fired && eventData.Context!.ChangeTracker.Entries().Any(e =>
                    e.Entity is Data.Models.Integration or McpServer && e.State is EntityState.Added or EntityState.Modified))
            {
                _fired = true;
                await before();
            }
            return result;
        }
    }

    private static T Proxy<T>() where T : class => System.Reflection.DispatchProxy.Create<T, HiddenConnectionReadsTests.Nothing>();

    [PostgresFact]
    public async Task A_lost_race_on_a_name_answers_409_with_the_callers_own_name_only()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var admin = Kit.NewUser("admin");
        async Task Other(string name, bool server)
        {
            await using var other = pg.NewContext();
            if (server)
                other.McpServers.Add(new McpServer
                {
                    McpServerId = Guid.NewGuid(), Name = name, Url = "https://other-mcp.example.test", IsActive = true, Enabled = true,
                    CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                });
            else
                other.Integrations.Add(new Data.Models.Integration
                {
                    IntegrationId = Guid.NewGuid(), Name = name, Slug = "other-" + Guid.NewGuid().ToString("N")[..8], Type = "generic",
                    BaseUrl = "https://other.example.test", IsActive = true, Enabled = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                });
            await other.SaveChangesAsync();
        }
        nashira_backend.Controllers.IntegrationController Integrations(AppDbContext db) => new(db, admin, Proxy<Services.Integration.IIntegrationHealthChecker>(),
            null!, Proxy<Services.Integration.IIntegrationCatalog>(), Kit.Audit(db, admin), Proxy<Services.Integration.IIntegrationOAuthTokenService>());
        nashira_backend.Controllers.McpServerController Servers(AppDbContext db) =>
            new(db, admin, Proxy<Services.Security.ISecretProtector>(), Proxy<Services.Mcp.IMcpServerService>(), Kit.Audit(db, admin));
        static void Only(nashira_backend.Exceptions.ConflictException e, string code, string message)
        {
            Assert.Equal(409, e.Status);
            Assert.Equal(code, e.Code);
            Assert.Equal(message, e.Message);
        }

        try
        {
            // Integration create.
            var name = "Race A " + tag;
            await using (var db = pg.NewContext(new RaceOnSave(() => Other(name, server: false))))
            {
                var e = await Assert.ThrowsAsync<nashira_backend.Exceptions.ConflictException>(() => Integrations(db).Post(
                    new Data.DTos.Integration.CreateIntegration { Name = name, Type = "generic", BaseUrl = "https://mine.example.test" }, default));
                Only(e, "integration_name_taken", $"an integration named '{name}' already exists");
            }
            // Integration rename (an update).
            Guid mine;
            await using (var db = pg.NewContext())
            {
                var made = await Integrations(db).Post(new Data.DTos.Integration.CreateIntegration { Name = "Mine " + tag, Type = "generic", BaseUrl = "https://mine.example.test" }, default);
                mine = ((Data.DTos.Integration.IntegrationResponse)((Microsoft.AspNetCore.Mvc.ObjectResult)made.Result!).Value!).IntegrationId;
            }
            var renamed = "Race B " + tag;
            await using (var db = pg.NewContext(new RaceOnSave(() => Other(renamed, server: false))))
            {
                var e = await Assert.ThrowsAsync<nashira_backend.Exceptions.ConflictException>(() => Integrations(db).Update(mine,
                    new Data.DTos.Integration.UpdateIntegration { Name = renamed }, default));
                Only(e, "integration_name_taken", $"an integration named '{renamed}' already exists");
            }
            // MCP server create.
            var srv = "race-c-" + tag;
            await using (var db = pg.NewContext(new RaceOnSave(() => Other(srv, server: true))))
            {
                var e = await Assert.ThrowsAsync<nashira_backend.Exceptions.ConflictException>(() => Servers(db).Post(
                    new Data.DTos.Mcp.CreateMcpServer { Name = srv, Url = "https://mine-mcp.example.test" }, default));
                Only(e, "mcp_server_name_taken", $"an MCP server named '{srv}' already exists");
            }
            // MCP server rename.
            Guid mineServer;
            await using (var db = pg.NewContext())
            {
                var made = await Servers(db).Post(new Data.DTos.Mcp.CreateMcpServer { Name = "mine-" + tag, Url = "https://mine-mcp.example.test" }, default);
                mineServer = ((Data.DTos.Mcp.McpServerResponse)((Microsoft.AspNetCore.Mvc.ObjectResult)made.Result!).Value!).McpServerId;
            }
            var srv2 = "race-d-" + tag;
            await using (var db = pg.NewContext(new RaceOnSave(() => Other(srv2, server: true))))
            {
                var e = await Assert.ThrowsAsync<nashira_backend.Exceptions.ConflictException>(() => Servers(db).Update(mineServer,
                    new Data.DTos.Mcp.UpdateMcpServer { Name = srv2 }, default));
                Only(e, "mcp_server_name_taken", $"an MCP server named '{srv2}' already exists");
            }
        }
        finally
        {
            await using var db = pg.NewContext();
            db.Integrations.RemoveRange(await db.Integrations.Where(i => i.Name.EndsWith(tag)).ToListAsync());
            db.McpServers.RemoveRange(await db.McpServers.Where(s => s.Name.EndsWith(tag)).ToListAsync());
            await db.SaveChangesAsync();
        }
    }

    // ── owner-only hub rows always have an owner, in the database too ──────

    [PostgresFact]
    public async Task The_database_refuses_a_live_owner_only_hub_row_with_no_owner()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        Data.Models.Integration Row(Guid? owner, bool active) => new()
        {
            IntegrationId = Guid.NewGuid(), Name = "Ownerless " + tag + (active ? "" : " old"), Slug = "ownerless-" + tag + (active ? "" : "-old"),
            Type = "generic", BaseUrl = "https://x.example.test", IsActive = active, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = owner,
            Visibility = ConnectionVisibility.OwnerOnly, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        async Task<bool> Saves(Action<AppDbContext> change)
        {
            await using var db = pg.NewContext(); // no interceptor: only the database decides
            change(db);
            try { await db.SaveChangesAsync(); return true; }
            catch (DbUpdateException e) when (e.InnerException is Npgsql.PostgresException { SqlState: "23514" }) { return false; }
        }
        try
        {
            Assert.False(await Saves(db => db.Integrations.Add(Row(null, active: true))));
            Assert.False(await Saves(db => db.McpServers.Add(new McpServer
            {
                McpServerId = Guid.NewGuid(), Name = "ownerless-" + tag, Url = "https://x.example.test", IsActive = true, Enabled = true,
                Origin = ConnectionOrigin.Hub, OwnerUserId = null, Visibility = ConnectionVisibility.OwnerOnly, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            })));
            // A deleted row is out of every live index and may keep no owner (what the migration leaves).
            Assert.True(await Saves(db => db.Integrations.Add(Row(null, active: false))));
            // An owned row may not lose its owner.
            var owned = Row(Guid.NewGuid(), active: true);
            Assert.True(await Saves(db => db.Integrations.Add(owned)));
            Assert.False(await Saves(db =>
            {
                db.Integrations.Attach(owned);
                owned.OwnerUserId = null;
            }));
            var ownedServer = new McpServer
            {
                McpServerId = Guid.NewGuid(), Name = "owned-" + tag, Url = "https://x.example.test", IsActive = true, Enabled = true,
                Origin = ConnectionOrigin.Hub, OwnerUserId = Guid.NewGuid(), Visibility = ConnectionVisibility.OwnerOnly, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            Assert.True(await Saves(db => db.McpServers.Add(ownedServer)));
            Assert.False(await Saves(db =>
            {
                db.McpServers.Attach(ownedServer);
                ownedServer.OwnerUserId = null;
            }));
        }
        finally
        {
            await using var db = pg.NewContext();
            db.Integrations.RemoveRange(await db.Integrations.Where(i => i.Name.StartsWith("Ownerless " + tag)).ToListAsync());
            db.McpServers.RemoveRange(await db.McpServers.Where(s => s.Name.EndsWith(tag)).ToListAsync());
            await db.SaveChangesAsync();
        }
    }

    // ── someone else's deleted private slug does not show through the suffix ─

    [PostgresFact]
    public async Task A_create_next_to_a_deleted_private_slug_keeps_the_plain_slug()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var slug = "deleted-" + tag;
        try
        {
            await using (var db = pg.NewContext())
            {
                db.Integrations.Add(new Data.Models.Integration
                {
                    IntegrationId = Guid.NewGuid(), Name = "Private " + tag, Slug = slug, Type = "generic", BaseUrl = "https://private.example.test",
                    IsActive = false, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = Guid.NewGuid(), Visibility = ConnectionVisibility.OwnerOnly,
                    CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                });
                await db.SaveChangesAsync();
            }
            var admin = Kit.NewUser("admin");
            await using var mine = pg.NewContext();
            var made = await new nashira_backend.Controllers.IntegrationController(mine, admin, Proxy<Services.Integration.IIntegrationHealthChecker>(),
                    null!, Proxy<Services.Integration.IIntegrationCatalog>(), Kit.Audit(mine, admin), Proxy<Services.Integration.IIntegrationOAuthTokenService>())
                .Post(new Data.DTos.Integration.CreateIntegration { Name = slug, Type = "generic", BaseUrl = "https://mine.example.test" }, default);
            Assert.Equal(slug, ((Data.DTos.Integration.IntegrationResponse)((Microsoft.AspNetCore.Mvc.ObjectResult)made.Result!).Value!).Slug);
        }
        finally
        {
            await using var db = pg.NewContext();
            db.Integrations.RemoveRange(await db.Integrations.Where(i => i.Slug == slug || i.Name.EndsWith(tag)).ToListAsync());
            await db.SaveChangesAsync();
        }
    }

    // ── the integration_action step's full read, on the real provider ─────

    private sealed class NoDeny : Services.Ai.Permissions.IToolResourceGuard
    {
        public Task<string?> DenyReasonAsync(string toolName, System.Text.Json.JsonElement args, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    // The step loads its integration through the caller's visibility filter (the gate's): on Postgres the filter
    // translates, with an owner and without one, and keeps exactly what the caller may see (a legacy row whatever
    // its columns, a shared hub row, the caller's own owner-only row; not someone else's owner-only row); the step
    // loads a legacy row with no owner and the caller's own hub row.
    [PostgresFact]
    public async Task The_step_loads_its_integration_through_the_callers_visibility_filter()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var me = Kit.NewUser("operator");
        Data.Models.Integration Row(string name, string origin, string visibility, Guid? owner) => new()
        {
            IntegrationId = Guid.NewGuid(), Name = name + " " + tag, Slug = name.ToLowerInvariant() + "-" + tag, Type = "generic",
            BaseUrl = "https://x.example.test", IsActive = true, Enabled = true, Origin = origin, OwnerUserId = owner,
            Visibility = visibility, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        var legacy = Row("Legacy", ConnectionOrigin.Legacy, ConnectionVisibility.Shared, null);
        var legacyPrivate = Row("LegacyPrivate", ConnectionOrigin.Legacy, ConnectionVisibility.OwnerOnly, Guid.NewGuid());
        var shared = Row("Shared", ConnectionOrigin.Hub, ConnectionVisibility.Shared, Guid.NewGuid());
        var mine = Row("Mine", ConnectionOrigin.Hub, ConnectionVisibility.OwnerOnly, me.UserId);
        var theirs = Row("Theirs", ConnectionOrigin.Hub, ConnectionVisibility.OwnerOnly, Guid.NewGuid());
        ToolCallGate Gate(AppDbContext db) => new(db, me, new Services.Ai.Permissions.PermissionClassifier(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<Services.Ai.Permissions.PermissionClassifier>.Instance),
            new NoDeny(), Kit.Audit(db, me), new RedirectRefusalMappingTests.OneOperationIndex(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ToolCallGate>.Instance);
        try
        {
            await using (var db = pg.NewContext())
            {
                db.Integrations.AddRange(legacy, legacyPrivate, shared, mine, theirs);
                await db.SaveChangesAsync();
            }
            await using (var db = pg.NewContext())
            {
                var seen = await Gate(db).VisibleIntegrations(db.Integrations.AsNoTracking().Where(i => i.Name.EndsWith(" " + tag)))
                    .Select(i => i.IntegrationId).ToListAsync();
                Assert.Equal(new[] { legacy, legacyPrivate, shared, mine }.Select(i => i.IntegrationId).OrderBy(i => i),
                    seen.OrderBy(i => i));
            }
            async Task<Services.Worker.SnippetResult> Step(Data.Models.Integration row)
            {
                await using var db = pg.NewContext();
                return await new Services.Worker.Handlers.IntegrationActionSnippetHandler(db, new RedirectRefusalMappingTests.NoAuth(),
                        new RedirectRefusalMappingTests.PassthroughSecrets(), new RedirectRefusalMappingTests.AllowAllGuard(),
                        new RedirectRefusalMappingTests.RedirectingFactory(), Microsoft.Extensions.Logging.Abstractions.NullLogger<Services.Worker.Handlers.IntegrationActionSnippetHandler>.Instance,
                        Gate(db))
                    .ExecuteAsync(new Services.Worker.SnippetRequest
                    {
                        NodeId = "s", WorkflowId = Guid.NewGuid(), SnippetId = Guid.NewGuid(), SnippetType = "integration_action", TimeoutSeconds = 10,
                        Input = System.Text.Json.JsonSerializer.SerializeToElement(new { integration = row.Slug, action = "nope" }),
                    }, default);
            }
            // Loaded: a legacy row goes on to its actions; the caller's own hub row goes on to the gate, which
            // refuses an action outside the manifest as for any usable connection (not as a missing one).
            Assert.Contains("has no active action 'nope'", (await Step(legacy)).Error);
            Assert.NotEqual("not_found", (await Step(mine)).ErrorCode);
            Assert.Equal("not_found", (await Step(theirs)).ErrorCode);
        }
        finally
        {
            await using var db = pg.NewContext();
            db.Integrations.RemoveRange(await db.Integrations.Where(i => i.Name.EndsWith(" " + tag)).ToListAsync());
            await db.SaveChangesAsync();
        }
    }

    // ── the catalogs and the reloads decide visibility in the query that reads ──

    // Records every command as sent (the database still answers it).
    private sealed class SqlLog : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public List<string> Text { get; } = [];
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            lock (Text) Text.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class OneApiIndex(string api) : Services.Ai.Specs.IApiSpecIndex
    {
        private readonly Services.Ai.Specs.ApiOperation[] _ops = [new() { OperationId = "get_" + api, Api = api, Method = "GET", Path = "/status" }];
        public Task EnsureLoadedAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task ReloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public IReadOnlyList<Services.Ai.Specs.ApiOperation> All() => _ops;
        public IReadOnlyList<Services.Ai.Specs.ApiOperation> Search(string keyword, string? api = null, string? method = null) => _ops;
        public Services.Ai.Specs.ApiOperation? GetByOperationId(string operationId) => _ops.FirstOrDefault(o => o.OperationId == operationId);
    }

    private static Data.Models.Integration HubRow(string name, string visibility, Guid owner, bool active = true) => new()
    {
        IntegrationId = Guid.NewGuid(), Name = name, Slug = name, Type = "generic", BaseUrl = "https://" + name + ".example.test", IsActive = active,
        Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = owner, Visibility = visibility, AuthConfig = """{"token":"integration-secret"}""",
        CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
    };

    private static AiApiSpec SpecRow(string api, Guid? integration) => new()
    {
        AiApiSpecId = Guid.NewGuid(), Api = api, Content = "openapi: 3.0.0", OperationCount = 1, IntegrationId = integration, AuthType = "bearer",
        AuthConfig = """{"token":"spec-secret"}""", IsActive = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
    };

    // The spec list and the skill catalog on Npgsql: only what the caller may see, and the SQL selects the
    // protected columns (spec content and auth configuration never; skill content) only under the caller's
    // visibility predicate, in the same command.
    [PostgresFact]
    public async Task The_catalogs_read_protected_columns_only_under_the_callers_visibility()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var me = Kit.NewUser("operator");
        var shared = HubRow("shared-" + tag, ConnectionVisibility.Shared, Guid.NewGuid());
        var mine = HubRow("mine-" + tag, ConnectionVisibility.OwnerOnly, me.UserId);
        var hidden = HubRow("hidden-" + tag, ConnectionVisibility.OwnerOnly, Guid.NewGuid());
        var gone = HubRow("gone-" + tag, ConnectionVisibility.Shared, Guid.NewGuid(), active: false);
        try
        {
            await using (var db = pg.NewContext())
            {
                db.Integrations.AddRange(shared, mine, hidden, gone);
                foreach (var i in new[] { shared, mine, hidden, gone })
                {
                    db.AiApiSpecs.Add(SpecRow("api-" + i.Name, i.IntegrationId));
                    db.AiPromptSkills.Add(new AiPromptSkill
                    {
                        AiPromptSkillId = Guid.NewGuid(), Name = "skill-" + i.Name, Content = "# skill\nbody", IntegrationId = i.IntegrationId, IsActive = true,
                        CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                    });
                }
                await db.SaveChangesAsync();
            }
            var log = new SqlLog();
            await using (var db = pg.NewContext(log))
            {
                var list = await new Services.Ai.Tools.Handlers.ListSpecsHandler(db, me, Configuration.Modules.ModuleSelection.Parse(null), new OneApiIndex("none"))
                    .ExecuteAsync(System.Text.Json.JsonSerializer.SerializeToElement(new { }), default);
                var apis = list.GetProperty("specs").EnumerateArray().Select(e => e.GetProperty("api").GetString()!).Where(a => a.EndsWith(tag)).OrderBy(a => a, StringComparer.Ordinal);
                Assert.Equal(new[] { "api-mine-" + tag, "api-shared-" + tag }, apis);
                var skills = (await new Services.Ai.Skills.ScopedSkillCatalog(db, new OneApiIndex("none"), me).ListAsync(default))
                    .Select(k => k.Name).Where(n => n.EndsWith(tag)).OrderBy(n => n, StringComparer.Ordinal);
                Assert.Equal(new[] { "skill-mine-" + tag, "skill-shared-" + tag }, skills);
            }
            var specSql = Assert.Single(log.Text, t => t.Contains("FROM ai_api_specs", StringComparison.Ordinal));
            Assert.DoesNotContain(".\"Content\"", specSql);
            Assert.DoesNotContain(".\"AuthConfig\"", specSql);
            Assert.Contains("integrations", specSql);
            var skillSql = Assert.Single(log.Text, t => t.Contains("FROM ai_prompt_skills", StringComparison.Ordinal) && t.Contains(".\"Content\"", StringComparison.Ordinal));
            Assert.Contains("integrations", skillSql);
            Assert.Contains("\"OwnerUserId\"", skillSql);
        }
        finally
        {
            await using var db = pg.NewContext();
            db.AiPromptSkills.RemoveRange(await db.AiPromptSkills.Where(k => k.Name.EndsWith(tag)).ToListAsync());
            db.AiApiSpecs.RemoveRange(await db.AiApiSpecs.Where(x => x.Api.EndsWith(tag)).ToListAsync());
            db.Integrations.RemoveRange(await db.Integrations.Where(i => i.Name.EndsWith(tag)).ToListAsync());
            await db.SaveChangesAsync();
        }
    }

    // ── the spec and skill loads on Npgsql ─────────────────────────────────

    private sealed record LoadWorld(string Tag, Guid Live, Guid Inactive, Guid Hidden, Guid HiddenInactive, Guid Gone,
        Dictionary<Guid, Guid> SpecOf, Dictionary<Guid, Guid> SkillOf);

    // One spec and one skill bound to each kind of parent: a live shared hub integration, an inactive one, someone else's
    // owner-only one (live, and inactive), and an integration id with no row at all (no foreign key: an orphan).
    private async Task<LoadWorld> LoadWorldAsync()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var owner = Guid.NewGuid();
        var live = HubRow("live-" + tag, ConnectionVisibility.Shared, owner);
        var inactive = HubRow("inactive-" + tag, ConnectionVisibility.Shared, owner, active: false);
        var hidden = HubRow("hidden-" + tag, ConnectionVisibility.OwnerOnly, owner);
        var hiddenInactive = HubRow("hiddenoff-" + tag, ConnectionVisibility.OwnerOnly, owner, active: false);
        var gone = Guid.NewGuid();
        var (specs, skills) = (new Dictionary<Guid, Guid>(), new Dictionary<Guid, Guid>());
        await using var db = pg.NewContext();
        db.Integrations.AddRange(live, inactive, hidden, hiddenInactive);
        foreach (var (parent, name) in new[] { (live.IntegrationId, "live"), (inactive.IntegrationId, "inactive"), (hidden.IntegrationId, "hidden"),
                     (hiddenInactive.IntegrationId, "hiddenoff"), (gone, "gone") })
        {
            var spec = SpecRow($"api-{name}-{tag}", parent);
            var skill = new AiPromptSkill
            {
                AiPromptSkillId = Guid.NewGuid(), Name = $"skill-{name}-{tag}", Content = "# skill\nbody", Priority = 100, IntegrationId = parent, IsActive = true,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            db.AiApiSpecs.Add(spec);
            db.AiPromptSkills.Add(skill);
            (specs[parent], skills[parent]) = (spec.AiApiSpecId, skill.AiPromptSkillId);
        }
        await db.SaveChangesAsync();
        return new LoadWorld(tag, live.IntegrationId, inactive.IntegrationId, hidden.IntegrationId, hiddenInactive.IntegrationId, gone, specs, skills);
    }

    private async Task DropAsync(LoadWorld w)
    {
        await using var db = pg.NewContext();
        db.AiPromptSkills.RemoveRange(await db.AiPromptSkills.Where(k => k.Name.EndsWith(w.Tag)).ToListAsync());
        db.AiApiSpecs.RemoveRange(await db.AiApiSpecs.Where(x => x.Api.EndsWith(w.Tag)).ToListAsync());
        db.Integrations.RemoveRange(await db.Integrations.Where(i => i.Name.EndsWith(w.Tag)).ToListAsync());
        await db.SaveChangesAsync();
    }

    private async Task<(AiApiSpec Spec, AiPromptSkill Skill)> RowsAsync(LoadWorld w, Guid parent)
    {
        await using var db = pg.NewContext();
        return (await db.AiApiSpecs.AsNoTracking().SingleAsync(x => x.AiApiSpecId == w.SpecOf[parent]),
            await db.AiPromptSkills.AsNoTracking().SingleAsync(x => x.AiPromptSkillId == w.SkillOf[parent]));
    }

    private static System.Text.Json.JsonElement Args(object o) => System.Text.Json.JsonSerializer.SerializeToElement(o);

    // The admin routes keep their deliberate exception on Npgsql: an administrator gets, updates and deletes a spec and a
    // skill whose integration is inactive or has no row; a hidden integration's (live or inactive) answer as missing and
    // are left as they were. The spec tools take no exception: only a live integration's spec is reached, for an
    // administrator too. A non-admin reaches neither (the routes need the Admin policy, the spec tools the admin role);
    // the routes' query itself has no role in it, which is pinned here as it is: hidden excluded, inactive loaded.
    [PostgresFact]
    public async Task The_admin_spec_and_skill_routes_keep_their_inactive_and_orphan_exception_on_postgres()
    {
        var w = await LoadWorldAsync();
        var admin = Kit.NewUser("admin");
        try
        {
            // Hidden, live or inactive: missing to the administrator on every route, nothing changed.
            foreach (var parent in new[] { w.Hidden, w.HiddenInactive })
            {
                await using var db = pg.NewContext();
                var specs = HiddenAdminRoutesTests.Specs(db, admin);
                var skills = HiddenAdminRoutesTests.Skills(db, admin);
                var (spec, skill) = (w.SpecOf[parent], w.SkillOf[parent]);
                await Assert.ThrowsAsync<Exceptions.NotFoundException>(() => specs.GetById(spec, default));
                await Assert.ThrowsAsync<Exceptions.NotFoundException>(() => specs.Update(spec, new Data.DTos.AiApiSpec.UpdateAiApiSpec { BaseUrl = "https://changed.example.test" }, default));
                await Assert.ThrowsAsync<Exceptions.NotFoundException>(() => specs.Delete(spec, default));
                await Assert.ThrowsAsync<Exceptions.NotFoundException>(() => skills.GetById(skill, default));
                await Assert.ThrowsAsync<Exceptions.NotFoundException>(() => skills.Update(skill, new Data.DTos.Skill.UpdateAiPromptSkill { Priority = 7 }, default));
                await Assert.ThrowsAsync<Exceptions.NotFoundException>(() => skills.Delete(skill, default));
                var (specRow, skillRow) = await RowsAsync(w, parent);
                Assert.True(specRow.IsActive && skillRow.IsActive);
                Assert.Equal(100, skillRow.Priority);
                Assert.NotEqual("https://changed.example.test", specRow.BaseUrl);
            }

            // The spec tools, as the administrator: a live integration's spec only (nothing changed by a refused update or delete).
            var modules = Configuration.Modules.ModuleSelection.Parse(null);
            foreach (var parent in new[] { w.Live, w.Inactive, w.Gone, w.Hidden })
            {
                await using var db = pg.NewContext();
                var spec = w.SpecOf[parent].ToString();
                var got = await new Services.Ai.Tools.Handlers.GetSpecHandler(db, admin, modules).ExecuteAsync(Args(new { spec_id = spec }), default);
                Assert.Equal(parent == w.Live, got.TryGetProperty("ai_api_spec_id", out _));
                if (parent == w.Live) continue;
                Assert.True(got.TryGetProperty("error", out _));
                var updated = await new Services.Ai.Tools.Handlers.UpdateSpecHandler(db, admin, new OneApiIndex("none"), null!, null!)
                    .ExecuteAsync(Args(new { spec_id = spec, base_url = "https://changed.example.test" }), default);
                Assert.True(updated.TryGetProperty("error", out _));
                var deleted = await new Services.Ai.Tools.Handlers.DeleteSpecHandler(db, admin, new OneApiIndex("none")).ExecuteAsync(Args(new { spec_id = spec }), default);
                Assert.True(deleted.TryGetProperty("error", out _));
                var (specRow, _) = await RowsAsync(w, parent);
                Assert.True(specRow.IsActive);
                Assert.NotEqual("https://changed.example.test", specRow.BaseUrl);
            }

            // A non-admin: no route and no spec tool is open to them.
            foreach (var controller in new[] { typeof(Controllers.AiApiSpecController), typeof(Controllers.AiPromptSkillController) })
                Assert.Contains(controller.GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true),
                    a => ((Microsoft.AspNetCore.Authorization.AuthorizeAttribute)a).Policy == "Admin");
            var classifier = new Services.Ai.Permissions.PermissionClassifier(Microsoft.Extensions.Logging.Abstractions.NullLogger<Services.Ai.Permissions.PermissionClassifier>.Instance);
            foreach (var tool in new[] { "get_spec", "update_spec", "delete_spec" })
            {
                Assert.True(classifier.IsAllowed(tool, "admin"));
                Assert.False(classifier.IsAllowed(tool, "operator"));
                Assert.False(classifier.IsAllowed(tool, "viewer"));
            }
            // What the routes' query decides for a non-admin, as it stands (no role in it): hidden excluded, inactive loaded.
            var someone = Kit.NewUser("operator");
            await using (var db = pg.NewContext())
            {
                await Assert.ThrowsAsync<Exceptions.NotFoundException>(() => HiddenAdminRoutesTests.Specs(db, someone).GetById(w.SpecOf[w.Hidden], default));
                await Assert.ThrowsAsync<Exceptions.NotFoundException>(() => HiddenAdminRoutesTests.Skills(db, someone).GetById(w.SkillOf[w.Hidden], default));
                Assert.NotNull((await HiddenAdminRoutesTests.Specs(db, someone).GetById(w.SpecOf[w.Inactive], default)).Value);
                Assert.NotNull((await HiddenAdminRoutesTests.Skills(db, someone).GetById(w.SkillOf[w.Inactive], default)).Value);
            }

            // Inactive and orphaned: the administrator gets, updates and deletes both the spec and the skill.
            foreach (var parent in new[] { w.Inactive, w.Gone })
            {
                var (spec, skill) = (w.SpecOf[parent], w.SkillOf[parent]);
                await using (var db = pg.NewContext())
                {
                    Assert.Equal(spec, (await HiddenAdminRoutesTests.Specs(db, admin).GetById(spec, default)).Value!.AiApiSpecId);
                    Assert.Equal(skill, (await HiddenAdminRoutesTests.Skills(db, admin).GetById(skill, default)).Value!.AiPromptSkillId);
                }
                await using (var db = pg.NewContext())
                {
                    await HiddenAdminRoutesTests.Specs(db, admin).Update(spec, new Data.DTos.AiApiSpec.UpdateAiApiSpec { BaseUrl = "https://changed.example.test" }, default);
                    await HiddenAdminRoutesTests.Skills(db, admin).Update(skill, new Data.DTos.Skill.UpdateAiPromptSkill { Priority = 7 }, default);
                }
                var (specRow, skillRow) = await RowsAsync(w, parent);
                Assert.Equal("https://changed.example.test", specRow.BaseUrl);
                Assert.Equal(7, skillRow.Priority);
                await using (var db = pg.NewContext())
                {
                    await HiddenAdminRoutesTests.Specs(db, admin).Delete(spec, default);
                    await HiddenAdminRoutesTests.Skills(db, admin).Delete(skill, default);
                }
                (specRow, skillRow) = await RowsAsync(w, parent);
                Assert.False(specRow.IsActive);
                Assert.False(skillRow.IsActive);
            }
        }
        finally
        {
            await DropAsync(w);
        }
    }

    // Runs once, immediately before the first command that reads a table's full rows (its load, not a key lookup).
    private sealed class BeforeLoad(string table, Action act) : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public bool Fired { get; private set; }
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!Fired && command.CommandText.Contains($"FROM {table}", StringComparison.Ordinal) && command.CommandText.Contains(".\"Content\"", StringComparison.Ordinal))
            {
                Fired = true;
                act();
            }
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    // The admin routes' load carries the hidden-integration exclusion in its own SQL on Npgsql: a live spec or skill
    // re-linked to someone else's owner-only integration immediately before the load (after the route's own check) is
    // not loaded, for the administrator too, and answers as a missing one. Without the re-link it is loaded.
    [PostgresFact]
    public async Task The_admin_routes_load_excludes_a_hidden_integration_in_its_own_sql_on_postgres()
    {
        var w = await LoadWorldAsync();
        var admin = Kit.NewUser("admin");
        try
        {
            foreach (var relink in new[] { false, true })
                foreach (var table in new[] { "ai_api_specs", "ai_prompt_skills" })
                {
                    var (spec, skill) = (w.SpecOf[w.Live], w.SkillOf[w.Live]);
                    void Relink()
                    {
                        if (!relink) return;
                        using var other = pg.NewContext();
                        if (table == "ai_api_specs") other.AiApiSpecs.Single(x => x.AiApiSpecId == spec).IntegrationId = w.Hidden;
                        else other.AiPromptSkills.Single(x => x.AiPromptSkillId == skill).IntegrationId = w.Hidden;
                        other.SaveChanges();
                    }
                    var interceptor = new BeforeLoad(table, Relink);
                    await using var db = pg.NewContext(interceptor);
                    Func<Task> load = table == "ai_api_specs"
                        ? () => HiddenAdminRoutesTests.Specs(db, admin).GetById(spec, default)
                        : () => HiddenAdminRoutesTests.Skills(db, admin).GetById(skill, default);
                    if (relink) await Assert.ThrowsAsync<Exceptions.NotFoundException>(load);
                    else await load();
                    Assert.True(interceptor.Fired);
                    if (!relink) continue;
                    // Back to the live integration for the next round.
                    await using var restore = pg.NewContext();
                    if (table == "ai_api_specs") (await restore.AiApiSpecs.SingleAsync(x => x.AiApiSpecId == spec)).IntegrationId = w.Live;
                    else (await restore.AiPromptSkills.SingleAsync(x => x.AiPromptSkillId == skill)).IntegrationId = w.Live;
                    await restore.SaveChangesAsync();
                }
        }
        finally
        {
            await DropAsync(w);
        }
    }

    // The admin skill tools carry the hidden-integration exclusion in their own SQL on Npgsql, with the admin routes'
    // exception: an administrator who owns none of the integrations lists, gets, updates and deletes the skill of a live,
    // an inactive and a missing integration; the skill of a hidden integration (live or inactive) is not listed, answers
    // as missing by id and by name, and is left exactly as it was.
    [PostgresFact]
    public async Task The_admin_skill_tools_exclude_a_hidden_integrations_skill_in_their_own_sql_on_postgres()
    {
        var w = await LoadWorldAsync();
        var admin = Kit.NewUser("admin");
        try
        {
            static Task<System.Text.Json.JsonElement> Tool(AppDbContext db, Kit.User user, string tool, object args) => tool switch
            {
                "get" => new Services.Ai.Tools.Handlers.GetSkillHandler(db, user).ExecuteAsync(Args(args), default),
                "update" => new Services.Ai.Tools.Handlers.UpdateSkillHandler(db, user, new Services.Ai.Loader.TemplateSecurityValidator(),
                    new HiddenAdminRoutesTests.NoRecorder(), new HiddenAdminRoutesTests.NoLoader()).ExecuteAsync(Args(args), default),
                "delete" => new Services.Ai.Tools.Handlers.DeleteSkillHandler(db, user, new HiddenAdminRoutesTests.NoLoader()).ExecuteAsync(Args(args), default),
                _ => new Services.Ai.Tools.Handlers.ListSkillsHandler(db, user).ExecuteAsync(Args(args), default),
            };
            await using (var db = pg.NewContext())
            {
                var listed = (await Tool(db, admin, "list", new { })).GetProperty("skills").EnumerateArray()
                    .Select(s => s.GetProperty("ai_prompt_skill_id").GetGuid()).ToHashSet();
                foreach (var parent in new[] { w.Live, w.Inactive, w.Gone }) Assert.Contains(w.SkillOf[parent], listed);
                foreach (var parent in new[] { w.Hidden, w.HiddenInactive }) Assert.DoesNotContain(w.SkillOf[parent], listed);
            }
            foreach (var parent in new[] { w.Live, w.Inactive, w.Gone, w.Hidden, w.HiddenInactive })
            {
                var reachable = parent != w.Hidden && parent != w.HiddenInactive;
                var (id, name) = (w.SkillOf[parent], (await RowsAsync(w, parent)).Skill.Name);
                foreach (var tool in new[] { "get", "update", "delete" })
                    foreach (var by in new[] { "id", "name" })
                    {
                        if (reachable && (tool, by) is ("delete", "id")) continue; // deleted once, by name, below
                        await using var db = pg.NewContext();
                        object args = by == "id" ? new { skill_id = id.ToString(), priority = 7 } : new { name, priority = 7 };
                        if (tool != "update") args = by == "id" ? new { skill_id = id.ToString() } : new { name };
                        var answer = await Tool(db, admin, tool, args);
                        var row = (await RowsAsync(w, parent)).Skill;
                        if (!reachable)
                        {
                            Assert.Equal("skill not found (pass a valid skill_id or name)", answer.GetProperty("error").GetString());
                            Assert.Equal(100, row.Priority);
                            Assert.True(row.IsActive);
                            continue;
                        }
                        Assert.False(answer.TryGetProperty("error", out _), answer.GetRawText());
                        if (tool == "update") Assert.Equal(7, row.Priority);
                        if (tool == "delete") Assert.False(row.IsActive);
                    }
            }
        }
        finally
        {
            await DropAsync(w);
        }
    }

    // The caller-aware reloads translate and decide on Npgsql: the REST executor's spec and integration, the MCP
    // lookup by name, the gated MCP load, and the credential binding of an approval (with an owner and without).
    [PostgresFact]
    public async Task The_reloads_carry_the_callers_visibility_on_postgres()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var me = Kit.NewUser("operator");
        var visible = HubRow("visible-" + tag, ConnectionVisibility.Shared, Guid.NewGuid());
        var hidden = HubRow("hidden-" + tag, ConnectionVisibility.OwnerOnly, Guid.NewGuid());
        McpServer Server(string name, string visibility, Guid? owner, string origin) => new()
        {
            McpServerId = Guid.NewGuid(), Name = name, Url = "https://" + name + ".example.test/mcp", IsActive = true, Enabled = true, Origin = origin,
            OwnerUserId = owner, Visibility = visibility, Status = Data.Models.Integration.StatusHealthy, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        var shownServer = Server("srv-" + tag, ConnectionVisibility.Shared, Guid.NewGuid(), ConnectionOrigin.Hub);
        var legacyServer = Server("legacy-" + tag, ConnectionVisibility.Shared, null, ConnectionOrigin.Legacy);
        var hiddenServer = Server("secret-" + tag, ConnectionVisibility.OwnerOnly, Guid.NewGuid(), ConnectionOrigin.Hub);
        try
        {
            await using (var db = pg.NewContext())
            {
                db.Integrations.AddRange(visible, hidden);
                db.AiApiSpecs.AddRange(SpecRow("rest-visible-" + tag, visible.IntegrationId), SpecRow("rest-hidden-" + tag, hidden.IntegrationId));
                db.McpServers.AddRange(shownServer, legacyServer, hiddenServer);
                foreach (var s in new[] { shownServer, hiddenServer })
                    db.McpTools.Add(new McpTool { McpToolId = Guid.NewGuid(), McpServerId = s.McpServerId, Name = "list_vms", Enabled = true, IsActive = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
                await db.SaveChangesAsync();
            }
            await using (var db = pg.NewContext())
            {
                // The hub path: the operation as the gate checked it, on the integration the gate allowed.
                async Task<Services.Ai.RestExecutor.RestExecutionResult> Run(string api, Guid integrationId, ReloadVisibilityTests.OkHttp http)
                {
                    var index = new OneApiIndex(api);
                    var gated = new Services.Ai.RestExecutor.CheckedOperation(integrationId, ToolCallGate.OperationToolSha256(index.All().Single()));
                    return await ReloadVisibilityTests.Executor(db, me, index, new(), http, new())
                        .ExecuteGatedAsync(gated, "get_" + api, System.Text.Json.JsonDocument.Parse("{}").RootElement, System.Text.Json.JsonDocument.Parse("{}").RootElement,
                            System.Text.Json.JsonDocument.Parse("null").RootElement, null, default);
                }
                var http = new ReloadVisibilityTests.OkHttp();
                Assert.True((await Run("rest-visible-" + tag, visible.IntegrationId, http)).Success);
                Assert.Equal(1, http.Requests);
                var refused = await Run("rest-hidden-" + tag, hidden.IntegrationId, http);
                Assert.Equal($"operation 'get_rest-hidden-{tag}' not found", refused.Error);
                Assert.Equal(1, http.Requests);

                Assert.Equal(shownServer.McpServerId, (await ConnectionVisibilityFilters.LookupMcpServerAsync(db, me, shownServer.Name, default)).Server!.McpServerId);
                Assert.Equal(legacyServer.McpServerId, (await ConnectionVisibilityFilters.LookupMcpServerAsync(db, null, legacyServer.Name, default)).Server!.McpServerId);

                var transport = new ReloadVisibilityTests.Transport();
                var service = new Services.Mcp.McpServerService(db, transport, Microsoft.Extensions.Logging.Abstractions.NullLogger<Services.Mcp.McpServerService>.Instance);
                var args = System.Text.Json.JsonDocument.Parse("{}").RootElement;
                Assert.NotNull(await service.CallGatedAsync(new Services.Mcp.McpCallScope(shownServer.McpServerId, shownServer.Name, me), "list_vms", args, default));
                Assert.Null(await service.CallGatedAsync(new Services.Mcp.McpCallScope(hiddenServer.McpServerId, hiddenServer.Name, me), "list_vms", args, default));
                Assert.Equal(1, transport.Calls);

                var gate = ReloadVisibilityTests.RealGate(db, me, new OneApiIndex("none"));
                var shownCall = (await gate.ResolveMcpAsync(shownServer, "list_vms", args, default))!;
                var hiddenCall = (await gate.ResolveMcpAsync(hiddenServer, "list_vms", args, default))!;
                Assert.NotNull(await gate.CredentialBindingAsync(shownCall, default));
                Assert.Null(await gate.CredentialBindingAsync(hiddenCall, default));
            }
        }
        finally
        {
            await using var db = pg.NewContext();
            db.McpTools.RemoveRange(await db.McpTools.Where(t => t.McpServerId == shownServer.McpServerId || t.McpServerId == hiddenServer.McpServerId).ToListAsync());
            db.McpServers.RemoveRange(await db.McpServers.Where(x => x.Name.EndsWith(tag)).ToListAsync());
            db.AiApiSpecs.RemoveRange(await db.AiApiSpecs.Where(x => x.Api.EndsWith(tag)).ToListAsync());
            db.Integrations.RemoveRange(await db.Integrations.Where(i => i.Name.EndsWith(tag)).ToListAsync());
            await db.SaveChangesAsync();
        }
    }

    // The credential reads below the call, on the relational provider: the MCP connection factory's linked credential
    // and the integration auth applier's are read through their connection as it is now (live, visible to the
    // caller, still linked), and the approval binding reads a credential's fields and an operation's spec (bound
    // to the connection) the same way. Someone else's owner-only connection, linked to the same credential, is a
    // missing one.
    [PostgresFact]
    public async Task The_credential_reads_go_through_the_callers_live_connection_on_postgres()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var me = Kit.NewUser("operator");
        var credential = new Credential
        {
            CredentialId = Guid.NewGuid(), Name = "cred-" + tag, Type = "token", AuthMethod = Credential.AuthMethodToken, EncryptedToken = [1, 2, 3],
            IsActive = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        var visible = HubRow("visible-" + tag, ConnectionVisibility.Shared, Guid.NewGuid());
        var hidden = HubRow("hidden-" + tag, ConnectionVisibility.OwnerOnly, Guid.NewGuid());
        visible.AuthCredentialId = hidden.AuthCredentialId = credential.CredentialId;
        visible.AuthConfig = hidden.AuthConfig = """{"method":"bearer"}""";
        McpServer Server(string name, string visibility) => new()
        {
            McpServerId = Guid.NewGuid(), Name = name, Url = "https://" + name + ".example.test/mcp", IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub,
            OwnerUserId = Guid.NewGuid(), Visibility = visibility, AuthType = McpServer.AuthBearer, AuthCredentialId = credential.CredentialId,
            Status = Data.Models.Integration.StatusHealthy, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        var shownServer = Server("srv-" + tag, ConnectionVisibility.Shared);
        var hiddenServer = Server("secret-" + tag, ConnectionVisibility.OwnerOnly);
        try
        {
            await using (var db = pg.NewContext())
            {
                db.Credentials.Add(credential);
                db.Integrations.AddRange(visible, hidden);
                db.AiApiSpecs.Add(SpecRow("rest-visible-" + tag, visible.IntegrationId));
                db.McpServers.AddRange(shownServer, hiddenServer);
                foreach (var s in new[] { shownServer, hiddenServer })
                    db.McpTools.Add(new McpTool { McpToolId = Guid.NewGuid(), McpServerId = s.McpServerId, Name = "list_vms", Enabled = true, IsActive = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
                await db.SaveChangesAsync();
            }
            await using (var db = pg.NewContext())
            {
                var protector = new CredentialReloadTests.CountingProtector();
                var factory = new Services.Mcp.McpConnectionFactory(protector, new RedirectRefusalMappingTests.AllowAllGuard(), new CredentialReloadTests.CountingTokens(), db,
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<Services.Mcp.McpConnectionFactory>.Instance);
                var connection = await factory.CreateAsync(shownServer, new Services.Mcp.McpCallScope(shownServer.McpServerId, shownServer.Name, me), default);
                Assert.StartsWith("Bearer ", connection.Headers["Authorization"]);
                var decrypts = protector.Decrypts;
                await Assert.ThrowsAsync<ConnectionGoneException>(() =>
                    factory.CreateAsync(hiddenServer, new Services.Mcp.McpCallScope(hiddenServer.McpServerId, hiddenServer.Name, me), default));
                Assert.Equal(decrypts, protector.Decrypts);

                var applier = new Services.Integration.IntegrationAuthApplier(new RedirectRefusalMappingTests.PassthroughSecrets(),
                    new CredentialReloadTests.NoIntegrationOAuth(), db, protector, me,
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<Services.Integration.IntegrationAuthApplier>.Instance);
                using var shown = new HttpRequestMessage(HttpMethod.Get, "https://visible.example.test/");
                await applier.ApplyAsync(shown, visible, default);
                Assert.Equal("Bearer", shown.Headers.Authorization?.Scheme);
                decrypts = protector.Decrypts;
                using var refused = new HttpRequestMessage(HttpMethod.Get, "https://hidden.example.test/");
                await Assert.ThrowsAsync<ConnectionGoneException>(() => applier.ApplyAsync(refused, hidden, default));
                Assert.Equal(decrypts, protector.Decrypts);
                Assert.Null(refused.Headers.Authorization);

                var args = System.Text.Json.JsonDocument.Parse("{}").RootElement;
                var gate = ReloadVisibilityTests.RealGate(db, me, new OneApiIndex("rest-visible-" + tag));
                var mcpCall = (await gate.ResolveMcpAsync(shownServer, "list_vms", args, default))!;
                Assert.NotNull(await gate.CredentialBindingAsync(mcpCall, default));
                var operationCall = (await gate.ResolveOperationAsync("get_rest-visible-" + tag, null, args, default))!;
                Assert.NotNull(await gate.CredentialBindingAsync(operationCall, default));
                var hiddenCall = (await gate.ResolveMcpAsync(hiddenServer, "list_vms", args, default))!;
                Assert.Null(await gate.CredentialBindingAsync(hiddenCall, default));
            }
        }
        finally
        {
            await using var db = pg.NewContext();
            db.McpTools.RemoveRange(await db.McpTools.Where(t => t.McpServerId == shownServer.McpServerId || t.McpServerId == hiddenServer.McpServerId).ToListAsync());
            db.McpServers.RemoveRange(await db.McpServers.Where(x => x.Name.EndsWith(tag)).ToListAsync());
            db.AiApiSpecs.RemoveRange(await db.AiApiSpecs.Where(x => x.Api.EndsWith(tag)).ToListAsync());
            db.Integrations.RemoveRange(await db.Integrations.Where(i => i.Name.EndsWith(tag)).ToListAsync());
            db.Credentials.RemoveRange(await db.Credentials.Where(c => c.Name.EndsWith(tag)).ToListAsync());
            await db.SaveChangesAsync();
        }
    }

    // ── the audit trail's visibility rule, as Postgres runs it ─────────────

    // Rows keyed by someone else's owner-only hub connection (a deleted one included) or by what it holds are left out
    // for another admin by the rule's SQL, on the rule itself, the audit API's list (its total counted after it) and the
    // chat list; rows with no entity id and rows about a shared connection stay.
    [PostgresFact]
    public async Task The_audit_trail_leaves_out_rows_about_a_hidden_connection_and_keeps_unkeyed_ones()
    {
        var owner = Kit.NewUser("admin");
        var other = Kit.NewUser("admin");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var probe = "probe_" + tag;
        Data.Models.Integration Integration(string name, string visibility, Guid ownerId)
        {
            var row = new Data.Models.Integration
            {
                IntegrationId = Guid.NewGuid(), Name = name + tag, Slug = name + tag, Type = "generic", BaseUrl = "https://x.example.test",
                IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = ownerId, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            row.Visibility = visibility;
            return row;
        }
        var hidden = Integration("hidden", ConnectionVisibility.OwnerOnly, owner.UserId);
        var shared = Integration("shared", ConnectionVisibility.Shared, Guid.NewGuid());
        var retiredServer = new McpServer
        {
            McpServerId = Guid.NewGuid(), Name = "retired" + tag, Transport = McpServer.TransportHttp, Url = "https://mcp.example.test",
            IsActive = false, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = owner.UserId, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        retiredServer.Visibility = ConnectionVisibility.OwnerOnly;
        var skill = new AiPromptSkill
        {
            AiPromptSkillId = Guid.NewGuid(), Name = "skill" + tag, Content = "# x", IntegrationId = hidden.IntegrationId, IsActive = false,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        try
        {
            await using (var db = pg.NewContext())
            {
                db.Integrations.AddRange(hidden, shared);
                db.McpServers.Add(retiredServer);
                db.AiPromptSkills.Add(skill);
                await db.SaveChangesAsync();
                foreach (var id in new Guid?[] { hidden.IntegrationId, retiredServer.McpServerId, skill.AiPromptSkillId, shared.IntegrationId, null })
                    await Kit.Audit(db, owner).LogRequiredAsync(probe, id, "update", new { tag });
            }

            await using var read = pg.NewContext();
            async Task<List<Guid?>> RuleAsync(Services.Identity.ICurrentUser user) =>
                await (await read.AuditEvents.AsNoTracking().VisibleToAsync(read, user, default))
                    .Where(e => e.EntityType == probe).OrderBy(e => e.Sequence).Select(e => e.EntityId).ToListAsync();
            var expected = new Guid?[] { shared.IntegrationId, null };
            Assert.Equal(expected, await RuleAsync(other));
            Assert.Equal(new Guid?[] { hidden.IntegrationId, retiredServer.McpServerId, skill.AiPromptSkillId, shared.IntegrationId, null },
                await RuleAsync(owner));

            var http = new Controllers.AuditController(read, other, new EntityRestoreService(read, other), Kit.Audit(read, other));
            var page = Assert.IsType<Data.DTos.ListResponse<Data.DTos.Audit.AuditEventSummary>>(
                Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>((await http.Get(entityType: probe, limit: 200)).Result).Value);
            Assert.Equal(2, page.Total);
            Assert.Equal(Enumerable.Reverse(expected), page.Items.Select(e => e.EntityId));

            var chat = await new Services.Ai.Tools.Handlers.ListAuditEventsHandler(read, other).ExecuteAsync(
                System.Text.Json.JsonSerializer.SerializeToElement(new { entity_type = probe, limit = 100 }), default);
            Assert.Equal(2, chat.GetProperty("count").GetInt32());
        }
        finally
        {
            await using var db = pg.NewContext();
            db.AiPromptSkills.RemoveRange(await db.AiPromptSkills.Where(s => s.Name.EndsWith(tag)).ToListAsync());
            db.McpServers.RemoveRange(await db.McpServers.Where(s => s.Name.EndsWith(tag)).ToListAsync());
            db.Integrations.RemoveRange(await db.Integrations.Where(i => i.Name.EndsWith(tag)).ToListAsync());
            await db.SaveChangesAsync();
        }
    }
}

// Going down from Phase26 while a name is shared across audiences: on its own database, because the
// rows that make it fail have to stay while it is tried.
public sealed class ConnectionUniquenessDownPostgresTests(PostgresDatabase pg) : IClassFixture<PostgresDatabase>
{
    private const string Phase25 = "20261206230903_Phase25_HybridP1AdminBaseline";
    private const string Phase26 = "20261209090000_Phase26_HybridP1ConnectionUniqueness";
    private static readonly string[] Indexes =
    [
        "IX_integrations_Name", "IX_integrations_OwnerUserId_Name", "IX_integrations_Slug", "IX_integrations_OwnerUserId_Slug",
        "IX_mcp_servers_Name", "IX_mcp_servers_OwnerUserId_Name",
    ];
    private static readonly string[] Checks = ["CK_integrations_owner_only_has_owner", "CK_mcp_servers_owner_only_has_owner"];

    private async Task<(int Indexes, int Checks, string? FilterName)> SchemaAsync()
    {
        await using var conn = new NpgsqlConnection(pg.ConnectionString);
        await conn.OpenAsync();
        await using var ix = new NpgsqlCommand("SELECT count(*) FROM pg_indexes WHERE indexname = ANY(@n)", conn);
        ix.Parameters.AddWithValue("n", Indexes);
        await using var ck = new NpgsqlCommand("SELECT count(*) FROM pg_constraint WHERE conname = ANY(@n)", conn);
        ck.Parameters.AddWithValue("n", Checks);
        await using var def = new NpgsqlCommand("SELECT indexdef FROM pg_indexes WHERE indexname = 'IX_integrations_Name'", conn);
        return ((int)(long)(await ix.ExecuteScalarAsync())!, (int)(long)(await ck.ExecuteScalarAsync())!, (string?)await def.ExecuteScalarAsync());
    }

    [PostgresFact]
    public async Task Going_down_with_a_name_shared_across_audiences_fails_changes_nothing_and_succeeds_once_it_is_gone()
    {
        var privateId = Guid.NewGuid();
        await using (var db = pg.NewContext())
        {
            db.Integrations.Add(new Data.Models.Integration
            {
                IntegrationId = Guid.NewGuid(), Name = "Dup", Slug = "dup", Type = "generic", BaseUrl = "https://a.example.test", IsActive = true,
                Enabled = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            db.Integrations.Add(new Data.Models.Integration
            {
                IntegrationId = privateId, Name = "Dup", Slug = "dup", Type = "generic", BaseUrl = "https://b.example.test", IsActive = true, Enabled = true,
                Origin = ConnectionOrigin.Hub, OwnerUserId = Guid.NewGuid(), Visibility = ConnectionVisibility.OwnerOnly,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        var before = await SchemaAsync();
        Assert.Equal((6, 2), (before.Indexes, before.Checks));

        await using (var db = pg.NewContext())
        {
            var migrator = db.GetService<IMigrator>();
            await Assert.ThrowsAsync<Npgsql.PostgresException>(() => migrator.MigrateAsync(Phase25));
            Assert.Equal(Phase26, (await db.Database.GetAppliedMigrationsAsync()).Last());
        }
        // Rolled back as one: every Phase26 index (the filtered one as it was) and both checks are there.
        Assert.Equal(before, await SchemaAsync());

        await using (var db = pg.NewContext())
        {
            db.Integrations.Remove(await db.Integrations.SingleAsync(i => i.IntegrationId == privateId));
            await db.SaveChangesAsync();
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(Phase25);
            Assert.Equal(Phase25, (await db.Database.GetAppliedMigrationsAsync()).Last());
            Assert.Equal((0, 0), ((await SchemaAsync()).Indexes - 3, (await SchemaAsync()).Checks));
            await migrator.MigrateAsync(Phase26);
            Assert.Equal(Phase26, (await db.Database.GetAppliedMigrationsAsync()).Last());
        }
        Assert.Equal(before, await SchemaAsync());
    }

    // Up holds for existing data: a live owner-only hub row with no owner (nobody could see or use it) is
    // deactivated, then the check is added; the row stays, out of every live index.
    [PostgresFact]
    public async Task Going_up_deactivates_an_ownerless_owner_only_row_instead_of_failing()
    {
        var ownerless = Guid.NewGuid();
        await using (var db = pg.NewContext())
        {
            await db.GetService<IMigrator>().MigrateAsync(Phase25);
            db.Integrations.Add(new Data.Models.Integration
            {
                IntegrationId = ownerless, Name = "Ownerless", Slug = "ownerless", Type = "generic", BaseUrl = "https://x.example.test", IsActive = true,
                Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = null, Visibility = ConnectionVisibility.OwnerOnly,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
            await db.GetService<IMigrator>().MigrateAsync(Phase26);
            Assert.Equal(Phase26, (await db.Database.GetAppliedMigrationsAsync()).Last());
        }
        await using (var db = pg.NewContext())
        {
            var row = await db.Integrations.AsNoTracking().SingleAsync(i => i.IntegrationId == ownerless);
            Assert.False(row.IsActive);
            Assert.Null(row.OwnerUserId);
            db.Integrations.Remove(await db.Integrations.SingleAsync(i => i.IntegrationId == ownerless));
            await db.SaveChangesAsync();
        }
        Assert.Equal((6, 2), ((await SchemaAsync()).Indexes, (await SchemaAsync()).Checks));
    }
}
