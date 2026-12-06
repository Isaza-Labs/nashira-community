using System.Net;
using System.Net.Sockets;

namespace nashira_backend.Services.Net;

// DNS-rebinding fix for the guarded HTTP clients.
//
// UrlGuard checks a URL before the request is built, but the transport used to resolve the
// host again on its own when it opened the socket. A name that answered with a public address
// for the check and with an internal one a moment later (rebinding) got the internal one.
// The pinned connector closes that gap: it is the transport's ConnectCallback, so it runs at
// the moment a socket is opened, resolves the host once, judges EVERY answer with
// EgressAddressPolicy, and connects only to an address it judged. TLS is untouched: the
// handler still negotiates with the request's host name (SNI and certificate validation),
// only the TCP endpoint is fixed.
//
// Fail closed: a lookup error, an empty answer, or any refused address among several answers
// refuses the connection. The policy (allowPrivate, self-call) is fixed per handler, and every
// policy has its own named client and so its own connection pool (EgressClients): a socket
// opened under a permissive policy can never be reused by a request made under a strict one.

/// <summary>The address policy one pinned handler enforces.</summary>
public sealed record EgressPolicy
{
    /// <summary>RFC-1918 and carrier-grade NAT destinations are allowed.</summary>
    public bool AllowPrivate { get; private init; }

    /// <summary>
    /// The only endpoint this policy may connect to (the trusted self-call transport). When set,
    /// loopback and private addresses are allowed for that endpoint and every other endpoint is refused.
    /// </summary>
    public (string Host, int Port)? SelfEndpoint { get; private init; }

    /// <summary>
    /// The scheme the self endpoint was configured with (http or https). When set, a connection the
    /// transport opens for a request with any other scheme is refused, so an https self endpoint is
    /// never reached in clear text and the reverse. Null only for policies built without a scheme.
    /// </summary>
    public string? SelfScheme { get; private init; }

    public static EgressPolicy Public { get; } = new();
    public static EgressPolicy Private { get; } = new() { AllowPrivate = true };

    public static EgressPolicy Self(string host, int port) =>
        new() { AllowPrivate = true, SelfEndpoint = (NormalizeHost(host), port) };

    public static EgressPolicy Self(string scheme, string host, int port) =>
        new() { AllowPrivate = true, SelfEndpoint = (NormalizeHost(host), port), SelfScheme = scheme.ToLowerInvariant() };

    internal static string NormalizeHost(string host) => host.Trim().TrimStart('[').TrimEnd(']');

    public override string ToString() =>
        SelfEndpoint is not null ? "self" : AllowPrivate ? "private" : "public";
}

/// <summary>Resolves a host name for the pinned connector. Replaceable in tests (a rebinding resolver).</summary>
public interface IEgressResolver
{
    Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct);
}

/// <summary>Opens the TCP connection to an already-judged address. Replaceable in tests.</summary>
public interface IEgressSocketConnector
{
    ValueTask<Stream> ConnectAsync(IPEndPoint endpoint, CancellationToken ct);
}

internal sealed class DnsEgressResolver : IEgressResolver
{
    public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) => Dns.GetHostAddressesAsync(host, ct);
}

