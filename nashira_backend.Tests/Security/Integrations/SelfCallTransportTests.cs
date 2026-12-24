using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.RestExecutor;
using nashira_backend.Services.Net;

namespace nashira_backend.Tests.Security.Integrations;

// Hybrid P0: trusted self-calls (RestOperationExecutor's isSelfCall path, Ai:SelfBaseUrl) keep
// working through the pinned transports, through a narrow capability: the self-call client may
// reach loopback, but only the one host and port Ai:SelfBaseUrl names.
public class SelfCallTransportTests
{
    private static Dictionary<string, string?> SelfAt(int port) => new() { ["Ai:SelfBaseUrl"] = $"http://localhost:{port}" };

    [Fact]
    public async Task The_self_call_client_reaches_the_configured_self_endpoint_on_loopback()
    {
        await using var server = new LoopbackHttpServer();
        var connector = new ForwardingConnector(server.Port, IPAddress.Loopback);
        using var provider = EgressTestKit.Provider(new ScriptedResolver([IPAddress.Loopback]), connector, config: SelfAt(server.Port));
        using var http = provider.GetRequiredService<IHttpClientFactory>().CreateClient(EgressClients.RestSelf);

        using var response = await http.GetAsync($"http://localhost:{server.Port}/api/workflows");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(IPAddress.Loopback, Assert.Single(connector.Requested).Address);
    }

    [Theory]
    [InlineData("localhost", 1)]          // same host, another port
    [InlineData("other.test", 0)]         // another host, same port
    [InlineData("127.0.0.1", 0)]          // the same address spelled differently is still another endpoint
    public async Task The_self_call_client_refuses_any_other_endpoint(string host, int portOffset)
    {
        await using var server = new LoopbackHttpServer();
        var connector = new ForwardingConnector(server.Port, IPAddress.Loopback);
        using var provider = EgressTestKit.Provider(new ScriptedResolver([IPAddress.Loopback]), connector, config: SelfAt(server.Port));
        using var http = provider.GetRequiredService<IHttpClientFactory>().CreateClient(EgressClients.RestSelf);

        var error = await Assert.ThrowsAsync<HttpRequestException>(
            () => http.GetAsync($"http://{host}:{server.Port + portOffset}/api/workflows"));

        Assert.Equal("not_self_endpoint", EgressTestKit.FindRefusal(error)?.Reason);
        Assert.Empty(connector.Requested);
    }

    [Fact]
    public async Task The_self_endpoint_still_may_not_resolve_to_metadata_or_multicast()
    {
        foreach (var bad in new[] { "169.254.169.254", "224.0.0.1" })
        {
            var connector = new PinnedConnector(
                EgressPolicy.Self("localhost", 8080), new ScriptedResolver([IPAddress.Parse(bad)]), new ForwardingConnector(1));
            await Assert.ThrowsAsync<EgressRefusedException>(async () => await connector.ConnectAsync("localhost", 8080, default));
        }
    }

    [Fact]
    public async Task The_ordinary_clients_refuse_the_self_endpoint()
    {
        await using var server = new LoopbackHttpServer();
        var connector = new ForwardingConnector(server.Port, IPAddress.Loopback);
        using var provider = EgressTestKit.Provider(new ScriptedResolver([IPAddress.Loopback]), connector, config: SelfAt(server.Port));
        var factory = provider.GetRequiredService<IHttpClientFactory>();

        foreach (var name in new[] { "rest_call", EgressClients.Name("rest_call", allowPrivate: true) })
        {
            using var http = factory.CreateClient(name);
            var error = await Assert.ThrowsAsync<HttpRequestException>(
                () => http.GetAsync($"http://localhost:{server.Port}/api/workflows"));
            Assert.Equal("loopback", EgressTestKit.FindRefusal(error)?.Reason);
        }
        Assert.Empty(connector.Requested);
    }

