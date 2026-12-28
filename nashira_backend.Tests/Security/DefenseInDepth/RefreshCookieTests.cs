using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using nashira_backend.Configuration;
using nashira_backend.Controllers;
using nashira_backend.Data.Db;
using nashira_backend.Data.DTos.Auth;
using nashira_backend.Data.Models;
using nashira_backend.Services.Auth;
using System.Security.Claims;

namespace nashira_backend.Tests.Security.DefenseInDepth;

// The browser refresh token moves to an HttpOnly cookie (SameSite=Strict, Secure over HTTPS, Path=/api/auth).
// Login sets it, refresh rotates it, logout revokes and clears it, the JSON body never carries it for a
// browser session, cross-site requests are refused before the cookie is used, and the body contract for API
// clients is unchanged. Rotation is atomic (one winner of a concurrent claim; the loser is superseded and
// revokes nothing) and replay detection is strict (no grace by time, address or delivery). Logout ends the
// session even when a concurrent refresh already rotated its token.
public sealed class RefreshCookieTests : IDisposable
{
    private const string Password = "Correct-Horse-9!";
    private const string ClientIp = "198.51.100.20";

    private readonly string _dbName = $"refresh-cookie-{Guid.NewGuid()}";
    private readonly AppDbContext _db;
    private readonly User _user;

