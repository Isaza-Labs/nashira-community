using System.Net;
using System.Net.Sockets;
using System.Text;
using nashira_backend.Services.Net;

namespace nashira_backend.Services.Git;

// The only way out for libgit2: a loopback HTTP CONNECT proxy that lives for one Git network operation and
// opens exactly one kind of tunnel, to the repository's own host and port.
//
// LibGit2Sharp 0.31 sets libgit2's follow_redirects to "initial" in its own option structs (the managed API
// has no setting, and http.followRedirects in the repository configuration is therefore never consulted), and
// libgit2 resolves and connects on its own. So libgit2 is given this proxy (ProxyOptions) and nothing else:
//   - a CONNECT for any other host or port (a redirect target, for one) is answered 403 before any outbound
//     connection is made;
//   - the host is resolved here, once, every answer is judged by EgressAddressPolicy (the repository's
//     private-network opt-in applies; loopback, link-local, metadata and the other always-refused ranges never
//     pass), and the tunnel goes to the judged address. libgit2 never resolves the destination itself, so a
//     DNS answer that changes after the check (rebinding) cannot redirect the connection;
//   - anything that is not a well-formed CONNECT is refused.
// TLS is end to end inside the tunnel: libgit2 still validates the server certificate against the host name.
internal sealed class GitEgressProxy : IAsyncDisposable
{
    private const int MaxHeaderBytes = 8192;
    private static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(20);

    private readonly TcpListener _listener;
    private readonly string _host;
    private readonly int _port;
    private readonly Func<IPAddress, string?> _judge;
    private readonly IEgressResolver _resolver;
    private readonly Func<IPEndPoint, CancellationToken, Task<Stream>> _connect;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _acceptLoop;
    private readonly List<string> _refused = [];

    private GitEgressProxy(string host, int port, Func<IPAddress, string?> judge, IEgressResolver resolver,
        Func<IPEndPoint, CancellationToken, Task<Stream>> connect)
    {
        _host = host;
        _port = port;
        _judge = judge;
        _resolver = resolver;
        _connect = connect;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start(16);
        _acceptLoop = AcceptAsync();
    }

    /// <summary>The proxy URL to hand to libgit2.</summary>
    public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

    /// <summary>The CONNECT targets refused so far (host:port as asked), for diagnostics and tests.</summary>
    public IReadOnlyList<string> Refused
    {
        get { lock (_refused) return [.. _refused]; }
    }

    public static GitEgressProxy Start(string host, int port, bool allowPrivate, IEgressResolver resolver) =>
        new(host, port, a => EgressAddressPolicy.DenyReason(a, allowPrivate, out _), resolver, ConnectTcpAsync);

