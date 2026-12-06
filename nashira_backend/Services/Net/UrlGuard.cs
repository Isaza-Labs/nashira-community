using System.Net;
using System.Net.Sockets;

namespace nashira_backend.Services.Net;

// Blocks requests to localhost, private ranges, link-local and the cloud
// metadata endpoint. The address rules are EgressAddressPolicy's (see there for the
// full list); RFC-1918 ranges and carrier-grade NAT pass only when allowPrivate=true.
// This check runs before a request is built; the pinned connector in
// GuardedHttpClients runs the same rules again on the address it actually connects to,
// so a DNS answer that changes between the two (rebinding) is refused, not followed.
// Dev bypass: Security:AllowInternalUrls.
// Lifted from flow-weaver.
public sealed class UrlGuard : IUrlGuard
{
    private readonly bool _allowInternal;
    private readonly ILogger<UrlGuard> _logger;
    private readonly Func<string, IPAddress[]> _resolve;

    public UrlGuard(IConfiguration configuration, ILogger<UrlGuard> logger)
        : this(configuration, logger, Dns.GetHostAddresses)
    {
    }

    internal UrlGuard(IConfiguration configuration, ILogger<UrlGuard> logger, Func<string, IPAddress[]> resolve)
    {
        _allowInternal = configuration.GetValue<bool>(EgressStartupCheck.AllowInternalUrlsKey);
        _logger = logger;
        _resolve = resolve;
    }

    public void EnsureSafe(string url, bool allowPrivate = false) => Validate(url, allowPrivate, log: true);

    // The lookup inside Validate is synchronous and takes no token. It runs on the thread pool and the
    // caller stops waiting when `ct` fires; the abandoned lookup finishes (or times out) on its own,
    // and its outcome is observed so it is never an unobserved task exception.
    public async Task EnsureSafeAsync(string url, bool allowPrivate, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_allowInternal) return;
        var work = Task.Run(() => Validate(url, allowPrivate, log: true), CancellationToken.None);
        _ = work.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        await work.WaitAsync(ct);
    }

    // The same thread-pool pattern for the quiet redirect-target check (fix round 3).
    public async Task<bool> IsAllowedQuietlyAsync(string url, bool allowPrivate, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_allowInternal) return true;
        var work = Task.Run(() => IsAllowedQuietly(url, allowPrivate), CancellationToken.None);
        _ = work.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return await work.WaitAsync(ct);
    }

    // The address a remote server asked to be redirected to is data the remote server chose: its host,
    // path and query can carry anything. It gets the same checks, in the same order, but is judged
    // without logging and without an error that repeats it, so the only record of it is the caller's
    // fixed refusal.
    public bool IsAllowedQuietly(string url, bool allowPrivate = false)
    {
        try
        {
            Validate(url, allowPrivate, log: false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // Every denial is an InvalidOperationException (what callers catch) whose text is fixed, with a reason category, and never the URL, the host or the resolved
    // address. That text can reach stored errors, tool results and the model, and a denial that
    // names what an internal name resolves to would make this check a DNS oracle. Logs carry the
    // reason category only; callers log their own ids.
    private void Validate(string url, bool allowPrivate, bool log)
    {
        if (_allowInternal) return;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw Deny(EgressRefusedException.InvalidUrlReason, log);

        var host = uri.IdnHost;

        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host is "127.0.0.1" or "0.0.0.0" or "::1" or "169.254.169.254")
            throw Deny(EgressRefusedException.BlockedHostnameReason, log);

        IPAddress[] addresses;
        try { addresses = IPAddress.TryParse(host, out var literal) ? [literal] : _resolve(host); }
        catch (Exception)
        {
            // A lookup error of any kind refuses (fail closed); its text names the host, so it is not kept.
            throw Deny(EgressRefusedException.DnsResolutionFailedReason, log);
        }

        if (addresses is null || addresses.Length == 0)
            throw Deny(EgressRefusedException.DnsNoAnswerReason, log);

        // Check every DNS answer as well as literals: one refused answer refuses the URL, since
        // the transport may connect to any of them. The rules live in EgressAddressPolicy, which
        // the pinned connector applies again at the socket. Addresses that carry an IPv4 address
        // (mapped, translated, NAT64) are judged by the IPv4 address they carry.
        foreach (var address in addresses)
        {
            var reason = EgressAddressPolicy.DenyReason(address, allowPrivate, out _);
            if (reason is not null) throw Deny(reason, log);
        }

        if (log) _logger.LogDebug("net.url_guard.ok");
    }

    // The refusal (EgressRefusedException) is the inner exception, so callers recover it with
    // EgressRefusedException.FromGuardDenial / Find.
    private InvalidOperationException Deny(string reason, bool log)
    {
        if (log) _logger.LogWarning("net.url_guard.blocked reason={Reason}", Category(reason));
        return EgressRefusedException.GuardDenial(reason);
    }

    // The log form of a reason: "private address" -> private_address.
    internal static string Category(string reason) => reason.Replace(' ', '_').Replace('-', '_').ToLowerInvariant();
}
