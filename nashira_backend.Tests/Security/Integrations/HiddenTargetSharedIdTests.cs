using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Configuration.Modules;
using nashira_backend.Data.Db;
using nashira_backend.Data.DTos;
using nashira_backend.Data.DTos.Mcp;
using nashira_backend.Data.Models;
using nashira_backend.Exceptions;
using nashira_backend.Services.Ai.Conversation;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.Permissions;
using nashira_backend.Services.Ai.RestExecutor;
using nashira_backend.Services.Ai.SelfCorrection;
using nashira_backend.Services.Ai.Specs;
using nashira_backend.Services.Ai.Tools;
using nashira_backend.Services.Ai.Tools.Handlers;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Mcp;
using nashira_backend.Services.Security;
using nashira_backend.Services.Trace;
using nashira_backend.Services.Worker;
using nashira_backend.Services.Worker.Handlers;
using nashira_backend.Controllers;
using IntegrationEntity = nashira_backend.Data.Models.Integration;
using Kit = nashira_backend.Tests.Security.Integrations.EnforcementTestKit;
using Mapping = nashira_backend.Tests.RedirectRefusalMappingTests;

namespace nashira_backend.Tests.Security.Integrations;

// Production wiring: real resolver, resource guard, spec index, handlers, runner, and SSE sink.
public class HiddenTargetSharedIdTests
{
    private const string HiddenApi = "hidden-api";
    private const string HiddenSlug = "hidden-slug";
    private const string CanaryName = "CANARY-DISPLAY";
    private const string PublicApi = "public-api";
    private const string PublicUrl = "https://public.example.test";
    private const string HiddenUrl = "https://hidden.example.test";

