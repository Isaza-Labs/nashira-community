namespace nashira_backend.Services.Identity;

// ICurrentUser for contexts with no HTTP request (background services, seeds,
// scheduled work). Call Bind() before using user-scoped services in that scope.
public sealed class MutableCurrentUser : ICurrentUser
{
    private Guid? _userId;
    private string? _username;
    private IReadOnlyList<string> _roles = Array.Empty<string>();

    public void Bind(Guid userId, string? username, IEnumerable<string> roles)
    {
        _userId = userId;
        _username = username;
        _roles = roles.ToList();
    }

    public bool IsAuthenticated => _userId.HasValue;

    public Guid UserId => _userId
        ?? throw new InvalidOperationException("MutableCurrentUser not bound — call Bind() first.");

    public string? Username => _username;

    public IReadOnlyList<string> Roles => _roles;

    // Set by RunAuthority, never cleared within a scope: once a run reaches content another user
    // wrote, nothing personal to the bound user is used for the rest of that run. Bind() leaves it
    // alone, because RunAuthority rebinds the same identity with a lower role.
    public bool ActsForOthers { get; private set; }

    public void MarkActingForOthers() => ActsForOthers = true;
}
