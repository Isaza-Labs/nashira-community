using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using nashira_backend.Services.Net;

namespace nashira_backend.Tests.Security.Integrations;

// Shared doubles for the egress security regression tests. Everything listens on an ephemeral
// loopback port created by the test; nothing reaches a network.
internal static class EgressTestKit
{
    // TEST-NET-3 (RFC 5737): public as far as the address policy is concerned, never routed.
    public static readonly IPAddress PublicTestAddress = IPAddress.Parse("203.0.113.10");

    public static ServiceProvider Provider(
        IEgressResolver resolver, IEgressSocketConnector connector,
        IUrlGuard? guard = null, IDictionary<string, string?>? config = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IUrlGuard>(guard ?? new PermissiveGuard());
        services.AddSingleton(resolver);
        services.AddSingleton(connector);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(config ?? new Dictionary<string, string?>()).Build());
        services.AddGuardedHttpClients();
        return services.BuildServiceProvider();
    }

    public static EgressRefusedException? FindRefusal(Exception? error)
    {
        for (var e = error; e is not null; e = e.InnerException)
            if (e is EgressRefusedException refused) return refused;
        return null;
    }
}

// Answers from a script: call n gets answers[min(n, last)]. Records every host asked for.
internal sealed class ScriptedResolver(params IPAddress[][] answers) : IEgressResolver
{
    private int _calls;
    public List<string> Hosts { get; } = [];
    public int Calls => Volatile.Read(ref _calls);

    public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
    {
        lock (Hosts) Hosts.Add(host);
        var n = Interlocked.Increment(ref _calls) - 1;
        return Task.FromResult(answers[Math.Min(n, answers.Length - 1)]);
    }

    // The same script as a synchronous function, for UrlGuard's test constructor.
    public IPAddress[] Resolve(string host) => ResolveAsync(host, default).GetAwaiter().GetResult();
}

internal sealed class ThrowingResolver : IEgressResolver
{
    public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) =>
        Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound));
}

// Opens a real TCP connection to the loopback listener for the addresses it is told to forward,
// and records every endpoint the pinned connector asked for. Any other address is refused.
internal sealed class ForwardingConnector(int listenerPort, params IPAddress[] forwarded) : IEgressSocketConnector
{
    public List<IPEndPoint> Requested { get; } = [];

    public async ValueTask<Stream> ConnectAsync(IPEndPoint endpoint, CancellationToken ct)
    {
        lock (Requested) Requested.Add(endpoint);
        if (!forwarded.Any(a => a.Equals(endpoint.Address)))
            throw new SocketException((int)SocketError.ConnectionRefused);
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, listenerPort), ct);
        return new NetworkStream(socket, ownsSocket: true);
    }
}
