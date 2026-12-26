using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Observability;

namespace nashira_backend.Services.Audit;

// Writes hash-chained AuditEvent rows. A single semaphore serializes writes
// so Sequence + PrevHash stay consistent (single-process; a multi-replica
// deployment needs a distributed lock or a DB sequence — see Phase 5.5).
/// <summary>
/// An audit logger that can commit a database change and its required audit row as one unit, with the
/// chain's lock held until the commit: a row appended inside a transaction that commits after the lock
/// is released would let the next writer take the same sequence number.
/// </summary>
public interface ITransactionalAuditLogger : IAuditLogger
{
    /// <summary>
    /// Runs <paramref name="change"/> and, when it returns an audit body (non-null), appends the required
    /// row and commits both; when it returns null nothing is committed. Throws when either fails, with
    /// nothing committed. True when committed.
    /// </summary>
    Task<bool> LogRequiredWithChangeAsync(Func<CancellationToken, Task<object?>> change, string entityType, Guid? entityId,
        string action, CancellationToken ct);

    /// <summary>
    /// The same, for a change that knows what it replaced: <paramref name="change"/> returns the row's before and after
    /// (read and written inside the transaction), or null to commit nothing.
    /// </summary>
    Task<bool> LogRequiredWithChangeDiffAsync(Func<CancellationToken, Task<AuditChange?>> change, string entityType,
        Guid? entityId, string action, CancellationToken ct);
}

/// <summary>The before and after of a required audit row written with its change.</summary>
public sealed record AuditChange(object? Before, object After);

public sealed class AuditLogger : ITransactionalAuditLogger
{
    // Serializes chain appends process-wide: Sequence and PrevHash must be read
    // and written atomically or two concurrent writes would fork the chain.
    private static readonly SemaphoreSlim Gate = new(1, 1);

    // How long a change-with-audit may wait for the chain's lock, and for a row lock inside its change. The change runs
    // while the process-wide chain lock is held, so a change blocked on a row lock would hold every audit write behind
    // it; and a path that took a row lock before auditing would deadlock with it. Bounded waits turn both into a
    // failure the caller already handles (a required audit that fails refuses the action).
    internal static TimeSpan ChangeLockTimeout { get; set; } = TimeSpan.FromSeconds(30);
    private const string RowLockTimeoutSql = "SET LOCAL lock_timeout = '10s'";

    // Tests only (null in production, so nothing runs): called with the writer's own context just before it
    // waits for the chain's lock, when it starts and stops waiting for it (only while someone else holds it),
    // and once it has read the chain's last sequence (holding the lock). The context says which writer it is,
    // so a test can order exactly its own writers and ignore every other audit write in the process.
    internal static Action<AppDbContext>? BeforeChainLock;
    internal static Action<AppDbContext, bool>? WaitingForChainChanged;
    internal static Action<AppDbContext>? ChainSequenceRead;

    private readonly AppDbContext _db;
    private readonly ICurrentUser _user;
    private readonly IHttpContextAccessor _http;
    private readonly ILogger<AuditLogger> _logger;

    public AuditLogger(AppDbContext db, ICurrentUser user, IHttpContextAccessor http, ILogger<AuditLogger> logger)
    {
        _db = db;
        _user = user;
        _http = http;
        _logger = logger;
    }

    public async Task LogAsync(
        string entityType, Guid? entityId, string action,
        object? before = null, object? after = null, CancellationToken ct = default)
        => await WriteAsync(entityType, entityId, action, before, after, false, ct);

    public Task LogRequiredAsync(string entityType, Guid? entityId, string action,
        object? after = null, CancellationToken ct = default) =>
        WriteAsync(entityType, entityId, action, null, after, true, ct);

    public Task<bool> LogRequiredWithChangeAsync(Func<CancellationToken, Task<object?>> change, string entityType,
        Guid? entityId, string action, CancellationToken ct) =>
        CommitWithChangeAsync(async token => await change(token) is { } after ? new AuditChange(null, after) : null,
            entityType, entityId, action, ct);

    public Task<bool> LogRequiredWithChangeDiffAsync(Func<CancellationToken, Task<AuditChange?>> change, string entityType,
        Guid? entityId, string action, CancellationToken ct) =>
        CommitWithChangeAsync(change, entityType, entityId, action, ct);

    private async Task<bool> CommitWithChangeAsync(Func<CancellationToken, Task<AuditChange?>> change, string entityType,
        Guid? entityId, string action, CancellationToken ct)
    {
        var userId = _user.IsAuthenticated ? _user.UserId : (Guid?)null;
        var actor = _user.IsAuthenticated
            ? (string.IsNullOrWhiteSpace(_user.Username) ? null : _user.Username)
            : AuditActor.Current;
        var ctx = _http.HttpContext;

        if (!await Gate.WaitAsync(ChangeLockTimeout, ct))
        {
            _logger.LogError("audit.write.lock_timeout entity_type={EntityType} entity_id={EntityId} action={Action}",
                entityType, entityId, action);
            throw new TimeoutException("the audit trail is busy; the action was not taken");
        }
        AuditEvent? row = null;
        try
        {
            // The change, the row and the commit all happen while the chain is locked.
            await using var tx = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync(ct) : null;
            // A row lock the change waits for is bounded too (PostgreSQL only; other providers have no such setting).
            if (tx is not null && _db.Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true)
                await _db.Database.ExecuteSqlRawAsync(RowLockTimeoutSql, ct);
            var diff = await change(ct);
            if (diff is null) return false;
            var at = AuditChain.ToStorageResolution(DateTime.UtcNow);
            row = await StageRowAsync(userId, actor, ctx, at, entityType, entityId, action, Serialize(diff.Before),
                Serialize(diff.After), ct);
            await _db.SaveChangesAsync(ct);
            if (tx is not null) await tx.CommitAsync(ct);
            return true;
        }
        catch (Exception ex)
        {
            // Required: nothing was committed, nothing stays staged, and the caller hears about it.
            if (row is not null) _db.Entry(row).State = EntityState.Detached;
            if (ex is not OperationCanceledException)
                _logger.LogError(ex, "audit.write.failed entity_type={EntityType} entity_id={EntityId} action={Action} actor={Actor}",
                    entityType, entityId, action, actor);
            throw;
        }
        finally
        {
            Gate.Release();
        }
    }

