using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Services.Mcp;
using nashira_backend.Services.Net;

namespace nashira_backend.Tests.Security.Integrations;

// SR-01 (Hybrid P0): DNS rebinding. UrlGuard approves a host on its first DNS answer; the
// transport must not then connect wherever a second answer points. The pinned connector
// resolves once at socket time, judges every answer, and connects only to a judged address.
public class SR01_PinnedEgressRebindingTests
{
    private static readonly IPAddress Public = EgressTestKit.PublicTestAddress;

    [Theory]
    [InlineData("rest_call")]
    [InlineData(McpHttpClients.Secure)]
    [InlineData("integration")]
    [InlineData("notifications")]
    [InlineData("rest_call+private")]          // the private policy refuses loopback too
    [InlineData("mcp-insecure+private")]
    [InlineData("integration-insecure")]
    public async Task SR01_a_rebinding_answer_after_the_check_is_refused_at_connect(string client)
    {
        await using var server = new LoopbackHttpServer();
        // First answer (UrlGuard's) is public; the second (the transport's) is loopback.
        var resolver = new ScriptedResolver([Public], [IPAddress.Loopback]);
        var connector = new ForwardingConnector(server.Port, Public, IPAddress.Loopback);
        var guard = new UrlGuard(new ConfigurationBuilder().Build(), NullLogger<UrlGuard>.Instance, resolver.Resolve);
        using var provider = EgressTestKit.Provider(resolver, connector, guard);
        var url = $"http://rebind.test:{server.Port}/";

        guard.EnsureSafe(url); // passes: the first answer is public
        using var http = provider.GetRequiredService<IHttpClientFactory>().CreateClient(client);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync(url));

        Assert.Equal("loopback", EgressTestKit.FindRefusal(error)?.Reason);
        Assert.Empty(connector.Requested);      // nothing was dialled
        Assert.Equal(0, server.Connections);    // and nothing reached the listener
        Assert.Equal(2, resolver.Calls);
    }

    [Fact]
    public async Task SR01_the_connection_goes_to_the_address_that_was_judged()
    {
        await using var server = new LoopbackHttpServer();
        var resolver = new ScriptedResolver([Public]);
        var connector = new ForwardingConnector(server.Port, Public);
        using var provider = EgressTestKit.Provider(resolver, connector);
        using var http = provider.GetRequiredService<IHttpClientFactory>().CreateClient("rest_call");

        using var response = await http.GetAsync($"http://pinned.test:{server.Port}/");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var endpoint = Assert.Single(connector.Requested);
        Assert.Equal(Public, endpoint.Address);
        Assert.Equal(server.Port, endpoint.Port);
        Assert.Equal(["pinned.test"], resolver.Hosts);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("10.0.0.5")]       // private: refused by the public client
    [InlineData("224.0.0.1")]
    [InlineData("::1")]
    public async Task SR01_one_refused_answer_among_several_refuses_the_connection(string bad)
    {
        await using var server = new LoopbackHttpServer();
        var resolver = new ScriptedResolver([Public, IPAddress.Parse(bad)]);
        var connector = new ForwardingConnector(server.Port, Public);
        using var provider = EgressTestKit.Provider(resolver, connector);
        using var http = provider.GetRequiredService<IHttpClientFactory>().CreateClient("rest_call");

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync($"http://mixed.test:{server.Port}/"));

        Assert.NotNull(EgressTestKit.FindRefusal(error));
        Assert.Empty(connector.Requested);
    }

    [Fact]
    public async Task SR01_a_failed_or_empty_lookup_refuses_the_connection()
    {
        await using var server = new LoopbackHttpServer();
        var connector = new ForwardingConnector(server.Port, Public);

        using (var provider = EgressTestKit.Provider(new ThrowingResolver(), connector))
        {
            using var http = provider.GetRequiredService<IHttpClientFactory>().CreateClient("rest_call");
            var error = await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync($"http://nx.test:{server.Port}/"));
            Assert.Equal("dns_resolution_failed", EgressTestKit.FindRefusal(error)?.Reason);
        }
        using (var provider = EgressTestKit.Provider(new ScriptedResolver(Array.Empty<IPAddress>()), connector))
        {
            using var http = provider.GetRequiredService<IHttpClientFactory>().CreateClient("rest_call");
            var error = await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync($"http://empty.test:{server.Port}/"));
            Assert.Equal("dns_no_answer", EgressTestKit.FindRefusal(error)?.Reason);
        }
        Assert.Empty(connector.Requested);
    }

    // Pool isolation: a connection opened under allowPrivate=true must never serve a request made
    // under allowPrivate=false, even to the same host and port. Each policy is its own client and pool.
    [Fact]
    public async Task SR01_a_private_policy_connection_is_not_reused_by_the_public_policy()
    {
        await using var server = new LoopbackHttpServer();
        var privateAddress = IPAddress.Parse("10.0.0.5");
        var resolver = new ScriptedResolver([privateAddress]);
        var connector = new ForwardingConnector(server.Port, privateAddress);
        using var provider = EgressTestKit.Provider(resolver, connector);
        var factory = provider.GetRequiredService<IHttpClientFactory>();
        var url = $"http://pool.test:{server.Port}/";

        using (var priv = factory.CreateClient(EgressClients.Name("rest_call", allowPrivate: true)))
        using (var ok = await priv.GetAsync(url))
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(1, server.Connections);

        using var pub = factory.CreateClient(EgressClients.Name("rest_call", allowPrivate: false));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => pub.GetAsync(url));

        Assert.Equal("private address", EgressTestKit.FindRefusal(error)?.Reason);
        Assert.Equal(1, server.Requests); // the pooled private connection carried nothing more
    }

    // The TCP endpoint is pinned; TLS still negotiates with the request's host name (SNI), and the
    // strict client still validates the certificate.
    [Fact]
    public async Task SR01_tls_keeps_the_host_name_for_sni_and_certificate_validation()
    {
        using var certificate = SelfSigned("sni.test");
        await using var server = new LoopbackHttpServer(certificate);
        var resolver = new ScriptedResolver([Public]);
        var connector = new ForwardingConnector(server.Port, Public);
        using var provider = EgressTestKit.Provider(resolver, connector);
        var factory = provider.GetRequiredService<IHttpClientFactory>();
        var url = $"https://sni.test:{server.Port}/";

        using (var insecure = factory.CreateClient("rest_call_insecure"))
        using (var response = await insecure.GetAsync(url))
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("sni.test", server.SniNames);

        using var strict = factory.CreateClient("rest_call");
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => strict.GetAsync(url));
        Assert.True(HasInner<AuthenticationException>(error), error.ToString());
    }

    private static bool HasInner<T>(Exception? e)
    {
        for (; e is not null; e = e.InnerException) if (e is T) return true;
        return false;
    }

    private static X509Certificate2 SelfSigned(string host)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest($"CN={host}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(host);
        request.CertificateExtensions.Add(san.Build());
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null);
    }
}
