using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Data.DTos.Git;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Conversation;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.Permissions;
using nashira_backend.Services.Ai.Providers;
using nashira_backend.Services.Ai.RestExecutor;
using nashira_backend.Services.Ai.SelfCorrection;
using nashira_backend.Services.Ai.Tools;
using nashira_backend.Services.Ai.Tools.Handlers;
using nashira_backend.Services.Ai.Tools.Handlers.Git;
using nashira_backend.Services.Git;
using nashira_backend.Services.Identity;
using nashira_backend.Configuration;
using static nashira_backend.Tests.NocaPhase0;
using IntegrationEntity = nashira_backend.Data.Models.Integration;
using Kit = nashira_backend.Tests.Security.Integrations.EnforcementTestKit;
using Mapping = nashira_backend.Tests.RedirectRefusalMappingTests;

namespace nashira_backend.Tests;

// NOCA Phase 0, PR review round 1, third follow-up: a hub call's recorded preview is redacted before it is cut (M1),
// large ordinary file contents stay meaningful while oversize authentication material is withheld (S1), screening and
// the records count depth the same way (S2), unreadable outer arguments never end the turn (S3), and the Git
// confirmation test runs a production-shaped request (N1).
public partial class NocaPhase0PrReviewFixTests
{
    // ═══ M1 (B6). a hub call's preview is built from the redacted arguments, then cut ═══

    // Sorts before auth_config in the preview's canonical order and pushes the preview past its informational cut
    // (ArgsPreview.MaxInformationalChars), so the recorded preview is no longer a JSON document.
    private static readonly string HeadPad = new('h', 1_800);
    private static readonly string TailPad = new('t', 1_000);

    // The auth_config of an execute_operation body, as a JSON string or an object, its value slot holding a short
    // credential with no secret name and no credential shape ("header" type: no word the preview hides on its own).
    public static TheoryData<string, string> HubAuthConfigBodies() => new()
    {
        { "stringified", JsonSerializer.Serialize(new { auth_config = "{\"type\":\"header\",\"header\":\"X-K\",\"value\":\"" + ShortValue + "\"}" }) },
        { "object", JsonSerializer.Serialize(new { auth_config = new { type = "header", header = "X-K", value = ShortValue } }) },
        { "over-depth", JsonSerializer.Serialize(new { auth_config = AuthDoc(80).Replace("bearer", "header") }) },
        { "stringified, past the preview cut",
            JsonSerializer.Serialize(new { a_pad = HeadPad, auth_config = "{\"type\":\"header\",\"value\":\"" + ShortValue + "\"}", z_pad = TailPad }) },
        { "object, past the preview cut",
            JsonSerializer.Serialize(new { a_pad = HeadPad, auth_config = new { type = "header", value = ShortValue }, z_pad = TailPad }) },
        { "over-depth, past the preview cut",
            JsonSerializer.Serialize(new { a_pad = HeadPad, auth_config = AuthDoc(80).Replace("bearer", "header"), z_pad = TailPad }) },
    };

    private sealed class HubOpenGuard : IToolResourceGuard
    {
        public Task<string?> DenyReasonAsync(string toolName, JsonElement args, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class HubNoAutonomy : IToolAutonomyResolver
    {
        public Task<bool> IsReadOnlyCallAsync(string toolName, JsonElement args, CancellationToken ct) => Task.FromResult(false);
    }

    private sealed class HubNoLearnings : ILearningsStore
    {
        public Task<AgentLearning?> FindBestFixAsync(string toolName, string serviceType, string errorMessage, CancellationToken ct) =>
            Task.FromResult<AgentLearning?>(null);
        public Task RecordOutcomeAsync(Guid learningId, bool success, CancellationToken ct) => Task.CompletedTask;
        public Task RecordDiscoveredAsync(string errorPattern, string errorCategory, string serviceType,
            string toolName, string fixStrategy, string? fixParamsJson, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class HubRecordingExecutor : IRestOperationExecutor
    {
        public int Calls;
        public Task<RestExecutionResult> ExecuteAsync(string operationId, JsonElement pathParams, JsonElement queryParams, JsonElement body,
            CancellationToken ct, string? source = null)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new RestExecutionResult { StatusCode = 200, Body = JsonOf("""{"status":"up"}""") });
        }
    }

    private static ToolCallGate HubGate(Data.Db.AppDbContext db, ICurrentUser user, Mapping.OneOperationIndex index) =>
        new(db, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), new HubOpenGuard(),
            Kit.Audit(db, user), index, NullLogger<ToolCallGate>.Instance,
            new CallApprovalService(db, user, Kit.Audit(db, user), TimeProvider.System));

