namespace nashira_backend.Services.Net;

// Fix round 3 (Codex final #2). UrlGuard reports a denied URL as InvalidOperationException, with the
// host in the message; most callers rely on that (they show "SSRF blocked: ..." to an admin). On the
// MCP OAuth and token path, though, a generic exception means "maybe transient": discovery skipped to
// the next probe, and the token service marked the server needs_authorization and returned no token,
// so the MCP request went out without a bearer. There, a guard denial is converted to a final
// EgressRefusedException (fixed text, no host), which the existing refusal handling already treats
// as final. Only the guard call is wrapped, so nothing else is reinterpreted.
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
