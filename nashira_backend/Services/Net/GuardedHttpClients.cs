using System.Runtime.ExceptionServices;
using System.Collections.Concurrent;
using nashira_backend.Services.Integration;
using nashira_backend.Services.Mcp;
using System.Net.Security;
using Microsoft.Extensions.DependencyInjection.Extensions;
using nashira_backend.Services.Notifications;

namespace nashira_backend.Services.Net;

// Clients whose destinations are checked by UrlGuard must not let the transport
// silently follow a redirect past that check. Keep TLS policy and timeouts intact.
//
// Every guarded client is pinned (PinnedEgress.cs): its transport connects only to an
// address the pinned connector judged at socket time, so DNS rebinding between the
// UrlGuard check and the connection is refused. Each base name is registered twice, once
// per network policy (EgressClients.Name), so each policy has its own handler and its own
// connection pool. A caller picks the client that matches the allowPrivate it passed to
// UrlGuard; picking the public client for a private target fails closed at connect.
public static class GuardedHttpClients
{
    // An overall ceiling for MCP requests. The MCP client runs every operation under its own
    // shorter deadline (McpClient.CallDeadline); this only replaces the infinite HttpClient
    // timeout so that nothing on these clients can wait forever if a caller forgets one.
    internal static readonly TimeSpan McpHttpTimeout = TimeSpan.FromMinutes(3);

    // How long a pooled connection may live. A pinned connection stays on the address it was
    // judged for; bounding its life makes a policy or DNS change take effect within this window.
    internal static readonly TimeSpan PooledConnectionLifetime = TimeSpan.FromMinutes(5);

    public static IServiceCollection AddGuardedHttpClients(this IServiceCollection services)
    {
        services.TryAddSingleton<IEgressResolver, DnsEgressResolver>();
        services.TryAddSingleton<IEgressSocketConnector, TcpEgressSocketConnector>();

        AddBoth(services, "rest_call");
        AddBoth(services, "rest_call_insecure", insecure: true);
        AddBoth(services, IntegrationHttpClients.Secure);
        AddBoth(services, IntegrationHttpClients.Insecure, insecure: true);
        AddBoth(services, McpHttpClients.Secure, timeout: McpHttpTimeout);
        AddBoth(services, McpHttpClients.Insecure, insecure: true, timeout: McpHttpTimeout);
        AddBoth(services, NotificationHttpClients.Name, timeout: TimeSpan.FromSeconds(20));

        // The trusted self-call transport (RestOperationExecutor's isSelfCall path): it may reach
        // loopback, but only the one endpoint named by Ai:SelfBaseUrl. Any other host or port is
        // refused at connect, so selecting this client cannot be used to reach anything else.
        Add(services, EgressClients.RestSelf, sp => SelfPolicy(sp));
        Add(services, EgressClients.RestSelfInsecure, sp => SelfPolicy(sp), insecure: true);
        return services;
    }

    private static void AddBoth(IServiceCollection services, string name, bool insecure = false, TimeSpan? timeout = null)
    {
        Add(services, EgressClients.Name(name, allowPrivate: false), _ => EgressPolicy.Public, insecure, timeout);
        Add(services, EgressClients.Name(name, allowPrivate: true), _ => EgressPolicy.Private, insecure, timeout);
    }

    // The same validation as at boot (EgressStartupCheck): a bad Ai:SelfBaseUrl never builds a transport.
    private static EgressPolicy SelfPolicy(IServiceProvider sp)
    {
        var config = sp.GetService<IConfiguration>() ?? new ConfigurationBuilder().Build();
        var (scheme, host, port) = EgressStartupCheck.SelfEndpoint(config);
        return EgressPolicy.Self(scheme, host, port);
    }

    private static IHttpClientBuilder Add(
        IServiceCollection services, string name, Func<IServiceProvider, EgressPolicy> policy,
        bool insecure = false, TimeSpan? timeout = null)
    {
        var builder = services.AddHttpClient(name)
            .ConfigurePrimaryHttpMessageHandler(sp => CreatePinnedHandler(sp, policy(sp), insecure))
            .AddHttpMessageHandler(sp => new RejectRedirectHandler(sp.GetRequiredService<IUrlGuard>()));
        if (timeout is { } t) builder.ConfigureHttpClient(c => c.Timeout = t);
        return builder;
    }