    // One chat turn calling execute_operation get_status, a GET on a shared hub API connection, with `body`: granted to
    // the caller (the call runs: its tool_start comes through the dispatcher's start callback) or not (the gate refuses
    // it). Returns the kit after the turn, for its persisted records.
    private static async Task<(RunnerTestKit Kit, HubRecordingExecutor Executor)> HubOperationTurnAsync(string body, bool granted)
    {
        var caller = new Kit.User(Guid.NewGuid());
        var index = new Mapping.OneOperationIndex();
        var executor = new HubRecordingExecutor();
        var arguments = "{\"operation_id\":\"get_status\",\"body\":" + body + "}";
        var kit = new RunnerTestKit(ToolCallThenAnswer("execute_operation", arguments), caller: caller,
            databaseName: $"hub-preview-{Guid.NewGuid()}", skillSpecs: index, integrations: new IntegrationsOptions { Hub = true },
            tools: (user, db) =>
            {
                var handler = new ExecuteOperationHandler(executor);
                var registry = new ToolRegistry(NullLogger<ToolRegistry>.Instance);
                registry.Register(handler);
                var services = new ServiceCollection().AddSingleton(handler.GetType(), handler).BuildServiceProvider();
                var dispatcher = new ToolDispatcher(registry, services, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
                    new HubOpenGuard(), new HubNoAutonomy(), Kit.Audit(db, user),
                    new SelfCorrectionEngine(new HubNoLearnings(), NullLogger<SelfCorrectionEngine>.Instance), NullLogger<ToolDispatcher>.Instance,
                    new NocaPhase0.CapturingTrace(), HubGate(db, user, index));
                return (registry, dispatcher);
            });
        var owner = Kit.NewUser();
        var integration = new IntegrationEntity
        {
            IntegrationId = Guid.NewGuid(), Name = "example-api", Slug = "example-api", Type = "generic", BaseUrl = "https://api.example.test",
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = owner.UserId, Visibility = ConnectionVisibility.Shared,
        };
        kit.Db.Integrations.Add(integration);
        kit.Db.AiApiSpecs.Add(new AiApiSpec
        {
            AiApiSpecId = Guid.NewGuid(), Api = "example-api", Content = "openapi: 3.0.0", OperationCount = 1,
            IntegrationId = integration.IntegrationId, AuthType = "none", IsActive = true,
        });
        await kit.Db.SaveChangesAsync();
        if (granted)
        {
            // A first evaluation pins the operation; the owner then grants it to the caller.
            var gate = HubGate(kit.Db, caller, index);
            await gate.EvaluateAsync((await gate.ResolveOperationAsync("get_status", null, JsonOf("{}"), default))!, ToolCallSurface.Chat, default);
            await new ToolGrantService(kit.Db, owner, Kit.Audit(kit.Db, owner))
                .SetGrantAsync(integration.IntegrationId, "operation:get_status", caller.UserId, true, default);
        }
        await kit.Runner.RunAsync(new AgentTurnRequest(null, "look", Approvals: ["execute_operation"]), kit.Sink, default);
        return (kit, executor);
    }

    // The persisted records of the hub call: the turn's ToolCallsJson (the redacted args_preview) and the conversation's
    // stored ToolRunRecord, plus the next model request — each present and naming the call, none carrying the value.
    private static async Task AssertHubRecordsWithoutTheValue(RunnerTestKit kit, string how)
    {
        var turn = await kit.StoredTurnAsync();
        Assert.Equal(1, turn.ToolCallCount);
        Assert.Contains("execute_operation", turn.ToolCallsJson);
        Assert.Contains("args_preview", turn.ToolCallsJson);
        AssertNoCanary(turn.ToolCallsJson, $"the persisted ToolCallsJson ({how})");

        var conversation = Assert.Single(await kit.Db.AIConversations.ToListAsync());
        var stored = JsonDocument.Parse(conversation.MessagesJson).RootElement.EnumerateArray()
            .Where(m => m.TryGetProperty("tools", out var t) && t.ValueKind == JsonValueKind.Array)
            .SelectMany(m => m.GetProperty("tools").EnumerateArray())
            .Single(t => t.GetProperty("name").GetString() == "execute_operation");
        Assert.Contains("args_preview", stored.GetProperty("args").GetString());
        AssertNoCanary(conversation.MessagesJson, $"the persisted conversation's ToolRunRecord ({how})");

        Assert.Equal(2, kit.Http.Calls);
        AssertNoCanary(kit.Http.Requests[1], $"the second model request ({how})");
        foreach (var (name, args) in kit.Sink.ToolStarts) AssertNoCanary(args, $"the tool_start of {name} ({how})");
        Assert.False(kit.Sink.Errored, how);
    }

