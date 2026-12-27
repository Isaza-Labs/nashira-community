using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using nashira_backend.Configuration;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;

namespace nashira_backend.Services.Auth;

// Persists only SHA256(raw) so a DB leak doesn't hand out active sessions.
// Rotation revokes the used token and records the replacement's hash; a revoked
// token presented again is replay → the whole chain is revoked.
//
// Rotation is atomic: the presented token is claimed with one conditional update (still live, not
// expired) and its successor is inserted in the same short transaction. Of two concurrent presentations
// exactly one wins and mints a successor; the other gets Superseded and nothing (see RotateStatus). There
// is no grace by time, address or delivery: a token that was already rotated when it was read is replay.
public sealed class RefreshTokenService : IRefreshTokenService
{
    private readonly AppDbContext _db;
    private readonly JwtOptions _jwt;

    public RefreshTokenService(AppDbContext db, IOptions<JwtOptions> jwt)
    {
        _db = db;
        _jwt = jwt.Value;
    }

    public async Task<(string RawToken, DateTime ExpiresAt)> CreateAsync(
        User user, string ip, CancellationToken ct)
    {
        var raw = GenerateToken();
        var expires = DateTime.UtcNow.AddDays(_jwt.RefreshTokenDays);
        _db.RefreshTokens.Add(new RefreshToken
        {
            RefreshTokenId = Guid.NewGuid(),
            UserId = user.UserId,
            TokenHash = Hash(raw),
            ExpiresAt = expires,
            CreatedAt = DateTime.UtcNow,
            CreatedFromIp = ip,
        });
        await _db.SaveChangesAsync(ct);
        return (raw, expires);
    }

    // Tests only: runs after the token was read and judged live, right before it is claimed, so two
    // rotations can be lined up between their read and their claim.
    internal Func<Task>? AfterRead { get; set; }

    // The in-memory provider (tests) has no conditional UPDATE; the same claim runs under this lock there.
    private static readonly SemaphoreSlim InMemoryLock = new(1, 1);

    public async Task<RotateResult> RotateAsync(string rawToken, string ip, CancellationToken ct)
    {
        var hash = Hash(rawToken);
        var token = await _db.RefreshTokens.AsNoTracking().FirstOrDefaultAsync(t => t.TokenHash == hash, ct);
        if (token is null) return new(RotateStatus.Unknown);
        if (token.RevokedAt is not null)
        {
            // Replay of an already-rotated/revoked token: kill the whole chain.
            await RevokeAllForUserAsync(token.UserId, ct);
            return new(RotateStatus.ReplayDetected);
        }
        if (token.ExpiresAt <= DateTime.UtcNow) return new(RotateStatus.Expired);

        var user = await _db.Users.AsNoTracking().FirstOrDefaultAsync(
            u => u.UserId == token.UserId && u.IsActive, ct);
        if (user is null) return new(RotateStatus.Unknown);

        if (AfterRead is { } hook) await hook();

        var newRaw = GenerateToken();
        var newHash = Hash(newRaw);
        var now = DateTime.UtcNow;
        var successor = new RefreshToken
        {
            RefreshTokenId = Guid.NewGuid(),
            UserId = user.UserId,
            TokenHash = newHash,
            ExpiresAt = now.AddDays(_jwt.RefreshTokenDays),
            CreatedAt = now,
            CreatedFromIp = ip,
        };

        if (!await ClaimAsync(token.RefreshTokenId, now, newHash, successor, ct))
        {
            // Read live, claimed by someone else before this request could. Nothing is issued and nothing is
            // revoked. Superseded only when that was a concurrent rotation whose session is still live: the
            // browser is then about to hold the winner's successor. A token revoked without rotation (a logout,
            // a password change, a replay revocation), or a rotation whose successors were revoked since, is a
            // dead session (Unknown), so the browser drops the cookie instead of waiting for a successor.
            var after = await _db.RefreshTokens.AsNoTracking().FirstOrDefaultAsync(t => t.RefreshTokenId == token.RefreshTokenId, ct);
            if (after is null) return new(RotateStatus.Unknown);
            if (after.RevokedAt is not null)
                return await RotatedIntoLiveSessionAsync(after, ct) ? new(RotateStatus.Superseded) : new(RotateStatus.Unknown);
            return after.ExpiresAt <= DateTime.UtcNow ? new(RotateStatus.Expired) : new(RotateStatus.Unknown);
        }
        return new(RotateStatus.Ok, user, newRaw);
    }

