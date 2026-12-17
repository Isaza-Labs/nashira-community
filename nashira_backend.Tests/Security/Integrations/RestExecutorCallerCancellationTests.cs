using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.RestExecutor;
using nashira_backend.Services.Integration;
using nashira_backend.Services.Net;
using IntegrationEntity = nashira_backend.Data.Models.Integration;
using Mapping = nashira_backend.Tests.RedirectRefusalMappingTests;

namespace nashira_backend.Tests.Security.Integrations;

// The REST executor applies one rule to its caller's token at both stages (authentication and the
// API request): when the caller stopped waiting the answer is cancellation, even if a refusal arrives
// with it; when only a budget ran out (the executor's own, or a budget the caller's token belongs to)
// the answer is the same retryable timeout at both stages. A refusal during authentication is logged
// with its reason category and never the host.
public class RestExecutorCallerCancellationTests
{
    private const string Secret = "secret-api.internal.example";
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(20);
    private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(new { });

    private static Exception Refusal() =>
        new HttpRequestException($"Connection refused ({Secret}:8443)", new EgressRefusedException("loopback address"));

    // Authentication waits for cancellation (when told to) and then fails as given; with no failure it
    // applies nothing.
    private sealed class Auth(bool waitForCancellation, Func<Exception>? failure) : IIntegrationAuthApplier
    {
        public async Task ApplyAsync(HttpRequestMessage request, IntegrationEntity integration, CancellationToken ct)
        {
            if (waitForCancellation)
            {
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) when (failure is not null) { }
            }
            if (failure is not null) throw failure();
        }
    }

    // The API request waits for cancellation and then fails as given, or (with no failure) answers the
    // cancellation as a transport does.
    private sealed class Api(Func<Exception>? failure) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) when (failure is not null) { throw failure(); }
            throw new InvalidOperationException("unreachable");
        }
    }

    private sealed class Clients(HttpMessageHandler api) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(api, disposeHandler: false) { Timeout = TimeSpan.FromMinutes(3) };
    }

    private static async Task<(AppDbContext Db, RestOperationExecutor Executor)> Executor(
        IIntegrationAuthApplier auth, HttpMessageHandler api, ILogger<RestOperationExecutor>? logger = null)
    {
        var db = Mapping.NewDb();
        var integrationId = Guid.NewGuid();
        db.Integrations.Add(new IntegrationEntity
        {
            IntegrationId = integrationId, Name = "example-api", Slug = "example-api", Type = "generic",
            BaseUrl = $"https://{Secret}:8443", IsActive = true, Enabled = true,
        });
        db.AiApiSpecs.Add(new AiApiSpec
        {
            AiApiSpecId = Guid.NewGuid(), Api = "example-api", Content = "openapi: 3.0.0", OperationCount = 1,
            BaseUrl = null, IntegrationId = integrationId, AuthType = "none", AllowPrivateNetwork = false, IsActive = true,
        });
        await db.SaveChangesAsync();
        var executor = new RestOperationExecutor(db, new Mapping.OneOperationIndex(), new Mapping.PassthroughSecrets(), new Mapping.AllowAllGuard(),
            new HardeningTestUser(), new Clients(api), auth, new ConfigurationBuilder().Build(),
            logger ?? NullLogger<RestOperationExecutor>.Instance)
        {
            RequestTimeout = Long,
        };
        return (db, executor);
    }

    private static Task<RestExecutionResult> Execute(RestOperationExecutor executor, CancellationToken ct) =>
        executor.ExecuteAsync("get_status", Empty, Empty, default, ct).WaitAsync(Watchdog);

    // ── the caller stopped waiting ─────────────────────────────────────────

    [Fact]
    public async Task A_cancelled_caller_sees_cancellation_when_authentication_fails_with_a_refusal_as_it_cancels()
    {
        var (db, executor) = await Executor(new Auth(waitForCancellation: true, Refusal), new Api(null));
        await using var _ = db;
        using var caller = new CancellationTokenSource(Short);

        var error = await Record.ExceptionAsync(() => Execute(executor, caller.Token));

        Assert.IsAssignableFrom<OperationCanceledException>(error);
    }

    // A refused redirect is not an HttpRequestException, so HttpClient passes it through even after
    // the caller cancelled; the executor still answers with cancellation.
    [Fact]
    public async Task A_cancelled_caller_sees_cancellation_when_the_request_is_refused_as_it_cancels()
    {
        var (db, executor) = await Executor(new Auth(waitForCancellation: false, null), new Api(() => new RedirectRefusedException(302)));
        await using var _ = db;
        using var caller = new CancellationTokenSource(Short);

        var error = await Record.ExceptionAsync(() => Execute(executor, caller.Token));

        Assert.IsAssignableFrom<OperationCanceledException>(error);
    }

    // ── a budget ran out, the caller did not ───────────────────────────────

    // The caller's token belongs to a budget of its own that runs out first: at either stage that is
    // the executor's retryable timeout, not cancellation (the original caller is still waiting).
    [Theory]
    [InlineData("authentication")]
    [InlineData("request")]
    public async Task A_budget_around_the_caller_running_out_is_the_same_timeout_at_both_stages(string stage)
    {
        var (db, executor) = await Executor(new Auth(waitForCancellation: stage == "authentication", null), new Api(null));
        await using var _ = db;
        using var budget = RequestBudget.Start(CancellationToken.None, Short);

        var result = await Execute(executor, budget.Token);

        Assert.Null(result.ErrorCode);
        Assert.Contains("timed out", result.Error);
    }

    // ── the authentication refusal's log line ──────────────────────────────

    [Fact]
    public async Task An_authentication_refusal_is_logged_with_its_reason_and_without_the_host()
    {
        var log = new RedirectTargetRefusalTests.CapturingLogger<RestOperationExecutor>();
        var (db, executor) = await Executor(new Auth(waitForCancellation: false, Refusal), new Api(null), logger: log);
        await using var _ = db;

        var result = await Execute(executor, CancellationToken.None);

        Assert.Equal(EgressRefusedException.Code, result.ErrorCode);
        Assert.Contains("rest.executor.auth_egress_refused", log.Text);
        Assert.Contains("reason=loopback address", log.Text);
        Assert.DoesNotContain(Secret, log.Text);
        Assert.DoesNotContain(Secret, result.Error);
    }
}
