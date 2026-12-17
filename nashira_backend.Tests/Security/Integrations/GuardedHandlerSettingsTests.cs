using System.Net;
using Microsoft.Extensions.DependencyInjection;
using nashira_backend.Services.Integration;
using nashira_backend.Services.Mcp;
using nashira_backend.Services.Net;
using nashira_backend.Services.Notifications;

namespace nashira_backend.Tests.Security.Integrations;

// Every guarded client, as registered for production, ends in a SocketsHttpHandler that connects
// directly (no proxy: a proxy would resolve the destination where neither check can see it), does
// not follow redirects, connects through the pinned connector, and recycles pooled connections so a
// long-lived connection does not outlive a DNS change indefinitely.
public class GuardedHandlerSettingsTests
{
    public static TheoryData<string> GuardedNames()
    {
        var names = new TheoryData<string>();
        foreach (var name in new[]
                 {
                     "rest_call", "rest_call_insecure", IntegrationHttpClients.Secure, IntegrationHttpClients.Insecure,
                     McpHttpClients.Secure, McpHttpClients.Insecure, NotificationHttpClients.Name,
                 })
        {
            names.Add(EgressClients.Name(name, allowPrivate: false));
            names.Add(EgressClients.Name(name, allowPrivate: true));
        }
        names.Add(EgressClients.RestSelf);
        names.Add(EgressClients.RestSelfInsecure);
        return names;
    }

    [Theory]
    [MemberData(nameof(GuardedNames))]
    public void The_primary_handler_connects_directly_through_the_pinned_connector(string name)
    {
        using var provider = EgressTestKit.Provider(new ScriptedResolver([IPAddress.Loopback]), new ForwardingConnector(1));
        var handler = provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(name);

        var sawRedirectGuard = false;
        HttpMessageHandler? current = handler;
        while (current is DelegatingHandler delegating)
        {
            sawRedirectGuard |= delegating is RejectRedirectHandler;
            current = delegating.InnerHandler;
        }
        var primary = Assert.IsType<SocketsHttpHandler>(current);

        Assert.True(sawRedirectGuard);
        Assert.False(primary.UseProxy);
        Assert.Null(primary.Proxy);
        Assert.False(primary.AllowAutoRedirect);
        Assert.NotNull(primary.ConnectCallback);
        Assert.Equal(TimeSpan.FromMinutes(5), primary.PooledConnectionLifetime);
    }
}
