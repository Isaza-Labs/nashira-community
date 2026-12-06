using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Services.Integration;
using nashira_backend.Services.Mcp;
using nashira_backend.Services.Net;
using nashira_backend.Services.Notifications;

namespace nashira_backend.Tests;

public class GuardedHttpClientTests
{
    [Theory]
    [InlineData(300, "http://[fd00::1]/")]
    [InlineData(301, "http://[fc00::1]/")]
    [InlineData(302, "http://[fd00::1]/")]
    [InlineData(303, "http://[fe80::1]/")]
    [InlineData(307, "http://[::ffff:169.254.169.254]/")]
    [InlineData(308, "http://127.0.0.1/")]
    public async Task Redirect_targets_are_checked_without_a_second_request(int status, string target)
    {
        var transport = new ResponseHandler((HttpStatusCode)status, target);
        using var client = new HttpClient(new RejectRedirectHandler(Guard()) { InnerHandler = transport });

        var error = await Assert.ThrowsAsync<RedirectRefusedException>(
            () => client.GetAsync("https://public.invalid/start"));

        // The validator's own message repeats the target, so it is neither kept nor wrapped.
        Assert.Equal(RedirectRefusalReason.TargetNotAllowed, error.Reason);
        Assert.Equal(status, error.StatusCode);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("SSRF", error.ToString());
        Assert.DoesNotContain(target, error.ToString());
        Assert.Equal(1, transport.Requests);
    }

    [Fact]
    public async Task A_relative_redirect_rechecks_dns_for_the_original_host()
    {
        var lookups = 0;
        var guard = new UrlGuard(new ConfigurationBuilder().Build(), NullLogger<UrlGuard>.Instance,
            _ => [IPAddress.Parse(++lookups == 1 ? "2606:4700:4700::1111" : "fd00::1")]);
        guard.EnsureSafe("https://test.invalid/start");
        var transport = new ResponseHandler(HttpStatusCode.Redirect, "/next");
        using var client = new HttpClient(new RejectRedirectHandler(guard) { InnerHandler = transport });

        var error = await Assert.ThrowsAsync<RedirectRefusedException>(
            () => client.GetAsync("https://test.invalid/start"));

        Assert.Equal(RedirectRefusalReason.TargetNotAllowed, error.Reason);
        Assert.DoesNotContain("SSRF", error.ToString());
        Assert.Equal(2, lookups);
        Assert.Equal(1, transport.Requests);
    }

    [Theory]
    [InlineData("https://[2606:4700:4700::1111]/next")]
    [InlineData(null)]
    public async Task Other_redirects_also_fail_closed_instead_of_replaying_credentials(string? location)
    {
        var transport = new ResponseHandler(HttpStatusCode.TemporaryRedirect, location);
        using var client = new HttpClient(new RejectRedirectHandler(Guard()) { InnerHandler = transport });

        var error = await Assert.ThrowsAsync<RedirectRefusedException>(
            () => client.PostAsync("https://public.invalid/start", new StringContent("sensitive-body")));

        Assert.Contains("redirects are disabled", error.Message);
        Assert.Equal(307, error.StatusCode);
        Assert.Equal("redirect_refused", RedirectRefusedException.Code);
        Assert.Equal(1, transport.Requests);
    }

