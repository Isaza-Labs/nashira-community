using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Controllers;
using nashira_backend.Data.Db;
using nashira_backend.Data.DTos.Integration;
using nashira_backend.Data.DTos.Permission;
using nashira_backend.Data.Models;
using nashira_backend.Exceptions;
using nashira_backend.Services.Ai.Permissions;
using nashira_backend.Services.Ai.Secrets;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Integration;
using nashira_backend.Services.Net;
using nashira_backend.Services.Worker.Handlers;
using ActionEntity = nashira_backend.Data.Models.IntegrationAction;
using IntegrationEntity = nashira_backend.Data.Models.Integration;

namespace nashira_backend.Tests;

// The action test bench goes through the workflow handler itself, so what it reports is
// what a workflow step would meet — and it leaves a compact audit row, not the upstream's
// response body.
public class IntegrationActionTestBenchTests
{
    [Fact]
    public async Task A_test_calls_the_action_through_the_workflow_handler()
    {
        await using var db = Db();
        var (integration, action) = await Seed(db);
        var http = new RecordingHttp(HttpStatusCode.OK, """{"id":7,"name":"core-sw-01"}""");
        var audit = new RecordingAudit();
        var controller = Controller(db, http, audit);

        var result = await controller.Test(integration.IntegrationId, action.IntegrationActionId,
            new TestIntegrationActionRequest
            {
                Params = JsonSerializer.SerializeToElement(new { id = "7" }),
                Query = JsonSerializer.SerializeToElement(new { brief = "true" }),
            }, default);

        var body = result.Value!;
        Assert.True(body.Success);
        Assert.Null(body.ErrorCode);
        Assert.Equal(200, body.Output!.Value.GetProperty("status_code").GetInt32());
        Assert.Equal("https://netbox.example.test/api/dcim/devices/7/?brief=true", http.LastUrl);

        var row = Assert.Single(audit.Rows);
        Assert.Equal(("integration_action", action.IntegrationActionId, "test"), (row.Entity, row.Id, row.Action));
        // The call is on the record; the upstream's data is not.
        Assert.DoesNotContain("core-sw-01", JsonSerializer.Serialize(row.After));
    }

    [Fact]
    public async Task A_disabled_action_is_refused_exactly_as_a_workflow_would_refuse_it()
    {
        await using var db = Db();
        var (integration, action) = await Seed(db, enabled: false);
        var http = new RecordingHttp(HttpStatusCode.OK, "{}");
        var controller = Controller(db, http, new RecordingAudit());

        var result = await controller.Test(integration.IntegrationId, action.IntegrationActionId,
            new TestIntegrationActionRequest { Params = JsonSerializer.SerializeToElement(new { id = "1" }) }, default);

        Assert.False(result.Value!.Success);
        Assert.Equal("disabled", result.Value.ErrorCode);
        Assert.Null(http.LastUrl);
    }

    [Fact]
    public async Task A_retired_action_cannot_be_tested()
    {
        await using var db = Db();
        var (integration, action) = await Seed(db, active: false);
        var controller = Controller(db, new RecordingHttp(HttpStatusCode.OK, "{}"), new RecordingAudit());

        await Assert.ThrowsAsync<ValidationException>(() =>
            controller.Test(integration.IntegrationId, action.IntegrationActionId, null, default));
    }

    [Fact]
    public async Task Params_that_are_not_an_object_are_rejected()
    {
        await using var db = Db();
        var (integration, action) = await Seed(db);
        var controller = Controller(db, new RecordingHttp(HttpStatusCode.OK, "{}"), new RecordingAudit());

        await Assert.ThrowsAsync<ValidationException>(() =>
            controller.Test(integration.IntegrationId, action.IntegrationActionId,
                new TestIntegrationActionRequest { Params = JsonSerializer.SerializeToElement(new[] { 1 }) }, default));
    }

    [Fact]
    public async Task Permissions_read_from_the_target_side_list_only_that_target()
    {
        await using var db = Db();
        var (integration, _) = await Seed(db);
        var active = new User { UserId = Guid.NewGuid(), Username = "ana", Email = "ana@example.test" };
        var gone = new User { UserId = Guid.NewGuid(), Username = "old", Email = "old@example.test", IsActive = false };
        db.Users.AddRange(active, gone);
        db.UserToolPermissions.AddRange(
            Perm(active.UserId, "Integration:NETBOX", read: true),
            Perm(active.UserId, "network", read: false),
            Perm(gone.UserId, "integration:netbox", read: true));
        await db.SaveChangesAsync();

        var controller = new PermissionsController(db, new Admin(), new PermissionCatalog(db, new Admin()), new RecordingAudit());
        var result = await controller.GetForTarget($"integration:{integration.Slug}", default);

        var rows = Assert.IsAssignableFrom<IEnumerable<TargetPermissionItem>>(
            Assert.IsType<OkObjectResult>(result.Result).Value);
        var only = Assert.Single(rows);
        Assert.Equal(active.UserId, only.UserId);
        Assert.True(only.CanRead);
    }

