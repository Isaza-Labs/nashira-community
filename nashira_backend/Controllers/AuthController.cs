using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using nashira_backend.Configuration;
using nashira_backend.Services.Observability;
using nashira_backend.Services.Security;
using nashira_backend.Data.DTos.Auth;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Auth;
using nashira_backend.Services.Identity;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Data.DTos;
using nashira_backend.Data.DTos.Audit;
using nashira_backend.Services.Common;

namespace nashira_backend.Controllers;

// Auth endpoints are security events, not business mutations, so they are kept out of
// the CRUD audit trail: they write to the dedicated AuthEvent log instead, which this
// controller also exposes for reading.
[ApiController]
[Route("api/[controller]")]
[SkipAudit]
public class AuthController : ControllerBase
{
    private readonly IAuthService _auth;
    private readonly IWebHostEnvironment _env;
    private readonly AppDbContext _db;
    private readonly JwtOptions _jwt;

    public AuthController(IAuthService auth, IWebHostEnvironment env, AppDbContext db, IOptions<JwtOptions> jwt)
    {
        _auth = auth;
        _env = env;
        _db = db;
        _jwt = jwt.Value;
    }

    // Browser sessions (X-Nashira-Session: cookie) keep the refresh token in an HttpOnly cookie and out of
    // the JSON body; every other caller keeps the body contract. See RefreshCookie for the cookie and the
    // CSRF layers.
    [HttpPost("login")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingConfiguration.AuthLogin)]
    public async Task<ActionResult<LoginResponse>> Login([FromBody] LoginRequest request, CancellationToken ct)
    {
        var browser = RefreshCookie.Requested(Request);
        if (browser && RefreshCookie.IsCrossSite(Request)) return CrossSite();
        var result = await _auth.LoginAsync(request, Ip(), UserAgent(), ct);
        if (browser) MoveRefreshTokenToCookie(result);
        return result;
    }

    [HttpPost("refresh")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingConfiguration.AuthRefresh)]
    public async Task<ActionResult<LoginResponse>> Refresh(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RefreshRequest? request, CancellationToken ct)
    {
        // A token in the body is the API contract, whatever else the request carries: rotated in the body,
        // no cookie read or written. Both paths rotate the same way (atomic claim, strict replay).
        if (!string.IsNullOrWhiteSpace(request?.RefreshToken) || !RefreshCookie.Requested(Request))
            return await _auth.RefreshAsync(request ?? new RefreshRequest(), Ip(), UserAgent(), ct);

        if (RefreshCookie.IsCrossSite(Request)) return CrossSite();
        var cookie = RefreshCookie.Read(Request);
        if (cookie is null) return new UnauthorizedObjectResult(new { error = "invalid_credentials" });

        var result = await _auth.RefreshAsync(new RefreshRequest { RefreshToken = cookie }, Ip(), UserAgent(), ct);
        if (IsOk(result))
        {
            MoveRefreshTokenToCookie(result);
        }
        else if (result.Result is not AuthService.RefreshSupersededResult)
        {
            // The cookie's token is dead (unknown, expired, revoked as replay): drop it so the browser stops
            // presenting it. A superseded answer keeps it: the jar already holds, or is about to hold, the
            // token the winning request was given.
            RefreshCookie.Clear(Response, Request);
        }
        return result;
    }

    // Signed in (bearer): the body's token (API clients) and, for the browser session, the cookie's are
    // revoked, each with every successor a concurrent refresh made from it. Not signed in: only the browser
    // session may log out, by its cookie alone (same CSRF layers as refresh). That is what lets the console
    // finish a sign-out whose first attempt failed, after a reload, when it holds no access token.
    [HttpPost("logout")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingConfiguration.AuthGeneric)]
    public async Task<ActionResult> Logout(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RefreshRequest? request, CancellationToken ct)
    {
        var signedIn = User.Identity?.IsAuthenticated == true && User.FindFirstValue(ClaimTypes.NameIdentifier) is not null;
        var browser = RefreshCookie.Requested(Request);
        if (!signedIn && !browser) return new UnauthorizedResult();

        var tokens = new List<string?>();
        if (signedIn) tokens.Add(request?.RefreshToken);
        if (browser)
        {
            if (RefreshCookie.IsCrossSite(Request)) return CrossSite();
            tokens.Add(RefreshCookie.Read(Request));
            RefreshCookie.Clear(Response, Request);
        }
        return await _auth.LogoutAsync(tokens, signedIn ? CurrentUserId() : null, Ip(), UserAgent(), ct);
    }

    // Moves the refresh token of a successful login/refresh from the JSON body into the cookie.
    private void MoveRefreshTokenToCookie(ActionResult<LoginResponse> result)
    {
        if (result.Result is not OkObjectResult { Value: LoginResponse body } || string.IsNullOrEmpty(body.RefreshToken))
            return;
        RefreshCookie.Set(Response, Request, body.RefreshToken,
            DateTimeOffset.UtcNow.AddDays(Math.Max(1, _jwt.RefreshTokenDays)));
        body.RefreshToken = null;
    }

    private static bool IsOk(ActionResult<LoginResponse> result) =>
        result.Result is OkObjectResult { Value: LoginResponse };

    private static ObjectResult CrossSite() =>
        new(new { error = RefreshCookie.CrossSiteError }) { StatusCode = StatusCodes.Status403Forbidden };

    [HttpPost("change-password")]
    [Authorize(Policy = "Viewer")]
    [EnableRateLimiting(RateLimitingConfiguration.AuthGeneric)]
    public Task<ActionResult> ChangePassword([FromBody] ChangePasswordRequest request, CancellationToken ct)
        => _auth.ChangePasswordAsync(request, CurrentUserId(), Ip(), UserAgent(), ct);

    [HttpGet("me")]
    [Authorize(Policy = "Viewer")]
    [PersonalRead]
    [EnableRateLimiting(RateLimitingConfiguration.AuthGeneric)]
    public Task<ActionResult<MeResponse>> Me(CancellationToken ct)
        => _auth.MeAsync(CurrentUserId(), ct);

    // Development-only: creates a company + admin + tokens so you can curl the API.
    // In Production this 404s so there's no leak surface.
    [HttpPost("bootstrap")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingConfiguration.AuthLogin)]
    public async Task<ActionResult<BootstrapResponse>> Bootstrap(CancellationToken ct)
    {
        if (!_env.IsDevelopment()) return NotFound();
        return await _auth.BootstrapAsync(Ip(), UserAgent(), ct);
    }

    // The authentication trail. Admin-only, and the one read on this controller.
    [HttpGet("events")]
    [Authorize(Policy = "Admin")]
    [EnableRateLimiting(RateLimitingConfiguration.ReadHeavy)]
    public async Task<ActionResult<ListResponse<AuthEventSummary>>> Events(
        Guid? userId = null, string? @event = null,
        DateTime? from = null, DateTime? to = null,
        bool includeUnattributed = false,
        int limit = 100, int offset = 0, CancellationToken ct = default)
    {
        (limit, offset) = Pagination.Clamp(limit, offset);

        var q = _db.AuthEvents.AsNoTracking();

        // Sign-in failures for a username that does not exist never resolve to a user.
        // They are kept — a burst of them from one address is account enumeration — but
        // hidden by default, because on a public endpoint they are also the noisiest
        // rows in the table and would bury failures on real accounts.
        if (!includeUnattributed) q = q.Where(e => e.UserId != null);
        if (userId is { } uid) q = q.Where(e => e.UserId == uid);
        if (!string.IsNullOrWhiteSpace(@event)) q = q.Where(e => e.Event == @event);
        if (from is { } f) q = q.Where(e => e.At >= f.ToUniversalTime());
        if (to is { } t) q = q.Where(e => e.At <= t.ToUniversalTime());

        var total = await q.CountAsync(ct);
        var rows = await q.OrderByDescending(e => e.At).Skip(offset).Take(limit).ToListAsync(ct);

        var ids = rows.Where(r => r.UserId is not null).Select(r => r.UserId!.Value).Distinct().ToList();
        var usernames = ids.Count == 0
            ? []
            : await _db.Users.AsNoTracking()
                .Where(u => ids.Contains(u.UserId))
                .ToDictionaryAsync(u => u.UserId, u => u.Username, ct);

        return new OkObjectResult(new ListResponse<AuthEventSummary>
        {
            Items = rows.Select(e => new AuthEventSummary
            {
                AuthEventId = e.AuthEventId,
                At = e.At,
                UserId = e.UserId,
                Username = e.UserId is { } id ? usernames.GetValueOrDefault(id) : null,
                Event = e.Event,
                Ip = e.Ip,
                UserAgent = e.UserAgent,
                Metadata = ParseMetadata(e.MetadataJson),
            }).ToList(),
            Total = total,
            Limit = limit,
            Offset = offset,
        });
    }

    // A row whose metadata will not parse is still a row worth showing; dropping the
    // whole event over its context would hide the event itself.
    private static JsonElement? ParseMetadata(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private string Ip() => ClientIp.Resolve(HttpContext) ?? string.Empty;
    private string UserAgent() => Request.Headers.UserAgent.ToString();
    private Guid CurrentUserId() => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
}
