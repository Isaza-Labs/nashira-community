using nashira_backend.Data.Models;

namespace nashira_backend.Services.Auth;

// Superseded: this request read the token while it was live, but another request rotated it before this one
// could claim it, and that rotation's session is still live. The claim is one conditional update, so exactly
// one of several concurrent presentations wins; the losers get nothing and revoke nothing. A token revoked
// between the read and the claim without a rotation (a logout, a password change), or whose successors were
// revoked since, is Unknown: the session is over. A token that was ALREADY rotated or revoked
// when it was read is replay, and revokes every session of the user, whoever presents it and however it is
// delivered. The browser serializes its refreshes across tabs, so it normally never meets either case.
public enum RotateStatus { Ok, Unknown, Expired, ReplayDetected, Superseded }

public sealed record RotateResult(RotateStatus Status, User? User = null, string? NewRawToken = null);

public interface IRefreshTokenService
{
    Task<(string RawToken, DateTime ExpiresAt)> CreateAsync(User user, string ip, CancellationToken ct);
    Task<RotateResult> RotateAsync(string rawToken, string ip, CancellationToken ct);
    Task RevokeAsync(string rawToken, CancellationToken ct);

    // Ends the session the token belongs to: the token, and every successor a rotation made from it
    // (including one made concurrently). Returns the token's user, or null when the token is unknown. An
    // implementation that does not override this revokes the token alone.
    async Task<Guid?> RevokeSessionAsync(string rawToken, CancellationToken ct)
    {
        await RevokeAsync(rawToken, ct);
        return null;
    }

    Task RevokeAllForUserAsync(Guid userId, CancellationToken ct);
}
