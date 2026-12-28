using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using nashira_backend.Configuration;
using nashira_backend.Data.Models;
using nashira_backend.Services.Auth;
using nashira_backend.Tests.Security.Integrations;

namespace nashira_backend.Tests.Security.DefenseInDepth;

// Refresh-token rotation on a real Postgres (skipped unless NASHIRA_TEST_PG is set): two requests on
// separate connections that both read the same live token, then both try to claim it, mint exactly one
// successor; the loser is superseded and revokes nothing. A logout or password change racing a refresh ends the
// session, and the refresh is answered as a dead session, not as superseded.
public sealed class RefreshRotationPostgresTests(PostgresDatabase pg) : IClassFixture<PostgresDatabase>
{
    private static readonly IOptions<JwtOptions> Jwt = Options.Create(new JwtOptions { Key = "k", RefreshTokenDays = 30 });

    private async Task<(User User, string Raw)> SeedAsync()
    {
        await using var db = pg.NewContext();
        var user = new User
        {
            UserId = Guid.NewGuid(), Username = "u-" + Guid.NewGuid().ToString("N")[..8], Email = "u@example.test",
            PasswordHash = "not-a-hash", Role = "operator", IsActive = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        var (raw, _) = await new RefreshTokenService(db, Jwt).CreateAsync(user, "198.51.100.20", default);
        return (user, raw);
    }

    private async Task<int> LiveAsync(Guid userId)
    {
        await using var db = pg.NewContext();
        return await db.RefreshTokens.CountAsync(t => t.UserId == userId && t.RevokedAt == null);
    }

    [PostgresFact]
    public async Task Two_rotations_that_read_the_same_live_token_mint_exactly_one_successor()
    {
        var (user, raw) = await SeedAsync();
        using var barrier = new Barrier(2);
        var barrierTimeouts = 0;

        async Task<RotateResult> Rotate()
        {
            await using var db = pg.NewContext();
            var service = new RefreshTokenService(db, Jwt)
            {
                // A barrier that times out means the two rotations were not lined up: the test fails instead of
                // passing on a sequential run.
                AfterRead = () => Task.Run(() =>
                {
                    if (!barrier.SignalAndWait(TimeSpan.FromSeconds(20)))
                    {
                        Interlocked.Increment(ref barrierTimeouts);
                        throw new TimeoutException("the two rotations never both read the token");
                    }
                }),
            };
            return await service.RotateAsync(raw, "198.51.100.20", default);
        }

        var results = await Task.WhenAll(Task.Run(Rotate), Task.Run(Rotate));
        Assert.Equal(0, Volatile.Read(ref barrierTimeouts));

        Assert.Single(results, r => r.Status == RotateStatus.Ok);
        Assert.Single(results, r => r.Status == RotateStatus.Superseded);
        Assert.Equal(1, await LiveAsync(user.UserId));
        await using var db = pg.NewContext();
        var original = await db.RefreshTokens.AsNoTracking().SingleAsync(t => t.UserId == user.UserId && t.ReplacedByTokenHash != null);
        Assert.NotNull(original.RevokedAt);
        Assert.Equal(2, await db.RefreshTokens.CountAsync(t => t.UserId == user.UserId));
    }

    [PostgresFact]
    public async Task A_rotation_that_loses_to_a_password_change_is_a_dead_session_not_superseded()
    {
        var (user, raw) = await SeedAsync();
        await using var dbA = pg.NewContext();
        var refresh = new RefreshTokenService(dbA, Jwt)
        {
            // A password change revokes every session of the user between the refresh's read and its claim.
            AfterRead = async () =>
            {
                await using var dbB = pg.NewContext();
                await new RefreshTokenService(dbB, Jwt).RevokeAllForUserAsync(user.UserId, default);
            },
        };
        Assert.Equal(RotateStatus.Unknown, (await refresh.RotateAsync(raw, "198.51.100.20", default)).Status);
        Assert.Equal(0, await LiveAsync(user.UserId));
    }

    [PostgresFact]
    public async Task A_second_presentation_after_the_rotation_committed_is_replay()
    {
        var (user, raw) = await SeedAsync();
        await using (var db = pg.NewContext())
            Assert.Equal(RotateStatus.Ok, (await new RefreshTokenService(db, Jwt).RotateAsync(raw, "198.51.100.20", default)).Status);
        await using (var db = pg.NewContext())
            Assert.Equal(RotateStatus.ReplayDetected, (await new RefreshTokenService(db, Jwt).RotateAsync(raw, "198.51.100.20", default)).Status);
        Assert.Equal(0, await LiveAsync(user.UserId));
    }

    [PostgresFact]
    public async Task A_logout_racing_a_refresh_ends_the_session()
    {
        var (user, raw) = await SeedAsync();
        await using var dbA = pg.NewContext();
        var refresh = new RefreshTokenService(dbA, Jwt)
        {
            // The logout lands between the refresh's read and its claim.
            AfterRead = async () =>
            {
                await using var dbB = pg.NewContext();
                await new RefreshTokenService(dbB, Jwt).RevokeSessionAsync(raw, default);
            },
        };
        var result = await refresh.RotateAsync(raw, "198.51.100.20", default);
        // Revoked by the logout, not rotated: a dead session, never "superseded" (which would keep the cookie).
        Assert.Equal(RotateStatus.Unknown, result.Status);
        Assert.Equal(0, await LiveAsync(user.UserId));

        // The other order: rotated first, then logout with the old token revokes the successor.
        var (user2, raw2) = await SeedAsync();
        await using (var db = pg.NewContext())
            Assert.Equal(RotateStatus.Ok, (await new RefreshTokenService(db, Jwt).RotateAsync(raw2, "198.51.100.20", default)).Status);
        await using (var db = pg.NewContext())
            Assert.Equal(user2.UserId, await new RefreshTokenService(db, Jwt).RevokeSessionAsync(raw2, default));
        Assert.Equal(0, await LiveAsync(user2.UserId));
    }
}