    [Theory]
    [MemberData(nameof(HubAuthConfigBodies))]
    public async Task Chat_turn_a_refused_hub_operation_records_no_auth_config_value(string how, string body)
    {
        var (kit, executor) = await HubOperationTurnAsync(body, granted: false);
        await using (kit)
        {
            Assert.Equal(0, executor.Calls);
            Assert.Contains("not_granted", kit.Http.Requests[1]);
            Assert.Empty(kit.Sink.ToolStarts);
            await AssertHubRecordsWithoutTheValue(kit, how);
            // The preview past the cut really is cut: what the records hold of it is no longer a JSON document.
            if (how.Contains("past the preview cut", StringComparison.Ordinal))
                Assert.EndsWith("…", ArgsPreview.For(JsonOf("{\"operation_id\":\"get_status\",\"body\":" + body + "}")));
        }
    }

    // A granted call runs, and its tool_start is sent by the dispatcher once the gate allowed it. The gate refuses an
    // auth_config with material in it, so an allowed call carries none; it can carry a field the records redact by name
    // and the gate lets through (a body's "value"). The tool_start and the records show the same redacted preview.
    public static TheoryData<string, string> AllowedHubBodies() => new()
    {
        { "a value field", JsonSerializer.Serialize(new { name = "edge-1", value = ShortValue }) },
        { "a value field, past the preview cut", JsonSerializer.Serialize(new { a_pad = HeadPad, value = ShortValue, z_pad = TailPad }) },
    };

    [Theory]
    [MemberData(nameof(AllowedHubBodies))]
    public async Task Chat_turn_an_allowed_hub_operation_shows_and_records_its_preview_redacted(string how, string body)
    {
        var (kit, executor) = await HubOperationTurnAsync(body, granted: true);
        await using (kit)
        {
            Assert.Equal(1, executor.Calls);
            var start = Assert.Single(kit.Sink.ToolStarts);
            Assert.Equal("execute_operation", start.Name);
            Assert.Contains("args_preview", start.Args);
            Assert.Contains(ToolTelemetry.RedactedMarker, start.Args);
            await AssertHubRecordsWithoutTheValue(kit, how);
        }
    }

    // The gate refuses the same call with an auth_config carrying material even when granted: nothing runs, and its
    // records carry no value either.
    [Theory]
    [MemberData(nameof(HubAuthConfigBodies))]
    public async Task Chat_turn_a_granted_hub_operation_with_auth_config_material_is_refused_and_recorded_without_it(string how, string body)
    {
        var (kit, executor) = await HubOperationTurnAsync(body, granted: true);
        await using (kit)
        {
            Assert.Equal(0, executor.Calls);
            Assert.Contains(ToolCallRefusal.ScreenRefused, kit.Http.Requests[1]);
            Assert.Empty(kit.Sink.ToolStarts);
            await AssertHubRecordsWithoutTheValue(kit, how);
        }
    }

    // ═══ S1. large ordinary file contents are confirmed and replayed; oversize authentication material is withheld ═══

    private static string Grow(string unit, string head = "", string tail = "")
    {
        var sb = new StringBuilder(head);
        while (sb.Length + tail.Length <= ArgScreening.MaxEmbeddedJsonChars + 1_000) sb.Append(unit);
        return sb.Append(tail).ToString();
    }

    // An inventory file: a JSON document past the embedded-JSON inspection limit, nothing secret in it.
    private static readonly string LargeJsonFile = Grow(
        "    {\"name\": \"edge-1\", \"site\": \"dc-1\", \"port\": 22, \"tags\": [\"core\", \"[primary]\"]},\n",
        "{\n  \"devices\": [\n", "    {\"name\": \"edge-last\", \"port\": 22}\n  ]\n}\n");