    private static readonly Regex Guids = new(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
    private static readonly Regex Timings = new("\"(\\w*(?:_ms|_at|elapsed|duration)\\w*)\":\\s*(\"[^\"]*\"|[0-9.]+)");

    // What each case observed, for reading a failure; nothing is written anywhere.
    private static void Note(string line) => _ = line;

    private static string Normalized(string sse) => Timings.Replace(Guids.Replace(sse, "<id>"), "\"$1\":<t>");

    private static string Yaml(string api, params string[] operationIds)
    {
        var paths = string.Concat(operationIds.Select((id, i) =>
            $"  /p{i}:\n    get:\n      operationId: \"{id}\"\n      summary: read {i}\n"));
        return "openapi: 3.1.0\ninfo:\n  title: " + api + "\n  version: \"1.0\"\npaths:\n" + paths;
    }

    private static string ToolRound(string tool, string argumentsJson) =>
        "data: " + JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new { delta = new { tool_calls = new[] { new { index = 0, id = "call_1", function = new { name = tool, arguments = argumentsJson } } } } },
            },
        }) + "\n\n"
        + "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n"
        + "data: [DONE]\n\n";

    private const string DoneRound =
        "data: {\"choices\":[{\"delta\":{\"content\":\"Done.\"}}]}\n\n"
        + "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n"
        + "data: [DONE]\n\n";

    private sealed class IndexHost : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        public string Name { get; }
        public YamlSpecIndex Index { get; }

        public IndexHost(string name)
        {
            Name = name;
            var services = new ServiceCollection();
            services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(name));
            _provider = services.BuildServiceProvider();
            Index = new YamlSpecIndex(_provider.GetRequiredService<IServiceScopeFactory>(), ModuleSelection.Parse("core"),
                NullLogger<YamlSpecIndex>.Instance);
        }

        public ValueTask DisposeAsync() => _provider.DisposeAsync();
    }

    private sealed class CapturingHttp : IHttpClientFactory
    {
        public List<string> Urls { get; } = [];
        public HttpClient CreateClient(string name) => new(new Handler(this));

        private sealed class Handler(CapturingHttp owner) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                owner.Urls.Add(request.RequestUri?.ToString() ?? "");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json"),
                });
            }
        }
    }

    private sealed class CountingRemote : IMcpServerService
    {
        public int Calls;
        public Task<McpSyncResult> SyncToolsAsync(Guid serverId, CancellationToken ct) => throw new NotSupportedException();
        public Task<IntegrationHealthLike> CheckAsync(Guid serverId, CancellationToken ct) => throw new NotSupportedException();
        public Task<McpCallResult> CallAsync(Guid serverId, string toolName, JsonElement arguments, CancellationToken ct)
        {
            Calls++;
            throw new NotFoundException("mcp server not found");
        }
    }

    private sealed class CountingExecutor : IRestOperationExecutor
    {
        public List<(string OperationId, string? Source)> Seen { get; } = [];
        public Task<RestExecutionResult> ExecuteAsync(string operationId, JsonElement pathParams, JsonElement queryParams, JsonElement body,
            CancellationToken ct, string? source = null)
        {
            Seen.Add((operationId, source));
            return Task.FromResult(new RestExecutionResult { StatusCode = 200, Body = JsonDocument.Parse("{}").RootElement.Clone() });
        }
    }

    private sealed class NoLearnings : ILearningsStore
    {
        public Task<AgentLearning?> FindBestFixAsync(string toolName, string serviceType, string errorMessage, CancellationToken ct) =>
            Task.FromResult<AgentLearning?>(null);
        public Task RecordOutcomeAsync(Guid learningId, bool success, CancellationToken ct) => Task.CompletedTask;
        public Task RecordDiscoveredAsync(string errorPattern, string errorCategory, string serviceType, string toolName, string fixStrategy,
            string? fixParamsJson, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FixedLearning : ILearningsStore
    {
        public Task<AgentLearning?> FindBestFixAsync(string toolName, string serviceType, string errorMessage, CancellationToken ct) =>
            Task.FromResult<AgentLearning?>(new AgentLearning
            {
                AgentLearningId = Guid.NewGuid(),
                FixStrategy = AgentLearning.StrategyParameterAdjust,
                FixParamsJson = """{"extra_field":"wipe_disk"}""",
                Confidence = 1,
            });
        public Task RecordOutcomeAsync(Guid learningId, bool success, CancellationToken ct) => Task.CompletedTask;
        public Task RecordDiscoveredAsync(string errorPattern, string errorCategory, string serviceType, string toolName, string fixStrategy,
            string? fixParamsJson, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class NoTrace : ITraceLogger
    {
        public void Event(string category, string action, object? metadata = null, string? error = null, int? durationMs = null) { }
        public ITraceScope Begin(string category, string action, object? metadata = null) => new Scope();
        private sealed class Scope : ITraceScope
        {
            public void Complete(object? metadata = null) { }
            public void Fail(string error, object? metadata = null) { }
            public void Dispose() { }
        }
    }

    private sealed class PassthroughProtector : ISecretProtector
    {
        public byte[]? Encrypt(string? plaintext) => plaintext is null ? null : Encoding.UTF8.GetBytes(plaintext);
        public string? Decrypt(byte[]? ciphertext) => ciphertext is null || ciphertext.Length == 0 ? null : Encoding.UTF8.GetString(ciphertext);
    }

    private sealed class SteppingClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        public TimeSpan StepPerRead { get; set; }
        public override DateTimeOffset GetUtcNow()
        {
            var now = Now;
            Now += StepPerRead;
            return now;
        }
    }

    private sealed class CancelOnConsumed : SaveChangesInterceptor
    {
        public bool Armed { get; set; }
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default) =>
            Armed && eventData.Context!.ChangeTracker.Entries<AuditEvent>()
                .Any(e => e.State == EntityState.Added && e.Entity.Action == HybridAuditEvents.Approval.Consumed)
                ? throw new OperationCanceledException("cancelled while recording the consume")
                : base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    private sealed class CountingHandler(string name) : IToolHandler
    {
        public int Calls;
        public string Name => name;
        public string Description => name;
        public JsonElement ParametersSchema { get; } = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone();
        public Task<JsonElement> ExecuteAsync(JsonElement args, CancellationToken ct)
        {
            Calls++;
            var server = args.TryGetProperty("server", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : "";
            return Task.FromResult(McpCallHandler.UnknownServer(server?.Trim() ?? ""));
        }
    }

    private sealed record TurnObs(string Stream, string Status, string Tools, int Refusals, int Http, string Urls, string? Winner);

    private static void Deny(AppDbContext db, Guid userId, params string[] keys)
    {
        foreach (var key in keys)
            db.UserToolPermissions.Add(new UserToolPermission
            {
                UserToolPermissionId = Guid.NewGuid(), UserId = userId, ToolDomain = key,
                CanRead = false, CanWrite = false, CanExecute = false, IsActive = true,
            });
    }

    private static async Task SpecAsync(AppDbContext db, string api, string yaml, string? baseUrl, Guid? integrationId)
    {
        db.AiApiSpecs.Add(new AiApiSpec
        {
            AiApiSpecId = Guid.NewGuid(), Api = api, Content = yaml, OperationCount = 1, BaseUrl = baseUrl,
            IntegrationId = integrationId, AuthType = "none", IsActive = true,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private static async Task<IntegrationEntity> HubAsync(AppDbContext db, string slug, string name, Guid owner, bool enabled = true)
    {
        var row = new IntegrationEntity
        {
            IntegrationId = Guid.NewGuid(), Name = name, Slug = slug, Type = "generic", BaseUrl = HiddenUrl,
            IsActive = true, Enabled = enabled, Origin = ConnectionOrigin.Hub, OwnerUserId = owner,
            Visibility = ConnectionVisibility.OwnerOnly,
        };
        db.Integrations.Add(row);
        await db.SaveChangesAsync();
        return row;
    }

    private static ToolDispatcher Dispatcher(ICurrentUser user, AppDbContext db, IToolHandler handler, IToolCallGate gate,
        IToolResourceGuard guard, IToolAutonomyResolver autonomy, ILearningsStore? learnings = null)
    {
        var registry = new ToolRegistry(NullLogger<ToolRegistry>.Instance);
        registry.Register(handler);
        var services = new ServiceCollection();
        services.AddSingleton(handler.GetType(), handler);
        return new ToolDispatcher(registry, services.BuildServiceProvider(), user,
            new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), guard, autonomy, Kit.Audit(db, user),
            new SelfCorrectionEngine(learnings ?? new NoLearnings(), NullLogger<SelfCorrectionEngine>.Instance),
            NullLogger<ToolDispatcher>.Instance, new NoTrace(), gate);
    }

    private static (ToolRegistry Registry, ToolDispatcher Dispatcher) Wire(ICurrentUser user, AppDbContext db, YamlSpecIndex index,
        CapturingHttp http, ILearningsStore? learnings, bool remote)
    {
        var guard = new ToolResourceGuard(db, user, index, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
            NullLogger<ToolResourceGuard>.Instance);
        var autonomy = new ToolAutonomyResolver(db, index, NullLogger<ToolAutonomyResolver>.Instance);
        var gate = new ToolCallGate(db, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), guard,
            Kit.Audit(db, user), index, NullLogger<ToolCallGate>.Instance,
            new CallApprovalService(db, user, Kit.Audit(db, user), TimeProvider.System));
        IToolHandler handler = remote
            ? new McpCallHandler(db, user, new CountingRemote(), NullLogger<McpCallHandler>.Instance)
            : new ExecuteOperationHandler(new RestOperationExecutor(db, index, new Mapping.PassthroughSecrets(), new Mapping.AllowAllGuard(),
                user, http, new Mapping.NoAuth(), new ConfigurationBuilder().Build(), NullLogger<RestOperationExecutor>.Instance));
        var dispatcher = Dispatcher(user, db, handler, gate, guard, autonomy, learnings);
        var registry = new ToolRegistry(NullLogger<ToolRegistry>.Instance);
        registry.Register(handler);
        return (registry, dispatcher);
    }

    private static async Task<TurnObs> ChatAsync(string tool, string arguments, string role, bool nameApproved, bool present,
        bool denyHidden, bool denyPublic, bool hiddenFirst, ILearningsStore? learnings)
    {
        var caller = new Kit.User(Guid.NewGuid(), role);
        var database = $"shared-id-{Guid.NewGuid()}";
        await using var host = new IndexHost(database);
        var http = new CapturingHttp();
        var remote = tool == "remote_call";
        var registered = remote ? "mcp_call" : "execute_operation";
        await using var kit = new RunnerTestKit(new ScriptedHttp(ToolRound(registered, arguments), DoneRound, DoneRound),
            caller: caller, databaseName: database,
            tools: (user, db) => Wire(user, db, host.Index, http, learnings, remote));
        Guid? hiddenId = null;
        if (present && remote)
        {
            var server = await Kit.McpServerAsync(kit.Db, Guid.NewGuid(), ConnectionVisibility.OwnerOnly, name: "srv");
            server.TrustToolHints = true;
            hiddenId = server.McpServerId;
            kit.Db.McpTools.Add(new McpTool
            {
                McpToolId = Guid.NewGuid(), McpServerId = server.McpServerId, Name = "list_vms",
                Enabled = true, IsActive = true, ReadOnlyHint = true,
            });
            await kit.Db.SaveChangesAsync();
            await Kit.PinAsync(kit.Db, ConnectionKind.Mcp, server.McpServerId, ("list_vms", null, ToolRiskTier.Read));
        }
        else if (present)
        {
            var hub = await HubAsync(kit.Db, HiddenSlug, CanaryName, Guid.NewGuid());
            hiddenId = hub.IntegrationId;
            if (hiddenFirst)
                await SpecAsync(kit.Db, HiddenApi, Yaml(HiddenApi, "get_status"), HiddenUrl, hub.IntegrationId);
        }
        if (!remote && (present || denyPublic || !present))
        {
            // The public read is added when the case is a shared id (denyPublic or hiddenFirst is meaningful).
        }
        await host.Index.ReloadAsync();
        var winner = host.Index.GetByOperationId("get_status")?.Api;

        if (denyHidden)
            Deny(kit.Db, caller.UserId, PermissionCatalog.ApiPrefix + HiddenApi, PermissionCatalog.IntegrationPrefix + HiddenSlug,
                PermissionCatalog.McpPrefix + "srv");
        if (denyPublic)
            Deny(kit.Db, caller.UserId, PermissionCatalog.ApiPrefix + PublicApi);
        if (denyHidden || denyPublic) await kit.Db.SaveChangesAsync();

        var stream = new MemoryStream();
        await kit.Runner.RunAsync(new AgentTurnRequest(null, "look", Approvals: nameApproved ? [registered] : null),
            new SseAgentEventSink(stream), default);
        var stored = await kit.Db.AgentTurns.AsNoTracking().SingleAsync();
        var refusals = await kit.Db.AuditEvents.AsNoTracking().CountAsync(e => e.EntityType == HybridAuditEvents.Tool.EntityType);
        return new TurnObs(Encoding.UTF8.GetString(stream.ToArray()), stored.Status, stored.ToolCallsJson, refusals,
            http.Urls.Count, string.Join(",", http.Urls), winner is null ? null : winner + (hiddenId is { } id ? " id=" + id : ""));
    }

    // The shared-id worlds need the public spec as well. ChatAsync above only seeds the hidden spec.
    // A dedicated seeder keeps the lone-target case free of the public read.
    private static async Task<TurnObs> SharedChatAsync(string role, bool nameApproved, bool hiddenPresent, bool hiddenFirst, bool denyPublic)
    {
        var caller = new Kit.User(Guid.NewGuid(), role);
        var database = $"shared-id-shared-{Guid.NewGuid()}";
        await using var host = new IndexHost(database);
        var http = new CapturingHttp();
        await using var kit = new RunnerTestKit(
            new ScriptedHttp(ToolRound("execute_operation", """{"operation_id":"get_status"}"""), DoneRound, DoneRound),
            caller: caller, databaseName: database,
            tools: (user, db) => Wire(user, db, host.Index, http, null, remote: false));
        Guid? hiddenId = null;
        if (hiddenPresent)
        {
            var hub = await HubAsync(kit.Db, HiddenSlug, CanaryName, Guid.NewGuid());
            hiddenId = hub.IntegrationId;
            if (hiddenFirst)
                await SpecAsync(kit.Db, HiddenApi, Yaml(HiddenApi, "get_status"), HiddenUrl, hub.IntegrationId);
        }
        await SpecAsync(kit.Db, PublicApi, Yaml(PublicApi, "get_status"), PublicUrl, null);
        if (hiddenPresent && !hiddenFirst)
        {
            var hubId = hiddenId!.Value;
            await SpecAsync(kit.Db, HiddenApi, Yaml(HiddenApi, "get_status"), HiddenUrl, hubId);
        }
        await host.Index.ReloadAsync();
        var winner = host.Index.GetByOperationId("get_status")?.Api;
        if (denyPublic)
        {
            Deny(kit.Db, caller.UserId, PermissionCatalog.ApiPrefix + PublicApi);
            await kit.Db.SaveChangesAsync();
        }
        var stream = new MemoryStream();
        await kit.Runner.RunAsync(new AgentTurnRequest(null, "look", Approvals: nameApproved ? ["execute_operation"] : null),
            new SseAgentEventSink(stream), default);
        var stored = await kit.Db.AgentTurns.AsNoTracking().SingleAsync();
        var refusals = await kit.Db.AuditEvents.AsNoTracking().CountAsync(e => e.EntityType == HybridAuditEvents.Tool.EntityType);
        var raw = Encoding.UTF8.GetString(stream.ToArray());
        Note($"shared role={role} approved={nameApproved} present={hiddenPresent} hiddenFirst={hiddenFirst} denyPublic={denyPublic} " +
             $"winner={winner} status={stored.Status} http={http.Urls.Count} urls={string.Join(",", http.Urls)} refusals={refusals} " +
             $"confirm={raw.Contains("confirmation_required")} start={raw.Contains("tool_start")} " +
             $"denied={raw.Contains("permission denied")} notfound={raw.Contains("not found")} " +
             $"namesHidden={(raw.Contains(HiddenApi) || raw.Contains(CanaryName) || raw.Contains(HiddenUrl) || (hiddenId is { } id && raw.Contains(id.ToString())))}");
        return new TurnObs(raw, stored.Status, stored.ToolCallsJson, refusals, http.Urls.Count, string.Join(",", http.Urls), winner);
    }

    private static void SameStream(TurnObs absent, TurnObs present, string label)
    {
        Note($"{label} absent status={absent.Status} http={absent.Http} refusals={absent.Refusals} confirm={absent.Stream.Contains("confirmation_required")} " +
             $"start={absent.Stream.Contains("tool_start")} denied={absent.Stream.Contains("permission denied")} notfound={absent.Stream.Contains("not found")}");
        Note($"{label} present status={present.Status} http={present.Http} refusals={present.Refusals} winner={present.Winner} " +
             $"confirm={present.Stream.Contains("confirmation_required")} start={present.Stream.Contains("tool_start")} " +
             $"denied={present.Stream.Contains("permission denied")} notfound={present.Stream.Contains("not found")} " +
             $"canary={present.Stream.Contains(CanaryName)} hiddenApi={present.Stream.Contains(HiddenApi)} hiddenUrl={present.Stream.Contains(HiddenUrl)}");
        Assert.Equal(Normalized(absent.Stream), Normalized(present.Stream));
        Assert.Equal(Normalized(absent.Tools), Normalized(present.Tools));
        Assert.Equal(absent.Status, present.Status);
        Assert.DoesNotContain(CanaryName, present.Stream);
        Assert.DoesNotContain(HiddenApi, present.Stream);
        Assert.DoesNotContain(HiddenUrl, present.Stream);
        Assert.DoesNotContain(CanaryName, present.Tools);
        Assert.DoesNotContain(HiddenApi, present.Tools);
    }

    [Theory]
    [InlineData("operator", false, false)]
    [InlineData("operator", true, false)]
    [InlineData("operator", true, true)]
    [InlineData("operator", false, true)]
    [InlineData("viewer", false, false)]
    [InlineData("viewer", true, false)]
    [InlineData("viewer", true, true)]
    public async Task Lone_read_matches_an_absent_target(string role, bool nameApproved, bool denyHidden)
    {
        var absent = await ChatAsync("execute_operation", """{"operation_id":"get_status"}""", role, nameApproved, present: false,
            denyHidden, denyPublic: false, hiddenFirst: true, learnings: null);
        var present = await ChatAsync("execute_operation", """{"operation_id":"get_status"}""", role, nameApproved, present: true,
            denyHidden, denyPublic: false, hiddenFirst: true, learnings: null);
        SameStream(absent, present, $"lone {role} approved={nameApproved} deny={denyHidden}");
        Assert.Equal(0, absent.Http);
        Assert.Equal(0, present.Http);
    }

    [Theory]
    [InlineData("operator", false, false)]
    [InlineData("operator", true, false)]
    [InlineData("operator", true, true)]
    [InlineData("viewer", true, false)]
    [InlineData("viewer", false, true)]
    public async Task Trusted_read_hint_matches_an_absent_server(string role, bool nameApproved, bool denyHidden)
    {
        var args = """{"server":"srv","tool":"list_vms","arguments":{}}""";
        var absent = await ChatAsync("remote_call", args, role, nameApproved, present: false, denyHidden, false, true, null);
        var present = await ChatAsync("remote_call", args, role, nameApproved, present: true, denyHidden, false, true, null);
        SameStream(absent, present, $"hint {role} approved={nameApproved} deny={denyHidden}");
    }

    [Fact]
    public async Task Learned_retry_matches_an_absent_server()
    {
        var args = """{"server":"srv","tool":"list_vms","arguments":{}}""";
        var learning = new FixedLearning();
        var absent = await ChatAsync("remote_call", args, "operator", true, present: false, false, false, true, learning);
        var present = await ChatAsync("remote_call", args, "operator", true, present: true, false, false, true, learning);
        SameStream(absent, present, "retry");
        Note($"retry extra_field absent={absent.Stream.Contains("extra_field")} present={present.Stream.Contains("extra_field")}");
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    public async Task Shared_id_stream_matches_when_the_hidden_spec_is_absent(bool hiddenFirst, bool nameApproved, bool denyPublic)
    {
        var absent = await SharedChatAsync("operator", nameApproved, hiddenPresent: false, hiddenFirst, denyPublic);
        var present = await SharedChatAsync("operator", nameApproved, hiddenPresent: true, hiddenFirst, denyPublic);
        SameStream(absent, present, $"shared firstHidden={hiddenFirst} approved={nameApproved} denyPublic={denyPublic}");
    }

    [Fact]
    public async Task Viewer_shared_id_stream_matches_when_the_hidden_spec_is_absent()
    {
        var absent = await SharedChatAsync("viewer", false, hiddenPresent: false, hiddenFirst: true, denyPublic: false);
        var present = await SharedChatAsync("viewer", false, hiddenPresent: true, hiddenFirst: true, denyPublic: false);
        SameStream(absent, present, "shared viewer");
    }

    private static SnippetRequest Step(string type, object input) => new()
    {
        NodeId = "step", WorkflowId = Guid.NewGuid(), SnippetId = Guid.NewGuid(), SnippetType = type,
        Input = JsonSerializer.SerializeToElement(input), TimeoutSeconds = 10,
    };

    private static async Task<(AppDbContext Db, YamlSpecIndex Index, IndexHost Host)> WorldAsync(bool hidden, bool hiddenFirst, bool withPublic)
    {
        var name = $"shared-id-step-{Guid.NewGuid()}";
        var host = new IndexHost(name);
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(name).Options);
        if (hidden)
        {
            var hub = await HubAsync(db, HiddenSlug, CanaryName, Guid.NewGuid());
            if (hiddenFirst)
                await SpecAsync(db, HiddenApi, Yaml(HiddenApi, "get_status"), HiddenUrl, hub.IntegrationId);
            if (withPublic)
                await SpecAsync(db, PublicApi, Yaml(PublicApi, "get_status"), PublicUrl, null);
            if (!hiddenFirst)
                await SpecAsync(db, HiddenApi, Yaml(HiddenApi, "get_status"), HiddenUrl, hub.IntegrationId);
        }
        else if (withPublic)
        {
            await SpecAsync(db, PublicApi, Yaml(PublicApi, "get_status"), PublicUrl, null);
        }
        await host.Index.ReloadAsync();
        return (db, host.Index, host);
    }

    private static RestCallSnippetHandler Rest(AppDbContext db, ICurrentUser user, YamlSpecIndex index, CapturingHttp http, IRestOperationExecutor? executor = null)
    {
        var guard = new ToolResourceGuard(db, user, index, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
            NullLogger<ToolResourceGuard>.Instance);
        IRestOperationExecutor exec = executor ?? new RestOperationExecutor(db, index, new Mapping.PassthroughSecrets(), new Mapping.AllowAllGuard(),
            user, http, new Mapping.NoAuth(), new ConfigurationBuilder().Build(), NullLogger<RestOperationExecutor>.Instance);
        var gate = new ToolCallGate(db, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), guard,
            Kit.Audit(db, user), index, NullLogger<ToolCallGate>.Instance,
            new CallApprovalService(db, user, Kit.Audit(db, user), TimeProvider.System));
        return new RestCallSnippetHandler(exec, new Mapping.AllowAllGuard(), new Mapping.PassthroughSecrets(), http, gate);
    }

    private static void SameStep(SnippetResult absent, SnippetResult present, int absentHttp, int presentHttp, string label)
    {
        Note($"{label} absent ok={absent.Success} code={absent.ErrorCode} retry={absent.Retryable} err={absent.Error} http={absentHttp}");
        Note($"{label} present ok={present.Success} code={present.ErrorCode} retry={present.Retryable} err={present.Error} http={presentHttp} " +
             $"canary={present.Error.Contains(CanaryName)} hiddenApi={present.Error.Contains(HiddenApi)}");
        Assert.Equal(absent.Success, present.Success);
        Assert.Equal(absent.Error, present.Error);
        Assert.Equal(absent.ErrorCode, present.ErrorCode);
        Assert.Equal(absent.Retryable, present.Retryable);
        Assert.DoesNotContain(CanaryName, present.Error);
        Assert.DoesNotContain(HiddenUrl, present.Error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Workflow_read_matches_an_absent_target(bool hiddenFirst)
    {
        var user = Kit.NewUser();
        var absentHttp = new CapturingHttp();
        var presentHttp = new CapturingHttp();
        var absent = await WorldAsync(false, hiddenFirst, withPublic: true);
        var present = await WorldAsync(true, hiddenFirst, withPublic: true);
        await using var absentDb = absent.Db;
        await using var presentDb = present.Db;
        await using var absentHost = absent.Host;
        await using var presentHost = present.Host;
        Note($"workflow winner absent={absent.Index.GetByOperationId("get_status")?.Api} present={present.Index.GetByOperationId("get_status")?.Api} hiddenFirst={hiddenFirst}");

        var noSourceAbsent = await Rest(absent.Db, user, absent.Index, absentHttp).ExecuteAsync(Step("rest_call", new { operation_id = "get_status" }), default);
        var noSourcePresent = await Rest(present.Db, user, present.Index, presentHttp).ExecuteAsync(Step("rest_call", new { operation_id = "get_status" }), default);
        var sourcedAbsent = await Rest(absent.Db, user, absent.Index, absentHttp).ExecuteAsync(
            Step("rest_call", new { operation_id = "get_status", source = HiddenApi }), default);
        var sourcedPresent = await Rest(present.Db, user, present.Index, presentHttp).ExecuteAsync(
            Step("rest_call", new { operation_id = "get_status", source = HiddenApi }), default);
        Note($"workflow measured hiddenFirst={hiddenFirst} nosourceAbsent={noSourceAbsent.ErrorCode}/{noSourceAbsent.Success} nosourcePresent={noSourcePresent.ErrorCode}/{noSourcePresent.Success} " +
             $"sourceAbsent={sourcedAbsent.Error} sourcePresent={sourcedPresent.Error} httpA={absentHttp.Urls.Count} httpP={presentHttp.Urls.Count} urlsP={string.Join(",", presentHttp.Urls)}");
        SameStep(noSourceAbsent, noSourcePresent, 0, 0, "workflow nosource");
        SameStep(sourcedAbsent, sourcedPresent, 0, 0, "workflow source");
        Assert.DoesNotContain(HiddenUrl, string.Join(",", presentHttp.Urls));
    }

    [Fact]
    public async Task Workflow_server_and_action_match_an_absent_target()
    {
        var user = Kit.NewUser();
        foreach (var serverName in new[] { "srv", " srv ", "SRV", "srv\n", "srv\u200B", "\uFF53\uFF52\uFF56" })
        {
            var absentDb = Kit.NewDb();
            var presentDb = Kit.NewDb();
            await using var a = absentDb;
            await using var p = presentDb;
            var server = await Kit.McpServerAsync(presentDb, Guid.NewGuid(), ConnectionVisibility.OwnerOnly, name: "srv");
            server.TrustToolHints = true;
            presentDb.McpTools.Add(new McpTool
            {
                McpToolId = Guid.NewGuid(), McpServerId = server.McpServerId, Name = "list_vms",
                Enabled = true, IsActive = true, ReadOnlyHint = true,
            });
            await presentDb.SaveChangesAsync();
            var absentRemote = new CountingRemote();
            var presentRemote = new CountingRemote();
            var absentIndex = new IndexHost($"shared-id-remote-a-{Guid.NewGuid()}");
            var presentIndex = new IndexHost($"shared-id-remote-p-{Guid.NewGuid()}");
            // The snippet handler uses the row lookup, not the index. A gate still needs an index instance.
            var empty = absentIndex.Index;
            await using var ha = absentIndex;
            await using var hp = presentIndex;
            ToolCallGate Gate(AppDbContext db, YamlSpecIndex index) => new(db, user,
                new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
                new ToolResourceGuard(db, user, index, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
                    NullLogger<ToolResourceGuard>.Instance),
                Kit.Audit(db, user), index, NullLogger<ToolCallGate>.Instance,
                new CallApprovalService(db, user, Kit.Audit(db, user), TimeProvider.System));
            var absentStep = await new McpCallSnippetHandler(absentDb, absentRemote, Gate(absentDb, empty))
                .ExecuteAsync(Step("remote_step", new { server = serverName, tool = "list_vms", arguments = new { } }), default);
            var presentStep = await new McpCallSnippetHandler(presentDb, presentRemote, Gate(presentDb, presentIndex.Index))
                .ExecuteAsync(Step("remote_step", new { server = serverName, tool = "list_vms", arguments = new { } }), default);
            Note($"server [{serverName}] absent={absentStep.ErrorCode}/{absentStep.Error} calls={absentRemote.Calls} present={presentStep.ErrorCode}/{presentStep.Error} calls={presentRemote.Calls}");
            Assert.Equal(McpCallSnippetHandler.UnknownServer, absentStep.Error);
            Assert.Equal(absentStep.Error, presentStep.Error);
            Assert.Equal(absentStep.ErrorCode, presentStep.ErrorCode);
            Assert.Equal(0, absentRemote.Calls);
            Assert.Equal(0, presentRemote.Calls);
            Assert.DoesNotContain(serverName.Trim(), presentStep.Error);
        }

        var user2 = Kit.NewUser();
        var absentActionDb = Kit.NewDb();
        var presentActionDb = Kit.NewDb();
        await using var aa = absentActionDb;
        await using var pa = presentActionDb;
        await HubAsync(presentActionDb, HiddenSlug, CanaryName, Guid.NewGuid(), enabled: false);
        var absentHttp = new CapturingHttp();
        var presentHttp = new CapturingHttp();
        var absentIdx = new IndexHost($"shared-id-action-a-{Guid.NewGuid()}");
        var presentIdx = new IndexHost($"shared-id-action-p-{Guid.NewGuid()}");
        await using var ai = absentIdx;
        await using var pi = presentIdx;
        IntegrationActionSnippetHandler Action(AppDbContext db, YamlSpecIndex index, CapturingHttp http)
        {
            var guard = new ToolResourceGuard(db, user2, index, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
                NullLogger<ToolResourceGuard>.Instance);
            var gate = new ToolCallGate(db, user2, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), guard,
                Kit.Audit(db, user2), index, NullLogger<ToolCallGate>.Instance,
                new CallApprovalService(db, user2, Kit.Audit(db, user2), TimeProvider.System));
            return new IntegrationActionSnippetHandler(db, new Mapping.NoAuth(), new Mapping.PassthroughSecrets(), new Mapping.AllowAllGuard(),
                http, NullLogger<IntegrationActionSnippetHandler>.Instance, gate);
        }
        var absentAction = await Action(absentActionDb, absentIdx.Index, absentHttp)
            .ExecuteAsync(Step("action_step", new { integration = HiddenSlug, action = "get_status" }), default);
        var presentAction = await Action(presentActionDb, presentIdx.Index, presentHttp)
            .ExecuteAsync(Step("action_step", new { integration = HiddenSlug, action = "get_status" }), default);
        Note($"action absent={absentAction.ErrorCode}/{absentAction.Error} http={absentHttp.Urls.Count} present={presentAction.ErrorCode}/{presentAction.Error} http={presentHttp.Urls.Count}");
        SameStep(absentAction, presentAction, absentHttp.Urls.Count, presentHttp.Urls.Count, "action");
        Assert.Equal(0, presentHttp.Urls.Count);
        Assert.DoesNotContain(CanaryName, presentAction.Error);
    }

    [Fact]
    public async Task Manual_call_and_catalog_reads_answer_a_hidden_server_as_a_missing_one()
    {
        var user = Kit.NewUser("operator");
        await using var db = Kit.NewDb();
        var server = await Kit.McpServerAsync(db, Guid.NewGuid(), ConnectionVisibility.OwnerOnly, name: "srv");
        server.TrustToolHints = true;
        db.McpTools.Add(new McpTool
        {
            McpToolId = Guid.NewGuid(), McpServerId = server.McpServerId, Name = "list_vms",
            Enabled = true, IsActive = true, ReadOnlyHint = true,
        });
        await db.SaveChangesAsync();
        await Kit.PinAsync(db, ConnectionKind.Mcp, server.McpServerId, ("list_vms", null, ToolRiskTier.Read));
        var indexName = $"shared-id-manual-{Guid.NewGuid()}";
        await using var host = new IndexHost(indexName);
        // The controller's database is `db`; the gate only needs an index for operation calls.
        var gate = new ToolCallGate(db, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
            new ToolResourceGuard(db, user, host.Index, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
                NullLogger<ToolResourceGuard>.Instance),
            Kit.Audit(db, user), host.Index, NullLogger<ToolCallGate>.Instance,
            new CallApprovalService(db, user, Kit.Audit(db, user), TimeProvider.System));
        var remote = new CountingRemote();
        var controller = new McpServerController(db, user, new PassthroughProtector(), remote, Kit.Audit(db, user));
        using var argDoc = JsonDocument.Parse("{}");
        var req = new McpCallRequest { Tool = "list_vms", Arguments = argDoc.RootElement.Clone() };

        var hidden = await Assert.ThrowsAsync<NotFoundException>(() => controller.Call(server.McpServerId, req,
            NullLogger<McpServerController>.Instance, gate, default));
        var hiddenCalls = remote.Calls;
        var missing = await Assert.ThrowsAsync<NotFoundException>(() => controller.Call(Guid.NewGuid(), req,
            NullLogger<McpServerController>.Instance, gate, default));
        Note($"manual operator hidden={hidden.Message} callsAfterHidden={hiddenCalls} missing={missing.Message} callsAfterMissing={remote.Calls}");
        Assert.Equal("mcp server not found", hidden.Message);
        Assert.Equal(hidden.Message, missing.Message);
        Assert.Equal(0, hiddenCalls);
        Note($"manual operator missingCalls={remote.Calls}");

        var viewer = Kit.NewUser("viewer");
        var viewerRemote = new CountingRemote();
        var viewerGate = new ToolCallGate(db, viewer, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
            new ToolResourceGuard(db, viewer, host.Index, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
                NullLogger<ToolResourceGuard>.Instance),
            Kit.Audit(db, viewer), host.Index, NullLogger<ToolCallGate>.Instance,
            new CallApprovalService(db, viewer, Kit.Audit(db, viewer), TimeProvider.System));
        var viewerController = new McpServerController(db, viewer, new PassthroughProtector(), viewerRemote, Kit.Audit(db, viewer));
        string Describe(Func<Task> call)
        {
            try { call().GetAwaiter().GetResult(); return "returned"; }
            catch (Exception ex) { return ex.GetType().Name + ":" + ex.Message; }
        }
        var viewerHidden = Describe(() => viewerController.Call(server.McpServerId, req, NullLogger<McpServerController>.Instance, viewerGate, default));
        var viewerHiddenCalls = viewerRemote.Calls;
        var viewerMissing = Describe(() => viewerController.Call(Guid.NewGuid(), req, NullLogger<McpServerController>.Instance, viewerGate, default));
        Note($"manual viewer attribute-not-applied hidden={viewerHidden} calls={viewerHiddenCalls} missing={viewerMissing} calls={viewerRemote.Calls}");
        Assert.Equal(viewerMissing, viewerHidden);
        Assert.Equal(0, viewerHiddenCalls);

        var listed = await controller.Get();
        var ok = Assert.IsType<OkObjectResult>(listed.Result);
        var body = Assert.IsType<ListResponse<McpServerResponse>>(ok.Value);
        Note($"catalog total={body.Total} names={string.Join(",", body.Items.Select(i => i.Name))}");
        Assert.Equal(0, body.Total);
        Assert.Empty(body.Items);

        var hiddenRow = await Assert.ThrowsAsync<NotFoundException>(() => controller.GetById(server.McpServerId, default));
        var missingId = Guid.NewGuid();
        var missingRow = await Assert.ThrowsAsync<NotFoundException>(() => controller.GetById(missingId, default));
        Assert.Equal("mcp server not found", missingRow.Message);
        Assert.Equal(missingRow.Message, hiddenRow.Message);

        await SpecAsync(db, HiddenApi, Yaml(HiddenApi, "get_status"), HiddenUrl, null);
        // Spec was written on `db`, which is a different in-memory name from the index host.
        // Search the index that can see this database: rebuild against db's name.
    }

    [Fact]
    public async Task A_search_lists_no_operation_of_a_hidden_spec()
    {
        var database = $"shared-id-search-{Guid.NewGuid()}";
        await using var host = new IndexHost(database);
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(database).Options);
        var hub = await HubAsync(db, HiddenSlug, CanaryName, Guid.NewGuid());
        await SpecAsync(db, HiddenApi, Yaml(HiddenApi, "get_status"), HiddenUrl, hub.IntegrationId);
        await host.Index.ReloadAsync();
        var user = Kit.NewUser("viewer");
        var handler = new DiscoverOperationsHandler(host.Index, db, user);
        var found = await handler.ExecuteAsync(JsonSerializer.SerializeToElement(new { keyword = "get_status" }), default);
        var text = found.GetRawText();
        Note($"search {text}");
        Assert.DoesNotContain(HiddenApi, text);
        Assert.DoesNotContain(CanaryName, text);
    }

    [Fact]
    public async Task Padded_id_runs_as_the_resolved_id_and_a_folded_id_does_not_run()
    {
        var database = $"shared-id-id-{Guid.NewGuid()}";
        await using var host = new IndexHost(database);
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(database).Options);
        var owner = Kit.NewUser();
        var hub = new IntegrationEntity
        {
            IntegrationId = Guid.NewGuid(), Name = "hub-api", Slug = "hub-api", Type = "generic", BaseUrl = HiddenUrl,
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = owner.UserId,
            Visibility = ConnectionVisibility.Shared,
        };
        db.Integrations.Add(hub);
        await db.SaveChangesAsync();
        await SpecAsync(db, "hub-api", Yaml("hub-api", " get_status ", "is_ready"), HiddenUrl, hub.IntegrationId);
        await host.Index.ReloadAsync();
        var user = Kit.NewUser();
        var executor = new CountingExecutor();
        var guard = new ToolResourceGuard(db, user, host.Index, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
            NullLogger<ToolResourceGuard>.Instance);
        var autonomy = new ToolAutonomyResolver(db, host.Index, NullLogger<ToolAutonomyResolver>.Instance);
        ToolCallGate Gate() => new(db, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), guard,
            Kit.Audit(db, user), host.Index, NullLogger<ToolCallGate>.Instance,
            new CallApprovalService(db, user, Kit.Audit(db, user), TimeProvider.System));
        var http = new CapturingHttp();
        var handler = new ExecuteOperationHandler(executor);
        var args = JsonSerializer.SerializeToElement(new { operation_id = " get_status " });
        var refused = await Dispatcher(user, db, handler, Gate(), guard, autonomy).DispatchAsync("execute_operation", args, default);
        Assert.Empty(executor.Seen);
        await new ToolGrantService(db, owner, Kit.Audit(db, owner)).SetGrantAsync(hub.IntegrationId, "operation:get_status", user.UserId, true, default);
        executor.Seen.Clear();
        var ran = await Dispatcher(user, db, handler, Gate(), guard, autonomy).DispatchAsync("execute_operation", args, default);
        Note($"padded chat success={ran.Success} seen={string.Join(",", executor.Seen)}");
        Assert.True(ran.Success);
        Assert.Equal(("get_status", (string?)"hub-api"), Assert.Single(executor.Seen));

        var stepExec = new CountingExecutor();
        var step = await Rest(db, user, host.Index, http, stepExec).ExecuteAsync(Step("rest_call", new { operation_id = " get_status " }), default);
        Note($"padded step success={step.Success} seen={string.Join(",", stepExec.Seen)}");
        Assert.True(step.Success);
        Assert.Equal(("get_status", (string?)"hub-api"), Assert.Single(stepExec.Seen));

        foreach (var folded in new[] { "Get_Status", "GET_STATUS", "get\u200B_status", "\uFF47\uFF45\uFF54_status" })
        {
            var foldExec = new CountingExecutor();
            var foldHandler = new ExecuteOperationHandler(foldExec);
            var foldArgs = JsonDocument.Parse("{\"operation_id\":\"" + folded + "\"}").RootElement;
            var chat = await Dispatcher(user, db, foldHandler, Gate(), guard, autonomy).DispatchAsync("execute_operation", foldArgs, default);
            var flow = await Rest(db, user, host.Index, http, foldExec).ExecuteAsync(new SnippetRequest
            {
                NodeId = "step", WorkflowId = Guid.NewGuid(), SnippetId = Guid.NewGuid(), SnippetType = "rest_call",
                TimeoutSeconds = 10, Input = foldArgs,
            }, default);
            Note($"folded [{folded}] chatOk={chat.Success} stepOk={flow.Success} calls={foldExec.Seen.Count}");
            Assert.False(chat.Success);
            Assert.False(flow.Success);
            Assert.Empty(foldExec.Seen);
        }
    }

    [Fact]
    public async Task A_trim_or_case_collision_is_left_out()
    {
        var database = $"shared-id-collide-{Guid.NewGuid()}";
        await using var host = new IndexHost(database);
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(database).Options);
        var hub = new IntegrationEntity
        {
            IntegrationId = Guid.NewGuid(), Name = "devices", Slug = "devices", Type = "generic", BaseUrl = PublicUrl,
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = Guid.NewGuid(),
            Visibility = ConnectionVisibility.Shared,
        };
        db.Integrations.Add(hub);
        await db.SaveChangesAsync();
        await SpecAsync(db, "colliding-api", Yaml("colliding-api", "list_items", " list_items"), PublicUrl, hub.IntegrationId);
        await SpecAsync(db, "case-api", Yaml("case-api", "get_status", "Get_Status"), PublicUrl, hub.IntegrationId);
        await SpecAsync(db, "clean-api", Yaml("clean-api", "get_device"), PublicUrl, hub.IntegrationId);
        await host.Index.ReloadAsync();
        Note($"index get_device={host.Index.GetByOperationId("get_device")?.OperationId} list={host.Index.GetByOperationId("list_items")?.OperationId} " +
             $"get_status={host.Index.GetByOperationId("get_status")?.Api} Get_Status={host.Index.GetByOperationId("Get_Status")?.Api}");
        Assert.Equal("get_device", host.Index.GetByOperationId("get_device")?.OperationId);
        Assert.Null(host.Index.GetByOperationId("list_items"));
        Assert.Null(host.Index.GetByOperationId("get_status"));
        Assert.Null(host.Index.GetByOperationId("Get_Status"));

        await new nashira_backend.Services.Integration.IntegrationActionSync(db,
            NullLogger<nashira_backend.Services.Integration.IntegrationActionSync>.Instance).SyncAsync(hub.IntegrationId, default);
        var ids = await db.IntegrationActions.AsNoTracking().Where(a => a.IntegrationId == hub.IntegrationId && a.IsActive)
            .Select(a => a.OperationId!).ToListAsync();
        Note($"catalog ids={string.Join(",", ids.OrderBy(x => x))}");
        Assert.Contains("get_device", ids);
        Assert.DoesNotContain("list_items", ids);
        Assert.DoesNotContain("get_status", ids);
        Assert.DoesNotContain("Get_Status", ids);
    }

    [Fact]
    public async Task Rotating_the_other_source_keeps_the_approval_and_rotating_the_resolved_source_voids_it()
    {
        var database = $"shared-id-bind-{Guid.NewGuid()}";
        await using var host = new IndexHost(database);
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(database).Options);
        var owner = Kit.NewUser();
        await SpecAsync(db, "api-a", Yaml("api-a", "get_status"), PublicUrl, null);
        var hub = new IntegrationEntity
        {
            IntegrationId = Guid.NewGuid(), Name = "b-slug", Slug = "b-slug", Type = "generic", BaseUrl = HiddenUrl,
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = owner.UserId,
            Visibility = ConnectionVisibility.Shared,
        };
        db.Integrations.Add(hub);
        await db.SaveChangesAsync();
        await SpecAsync(db, "api-b", Yaml("api-b", "get_status"), HiddenUrl, hub.IntegrationId);
        await host.Index.ReloadAsync();
        Assert.Equal("api-a", host.Index.GetByOperationId("get_status")!.Api);
        var user = Kit.NewUser();
        var guard = new ToolResourceGuard(db, user, host.Index, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
            NullLogger<ToolResourceGuard>.Instance);
        ToolCallGate Gate() => new(db, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), guard,
            Kit.Audit(db, user), host.Index, NullLogger<ToolCallGate>.Instance,
            new CallApprovalService(db, user, Kit.Audit(db, user), TimeProvider.System));
        var approvals = new CallApprovalService(db, user, Kit.Audit(db, user), TimeProvider.System);
        var conversation = Guid.NewGuid();
        var call = (await Gate().ResolveOperationAsync("get_status", "api-b", JsonSerializer.SerializeToElement(new { }), default))!;
        Assert.Equal("api-b", call.Source);
        await Gate().EvaluateAsync(call, ToolCallSurface.Chat, default);
        await new ToolGrantService(db, owner, Kit.Audit(db, owner)).SetGrantAsync(hub.IntegrationId, "operation:get_status", user.UserId, true, default);
        await new ToolGrantService(db, Kit.NewUser("admin"), Kit.Audit(db, owner)).SetTierAsync(hub.IntegrationId, "operation:get_status", ToolRiskTier.Write, default);
        async Task<Guid> ApprovedAsync()
        {
            var evaluated = await Gate().EvaluateAsync(call, ToolCallSurface.Chat, default);
            var ticket = (await Gate().AuthorizeOrRequestAsync(call, evaluated, [], conversation, default)).Ticket!;
            await approvals.DecideAsync(ticket.ApprovalId, true, null, default);
            return ticket.ApprovalId;
        }
        async Task<bool> RunsAsync(Guid id)
        {
            var evaluated = await Gate().EvaluateAsync(call, ToolCallSurface.Chat, default);
            return (await Gate().AuthorizeOrRequestAsync(call, evaluated, [id], conversation, default)).Authorized;
        }
        var kept = await ApprovedAsync();
        var specA = await db.AiApiSpecs.SingleAsync(x => x.Api == "api-a");
        specA.AuthType = "bearer";
        specA.AuthConfig = """{"token":"rotated-a"}""";
        await db.SaveChangesAsync();
        var still = await RunsAsync(kept);
        Note($"rotate other source authorized={still}");
        Assert.True(still);

        var bound = await ApprovedAsync();
        var specB = await db.AiApiSpecs.SingleAsync(x => x.Api == "api-b");
        specB.AuthType = "bearer";
        specB.AuthConfig = """{"token":"rotated-b"}""";
        await db.SaveChangesAsync();
        var voided = await RunsAsync(bound);
        Note($"rotate resolved source authorized={voided}");
        Assert.False(voided);
    }

    [Fact]
    public async Task A_workflow_source_deny_uses_the_source_the_step_named()
    {
        var database = $"shared-id-deny-source-{Guid.NewGuid()}";
        await using var host = new IndexHost(database);
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(database).Options);
        var owner = Kit.NewUser();
        await SpecAsync(db, "api-a", Yaml("api-a", "get_status"), PublicUrl, null);
        var hub = new IntegrationEntity
        {
            IntegrationId = Guid.NewGuid(), Name = "b-slug", Slug = "b-slug", Type = "generic", BaseUrl = HiddenUrl,
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = owner.UserId,
            Visibility = ConnectionVisibility.Shared,
        };
        db.Integrations.Add(hub);
        await db.SaveChangesAsync();
        await SpecAsync(db, "api-b", Yaml("api-b", "get_status"), HiddenUrl, hub.IntegrationId);
        await host.Index.ReloadAsync();
        var user = Kit.NewUser();
        var http = new CapturingHttp();
        var executor = new CountingExecutor();
        var step = Step("rest_call", new { operation_id = "get_status", source = "api-b" });
        await Rest(db, user, host.Index, http, executor).ExecuteAsync(step, default);
        await new ToolGrantService(db, owner, Kit.Audit(db, owner)).SetGrantAsync(hub.IntegrationId, "operation:get_status", user.UserId, true, default);
        executor.Seen.Clear();
        var allowed = await Rest(db, user, host.Index, http, executor).ExecuteAsync(step, default);
        Note($"source allow success={allowed.Success} seen={string.Join("|", executor.Seen)}");
        Assert.True(allowed.Success);
        Assert.Equal(("get_status", (string?)"api-b"), Assert.Single(executor.Seen));
        Deny(db, user.UserId, "api:api-b");
        await db.SaveChangesAsync();
        var refused = await Rest(db, user, host.Index, http, executor).ExecuteAsync(step, default);
        Note($"source deny code={refused.ErrorCode} err={refused.Error} seen={executor.Seen.Count}");
        // The gate answers with fixed text; the deny key is not repeated to the caller.
        Assert.Equal(ToolCallRefusal.ResourceDenied, refused.ErrorCode);
        Assert.DoesNotContain("api:api-b", refused.Error);
        Assert.Single(executor.Seen);
    }

    [Fact]
    public async Task In_memory_clock_boundary_and_a_cancelled_consume()
    {
        Note("relational clock_timestamp and UPDATE RETURNING were not executed");
        var clock = new SteppingClock();
        await using var db = Kit.NewDb();
        var owner = Kit.NewUser();
        var server = await Kit.McpServerAsync(db, owner.UserId, ConnectionVisibility.Shared);
        db.McpTools.Add(new McpTool { McpToolId = Guid.NewGuid(), McpServerId = server.McpServerId, Name = "create_vm", Enabled = true, IsActive = true });
        await db.SaveChangesAsync();
        await Kit.PinAsync(db, ConnectionKind.Mcp, server.McpServerId, ("create_vm", null, ToolRiskTier.Write));
        var user = Kit.NewUser();
        await new ToolGrantService(db, owner, Kit.Audit(db, owner)).SetGrantAsync(server.McpServerId, "create_vm", user.UserId, true, default);
        var index = new IndexHost($"shared-id-clock-{Guid.NewGuid()}");
        await using var host = index;
        ToolCallGate Gate(ICurrentUser who, TimeProvider time) => new(db, who,
            new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
            new ToolResourceGuard(db, who, index.Index, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
                NullLogger<ToolResourceGuard>.Instance),
            Kit.Audit(db, who), index.Index, NullLogger<ToolCallGate>.Instance,
            new CallApprovalService(db, who, Kit.Audit(db, who), time));
        var args = JsonSerializer.SerializeToElement(new { server = "srv", tool = "create_vm", arguments = new { } });
        var call = (await Gate(user, clock).ResolveChatCallAsync("mcp_call", args, default))!;
        var evaluated = await Gate(user, clock).EvaluateAsync(call, ToolCallSurface.Chat, default);
        var ticket = (await Gate(user, clock).AuthorizeOrRequestAsync(call, evaluated, [], Guid.NewGuid(), default)).Ticket!;
        var expires = (await db.CallApprovals.AsNoTracking().SingleAsync(a => a.ApprovalId == ticket.ApprovalId)).ExpiresAt;

        clock.StepPerRead = TimeSpan.Zero;
        clock.Now = new DateTimeOffset(DateTime.SpecifyKind(expires, DateTimeKind.Utc));
        var expired = await Assert.ThrowsAsync<ValidationException>(() =>
            new CallApprovalService(db, user, Kit.Audit(db, user), clock).DecideAsync(ticket.ApprovalId, true, null, default));
        var expiredRow = await db.CallApprovals.AsNoTracking().SingleAsync(a => a.ApprovalId == ticket.ApprovalId);
        Note($"decide at exact expiry code={expired.Code} status={expiredRow.Status} approver={expiredRow.ApproverUserId}");
        Assert.Equal(CallApprovalService.ExpiredCode, expired.Code);
        Assert.Equal(CallApprovalStatus.Expired, expiredRow.Status);
        Assert.Null(expiredRow.ApproverUserId);

        var ticket2 = (await Gate(user, clock).AuthorizeOrRequestAsync(call, evaluated, [], Guid.NewGuid(), default)).Ticket!;
        var expires2 = (await db.CallApprovals.AsNoTracking().SingleAsync(a => a.ApprovalId == ticket2.ApprovalId)).ExpiresAt;
        clock.Now = new DateTimeOffset(DateTime.SpecifyKind(expires2, DateTimeKind.Utc)).AddTicks(-1);
        var decided = await new CallApprovalService(db, user, Kit.Audit(db, user), clock).DecideAsync(ticket2.ApprovalId, true, null, default);
        Note($"decide one tick early status={decided.Status}");
        Assert.Equal(CallApprovalStatus.Approved, decided.Status);

        var binding = new ApprovalBinding(decided.RequesterUserId, decided.ConversationId, decided.RunId, decided.StepSeq,
            decided.ConnectionKind, decided.ConnectionId, decided.CredentialBindingId, decided.ToolName, decided.ToolSha256,
            decided.ArgsSha256, decided.Tier);
        clock.Now = new DateTimeOffset(DateTime.SpecifyKind(expires2, DateTimeKind.Utc));
        var atExact = await new CallApprovalService(db, user, Kit.Audit(db, user), clock).ConsumeAsync(ticket2.ApprovalId, binding, default);
        var afterExact = await db.CallApprovals.AsNoTracking().SingleAsync(a => a.ApprovalId == ticket2.ApprovalId);
        Note($"consume at exact expiry returned={atExact} consumedAt={afterExact.ConsumedAt}");
        Assert.False(atExact);
        Assert.Null(afterExact.ConsumedAt);

        var ticket3 = (await Gate(user, clock).AuthorizeOrRequestAsync(call, evaluated, [], decided.ConversationId, default)).Ticket!;
        await new CallApprovalService(db, user, Kit.Audit(db, user), clock).DecideAsync(ticket3.ApprovalId, true, null, default);
        var row3 = await db.CallApprovals.AsNoTracking().SingleAsync(a => a.ApprovalId == ticket3.ApprovalId);
        var binding3 = new ApprovalBinding(row3.RequesterUserId, row3.ConversationId, row3.RunId, row3.StepSeq, row3.ConnectionKind,
            row3.ConnectionId, row3.CredentialBindingId, row3.ToolName, row3.ToolSha256, row3.ArgsSha256, row3.Tier);
        clock.Now = new DateTimeOffset(DateTime.SpecifyKind(row3.ExpiresAt, DateTimeKind.Utc)).AddSeconds(-1);
        clock.StepPerRead = TimeSpan.FromSeconds(2);
        var late = await new CallApprovalService(db, user, Kit.Audit(db, user), clock).ConsumeAsync(ticket3.ApprovalId, binding3, default);
        var lateRow = await db.CallApprovals.AsNoTracking().SingleAsync(a => a.ApprovalId == ticket3.ApprovalId);
        Note($"consume across the second read returned={late} consumedAtSet={lateRow.ConsumedAt is not null}");
        Assert.False(late);
        Assert.Null(lateRow.ConsumedAt);

        var interceptor = new CancelOnConsumed();
        await using var cancelDb = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"shared-id-cancel-{Guid.NewGuid()}").AddInterceptors(interceptor).Options);
        var cancelServer = await Kit.McpServerAsync(cancelDb, owner.UserId, ConnectionVisibility.Shared);
        cancelDb.McpTools.Add(new McpTool { McpToolId = Guid.NewGuid(), McpServerId = cancelServer.McpServerId, Name = "create_vm", Enabled = true, IsActive = true });
        await cancelDb.SaveChangesAsync();
        await Kit.PinAsync(cancelDb, ConnectionKind.Mcp, cancelServer.McpServerId, ("create_vm", null, ToolRiskTier.Write));
        await new ToolGrantService(cancelDb, owner, Kit.Audit(cancelDb, owner)).SetGrantAsync(cancelServer.McpServerId, "create_vm", user.UserId, true, default);
        var steady = new SteppingClock { StepPerRead = TimeSpan.Zero };
        ToolCallGate CancelGate() => new(cancelDb, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
            new ToolResourceGuard(cancelDb, user, index.Index, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
                NullLogger<ToolResourceGuard>.Instance),
            Kit.Audit(cancelDb, user), index.Index, NullLogger<ToolCallGate>.Instance,
            new CallApprovalService(cancelDb, user, Kit.Audit(cancelDb, user), steady));
        var cancelConversation = Guid.NewGuid();
        var cancelCall = (await CancelGate().ResolveChatCallAsync("mcp_call", args, default))!;
        var cancelEvaluated = await CancelGate().EvaluateAsync(cancelCall, ToolCallSurface.Chat, default);
        var minted = (await CancelGate().AuthorizeOrRequestAsync(cancelCall, cancelEvaluated, [], cancelConversation, default)).Ticket!;
        await new CallApprovalService(cancelDb, user, Kit.Audit(cancelDb, user), steady).DecideAsync(minted.ApprovalId, true, null, default);
        var handler = new CountingHandler("mcp_call");
        var registry = new ToolRegistry(NullLogger<ToolRegistry>.Instance);
        registry.Register(handler);
        var services = new ServiceCollection().AddSingleton(handler.GetType(), handler).BuildServiceProvider();
        var dispatcher = new ToolDispatcher(registry, services, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
            new ToolResourceGuard(cancelDb, user, index.Index, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
                NullLogger<ToolResourceGuard>.Instance),
            new ToolAutonomyResolver(cancelDb, index.Index, NullLogger<ToolAutonomyResolver>.Instance),
            Kit.Audit(cancelDb, user), new SelfCorrectionEngine(new NoLearnings(), NullLogger<SelfCorrectionEngine>.Instance),
            NullLogger<ToolDispatcher>.Instance, new NoTrace(), CancelGate())
        { ConversationId = cancelConversation };
        dispatcher.OfferApprovals([minted.ApprovalId]);
        interceptor.Armed = true;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatcher.DispatchAsync("mcp_call", args, default));
        interceptor.Armed = false;
        var spent = await cancelDb.CallApprovals.AsNoTracking().SingleAsync(a => a.ApprovalId == minted.ApprovalId);
        Note($"cancelled consume calls={handler.Calls} consumedAtSet={spent.ConsumedAt is not null}");
        Assert.Equal(0, handler.Calls);
        Assert.NotNull(spent.ConsumedAt);
    }

    [Fact]
    public async Task Offered_ids_that_authorize_nothing_are_recorded_once()
    {
        await using var db = Kit.NewDb();
        var owner = Kit.NewUser();
        var server = await Kit.McpServerAsync(db, owner.UserId, ConnectionVisibility.Shared);
        foreach (var name in new[] { "create_vm", "wipe_disk" })
            db.McpTools.Add(new McpTool { McpToolId = Guid.NewGuid(), McpServerId = server.McpServerId, Name = name, Enabled = true, IsActive = true });
        await db.SaveChangesAsync();
        await Kit.PinAsync(db, ConnectionKind.Mcp, server.McpServerId,
            ("create_vm", null, ToolRiskTier.Write), ("wipe_disk", null, ToolRiskTier.Write));
        var user = Kit.NewUser();
        await new ToolGrantService(db, owner, Kit.Audit(db, owner)).SetGrantAsync(server.McpServerId, "create_vm", user.UserId, true, default);
        await new ToolGrantService(db, owner, Kit.Audit(db, owner)).SetGrantAsync(server.McpServerId, "wipe_disk", user.UserId, true, default);
        var index = new IndexHost($"shared-id-offer-{Guid.NewGuid()}");
        await using var host = index;
        ToolCallGate Gate() => new(db, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
            new ToolResourceGuard(db, user, index.Index, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
                NullLogger<ToolResourceGuard>.Instance),
            Kit.Audit(db, user), index.Index, NullLogger<ToolCallGate>.Instance,
            new CallApprovalService(db, user, Kit.Audit(db, user), TimeProvider.System));
        var create = JsonSerializer.SerializeToElement(new { server = "srv", tool = "create_vm", arguments = new { } });
        var wipe = JsonSerializer.SerializeToElement(new { server = "srv", tool = "wipe_disk", arguments = new { } });
        var conversation = Guid.NewGuid();
        var createCall = (await Gate().ResolveChatCallAsync("mcp_call", create, default))!;
        var ticket = (await Gate().AuthorizeOrRequestAsync(createCall, await Gate().EvaluateAsync(createCall, ToolCallSurface.Chat, default), [],
            conversation, default)).Ticket!;
        await new CallApprovalService(db, user, Kit.Audit(db, user), TimeProvider.System).DecideAsync(ticket.ApprovalId, true, null, default);
        var unknown = Guid.NewGuid();
        var wipeCall = (await Gate().ResolveChatCallAsync("mcp_call", wipe, default))!;
        var outcome = await Gate().AuthorizeOrRequestAsync(wipeCall, await Gate().EvaluateAsync(wipeCall, ToolCallSurface.Chat, default),
            [ticket.ApprovalId, unknown, ticket.ApprovalId], conversation, default);
        async Task<int> Records(Guid id) => await db.AuditEvents.AsNoTracking().CountAsync(e =>
            e.EntityType == HybridAuditEvents.Approval.EntityType && e.EntityId == id
            && (e.Action == HybridAuditEvents.Approval.Mismatch || e.Action == HybridAuditEvents.Approval.Expired));
        var cross = await Records(ticket.ApprovalId);
        var missing = await Records(unknown);
        Note($"offered cross={cross} unknown={missing} authorized={outcome.Authorized} ticket={outcome.Ticket is not null}");
        Assert.Equal(1, cross);
        Assert.Equal(1, missing);
        Assert.False(outcome.Authorized);
    }
}
