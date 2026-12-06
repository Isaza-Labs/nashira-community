using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Mcp;
using nashira_backend.Services.Net;
using nashira_backend.Services.Notifications;
using nashira_backend.Services.Security;
using IntegrationEntity = nashira_backend.Data.Models.Integration;

namespace nashira_backend.Tests.Security.Integrations;

// A redirect is final whatever its target. When the check of a redirect's target is cut short by a
// request-local budget (the OAuth endpoints' per-request budget, a notification attempt's budget)
// while the caller's own token is still live, the outcome is a final redirect refusal: never a
// timeout that is retried, and never a token failure that lets the MCP request go out without a
// bearer. When the caller's own token is cancelled, that stays cancellation.
public class RedirectCheckBudgetTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(15);

    // A guard whose redirect-target check never finishes on its own; it ends only when cancelled.
    private sealed class HangingTargetCheck : IUrlGuard
    {
        public int Checks;
        public void EnsureSafe(string url, bool allowPrivate = false) { }
        public async Task<bool> IsAllowedQuietlyAsync(string url, bool allowPrivate, CancellationToken ct)
        {
            Interlocked.Increment(ref Checks);
            await Task.Delay(Timeout.Infinite, ct);
            return true;
        }
    }

    // Answers every request with a 302 (except the MCP endpoint, which is recorded and answered 500).
    private sealed class RedirectEverything : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (Requests) Requests.Add(request.RequestUri!);
            if (request.RequestUri!.AbsolutePath == "/mcp")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri("https://elsewhere.example.test/next");
            return Task.FromResult(response);
        }
    }

    // Every client is the production redirect handler in front of the redirecting transport.
    private sealed class Clients(IUrlGuard guard, HttpMessageHandler transport) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(new RejectRedirectHandler(guard) { InnerHandler = new NonDisposing(transport) });

        private sealed class NonDisposing(HttpMessageHandler inner) : DelegatingHandler(inner)
        {
            protected override void Dispose(bool disposing) { }
        }
    }

    private sealed class PlainProtector : ISecretProtector
    {
        public byte[]? Encrypt(string? plaintext) => plaintext is null ? null : Encoding.UTF8.GetBytes(plaintext);
        public string? Decrypt(byte[]? ciphertext) => ciphertext is null ? null : Encoding.UTF8.GetString(ciphertext);
    }

    private static AppDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"redirect-budget-{Guid.NewGuid()}").Options);

    private static RedirectRefusedException? FindRedirect(Exception? error)
    {
        var pending = new Stack<(Exception E, int Depth)>();
        if (error is not null) pending.Push((error, 0));
        while (pending.Count > 0)
        {
            var (e, depth) = pending.Pop();
            if (e is RedirectRefusedException r) return r;
            if (depth >= 8) continue;
            if (e is AggregateException a) foreach (var inner in a.InnerExceptions) pending.Push((inner, depth + 1));
            else if (e.InnerException is { } i) pending.Push((i, depth + 1));
        }
        return null;
    }

    [Fact]
    public async Task A_token_refresh_whose_redirect_check_runs_out_of_budget_is_final_and_sends_no_bearerless_request()
    {
        var protector = new PlainProtector();
        await using var db = NewDb();
        var server = new McpServer
        {
            McpServerId = Guid.NewGuid(), Name = "srv", Url = "https://mcp.example.test/mcp", IsActive = true, Enabled = true,
            AuthType = McpServer.AuthOAuthAuthorizationCode, Status = IntegrationEntity.StatusHealthy,
            AuthConfigEncrypted = McpAuthConfigCodec.Encrypt(new McpAuthConfig
            {
                ClientId = "cid", TokenUrl = "https://as.example.test/token",
                AccessToken = "expired", RefreshToken = "refresh-token", ExpiresAt = DateTime.UtcNow.AddHours(-1),
            }, protector),
        };
        db.McpServers.Add(server);
        await db.SaveChangesAsync();
        var guard = new HangingTargetCheck();
        var transport = new RedirectEverything();
        var http = new Clients(guard, transport);
        var scopes = new ServiceCollection().AddSingleton(db).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var oauth = new McpOAuthService(http, guard, NullLogger<McpOAuthService>.Instance) { HttpTimeout = TimeSpan.FromMilliseconds(300) };
        var tokens = new McpTokenService(scopes, protector, guard, http, oauth, NullLogger<McpTokenService>.Instance);
        var connections = new McpConnectionFactory(protector, guard, tokens, db, NullLogger<McpConnectionFactory>.Instance);
        var client = new McpClient(connections, http, NullLoggerFactory.Instance, TimeSpan.FromSeconds(10));

        var error = await Record.ExceptionAsync(() => Task.Run(() => client.ListToolsAsync(server, default)).WaitAsync(Watchdog));

        Assert.IsNotType<TimeoutException>(error);
        var refused = FindRedirect(error);
        Assert.NotNull(refused);
        Assert.Equal(RedirectRefusalReason.TargetNotChecked, refused!.Reason);
        Assert.Equal(302, refused.StatusCode);
        var only = Assert.Single(transport.Requests);                              // the token request, once
        Assert.Equal("/token", only.AbsolutePath);
        Assert.DoesNotContain(transport.Requests, u => u.AbsolutePath == "/mcp");   // no bearer-less MCP request
        Assert.Equal(IntegrationEntity.StatusHealthy, (await db.McpServers.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task When_the_callers_own_token_is_cancelled_it_stays_cancellation()
    {
        var guard = new HangingTargetCheck();
        var transport = new RedirectEverything();
        var oauth = new McpOAuthService(new Clients(guard, transport), guard, NullLogger<McpOAuthService>.Instance)
        {
            HttpTimeout = TimeSpan.FromSeconds(30),
        };
        using var caller = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        var error = await Record.ExceptionAsync(() => oauth.RefreshAsync(
            new McpServer { McpServerId = Guid.NewGuid(), Name = "srv", Url = "https://mcp.example.test/mcp" },
            new McpOAuthMetadata(null, "https://as.example.test/token", null, []), new McpAuthConfig { ClientId = "cid" }, "r",
            caller.Token).WaitAsync(Watchdog));

        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.Null(FindRedirect(error));
        Assert.Equal(1, guard.Checks);
    }

    [Fact]
    public async Task A_notification_whose_redirect_check_runs_out_of_budget_is_one_failed_delivery_not_a_retried_timeout()
    {
        var protector = new PlainProtector();
        await using var db = NewDb();
        var channelId = Guid.NewGuid();
        db.NotificationChannels.Add(new NotificationChannel
        {
            NotificationChannelId = channelId, Name = "example-channel", Slug = "example-channel",
            Kind = NotificationChannel.KindWebhook, WebhookUrlEncrypted = protector.Encrypt("https://hooks.example.test/secret-token"),
            Enabled = true,
        });
        await db.SaveChangesAsync();
        var guard = new HangingTargetCheck();
        var transport = new RedirectEverything();
        var dispatcher = new NotificationDispatcher(db, protector, guard, new Clients(guard, transport), NullLogger<NotificationDispatcher>.Instance)
        {
            Timeout = TimeSpan.FromMilliseconds(300),
        };

        var result = await dispatcher.SendAsync(channelId, "hello", null, default).WaitAsync(Watchdog);

        Assert.False(result.Success);
        Assert.Equal(1, result.Attempts);
        Assert.Single(transport.Requests);
        Assert.Equal("redirect refused; configure the channel's final webhook URL", result.Error);
        Assert.DoesNotContain("timed out", result.Error);
    }

    [Fact]
    public void The_interrupted_check_is_cancellation_and_becomes_a_refusal_only_while_the_caller_is_live()
    {
        using var budget = new CancellationTokenSource();
        budget.Cancel();
        var interrupted = new RedirectCheckInterruptedException(307, budget.Token);
        // HttpClient wraps a cancellation (and its own timeout) before the caller sees it.
        var wrapped = new TaskCanceledException("wrapped", new TimeoutException("timeout", interrupted));

        Assert.IsAssignableFrom<OperationCanceledException>(interrupted);
        var refusal = Assert.IsType<RedirectRefusedException>(RedirectRefusedException.FromInterruptedCheck(wrapped, CancellationToken.None));
        Assert.Equal(RedirectRefusalReason.TargetNotChecked, refusal.Reason);
        Assert.Equal(307, refusal.StatusCode);

        Assert.Null(RedirectRefusedException.FromInterruptedCheck(wrapped, budget.Token));         // caller cancelled
        Assert.Null(RedirectRefusedException.FromInterruptedCheck(new TaskCanceledException(), CancellationToken.None)); // a plain timeout
    }
}