    [Fact]
    public async Task Permissions_for_an_unknown_target_are_not_found()
    {
        await using var db = Db();
        var controller = new PermissionsController(db, new Admin(), new PermissionCatalog(db, new Admin()), new RecordingAudit());

        await Assert.ThrowsAsync<NotFoundException>(() => controller.GetForTarget("integration:nope", default));
    }

    private static AppDbContext Db() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase($"action-test-{Guid.NewGuid()}").Options);

    private static async Task<(IntegrationEntity, ActionEntity)> Seed(
        AppDbContext db, bool enabled = true, bool active = true)
    {
        var integration = new IntegrationEntity
        {
            IntegrationId = Guid.NewGuid(), Name = "NetBox", Slug = "netbox", Type = "netbox",
            BaseUrl = "https://netbox.example.test/api", Enabled = true,
        };
        var action = new ActionEntity
        {
            IntegrationActionId = Guid.NewGuid(), IntegrationId = integration.IntegrationId,
            OperationId = "netbox:get_device", Name = "Get device", Method = "GET",
            Path = "/dcim/devices/{id}/", ReadOnly = true, Enabled = enabled, IsActive = active,
        };
        db.Integrations.Add(integration);
        db.IntegrationActions.Add(action);
        await db.SaveChangesAsync();
        return (integration, action);
    }

    private static UserToolPermission Perm(Guid userId, string domain, bool read) => new()
    {
        UserToolPermissionId = Guid.NewGuid(), UserId = userId, ToolDomain = domain, CanRead = read,
    };

    private static IntegrationActionController Controller(AppDbContext db, RecordingHttp http, RecordingAudit audit)
    {
        var handler = new IntegrationActionSnippetHandler(
            db, new NoAuth(), new EchoResolver(), new AllowAllGuard(), http,
            NullLogger<IntegrationActionSnippetHandler>.Instance);
        var services = new ServiceCollection().AddSingleton(handler).BuildServiceProvider();
        return new IntegrationActionController(db, new Admin(), audit)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { RequestServices = services },
            },
        };
    }

    private sealed class RecordingHttp(HttpStatusCode status, string body) : IHttpClientFactory
    {
        public string? LastUrl { get; private set; }

        public HttpClient CreateClient(string name) => new(new Stub(this, status, body));

        private sealed class Stub(RecordingHttp owner, HttpStatusCode status, string body) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                owner.LastUrl = request.RequestUri!.ToString();
                return Task.FromResult(new HttpResponseMessage(status)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                });
            }
        }
    }

    private sealed class RecordingAudit : IAuditLogger
    {
        public List<(string Entity, Guid? Id, string Action, object? After)> Rows { get; } = [];

        public Task LogAsync(string entityType, Guid? entityId, string action,
            object? before = null, object? after = null, CancellationToken ct = default)
        {
            Rows.Add((entityType, entityId, action, after));
            return Task.CompletedTask;
        }
    }

    private sealed class NoAuth : IIntegrationAuthApplier
    {
        public Task ApplyAsync(HttpRequestMessage request, IntegrationEntity integration, CancellationToken ct) =>
            Task.CompletedTask;
    }

    private sealed class EchoResolver : ISecretResolver
    {
        public Task<string?> ResolveAsync(string source, string idOrName, string field, CancellationToken ct) =>
            Task.FromResult<string?>(null);
        public Task<string> SubstituteAsync(string template, CancellationToken ct) => Task.FromResult(template);
        public Task<string> SubstituteAsync(string template, bool allowSessionRefs, CancellationToken ct) =>
            Task.FromResult(template);
    }

    private sealed class AllowAllGuard : IUrlGuard
    {
        public void EnsureSafe(string url, bool allowPrivate = false) { }
    }

    private sealed class Admin : ICurrentUser
    {
        public Guid UserId { get; } = Guid.NewGuid();
        public string? Username => "admin";
        public IReadOnlyList<string> Roles => ["admin"];
        public bool IsAuthenticated => true;
    }
}
