using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.RestExecutor;
using nashira_backend.Services.Mcp;
using nashira_backend.Services.Net;
using Mapping = nashira_backend.Tests.RedirectRefusalMappingTests;

namespace nashira_backend.Tests.Security.Integrations;

// Refusal and probe-failure logs carry a reason category and an id, not the host or URL a caller
// asked for: a log of every refused name would itself be a record of what was probed.
public class RefusalLogContentTests
{
    [Fact]
    public async Task The_connector_refusal_log_has_the_reason_and_policy_but_not_the_host()
    {
        var log = new RedirectTargetRefusalTests.CapturingLogger<PinnedConnector>();
        var connector = new PinnedConnector(EgressPolicy.Public, new ScriptedResolver([IPAddress.Parse("10.1.2.3")]),
            new ForwardingConnector(1), logger: log);

        await Assert.ThrowsAsync<EgressRefusedException>(async () => await connector.ConnectAsync("secret-host.example.test", 443, default));

        Assert.Contains("net.egress.refused", log.Text);
        Assert.Contains("reason=private address", log.Text);
        Assert.DoesNotContain("secret-host", log.Text);
        Assert.DoesNotContain("10.1.2.3", log.Text);
    }

    [Fact]
    public async Task A_connector_dns_failure_has_its_own_reason_and_wording()
    {
        var connector = new PinnedConnector(EgressPolicy.Public, new ThrowingResolver(), new ForwardingConnector(1));

        var error = await Assert.ThrowsAsync<EgressRefusedException>(async () => await connector.ConnectAsync("gone.example.test", 443, default));

        Assert.Equal(EgressRefusedException.DnsResolutionFailedReason, error.Reason);
        Assert.Equal(EgressRefusedException.DnsMessage, error.PublicMessage);
        Assert.DoesNotContain("gone.example.test", error.Message);
    }

    // Every discovery probe fails with an exception that names the probe URL.
    private sealed class FailingProbes : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Failing());
        private sealed class Failing : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                throw new HttpRequestException($"Connection refused ({request.RequestUri!.Host}:443)");
        }
    }

    [Fact]
    public async Task The_discovery_probe_failure_log_has_the_server_id_and_error_type_only()
    {
        var log = new RedirectTargetRefusalTests.CapturingLogger<McpOAuthService>();
        var oauth = new McpOAuthService(new FailingProbes(), new PermissiveGuard(), log);
        var server = new McpServer { McpServerId = Guid.NewGuid(), Name = "srv", Url = "https://probe-host.example.test/mcp" };

        await Assert.ThrowsAsync<McpOAuthFailedException>(() => oauth.ResolveMetadataAsync(server, new McpAuthConfig(), default));

        Assert.Contains("mcp.oauth.discovery_probe_failed", log.Text);
        Assert.Contains(server.McpServerId.ToString(), log.Text);
        Assert.Contains(nameof(HttpRequestException), log.Text);
        Assert.DoesNotContain("probe-host", log.Text);
    }

    [Fact]
    public async Task The_rest_redirect_refusal_log_has_no_host()
    {
        using var db = Mapping.NewDb();
        var log = new RedirectTargetRefusalTests.CapturingLogger<RestOperationExecutor>();
        var executor = await Mapping.NewExecutorAsync(db, new Mapping.RedirectingFactory(), log);

        var empty = JsonSerializer.SerializeToElement(new { });
        var result = await executor.ExecuteAsync("get_status", empty, empty, default, CancellationToken.None);

        Assert.Equal(RedirectRefusedException.Code, result.ErrorCode);
        var line = Assert.Single(log.Text.Split('\n'), l => l.Contains("rest.executor.redirect_refused"));
        Assert.DoesNotContain("203.0.113.20", line);
    }

    // Every line the REST executor logs for one operation, including the begin and error lines,
    // carries the operation id and fixed fields, never the request's host.
    private sealed class FailingTransport(Exception error) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Fails(error));
        private sealed class Fails(Exception error) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => throw error;
        }
    }

    [Theory]
    [InlineData(true)]  // the pinned transport refused the address
    [InlineData(false)] // an ordinary transport error that names host:port
    public async Task The_rest_executor_logs_no_host_on_any_line(bool refused)
    {
        using var db = Mapping.NewDb();
        var log = new RedirectTargetRefusalTests.CapturingLogger<RestOperationExecutor>();
        Exception error = refused
            ? new HttpRequestException("Connection refused (203.0.113.20:443)", new EgressRefusedException("loopback"))
            : new HttpRequestException("Connection refused (203.0.113.20:443)");
        var executor = await Mapping.NewExecutorAsync(db, new FailingTransport(error), log);

        var empty = JsonSerializer.SerializeToElement(new { });
        await executor.ExecuteAsync("get_status", empty, empty, default, CancellationToken.None);

        Assert.Contains("rest.executor.begin", log.Text);
        Assert.Contains(refused ? "rest.executor.egress_refused" : "rest.executor.http_error", log.Text);
        Assert.DoesNotContain("203.0.113.20", log.Text);
    }
}