    [Fact]
    public async Task A_normal_response_is_preserved()
    {
        using var client = new HttpClient(new RejectRedirectHandler(Guard())
        {
            InnerHandler = new ResponseHandler(HttpStatusCode.OK, null),
        });
        using var response = await client.GetAsync("https://public.invalid/");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // Exercise the real named-client registration and transport, not just the
    // delegating handler: automatic redirects underneath it would hide the 302.
    // This listener is created by the test on an ephemeral loopback port only.
    //
    // Hybrid P0: the transports are pinned and refuse loopback at connect, so the test
    // names a public documentation address (TEST-NET-3) for its host and a test socket
    // connector carries that one address to the loopback listener. The redirect behaviour
    // under test is unchanged; the "+private" variants are covered as well.
    [Theory]
    [InlineData("rest_call")]
    [InlineData("rest_call_insecure")]
    [InlineData(IntegrationHttpClients.Secure)]
    [InlineData(IntegrationHttpClients.Insecure)]
    [InlineData(McpHttpClients.Secure)]
    [InlineData(McpHttpClients.Insecure)]
    [InlineData(NotificationHttpClients.Name)]
    [InlineData("rest_call" + EgressClients.PrivateSuffix)]
    [InlineData(McpHttpClients.Secure + EgressClients.PrivateSuffix)]
    [InlineData(IntegrationHttpClients.Secure + EgressClients.PrivateSuffix)]
    [InlineData(NotificationHttpClients.Name + EgressClients.PrivateSuffix)]
    [InlineData("rest_call_insecure" + EgressClients.PrivateSuffix)]
    [InlineData(IntegrationHttpClients.Insecure + EgressClients.PrivateSuffix)]
    [InlineData(McpHttpClients.Insecure + EgressClients.PrivateSuffix)]
    public async Task Named_clients_never_follow_a_redirect_in_the_transport(string name)
    {
        var services = new ServiceCollection();
        var guard = new RecordingGuard();
        services.AddSingleton<IUrlGuard>(guard);
        services.AddSingleton<IEgressResolver>(new FixedResolver(IPAddress.Parse("203.0.113.7")));
        services.AddSingleton<IEgressSocketConnector>(new LoopbackForwardingConnector(IPAddress.Parse("203.0.113.7")));
        services.AddGuardedHttpClients();
        using var provider = services.BuildServiceProvider();
        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(name);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var count = 0;
        var server = ServeAsync();

        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var error = await Assert.ThrowsAsync<RedirectRefusedException>(
                () => client.GetAsync($"http://redirect.test:{port}/start", stop.Token));
            Assert.Contains("redirects are disabled", error.Message);
            Assert.Equal(302, error.StatusCode);
            Assert.Equal(1, Volatile.Read(ref count));
            Assert.Single(guard.Urls);
            Assert.EndsWith("/redirected", guard.Urls[0]);
        }
        finally
        {
            await stop.CancelAsync();
            listener.Stop();
            await server;
        }

        async Task ServeAsync()
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    using var connection = await listener.AcceptTcpClientAsync(stop.Token);
                    await using var stream = connection.GetStream();
                    using var reader = new StreamReader(stream, leaveOpen: true);
                    while (await reader.ReadLineAsync(stop.Token) is { Length: > 0 }) { }
                    var current = Interlocked.Increment(ref count);
                    var headers = current == 1
                        ? "HTTP/1.1 302 Found\r\nLocation: /redirected\r\n"
                        : "HTTP/1.1 200 OK\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(
                        headers + "Content-Length: 0\r\nConnection: close\r\n\r\n"), stop.Token);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (SocketException) when (stop.IsCancellationRequested) { }
        }
    }

    private static UrlGuard Guard() => new(new ConfigurationBuilder().Build(), NullLogger<UrlGuard>.Instance);

    internal sealed class FixedResolver(params IPAddress[] answers) : IEgressResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) => Task.FromResult(answers);
    }

    // Connects to the loopback listener when, and only when, asked for the one public test address.
    internal sealed class LoopbackForwardingConnector(IPAddress publicAddress) : IEgressSocketConnector
    {
        public List<IPEndPoint> Requested { get; } = [];

        public async ValueTask<Stream> ConnectAsync(IPEndPoint endpoint, CancellationToken ct)
        {
            lock (Requested) Requested.Add(endpoint);
            if (!endpoint.Address.Equals(publicAddress))
                throw new SocketException((int)SocketError.ConnectionRefused);
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, endpoint.Port), ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
    }

    private sealed class RecordingGuard : IUrlGuard
    {
        public List<string> Urls { get; } = [];
        public void EnsureSafe(string url, bool allowPrivate = false) => Urls.Add(url);
    }

    private sealed class ResponseHandler(HttpStatusCode status, string? location) : HttpMessageHandler
    {
        public int Requests { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            var response = new HttpResponseMessage(status);
            if (location is not null) response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
            return Task.FromResult(response);
        }
    }
}
