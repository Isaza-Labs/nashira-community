namespace nashira_backend.Services.Net;

// SSRF guard. EnsureSafe throws for disallowed targets. allowPrivate lets
// RFC-1918 ranges through (on-prem integrations legitimately live there) but
// loopback, IPv6 local ranges and link-local/metadata are never bypassed by that flag.
public interface IUrlGuard
{
    void EnsureSafe(string url, bool allowPrivate = false);

    // The same check for a caller with a deadline (fix round 2): the host lookup is synchronous in
    // EnsureSafe and cannot be interrupted, so a caller that must give up on time (an MCP call under
    // its deadline) awaits this instead. It throws exactly what EnsureSafe throws, or
    // OperationCanceledException when `ct` fires first. The default runs EnsureSafe inline, which is
    // right for an implementation that does no lookup (test doubles).
    Task EnsureSafeAsync(string url, bool allowPrivate, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        EnsureSafe(url, allowPrivate);
        return Task.CompletedTask;
    }

    // IsAllowedQuietly for a caller with a deadline (fix round 3): the redirect handler judges a
    // redirect target under the request's token, so a lookup that never returns cannot hold the call
    // past its deadline. OperationCanceledException when `ct` fires first. The default runs the
    // synchronous check inline (test doubles).
    Task<bool> IsAllowedQuietlyAsync(string url, bool allowPrivate, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(IsAllowedQuietly(url, allowPrivate));
    }

    // The same decision for an address a remote server supplied (a redirect target): true when it
    // would pass, with nothing logged and nothing thrown that repeats the address. An implementation
    // that does not log can rely on this default.
    bool IsAllowedQuietly(string url, bool allowPrivate = false)
    {
        try
        {
            EnsureSafe(url, allowPrivate);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
