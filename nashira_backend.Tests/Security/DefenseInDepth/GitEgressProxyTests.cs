using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using LibGit2Sharp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using nashira_backend.Services.Git;
using nashira_backend.Services.Net;

namespace nashira_backend.Tests.Security.DefenseInDepth;

// GitEgressProxy: libgit2's only way out. A tunnel is opened only to the repository's own host and port, to
// an address the proxy resolved and judged itself; anything else (another host, another port, a refused
// address, not a CONNECT) is answered 403 without any outbound connection. With libgit2 over real HTTPS, a
// redirect to another host is refused at the proxy and the redirect target sees no connection.
public sealed class GitEgressProxyTests : IDisposable
{
    private const string Host = "git.example.test";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nashira-git-proxy-" + Guid.NewGuid().ToString("N"));

    public GitEgressProxyTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private sealed class MapResolver(Dictionary<string, IPAddress[]> map) : IEgressResolver
    {
        public int Lookups;
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
        {
            Interlocked.Increment(ref Lookups);
            return map.TryGetValue(host, out var a) ? Task.FromResult(a) : throw new SocketException(11001);
        }
    }

    private static (TcpListener Listener, Func<int> Accepted, Task Loop) Counter()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var accepted = 0;
        var loop = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    var client = await listener.AcceptTcpClientAsync();
                    Interlocked.Increment(ref accepted);
                    _ = Task.Run(async () =>
                    {
                        // An echo server: what a tunnel carries comes back.
                        using var c = client;
                        var s = c.GetStream();
                        var buffer = new byte[1024];
                        int n;
                        while ((n = await s.ReadAsync(buffer)) > 0) await s.WriteAsync(buffer.AsMemory(0, n));
                    });
                }
                catch
                {
                    break;
                }
            }
        });
        return (listener, () => Volatile.Read(ref accepted), loop);
    }

    private static async Task<(string Status, NetworkStream Stream, TcpClient Client)> ConnectViaAsync(GitEgressProxy proxy, string request)
    {
        var uri = new Uri(proxy.Url);
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, uri.Port);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
        var buffer = new byte[256];
        var sb = new StringBuilder();
        while (!sb.ToString().Contains("\r\n\r\n"))
        {
            var n = await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            if (n == 0) break;
            sb.Append(Encoding.ASCII.GetString(buffer, 0, n));
        }
        return (sb.ToString().Split("\r\n")[0], stream, client);
    }

    [Fact]
    public async Task Only_the_repository_host_and_port_get_a_tunnel_to_a_judged_address()
    {
        var (listener, accepted, loop) = Counter();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var resolver = new MapResolver(new()
        {
            [Host] = [IPAddress.Loopback],
            ["other.example.test"] = [IPAddress.Loopback],
        });
        await using (var proxy = GitEgressProxy.StartForTest(Host, port, _ => null, resolver))
        {
            var (ok, stream, client) = await ConnectViaAsync(proxy, $"CONNECT {Host}:{port} HTTP/1.1\r\nHost: {Host}:{port}\r\n\r\n");
            Assert.Equal("HTTP/1.1 200 Connection established", ok);
            // What a Git client tunnels is TLS: one application-data record, echoed back by the test server.
            byte[] record = [0x17, 0x03, 0x03, 0x00, 0x04, (byte)'p', (byte)'i', (byte)'n', (byte)'g'];
            await stream.WriteAsync(record);
            var echo = new byte[record.Length];
            await stream.ReadExactlyAsync(echo);
            Assert.Equal(record, echo);

            // The client's next request on the same connection (libgit2 reuses its proxy connection to follow a
            // redirect) ends the tunnel and is judged like the first: another host is refused.
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT other.example.test:{port} HTTP/1.1\r\n\r\n"));
            var reply = new byte[64];
            var read = await stream.ReadAsync(reply).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.StartsWith("HTTP/1.1 403", Encoding.ASCII.GetString(reply, 0, read));
            client.Dispose();
            Assert.Equal(1, accepted());

            foreach (var refused in new[]
            {
                $"CONNECT other.example.test:{port} HTTP/1.1\r\n\r\n",       // a redirect target
                $"CONNECT {Host}:{port + 1} HTTP/1.1\r\n\r\n",                // another port
                $"GET http://{Host}:{port}/repo.git HTTP/1.1\r\n\r\n",        // not a CONNECT
                "garbage\r\n\r\n",
            })
            {
                var (status, _, c) = await ConnectViaAsync(proxy, refused);
                c.Dispose();
                Assert.StartsWith("HTTP/1.1 403", status);
            }
            await Task.Delay(100);
            Assert.Equal(1, accepted());   // no outbound connection for any refusal
            Assert.Contains($"other.example.test:{port}", proxy.Refused);
        }
        listener.Stop();
        await loop;
    }

    [Fact]
    public async Task The_production_judgement_refuses_loopback_metadata_and_private_without_the_opt_in()
    {
        var (listener, accepted, loop) = Counter();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        foreach (var (answer, allowPrivate) in new[]
        {
            (IPAddress.Loopback, true), (IPAddress.Parse("169.254.169.254"), true), (IPAddress.Parse("10.0.0.5"), false),
        })
        {
            var resolver = new MapResolver(new() { [Host] = [answer] });
            await using var proxy = GitEgressProxy.Start(Host, port, allowPrivate, resolver);
            var (status, _, c) = await ConnectViaAsync(proxy, $"CONNECT {Host}:{port} HTTP/1.1\r\n\r\n");
            c.Dispose();
            Assert.StartsWith("HTTP/1.1 403", status);
        }
        // A name with one refused answer among several is refused as a whole.
        var mixed = new MapResolver(new() { [Host] = [IPAddress.Parse("203.0.113.10"), IPAddress.Loopback] });
        await using (var proxy = GitEgressProxy.Start(Host, port, true, mixed))
        {
            var (status, _, c) = await ConnectViaAsync(proxy, $"CONNECT {Host}:{port} HTTP/1.1\r\n\r\n");
            c.Dispose();
            Assert.StartsWith("HTTP/1.1 403", status);
        }
        Assert.Equal(0, accepted());
        listener.Stop();
        await loop;
    }

    [Fact]
    public async Task The_connection_goes_to_the_address_judged_at_connect_time_not_a_later_answer()
    {
        // The resolver is asked once per tunnel and the tunnel goes to that answer: a name that answers
        // differently afterwards cannot move an established decision (no second lookup by libgit2).
        var connectedTo = new List<IPEndPoint>();
        var resolver = new MapResolver(new() { [Host] = [IPAddress.Parse("203.0.113.10")] });
        await using var proxy = GitEgressProxy.StartForTest(Host, 443,
            a => EgressAddressPolicy.DenyReason(a, false, out _), resolver,
            (endpoint, _) =>
            {
                lock (connectedTo) connectedTo.Add(endpoint);
                return Task.FromResult<Stream>(new MemoryStream());
            });
        var (status, _, c) = await ConnectViaAsync(proxy, $"CONNECT {Host}:443 HTTP/1.1\r\n\r\n");
        c.Dispose();
        Assert.Equal("HTTP/1.1 200 Connection established", status);
        Assert.Equal(1, resolver.Lookups);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("203.0.113.10"), 443), Assert.Single(connectedTo));
    }

    [Theory]
    [InlineData("CONNECT git.example.test:443 HTTP/1.1\r\n\r\n", true, "git.example.test", 443)]
    [InlineData("CONNECT [2001:db8::5]:443 HTTP/1.1\r\n\r\n", true, "2001:db8::5", 443)]
    [InlineData("CONNECT git.example.test HTTP/1.1\r\n\r\n", false, "", 0)]
    [InlineData("CONNECT user@git.example.test:443 HTTP/1.1\r\n\r\n", false, "", 0)]
    [InlineData("CONNECT git.example.test:99999 HTTP/1.1\r\n\r\n", false, "", 0)]
    [InlineData("connect git.example.test:443 HTTP/1.1\r\n\r\n", false, "", 0)]
    public void Connect_lines_are_parsed_strictly(string header, bool ok, string host, int port)
    {
        Assert.Equal(ok, GitEgressProxy.TryParseConnect(header, out var h, out var p));
        if (ok)
        {
            Assert.Equal(host, h);
            Assert.Equal(port, p);
        }
    }

    // The tunnel carries real HTTPS end to end: a standard client through the proxy reaches the repository
    // server and gets its answer; a request to another host through the same proxy is refused.
    [Fact]
    public async Task A_standard_https_client_tunnels_to_the_repository_host_only()
    {
        using var cert = SelfSigned();
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(cert)));
        var app = builder.Build();
        app.Run(ctx => ctx.Response.WriteAsync("hello from the repository server"));
        await app.StartAsync();
        try
        {
            var serverPort = new Uri(app.Urls.First()).Port;
            var resolver = new MapResolver(new() { [Host] = [IPAddress.Loopback], ["other.example.test"] = [IPAddress.Loopback] });
            await using var proxy = GitEgressProxy.StartForTest(Host, serverPort, _ => null, resolver);
            using var handler = new HttpClientHandler
            {
                Proxy = new WebProxy(proxy.Url),
                UseProxy = true,
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
            Assert.Equal("hello from the repository server", await client.GetStringAsync($"https://{Host}:{serverPort}/repo.git"));
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => client.GetStringAsync($"https://other.example.test:{serverPort}/repo.git"));
            Assert.Contains($"other.example.test:{serverPort}", proxy.Refused);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    private static X509Certificate2 SelfSigned()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest($"CN={Host}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(Host);
        request.CertificateExtensions.Add(san.Build());
        using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);
    }

    // libgit2 itself, over HTTPS, through the proxy: the repository server redirects to another host; libgit2
    // follows (LibGit2Sharp's setting), asks the proxy for a tunnel to that host, and is refused. The redirect
    // target never sees a connection.
    [Fact]
    public async Task LibGit2_over_https_cannot_follow_a_redirect_past_the_proxy()
    {
        var (target, accepted, loop) = Counter();
        var targetPort = ((IPEndPoint)target.LocalEndpoint).Port;

        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest($"CN={Host}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(Host);
        request.CertificateExtensions.Add(san.Build());
        using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var cert = X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(cert)));
        var app = builder.Build();
        app.Run(ctx =>
        {
            ctx.Response.StatusCode = 302;
            ctx.Response.Headers.Location = $"https://other.example.test:{targetPort}{ctx.Request.Path}{ctx.Request.QueryString}";
            return Task.CompletedTask;
        });
        await app.StartAsync();
        try
        {
            var serverPort = new Uri(app.Urls.First()).Port;
            var resolver = new MapResolver(new()
            {
                [Host] = [IPAddress.Loopback],
                ["other.example.test"] = [IPAddress.Loopback],
            });
            // Loopback is judged acceptable here only so the test can reach its own servers.
            await using var proxy = GitEgressProxy.StartForTest(Host, serverPort, _ => null, resolver);
            var url = $"https://{Host}:{serverPort}/repo.git";
            await using var call = new GitService.RemoteCall(url, Host, null, proxy);
            var options = call.FetchOptions();
            // The test server's certificate is self-signed; accepted for this host only.
            options.CertificateCheck = (_, _, h) => h == Host ? true : throw new LibGit2SharpException("unexpected host " + h);

            var path = Path.Combine(_root, "repo");
            Repository.Init(path);
            LibGit2SharpException failure;
            using (var repo = new Repository(path))
            {
                repo.Network.Remotes.Add("origin", url);
                failure = Assert.ThrowsAny<LibGit2SharpException>(() =>
                    Commands.Fetch(repo, "origin", Array.Empty<string>(), options, null));
            }
            var wanted = $"other.example.test:{targetPort}";
            for (var i = 0; i < 50 && !proxy.Refused.Contains(wanted); i++) await Task.Delay(100);
            Assert.True(proxy.Refused.Contains(wanted),
                $"the redirect should have reached the proxy and been refused (libgit2 said: {failure.Message}; refused: {string.Join(", ", proxy.Refused)})");
            Assert.Equal(0, accepted());
        }
        finally
        {
            await app.DisposeAsync();
            target.Stop();
            await loop;
        }
    }
}