    // The executor picks the self-call client for a built-in spec (no base URL, no integration) and
    // the policy client for every other spec.
    [Theory]
    [InlineData(null, true, true, EgressClients.RestSelf)]
    [InlineData(null, false, true, EgressClients.RestSelfInsecure)]
    [InlineData("https://203.0.113.20", true, true, "rest_call+private")]
    [InlineData("https://203.0.113.20", true, false, "rest_call")]
    [InlineData("https://203.0.113.20", false, false, "rest_call_insecure")]
    [InlineData("https://203.0.113.20", false, true, "rest_call_insecure+private")]
    public async Task The_executor_selects_the_client_for_the_call(string? baseUrl, bool verifySsl, bool allowPrivate, string expected)
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"self-call-{Guid.NewGuid()}").Options);
        db.AiApiSpecs.Add(new AiApiSpec
        {
            AiApiSpecId = Guid.NewGuid(), Api = "example-api", Content = "openapi: 3.0.0", OperationCount = 1,
            BaseUrl = baseUrl, AuthType = "none", IsActive = true, VerifySsl = verifySsl, AllowPrivateNetwork = allowPrivate,
        });
        await db.SaveChangesAsync();
        var factory = new RecordingFactory();
        var executor = new RestOperationExecutor(
            db, new RedirectRefusalMappingTests.OneOperationIndex(), new RedirectRefusalMappingTests.PassthroughSecrets(),
            new RedirectRefusalMappingTests.AllowAllGuard(), new HardeningTestUser(), factory,
            new RedirectRefusalMappingTests.NoAuth(), new ConfigurationBuilder().Build(),
            NullLogger<RestOperationExecutor>.Instance);

        var empty = JsonSerializer.SerializeToElement(new { });
        var result = await executor.ExecuteAsync("get_status", empty, empty, default, CancellationToken.None);

        // The call itself first: a refusal (or any failure before a client is chosen) shows its own reason here, not
        // an empty list of clients below.
        Assert.True(result.Success, $"{result.ErrorCode}: {result.Error}");

        Assert.Equal([expected], factory.Names);
    }

    // A spec with no base URL of its own, linked to an integration, takes the INTEGRATION's policy
    // The spec's own AllowPrivateNetwork=true must not select the private client.
    [Theory]
    [InlineData(false, "rest_call")]
    [InlineData(true, "rest_call+private")]
    public async Task An_inherited_spec_uses_the_integration_policy_not_its_own(bool integrationAllowsPrivate, string expected)
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"self-call-{Guid.NewGuid()}").Options);
        var integrationId = Guid.NewGuid();
        db.Integrations.Add(new Integration
        {
            IntegrationId = integrationId, Name = "netbox", Slug = "netbox", Type = "netbox", BaseUrl = "https://203.0.113.21",
            AllowPrivateNetwork = integrationAllowsPrivate, VerifySsl = true, IsActive = true, Enabled = true,
        });
        db.AiApiSpecs.Add(new AiApiSpec
        {
            AiApiSpecId = Guid.NewGuid(), Api = "example-api", Content = "openapi: 3.0.0", OperationCount = 1,
            BaseUrl = null, IntegrationId = integrationId, AuthType = "none", IsActive = true, AllowPrivateNetwork = true,
        });
        await db.SaveChangesAsync();
        var factory = new RecordingFactory();
        var executor = new RestOperationExecutor(
            db, new RedirectRefusalMappingTests.OneOperationIndex(), new RedirectRefusalMappingTests.PassthroughSecrets(),
            new RedirectRefusalMappingTests.AllowAllGuard(), new HardeningTestUser(), factory,
            new RedirectRefusalMappingTests.NoAuth(), new ConfigurationBuilder().Build(),
            NullLogger<RestOperationExecutor>.Instance);

        var empty = JsonSerializer.SerializeToElement(new { });
        var result = await executor.ExecuteAsync("get_status", empty, empty, default, CancellationToken.None);

        // The call itself first: a refusal (or any failure before a client is chosen) shows its own reason here, not
        // an empty list of clients below.
        Assert.True(result.Success, $"{result.ErrorCode}: {result.Error}");

        Assert.Equal([expected], factory.Names);
    }

    internal sealed class RecordingFactory : IHttpClientFactory
    {
        public List<string> Names { get; } = [];
        public HttpClient CreateClient(string name)
        {
            Names.Add(name);
            return new HttpClient(new OkHandler());
        }
    }

    internal sealed class OkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
    }
}