    // Builds the next row of the chain and stages it; the caller holds the lock and saves.
    private async Task<AuditEvent> StageRowAsync(Guid? userId, string? actor, HttpContext? ctx, DateTime at,
        string entityType, Guid? entityId, string action, string? beforeJson, string? afterJson, CancellationToken ct)
    {
        var last = await _db.AuditEvents.AsNoTracking()
            .OrderByDescending(a => a.Sequence)
            .Select(a => new { a.Sequence, a.Hash })
            .FirstOrDefaultAsync(ct);

        ChainSequenceRead?.Invoke(_db);
        var sequence = (last?.Sequence ?? 0) + 1;
        var prevHash = last?.Hash;
        var hash = AuditChain.ComputeHash(
            sequence, prevHash, userId, actor, entityType, entityId, action,
            beforeJson, afterJson, at);

        var row = new AuditEvent
        {
            AuditEventId = Guid.NewGuid(),
            Sequence = sequence,
            UserId = userId,
            Actor = actor,
            HashVersion = AuditHashVersion.Current,
            EntityType = entityType,
            EntityId = entityId,
            Action = action,
            BeforeJson = beforeJson,
            AfterJson = afterJson,
            Ip = ClientIp.Resolve(ctx),
            UserAgent = ctx?.Request.Headers.UserAgent.ToString(),
            RequestId = ctx?.TraceIdentifier,
            At = at,
            PrevHash = prevHash,
            Hash = hash,
        };
        _db.AuditEvents.Add(row);
        return row;
    }

    private async Task WriteAsync(string entityType, Guid? entityId, string action,
        object? before, object? after, bool required, CancellationToken ct)
    {
        var userId = _user.IsAuthenticated ? _user.UserId : (Guid?)null;
        // The username when someone is signed in; otherwise whatever synthetic
        // identity the background path bound. Null only when neither applies, which
        // is a code path that forgot to say who it was.
        var actor = _user.IsAuthenticated
            ? (string.IsNullOrWhiteSpace(_user.Username) ? null : _user.Username)
            : AuditActor.Current;
        var ctx = _http.HttpContext;
        var beforeJson = Serialize(before);
        var afterJson = Serialize(after);

        // Rounded down to what the timestamp column can hold, so the row in memory and the
        // row that comes back out of the database carry the same instant — and therefore
        // the same hash.
        var at = AuditChain.ToStorageResolution(DateTime.UtcNow);

        BeforeChainLock?.Invoke(_db);
        var acquiring = Gate.WaitAsync(ct);
        if (!acquiring.IsCompleted)
        {
            // Reported only while the lock is actually held by someone else.
            WaitingForChainChanged?.Invoke(_db, true);
            try
            {
                await acquiring;
            }
            finally
            {
                WaitingForChainChanged?.Invoke(_db, false);
            }
        }
        else
        {
            await acquiring;
        }
        // Declared outside the try so the catch can detach it. Null until it is built,
        // which is also how the catch knows whether anything reached the tracker.
        AuditEvent? row = null;
        try
        {
            row = await StageRowAsync(userId, actor, ctx, at, entityType, entityId, action, beforeJson, afterJson, ct);
            await _db.SaveChangesAsync(ct);
        }
        // Cancellation is excluded deliberately: a client disconnecting mid-request, or
        // the host shutting down, is not a hole in the trail and must not fire the alarm
        // that says one exists.
        catch (OperationCanceledException)
        {
            // Cancelled mid-write: the row never reached the database, so it leaves the shared change
            // tracker too, or a later save in the same scope would write it (with a stale sequence).
            if (row is not null) _db.Entry(row).State = EntityState.Detached;
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Swallowed, matching AuditMutationFilter's policy — the two must agree,
            // because they are two halves of the same trail.
            //
            // Ordinary callers write AFTER committing their mutation, so rethrowing
            // answered a request that had already taken effect with a 500: the client
            // retries, the change lands twice, and the trail is still missing the first
            // one. Losing the row is bad; lying about whether the change happened is
            // worse. Required callers instead stage the mutation in this same
            // context before calling us; this SaveChanges commits both atomically
            // and a failure must propagate to prevent a later unaudited save.
            //
            // Error level precisely so it can be alerted on — it means the trail has a
            // hole, and the chain detects a MODIFIED row, never a missing one.
            _logger.LogError(ex,
                "audit.write.failed entity_type={EntityType} entity_id={EntityId} action={Action} actor={Actor}",
                entityType, entityId, action, actor);

            // Detaching is the load-bearing part of swallowing at all.
            //
            // EF only accepts changes on success, so a failed row stays `Added` in a
            // change tracker shared by everything in the request scope. The next
            // LogAsync — WorkflowRunService writes one per node — would re-read the same
            // MAX(Sequence), pick the same number, and try to insert BOTH rows, colliding
            // on the unique index every time: one transient failure becomes the
            // guaranteed loss of every remaining row. Worse, the caller's own later
            // SaveChangesAsync would throw on the same stale insert, taking an unrelated
            // write down with it.
            if (row is not null) _db.Entry(row).State = EntityState.Detached;
            if (required) throw;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static string? Serialize(object? value) =>
        value is null ? null : JsonSerializer.Serialize(value);
}
