using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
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

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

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
    /// The requester approves or denies a pending approval. Anyone else is told it does not exist.
    /// A destructive call on a shared connection can be approved only by a requester who is an admin,
    /// and only with the confirmation text typed exactly.
    /// </summary>
    public async Task<CallApproval> DecideAsync(Guid approvalId, bool approve, string? confirmText, CancellationToken ct)
    {
        if (!_user.IsAuthenticated) throw new NotFoundException("approval not found");
        var row = await _db.CallApprovals.FirstOrDefaultAsync(a => a.ApprovalId == approvalId, ct);
        if (row is null || row.RequesterUserId != _user.UserId) throw new NotFoundException("approval not found");
        var connection = await ConnectionAccess.FindAsync(_db, row.ConnectionId, ct);
        if (connection is null || connection.Kind != row.ConnectionKind || !ConnectionAccess.CanUse(connection, _user))
            throw new NotFoundException("approval not found");

        if (row.Status != CallApprovalStatus.Pending || row.ConsumedAt is not null)
        {
            await RefusalAuditAsync(row, HybridAuditEvents.Approval.Mismatch, NotPendingCode, ct);
            throw new ValidationException("this approval was already decided", NotPendingCode);
        }
        if (row.ExpiresAt <= Now)
        {
            row.Status = CallApprovalStatus.Expired;
            row.DecidedAt = Now;
            await AuditOrDetachAsync(row, HybridAuditEvents.Approval.Expired, ct);
            throw new ValidationException("this approval has expired; ask again", ExpiredCode);
        }

        if (approve && row.Tier == ToolRiskTier.Destructive)
        {
            if (connection.Visibility == ConnectionVisibility.Shared && !ConnectionAccess.IsAdmin(_user))
            {
                await RefusalAuditAsync(row, HybridAuditEvents.Approval.Mismatch, RequiresAdminCode, ct);
                throw new ForbiddenException("a destructive call on a shared connection must be approved by an administrator", RequiresAdminCode);
            }
            if (!string.Equals(confirmText, ConfirmTextFor(row.ToolName), StringComparison.Ordinal))
            {
                await RefusalAuditAsync(row, HybridAuditEvents.Approval.Mismatch, ConfirmMismatchCode, ct);
                throw new ValidationException("type the tool name exactly to approve a destructive call", ConfirmMismatchCode);
            }
            row.ConfirmTextSha256 = Sha256(confirmText!);
        }

        row.Status = approve ? CallApprovalStatus.Approved : CallApprovalStatus.Denied;
        row.ApproverUserId = _user.UserId;
        row.DecidedAt = Now;
        await AuditOrDetachAsync(row, approve ? HybridAuditEvents.Approval.Approved : HybridAuditEvents.Approval.Denied, ct);
        return row;
    }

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
        if (_db.Database.IsRelational())
        {
            var ids = await _db.Database.SqlQuery<Guid>($"""
                UPDATE call_approvals SET "ConsumedAt" = {now}
                WHERE "ApprovalId" = {approvalId}
                  AND "Status" = 'approved' AND "ConsumedAt" IS NULL AND "ExpiresAt" > {now}
                  AND "RequesterUserId" = {b.RequesterUserId}
                  AND COALESCE("ConversationId", '00000000-0000-0000-0000-000000000000'::uuid) = {b.ConversationId ?? Guid.Empty}
                  AND COALESCE("RunId", '00000000-0000-0000-0000-000000000000'::uuid) = {b.RunId ?? Guid.Empty}
                  AND COALESCE("StepSeq", -1) = {b.StepSeq ?? -1}
                  AND "ConnectionKind" = {b.ConnectionKind} AND "ConnectionId" = {b.ConnectionId}
                  AND COALESCE("CredentialBindingId", '') = {b.CredentialBindingId ?? string.Empty}
                  AND "ToolName" = {b.ToolName} AND "ToolSha256" = {b.ToolSha256}
                  AND "ArgsSha256" = {b.ArgsSha256} AND "Tier" = {b.Tier}
                RETURNING "ApprovalId" AS "Value"
                """).ToListAsync(ct);
            consumed = ids.Count == 1;
        }
        else
        {
            // The in-memory provider (tests) has no UPDATE ... RETURNING; the same predicate, applied to
            // the tracked row. Not atomic across connections, which the relational path is.
            var row = await _db.CallApprovals.FirstOrDefaultAsync(a => a.ApprovalId == approvalId, ct);
            consumed = row is not null && Matches(row, b, now);
            if (consumed)
            {
                row!.ConsumedAt = now;
                await _db.SaveChangesAsync(ct);
            }
        }

        var current = await _db.CallApprovals.AsNoTracking().FirstOrDefaultAsync(a => a.ApprovalId == approvalId, ct);
        if (consumed)
        {
            await _audit.LogRequiredAsync(HybridAuditEvents.Approval.EntityType, approvalId, HybridAuditEvents.Approval.Consumed,
                AuditBody(current!), ct);
            return true;
        }

        // Why not: for the audit trail only. Nothing here authorizes anything.
        var reason = current is null ? "unknown"
            : current.RequesterUserId != b.RequesterUserId ? "other_requester"
            : current.ConsumedAt is not null ? "consumed"
            : current.Status != CallApprovalStatus.Approved ? "not_approved"
            : current.ExpiresAt <= now ? "expired"
            : "binding_mismatch";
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
        return false;
    }

    /// <summary>The consume predicate (the relational UPDATE says the same in SQL).</summary>
    public static bool Matches(CallApproval a, ApprovalBinding b, DateTime now) =>
        a.Status == CallApprovalStatus.Approved && a.ConsumedAt is null && a.ExpiresAt > now
        && a.RequesterUserId == b.RequesterUserId
        && a.ConversationId == b.ConversationId && a.RunId == b.RunId && a.StepSeq == b.StepSeq
        && a.ConnectionKind == b.ConnectionKind && a.ConnectionId == b.ConnectionId
        && (a.CredentialBindingId ?? string.Empty) == (b.CredentialBindingId ?? string.Empty)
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
/// A preview of a call's arguments that can be shown and stored: the canonical JSON with the values
/// of secret-looking keys and of credential-shaped strings replaced, and cut to a fixed length.
/// </summary>
public static class ArgsPreview
{
    public const int MaxChars = 2000;
    public const string Redacted = "[redacted]";

