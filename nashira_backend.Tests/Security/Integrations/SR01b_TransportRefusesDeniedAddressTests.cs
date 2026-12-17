using System.Net;
using Microsoft.Extensions.DependencyInjection;
using nashira_backend.Services.Integration;
using nashira_backend.Services.Mcp;
using nashira_backend.Services.Net;
using nashira_backend.Services.Notifications;

namespace nashira_backend.Tests.Security.Integrations;

// SR-01b (Hybrid P0): the guarded transports enforce the address policy themselves, whatever the
// pre-check said. This is what makes rebinding harmless: the pre-check's verdict is not trusted at
// connect. Written against the pre-existing API only (AddGuardedHttpClients and a permissive
// IUrlGuard), so the same file runs against main, where it fails: main's transports connect to
// loopback as soon as the pre-check lets a URL through.
public class SR01b_TransportRefusesDeniedAddressTests
{
    [Theory]
    [InlineData("rest_call")]
    [InlineData("rest_call_insecure")]
    [InlineData(IntegrationHttpClients.Secure)]
    [InlineData(IntegrationHttpClients.Insecure)]
    [InlineData(McpHttpClients.Secure)]
    [InlineData(McpHttpClients.Insecure)]
    [InlineData(NotificationHttpClients.Name)]
    public async Task SR01b_a_named_client_never_connects_to_loopback_even_if_the_precheck_passed(string name)
    {
        await using var server = new LoopbackHttpServer();
        var services = new ServiceCollection();
        services.AddSingleton<IUrlGuard>(new PermissiveGuard());
        services.AddGuardedHttpClients();
        using var provider = services.BuildServiceProvider();
        using var http = provider.GetRequiredService<IHttpClientFactory>().CreateClient(name);

        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync($"http://127.0.0.1:{server.Port}/"));

        Assert.Equal(0, server.Connections);
    }
}
