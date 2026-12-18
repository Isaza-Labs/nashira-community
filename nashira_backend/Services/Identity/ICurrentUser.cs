namespace nashira_backend.Services.Identity;

// Read-only view of the authenticated principal for the current request. Scoped
// to the request so values never cross between concurrent requests. On anonymous
// requests, accessing UserId throws — check IsAuthenticated first.
//
// This replaced ICurrentTenant when multi-tenancy was removed: the company
// dimension is gone, the user identity it also carried is not.
public interface ICurrentUser
{
    Guid UserId { get; }
    string? Username { get; }
    IReadOnlyList<string> Roles { get; }
    bool IsAuthenticated { get; }

    // True when this principal runs content that somebody else wrote (a trigger-fired run whose
    // trigger, workflow, snippet or subflow was last saved by another user). Such a run keeps the
    // bound identity for auditing and self-API calls, but it must not act with what belongs to that
    // identity personally: its owner-only connections and its personal tool grants. See RunAuthority.
    bool ActsForOthers => false;
}