    // Whether a revoked token was rotated (it names a successor) and the chain of successors from it still ends
    // at a live, unexpired token.
    private async Task<bool> RotatedIntoLiveSessionAsync(RefreshToken revoked, CancellationToken ct)
    {
        var hash = revoked.ReplacedByTokenHash;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var step = 0; step < 32 && hash is not null && seen.Add(hash); step++)
        {
            var next = await _db.RefreshTokens.AsNoTracking().FirstOrDefaultAsync(t => t.TokenHash == hash, ct);
            if (next is null) return false;
            if (next.RevokedAt is null) return next.ExpiresAt > DateTime.UtcNow;
            hash = next.ReplacedByTokenHash;
        }
        return false;
    }

    // Claims the token (live and unexpired at the moment of the update) and inserts its successor, both or
    // neither.
    private async Task<bool> ClaimAsync(Guid tokenId, DateTime now, string newHash, RefreshToken successor, CancellationToken ct)
    {
        if (_db.Database.IsRelational())
        {
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            var claimed = await _db.RefreshTokens
                .Where(t => t.RefreshTokenId == tokenId && t.RevokedAt == null && t.ExpiresAt > now)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(t => t.RevokedAt, now)
                    .SetProperty(t => t.ReplacedByTokenHash, newHash), ct);
            if (claimed != 1) return false;
            _db.RefreshTokens.Add(successor);
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return true;
        }

        await InMemoryLock.WaitAsync(ct);
        try
        {
            var row = await _db.RefreshTokens.FirstOrDefaultAsync(t => t.RefreshTokenId == tokenId, ct);
            if (row is null) return false;
            await _db.Entry(row).ReloadAsync(ct);
            if (row.RevokedAt is not null || row.ExpiresAt <= now) return false;
            row.RevokedAt = now;
            row.ReplacedByTokenHash = newHash;
            _db.RefreshTokens.Add(successor);
            await _db.SaveChangesAsync(ct);
            return true;
        }
        finally
        {
            InMemoryLock.Release();
        }
    }

    public async Task RevokeAsync(string rawToken, CancellationToken ct) => await RevokeSessionAsync(rawToken, ct);

    // Walks the rotation chain forward from the presented token and revokes the live link. If a rotation
    // claims the token between the read and the revoke, the revoke misses (conditional) and the walk follows
    // the new successor, so a logout racing a refresh still ends the session the refresh just extended.
    public async Task<Guid?> RevokeSessionAsync(string rawToken, CancellationToken ct)
    {
        var hash = Hash(rawToken);
        Guid? userId = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var step = 0; step < 1000 && hash is not null && seen.Add(hash); step++)
        {
            var row = await _db.RefreshTokens.AsNoTracking().FirstOrDefaultAsync(t => t.TokenHash == hash, ct);
            if (row is null) break;
            userId ??= row.UserId;
            if (row.RevokedAt is null)
            {
                if (await RevokeIfLiveAsync(row.RefreshTokenId, ct)) break;
                row = await _db.RefreshTokens.AsNoTracking().FirstAsync(t => t.RefreshTokenId == row.RefreshTokenId, ct);
            }
            hash = row.ReplacedByTokenHash;
        }
        return userId;
    }

    private async Task<bool> RevokeIfLiveAsync(Guid tokenId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (_db.Database.IsRelational())
            return await _db.RefreshTokens
                .Where(t => t.RefreshTokenId == tokenId && t.RevokedAt == null)
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.RevokedAt, now), ct) == 1;

        await InMemoryLock.WaitAsync(ct);
        try
        {
            var row = await _db.RefreshTokens.FirstOrDefaultAsync(t => t.RefreshTokenId == tokenId, ct);
            if (row is null) return false;
            await _db.Entry(row).ReloadAsync(ct);
            if (row.RevokedAt is not null) return false;
            row.RevokedAt = now;
            await _db.SaveChangesAsync(ct);
            return true;
        }
        finally
        {
            InMemoryLock.Release();
        }
    }

    public async Task RevokeAllForUserAsync(Guid userId, CancellationToken ct)
    {
        var live = await _db.RefreshTokens
            .Where(t => t.UserId == userId && t.RevokedAt == null)
            .ToListAsync(ct);
        var now = DateTime.UtcNow;
        foreach (var t in live) t.RevokedAt = now;
        if (live.Count > 0) await _db.SaveChangesAsync(ct);
    }

    private static string GenerateToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    private static string Hash(string raw)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(digest).ToLowerInvariant();
    }
}