    internal static SocketsHttpHandler CreatePinnedHandler(IServiceProvider sp, EgressPolicy policy, bool insecure)
    {
        var config = sp.GetService<IConfiguration>();
        var connector = new PinnedConnector(
            policy,
            sp.GetRequiredService<IEgressResolver>(),
            sp.GetRequiredService<IEgressSocketConnector>(),
            allowInternal: config?.GetValue<bool>(EgressStartupCheck.AllowInternalUrlsKey) ?? false,
            logger: sp.GetService<ILoggerFactory>()?.CreateLogger("nashira_backend.Services.Net.PinnedConnector"));

        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            // A proxy would make the connection go to the proxy, and the destination's address would
            // be resolved where neither check can see it. Guarded clients connect directly.
            UseProxy = false,
            ConnectCallback = connector.ConnectAsync,
            PooledConnectionLifetime = PooledConnectionLifetime,
        };
        if (insecure)
        {
            handler.SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = static (_, _, _, _) => true,
            };
        }
        return handler;
    }
}

/// <summary>Names of the guarded clients, one per network policy.</summary>
public static class EgressClients
{
    /// <summary>Appended to a base client name for the variant that may reach RFC-1918 / CGNAT addresses.</summary>
    public const string PrivateSuffix = "+private";

    /// <summary>The trusted self-call transport: only the Ai:SelfBaseUrl endpoint.</summary>
    public const string RestSelf = "rest_call_self";
    public const string RestSelfInsecure = "rest_call_self_insecure";

    /// <summary>The client for <paramref name="baseName"/> under the policy the caller passed to UrlGuard.</summary>
    public static string Name(string baseName, bool allowPrivate) => allowPrivate ? baseName + PrivateSuffix : baseName;
}

// Why a guarded client refused a redirect. A bounded classification, deliberately without
// the target: the Location header belongs to the remote server and may carry anything.
public enum RedirectRefusalReason
{
    /// <summary>Redirects are not followed, and the target was not examined further or was acceptable.</summary>
    Disabled,

    /// <summary>The target failed validation: a blocked address, a failed lookup, a non-HTTP scheme or an unparseable URL.</summary>
    TargetNotAllowed,

    /// <summary>
    /// The request's own time budget ran out while the target was being checked, so the target was
    /// never examined. Refused like any other redirect: the 3xx is final whatever its target was.
    /// </summary>
    TargetNotChecked,
}

/// <summary>
/// The one place where a redirect whose target check was cut off becomes a final refusal. Every
/// sender that owns a budget shorter than its caller's (a per-request timeout, an attempt budget,
/// an HttpClient.Timeout, the MCP call deadline) sends through here. The redirect handler cannot
/// tell the budget's token from the caller's, so the conversion happens where both are known:
/// while the caller's own token is live, an interrupted check becomes
/// <see cref="RedirectRefusedException"/> with <see cref="RedirectRefusalReason.TargetNotChecked"/>
/// (final, fixed text, no host); when the caller's token is cancelled it stays cancellation. A
/// timeout with no redirect involved is untouched and stays whatever the caller makes of it.
/// </summary>
public static class GuardedSend
{
    public static Task<HttpResponseMessage> SendGuardedAsync(
        this HttpClient client, HttpRequestMessage request, CancellationToken budget, CancellationToken caller) =>
        client.SendGuardedAsync(request, HttpCompletionOption.ResponseContentRead, budget, caller);

    public static async Task<HttpResponseMessage> SendGuardedAsync(
        this HttpClient client, HttpRequestMessage request, HttpCompletionOption completion,
        CancellationToken budget, CancellationToken caller)
    {
        try
        {
            return await client.SendAsync(request, completion, budget);
        }
        catch (OperationCanceledException ex) when (RedirectRefusedException.FromInterruptedCheck(ex, caller) is { } final)
        {
            throw final;
        }
    }

    /// <summary>
    /// The same rule around an operation whose sends happen elsewhere (the MCP SDK sends through a
    /// guarded client under the call deadline). Any failure that carries an interrupted check, while
    /// the caller's token is live, becomes the final refusal.
    /// </summary>
    public static async Task<T> FinalOnInterruptedRedirectAsync<T>(Func<Task<T>> operation, CancellationToken caller)
    {
        try
        {
            return await operation();
        }
        catch (Exception ex) when (RedirectRefusedException.FromInterruptedCheck(ex, caller) is { } final)
        {
            throw final;
        }
    }
}