    private static readonly string[] SecretKeyParts =
        ["pass", "secret", "token", "apikey", "api_key", "auth", "cookie", "credential", "private", "session", "bearer", "key"];

    public static string For(JsonElement args)
    {
        var text = JsonSerializer.Serialize(Redact(args, null));
        return text.Length <= MaxChars ? text : text[..MaxChars] + "…";
    }

    private static object? Redact(JsonElement e, string? key)
    {
        if (key is not null && SecretKeyParts.Any(p => key.Contains(p, StringComparison.OrdinalIgnoreCase)))
            return Redacted;
        return e.ValueKind switch
        {
            JsonValueKind.Object => e.EnumerateObject().ToDictionary(p => p.Name, p => Redact(p.Value, p.Name)),
            JsonValueKind.Array => e.EnumerateArray().Select(v => Redact(v, null)).ToList(),
            JsonValueKind.String => CredentialShapes.LooksLikeCredential(e.GetString()!) ? Redacted : e.GetString(),
            JsonValueKind.Number => e.GetRawText(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }
}

/// <summary>Strings that look like credentials, wherever they appear. One list for previews and screening.</summary>
public static class CredentialShapes
{
    private static readonly System.Text.RegularExpressions.Regex[] Patterns =
    [
        new(@"AKIA[0-9A-Z]{16}"),
        new(@"\bgh[pousr]_[A-Za-z0-9]{20,}"),
        new(@"\bxox[abprs]-[A-Za-z0-9-]{10,}"),
        new(@"-----BEGIN [A-Z ]*PRIVATE KEY-----"),
        new(@"(?i)\bbearer\s+[A-Za-z0-9._~+/=-]{16,}"),
        new(@"\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}"),
        new(@"\bsk-[A-Za-z0-9]{20,}"),
    ];

    public static bool LooksLikeCredential(string s) => Patterns.Any(p => p.IsMatch(s));
}