    // A log that starts with "[" but is not JSON, and plain prose: both text.
    private static readonly string LargeBracketLog = Grow("[INFO] 2026-12-21 edge-1 interface Gi0/1 changed state to up\n");
    private static readonly string LargeProse = Grow("The edge routers were moved to the new rack and their links came up again. ");

    public static TheoryData<string> LargeOrdinaryContents() => new() { "json", "bracket log", "prose" };

    private static string LargeContent(string which) => which switch
    {
        "json" => LargeJsonFile,
        "bracket log" => LargeBracketLog,
        _ => LargeProse,
    };

    [Theory]
    [MemberData(nameof(LargeOrdinaryContents))]
    public void Large_ordinary_file_contents_are_shown_and_replayed_as_written(string which)
    {
        var content = LargeContent(which);
        Assert.True(content.Trim().Length > ArgScreening.MaxEmbeddedJsonChars);
        var args = JsonSerializer.SerializeToElement(new
        {
            repository_id = Guid.NewGuid().ToString(), path = "inventory.json", content, commit_message = "inventory",
        });

        Assert.Equal(content, ToolTelemetry.RedactedArguments(args).GetProperty("content").GetString());
        var replayed = AgentConversationRunner.ReplayedCall(new ToolCallResult { Id = "c1", Name = "git_write_file", Arguments = args });
        Assert.Equal(content, replayed.Arguments.GetProperty("content").GetString());
        // The bounded record keeps the start of it as written (inside its capped argument text), not the marker.
        var stored = ToolTelemetry.Serialize([new ToolTelemetryEntry("git_write_file", args, true, JsonOf("{}"), 1)]);
        Assert.DoesNotContain(ToolTelemetry.RedactedMarker, stored);
        var kept = JsonDocument.Parse(stored).RootElement[0].GetProperty("arguments").GetString()!;
        Assert.Contains(which switch
        {
            "json" => "devices",
            "bracket log" => "[INFO] 2026-12-21 edge-1 interface Gi0/1",
            _ => "The edge routers were moved to the new rack",
        }, kept);
    }

    // Oversize material is withheld whole from every surface: an auth container past the limit (in the body, or as an
    // argument of its own), an ordinary-named document past the limit holding an auth container or a secret-named
    // field, an escaped credential, or an auth container as JSON-in-a-string.
    public static TheoryData<string, string> OversizeMaterial() => new()
    {
        { "auth_config", Grow(" ", "{\"type\":\"header\",\"value\":\"" + ShortValue + "\",\"pad\":\"", "\"}") },
        { "secret_headers", Grow(" ", "{\"X-Thing\":\"" + ShortValue + "\",\"pad\":\"", "\"}") },
        { "content", Grow("{\"name\":\"edge-1\"},", "{\"devices\":[", "{\"auth_config\":{\"value\":\"" + ShortValue + "\"}}]}") },
        { "content", Grow("{\"name\":\"edge-1\"},", "{\"devices\":[", "{\"pass\\u0077ord\":\"" + ShortValue + "\"}]}") },
        { "content", Grow("{\"name\":\"edge-1\"},", "{\"devices\":[", "{\"note\":\"Bearer \\u0041" + Canary + "abcdef\"}]}") },
        { "content", Grow("{\"name\":\"edge-1\"},", "{\"devices\":[",
            "{\"spec\":\"{\\\"auth_config\\\":{\\\"value\\\":\\\"" + ShortValue + "\\\"}}\"}]}") },
    };