/// <summary>
/// A time budget a sender owns on top of its caller's token (a per-request timeout, an attempt
/// budget, the MCP call deadline). Every such budget in front of a guarded send is created here, so
/// the token of the ORIGINAL caller can always be found behind any number of nested budgets: a
/// budget started from another budget's token records the first one's caller, not the budget. The
/// redirect classifier and <see cref="CallerCancellation"/> ask "did the caller stop waiting?" of
/// that original token, so a budget cancelled at any nesting depth is never mistaken for the caller.
/// </summary>
public sealed class RequestBudget : IDisposable
{
    private static readonly ConcurrentDictionary<CancellationToken, CancellationToken> Originals = new();

    private readonly CancellationTokenSource _source;

    private RequestBudget(CancellationToken caller, TimeSpan budget)
    {
        Caller = OriginalOf(caller);
        _source = CancellationTokenSource.CreateLinkedTokenSource(caller);
        Token = _source.Token;
        Originals[Token] = Caller;
        _source.CancelAfter(budget);
    }

    /// <summary>Starts a budget of <paramref name="budget"/> on top of <paramref name="caller"/>.</summary>
    public static RequestBudget Start(CancellationToken caller, TimeSpan budget) => new(caller, budget);

    /// <summary>The token to send under: cancelled when the budget runs out or the caller cancels.</summary>
    public CancellationToken Token { get; }

    /// <summary>The original caller's token behind this budget (never a budget's own token).</summary>
    public CancellationToken Caller { get; }

    /// <summary>True once the budget or the caller has cancelled.</summary>
    public bool IsCancellationRequested => Token.IsCancellationRequested;

    /// <summary>The original caller behind <paramref name="token"/>: itself unless it is a budget's token.</summary>
    public static CancellationToken OriginalOf(CancellationToken token) =>
        Originals.TryGetValue(token, out var original) ? original : token;

    public void Dispose()
    {
        Originals.TryRemove(Token, out _);
        _source.Dispose();
    }
}

/// <summary>
/// One rule for every place that maps a failure to an error result: when the original caller (see
/// <see cref="RequestBudget"/>) has cancelled, the failure is cancellation, whatever it looks like.
/// It is rethrown as such (an OperationCanceledException as it is, anything else wrapped in one), never
/// turned into a retryable error, a needs-authorization status or a stored error text. Used as the
/// first catch: <c>catch (Exception ex) when (CallerCancellation.Applies(ct)) { CallerCancellation.Throw(ex, ct); throw; }</c>.
/// </summary>
public static class CallerCancellation
{
    public static bool Applies(CancellationToken caller) => RequestBudget.OriginalOf(caller).IsCancellationRequested;

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    public static void Throw(Exception failure, CancellationToken caller)
    {
        if (failure is OperationCanceledException) ExceptionDispatchInfo.Capture(failure).Throw();
        throw new OperationCanceledException("the caller cancelled the request", failure, RequestBudget.OriginalOf(caller));
    }
}

/// <summary>
/// The redirect handler had a 3xx in hand, and the check of its target was cancelled. It is an
/// OperationCanceledException on the same token, so a caller whose own token was cancelled sees
/// ordinary cancellation. A caller that owns a shorter, request-local budget (and whose own token is
/// still live) turns it into a final <see cref="RedirectRefusedException"/> with
/// <see cref="RedirectRefusalReason.TargetNotChecked"/> through <see cref="GuardedSend"/>, instead of
/// reporting a timeout that a retry would repeat.
/// </summary>
public sealed class RedirectCheckInterruptedException(int statusCode, CancellationToken token)
    : OperationCanceledException("the request's time budget ran out before the redirect target was checked", token)
{
    public int StatusCode { get; } = statusCode;
}

