namespace nashira_backend.Services.Net;

// UrlGuard reports a denied URL as an InvalidOperationException (fixed text, the refusal as its
// inner exception). On the MCP OAuth and token path a generic exception means "maybe transient":
// discovery would skip to the next probe, and the token service would mark the server
// needs_authorization and return no token, so the MCP request would go out without a bearer. There,
// a guard denial is rethrown as the EgressRefusedException it carries, which the refusal handling
// treats as final. Only the guard call is wrapped, so nothing else is reinterpreted.
public static class EgressPrecheck
{
    public const string DeniedReason = "url_check_refused";

    public static async Task EnsureAllowedAsync(this IUrlGuard guard, string url, bool allowPrivate, CancellationToken ct)
    {
        try
        {
            await guard.EnsureSafeAsync(url, allowPrivate, ct);
        }
        catch (InvalidOperationException ex)
        {
            // The refusal UrlGuard's denial carries (with its reason category), or a generic one for
            // another guard implementation. Either way: final, fixed text, no host.
            throw EgressRefusedException.FromGuardDenial(ex);
        }
    }
}
