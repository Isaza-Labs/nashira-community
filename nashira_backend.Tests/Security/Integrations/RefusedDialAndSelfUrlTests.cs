using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.RestExecutor;
using nashira_backend.Services.Git;
using nashira_backend.Services.Integration;
using nashira_backend.Services.Net;
using nashira_backend.Services.Security;
using IntegrationEntity = nashira_backend.Data.Models.Integration;
using Mapping = nashira_backend.Tests.RedirectRefusalMappingTests;

namespace nashira_backend.Tests.Security.Integrations;

// A refused dial is one lookup at the health checker and at GitHub, and the text of
// that failure does not carry the host. Ai:SelfBaseUrl is checked for the shapes the boot
// check claims to reject, plus an IDN host and a trailing dot.
public class RefusedDialAndSelfUrlTests
{
    private const string HealthHost = "health-secret-host.example.test";
    private const string GitHubHost = "github-secret-host.example.test";

    [Fact]
    public async Task the_health_checker_tries_a_refused_address_once_and_hides_the_host()
    {
        using var clients = new RefusingClients();
        var checker = new IntegrationHealthChecker(
            new Mapping.NoAuth(), new Mapping.PassthroughSecrets(), new Mapping.AllowAllGuard(), clients,
            NullLogger<IntegrationHealthChecker>.Instance);
        var integration = new IntegrationEntity
        {
            IntegrationId = Guid.NewGuid(), Name = "example-api", Slug = "example-api", Type = "generic",
            BaseUrl = $"https://{HealthHost}/probe", VerifySsl = true, AllowPrivateNetwork = false, IsActive = true,
        };

        var first = await checker.CheckAsync(integration, default);
        Assert.Equal(IntegrationEntity.StatusUnreachable, first.Status);
        Assert.Equal(1, clients.Attempts);
        Assert.Equal(["integration"], clients.Names);
        Assert.False(string.IsNullOrWhiteSpace(first.Error));
        Assert.DoesNotContain(HealthHost, first.Error);
        Assert.DoesNotContain("127.0.0.1", first.Error);

        var second = await checker.CheckAsync(integration, default);
        Assert.Equal(2, clients.Attempts);
        Assert.DoesNotContain(HealthHost, second.Error);
    }

