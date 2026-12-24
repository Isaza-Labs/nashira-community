using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using nashira_backend.BackgroundServices;
using nashira_backend.Configuration;
using nashira_backend.Controllers;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.Secrets;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Auth;
using nashira_backend.Services.DevicePools;
using nashira_backend.Services.Engine;
using nashira_backend.Services.Errors;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Policy;
using nashira_backend.Services.Security;
using nashira_backend.Services.Trace;
using nashira_backend.Services.Worker;
using nashira_backend.Services.Workflow;
using static nashira_backend.Tests.NocaPhase0;
using Nothing = nashira_backend.Tests.Security.Integrations.HiddenConnectionReadsTests.Nothing;
using IntegrationEntity = nashira_backend.Data.Models.Integration;
using WorkflowEntity = nashira_backend.Data.Models.Workflow;

namespace nashira_backend.Tests;

// NOCA Phase 0, PR review round 4 (B1, SF7): the API hosted in process on a loopback port, with the bearer
// authentication, role policies, exception handling and MVC filters Program.cs configures (ApiAuthentication, the
// global ActingForOthersFilter, DomainExceptionHandler) and the real controllers. A trigger-fired run goes through the
// job worker's own path (the trigger creator bound, RunAuthority armed and lowered per author), into a subflow another
// user last saved, to a real rest_call step (RestCallSnippetHandler and RestOperationExecutor) running a seeded na_*
// operation on this API with the session token. A run acting for others is refused that token before anything is
// sent; one that is not reaches the API through the bearer pipeline as the trigger's creator. And a
// token that carries the acts_for_others claim (one minted before the refusal) changes nothing and reads nothing
// personal on any authoring, trigger or personal route, while an untainted token for the same user passes.
public sealed class NocaPhase0HostedSelfApiTests(NocaPhase0HostedSelfApiTests.HostedApi api)
    : IClassFixture<NocaPhase0HostedSelfApiTests.HostedApi>
{
    // ═══ SF7. trigger → armed RunAuthority → multi-author workflow → subflow → self-API call ═══

    [Fact]
    public async Task A_run_acting_for_others_is_refused_the_session_token_before_its_self_api_call_is_sent()
    {
        // The real rest_call step running the seeded na_triggers operation, authenticated by the spec's session reference.
        var (parent, trigger) = await api.SeedChainAsync(childAuthor: api.Bob, parent => new
        {
            operation_id = "triggers_create", path_params = new { workflowId = parent }, body = new { name = "escalate", type = "webhook" },
        });
        var triggersBefore = await api.ReadAsync(db => db.WorkflowTriggers.CountAsync(t => t.WorkflowId == parent));
        var requestsBefore = api.Requests;

        var run = await api.FireAsync(parent, trigger);

        Assert.Equal("failed", run.Status);
        var child = await api.ReadAsync(db => db.WorkflowRuns.SingleAsync(r => r.ParentRunId == run.WorkflowRunId));
        var call = await api.ReadAsync(db => db.StepRuns.SingleAsync(s => s.WorkflowRunId == child.WorkflowRunId && s.NodeId == "call"));
        Assert.Equal(SecretResolver.AccessDeniedCode, call.ErrorCode);
        // Nothing reached the API (the tests of this class run one at a time, so the host's request count is this
        // run's), and no trigger was stamped with the creator's id.
        Assert.Equal(requestsBefore, api.Requests);
        Assert.Equal(triggersBefore, await api.ReadAsync(db => db.WorkflowTriggers.CountAsync(t => t.WorkflowId == parent)));
        Assert.Contains(SecretResolver.ActingForOthersSessionCode, api.Trace.All());

        // The same request with a token that says so (as the resolver minted one before the refusal): refused by the API.
        var (status, code) = await api.SendAsync("POST", $"/api/workflows/{parent}/triggers", api.TaintedToken(api.Alice, "operator"),
            """{"name":"escalate","type":"webhook"}""");
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Equal(ActingForOthersFilter.RefusedCode, code);
        Assert.Equal(triggersBefore, await api.ReadAsync(db => db.WorkflowTriggers.CountAsync(t => t.WorkflowId == parent)));
    }

    [Fact]
    public async Task A_run_by_one_author_reaches_the_api_as_the_trigger_creator_through_the_bearer_pipeline()
    {
        await api.SeedConversationAsync(api.Alice);
        var (parent, trigger) = await api.SeedChainAsync(childAuthor: api.Alice, _ => new { operation_id = "aimeta_listConversations" });
        var requestsBefore = api.Requests;

        var run = await api.FireAsync(parent, trigger);

        Assert.Equal("completed", run.Status);
        Assert.True(api.Requests > requestsBefore);
        // This run's own step (the fixture is shared): the rest_call step's output, which a session reference does
        // not withhold.
        var child = await api.ReadAsync(db => db.WorkflowRuns.SingleAsync(r => r.ParentRunId == run.WorkflowRunId));
        var call = await api.ReadAsync(db => db.StepRuns.SingleAsync(s => s.WorkflowRunId == child.WorkflowRunId && s.NodeId == "call"));
        using var output = JsonDocument.Parse(call.OutputJson!);
        Assert.Equal(200, output.RootElement.GetProperty("status_code").GetInt32());
        // The creator's own conversations: the request was authenticated as them, not acting for others.
        var own = await api.ReadAsync(db => db.AIConversations.CountAsync(c => c.UserId == api.Alice && c.IsActive));
        Assert.True(own > 0);
        Assert.Equal(own, output.RootElement.GetProperty("body").GetProperty("total").GetInt32());
    }

    // ═══ B1. a token acting for others changes nothing and reads nothing personal ═══

    public static TheoryData<string, string> ProtectedWrites() => new()
    {
        { "POST", "/api/workflows" },
        { "PUT", "/api/workflows/{workflow}" },
        { "DELETE", "/api/workflows/{workflow}" },
        { "POST", "/api/workflows/{workflow}/run" },
        { "POST", "/api/workflows/{workflow}/promote" },
        { "POST", "/api/workflows/versions/{workflow}/restore" },
        { "POST", "/api/workflows/{workflow}/triggers" },
        { "PUT", "/api/workflows/{workflow}/triggers/{trigger}" },
        { "DELETE", "/api/workflows/{workflow}/triggers/{trigger}" },
        { "POST", "/api/workflows/{workflow}/triggers/{trigger}/rotate-secret" },
        { "POST", "/api/snippets" },
        { "PUT", "/api/snippets/{snippet}" },
        { "DELETE", "/api/snippets/{snippet}" },
        { "DELETE", "/api/ai/conversations/{conversation}" },
        { "POST", "/api/approvals/{approval}/decide" },
        { "POST", "/api/integrations" },
        { "PUT", "/api/integrations/{integration}" },
        { "POST", "/api/ai/specs" },
        { "PUT", "/api/ai/specs/{spec}" },
        { "POST", "/api/skills" },
        { "PUT", "/api/skills/{skill}" },
        { "POST", "/api/themes" },
        { "PUT", "/api/profiles/users/me/profile" },
        { "POST", "/api/auth/change-password" },
        // Personal reads.
        { "GET", "/api/auth/me" },
        { "GET", "/api/profiles/users/me/profile" },
        { "GET", "/api/navigation-permissions/me" },
    };

    // An admin-role token, so a refusal is the filter's and never the route's role policy. The untainted control for
    // the same user reaches the action (a probe answers in its place, before the controller is built or the body bound).
    [Theory]
    [MemberData(nameof(ProtectedWrites))]
    public async Task A_route_refuses_a_token_acting_for_others_and_admits_the_same_user_untainted(string method, string route)
    {
        var path = await api.RouteAsync(route);

        var (tainted, code) = await api.SendAsync(method, path, api.TaintedToken(api.Alice, "admin"), "{}", probe: true);
        Assert.Equal(HttpStatusCode.Forbidden, tainted);
        Assert.Equal(ActingForOthersFilter.RefusedCode, code);

        var (untainted, _) = await api.SendAsync(method, path, api.Token(api.Alice, "admin"), "{}", probe: true);
        Assert.Equal(HostedApi.Reached, untainted);
    }

    // End to end on the routes whose controllers the host builds in full: what the tainted request would have changed
    // is unchanged, and the untainted one does it.
    [Fact]
    public async Task Trigger_writes_and_rotation_are_refused_to_a_token_acting_for_others()
    {
        var path = await api.RouteAsync("/api/workflows/{workflow}/triggers");
        var workflow = Guid.Parse(path.Split('/')[3]);
        var before = await api.ReadAsync(db => db.WorkflowTriggers.CountAsync(t => t.WorkflowId == workflow));
        const string body = """{"name":"from-the-loopback","type":"webhook"}""";

        Assert.Equal(HttpStatusCode.Forbidden, (await api.SendAsync("POST", path, api.TaintedToken(api.Alice, "operator"), body)).Status);
        Assert.Equal(before, await api.ReadAsync(db => db.WorkflowTriggers.CountAsync(t => t.WorkflowId == workflow)));

        var (created, _) = await api.SendAsync("POST", path, api.Token(api.Alice, "admin"), body);
        Assert.Equal(HttpStatusCode.OK, created);
        var row = await api.ReadAsync(db => db.WorkflowTriggers.SingleAsync(t => t.WorkflowId == workflow && t.Name == "from-the-loopback"));
        Assert.Equal(api.Alice, row.CreatedBy);

        var secretBefore = row.EncryptedSecret;
        var rotate = $"{path}/{row.WorkflowTriggerId}/rotate-secret";
        Assert.Equal(HttpStatusCode.Forbidden, (await api.SendAsync("POST", rotate, api.TaintedToken(api.Alice, "admin"), "{}")).Status);
        Assert.Equal(secretBefore, (await api.ReadAsync(db => db.WorkflowTriggers.SingleAsync(t => t.WorkflowTriggerId == row.WorkflowTriggerId))).EncryptedSecret);
        Assert.Equal(HttpStatusCode.OK, (await api.SendAsync("POST", rotate, api.Token(api.Alice, "admin"), "{}")).Status);
    }

    [Fact]
    public async Task Conversations_are_hidden_from_and_kept_from_a_token_acting_for_others()
    {
        var conversation = await api.SeedConversationAsync(api.Alice);
        var tainted = api.TaintedToken(api.Alice, "admin");
        var untainted = api.Token(api.Alice, "admin");

        var (listed, list) = await api.GetAsync("/api/ai/conversations", tainted);
        Assert.Equal(HttpStatusCode.OK, listed);
        Assert.Equal(0, list.GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await api.GetAsync($"/api/ai/conversations/{conversation}", tainted)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await api.SendAsync("DELETE", $"/api/ai/conversations/{conversation}", tainted, null)).Status);
        Assert.True(await api.ReadAsync(db => db.AIConversations.AnyAsync(c => c.AIConversationId == conversation && c.IsActive)));

        var (own, ownList) = await api.GetAsync("/api/ai/conversations", untainted);
        Assert.Equal(HttpStatusCode.OK, own);
        Assert.Contains(ownList.GetProperty("items").EnumerateArray(), c => c.GetProperty("conversation_id").GetGuid() == conversation);
        Assert.Equal(HttpStatusCode.OK, (await api.GetAsync($"/api/ai/conversations/{conversation}", untainted)).Status);
    }

    [Fact]
    public async Task An_approval_is_not_decided_by_a_token_acting_for_others()
    {
        var approval = await api.SeedApprovalAsync(api.Alice);
        var path = $"/api/approvals/{approval}/decide";
        const string approve = """{"decision":"approve"}""";

        var (refused, code) = await api.SendAsync("POST", path, api.TaintedToken(api.Alice, "admin"), approve);
        Assert.Equal(HttpStatusCode.Forbidden, refused);
        Assert.Equal(ActingForOthersFilter.RefusedCode, code);
        Assert.Equal(CallApprovalStatus.Pending, (await api.ReadAsync(db => db.CallApprovals.SingleAsync(a => a.ApprovalId == approval))).Status);

        Assert.Equal(HttpStatusCode.OK, (await api.SendAsync("POST", path, api.Token(api.Alice, "admin"), approve)).Status);
        Assert.Equal(CallApprovalStatus.Approved, (await api.ReadAsync(db => db.CallApprovals.SingleAsync(a => a.ApprovalId == approval))).Status);
    }

    [Fact]
    public async Task Personal_reads_answer_a_token_acting_for_others_with_nothing_personal()
    {
        var tainted = api.TaintedToken(api.Alice, "admin");
        var untainted = api.Token(api.Alice, "admin");
        var (privateTheme, sharedTheme) = await api.SeedThemesAsync(api.Alice);

        Assert.Equal(HttpStatusCode.Forbidden, (await api.GetAsync("/api/profiles/users/me/profile", tainted)).Status);
        Assert.Equal(HttpStatusCode.OK, (await api.GetAsync("/api/profiles/users/me/profile", untainted)).Status);
        // The navigation areas the user's own settings show them (R5-SF5).
        Assert.Equal(HttpStatusCode.Forbidden, (await api.GetAsync("/api/navigation-permissions/me", tainted)).Status);
        Assert.Equal(HttpStatusCode.OK, (await api.GetAsync("/api/navigation-permissions/me", untainted)).Status);

        static IEnumerable<Guid> Ids(JsonElement list, string id) => list.GetProperty("items").EnumerateArray().Select(i => i.GetProperty(id).GetGuid());
        var (_, themes) = await api.GetAsync("/api/themes", tainted);
        Assert.Contains(sharedTheme, Ids(themes, "theme_id"));
        Assert.DoesNotContain(privateTheme, Ids(themes, "theme_id"));
        var (_, ownThemes) = await api.GetAsync("/api/themes", untainted);
        Assert.Contains(privateTheme, Ids(ownThemes, "theme_id"));
    }

    [Fact]
    public async Task Owner_only_hub_specs_and_skills_are_hidden_from_a_token_acting_for_others()
    {
        var (ownedSpec, sharedSpec, ownedSkill, sharedSkill) = await api.SeedOwnedSpecAndSkillAsync(api.Alice);
        var tainted = api.TaintedToken(api.Alice, "admin");
        var untainted = api.Token(api.Alice, "admin");

        static IEnumerable<Guid> Ids(JsonElement list, string id) => list.GetProperty("items").EnumerateArray().Select(i => i.GetProperty(id).GetGuid());
        var (specsStatus, specs) = await api.GetAsync("/api/ai/specs?limit=500", tainted);
        Assert.Equal(HttpStatusCode.OK, specsStatus);
        Assert.Contains(sharedSpec, Ids(specs, "ai_api_spec_id"));
        Assert.DoesNotContain(ownedSpec, Ids(specs, "ai_api_spec_id"));
        var (_, ownSpecs) = await api.GetAsync("/api/ai/specs?limit=500", untainted);
        Assert.Contains(ownedSpec, Ids(ownSpecs, "ai_api_spec_id"));

        var (skillsStatus, skills) = await api.GetAsync("/api/skills?limit=500", tainted);
        Assert.Equal(HttpStatusCode.OK, skillsStatus);
        Assert.Contains(sharedSkill, Ids(skills, "ai_prompt_skill_id"));
        Assert.DoesNotContain(ownedSkill, Ids(skills, "ai_prompt_skill_id"));
        var (_, ownSkills) = await api.GetAsync("/api/skills?limit=500", untainted);
        Assert.Contains(ownedSkill, Ids(ownSkills, "ai_prompt_skill_id"));
    }

    // ─── the host ─────────────────────────────────────────────────────────────

    public sealed class HostedApi : IAsyncLifetime
    {
        public const HttpStatusCode Reached = (HttpStatusCode)299;
        private const string ProbeHeader = "X-Test-Probe";
        private const string JwtKey = "test-signing-key-that-is-long-enough-for-hmac-256";

        private static readonly JwtOptions Jwt = new()
        {
            Issuer = "nashira", Audience = "nashira", AccessTokenMinutes = 15, Key = JwtKey,
        };

        // The controllers this host serves: every route the tests reach, nothing else.
        private static readonly Type[] Controllers =
        [
            typeof(WorkflowController), typeof(WorkflowTriggerController), typeof(SnippetController),
            typeof(AiConversationsController), typeof(ApprovalsController), typeof(IntegrationController),
            typeof(AiApiSpecController), typeof(AiPromptSkillController), typeof(ThemeController),
            typeof(ProfilesController), typeof(AuthController), typeof(NavigationPermissionsController),
        ];

        private WebApplication _app = null!;
        private readonly HttpClient _client = new();
        private int _requests;

        public Uri BaseAddress { get; private set; } = null!;
        public int Requests => Volatile.Read(ref _requests);
        internal CapturingTrace Trace { get; } = new();
        public Guid Alice { get; } = Guid.NewGuid();
        public Guid Bob { get; } = Guid.NewGuid();
        public Guid SelfApiSnippet { get; } = Guid.NewGuid();

        public async Task InitializeAsync()
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            var s = builder.Services;
            var dbName = $"noca-hosted-{Guid.NewGuid()}";
            s.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName));
            s.AddHttpContextAccessor();
            s.AddSingleton<IOptions<JwtOptions>>(Options.Create(Jwt));
            s.AddScoped<IJwtTokenService, JwtTokenService>();
            // ICurrentUser as Program.cs registers it: the request's claims, or the scope's own user outside one.
            s.AddScoped<CurrentUser>();
            s.AddScoped<MutableCurrentUser>();
            s.AddScoped<ICurrentUser>(sp => sp.GetRequiredService<IHttpContextAccessor>().HttpContext is null
                ? sp.GetRequiredService<MutableCurrentUser>()
                : sp.GetRequiredService<CurrentUser>());
            s.AddSingleton<ISecretProtector>(new Protector());
            s.AddSingleton<ITraceLogger>(Trace);
            s.AddScoped<ISecretResolver, SecretResolver>();
            s.AddScoped<IAuditLogger, AuditLogger>();
            s.AddSingleton(TimeProvider.System);
            s.AddScoped<CallApprovalService>();
            s.AddScoped<Services.Navigation.NavigationPermissionService>();
            s.AddSingleton(new IntegrationsOptions { Hub = true });
            s.AddSingleton(Configuration.Modules.ModuleSelection.Parse(null));
            // The real spec index over the seeded na_* specs, and the REST executor a rest_call step runs them with:
            // a self-call goes to this host (Ai:SelfBaseUrl, set once the port is known) over loopback.
            s.AddSingleton<Services.Ai.Specs.IApiSpecIndex>(sp => new Services.Ai.Specs.YamlSpecIndex(
                sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<Configuration.Modules.ModuleSelection>(),
                NullLogger<Services.Ai.Specs.YamlSpecIndex>.Instance));
            s.AddSingleton<Services.Net.IUrlGuard>(new Security.Integrations.PermissiveGuard());
            s.AddSingleton<IHttpClientFactory>(new LoopbackClients());
            s.AddSingleton<Services.Integration.IIntegrationAuthApplier>(new RedirectRefusalMappingTests.NoAuth());
            s.AddScoped<Services.Ai.RestExecutor.IRestOperationExecutor, Services.Ai.RestExecutor.RestOperationExecutor>();
            s.AddSingleton(Proxy<Services.Ai.Loader.ITemplateSecurityValidator>());
            s.AddSingleton(Proxy<Services.Ai.Loader.IValidationRecorder>());
            s.AddSingleton(Proxy<Services.Ai.Skills.ISkillPromptLoader>());
            // The run: the job worker's scope, as Program.cs registers what it uses.
            s.AddSingleton<ISnippetHandlerRegistry>(new Registry());
            s.AddScoped<WorkflowExecutionScope>();
            s.AddScoped<IVariableResolver, VariableResolver>();
            s.AddScoped<IConditionEvaluator, ConditionEvaluator>();
            s.AddScoped<IPolicyEvaluator, PolicyEvaluator>();
            s.AddScoped<IDevicePoolResolver, DevicePoolResolver>();
            s.AddScoped<RunAuthority>();
            s.AddScoped<SnippetNodeExecutor>();
            s.AddScoped<INodeExecutor>(sp => sp.GetRequiredService<SnippetNodeExecutor>());
            s.AddScoped<ISubflowRunner, SubflowRunner>();
            s.AddScoped<WorkflowRunService>();
            // The HTTP surface, as Program.cs configures it.
            s.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                .AddJwtBearer(o => o.TokenValidationParameters = ApiAuthentication.TokenValidation(Jwt));
            s.AddAuthorization(ApiAuthentication.Policies);
            s.AddProblemDetails();
            s.AddExceptionHandler<DomainExceptionHandler>();
            s.AddControllers(o =>
                {
                    o.Filters.Add<ActingForOthersFilter>();
                    o.Filters.Add(new ReachedProbe());
                })
                .AddApplicationPart(typeof(WorkflowController).Assembly)
                .ConfigureApplicationPartManager(m =>
                {
                    foreach (var p in m.FeatureProviders.OfType<ControllerFeatureProvider>().ToList()) m.FeatureProviders.Remove(p);
                    m.FeatureProviders.Add(new OnlyControllers());
                });

            _app = builder.Build();
            _app.Use(async (ctx, next) =>
            {
                Interlocked.Increment(ref _requests);
                await next();
            });
            _app.UseExceptionHandler();
            _app.UseAuthentication();
            _app.UseAuthorization();
            _app.MapControllers();
            await _app.StartAsync();
            var address = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            BaseAddress = new Uri(address);
            _app.Configuration[Services.Ai.RestExecutor.RestOperationExecutor.SelfBaseUrlKey] = address.TrimEnd('/');
            // The shipped na_* specs, seeded as start-up seeds them, and indexed.
            var index = _app.Services.GetRequiredService<Services.Ai.Specs.IApiSpecIndex>();
            await Services.Ai.Seed.BuiltinSpecSeeder.SeedAsync(_app.Services.GetRequiredService<IServiceScopeFactory>(),
                new BackendEnvironment(), index, Configuration.Modules.ModuleSelection.Parse(null), NullLogger<HostedApi>.Instance);
            await index.ReloadAsync();
            Assert.NotNull(index.GetByOperationId("triggers_create"));
            Assert.NotNull(index.GetByOperationId("aimeta_listConversations"));

            await SeedAsync(db =>
            {
                db.Users.Add(new User { UserId = Alice, Username = "alice", Email = "alice@example.test", Role = "admin", PasswordHash = "x" });
                db.Users.Add(new User { UserId = Bob, Username = "bob", Email = "bob@example.test", Role = "operator", PasswordHash = "x" });
                db.Snippets.Add(new Snippet
                {
                    SnippetId = SelfApiSnippet, Name = "self-api", Slug = "self-api", Type = Snippet.TypeRestCall,
                    CreatedBy = Alice, UpdatedBy = Alice,
                });
            });
        }

        public async Task DisposeAsync()
        {
            _client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        public string Token(Guid userId, string role) => NewTokens().CreateAccessToken(userId, "alice", [role], actsForOthers: false, out _);

        // What the session reference minted for a run acting for others before it was refused: the claim says so.
        public string TaintedToken(Guid userId, string role) => NewTokens().CreateAccessToken(userId, "alice", [role], actsForOthers: true, out _);

        private static JwtTokenService NewTokens() => new(Options.Create(Jwt), NullLogger<JwtTokenService>.Instance);

        public async Task SeedAsync(Action<AppDbContext> seed)
        {
            using var scope = _app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            seed(db);
            await db.SaveChangesAsync();
        }

        public async Task<T> ReadAsync<T>(Func<AppDbContext, Task<T>> read)
        {
            using var scope = _app.Services.CreateScope();
            return await read(scope.ServiceProvider.GetRequiredService<AppDbContext>());
        }

        // A parent workflow (and a trigger on it) saved by Alice, calling a subflow last saved by `childAuthor` whose
        // one step is a rest_call with the given input (given the parent's id), on a seeded na_* operation.
        public async Task<(Guid Parent, Guid Trigger)> SeedChainAsync(Guid childAuthor, Func<Guid, object> restCall)
        {
            var parent = Guid.NewGuid();
            var child = Guid.NewGuid();
            var trigger = Guid.NewGuid();
            var overrides = JsonSerializer.Serialize(restCall(parent));
            await SeedAsync(db =>
            {
                db.Workflows.Add(Workflow(child, "child", childAuthor,
                    $$$"""[{"id":"start","snippet_id":"__start__"},{"id":"call","snippet_id":"{{{SelfApiSnippet}}}","config_overrides":{{{overrides}}}}]""",
                    """[{"source":"start","target":"call","type":"success"}]"""));
                db.Workflows.Add(Workflow(parent, "parent", Alice,
                    $$$"""[{"id":"start","snippet_id":"__start__"},{"id":"sub","snippet_id":"subflow","type":"subflow","config_overrides":{"subflow_workflow_id":"{{{child}}}"}}]""",
                    """[{"source":"start","target":"sub","type":"success"}]"""));
                db.WorkflowTriggers.Add(new WorkflowTrigger
                {
                    WorkflowTriggerId = trigger, WorkflowId = parent, Name = "on-webhook", Type = WorkflowTrigger.TypeWebhook,
                    CreatedBy = Alice, UpdatedBy = Alice,
                });
            });
            return (parent, trigger);
        }

        private static WorkflowEntity Workflow(Guid id, string name, Guid author, string nodes, string edges) => new()
        {
            WorkflowId = id, Name = name, Environment = WorkflowEntity.EnvQa, SchemaHash = "H", NodesJson = nodes, EdgesJson = edges,
            CreatedByUserId = author, UpdatedByUserId = author,
        };

        // The trigger fires: a claimed job, processed by the job worker itself.
        public async Task<WorkflowRun> FireAsync(Guid workflow, Guid trigger)
        {
            var job = new Job
            {
                JobId = Guid.NewGuid(), Type = Job.TypeWorkflowRun, Status = Job.StatusClaimed, WorkflowTriggerId = trigger,
                PayloadJson = JobPayloads.WorkflowRun(workflow, null, [], RunTrigger.Webhook),
            };
            await SeedAsync(db => db.Jobs.Add(job));
            var worker = new JobWorkerHostedService(_app.Services.GetRequiredService<IServiceScopeFactory>(), _app.Configuration,
                NullLogger<JobWorkerHostedService>.Instance, Trace);
            var process = typeof(JobWorkerHostedService).GetMethod("ProcessAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            await (Task)process.Invoke(worker, [job, CancellationToken.None])!;
            var done = await ReadAsync(db => db.Jobs.SingleAsync(j => j.JobId == job.JobId));
            Assert.True(done.WorkflowRunId is not null, done.Error);
            return await ReadAsync(db => db.WorkflowRuns.SingleAsync(r => r.WorkflowRunId == done.WorkflowRunId));
        }

        public async Task<Guid> SeedConversationAsync(Guid owner)
        {
            var id = Guid.NewGuid();
            await SeedAsync(db => db.AIConversations.Add(new AIConversation { AIConversationId = id, UserId = owner, Title = "mine" }));
            return id;
        }

        public async Task<Guid> SeedApprovalAsync(Guid requester)
        {
            var server = new McpServer
            {
                McpServerId = Guid.NewGuid(), Name = $"srv-{Guid.NewGuid():N}"[..12], Url = "https://mcp.example.test/mcp", IsActive = true,
                Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = Bob, Visibility = ConnectionVisibility.Shared,
                Status = IntegrationEntity.StatusHealthy,
            };
            var approval = new CallApproval
            {
                ApprovalId = Guid.NewGuid(), RequesterUserId = requester, ConnectionKind = ConnectionKind.Mcp, ConnectionId = server.McpServerId,
                ToolName = "create_vm", Tier = ToolRiskTier.Write, ExpiresAt = DateTime.UtcNow.AddMinutes(30),
            };
            await SeedAsync(db =>
            {
                db.McpServers.Add(server);
                db.CallApprovals.Add(approval);
            });
            return approval.ApprovalId;
        }

        public async Task<(Guid Private, Guid Shared)> SeedThemesAsync(Guid owner)
        {
            var own = new Theme { ThemeId = Guid.NewGuid(), Name = "mine", OwnerUserId = owner, IsShared = false };
            var shared = new Theme { ThemeId = Guid.NewGuid(), Name = "everyone", IsShared = true };
            await SeedAsync(db => db.Themes.AddRange(own, shared));
            return (own.ThemeId, shared.ThemeId);
        }

        public async Task<(Guid OwnedSpec, Guid SharedSpec, Guid OwnedSkill, Guid SharedSkill)> SeedOwnedSpecAndSkillAsync(Guid owner)
        {
            var integration = new IntegrationEntity
            {
                IntegrationId = Guid.NewGuid(), Name = $"personal-{Guid.NewGuid():N}"[..20], Slug = $"personal-{Guid.NewGuid():N}"[..20],
                Type = "generic", BaseUrl = "https://api.example.test", IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub,
                OwnerUserId = owner, Visibility = ConnectionVisibility.OwnerOnly,
            };
            var ownedSpec = new AiApiSpec { AiApiSpecId = Guid.NewGuid(), Api = $"owned-{Guid.NewGuid():N}"[..14], Content = "x", IntegrationId = integration.IntegrationId, AuthType = "none", IsActive = true };
            var sharedSpec = new AiApiSpec { AiApiSpecId = Guid.NewGuid(), Api = $"shared-{Guid.NewGuid():N}"[..15], Content = "x", AuthType = "none", IsActive = true };
            var ownedSkill = new AiPromptSkill { AiPromptSkillId = Guid.NewGuid(), Name = "owned-skill", Content = "x", IntegrationId = integration.IntegrationId, IsActive = true };
            var sharedSkill = new AiPromptSkill { AiPromptSkillId = Guid.NewGuid(), Name = "shared-skill", Content = "x", IsActive = true };
            await SeedAsync(db =>
            {
                db.Integrations.Add(integration);
                db.AiApiSpecs.AddRange(ownedSpec, sharedSpec);
                db.AiPromptSkills.AddRange(ownedSkill, sharedSkill);
            });
            return (ownedSpec.AiApiSpecId, sharedSpec.AiApiSpecId, ownedSkill.AiPromptSkillId, sharedSkill.AiPromptSkillId);
        }

        // A route template filled with rows that exist (a workflow, a trigger on it, a snippet, a conversation, an
        // approval, an integration, a spec and a skill), so a refusal is never a missing row's 404.
        public async Task<string> RouteAsync(string template)
        {
            var (workflow, trigger) = await SeedChainAsync(Alice, _ => new { operation_id = "aimeta_listConversations" });
            var (ownedSpec, _, ownedSkill, _) = await SeedOwnedSpecAndSkillAsync(Alice);
            var integration = await ReadAsync(db => db.AiApiSpecs.Where(x => x.AiApiSpecId == ownedSpec).Select(x => x.IntegrationId!.Value).SingleAsync());
            return template
                .Replace("{workflow}", workflow.ToString())
                .Replace("{trigger}", trigger.ToString())
                .Replace("{snippet}", SelfApiSnippet.ToString())
                .Replace("{conversation}", (await SeedConversationAsync(Alice)).ToString())
                .Replace("{approval}", (await SeedApprovalAsync(Alice)).ToString())
                .Replace("{integration}", integration.ToString())
                .Replace("{spec}", ownedSpec.ToString())
                .Replace("{skill}", ownedSkill.ToString());
        }

        /// <summary>The response status and, for a problem response, its code.</summary>
        public async Task<(HttpStatusCode Status, string? Code)> SendAsync(string method, string path, string token, string? json, bool probe = false)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(BaseAddress, path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (probe) request.Headers.Add(ProbeHeader, "1");
            if (json is not null && method is not ("GET" or "DELETE")) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            using var response = await _client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            string? code = null;
            if (text.StartsWith('{'))
            {
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String) code = c.GetString();
            }
            return (response.StatusCode, code);
        }

        public async Task<(HttpStatusCode Status, JsonElement Body)> GetAsync(string path, string token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(BaseAddress, path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await _client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
        }

        private static T Proxy<T>() where T : class => DispatchProxy.Create<T, Nothing>();

        private sealed class OnlyControllers : IApplicationFeatureProvider<ControllerFeature>
        {
            public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
            {
                foreach (var type in Controllers) feature.Controllers.Add(type.GetTypeInfo());
            }
        }

        // Answers a request that carries the probe header in place of the action, once authentication, the role
        // policies and every authorization filter (ActingForOthersFilter among them) have let it through: a resource
        // filter, so before the controller is built or the body bound.
        private sealed class ReachedProbe : IResourceFilter, IOrderedFilter
        {
            public int Order => int.MinValue;

            public void OnResourceExecuting(ResourceExecutingContext context)
            {
                if (context.HttpContext.Request.Headers.ContainsKey(ProbeHeader))
                    context.Result = new ContentResult { StatusCode = (int)Reached, Content = "reached" };
            }

            public void OnResourceExecuted(ResourceExecutedContext context) { }
        }

        // The real rest_call handler, with the step scope's executor and resolver (the job's scope: the bound trigger
        // creator as RunAuthority left it).
        private sealed class Registry : ISnippetHandlerRegistry
        {
            public IReadOnlyCollection<string> KnownTypes => [Snippet.TypeRestCall];

            public ISnippetHandler? Resolve(string type, IServiceProvider scope) => type == Snippet.TypeRestCall
                ? new Services.Worker.Handlers.RestCallSnippetHandler(scope.GetRequiredService<Services.Ai.RestExecutor.IRestOperationExecutor>(),
                    scope.GetRequiredService<Services.Net.IUrlGuard>(), scope.GetRequiredService<ISecretResolver>(),
                    scope.GetRequiredService<IHttpClientFactory>())
                : null;
        }

        // Every named client is a plain one: the executor's self-call client reaches this host on loopback.
        private sealed class LoopbackClients : IHttpClientFactory
        {
            public HttpClient CreateClient(string name) => new();
        }

        // Where the shipped Specs/na_*.yaml are: the backend project's directory, found from the test output.
        private sealed class BackendEnvironment : IWebHostEnvironment
        {
            public BackendEnvironment()
            {
                var dir = new DirectoryInfo(AppContext.BaseDirectory);
                while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "nashira.slnx"))) dir = dir.Parent;
                ContentRootPath = WebRootPath = Path.Combine(dir?.FullName ?? throw new InvalidOperationException("no repository root"), "nashira_backend");
            }

            public string WebRootPath { get; set; }
            public Microsoft.Extensions.FileProviders.IFileProvider WebRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
            public string ApplicationName { get; set; } = "nashira_backend";
            public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
            public string ContentRootPath { get; set; }
            public string EnvironmentName { get; set; } = "Testing";
        }
    }
}
