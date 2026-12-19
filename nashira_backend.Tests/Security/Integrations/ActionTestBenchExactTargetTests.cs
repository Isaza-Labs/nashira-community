using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Controllers;
using nashira_backend.Data.Db;
using nashira_backend.Data.DTos.Integration;
using nashira_backend.Data.Models;
using nashira_backend.Exceptions;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.Permissions;
using nashira_backend.Services.Ai.Specs;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Worker.Handlers;
using IntegrationEntity = nashira_backend.Data.Models.Integration;
using Kit = nashira_backend.Tests.Security.Integrations.EnforcementTestKit;
using Mapping = nashira_backend.Tests.RedirectRefusalMappingTests;

namespace nashira_backend.Tests.Security.Integrations;

// The action test bench on hub integrations, with the real gate: it runs exactly the integration and the action in
// the route, by id. A shared integration and the admin's own owner-only one may carry the same slug (slugs are unique
// per audience); each is tested on its own, never "ambiguous". Someone else's owner-only integration with that slug
// still answers as a missing one and is never called.
public class ActionTestBenchExactTargetTests
{
    private sealed record Bench(AppDbContext Db, Kit.User Admin, Capturing Http, IntegrationEntity Shared, IntegrationEntity Mine,
        IntegrationEntity Hidden, IntegrationAction SharedAction, IntegrationAction MineAction, IntegrationAction HiddenAction);

    private static async Task<Bench> WorldAsync()
    {
        var db = Kit.NewDb();
        var admin = Kit.NewUser("admin");
        IntegrationEntity Row(string host, string visibility, Guid owner) => new()
        {
            IntegrationId = Guid.NewGuid(), Name = "Billing", Slug = "billing", Type = "generic", BaseUrl = $"https://{host}.example.test",
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = owner, Visibility = visibility,
        };
        IntegrationAction ActionOf(IntegrationEntity i) => new()
        {
            IntegrationActionId = Guid.NewGuid(), IntegrationId = i.IntegrationId, Name = "get_report", OperationId = "reports:get_report",
            Method = "GET", Path = "/reports", ReadOnly = true, Enabled = true, IsActive = true,
        };
        var shared = Row("shared", ConnectionVisibility.Shared, Guid.NewGuid());
        var mine = Row("mine", ConnectionVisibility.OwnerOnly, admin.UserId);
        var hidden = Row("hidden", ConnectionVisibility.OwnerOnly, Guid.NewGuid());
        var (sharedAction, mineAction, hiddenAction) = (ActionOf(shared), ActionOf(mine), ActionOf(hidden));
        db.Integrations.AddRange(shared, mine, hidden);
        db.IntegrationActions.AddRange(sharedAction, mineAction, hiddenAction);
        await db.SaveChangesAsync();
        return new Bench(db, admin, new Capturing(), shared, mine, hidden, sharedAction, mineAction, hiddenAction);
    }