    [Fact]
    public async Task github_tries_a_refused_address_once_and_hides_the_host()
    {
        await using var db = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"refused-dial-gh-{Guid.NewGuid()}").Options);
        var credentialId = Guid.NewGuid();
        db.Credentials.Add(new Credential
        {
            CredentialId = credentialId, Name = "gh", Type = "git_token", AuthMethod = Credential.AuthMethodToken,
            EncryptedToken = Encoding.UTF8.GetBytes("token-value"), IsActive = true,
        });
        await db.SaveChangesAsync();

        using var clients = new RefusingClients();
        var github = new GitHubService(
            db, new PlainProtector(), new Mapping.AllowAllGuard(), clients,
            Config(("GitHub:ApiBaseUrl", $"https://{GitHubHost}")),
            NullLogger<GitHubService>.Instance);

        var first = await Assert.ThrowsAnyAsync<Exception>(() => github.CreateRepoAsync(
            new GitHubCreateRepoRequest { CredentialId = credentialId, Name = "demo" }, default));
        Assert.Equal(1, clients.Attempts);
        Assert.Equal(["rest_call"], clients.Names);
        var firstText = AllText(first);
        Assert.DoesNotContain(GitHubHost, firstText);
        Assert.DoesNotContain("127.0.0.1", firstText);

        var second = await Assert.ThrowsAnyAsync<Exception>(() => github.CreateRepoAsync(
            new GitHubCreateRepoRequest { CredentialId = credentialId, Name = "demo-2" }, default));
        Assert.Equal(2, clients.Attempts);
        Assert.DoesNotContain(GitHubHost, AllText(second));
    }

    [Theory]
    [InlineData("ws://ws-host.example.test:8080", "ws-host.example.test")]
    [InlineData("javascript:alert(1)", "alert(1)")]
    [InlineData("http://user:s3cret-token@userinfo-host.example.test:8080", "s3cret-token")]
    [InlineData("http://onlyuser@userinfo-host.example.test/", "userinfo-host.example.test")]
    [InlineData("gopher://gopher-host.example.test", "gopher-host.example.test")]
    [InlineData("http://query-host.example.test:8080/?leak-query=1", "leak-query")]
    [InlineData("http://fragment-host.example.test:8080/#frag-token", "frag-token")]
    [InlineData("http://", "http://")]
    [InlineData("not a url at all", "not a url")]
    public void a_bad_self_base_url_refuses_to_boot_without_echoing_the_value(string value, string hidden)
    {
        foreach (var environment in new[] { "Development", "Production" })
        {
            var error = Assert.Throws<InvalidOperationException>(
                () => EgressStartupCheck.ValidateForBoot(Config(("Ai:SelfBaseUrl", value)), environment));
            Assert.Contains("Ai:SelfBaseUrl", error.Message);
            Assert.Contains("Refusing to start", error.Message);
            Assert.DoesNotContain(hidden, error.Message);
            Assert.DoesNotContain(value, error.Message);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void an_empty_self_base_url_is_the_documented_default(string? value)
    {
        var endpoint = EgressStartupCheck.SelfEndpoint(Config(("Ai:SelfBaseUrl", value)));
        Assert.Equal(("http", "localhost", 8080), endpoint);
        EgressStartupCheck.ValidateForBoot(Config(("Ai:SelfBaseUrl", value)), "Production");
    }

    [Theory]
    [InlineData("http://backend.example.test", "http", "backend.example.test", 80)]
    [InlineData("https://backend.example.test", "https", "backend.example.test", 443)]
    [InlineData("http://backend.example.test:80", "http", "backend.example.test", 80)]
    [InlineData("https://backend.example.test:443/api", "https", "backend.example.test", 443)]
    [InlineData("http://backend.example.test:8443/api/", "http", "backend.example.test", 8443)]
    [InlineData("HTTP://Backend.Example.Test:8443/API", "http", "backend.example.test", 8443)]
    [InlineData("http://b\u00fccher.example:8443/api", "http", "xn--bcher-kva.example", 8443)]
    public void a_valid_self_base_url_returns_scheme_idn_host_and_port(
        string value, string scheme, string host, int port)
        => Assert.Equal((scheme, host, port), EgressStartupCheck.SelfEndpoint(Config(("Ai:SelfBaseUrl", value))));

    [Fact]
    public void a_trailing_dot_stays_on_the_host_uri_reports()
    {
        const string raw = "http://trail-dot.example.test.:8443/api";
        var endpoint = EgressStartupCheck.SelfEndpoint(Config(("Ai:SelfBaseUrl", raw)));
        var uri = new Uri(raw);
        Assert.Equal((uri.Scheme, uri.IdnHost, uri.Port), endpoint);
        Assert.EndsWith(".", endpoint.Host);
    }

    [Fact]
    public void same_origin_treats_unicode_and_punycode_as_one_host_and_a_homoglyph_as_another()
    {
        Assert.True(RestOperationExecutor.IsSameOrigin(
            "http://b\u00fccher.example/api/x", "http://xn--bcher-kva.example/other"));
        Assert.True(RestOperationExecutor.IsSameOrigin(
            "https://b\u00fccher.example/api", "https://xn--bcher-kva.example/"));
        Assert.False(RestOperationExecutor.IsSameOrigin(
            "http://b\u00fccher.example:8443/", "http://xn--bcher-kva.example/"));
        Assert.False(RestOperationExecutor.IsSameOrigin(
            "http://ex\u0430mple.test/a", "http://example.test/a"));
        // A trailing root dot names the same host, so such a base URL is screened as the self-call it reaches (its
        // write-only fields included). The self-call transport still pins the exact configured host and refuses the
        // dotted spelling before it connects (SelfCallHostVariantTests): nothing is sent, the session token included.
        Assert.True(RestOperationExecutor.IsSameOrigin(
            "http://localhost.:8080/api", "http://localhost:8080/api"));
    }

    [Fact]
    public async Task the_matching_self_scheme_dials_once_and_the_other_scheme_dials_nothing()
    {
        await using var server = new LoopbackHttpServer();
        var connector = new ForwardingConnector(server.Port, IPAddress.Loopback);
        var resolver = new ScriptedResolver([IPAddress.Loopback]);
        using var provider = EgressTestKit.Provider(
            resolver, connector,
            config: new Dictionary<string, string?>
            {
                [EgressStartupCheck.SelfBaseUrlKey] = $"http://localhost:{server.Port}",
            });
        using var http = provider.GetRequiredService<IHttpClientFactory>().CreateClient(EgressClients.RestSelf);

        var ok = await http.GetAsync($"http://localhost:{server.Port}/x");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(1, resolver.Calls);
        Assert.Single(connector.Requested);

        var error = await Assert.ThrowsAsync<HttpRequestException>(
            () => http.GetAsync($"https://localhost:{server.Port}/x"));
        var refused = EgressTestKit.FindRefusal(error);
        Assert.Equal("not_self_endpoint", refused?.Reason);
        Assert.DoesNotContain("localhost", refused!.Message);
        Assert.Equal(1, resolver.Calls);
        Assert.Single(connector.Requested);
    }

    [Fact]
    public async Task a_trailing_dot_on_the_self_host_is_not_the_same_dial_as_the_bare_host()
    {
        await using var server = new LoopbackHttpServer();
        var connector = new ForwardingConnector(server.Port, IPAddress.Loopback);
        var resolver = new ScriptedResolver([IPAddress.Loopback]);
        using var provider = EgressTestKit.Provider(
            resolver, connector,
            config: new Dictionary<string, string?>
            {
                [EgressStartupCheck.SelfBaseUrlKey] = $"http://localhost.:{server.Port}",
            });
        using var http = provider.GetRequiredService<IHttpClientFactory>().CreateClient(EgressClients.RestSelf);

        var dotted = await http.GetAsync($"http://localhost.:{server.Port}/x");
        Assert.Equal(HttpStatusCode.OK, dotted.StatusCode);
        Assert.Equal(1, resolver.Calls);
        Assert.Single(connector.Requested);

        var bare = await Assert.ThrowsAsync<HttpRequestException>(
            () => http.GetAsync($"http://localhost:{server.Port}/x"));
        Assert.Equal("not_self_endpoint", EgressTestKit.FindRefusal(bare)?.Reason);
        Assert.Equal(1, resolver.Calls);
        Assert.Single(connector.Requested);
    }

    [Fact]
    public async Task the_idn_self_url_is_dialled_under_its_punycode_host()
    {
        await using var server = new LoopbackHttpServer();
        var connector = new ForwardingConnector(server.Port, IPAddress.Loopback);
        var resolver = new ScriptedResolver([IPAddress.Loopback]);
        using var provider = EgressTestKit.Provider(
            resolver, connector,
            config: new Dictionary<string, string?>
            {
                [EgressStartupCheck.SelfBaseUrlKey] = $"http://b\u00fccher.example:{server.Port}",
            });
        using var http = provider.GetRequiredService<IHttpClientFactory>().CreateClient(EgressClients.RestSelf);

        var unicode = await http.GetAsync($"http://b\u00fccher.example:{server.Port}/x");
        Assert.Equal(HttpStatusCode.OK, unicode.StatusCode);
        Assert.Equal(1, resolver.Calls);
        Assert.Single(connector.Requested);

        var punycode = await http.GetAsync($"http://xn--bcher-kva.example:{server.Port}/x");
        Assert.Equal(HttpStatusCode.OK, punycode.StatusCode);
    }

    private sealed class RefusingClients : IHttpClientFactory, IDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly IHttpClientFactory _inner;
        public ScriptedResolver Resolver { get; } = new([IPAddress.Loopback]);
        public List<string> Names { get; } = [];
        public int Attempts => Resolver.Calls;

        public RefusingClients()
        {
            _provider = EgressTestKit.Provider(Resolver, new ForwardingConnector(1));
            _inner = _provider.GetRequiredService<IHttpClientFactory>();
        }

        public HttpClient CreateClient(string name)
        {
            lock (Names) Names.Add(name);
            return _inner.CreateClient(name);
        }

        public void Dispose() => _provider.Dispose();
    }

    private sealed class PlainProtector : ISecretProtector
    {
        public byte[]? Encrypt(string? plaintext) => plaintext is null ? null : Encoding.UTF8.GetBytes(plaintext);
        public string? Decrypt(byte[]? ciphertext) => ciphertext is null ? null : Encoding.UTF8.GetString(ciphertext);
    }

    private static IConfiguration Config(params (string Key, string? Value)[] pairs)
    {
        var values = pairs.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static string AllText(Exception error)
    {
        var text = new StringBuilder();
        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var pending = new Queue<Exception>();
        pending.Enqueue(error);
        while (pending.Count > 0 && seen.Count < 64)
        {
            var current = pending.Dequeue();
            if (!seen.Add(current)) continue;
            text.AppendLine(current.Message);
            if (current is AggregateException aggregate)
                foreach (var child in aggregate.InnerExceptions) pending.Enqueue(child);
            else if (current.InnerException is { } inner)
                pending.Enqueue(inner);
        }
        return text.ToString();
    }
}
