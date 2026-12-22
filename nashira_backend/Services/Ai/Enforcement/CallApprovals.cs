using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Exceptions;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Identity;

namespace nashira_backend.Services.Ai.Enforcement;

/// <summary>How long an exact-call approval may be used.</summary>
public static class ApprovalTtl
{
    /// <summary>A chat approval: ten minutes.</summary>
    public static readonly TimeSpan Chat = TimeSpan.FromMinutes(10);

    /// <summary>A workflow step held for approval (the holding itself comes with workflow approvals): one hour.</summary>
    public static readonly TimeSpan WorkflowHeld = TimeSpan.FromHours(1);
}

/// <summary>What the client is given for an approval: an id, and what it is being asked to approve.</summary>
public sealed record ApprovalTicket(
    Guid ApprovalId, string ConnectionName, string ToolName, string Tier, string? HintTier, DateTime ExpiresAt,
    string RedactedArgsPreview, string? ConfirmText);

/// <summary>Everything an approval is bound to, re-derived from the call being executed.</summary>
public sealed record ApprovalBinding(
    Guid RequesterUserId, Guid? ConversationId, Guid? RunId, int? StepSeq, string ConnectionKind, Guid ConnectionId,
    string? CredentialBindingId, string ToolName, string ToolSha256, string ArgsSha256, string Tier);

/// <summary>
/// Exact-call approvals. A pending row is minted for one call; the requester decides it (and, for a
/// destructive call on a shared connection, only a requester who is an admin, typing the
/// confirmation text); the call consumes it once, atomically, and only when every bound field is
/// the same for the call being executed. The client holds only the id. Every step is a required
/// audit row; a refusal of any kind authorizes nothing.
/// </summary>
public sealed class CallApprovalService
{
    public const string NotPendingCode = "approval_not_pending";
    public const string ExpiredCode = "approval_expired";
    public const string ConfirmMismatchCode = "confirm_text_mismatch";
    public const string RequiresAdminCode = "approval_requires_admin";

    private readonly AppDbContext _db;
    private readonly ICurrentUser _user;
    private readonly IAuditLogger _audit;
    private readonly TimeProvider _clock;

    public CallApprovalService(AppDbContext db, ICurrentUser user, IAuditLogger audit, TimeProvider clock)
    {
        _db = db;
        _user = user;
        _audit = audit;
        _clock = clock;
    }

    public DateTime Now => _clock.GetUtcNow().UtcDateTime;

    /// <summary>The text a destructive call's approver has to type: the tool's own name.</summary>
    public static string ConfirmTextFor(string toolName) => toolName;

