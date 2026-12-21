using System.Security.Claims;

namespace nashira_backend.Services.Identity;

// Reads claims set by JwtBearer authentication. UserId throws when unauthenticated
// so calling a user-scoped service from an anonymous endpoint fails loudly instead
// of silently attributing work to nobody.
public class CurrentUser : ICurrentUser
{
    private readonly IHttpContextAccessor _http;

    public CurrentUser(IHttpContextAccessor http) => _http = http;

    public bool IsAuthenticated =>
        _http.HttpContext?.User.Identity?.IsAuthenticated ?? false;

    public Guid UserId
    {
        get
        {
            var claim = _http.HttpContext?.User.FindFirstValue(ClaimTypes.NameIdentifier)
                ?? throw new InvalidOperationException(
                    "NameIdentifier claim missing — ICurrentUser accessed on an anonymous request.");
            return Guid.Parse(claim);
        }
    }

    public string? Username => _http.HttpContext?.User.FindFirstValue(ClaimTypes.Name);

    public IReadOnlyList<string> Roles =>
        _http.HttpContext?.User.FindAll(ClaimTypes.Role).Select(c => c.Value).ToList()
        ?? (IReadOnlyList<string>)Array.Empty<string>();

    // The claim a token minted for a run acting for others carries (JwtTokenService, for the run's self-API calls):
    // the request it authenticates acts for others too, so the taint survives the loopback. Any value but "false" counts.
    public const string ActsForOthersClaim = "acts_for_others";

    public bool ActsForOthers =>
        _http.HttpContext?.User.FindAll(ActsForOthersClaim)
            .Any(c => !string.Equals(c.Value, "false", StringComparison.OrdinalIgnoreCase)) ?? false;
}
