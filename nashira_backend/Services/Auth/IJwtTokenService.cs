using nashira_backend.Data.Models;

namespace nashira_backend.Services.Auth;

public interface IJwtTokenService
{
    string CreateAccessToken(User user, out DateTime expiresAt);

    string CreateAccessToken(
        Guid userId, string username,
        IEnumerable<string> roles, out DateTime expiresAt);

    // A token for a principal that runs content another user wrote (ICurrentUser.ActsForOthers): with actsForOthers it
    // carries the acts_for_others claim (CurrentUser.ActsForOthersClaim), so a request authenticated with it (a
    // self-API call the run makes) is restricted the same way the run is.
    string CreateAccessToken(
        Guid userId, string username,
        IEnumerable<string> roles, bool actsForOthers, out DateTime expiresAt);
}