    public static string Sha256(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>Stages a pending approval and its required audit row; both are saved together.</summary>
    public async Task<ApprovalTicket> MintAsync(
        ApprovalBinding b, string connectionName, string? hintTier, string redactedPreview, TimeSpan ttl, CancellationToken ct)
    {
        var row = new CallApproval
        {
            ApprovalId = Guid.NewGuid(), RequesterUserId = b.RequesterUserId, ConversationId = b.ConversationId,
            RunId = b.RunId, StepSeq = b.StepSeq, ConnectionKind = b.ConnectionKind, ConnectionId = b.ConnectionId,
            CredentialBindingId = b.CredentialBindingId, ToolName = b.ToolName, ToolSha256 = b.ToolSha256,
            ArgsSha256 = b.ArgsSha256, Tier = b.Tier, RedactedArgsPreview = redactedPreview,
            CreatedAt = Now, ExpiresAt = Now + ttl, Status = CallApprovalStatus.Pending,
        };
        _db.CallApprovals.Add(row);
        try
        {
            await _audit.LogRequiredAsync(HybridAuditEvents.Approval.EntityType, row.ApprovalId, HybridAuditEvents.Approval.Requested,
                AuditBody(row), ct);
        }
        catch
        {
            _db.Entry(row).State = EntityState.Detached;
            throw;
        }
        return new ApprovalTicket(row.ApprovalId, connectionName, row.ToolName, row.Tier, hintTier, row.ExpiresAt, redactedPreview,
            row.Tier == ToolRiskTier.Destructive ? ConfirmTextFor(row.ToolName) : null);
    }

    /// <summary>
    /// The requester approves or denies a pending approval. Anyone else is told it does not exist (and
    /// the attempt is recorded). A destructive call on anything but an owner-only connection can be
    /// approved only by a requester who is an admin, and only with the confirmation text typed exactly.
    /// The change itself is one conditional update from pending: two decisions racing cannot both
    /// apply, and a decided, consumed or expired approval cannot be decided again.
    /// </summary>
    public async Task<CallApproval> DecideAsync(Guid approvalId, bool approve, string? confirmText, CancellationToken ct)
    {
        if (!_user.IsAuthenticated) throw new NotFoundException("approval not found");
        var row = await _db.CallApprovals.AsNoTracking().FirstOrDefaultAsync(a => a.ApprovalId == approvalId, ct);
        if (row is null) throw new NotFoundException("approval not found");
        // A principal acting for others (a run's loopback token) is not the requester, whatever id it names.
        if (_user.ActsForOthers || row.RequesterUserId != _user.UserId)
        {
            await RefusalAuditAsync(row, HybridAuditEvents.Approval.Mismatch, "other_requester", ct);
            throw new NotFoundException("approval not found");
        }
        var connection = await ConnectionAccess.FindAsync(_db, row.ConnectionId, ct);
        if (connection is null || !connection.IsHub || connection.Kind != row.ConnectionKind || !ConnectionAccess.CanUse(connection, _user))
            throw new NotFoundException("approval not found");

        if (row.Status != CallApprovalStatus.Pending || row.ConsumedAt is not null)
        {
            await RefusalAuditAsync(row, HybridAuditEvents.Approval.Mismatch, NotPendingCode, ct);
            throw new ValidationException("this approval was already decided", NotPendingCode);
        }
        if (row.ExpiresAt <= Now) await ExpireAsync(row, ct);

        string? confirmSha = null;
        if (approve && row.Tier == ToolRiskTier.Destructive)
        {
            if (connection.Visibility != ConnectionVisibility.OwnerOnly && !ConnectionAccess.IsAdmin(_user))
            {
                await RefusalAuditAsync(row, HybridAuditEvents.Approval.Mismatch, RequiresAdminCode, ct);
                throw new ForbiddenException("a destructive call on a shared connection must be approved by an administrator", RequiresAdminCode);
            }
            if (!string.Equals(confirmText, ConfirmTextFor(row.ToolName), StringComparison.Ordinal))
            {
                await RefusalAuditAsync(row, HybridAuditEvents.Approval.Mismatch, ConfirmMismatchCode, ct);
                throw new ValidationException("type the tool name exactly to approve a destructive call", ConfirmMismatchCode);
            }
            confirmSha = Sha256(confirmText!);
        }

        var status = approve ? CallApprovalStatus.Approved : CallApprovalStatus.Denied;
        switch (await TransitionAsync(row, status, _user.UserId, confirmSha,
                    approve ? HybridAuditEvents.Approval.Approved : HybridAuditEvents.Approval.Denied, ct))
        {
            case Transition.Done:
                return await _db.CallApprovals.AsNoTracking().SingleAsync(a => a.ApprovalId == approvalId, ct);
            case Transition.Expired:
                // It expired while the decision waited (by either clock): it is expired, not decided.
                await ExpireAsync(row, ct);
                break;
        }
        // Someone else's decision got there first.
        await RefusalAuditAsync(row, HybridAuditEvents.Approval.Mismatch, NotPendingCode, ct);
        throw new ValidationException("this approval was already decided", NotPendingCode);
    }

    // Records the expiry (once) and refuses; if it was decided first, says so instead.
    private async Task ExpireAsync(CallApproval row, CancellationToken ct)
    {
        if (await TransitionAsync(row, CallApprovalStatus.Expired, null, null, HybridAuditEvents.Approval.Expired, ct) == Transition.Done)
            throw new ValidationException("this approval has expired; ask again", ExpiredCode);
        await RefusalAuditAsync(row, HybridAuditEvents.Approval.Mismatch, NotPendingCode, ct);
        throw new ValidationException("this approval was already decided", NotPendingCode);
    }

    private enum Transition { Done, NotPending, Expired }

    /// <summary>
    /// Moves a pending, unconsumed, unexpired (unless expiring) approval to a new status together with
    /// its required audit row: on a relational database one conditional UPDATE inside a transaction
    /// that the audit write joins, so either both happen or neither. False when the row was no longer
    /// pending.
    /// </summary>
    private async Task<Transition> TransitionAsync(CallApproval seen, string status, Guid? approver, string? confirmSha,
        string auditAction, CancellationToken ct)
    {
        var expiring = status == CallApprovalStatus.Expired;
        if (_db.Database.IsRelational())
        {
            var outcome = Transition.NotPending;
            async Task<object?> Change(CancellationToken token)
            {
                // Unexpired by our clock and by the database's, at the moment the row is changed.
                var changed = await _db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE call_approvals
                       SET "Status" = {status}, "ApproverUserId" = {Typed("approver", approver, NpgsqlDbType.Uuid)},
                           "ConfirmTextSha256" = {Typed("confirm", confirmSha, NpgsqlDbType.Text)}, "DecidedAt" = clock_timestamp()
                     WHERE "ApprovalId" = {seen.ApprovalId} AND "RequesterUserId" = {seen.RequesterUserId}
                       AND "Status" = 'pending' AND "ConsumedAt" IS NULL
                       AND ({expiring} OR ("ExpiresAt" > {Now} AND "ExpiresAt" > clock_timestamp()))
                    """, token);
                var current = await _db.CallApprovals.AsNoTracking().SingleAsync(a => a.ApprovalId == seen.ApprovalId, token);
                if (changed != 1)
                {
                    outcome = !expiring && current.Status == CallApprovalStatus.Pending && current.ConsumedAt is null
                        ? Transition.Expired : Transition.NotPending;
                    return null;
                }
                // Checked again after the statement returned, by both clocks: a decision that lands after
                // the expiry does not stand (nothing is committed). Postgres does not re-check the WHERE
                // clause of a statement that waited on a lock released without a change.
                if (!expiring && (current.ExpiresAt <= Now || await ExpiredByDatabaseClockAsync(seen.ApprovalId, token)))
                {
                    outcome = Transition.Expired;
                    return null;
                }
                outcome = Transition.Done;
                return AuditBody(current);
            }
            return await CommitWithAuditAsync(Change, seen.ApprovalId, auditAction, ct) ? Transition.Done : outcome;
        }

        // The in-memory provider (tests) has no transactions; the same conditions, on the tracked row.
        var row = await _db.CallApprovals.FirstAsync(a => a.ApprovalId == seen.ApprovalId, ct);
        if (row.Status != CallApprovalStatus.Pending || row.ConsumedAt is not null) return Transition.NotPending;
        if (!expiring && row.ExpiresAt <= Now) return Transition.Expired;
        row.Status = status;
        row.ApproverUserId = approver;
        row.ConfirmTextSha256 = confirmSha;
        row.DecidedAt = Now;
        await AuditOrDetachAsync(row, auditAction, ct);
        return Transition.Done;
    }

    // The change and its required record commit together, or neither does. The audit chain's own
    // logger holds its lock through the commit; any other logger (tests) gets a plain transaction.
    private async Task<bool> CommitWithAuditAsync(Func<CancellationToken, Task<object?>> change, Guid approvalId, string action,
        CancellationToken ct)
    {
        if (_audit is ITransactionalAuditLogger atomic)
            return await atomic.LogRequiredWithChangeAsync(change, HybridAuditEvents.Approval.EntityType, approvalId, action, ct);
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        if (await change(ct) is not { } after) return false;
        await _audit.LogRequiredAsync(HybridAuditEvents.Approval.EntityType, approvalId, action, after, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    private Task<DateTime> ExpiresAtAsync(Guid approvalId, CancellationToken ct) =>
        _db.CallApprovals.AsNoTracking().Where(a => a.ApprovalId == approvalId).Select(a => a.ExpiresAt).SingleAsync(ct);

    // The approval's expiry against the database's clock as of now (within the caller's transaction).
    private async Task<bool> ExpiredByDatabaseClockAsync(Guid approvalId, CancellationToken ct) =>
        await _db.Database.SqlQuery<bool>($"""
            SELECT "ExpiresAt" <= clock_timestamp() AS "Value" FROM call_approvals WHERE "ApprovalId" = {approvalId}
            """).SingleAsync(ct);

    private static NpgsqlParameter Typed(string name, object? value, NpgsqlDbType type) =>
        new(name, type) { Value = value ?? DBNull.Value };

    /// <summary>
    /// Consumes an approved approval for exactly this call, once. On a relational database this is one
    /// UPDATE ... RETURNING that only matches when every bound field is equal and the approval is
    /// approved, unconsumed and unexpired; zero rows means refused. Returns true when consumed (and
    /// audited); false otherwise, with the reason audited.
    /// </summary>
    public async Task<bool> ConsumeAsync(Guid approvalId, ApprovalBinding b, CancellationToken ct)
    {
        var now = Now;
        bool consumed;
        var expiredWhileWaiting = false;
        if (_db.Database.IsRelational())
        {
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            // Nullable fields compare with IS NOT DISTINCT FROM against typed parameters: no sentinel can
            // stand in for "none".
            var ids = await _db.Database.SqlQuery<Guid>($"""
                UPDATE call_approvals SET "ConsumedAt" = {now}
                WHERE "ApprovalId" = {approvalId}
                  AND "Status" = 'approved' AND "ConsumedAt" IS NULL
                  AND "ExpiresAt" > {now} AND "ExpiresAt" > clock_timestamp()
                  AND "ApproverUserId" IS NOT NULL
                  AND ("Tier" <> 'destructive' OR "ConfirmTextSha256" = {Sha256(ConfirmTextFor(b.ToolName))})
                  AND "RequesterUserId" = {b.RequesterUserId}
                  AND "ConversationId" IS NOT DISTINCT FROM {Typed("conversation", b.ConversationId, NpgsqlDbType.Uuid)}
                  AND "RunId" IS NOT DISTINCT FROM {Typed("run", b.RunId, NpgsqlDbType.Uuid)}
                  AND "StepSeq" IS NOT DISTINCT FROM {Typed("step", b.StepSeq, NpgsqlDbType.Integer)}
                  AND "ConnectionKind" = {b.ConnectionKind} AND "ConnectionId" = {b.ConnectionId}
                  AND "CredentialBindingId" IS NOT DISTINCT FROM {Typed("binding", b.CredentialBindingId, NpgsqlDbType.Text)}
                  AND "ToolName" = {b.ToolName} AND "ToolSha256" = {b.ToolSha256}
                  AND "ArgsSha256" = {b.ArgsSha256} AND "Tier" = {b.Tier}
                RETURNING "ApprovalId" AS "Value"
                """).ToListAsync(ct);
            consumed = ids.Count == 1;
            // Postgres does not re-check the WHERE clause of a statement that waited on a lock the holder
            // released without changing the row; the database clock is read again now that it holds it.
            if (consumed && (await ExpiresAtAsync(approvalId, ct) <= Now || await ExpiredByDatabaseClockAsync(approvalId, ct)))
            {
                consumed = false;
                expiredWhileWaiting = true;
            }
            if (consumed) await tx.CommitAsync(ct);
        }
        else
        {
            // The in-memory provider (tests) has no UPDATE ... RETURNING; the same predicate, applied to
            // the tracked row. Not atomic across connections, which the relational path is.
            var row = await _db.CallApprovals.FirstOrDefaultAsync(a => a.ApprovalId == approvalId, ct);
            consumed = row is not null && Matches(row, b, now);
            // Checked again just before the spend is saved: one that expired meanwhile stays unspent.
            if (consumed && row!.ExpiresAt <= Now)
            {
                consumed = false;
                expiredWhileWaiting = true;
            }
            if (consumed)
            {
                row!.ConsumedAt = now;
                await _db.SaveChangesAsync(ct);
            }
        }

        var current = await _db.CallApprovals.AsNoTracking().FirstOrDefaultAsync(a => a.ApprovalId == approvalId, ct);
        // Expiry was checked by every clock before the spend was committed: a consume is either refused
        // and unspent, or spent and allowed, never spent and refused.
        if (expiredWhileWaiting)
        {
            await AuditMismatchAsync(approvalId, "expired", b, ct);
            return false;
        }
        if (consumed)
        {
            await _audit.LogRequiredAsync(HybridAuditEvents.Approval.EntityType, approvalId, HybridAuditEvents.Approval.Consumed,
                AuditBody(current!), ct);
            return true;
        }

        await AuditMismatchAsync(approvalId, current is null ? "unknown" : WhyNot(current, b, Now), b, ct);
        return false;
    }

    /// <summary>Why an approval does not authorize a call: for the audit trail only.</summary>
    public static string WhyNot(CallApproval current, ApprovalBinding b, DateTime now) =>
        current.RequesterUserId != b.RequesterUserId ? "other_requester"
        : current.ConsumedAt is not null ? "consumed"
        : current.Status != CallApprovalStatus.Approved ? "not_approved"
        : current.ExpiresAt <= now ? "expired"
        : "binding_mismatch";

    /// <summary>Records an approval id that authorized nothing (expired, or a mismatch with its reason).</summary>
    public async Task AuditMismatchAsync(Guid approvalId, string reason, ApprovalBinding b, CancellationToken ct)
    {
        try
        {
            await _audit.LogRequiredAsync(HybridAuditEvents.Approval.EntityType, approvalId,
                reason == "expired" ? HybridAuditEvents.Approval.Expired : HybridAuditEvents.Approval.Mismatch,
                new { approval_id = approvalId, reason, tool = b.ToolName, connection_id = b.ConnectionId, args_sha256 = b.ArgsSha256 }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Refused either way.
        }
    }

    /// <summary>The consume predicate (the relational UPDATE says the same in SQL).</summary>
    public static bool Matches(CallApproval a, ApprovalBinding b, DateTime now) =>
        a.Status == CallApprovalStatus.Approved && a.ConsumedAt is null && a.ExpiresAt > now
        && a.ApproverUserId is not null
        && (a.Tier != ToolRiskTier.Destructive || a.ConfirmTextSha256 == Sha256(ConfirmTextFor(b.ToolName)))
        && a.RequesterUserId == b.RequesterUserId
        && a.ConversationId == b.ConversationId && a.RunId == b.RunId && a.StepSeq == b.StepSeq
        && a.ConnectionKind == b.ConnectionKind && a.ConnectionId == b.ConnectionId
        && a.CredentialBindingId == b.CredentialBindingId
        && a.ToolName == b.ToolName && a.ToolSha256 == b.ToolSha256 && a.ArgsSha256 == b.ArgsSha256 && a.Tier == b.Tier;

    private async Task AuditOrDetachAsync(CallApproval row, string action, CancellationToken ct)
    {
        try
        {
            await _audit.LogRequiredAsync(HybridAuditEvents.Approval.EntityType, row.ApprovalId, action, AuditBody(row), ct);
        }
        catch
        {
            var entry = _db.Entry(row);
            entry.CurrentValues.SetValues(entry.OriginalValues);
            entry.State = EntityState.Unchanged;
            throw;
        }
    }

    private async Task RefusalAuditAsync(CallApproval row, string action, string code, CancellationToken ct)
    {
        try
        {
            await _audit.LogRequiredAsync(HybridAuditEvents.Approval.EntityType, row.ApprovalId, action,
                new { approval_id = row.ApprovalId, reason = code, tool = row.ToolName, connection_id = row.ConnectionId }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Refused either way.
        }
    }

    private static object AuditBody(CallApproval a) => new
    {
        approval_id = a.ApprovalId,
        connection_kind = a.ConnectionKind,
        connection_id = a.ConnectionId,
        tool = a.ToolName,
        tier = a.Tier,
        tool_sha256 = a.ToolSha256,
        args_sha256 = a.ArgsSha256,
        conversation_id = a.ConversationId,
        status = a.Status,
        expires_at = a.ExpiresAt,
    };
}

/// <summary>
/// A preview of a call's arguments that can be shown and stored. It is written from the canonical
/// arguments (sorted keys, canonical numbers), keeps numbers as numbers, replaces the values of
/// secret-looking keys, credential-shaped strings and keys that themselves look like credentials,
/// strips control, bidi and zero-width characters from what remains (so a value cannot dress itself
/// up as something else on the card). An approval is only ever asked for with the whole preview
/// (<see cref="TryForApproval"/>): arguments too large to show in full are not approvable. Other uses
/// (progress events, telemetry) get it cut to a fixed length, on a character boundary.
/// <para>
/// Keys are judged by their whole words (camelCase and separators split them), not by substrings, so
/// author, keywords, bypass or private_repo are shown, while password, userPw, api_key or x-api-key are
/// not. Every value hidden is replaced by <see cref="Redacted"/>, which the approval card counts and
/// warns about: what is hidden still runs, so the approver is told that something is hidden.
/// </para>
/// </summary>
public static class ArgsPreview
{
    /// <summary>The longest preview an approval may be asked for; longer arguments are refused, never cut.</summary>
    public const int MaxChars = 16_000;

    /// <summary>The length a preview is cut to where it is only informational (progress events).</summary>
    public const int MaxInformationalChars = 2000;

    public const string Redacted = "[redacted]";

    // Whole words of a key that make its value secret.
    private static readonly HashSet<string> SecretKeyWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "pass", "password", "passwd", "passphrase", "pwd", "pw", "pin", "otp", "mfa", "secret", "secrets", "token", "tokens",
        "apikey", "cookie", "cookies", "credential", "credentials", "bearer", "authorization", "dsn", "connstr",
    };

    // A word that is secret only after one of these (api key, private key, client secret, session id, connection string).
    private static readonly Dictionary<string, string[]> SecretPairs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["key"] = ["api", "access", "private", "secret", "signing", "encryption", "ssh", "session", "master", "shared", "account"],
        ["id"] = ["session"],
        ["string"] = ["connection", "conn"],
    };

    // Whole keys (separators removed) that are secret on their own.
    private static readonly HashSet<string> SecretWholeKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "key", "connectionstring", "connstr", "sessionid", "privatekey", "accesskey", "secretkey",
    };

    // A value that talks about a secret ("the password is ...") is hidden whole.
    private static readonly System.Text.RegularExpressions.Regex SecretWords = new(
        @"(?i)(?<![a-z])(?:pass(?:word|wd|phrase)?|pwd|secret|token|api[ _-]?key|access[ _-]?key|private[ _-]?key|credential|bearer)s?(?![a-z])",
        System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromMilliseconds(100));

    private static readonly TimeSpan RegexLimit = TimeSpan.FromMilliseconds(100);
    private static readonly System.Text.RegularExpressions.Regex CamelBoundary =
        new("([a-z0-9])([A-Z])", System.Text.RegularExpressions.RegexOptions.None, RegexLimit);
    private static readonly System.Text.RegularExpressions.Regex WordSeparators =
        new("[^A-Za-z0-9]+", System.Text.RegularExpressions.RegexOptions.None, RegexLimit);

    // Every check runs on the text as written and as it would be shown (invisible characters removed),
    // so a zero-width character cannot split a word past the check and vanish from the preview. A check
    // that runs out of time counts as a match.
    private static bool Either(string text, Func<string, bool> check)
    {
        try
        {
            return check(text) || check(Clean(text));
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            return true;
        }
    }

    private static bool SecretKey(string key) => Either(key, k =>
    {
        if (SecretRedaction.SensitiveName(k)) return true;
        // camelCase and separators split the key into words: userPw, pw, db-pin, x-api-key. Trailing digits are not
        // part of the word (password1, token2).
        var words = WordSeparators.Split(CamelBoundary.Replace(k, "$1 $2"))
            .Where(w => w.Length > 0)
            .Select(w => w.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9'))
            .Where(w => w.Length > 0)
            .ToList();
        if (words.Count == 0) return false;
        if (SecretWholeKeys.Contains(string.Concat(words))) return true;
        for (var i = 0; i < words.Count; i++)
        {
            if (SecretKeyWords.Contains(words[i])) return true;
            if (i > 0 && SecretPairs.TryGetValue(words[i], out var before)
                && before.Contains(words[i - 1], StringComparer.OrdinalIgnoreCase)) return true;
        }
        return false;
    });

    // The screening's own predicate (credential shapes and high entropy), so a value refused as a secret is never
    // shown either; and a value that talks about a secret ("the password is ..."). Hidden values are counted on the
    // card, so hiding one never hides that something was hidden.
    private static bool SecretValue(string s) => Either(s, v => ArgScreening.SensitiveValue(v) || SecretWords.IsMatch(v));

    // A key that is itself a secret (the same predicate), or a sentence about one.
    private static bool SecretName(string name) =>
        Either(name, n => ArgScreening.SensitiveValue(n) || (SecretWords.IsMatch(n) && n.Any(char.IsWhiteSpace)));

    /// <summary>
    /// The preview an approval is asked for: the whole of it, or false when it would exceed <see cref="MaxChars"/>.
    /// A call whose arguments cannot be shown in full is not approvable (what the approver does not see must not run).
    /// Rendered from the arguments as the conversation records redact them (<c>ToolTelemetry.RedactedArguments</c>,
    /// as the hub preview is): a write-only or authentication-container value (a secret's <c>value</c>, an
    /// <c>auth_config</c>'s value slot, a credential-named header), and one inside a JSON document sent as a string, is
    /// never persisted with the approval or streamed on its card. The approval itself binds the canonical arguments'
    /// hash, not this preview.
    /// </summary>
    public static bool TryForApproval(JsonElement args, out string preview)
    {
        preview = Render(Conversation.ToolTelemetry.RedactedArguments(args));
        return preview.Length <= MaxChars;
    }

    /// <summary>The preview cut to <see cref="MaxInformationalChars"/> (on a character boundary), for informational uses.</summary>
    public static string For(JsonElement args)
    {
        var text = Render(args);
        if (text.Length <= MaxInformationalChars) return text;
        var cut = MaxInformationalChars;
        // Never split a surrogate pair: half of one is not valid UTF-8 and would not store or display.
        if (char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut] + "…";
    }

    private static string Render(JsonElement args)
    {
        JsonElement source = args;
        try
        {
            using var doc = JsonDocument.Parse(nashira_backend.Services.Security.CanonicalJson.Canonicalize(args));
            source = doc.RootElement.Clone();
        }
        catch (nashira_backend.Services.Security.CanonicalJsonException)
        {
            // Shown as sent, still redacted; such arguments are refused before anything runs.
        }
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
            Write(writer, source, null);
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void Write(Utf8JsonWriter w, JsonElement e, string? key)
    {
        if (key is not null && SecretKey(key))
        {
            w.WriteStringValue(Redacted);
            return;
        }
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                w.WriteStartObject();
                var hidden = 0;
                foreach (var p in e.EnumerateObject())
                {
                    var name = SecretName(p.Name) ? $"{Redacted}#{++hidden}" : Clean(p.Name);
                    w.WritePropertyName(name);
                    Write(w, p.Value, p.Name);
                }
                w.WriteEndObject();
                break;
            case JsonValueKind.Array:
                w.WriteStartArray();
                foreach (var v in e.EnumerateArray()) Write(w, v, null);
                w.WriteEndArray();
                break;
            case JsonValueKind.String:
                var s = e.GetString()!;
                w.WriteStringValue(SecretValue(s) ? Redacted : Clean(s));
                break;
            case JsonValueKind.Number:
                w.WriteRawValue(e.GetRawText());
                break;
            case JsonValueKind.True:
            case JsonValueKind.False:
                w.WriteBooleanValue(e.GetBoolean());
                break;
            default:
                w.WriteNullValue();
                break;
        }
    }

    // C0 and C1 controls, and the format characters (bidi overrides, zero-width), are dropped.
    private static string Clean(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var r in s.EnumerateRunes())
            if (!Rune.IsControl(r) && Rune.GetUnicodeCategory(r) != System.Globalization.UnicodeCategory.Format) sb.Append(r.ToString());
        return sb.ToString();
    }
}

/// <summary>Strings that look like credentials, wherever they appear. One list for previews and screening.</summary>
public static class CredentialShapes
{
    // A bound against pathological input, not a budget for ordinary text: a pattern that runs past it fails closed
    // (LooksLikeCredential returns true, Redact withholds the text), so a 100 ms bound turned a scheduler or GC pause on
    // a busy host into a refused call. Ordinary text runs in a small fraction of this.
    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(500);

    // Every shape with no lookaround runs on the non-backtracking engine: linear in the text's length, so an ordinary
    // multi-kilobyte string (a long credential name, a pasted config) is checked in time rather than refused when the
    // timeout below fires. With the backtracking engine the URL shape alone was quadratic — every letter of a long run
    // started a scheme that ran to the run's end before failing on "://". The timeout stays as the bound.
    private const System.Text.RegularExpressions.RegexOptions Linear = System.Text.RegularExpressions.RegexOptions.NonBacktracking;

    private static readonly System.Text.RegularExpressions.Regex[] Patterns =
    [
        new(@"\b(?:AKIA|ASIA)[0-9A-Z]{16}\b", Linear, Limit),
        new(@"\bgh[pousr]_[A-Za-z0-9]{20,}", Linear, Limit),
        new(@"\bxox[abprs]-[A-Za-z0-9-]{10,}", Linear, Limit),
        // A private key's whole PEM block, header through END line: Redact replaces all of it, not just the armor (the
        // body is the key). With no END line, the header and every following line that is key body (base64 or
        // base64url, optionally indented) or an encrypted key's Proc-Type/DEK-Info header; text on the header's own
        // line, and the first line that is not key body, are kept. The lazy run stops at the first END line, so each
        // attempt is linear; the laziness and the lookahead need the backtracking engine.
        new(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----(?:[\s\S]*?-----END [A-Z0-9 ]*PRIVATE KEY-----|(?:(?:\r\n|\n|\r)[ \t]*(?:(?:Proc-Type|DEK-Info):[^\r\n]*|[A-Za-z0-9+/=_\-]*)[ \t]*(?=[\r\n]|\z))*)",
            System.Text.RegularExpressions.RegexOptions.None, Limit),
        new(@"(?i)\b(?:bearer|basic)\s+[A-Za-z0-9._~+/=-]{12,}", Linear, Limit),
        new(@"\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}", Linear, Limit),
        new(@"\bsk-[A-Za-z0-9]{20,}", Linear, Limit),
        // key=value secrets inside a connection string or query string (Password=...;  pwd=...&). The lookbehind needs
        // the backtracking engine; every attempt starts with a fixed keyword, so it stays linear too. Compiled: the
        // interpreter needs about the whole time limit for a megabyte of ordinary text (every letter of the keywords'
        // first characters starts an attempt), so such a text was withheld whenever the machine was a little slow.
        new(@"(?i)(?<![a-z])(?:password|passwd|pwd|pw|secret|token|api[_-]?key|access[_-]?key|client[_-]?secret|sharedaccesskey|accountkey)\s*[=:]\s*[^\s;&,]+",
            System.Text.RegularExpressions.RegexOptions.Compiled, Limit),
        // user:password@ in a URL.
        new(@"[a-z][a-z0-9+.-]*://[^/\s:@]+:[^/\s@]+@", System.Text.RegularExpressions.RegexOptions.IgnoreCase | Linear, Limit),
    ];

    /// <summary>
    /// The text with every credential-shaped span replaced by "[redacted]"; all of it when the patterns
    /// run out of time (fail closed).
    /// </summary>
    public static string Redact(string s)
    {
        try
        {
            foreach (var p in Patterns) s = p.Replace(s, "[redacted]");
            return s;
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            return "[redacted]";
        }
    }

    /// <summary>True when the text matches a credential shape, or is too costly to check (fail closed).</summary>
    public static bool LooksLikeCredential(string s) => LooksLikeCredential(s, Patterns);

    // The patterns as a parameter so the fail-closed timeout path can be exercised with one that times out.
    internal static bool LooksLikeCredential(string s, IEnumerable<System.Text.RegularExpressions.Regex> patterns)
    {
        try
        {
            return patterns.Any(p => p.IsMatch(s));
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            return true;
        }
    }
}