    private static IntegrationActionController Controller(Bench w)
    {
        var gate = new ToolCallGate(w.Db, w.Admin, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), new AllowAll(),
            Kit.Audit(w.Db, w.Admin), new NoSpecs(), NullLogger<ToolCallGate>.Instance,
            new CallApprovalService(w.Db, w.Admin, Kit.Audit(w.Db, w.Admin), TimeProvider.System));
        var handler = new IntegrationActionSnippetHandler(w.Db, new Mapping.NoAuth(), new Mapping.PassthroughSecrets(), new Mapping.AllowAllGuard(),
            w.Http, NullLogger<IntegrationActionSnippetHandler>.Instance, gate);
        var services = new ServiceCollection().AddSingleton(handler).BuildServiceProvider();
        return new IntegrationActionController(w.Db, w.Admin, Kit.Audit(w.Db, w.Admin))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { RequestServices = services } },
        };
    }

    // The first test pins the integration's manifest (and is refused, sending nothing: nothing is granted yet); the
    // admin then grants the action to themselves, as they would from the hub.
    private static async Task GrantAsync(Bench w, IntegrationEntity integration, IntegrationAction action)
    {
        var sent = w.Http.Urls.Count;
        var refused = (await Controller(w).Test(integration.IntegrationId, action.IntegrationActionId, null, default)).Value!;
        Assert.False(refused.Success);
        Assert.Equal(ToolCallRefusal.NotGranted, refused.ErrorCode);
        Assert.Equal(sent, w.Http.Urls.Count);
        await new ToolGrantService(w.Db, w.Admin, Kit.Audit(w.Db, w.Admin))
            .SetGrantAsync(integration.IntegrationId, ToolCallGate.ActionTool(action.Name), w.Admin.UserId, true, default);
    }

    [Fact]
    public async Task A_shared_and_the_admins_own_integration_with_the_same_slug_are_each_tested_by_id()
    {
        var w = await WorldAsync();
        await using var owned = w.Db;
        await GrantAsync(w, w.Shared, w.SharedAction);
        await GrantAsync(w, w.Mine, w.MineAction);
        w.Http.Urls.Clear();

        var shared = (await Controller(w).Test(w.Shared.IntegrationId, w.SharedAction.IntegrationActionId, null, default)).Value!;
        Assert.True(shared.Success, shared.Error);
        Assert.Equal("https://shared.example.test/reports", Assert.Single(w.Http.Urls));

        var mine = (await Controller(w).Test(w.Mine.IntegrationId, w.MineAction.IntegrationActionId, null, default)).Value!;
        Assert.True(mine.Success, mine.Error);
        Assert.Equal("https://mine.example.test/reports", w.Http.Urls[^1]);
        Assert.NotEqual(ConnectionVisibilityFilters.AmbiguousCode, mine.ErrorCode);

        // Someone else's owner-only integration with the same slug: not found, as a random id is, and never called.
        await Assert.ThrowsAsync<NotFoundException>(() =>
            Controller(w).Test(w.Hidden.IntegrationId, w.HiddenAction.IntegrationActionId, null, default));
        await Assert.ThrowsAsync<NotFoundException>(() =>
            Controller(w).Test(Guid.NewGuid(), w.HiddenAction.IntegrationActionId, null, default));
        // An action of the hidden integration under a visible integration's id is no action of that integration.
        await Assert.ThrowsAsync<NotFoundException>(() =>
            Controller(w).Test(w.Mine.IntegrationId, w.HiddenAction.IntegrationActionId, null, default));
        Assert.DoesNotContain(w.Http.Urls, u => u.StartsWith("https://hidden.", StringComparison.Ordinal));
        Assert.Equal(2, w.Http.Urls.Count);
    }

    // On a hub integration, through the gate: another action whose name is this one's operation id is not the one
    // checked or run. (Only this action is granted; resolving by reference would have picked the other one.)
    [Fact]
    public async Task A_hub_action_is_tested_by_id_when_another_actions_name_is_its_operation_id()
    {
        var w = await WorldAsync();
        await using var owned = w.Db;
        w.Db.IntegrationActions.Add(new IntegrationAction
        {
            IntegrationActionId = Guid.NewGuid(), IntegrationId = w.Mine.IntegrationId, Name = w.MineAction.OperationId!,
            OperationId = "reports:void_report", Method = "DELETE", Path = "/reports/void", ReadOnly = false, Enabled = true, IsActive = true,
        });
        await w.Db.SaveChangesAsync();
        await GrantAsync(w, w.Mine, w.MineAction);
        w.Http.Urls.Clear();

        var result = (await Controller(w).Test(w.Mine.IntegrationId, w.MineAction.IntegrationActionId, null, default)).Value!;

        Assert.True(result.Success, result.Error);
        Assert.Equal("https://mine.example.test/reports", Assert.Single(w.Http.Urls));
        Assert.Equal("GET", Assert.Single(w.Http.Methods));
        Assert.Equal(w.MineAction.Name, result.Output!.Value.GetProperty("action").GetString());
    }

    private sealed class Capturing : IHttpClientFactory
    {
        public List<string> Urls { get; } = [];
        public List<string> Methods { get; } = [];
        public HttpClient CreateClient(string name) => new(new Handler(this));
        private sealed class Handler(Capturing owner) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                owner.Urls.Add(request.RequestUri!.ToString());
                owner.Methods.Add(request.Method.Method);
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json"),
                });
            }
        }
    }

    private sealed class AllowAll : IToolResourceGuard
    {
        public Task<string?> DenyReasonAsync(string toolName, JsonElement args, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class NoSpecs : IApiSpecIndex
    {
        public Task EnsureLoadedAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task ReloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public IReadOnlyList<ApiOperation> All() => [];
        public IReadOnlyList<ApiOperation> Search(string keyword, string? api = null, string? method = null) => [];
        public ApiOperation? GetByOperationId(string operationId) => null;
    }
}