// A guarded client refused to follow a redirect. It is an InvalidOperationException so existing
// handlers keep working, but callers that can say something better catch it by type. Every
// refusal, including one for a rejected target, is this type with fixed text: neither the
// Location header nor the validator's own message is carried.
public sealed class RedirectRefusedException(int statusCode, RedirectRefusalReason reason = RedirectRefusalReason.Disabled)
    : InvalidOperationException("HTTP redirects are disabled for guarded requests; configure the final endpoint")
{
    public const string Code = "redirect_refused";

    /// <summary>The redirect status the server answered with.</summary>
    public int StatusCode { get; } = statusCode;

    public RedirectRefusalReason Reason { get; } = reason;

    /// <summary>
    /// What a failure means for a redirect whose target check may have been cut off, judged against
    /// the ORIGINAL caller behind <paramref name="callerToken"/> (see <see cref="RequestBudget"/>):
    /// - null when that caller is cancelled (it stopped waiting, which stays cancellation), or when
    ///   the whole exception graph was searched and holds no interrupted check;
    /// - a <see cref="RedirectRefusedException"/> with <see cref="RedirectRefusalReason.TargetNotChecked"/>
    ///   when an interrupted check is in the graph;
    /// - when a search limit stopped the search before it could say, a final egress refusal with the
    ///   <see cref="EgressRefusedException.IncompleteReason"/> reason, wrapped in an HttpRequestException
    ///   as a transport refusal is: the failure is a budget cut with a live caller, a redirect may have
    ///   been in hand, so it is not reported as a timeout to retry (fail closed).
    /// The search is the same bounded, de-duplicated walk as <see cref="Search"/>.
    /// </summary>
    public static Exception? FromInterruptedCheck(Exception failure, CancellationToken callerToken)
    {
        if (RequestBudget.OriginalOf(callerToken).IsCancellationRequested) return null;
        var outcome = SearchGraph(failure, static e => e is RedirectCheckInterruptedException, out var found);
        return outcome switch
        {
            RedirectSearchOutcome.Found => new RedirectRefusedException(
                ((RedirectCheckInterruptedException)found!).StatusCode, RedirectRefusalReason.TargetNotChecked),
            RedirectSearchOutcome.Incomplete => new HttpRequestException(
                EgressRefusedException.FinalMessage, new EgressRefusedException(EgressRefusedException.IncompleteReason)),
            _ => null,
        };
    }

    /// <summary>The deepest level of an exception graph that is searched (the failure itself is level 0).</summary>
    internal const int MaxSearchDepth = 8;

    /// <summary>The most distinct exceptions examined in one search, however the graph is shaped.</summary>
    internal const int MaxSearchNodes = 64;

    /// <summary>
    /// The most child links followed in one search. Links to an exception that was already examined cost
    /// nothing against <see cref="MaxSearchNodes"/>, so this is what bounds a very wide or repetitive list.
    /// </summary>
    internal const int MaxSearchLinks = 256;

    /// <summary>
    /// Looks for the refusal behind a failure. A client library between the transport and the caller (the
    /// MCP SDK, for one) may wrap what the handler threw, so the graph of inner exceptions (every child of an
    /// <see cref="AggregateException"/> included) is searched instead of relying on the outermost type.
    /// The walk is depth-first and visits children in order. An exception reached again by a shorter path
    /// is searched again from there, so what is found does not depend on which path got to it first.
    /// One node budget, one link budget and one depth limit cover the whole search. There are three answers:
    /// <see cref="RedirectSearchOutcome.Found"/>; <see cref="RedirectSearchOutcome.NotFound"/>, which means
    /// every exception in the graph was examined; and <see cref="RedirectSearchOutcome.Incomplete"/>, which
    /// means a limit stopped the search before it could say. A caller must treat the last one as unknown:
    /// it neither reports a refusal nor reads the exception graph's text.
    /// </summary>
    public static RedirectSearch Search(Exception? error) =>
        SearchGraph(error, static e => e is RedirectRefusedException, out var found) switch
        {
            RedirectSearchOutcome.Found => RedirectSearch.FoundResult((RedirectRefusedException)found!),
            RedirectSearchOutcome.Incomplete => RedirectSearch.IncompleteResult,
            _ => RedirectSearch.NotFoundResult,
        };

    // The bounded walk behind Search and FromInterruptedCheck: depth-first, children in order, each
    // distinct exception examined once per depth (references are compared, so a repeated child costs a
    // link, not a node), and one node budget, one link budget and one depth limit for the whole graph.
    private static RedirectSearchOutcome SearchGraph(Exception? error, Func<Exception, bool> match, out Exception? found)
    {
        found = null;
        if (error is null) return RedirectSearchOutcome.NotFound;

        var depthOf = new Dictionary<Exception, int>(ReferenceEqualityComparer.Instance);
        var cutShort = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var path = new Stack<SearchFrame>();
        var links = 0;

        Exception? entering = error;
        var enteringDepth = 0;
        while (true)
        {
            if (entering is not null)
            {
                var node = entering;
                var depth = enteringDepth;
                entering = null;

                if (depthOf.TryGetValue(node, out var seenAt))
                {
                    // Already searched from here or from a shallower point: nothing new below it.
                    if (seenAt <= depth) continue;
                }
                else if (depthOf.Count >= MaxSearchNodes)
                {
                    return RedirectSearchOutcome.Incomplete;
                }
                depthOf[node] = depth;

                if (match(node))
                {
                    found = node;
                    return RedirectSearchOutcome.Found;
                }

                var children = ChildrenOf(node);
                if (children.Count == 0)
                {
                    cutShort.Remove(node);
                }
                else if (depth + 1 >= MaxSearchDepth)
                {
                    cutShort.Add(node);
                }
                else
                {
                    cutShort.Remove(node);
                    path.Push(new SearchFrame(depth, children));
                }
                continue;
            }

            if (path.Count == 0) break;
            var frame = path.Peek();
            if (frame.Next >= frame.Children.Count)
            {
                path.Pop();
                continue;
            }
            if (++links > MaxSearchLinks) return RedirectSearchOutcome.Incomplete;
            entering = frame.Children[frame.Next++];
            enteringDepth = frame.Depth + 1;
        }

        // An exception whose children sat below the depth limit, and that was not searched again from a
        // shallower point, leaves the answer open.
        return cutShort.Count > 0 ? RedirectSearchOutcome.Incomplete : RedirectSearchOutcome.NotFound;
    }

    private static IReadOnlyList<Exception> ChildrenOf(Exception error) => error switch
    {
        AggregateException aggregate => aggregate.InnerExceptions,
        { InnerException: { } inner } => [inner],
        _ => [],
    };

    private sealed class SearchFrame(int depth, IReadOnlyList<Exception> children)
    {
        public int Depth { get; } = depth;
        public IReadOnlyList<Exception> Children { get; } = children;
        public int Next { get; set; }
    }
}