    // Tests replace the address judgement (to reach a loopback test server) and the connector.
    internal static GitEgressProxy StartForTest(string host, int port, Func<IPAddress, string?> judge, IEgressResolver resolver,
        Func<IPEndPoint, CancellationToken, Task<Stream>>? connect = null) =>
        new(host, port, judge, resolver, connect ?? ConnectTcpAsync);

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch
            {
                return;
            }
            _ = Task.Run(() => HandleAsync(client));
        }
    }

    // One client connection can carry several requests: libgit2 keeps its connection to the proxy open and,
    // after it closes the TLS session of one tunnel (for example to follow a redirect), writes its next
    // CONNECT into the same connection. So the client side of a tunnel is read record by record (TLS
    // framing); bytes that are not a TLS record start the next request, which is judged like the first.
    private async Task HandleAsync(TcpClient client)
    {
        using var _ = client;
        var downstream = client.GetStream();
        byte? carried = null;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                headerCts.CancelAfter(HeaderTimeout);
                var header = await ReadHeaderAsync(downstream, carried, headerCts.Token);
                carried = null;
                if (header is null) return;
                if (!TryParseConnect(header, out var host, out var port))
                {
                    await RefuseAsync(downstream, "(not a CONNECT)");
                    return;
                }
                if (!string.Equals(host, _host, StringComparison.OrdinalIgnoreCase) || port != _port)
                {
                    await RefuseAsync(downstream, $"{host}:{port}");
                    return;
                }

                var target = await JudgeAsync(host, headerCts.Token);
                if (target is null)
                {
                    await RefuseAsync(downstream, $"{host}:{port}");
                    return;
                }

                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                connectCts.CancelAfter(ConnectTimeout);
                Stream upstream;
                try
                {
                    upstream = await _connect(new IPEndPoint(target, port), connectCts.Token);
                }
                catch
                {
                    await WriteAsync(downstream, "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    return;
                }

                await using (upstream)
                {
                    // Content-Length: 0 because libgit2's HTTP parser otherwise reads the reply's "body" until EOF;
                    // a compliant client ignores the field on a 2xx reply to CONNECT (RFC 9110, 9.3.6).
                    await WriteAsync(downstream, "HTTP/1.1 200 Connection established\r\nContent-Length: 0\r\n\r\n");
                    using var tunnelCts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    var up = PumpClientRecordsAsync(downstream, upstream, tunnelCts.Token);
                    var down = upstream.CopyToAsync(downstream, tunnelCts.Token);
                    var first = await Task.WhenAny(up, down);
                    tunnelCts.Cancel();
                    if (first != up || up.IsFaulted || up.IsCanceled) return;
                    carried = await up;
                    if (carried is null) return;   // the client closed
                }
                // The client started another request on this connection: the tunnel is over; loop to judge it.
            }
        }
        catch
        {
            // a broken tunnel ends the libgit2 operation with a transport error
        }
    }

    // Copies TLS records from the client to the upstream. Returns null when the client closes, or the first
    // byte of something that is not a TLS record (the client's next request on this connection).
    private static async Task<byte?> PumpClientRecordsAsync(Stream downstream, Stream upstream, CancellationToken ct)
    {
        var header = new byte[5];
        var body = new byte[16 * 1024 + 2048];
        while (true)
        {
            if (!await ReadExactAsync(downstream, header, 0, 1, ct)) return null;
            if (header[0] is < 0x14 or > 0x18) return header[0];
            if (!await ReadExactAsync(downstream, header, 1, 4, ct)) return null;
            var length = (header[3] << 8) | header[4];
            await upstream.WriteAsync(header, ct);
            var remaining = length;
            while (remaining > 0)
            {
                var n = await downstream.ReadAsync(body.AsMemory(0, Math.Min(remaining, body.Length)), ct);
                if (n == 0) return null;
                await upstream.WriteAsync(body.AsMemory(0, n), ct);
                remaining -= n;
            }
            await upstream.FlushAsync(ct);
        }
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, int offset, int count, CancellationToken ct)
    {
        while (count > 0)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(offset, count), ct);
            if (n == 0) return false;
            offset += n;
            count -= n;
        }
        return true;
    }

    // One resolution; every answer judged; the first answer is the one connected to.
    private async Task<IPAddress?> JudgeAsync(string host, CancellationToken ct)
    {
        IPAddress[] answers;
        try
        {
            answers = IPAddress.TryParse(host.Trim('[', ']'), out var literal) ? [literal] : await _resolver.ResolveAsync(host, ct);
        }
        catch
        {
            return null;
        }
        if (answers is null || answers.Length == 0) return null;
        foreach (var answer in answers)
            if (_judge(answer) is not null) return null;
        var first = answers[0];
        return first.IsIPv4MappedToIPv6 ? first.MapToIPv4() : first;
    }

    private async Task RefuseAsync(Stream downstream, string asked)
    {
        lock (_refused) _refused.Add(asked);
        await WriteAsync(downstream, "HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
    }

    private static async Task WriteAsync(Stream stream, string text)
    {
        var bytes = Encoding.ASCII.GetBytes(text);
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();
    }

    private static async Task<string?> ReadHeaderAsync(Stream stream, byte? first, CancellationToken ct)
    {
        var buffer = new byte[MaxHeaderBytes];
        var length = 0;
        if (first is { } b) buffer[length++] = b;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length, 1), ct);
            if (read == 0) return null;
            length += read;
            if (length >= 4 && buffer[length - 4] == '\r' && buffer[length - 3] == '\n' && buffer[length - 2] == '\r' && buffer[length - 1] == '\n')
                return Encoding.ASCII.GetString(buffer, 0, length);
        }
        return null;
    }

    // "CONNECT host:port HTTP/1.x". IPv6 literals come bracketed.
    internal static bool TryParseConnect(string header, out string host, out int port)
    {
        host = string.Empty;
        port = 0;
        var line = header.Split("\r\n", 2)[0];
        var parts = line.Split(' ');
        if (parts.Length != 3 || parts[0] != "CONNECT" || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal)) return false;
        var authority = parts[1];
        var colon = authority.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(authority[(colon + 1)..], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535)
            return false;
        host = authority[..colon].Trim('[', ']');
        return host.Length > 0 && host.IndexOfAny([' ', '/', '@', '%']) < 0;
    }

    private static async Task<Stream> ConnectTcpAsync(IPEndPoint endpoint, CancellationToken ct)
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

    private int _disposed;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _stop.Cancel();
        try { _listener.Stop(); } catch { /* already stopped */ }
        try { await _acceptLoop; } catch { /* stopping */ }
        _stop.Dispose();
    }
}
