using Microsoft.AspNetCore.Mvc.Filters;
using nashira_backend.Exceptions;

namespace nashira_backend.Services.Identity;

/// <summary>
/// Marks a read as personal to the signed-in user (their own profile, their own account): a principal acting for
/// others (<see cref="ICurrentUser.ActsForOthers"/>) is refused it like a write. See <see cref="ActingForOthersFilter"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = true)]
public sealed class PersonalReadAttribute : Attribute;

/// <summary>
/// Global MVC filter: a request whose principal acts for others (a token carrying the <c>acts_for_others</c> claim,
/// <see cref="CurrentUser.ActsForOthersClaim"/>) changes nothing and reads nothing personal. Such a token names the
/// user whose trigger fired a run that reached content somebody else wrote; acting on that user's behalf here would
/// let the content's author write as them (a trigger, workflow or snippet stamped with their id, and later run with
/// their full role), decide their approvals or read their personal data.
/// <para>
/// No such token is minted any more (a run acting for others is refused the session token), so this only matters for
/// one minted before that change and still within its lifetime, or for any future path that mints one: defense in
/// depth. Untainted principals, anonymous requests and safe reads are unaffected; personal reads opt in with
/// <see cref="PersonalReadAttribute"/>, and reads filtered by owner use <c>ConnectionAccess.OwnerIdentity</c>.
/// </para>
/// </summary>
public sealed class ActingForOthersFilter : IAuthorizationFilter
{
    public const string RefusedCode = "acting_for_others";

    public const string RefusedMessage =
        "This request runs content another user wrote, so it cannot change anything or read anything personal to the signed-in user";

    private static readonly HashSet<string> Safe =
        new(StringComparer.OrdinalIgnoreCase) { "GET", "HEAD", "OPTIONS", "TRACE" };

    public void OnAuthorization(AuthorizationFilterContext context)
    {
        var http = context.HttpContext;
        var user = http.RequestServices.GetService<ICurrentUser>();
        if (user is null || !Refuses(user, http.Request.Method,
                context.ActionDescriptor.EndpointMetadata.OfType<PersonalReadAttribute>().Any()))
            return;
        throw new ForbiddenException(RefusedMessage, RefusedCode);
    }

    /// <summary>True when <paramref name="user"/> may not make this request: it acts for others, and the method is
    /// not a safe read or the read is personal.</summary>
    public static bool Refuses(ICurrentUser user, string method, bool personalRead)
    {
        bool tainted;
        // A principal whose claims cannot be read is not trusted to be untainted.
        try { tainted = user.ActsForOthers; }
        catch (Exception) { tainted = true; }
        return tainted && (personalRead || !Safe.Contains(method));
    }
}