    [Theory]
    [MemberData(nameof(OversizeMaterial))]
    public void Oversize_authentication_material_is_withheld_everywhere(string field, string doc)
    {
        Assert.True(doc.Length > ArgScreening.MaxEmbeddedJsonChars);
        foreach (var (how, args) in new[]
                 {
                     ("as an argument", JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["operation_id"] = "x", [field] = doc })),
                     ("in an operation body", JsonSerializer.SerializeToElement(new { operation_id = "x", body = new Dictionary<string, string> { [field] = doc } })),
                 })
        {
            AssertWithheldEverywhere(args, $"{field} {how}");
            var shown = ToolTelemetry.RedactedArguments(args);
            if (shown.TryGetProperty("body", out var body)) shown = body;
            Assert.Equal(ToolTelemetry.RedactedMarker, shown.GetProperty(field).GetString());
        }
        // The screening refuses it in an operation body too.
        Assert.True(Refused(BodyWithString(field, doc)));
    }

    // ═══ S2. one depth rule: screening and the records count from the tool call's arguments ═══

    // execute_operation's own envelope: the body at depth 1, its "payload" string at 2, the embedded root at 3, the leaf
    // of `levels` nested objects at 3 + levels. At a leaf just inside the budget (63: 60 levels) both read it; at the
    // budget (64, where ArgumentText.PastDepth says a node is past it), the
    // screening refuses it and the records read the string as an opaque document — ordinary content still shown as
    // written, a secret-named field anywhere in it withheld with the whole string.
    [Theory]
    [InlineData(1)]
    [InlineData(60)]
    [InlineData(61)]
    [InlineData(62)]
    [InlineData(63)]
    [InlineData(70)]
    public void Ordinary_and_secret_bearing_payloads_at_the_combined_depth_boundary(int levels)
    {
        var withinBudget = levels <= 60;

        var ordinary = NestedObjects(levels, "\"edge-1\"");
        Assert.Equal(!withinBudget, Refused(BodyWithString("payload", ordinary)));
        var ordinaryArgs = JsonSerializer.SerializeToElement(new { operation_id = "x", body = new { payload = ordinary } });
        Assert.Equal(ordinary, ToolTelemetry.RedactedArguments(ordinaryArgs).GetProperty("body").GetProperty("payload").GetString());

        // A secret-named field beside the deep branch: always refused; redacted in place while the document is read,
        // withheld with the whole string past the budget.
        var secret = "{\"password\":\"" + ShortValue + "\",\"name\":\"edge-1\",\"x\":" + NestedObjects(levels - 1, "1") + "}";
        Assert.True(Refused(BodyWithString("payload", secret)));
        // (operation_id left out of these arguments, as below: the stored record's 120-character preview, escaped twice
        // once the arguments are long, then still reaches the redacted slot.)
        var secretArgs = JsonSerializer.SerializeToElement(new { body = new { payload = secret } });
        AssertWithheldEverywhere(secretArgs, $"payload with a password, {levels} levels");
        var shown = ToolTelemetry.RedactedArguments(secretArgs).GetProperty("body").GetProperty("payload").GetString()!;
        if (withinBudget)
            Assert.Contains("edge-1", shown);
        else
            Assert.Equal(ToolTelemetry.RedactedMarker, shown);
    }

    // An auth_config in the body with no material in it: the screening passes it while its leaf is just inside the
    // budget (59 levels below its x member, the leaf at 63) and refuses it one deeper; the records show it as written, then withhold it whole —
    // at the same level. With material in it, it is refused at every depth and its value never shown.
    [Theory]
    [InlineData(1)]
    [InlineData(59)]
    [InlineData(60)]
    [InlineData(61)]
    [InlineData(62)]
    [InlineData(80)]
    public void Auth_config_in_the_body_at_the_combined_depth_boundary(int levels)
    {
        var withinBudget = levels <= 59;

        var plain = "{\"type\":\"header\",\"header\":\"X-K\",\"x\":" + NestedObjects(levels, "1") + "}";
        Assert.Equal(!withinBudget, Refused(BodyWithString("auth_config", plain)));
        var plainArgs = JsonSerializer.SerializeToElement(new { operation_id = "x", body = new { auth_config = plain } });
        var shownPlain = ToolTelemetry.RedactedArguments(plainArgs).GetProperty("body").GetProperty("auth_config").GetString();
        Assert.Equal(withinBudget ? plain : ToolTelemetry.RedactedMarker, shownPlain);

        var material = "{\"value\":\"" + ShortValue + "\",\"type\":\"header\",\"header\":\"X-K\",\"x\":" + NestedObjects(levels, "1") + "}";
        Assert.True(Refused(BodyWithString("auth_config", material)));
        var materialArgs = JsonSerializer.SerializeToElement(new { body = new { auth_config = material } });
        AssertWithheldEverywhere(materialArgs, $"auth_config in the body, {levels} levels");
        var shown = ToolTelemetry.RedactedArguments(materialArgs).GetProperty("body").GetProperty("auth_config").GetString()!;
        if (withinBudget)
            Assert.Contains("X-K", shown);
        else
            Assert.Equal(ToolTelemetry.RedactedMarker, shown);
    }

    // The same accounting for a write-only field under the body: refused one level past where an ordinary value passes.
    [Fact]
    public void Write_only_screening_counts_depth_from_the_arguments_too()
    {
        var writeOnly = new HashSet<string>(StringComparer.Ordinal) { "value" };
        Assert.False(ArgScreening.WriteOnlyFieldsCarryValue(Empty, Empty, JsonOf(BodyWithString("payload", NestedObjects(60, "1"))), writeOnly));
        Assert.True(ArgScreening.WriteOnlyFieldsCarryValue(Empty, Empty, JsonOf(BodyWithString("payload", NestedObjects(61, "1"))), writeOnly));
    }

    // ═══ S3. arguments that cannot be read are withheld, never read, on every surface ═══

    // An escaped unpaired surrogate in an outer property name or string value: JSON the parser accepts and decoding
    // refuses. Built in the test (theory data would turn the escape into U+FFFD).
    private static IEnumerable<(string How, JsonElement Args)> UnreadableArguments()
    {
        yield return ("a property name", JsonOf("{\"path\":\"x\",\"\\ud800\":1}"));
        yield return ("a string value", JsonOf("{\"path\":\"a\\udc00\"}"));
        yield return ("a nested string value", JsonOf("{\"body\":{\"note\":[\"\\ud800 tail\"]},\"password\":\"" + ShortValue + "\"}"));
        yield return ("a nested property name", JsonOf("{\"body\":{\"\\udbff\":\"" + ShortValue + "\"}}"));
    }

    [Fact]
    public void Unreadable_outer_arguments_are_withheld_on_every_surface_without_throwing()
    {
        foreach (var (how, args) in UnreadableArguments())
        {
            Assert.False(ArgumentText.Readable(args), how);
            Assert.Equal(ToolTelemetry.WithheldArguments.GetRawText(), ToolTelemetry.RedactedArguments(args).GetRawText());
            foreach (var (where, text) in RecordedSurfaces(args, "git_write_file"))
            {
                AssertNoCanary(text, $"{where} ({how})");
                Assert.Contains(ToolTelemetry.RedactedMarker, text);
                Assert.Contains("unreadable_arguments", text);
            }
        }
    }

    // One round with two calls, the second with arguments that cannot be read: preparing the round's replay does not end
    // the turn; the first call runs, the second is refused by the dispatcher's own unreadable-arguments refusal, and
    // both are recorded and replayed (the second withheld).
    [Fact]
    public async Task Chat_turn_one_unreadable_call_among_several_does_not_end_the_round()
    {
        var readable = JsonSerializer.Serialize(new { path = "ok.txt", content = "fine" });
        const string unreadable = "{\"path\":\"bad.txt\",\"content\":\"a\\ud800\",\"\\udc00\":\"" + ShortValue + "\"}";
        var http = new ScriptedHttp(
            RunnerTestKit.Sse(
                JsonSerializer.Serialize(new
                {
                    choices = new[]
                    {
                        new
                        {
                            delta = new
                            {
                                tool_calls = new[]
                                {
                                    new { index = 0, id = "call_1", function = new { name = "git_write_file", arguments = readable } },
                                    new { index = 1, id = "call_2", function = new { name = "git_write_file", arguments = unreadable } },
                                },
                            },
                        },
                    },
                }),
                """{"choices":[{"delta":{},"finish_reason":"tool_calls"}]}""",
                "[DONE]"),
            RunnerTestKit.Sse("""{"choices":[{"delta":{"content":"Done."},"finish_reason":"stop"}]}""", "[DONE]"));

        var rig = new NocaPhase0RegressionTests.DispatchRig("git_write_file");
        await using var kit = new RunnerTestKit(http, tools: (_, _) => (rig.Registry, rig.Dispatcher));
        await kit.RunApprovedAsync("git_write_file");

        Assert.False(kit.Sink.Errored, kit.Sink.ErrorMessage);
        Assert.True(kit.Sink.Done);
        Assert.Equal(1, rig.Handler.Calls);
        Assert.Equal(2, kit.Http.Calls);
        var toModel = kit.Http.Requests[1];
        Assert.Contains(ToolDispatcher.UnreadableArgumentsMessage, toModel);
        Assert.Contains("ok.txt", toModel);
        Assert.Contains("unreadable_arguments", toModel);
        AssertNoCanary(toModel, "the second model request");

        Assert.Equal(2, kit.Sink.ToolStarts.Count);
        foreach (var (_, args) in kit.Sink.ToolStarts) AssertNoCanary(args, "a tool_start event");
        var turn = await kit.StoredTurnAsync();
        Assert.Equal(AgentTurn.StatusCompleted, turn.Status);
        Assert.Equal(2, turn.ToolCallCount);
        Assert.Contains("unreadable_arguments", turn.ToolCallsJson);
        AssertNoCanary(turn.ToolCallsJson, "the persisted ToolCallsJson");
        AssertNoCanary(Assert.Single(await kit.Db.AIConversations.ToListAsync()).MessagesJson, "the persisted ToolRunRecord");
    }

    // ═══ N1. the Git confirmation runs a production-shaped request, and the Git service receives the content ═══

    // An IGitService double that records each write and refuses every other call.
    public class RecordingGitService : DispatchProxy
    {
        public List<(Guid RepositoryId, GitWriteFileRequest Request)> Writes { get; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(IGitService.WriteFileAsync))
                throw new InvalidOperationException($"not used by this test: {targetMethod?.Name}");
            Writes.Add(((Guid)args![0]!, (GitWriteFileRequest)args[1]!));
            return Task.FromResult(new GitOpResult { Ok = true, Message = "committed", CommitSha = "abc1234", Branch = "main" });
        }
    }

    public static TheoryData<string> GitFixtures() => new() { "surrogate escapes", "large json" };

    // The confirmation shows the content as written and nothing is written; once approved, the production handler hands
    // the Git service exactly the fixture (repository, path, message and content), and the call is replayed with it.
    [Theory]
    [MemberData(nameof(GitFixtures))]
    public async Task Chat_turn_git_write_file_confirms_writes_and_replays_the_exact_content(string which)
    {
        var content = which == "large json" ? LargeJsonFile : SurrogateFixtureFile;
        var repositoryId = Guid.NewGuid();
        var args = JsonSerializer.Serialize(new
        {
            repository_id = repositoryId.ToString(), path = "fixtures/unicode.json", content, commit_message = "Add the fixture",
        });

        var pendingGit = DispatchProxy.Create<IGitService, RecordingGitService>();
        var pending = new NocaPhase0RegressionTests.DispatchRig(new GitWriteFileHandler(pendingGit));
        await using (var kit = new RunnerTestKit(ToolCallThenAnswer("git_write_file", args), tools: (_, _) => (pending.Registry, pending.Dispatcher)))
        {
            await kit.RunAsync();
            var confirmation = Assert.Single(kit.Sink.Confirmations);
            Assert.Equal(content, JsonOf(confirmation.Args).GetProperty("content").GetString());
            Assert.Empty(((RecordingGitService)(object)pendingGit).Writes);
        }

        var approvedGit = DispatchProxy.Create<IGitService, RecordingGitService>();
        var approved = new NocaPhase0RegressionTests.DispatchRig(new GitWriteFileHandler(approvedGit));
        await using (var kit = new RunnerTestKit(ToolCallThenAnswer("git_write_file", args), tools: (_, _) => (approved.Registry, approved.Dispatcher)))
        {
            await kit.RunApprovedAsync("git_write_file");
            var (writtenTo, request) = Assert.Single(((RecordingGitService)(object)approvedGit).Writes);
            Assert.Equal(repositoryId, writtenTo);
            Assert.Equal("fixtures/unicode.json", request.Path);
            Assert.Equal("Add the fixture", request.CommitMessage);
            Assert.Equal(content, request.Content);
            Assert.Contains("abc1234", Assert.Single(kit.Sink.ToolResultEvents).Result);

            Assert.Equal(2, kit.Http.Calls);
            var replayed = RequestArguments(JsonOf(kit.Http.Requests[1])).Single(a => a.TryGetProperty("content", out _));
            Assert.Equal(content, replayed.GetProperty("content").GetString());
            Assert.Equal(repositoryId.ToString(), replayed.GetProperty("repository_id").GetString());
        }
    }
}
