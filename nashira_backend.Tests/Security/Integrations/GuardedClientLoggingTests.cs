using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using nashira_backend.Services.Integration;
using nashira_backend.Services.Mcp;
using nashira_backend.Services.Net;
using nashira_backend.Services.Notifications;

namespace nashira_backend.Tests.Security.Integrations;

// Refusal logs carry a reason category and an id, never the destination. The framework's
// HttpClient logging (request start with the URI, request failure with the transport exception,
// whose text names host:port) sits outside the pinned connector, so the guarded clients are built
// without it. These tests go through the real IHttpClientFactory registration with a provider that
// records every log line, scope and exception at every level.
public class GuardedClientLoggingTests
{
    private const string Host = "secret-host.internal.example";
    private const string Port = "8443";
    private const string Path = "/private/path";
    private static readonly string Url = $"https://{Host}:{Port}{Path}?token=abc";

    private sealed class Capture : ILoggerProvider
    {
        public ConcurrentQueue<(string Category, string Text)> Records { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);
        public void Dispose() { }

        private sealed class Logger(Capture sink, string category) : ILogger
        {
            public IDisposable BeginScope<TState>(TState state) where TState : notnull
            {
                sink.Records.Enqueue((category, $"scope: {state}"));
                return NoScope.Instance;
            }

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                sink.Records.Enqueue((category, $"{formatter(state, exception)} {state} {exception}"));
        }

        private sealed class NoScope : IDisposable
        {
            public static readonly NoScope Instance = new();
            public void Dispose() { }
        }
    }

    // An ordinary (unguarded) client's transport, failing the way a refused connection surfaces.
    private sealed class FailingTransport : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException($"Connection refused ({Host}:{Port})"));
    }

    private static (ServiceProvider Provider, Capture Logs, ForwardingConnector Sockets) Build()
    {
        var logs = new Capture();
        var sockets = new ForwardingConnector(listenerPort: 1);
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders().SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        services.AddSingleton<IUrlGuard>(new PermissiveGuard());
        services.AddSingleton<IEgressResolver>(new ScriptedResolver([IPAddress.Loopback]));
        services.AddSingleton<IEgressSocketConnector>(sockets);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { [EgressStartupCheck.SelfBaseUrlKey] = "http://127.0.0.1:5080" }).Build());
        services.AddGuardedHttpClients();
        services.AddHttpClient("ordinary").ConfigurePrimaryHttpMessageHandler(() => new FailingTransport());
        return (services.BuildServiceProvider(), logs, sockets);
    }

    public static TheoryData<string> GuardedNames()
    {
        var data = new TheoryData<string> { EgressClients.RestSelf, EgressClients.RestSelfInsecure };
        foreach (var name in new[]
                 {
                     "rest_call", "rest_call_insecure", IntegrationHttpClients.Secure, IntegrationHttpClients.Insecure,
                     McpHttpClients.Secure, McpHttpClients.Insecure, NotificationHttpClients.Name,
                 })
        {
            data.Add(EgressClients.Name(name, allowPrivate: false));
            data.Add(EgressClients.Name(name, allowPrivate: true));
        }
        return data;
    }

    [Fact]
    public async Task The_capturing_provider_sees_the_framework_request_logs_of_an_ordinary_client()
    {
        var (provider, logs, _) = Build();
        await using var _p = provider;
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient("ordinary");

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(Url));

        // Without the strip, this is what a guarded client would write too: the URI and host:port.
        Assert.Contains(logs.Records, r => r.Category.StartsWith("System.Net.Http.HttpClient.ordinary", StringComparison.Ordinal));
        Assert.Contains(logs.Records, r => r.Text.Contains(Host, StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(GuardedNames))]
    public async Task A_refused_connection_on_a_guarded_client_logs_no_host_port_or_path(string name)
    {
        var (provider, logs, sockets) = Build();
        await using var _p = provider;
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(name);

        var error = await Record.ExceptionAsync(() => client.GetAsync(Url));

        Assert.NotNull(EgressRefusedException.Find(error));   // refused at connect (loopback)
        Assert.Empty(sockets.Requested);                       // nothing was dialled
        Assert.Contains(logs.Records, r => r.Text.Contains("net.egress.refused", StringComparison.Ordinal)); // the category line
        Assert.DoesNotContain(logs.Records, r => r.Category.StartsWith("System.Net.Http.HttpClient", StringComparison.Ordinal));
        foreach (var (category, text) in logs.Records)
        {
            Assert.DoesNotContain(Host, text, StringComparison.Ordinal);
            Assert.DoesNotContain(Path, text, StringComparison.Ordinal);
            Assert.False(text.Contains(":" + Port, StringComparison.Ordinal), $"{category} logged the port: {text}");
        }
    }
}