    public RefreshCookieTests()
    {
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_dbName).Options);
        _user = new User
        {
            UserId = Guid.NewGuid(), Username = "alice", Email = "alice@example.test", Role = "operator",
            IsActive = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        _user.PasswordHash = new PasswordHasher<User>().HashPassword(_user, Password);
        _db.Users.Add(_user);
        _db.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    private static readonly IOptions<JwtOptions> Jwt = Options.Create(new JwtOptions
    {
        Key = "test-key-for-attempt-redaction-0123456789", RefreshTokenDays = 30,
    });

    private AuthController Controller(HttpContext http, AppDbContext? db = null, RefreshTokenService? tokens = null)
    {
        db ??= _db;
        var authOptions = Options.Create(new AuthOptions());
        var service = new AuthService(db, new FakeJwt(), tokens ?? new RefreshTokenService(db, Jwt), new PasswordPolicy(authOptions),
            new PasswordHasher<User>(), authOptions, Jwt, new AuthAuditLogger(db, NullLogger<AuthAuditLogger>.Instance),
            NullLogger<AuthService>.Instance);
        return new AuthController(service, new TestEnv(), db, Jwt) { ControllerContext = new ControllerContext { HttpContext = http } };
    }

    private AppDbContext OtherContext() => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_dbName).Options);

    private HttpContext Http(bool browser = true, string scheme = "https", string? cookie = null, string? site = "same-origin",
        string ip = ClientIp, bool signedIn = false)
    {
        var http = new DefaultHttpContext();
        http.Request.Scheme = scheme;
        http.Request.Host = new HostString("app.example.test");
        http.Request.Method = "POST";
        http.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        if (browser) http.Request.Headers[RefreshCookie.SessionHeader] = RefreshCookie.SessionHeaderValue;
        if (site is not null) http.Request.Headers["Sec-Fetch-Site"] = site;
        if (cookie is not null) http.Request.Headers.Cookie = $"{RefreshCookie.Name}={cookie}";
        if (signedIn)
            http.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, _user.UserId.ToString())], "test"));
        return http;
    }

    private static string? SetCookie(HttpContext http) =>
        http.Response.Headers.SetCookie.FirstOrDefault(v => v != null && v.StartsWith(RefreshCookie.Name + "=", StringComparison.Ordinal));

    private static string CookieValue(string setCookie) => setCookie.Split(';')[0][(RefreshCookie.Name.Length + 1)..];

    private static int Status(IConvertToActionResult result) => result.Convert() switch
    {
        ObjectResult o => o.StatusCode ?? 200,
        StatusCodeResult s => s.StatusCode,
        var other => throw new InvalidOperationException(other.GetType().Name),
    };

    private static string Json(ActionResult<LoginResponse> result) =>
        JsonSerializer.Serialize(((ObjectResult)result.Result!).Value);

    private async Task<string> BrowserLoginAsync()
    {
        var http = Http();
        await Controller(http).Login(new LoginRequest { Username = "alice", Password = Password }, default);
        return CookieValue(SetCookie(http)!);
    }

    private Task<int> LiveTokens() => _db.RefreshTokens.CountAsync(t => t.RevokedAt == null);

    // ── login ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Browser_login_sets_an_httponly_strict_secure_cookie_scoped_to_auth_and_keeps_the_token_out_of_the_body()
    {
        var http = Http();
        var result = await Controller(http).Login(new LoginRequest { Username = "alice", Password = Password }, default);

        Assert.Equal(200, Status(result));
        var cookie = SetCookie(http);
        Assert.NotNull(cookie);
        var attrs = cookie!.ToLowerInvariant();
        Assert.Contains("httponly", attrs);
        Assert.Contains("samesite=strict", attrs);
        Assert.Contains("secure", attrs);
        Assert.Contains("path=/api/auth", attrs);
        Assert.Contains("expires=", attrs);
        Assert.False(string.IsNullOrEmpty(CookieValue(cookie)));

        var body = Json(result);
        Assert.DoesNotContain("refresh_token", body);
        Assert.Contains("access_token", body);
        Assert.DoesNotContain(CookieValue(cookie), body);
    }

    [Fact]
    public async Task Over_plain_http_the_cookie_is_not_marked_secure()
    {
        var http = Http(scheme: "http");
        await Controller(http).Login(new LoginRequest { Username = "alice", Password = Password }, default);
        Assert.DoesNotContain("secure", SetCookie(http)!.ToLowerInvariant());
    }

    [Fact]
    public async Task Api_client_login_keeps_the_body_contract_and_gets_no_cookie()
    {
        var http = Http(browser: false, site: null);
        var result = await Controller(http).Login(new LoginRequest { Username = "alice", Password = Password }, default);

        Assert.Null(SetCookie(http));
        var body = (LoginResponse)((ObjectResult)result.Result!).Value!;
        Assert.False(string.IsNullOrEmpty(body.RefreshToken));
    }

    [Fact]
    public async Task Cross_site_browser_login_is_refused_before_anything_is_issued()
    {
        var http = Http(site: "cross-site");
        var result = await Controller(http).Login(new LoginRequest { Username = "alice", Password = Password }, default);
        Assert.Equal(403, Status(result));
        Assert.Null(SetCookie(http));
        Assert.Equal(0, await LiveTokens());
    }

    // ── refresh ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Browser_refresh_rotates_the_cookie_and_keeps_the_new_token_out_of_the_body()
    {
        var first = await BrowserLoginAsync();
        var http = Http(cookie: first);

        var result = await Controller(http).Refresh(null, default);

        Assert.Equal(200, Status(result));
        var rotated = CookieValue(SetCookie(http)!);
        Assert.NotEqual(first, rotated);
        Assert.DoesNotContain("refresh_token", Json(result));
        Assert.Contains("httponly", SetCookie(http)!.ToLowerInvariant());
        Assert.Equal(1, await LiveTokens());
    }

    [Fact]
    public async Task Api_client_body_refresh_still_works_and_sets_no_cookie()
    {
        var login = Http(browser: false, site: null);
        var loginResult = await Controller(login).Login(new LoginRequest { Username = "alice", Password = Password }, default);
        var token = ((LoginResponse)((ObjectResult)loginResult.Result!).Value!).RefreshToken!;

        var http = Http(browser: false, site: null);
        var result = await Controller(http).Refresh(new RefreshRequest { RefreshToken = token }, default);

        Assert.Equal(200, Status(result));
        var body = (LoginResponse)((ObjectResult)result.Result!).Value!;
        Assert.False(string.IsNullOrEmpty(body.RefreshToken));
        Assert.NotEqual(token, body.RefreshToken);
        Assert.Null(SetCookie(http));
    }

    [Theory]
    [InlineData("cross-site")]
    [InlineData("same-site")]
    public async Task Cross_site_cookie_refresh_is_refused_and_the_token_is_not_used(string site)
    {
        var token = await BrowserLoginAsync();
        var http = Http(cookie: token, site: site);

        var result = await Controller(http).Refresh(null, default);

        Assert.Equal(403, Status(result));
        Assert.Null(SetCookie(http));
        Assert.True(await _db.RefreshTokens.AnyAsync(t => t.RevokedAt == null && t.ReplacedByTokenHash == null));
        Assert.Equal(1, await LiveTokens());
    }

    [Fact]
    public async Task A_request_with_the_cookie_but_without_the_header_does_not_use_the_cookie()
    {
        // What a cross-site HTML form could send if the browser attached the cookie: no custom header.
        var token = await BrowserLoginAsync();
        var http = Http(browser: false, cookie: token, site: null);

        var result = await Controller(http).Refresh(new RefreshRequest(), default);

        Assert.Equal(400, Status(result));
        Assert.Null(SetCookie(http));
        Assert.Equal(1, await LiveTokens());
        Assert.False(await _db.RefreshTokens.AnyAsync(t => t.ReplacedByTokenHash != null));
    }

    [Fact]
    public async Task Browser_refresh_without_a_cookie_is_unauthorized()
    {
        var result = await Controller(Http()).Refresh(null, default);
        Assert.Equal(401, Status(result));
    }

    [Fact]
    public async Task A_dead_cookie_is_cleared()
    {
        var http = Http(cookie: "not-a-token");
        var result = await Controller(http).Refresh(null, default);
        Assert.Equal(401, Status(result));
        var clear = SetCookie(http)!;
        Assert.Contains("expires=thu, 01 jan 1970", clear.ToLowerInvariant());
        Assert.Contains("path=/api/auth", clear.ToLowerInvariant());
    }

    // ── concurrency and replay ─────────────────────────────────────────────

    [Fact]
    public async Task Of_two_concurrent_refreshes_exactly_one_wins_and_the_loser_revokes_nothing()
    {
        var shared = await BrowserLoginAsync();

        // Request A reads the token while it is live, then waits; request B rotates it meanwhile.
        await using var dbA = OtherContext();
        var tokensA = new RefreshTokenService(dbA, Jwt);
        var httpB = Http(cookie: shared);
        tokensA.AfterRead = async () =>
        {
            await using var dbB = OtherContext();
            Assert.Equal(200, Status(await Controller(httpB, dbB).Refresh(null, default)));
        };
        var httpA = Http(cookie: shared);
        var a = await Controller(httpA, dbA, tokensA).Refresh(null, default);

        Assert.Equal(401, Status(a));
        Assert.IsType<AuthService.RefreshSupersededResult>(a.Result);
        Assert.Contains(AuthService.SupersededError, Json(a));
        Assert.Null(SetCookie(httpA));                    // the loser's cookie is not cleared
        Assert.Equal(1, await LiveTokens());              // B's successor, and only it
        var rotated = CookieValue(SetCookie(httpB)!);
        Assert.Equal(200, Status(await Controller(Http(cookie: rotated)).Refresh(null, default)));
    }

    [Fact]
    public async Task A_second_presentation_after_a_rotation_is_replay_from_any_address()
    {
        // No grace: the same address, a moment later, is still replay and revokes every session.
        var shared = await BrowserLoginAsync();
        Assert.Equal(200, Status(await Controller(Http(cookie: shared)).Refresh(null, default)));

        var again = Http(cookie: shared);
        var result = await Controller(again).Refresh(null, default);

        Assert.Equal(401, Status(result));
        Assert.IsNotType<AuthService.RefreshSupersededResult>(result.Result);
        Assert.Equal(0, await LiveTokens());
        Assert.NotNull(SetCookie(again));   // cleared
    }

    [Fact]
    public async Task Body_refresh_keeps_strict_replay_detection()
    {
        var login = Http(browser: false, site: null);
        var loginResult = await Controller(login).Login(new LoginRequest { Username = "alice", Password = Password }, default);
        var token = ((LoginResponse)((ObjectResult)loginResult.Result!).Value!).RefreshToken!;
        await Controller(Http(browser: false, site: null)).Refresh(new RefreshRequest { RefreshToken = token }, default);

        var again = await Controller(Http(browser: false, site: null)).Refresh(new RefreshRequest { RefreshToken = token }, default);

        Assert.Equal(401, Status(again));
        Assert.Equal(0, await LiveTokens());
    }

    // ── logout ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Browser_logout_revokes_the_cookie_token_server_side_and_clears_the_cookie()
    {
        var token = await BrowserLoginAsync();
        var http = Http(cookie: token, signedIn: true);

        var result = await Controller(http).Logout(null, default);

        Assert.IsType<NoContentResult>(result);
        Assert.Equal(0, await LiveTokens());
        var clear = SetCookie(http)!.ToLowerInvariant();
        Assert.Contains("expires=thu, 01 jan 1970", clear);
        Assert.Contains("path=/api/auth", clear);
    }

    [Fact]
    public async Task Logout_ends_the_session_even_after_a_concurrent_refresh_rotated_its_token()
    {
        // The browser still presents the old cookie (its refresh response has not landed yet): logout follows
        // the rotation chain and revokes the successor too.
        var old = await BrowserLoginAsync();
        Assert.Equal(200, Status(await Controller(Http(cookie: old)).Refresh(null, default)));
        Assert.Equal(1, await LiveTokens());

        await Controller(Http(cookie: old, signedIn: true)).Logout(null, default);

        Assert.Equal(0, await LiveTokens());
    }

    [Fact]
    public async Task A_refresh_that_loses_to_a_logout_issues_nothing()
    {
        var token = await BrowserLoginAsync();
        await using var dbA = OtherContext();
        var tokensA = new RefreshTokenService(dbA, Jwt);
        tokensA.AfterRead = async () =>
        {
            await using var dbB = OtherContext();
            await Controller(Http(cookie: token, signedIn: true), dbB).Logout(null, default);
        };

        var http = Http(cookie: token);
        var refresh = await Controller(http, dbA, tokensA).Refresh(null, default);

        Assert.Equal(401, Status(refresh));
        Assert.Equal(0, await LiveTokens());
        // A dead session, not a concurrent rotation: never "refresh_superseded", and the cookie is cleared.
        Assert.IsNotType<AuthService.RefreshSupersededResult>(refresh.Result);
        Assert.DoesNotContain(AuthService.SupersededError, JsonSerializer.Serialize(((ObjectResult)refresh.Result!).Value));
        Assert.Contains("expires=thu, 01 jan 1970", SetCookie(http)!.ToLowerInvariant());
    }

    [Fact]
    public async Task A_refresh_that_loses_to_a_password_change_is_a_dead_session_and_clears_the_cookie()
    {
        var token = await BrowserLoginAsync();
        await using var dbA = OtherContext();
        var tokensA = new RefreshTokenService(dbA, Jwt);
        tokensA.AfterRead = async () =>
        {
            await using var dbB = OtherContext();
            await new RefreshTokenService(dbB, Jwt).RevokeAllForUserAsync(_user.UserId, default);
        };

        var http = Http(cookie: token);
        var refresh = await Controller(http, dbA, tokensA).Refresh(null, default);

        Assert.Equal(401, Status(refresh));
        Assert.IsNotType<AuthService.RefreshSupersededResult>(refresh.Result);
        Assert.Contains("expires=thu, 01 jan 1970", SetCookie(http)!.ToLowerInvariant());
        Assert.Equal(0, await LiveTokens());
    }

    [Fact]
    public async Task A_refresh_that_loses_to_a_rotation_whose_session_was_then_ended_is_a_dead_session()
    {
        // B rotates the token, then the session B extended is logged out, all between A's read and A's claim.
        var shared = await BrowserLoginAsync();
        await using var dbA = OtherContext();
        var tokensA = new RefreshTokenService(dbA, Jwt);
        tokensA.AfterRead = async () =>
        {
            await using var dbB = OtherContext();
            Assert.Equal(200, Status(await Controller(Http(cookie: shared), dbB).Refresh(null, default)));
            await new RefreshTokenService(dbB, Jwt).RevokeSessionAsync(shared, default);
        };

        var http = Http(cookie: shared);
        var refresh = await Controller(http, dbA, tokensA).Refresh(null, default);

        Assert.IsNotType<AuthService.RefreshSupersededResult>(refresh.Result);
        Assert.NotNull(SetCookie(http));
        Assert.Equal(0, await LiveTokens());
    }

    [Fact]
    public async Task A_browser_can_log_out_with_its_cookie_alone()
    {
        // No access token (a reload after a sign-out the server never confirmed): the cookie session still ends.
        var token = await BrowserLoginAsync();
        var http = Http(cookie: token, signedIn: false);

        var result = await Controller(http).Logout(null, default);

        Assert.IsType<NoContentResult>(result);
        Assert.Equal(0, await LiveTokens());
        Assert.Contains("expires=thu, 01 jan 1970", SetCookie(http)!.ToLowerInvariant());
        Assert.Contains(_db.AuthEvents, e => e.Event == AuthEvent.Logout && e.UserId == _user.UserId);
    }

    [Fact]
    public async Task Without_an_access_token_only_the_cookie_session_may_log_out()
    {
        var token = await BrowserLoginAsync();

        var body = await Controller(Http(browser: false, site: null)).Logout(new RefreshRequest { RefreshToken = token }, default);
        var crossSite = await Controller(Http(cookie: token, site: "cross-site")).Logout(null, default);

        Assert.IsType<UnauthorizedResult>(body);
        Assert.Equal(403, ((ObjectResult)crossSite).StatusCode);
        Assert.Equal(1, await LiveTokens());
    }

    [Fact]
    public async Task Cross_site_logout_is_refused_and_the_cookie_token_stays_live()
    {
        var token = await BrowserLoginAsync();
        var http = Http(cookie: token, site: "cross-site", signedIn: true);

        var result = await Controller(http).Logout(null, default);

        Assert.Equal(403, ((ObjectResult)result).StatusCode);
        Assert.Equal(1, await LiveTokens());
        Assert.Null(SetCookie(http));
    }

    [Fact]
    public async Task Api_client_logout_revokes_the_body_token()
    {
        var login = Http(browser: false, site: null);
        var loginResult = await Controller(login).Login(new LoginRequest { Username = "alice", Password = Password }, default);
        var token = ((LoginResponse)((ObjectResult)loginResult.Result!).Value!).RefreshToken!;

        var http = Http(browser: false, site: null, signedIn: true);
        await Controller(http).Logout(new RefreshRequest { RefreshToken = token }, default);

        Assert.Equal(0, await LiveTokens());
        Assert.Null(SetCookie(http));
    }

    // ── doubles ────────────────────────────────────────────────────────────

    private sealed class FakeJwt : IJwtTokenService
    {
        public string CreateAccessToken(User user, out DateTime expiresAt) => Token(out expiresAt);
        public string CreateAccessToken(Guid userId, string username, IEnumerable<string> roles, out DateTime expiresAt) => Token(out expiresAt);
        public string CreateAccessToken(Guid userId, string username, IEnumerable<string> roles, bool actsForOthers, out DateTime expiresAt) => Token(out expiresAt);

        private static string Token(out DateTime expiresAt)
        {
            expiresAt = DateTime.UtcNow.AddMinutes(15);
            return "access-" + Guid.NewGuid().ToString("N");
        }
    }

    private sealed class TestEnv : IWebHostEnvironment
    {
        public string WebRootPath { get; set; } = string.Empty;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ApplicationName { get; set; } = "nashira-tests";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = string.Empty;
        public string EnvironmentName { get; set; } = "Production";
    }
}