internal sealed class TcpEgressSocketConnector : IEgressSocketConnector
{
    public async ValueTask<Stream> ConnectAsync(IPEndPoint endpoint, CancellationToken ct)
    {
        var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(endpoint, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

/// <summary>
/// The pinned connector refused to open a connection. The message is fixed text plus a bounded reason
/// code; it never carries the resolved address or anything a remote party chose.
/// </summary>
public sealed class EgressRefusedException(string reason)
    : IOException(IsDnsReason(reason)
        ? $"Egress refused: the destination's name could not be resolved ({reason})"
        : $"Egress refused: the destination is not allowed ({reason})")
{
    public const string Code = "egress_refused";

    /// <summary>
    /// A bounded reason category, never a host or address: an EgressAddressPolicy phrase
    /// ("private address", "loopback", ...), or one of blocked_hostname, invalid_url,
    /// dns_resolution_failed, dns_no_answer, not_self_endpoint, url_check_refused,
    /// inspection_incomplete.
    /// </summary>
    public string Reason { get; } = reason;

    /// <summary>The message callers report for a policy refusal: fixed text, no host and no address.</summary>
    public const string FinalMessage = "the destination is not allowed by the egress policy; the request was not sent";

    /// <summary>
    /// The message callers report when the destination's name could not be resolved. Such a failure
    /// may be transient, but it is still reported once and not retried automatically: the check that
    /// failed is the one that decides where the request may go.
    /// </summary>
    public const string DnsMessage =
        "the destination's name could not be resolved, so the request was not sent; this is not retried automatically";

    public const string BlockedHostnameReason = "blocked_hostname";
    public const string InvalidUrlReason = "invalid_url";
    public const string DnsResolutionFailedReason = "dns_resolution_failed";
    public const string DnsNoAnswerReason = "dns_no_answer";

    internal static bool IsDnsReason(string reason) => reason is DnsResolutionFailedReason or DnsNoAnswerReason;

    /// <summary>The fixed text to show or store for this refusal (no host, no address).</summary>
    public string PublicMessage => IsDnsReason(Reason) ? DnsMessage : FinalMessage;

    /// <summary>
    /// The refusal behind a URL-check denial (UrlGuard's denial, built by <see cref="GuardDenial"/>,
    /// carries one), or a generic one for a guard that threw a plain InvalidOperationException
    /// (a test double, or another implementation): a guard denial is always a refusal (fail closed).
    /// </summary>
    public static EgressRefusedException FromGuardDenial(Exception denial) =>
        FindConclusive(denial) ?? new EgressRefusedException(EgressPrecheck.DeniedReason);

    /// <summary>
    /// UrlGuard's denial of a URL: a plain InvalidOperationException (what callers and tests catch),
    /// whose message is fixed text with the reason category and never the host, the resolved address
    /// or the URL. The refusal itself is the inner exception, so <see cref="Find"/> and
    /// <see cref="FromGuardDenial"/> recognise the denial wherever it ends up.
    /// </summary>
    public static InvalidOperationException GuardDenial(string reason)
    {
        var refusal = new EgressRefusedException(reason);
        return new InvalidOperationException(refusal.Message, refusal);
    }

    /// <summary>Reason of the refusal <see cref="Find"/> returns when a search limit stopped it.</summary>
    public const string IncompleteReason = "inspection_incomplete";

    internal const int MaxSearchDepth = 8;
    internal const int MaxSearchNodes = 64;
    internal const int MaxSearchLinks = 256;

    /// <summary>
    /// The refusal behind a failure, or null when the whole exception graph was searched and holds none.
    /// The transport wraps what the ConnectCallback threw in an HttpRequestException, and a client library
    /// (the MCP SDK) may wrap that again, so inner exceptions and every child of an AggregateException are
    /// searched, breadth-first. The work is bounded three ways (fix round 2): at most 8 levels deep, 64
    /// distinct exceptions examined, and 256 child links followed (so a very wide aggregate, or one that
    /// repeats the same exception many times, costs no more than that). When a limit stops the search
    /// before it can say, the answer is NOT "absent": it fails closed and returns a refusal with reason
    /// <see cref="IncompleteReason"/>, which callers treat as final (no retry) like any other refusal.
    /// </summary>
    public static EgressRefusedException? Find(Exception? error)
    {
        var found = Search(error, out var incomplete);
        return found ?? (incomplete ? new EgressRefusedException(IncompleteReason) : null);
    }

    /// <summary>
    /// The refusal actually present in the graph, or null, including when the search was stopped by a
    /// limit. For the callers that already have their own final answer for an exception graph that
    /// could not be inspected in full (the MCP handlers report it as failure_unclassified, with the
    /// detail withheld): they keep that answer.
    /// </summary>
    public static EgressRefusedException? FindConclusive(Exception? error) => Search(error, out _);

    private static EgressRefusedException? Search(Exception? error, out bool incomplete)
    {
        incomplete = false;
        if (error is null) return null;
        var queue = new Queue<(Exception Node, int Depth)>();
        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var links = 0;
        queue.Enqueue((error, 0));
        while (queue.Count > 0)
        {
            var (node, depth) = queue.Dequeue();
            if (!seen.Add(node)) continue;
            if (seen.Count > MaxSearchNodes) { incomplete = true; return null; }
            if (node is EgressRefusedException refused) return refused;

            IReadOnlyList<Exception> children = node switch
            {
                AggregateException aggregate => aggregate.InnerExceptions,
                { InnerException: { } inner } => [inner],
                _ => [],
            };
            if (children.Count == 0) continue;
            if (depth + 1 > MaxSearchDepth) { incomplete = true; return null; }
            foreach (var child in children)
            {
                if (++links > MaxSearchLinks) { incomplete = true; return null; }
                queue.Enqueue((child, depth + 1));
            }
        }
        return null;
    }
}

public sealed class PinnedConnector
{
    private readonly EgressPolicy _policy;
    private readonly IEgressResolver _resolver;
    private readonly IEgressSocketConnector _sockets;
    private readonly bool _allowInternal;
    private readonly ILogger? _logger;

    public PinnedConnector(
        EgressPolicy policy, IEgressResolver resolver, IEgressSocketConnector sockets,
        bool allowInternal = false, ILogger? logger = null)
    {
        _policy = policy;
        _resolver = resolver;
        _sockets = sockets;
        _allowInternal = allowInternal;
        _logger = logger;
    }

    public EgressPolicy Policy => _policy;

    /// <summary>The SocketsHttpHandler.ConnectCallback.</summary>
    public ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        // A self policy bound to a scheme refuses a request with another one; without the request
        // to look at, it refuses (fail closed).
        if (_policy.SelfScheme is { } scheme
            && !string.Equals(context.InitialRequestMessage?.RequestUri?.Scheme, scheme, StringComparison.OrdinalIgnoreCase))
            throw Refuse("not_self_endpoint", EgressPolicy.NormalizeHost(context.DnsEndPoint.Host));
        return ConnectAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, ct);
    }

    public async ValueTask<Stream> ConnectAsync(string host, int port, CancellationToken ct)
    {
        var name = EgressPolicy.NormalizeHost(host);

        if (_policy.SelfEndpoint is { } self
            && !(string.Equals(name, self.Host, StringComparison.OrdinalIgnoreCase) && port == self.Port))
            throw Refuse("not_self_endpoint", name);

        IPAddress[] answers;
        if (IPAddress.TryParse(name, out var literal))
        {
            answers = [literal];
        }
        else
        {
            try
            {
                answers = await _resolver.ResolveAsync(name, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                throw Refuse("dns_resolution_failed", name);
            }
        }

        if (answers is null || answers.Length == 0) throw Refuse("dns_no_answer", name);

        // Judge every answer before connecting to any: one refused answer refuses the whole set,
        // the same rule UrlGuard applies, so the two checks cannot disagree about a mixed answer.
        if (!_allowInternal)
        {
            foreach (var address in answers)
            {
                var reason = EgressAddressPolicy.DenyReason(
                    address, _policy.AllowPrivate, out _, allowLoopback: _policy.SelfEndpoint is not null);
                if (reason is not null) throw Refuse(reason, name);
            }
        }

        // Connect only to judged addresses, in answer order.
        Exception? last = null;
        foreach (var address in answers)
        {
            try
            {
                return await _sockets.ConnectAsync(new IPEndPoint(address, port), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is SocketException or IOException)
            {
                last = ex;
            }
        }
        throw last ?? new IOException("connection failed");
    }

    private EgressRefusedException Refuse(string reason, string host)
    {
        // The reason category and the policy only: the host is the request's, and logging it here
        // would record every name a refused caller tried.
        _logger?.LogWarning("net.egress.refused policy={Policy} reason={Reason}", _policy, reason);
        return new EgressRefusedException(reason);
    }
}