public enum RedirectSearchOutcome
{
    /// <summary>Every exception in the graph was examined and none is a refusal.</summary>
    NotFound,

    /// <summary>A refusal is in the graph.</summary>
    Found,

    /// <summary>A limit stopped the search; whether the graph holds a refusal is not known.</summary>
    Incomplete,
}

/// <summary>The answer of <see cref="RedirectRefusedException.Search"/>.</summary>
public readonly record struct RedirectSearch
{
    /// <summary>
    /// The error code for a failure whose graph could not be searched in full. It is not a refusal code,
    /// and it is final: repeating the call would run the original request again.
    /// </summary>
    public const string IncompleteCode = "failure_unclassified";

    /// <summary>The fixed text an incomplete search is reported with; nothing from the failure goes in it.</summary>
    public const string IncompleteMessage =
        "MCP call failed; the error details were withheld because the failure could not be fully inspected";

    public RedirectSearchOutcome Outcome { get; private init; }

    /// <summary>The refusal, when <see cref="Outcome"/> is <see cref="RedirectSearchOutcome.Found"/>.</summary>
    public RedirectRefusedException? Refusal { get; private init; }

    public bool IsIncomplete => Outcome == RedirectSearchOutcome.Incomplete;

    internal static RedirectSearch NotFoundResult => new() { Outcome = RedirectSearchOutcome.NotFound };
    internal static RedirectSearch IncompleteResult => new() { Outcome = RedirectSearchOutcome.Incomplete };
    internal static RedirectSearch FoundResult(RedirectRefusedException refusal) =>
        new() { Outcome = RedirectSearchOutcome.Found, Refusal = refusal };
}

// Recheck redirect destinations (including DNS answers), then fail closed rather
// than replaying a request/body or forwarding credentials to a new destination.
// Integrations that redirect must be configured with their final endpoint.
internal sealed class RejectRedirectHandler(IUrlGuard guard) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var response = await base.SendAsync(request, ct);
        if ((int)response.StatusCode is not (300 or 301 or 302 or 303 or 307 or 308))
            return response;

        var status = (int)response.StatusCode;
        try
        {
            if (response.Headers.Location is { } location)
            {
                bool allowed;
                try
                {
                    var target = location.IsAbsoluteUri ? location : new Uri(request.RequestUri!, location);
                    // Judged quietly: the target belongs to the remote server, and the guard's own
                    // logging and error text would repeat its host. Judged under the request's token:
                    // the lookup is synchronous, and a target whose lookup never returns must not hold
                    // the caller past its deadline.
                    allowed = await guard.IsAllowedQuietlyAsync(target.AbsoluteUri, allowPrivate: false, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // Still cancellation (same token), but marked: a 3xx was in hand and its target was
                    // not checked. A caller whose own token is live turns this into a final refusal.
                    throw new RedirectCheckInterruptedException(status, ct);
                }
                catch (Exception)
                {
                    // Whatever the validator or the URI parser said can repeat the Location, so it is
                    // not kept; the refusal says only that the target was not acceptable.
                    allowed = false;
                }
                if (!allowed) throw new RedirectRefusedException(status, RedirectRefusalReason.TargetNotAllowed);
            }
            throw new RedirectRefusedException(status);
        }
        finally
        {
            response.Dispose();
        }
    }
}
