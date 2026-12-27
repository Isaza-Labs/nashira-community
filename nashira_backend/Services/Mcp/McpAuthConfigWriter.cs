using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;

namespace nashira_backend.Services.Mcp;

// The one way the encrypted auth config of an MCP server is replaced: compare-and-swap.
//
// Several writers hold a decrypted copy for a while (the OAuth callback across the token exchange, the token
// service across a refresh, the authorize start across discovery and registration, an admin edit). Writing
// such a copy back unconditionally would undo whatever another writer stored meanwhile: restore a pending
// authorization a callback already consumed, or overwrite tokens a callback just obtained. So every writer
// replaces the config only while it still holds exactly the bytes that writer read (the ciphertext is
// re-randomized on every write, so equal bytes mean nobody changed it), and decides for itself what to do
// when it does not (the token service merges its tokens into the newer config, the others refuse).
//
// On a relational database the swap is one conditional UPDATE, atomic in the database. It opens no
// transaction of its own and joins one the caller has open (the admin update saves its other fields in the
// same transaction). The tracked entity is brought in step afterwards, so a later SaveChanges on it does not
// write the old values back. The in-memory provider (tests) runs the same compare-and-swap under a process-wide
// lock.
public static class McpAuthConfigWriter
{
    public const string AdminRole = "admin";

    private static readonly SemaphoreSlim InMemoryLock = new(1, 1);

    /// <summary>Extra conditions and side effects of one swap.</summary>
    public sealed record Options
    {
        /// <summary>Also set the server's status in the same statement.</summary>
        public string? Status { get; init; }

        /// <summary>Also clear the server's last check error.</summary>
        public bool ClearLastError { get; init; }

        /// <summary>Only while this user still exists, is active and is an admin (checked in the statement).</summary>
        public Guid? RequireActiveAdmin { get; init; }

        /// <summary>Only while the server still has this auth type.</summary>
        public string? RequireAuthType { get; init; }

        /// <summary>
        /// Only while the server still has exactly this endpoint, linked credential and network settings
        /// (checked in the statement). These live on the server row, outside the encrypted config, so comparing
        /// the ciphertext alone would not notice an edit to them.
        /// </summary>
        public ServerBinding? RequireBinding { get; init; }
    }

    /// <summary>The server-row settings an OAuth grant is bound to.</summary>
    public sealed record ServerBinding(string Url, Guid? AuthCredentialId, bool AllowPrivateNetwork, bool TlsSkipVerify)
    {
        public static ServerBinding Of(McpServer server) =>
            new(server.Url, server.AuthCredentialId, server.AllowPrivateNetwork, server.TlsSkipVerify);
    }

