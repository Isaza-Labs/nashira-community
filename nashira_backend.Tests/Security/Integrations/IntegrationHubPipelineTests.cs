using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using nashira_backend.Configuration;
using nashira_backend.Controllers;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Exceptions;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Identity;
using Kit = nashira_backend.Tests.Security.Integrations.EnforcementTestKit;

namespace nashira_backend.Tests.Security.Integrations;

// The grants and tiers routes through the real MVC pipeline (Kestrel on loopback, the real
// controller, signed-in operator). With Integrations:Hub off every route is a 404 before the body is
// read: an oversize body is not a 413 and a malformed one is not a 400. With the flag on the same
// requests reach the body limit and model binding, which shows it is the flag that answered; and a
// misspelled field is a binding error, never a default.
public sealed class IntegrationHubPipelineTests : IAsyncLifetime
{
    private sealed class SignedIn(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "operator")], "Test");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), "Test")));
        }
    }

    private WebApplication? _off;
    private WebApplication? _on;
    private HttpClient? _offClient;
    private HttpClient? _onClient;

    private static async Task<WebApplication> StartAsync(bool hub)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(new IntegrationsOptions { Hub = hub });
        var dbName = $"pipeline-{Guid.NewGuid()}";
        builder.Services.AddScoped(_ => new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(dbName).Options));
        builder.Services.AddScoped<ICurrentUser>(_ => Kit.NewUser("admin"));
        builder.Services.AddScoped<IAuditLogger, Kit.FailingAudit>();
        builder.Services.AddScoped<ToolGrantService>();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddScoped<CallApprovalService>();
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, SignedIn>("Test", _ => { });
        builder.Services.AddAuthorization(o =>
        {
            o.AddPolicy("Viewer", p => p.RequireAuthenticatedUser());
            o.AddPolicy("Operator", p => p.RequireAuthenticatedUser());
        });
        builder.Services.AddControllers().AddApplicationPart(typeof(IntegrationEnforcementController).Assembly);
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        return app;
    }

    public async Task InitializeAsync()
    {
        _off = await StartAsync(hub: false);
        _on = await StartAsync(hub: true);
        _offClient = new HttpClient { BaseAddress = new Uri(_off.Urls.First()) };
        _onClient = new HttpClient { BaseAddress = new Uri(_on.Urls.First()) };
    }

    public async Task DisposeAsync()
    {
        _offClient?.Dispose();
        _onClient?.Dispose();
        if (_off is not null) await _off.DisposeAsync();
        if (_on is not null) await _on.DisposeAsync();
    }

    private static readonly string Id = Guid.NewGuid().ToString();
    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");
    private static string Oversize => $$"""{"tool":"{{new string('x', (int)RequestBodyLimits.HubCommand + 10)}}"}""";

    [Theory]
    [InlineData("grants")]
    [InlineData("tiers")]
    public async Task With_the_flag_off_an_oversize_or_malformed_body_is_a_404(string route)
    {
        var oversize = await _offClient!.PostAsync($"/api/integrations/{Id}/{route}", Json(Oversize));
        var malformed = await _offClient.PostAsync($"/api/integrations/{Id}/{route}", Json("{not json"));
        var tools = await _offClient.GetAsync($"/api/integrations/{Id}/tools");

        Assert.Equal(HttpStatusCode.NotFound, oversize.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, malformed.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, tools.StatusCode);
    }

    [Theory]
    [InlineData("grants")]
    [InlineData("tiers")]
    public async Task With_the_flag_on_the_same_bodies_reach_the_limit_and_binding(string route)
    {
        var oversize = await _onClient!.PostAsync($"/api/integrations/{Id}/{route}", Json(Oversize));
        var malformed = await _onClient.PostAsync($"/api/integrations/{Id}/{route}", Json("{not json"));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversize.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
    }

    [Fact]
    public async Task With_the_flag_off_the_approval_decision_is_a_404_whatever_the_body()
    {
        var oversize = await _offClient!.PostAsync($"/api/approvals/{Id}/decide", Json(Oversize));
        var malformed = await _offClient.PostAsync($"/api/approvals/{Id}/decide", Json("{not json"));
        var valid = await _offClient.PostAsync($"/api/approvals/{Id}/decide", Json("""{"decision":"approve"}"""));

        Assert.Equal(HttpStatusCode.NotFound, oversize.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, malformed.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, valid.StatusCode);
    }

    [Theory]
    [InlineData("""{"decision":"approve","confirmText":"x"}""")]
    [InlineData("""{"decision":"approve","extra":1}""")]
    [InlineData("{not json")]
    public async Task With_the_flag_on_the_approval_decision_reaches_the_limit_and_strict_binding(string body)
    {
        var oversize = await _onClient!.PostAsync($"/api/approvals/{Id}/decide", Json(Oversize));
        var refused = await _onClient.PostAsync($"/api/approvals/{Id}/decide", Json(body));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversize.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
    }

    [Fact]
    public async Task Without_its_filter_the_approval_decision_is_still_closed_with_the_flag_off()
    {
        await using var db = Kit.NewDb();
        var user = Kit.NewUser();
        var service = new CallApprovalService(db, user, Kit.Audit(db, user), TimeProvider.System);
        var server = await Kit.McpServerAsync(db, user.UserId);
        var ticket = await service.MintAsync(new ApprovalBinding(user.UserId, Guid.NewGuid(), null, null, ConnectionKind.Mcp,
            server.McpServerId, "binding", "create_vm", new string('t', 64), new string('a', 64), ToolRiskTier.Write),
            "srv", null, "{}", ApprovalTtl.Chat, default);
        var controller = new ApprovalsController(service, new IntegrationsOptions { Hub = false });

        await Assert.ThrowsAsync<NotFoundException>(() => controller.Decide(ticket.ApprovalId,
            new ApprovalsController.DecideRequest { Decision = "approve" }, default));
        Assert.Equal(CallApprovalStatus.Pending, (await db.CallApprovals.AsNoTracking().SingleAsync()).Status);
    }

    [Theory]
    [InlineData("grants", """{"tool":"t","principalUserId":"6f1c2a3e-0000-4000-8000-000000000001","granted":true}""")]
    [InlineData("grants", """{"tool":"t","principal_user_id":null,"grant":false}""")]
    [InlineData("tiers", """{"tool":"t","tier":"read","extra":1}""")]
    public async Task With_the_flag_on_a_misspelled_field_is_a_400(string route, string body)
    {
        var response = await _onClient!.PostAsync($"/api/integrations/{Id}/{route}", Json(body));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
