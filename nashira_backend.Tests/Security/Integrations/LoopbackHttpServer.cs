using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using nashira_backend.Services.Net;

namespace nashira_backend.Tests.Security.Integrations;

// Test doubles that use only APIs that exist on main as well, so the main-compatible security
// regression tests (SR-01b, SR-02 UrlGuard) can be compiled against main to show they fail there.

internal sealed class PermissiveGuard : IUrlGuard
{
    public void EnsureSafe(string url, bool allowPrivate = false) { }
}

// A tiny HTTP/1.1 server on loopback: answers every request "200 OK" with keep-alive, counts
// accepted connections and requests. Optionally TLS, recording the SNI name the client sent.
internal sealed class LoopbackHttpServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly X509Certificate2? _certificate;
    private readonly Task _accepting;
    private int _connections;
    private int _requests;

    public LoopbackHttpServer(X509Certificate2? certificate = null)
    {
        _certificate = certificate;
        _listener.Start();
        _accepting = AcceptLoopAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public int Connections => Volatile.Read(ref _connections);
    public int Requests => Volatile.Read(ref _requests);
    public List<string?> SniNames { get; } = [];

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                Interlocked.Increment(ref _connections);
                _ = ServeAsync(client);
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                Stream stream = client.GetStream();
                if (_certificate is not null)
                {
                    var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                    await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificateSelectionCallback = (_, name) =>
                        {
                            lock (SniNames) SniNames.Add(name);
                            return _certificate;
                        },
                    }, _stop.Token);
                    stream = ssl;
                }
                await using (stream)
                {
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    while (!_stop.IsCancellationRequested)
                    {
                        var line = await reader.ReadLineAsync(_stop.Token);
                        if (line is null) return;
                        if (line.Length == 0) continue;
                        while (await reader.ReadLineAsync(_stop.Token) is { Length: > 0 }) { }
                        Interlocked.Increment(ref _requests);
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(
                            "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: keep-alive\r\n\r\nok"), _stop.Token);
                        await stream.FlushAsync(_stop.Token);
                    }
                }
            }
            catch (Exception) { /* client went away or the test ended */ }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        try { await _accepting; } catch { }
        _stop.Dispose();
    }
}