    /// <summary>
    /// Replaces <paramref name="server"/>'s encrypted auth config with <paramref name="replacement"/> only
    /// while it still holds exactly <paramref name="expected"/> and every condition in
    /// <paramref name="options"/> holds. True when replaced.
    /// </summary>
    public static async Task<bool> ReplaceAsync(
        AppDbContext db, McpServer server, byte[]? expected, byte[]? replacement, Options? options, CancellationToken ct)
    {
        options ??= new Options();
        var now = DateTime.UtcNow;
        if (db.Database.IsRelational())
        {
            var id = server.McpServerId;
            var admin = options.RequireActiveAdmin;
            var authType = options.RequireAuthType;
            var rows = db.McpServers.Where(s => s.McpServerId == id && s.IsActive && s.AuthConfigEncrypted == expected);
            if (authType is not null) rows = rows.Where(s => s.AuthType == authType);
            if (options.RequireBinding is { } binding)
            {
                var url = binding.Url;
                var credentialId = binding.AuthCredentialId;
                var allowPrivate = binding.AllowPrivateNetwork;
                var skipVerify = binding.TlsSkipVerify;
                rows = rows.Where(s => s.Url == url && s.AuthCredentialId == credentialId
                    && s.AllowPrivateNetwork == allowPrivate && s.TlsSkipVerify == skipVerify);
            }
            if (admin is { } userId)
                rows = rows.Where(_ => db.Users.Any(u => u.UserId == userId && u.IsActive && u.Role == AdminRole));

            var status = options.Status;
            var clear = options.ClearLastError;
            int changed;
            if (status is not null && clear)
                changed = await rows.ExecuteUpdateAsync(u => u
                    .SetProperty(s => s.AuthConfigEncrypted, replacement)
                    .SetProperty(s => s.Status, status)
                    .SetProperty(s => s.LastCheckError, (string?)null)
                    .SetProperty(s => s.UpdatedAt, now), ct);
            else if (status is not null)
                changed = await rows.ExecuteUpdateAsync(u => u
                    .SetProperty(s => s.AuthConfigEncrypted, replacement)
                    .SetProperty(s => s.Status, status)
                    .SetProperty(s => s.UpdatedAt, now), ct);
            else
                changed = await rows.ExecuteUpdateAsync(u => u
                    .SetProperty(s => s.AuthConfigEncrypted, replacement)
                    .SetProperty(s => s.UpdatedAt, now), ct);
            if (changed != 1) return false;

            if (db.Entry(server).State != EntityState.Detached)
            {
                var entry = db.Entry(server);
                Accept(entry.Property(s => s.AuthConfigEncrypted), replacement);
                Accept(entry.Property(s => s.UpdatedAt), now);
                if (status is not null) Accept(entry.Property(s => s.Status), status);
                if (clear) Accept(entry.Property(s => s.LastCheckError), null);
            }
            else
            {
                server.AuthConfigEncrypted = replacement;
                server.UpdatedAt = now;
                if (status is not null) server.Status = status;
                if (clear) server.LastCheckError = null;
            }
            return true;
        }

        await InMemoryLock.WaitAsync(ct);
        try
        {
            var current = await db.McpServers.AsNoTracking()
                .Where(s => s.McpServerId == server.McpServerId && s.IsActive)
                .Select(s => new { s.AuthConfigEncrypted, s.AuthType, s.Url, s.AuthCredentialId, s.AllowPrivateNetwork, s.TlsSkipVerify })
                .FirstOrDefaultAsync(ct);
            if (current is null || !SameBytes(current.AuthConfigEncrypted, expected)) return false;
            if (options.RequireAuthType is { } t && current.AuthType != t) return false;
            if (options.RequireBinding is { } b
                && b != new ServerBinding(current.Url, current.AuthCredentialId, current.AllowPrivateNetwork, current.TlsSkipVerify))
                return false;
            if (options.RequireActiveAdmin is { } userId
                && !await db.Users.AsNoTracking().AnyAsync(u => u.UserId == userId && u.IsActive && u.Role == AdminRole, ct))
                return false;

            var tracked = db.Entry(server).State == EntityState.Detached
                ? await db.McpServers.FirstAsync(s => s.McpServerId == server.McpServerId, ct)
                : server;
            if (!ReferenceEquals(tracked, server) && db.Entry(tracked).State != EntityState.Detached)
                await db.Entry(tracked).ReloadAsync(ct);
            tracked.AuthConfigEncrypted = replacement;
            tracked.UpdatedAt = now;
            if (options.Status is not null) tracked.Status = options.Status;
            if (options.ClearLastError) tracked.LastCheckError = null;
            await db.SaveChangesAsync(ct);
            if (!ReferenceEquals(tracked, server))
            {
                server.AuthConfigEncrypted = replacement;
                server.UpdatedAt = now;
                if (options.Status is not null) server.Status = options.Status;
                if (options.ClearLastError) server.LastCheckError = null;
            }
            return true;
        }
        finally
        {
            InMemoryLock.Release();
        }
    }

    public static bool SameBytes(byte[]? a, byte[]? b) =>
        a is null ? b is null : b is not null && a.AsSpan().SequenceEqual(b);

    private static void Accept<T>(PropertyEntry<McpServer, T> property, T value)
    {
        property.CurrentValue = value;
        property.OriginalValue = value;
        property.IsModified = false;
    }
}
