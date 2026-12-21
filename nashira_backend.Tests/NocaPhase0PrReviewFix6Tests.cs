using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Conversation;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.Loader;
using nashira_backend.Services.Ai.Tools.Handlers;
using nashira_backend.Services.Security;
using nashira_backend.Services.Ssh;
using static nashira_backend.Tests.NocaPhase0;
using Kit = nashira_backend.Tests.Security.Integrations.EnforcementTestKit;

namespace nashira_backend.Tests;

// NOCA Phase 0, PR review round 2, follow-up: the tolerant read of a syntax-broken document tells a finished read from
// one that could not finish, and reads quotes and comments as the parser does (M1); every walk refuses at the same
// depth, counted from the tool call's arguments (M2); an Ansible resolution reads the inventory's addresses once and
// confirms the device it picks (S1); a spec's auth_config is stored only as the executor can parse it (S2) and its
// references only in the documented order (S3); the SSH policy's separator split is quote-unaware on purpose (S4).
public partial class NocaPhase0PrReviewFixTests
{
    // ═══ M1. the tolerant read: finished, material, or inconclusive ═══

    private static ArgScreening.LooseRead Loose(string text) =>
        ArgScreening.ReadLoosely(text, 2, _ => false, (_, _) => false);

    [Theory]
    [InlineData("{! {\"name\":\"edge-1\"} \"left open", "Inconclusive")]
    [InlineData("{! \"x {\"name\":\"edge-1\"}", "Inconclusive")]
    [InlineData("{! /* left open {\"name\":\"edge-1\"}", "Inconclusive")]
    [InlineData("{! {\"name\":\"edge-1\"} /* closed */ [1 2]", "Clean")]
    [InlineData("{! // it's a \"draft\n{\"name\":\"edge-1\"}", "Clean")]
    [InlineData("{! /* a \"quote */ {\"name\":\"edge-1\"}", "Clean")]
    [InlineData("{! {\"name\":\"edge-1\"} // trailing comment, no line end", "Clean")]
    [InlineData("[INFO] 2026-12-21 edge-1 interface Gi0/1 changed state to up", "Clean")]
    [InlineData("{! {\"pa\\u0073sword\":\"x\"}", "Material")]
    [InlineData("{! {\"name\":\"bad \\ud800 escape\"}", "Material")]
    public void Loose_read_distinguishes_a_finished_read_from_an_inconclusive_one(string text, string expected) =>
        // The escaped name is material by SecretRedaction's own list, whatever names the caller passes.
        Assert.Equal(expected, Loose(text).ToString());

    // Past the size limit and syntax-broken, holding material the old read missed: a stray quote that leaves the last run
    // open (so the read cannot finish), and two stray quotes that pair every name as a value (so only a read of the
    // other pairing finds the authentication container). And an escaped secret name inside a block comment.
    public static TheoryData<string, string> IncompleteQuotedRunHeads() => new()
    {
        { "a stray quote left open", "{! \"x {\"auth_config\":{\"value\":\"" + ShortValue + "\"}}" },
        { "a run left open at the value", "{! {\"type\":\"header\",\"note\":\"" + ShortValue },
        { "a block comment left open", "{! /* draft {\"auth_config\":{\"value\":\"" + ShortValue + "\"}}" },
        { "two stray quotes", "{! \"x {\"auth_config\":{\"value\":\"" + ShortValue + "\"}}\"" },
        { "an escaped name in a comment", "{! /* \"pa\\u0073sword\":\"" + ShortValue + "\" */ {\"name\":\"edge-1\"}" },
    };

    [Theory]
    [MemberData(nameof(IncompleteQuotedRunHeads))]
    public void Incomplete_or_misaligned_quoted_runs_are_withheld_everywhere(string how, string head)
    {
        var doc = Oversize(head);
        Assert.Equal(ArgScreening.Embedded.PastLimits, ArgScreening.InspectEmbeddedJson(doc, 2, out _));
        Assert.NotEqual(ArgScreening.LooseRead.Clean, Loose(doc));
        Assert.True(Refused(BodyWithString("payload", doc)), how);
        foreach (var (tool, args) in new[]
                 {
                     ("execute_operation", JsonSerializer.SerializeToElement(new { body = new { payload = doc } })),
                     ("git_write_file", JsonSerializer.SerializeToElement(new { path = "inventory.json", content = doc })),
                 })
        {
            foreach (var (where, text) in RecordedSurfaces(args, tool))
            {
                AssertNoCanary(text, $"{where} ({tool}, {how})");
                Assert.Contains(ToolTelemetry.RedactedMarker, text);
            }
            Assert.True(ArgsPreview.TryForApproval(args, out var preview));
            AssertNoCanary(preview, $"the approval preview ({tool}, {how})");
        }
    }

    // Positive controls: a syntax-broken oversize document whose comment quotes an apostrophe and a lone double quote
    // (skipped as the parser skips it), and a large log that quotes ordinary words, are shown and replayed as written.
    public static TheoryData<string> OrdinaryLooseTexts() => new()
    {
        "commented",
        "quoting log",
    };

    [Theory]
    [MemberData(nameof(OrdinaryLooseTexts))]
    public void Ordinary_syntax_broken_text_with_comments_and_quotes_stays_text(string which)
    {
        var doc = which == "commented"
            ? Oversize("{! // it's a \"draft\n/* one \" here */ {\"name\":\"edge-1\",\"site\":\"dc-1\"}")
            : Grow("[INFO] 2026-12-21 user \"noc-admin\" ran \"show version\" on edge-1\n");
        Assert.Equal(ArgScreening.LooseRead.Clean, Loose(doc));
        var args = JsonSerializer.SerializeToElement(new { path = "notes.txt", content = doc });
        Assert.Equal(doc, ToolTelemetry.RedactedArguments(args).GetProperty("content").GetString());
        var replayed = AgentConversationRunner.ReplayedCall(new Services.Ai.Providers.ToolCallResult
        {
            Id = "c1", Name = "git_write_file", Arguments = args,
        });
        Assert.Equal(doc, replayed.Arguments.GetProperty("content").GetString());
    }

    // ═══ M2. one depth boundary for every walk, counted from the tool call's arguments ═══

    // A tool call's arguments { "payload": "<document>" }: the string at depth 1, the document's root at 2, the leaf of
    // `levels` nested objects at 2 + levels. A leaf at 63 (61 levels) is read by every walk; at 64 (62 levels) each
    // screening walk refuses it — including the generic screening of credential values and secret references, which
    // used to stop there silently and screen only what it had reached.
    [Theory]
    [InlineData(61, false)]
    [InlineData(62, true)]
    [InlineData(63, true)]
    [InlineData(70, true)]
    public void Generic_screening_refuses_at_the_shared_depth_boundary(int levels, bool refused)
    {
        var args = JsonSerializer.SerializeToElement(new { payload = NestedObjects(levels, "\"edge-1\"") });

        var verdict = ArgScreening.Check(args, null, ToolRiskTier.Read, "api.example.test");
        Assert.Equal(refused, verdict.Refuse);
        if (refused) Assert.Equal("past_limits", verdict.Category);
        Assert.Equal(refused, ArgScreening.SecretNamedFieldsCarryValue(args));
    }

    // Credential-shaped only once its escape is read, so the raw string does not show it.
    private const string EscapedKey = "\"AKIA\\u0049OSFODNN7EXAMPLE\"";

    // What sits past the boundary was never inspected: such a value there is refused for the depth, and just inside it
    // as what it is. Before, the walk stopped at the boundary and the call passed.
    [Theory]
    [InlineData(61, "credential_value")]
    [InlineData(62, "past_limits")]
    public void A_credential_at_the_depth_boundary_is_never_let_through(int levels, string category)
    {
        var args = JsonSerializer.SerializeToElement(new { payload = NestedObjects(levels, EscapedKey) });
        foreach (var tier in new[] { ToolRiskTier.Read, ToolRiskTier.Write })
        {
            var verdict = ArgScreening.Check(args, null, tier, "api.example.test");
            Assert.True(verdict.Refuse, $"{levels} levels, {tier}");
            Assert.Equal(category, verdict.Category);
        }
        // The operation route refuses it too (the body at depth 1, so one level fewer reaches the same leaf depth).
        Assert.True(Refused(BodyWithString("payload", NestedObjects(levels - 1, EscapedKey))));
    }

    // A spec tool's auth_config is a member of the tool call's arguments: its document's root at 2, the leaf below `x`
    // at 3 + levels. The spec walker, the secret-named walk and the generic screening all read 60 levels and all refuse
    // 61 (the spec walker used to start one level shallower and pass 61).
    [Theory]
    [InlineData(60, false)]
    [InlineData(61, true)]
    [InlineData(62, true)]
    public void Spec_auth_config_depth_is_counted_from_the_arguments_like_every_walk(int levels, bool refused)
    {
        var authConfig = "{\"type\":\"header\",\"header\":\"X-K\",\"x\":" + NestedObjects(levels, "1") + "}";
        var args = JsonSerializer.SerializeToElement(new { api = "noca-new", auth_config = authConfig });

        Assert.Equal(refused, ArgScreening.SpecAuthConfigCarriesMaterial(authConfig));
        Assert.Equal(refused, ArgScreening.SecretNamedFieldsCarryValue(args));
        Assert.Equal(refused, ArgScreening.Check(args, null, ToolRiskTier.Write, "api.example.test").Refuse);
        Assert.Equal(refused, CreateSpecHandler.ScreenAuthAndBaseUrl(args) is not null);
    }

    // ═══ S1. Ansible: addresses read once per resolution; the chosen device confirmed ═══

    // `between` runs once, when the first target's password is decrypted: after the first target is resolved, before
    // the second is looked up.
    private static async Task<(List<string> Devices, string? Failure)> ResolveTwoAddressesAsync(Action<DeviceRig> between)
    {
        using var rig = new DeviceRig();
        rig.AddDevice("edge-a", "198.51.100.31", DeviceRig.Pin);
        rig.AddDevice("edge-b", "198.51.100.32", DeviceRig.Pin);
        var done = false;
        rig.Protector.OnDecrypt = () =>
        {
            if (done) return;
            done = true;
            between(rig);
        };
        var handler = rig.Ansible();
        var input = JsonSerializer.SerializeToElement(new { hosts = new[] { "198.51.100.31", "198.51.100.32" } });

        var (targets, failure) = await handler.ResolveTargetsAsync(input, "draft", default);
        return (targets.Select(t => t.Device).ToList(), failure?.ErrorCode);
    }

    // The projection is read once for the resolution: a device added at the second address (in another spelling) after
    // the first target was resolved is not seen, so the second address still resolves to the one device it named
    // when the resolution started.
    [Fact]
    public async Task Ansible_address_projection_is_read_once_per_resolution()
    {
        var (devices, failure) = await ResolveTwoAddressesAsync(rig => rig.AddDevice("edge-c", "::ffff:198.51.100.32", DeviceRig.Pin));
        Assert.Null(failure);
        Assert.Equal(new[] { "edge-a", "edge-b" }, devices);
    }

    // The device chosen from the projection is read whole only if it is still active and still at that address:
    // deactivated or readdressed since, the reference is not found, and the stale row is never used.
    [Theory]
    [InlineData("deactivated")]
    [InlineData("readdressed")]
    public async Task Ansible_device_chosen_by_address_is_confirmed_when_read(string change)
    {
        var (devices, failure) = await ResolveTwoAddressesAsync(rig =>
        {
            using var db = rig.Db();
            var b = db.Devices.Single(d => d.DeviceName == "edge-b");
            if (change == "deactivated") b.IsActive = false;
            else b.IpAddress = "198.51.100.99";
            db.SaveChanges();
        });
        Assert.Equal("not_found", failure);
        Assert.DoesNotContain("edge-b", devices);
    }

    // ═══ S2. a spec's auth_config is stored only as the executor parses it ═══

    private const string RefAuth = "\"value\":\"${secret:secret:noca-canary:value}\"";

    public static TheoryData<string, string> LenientOnlyAuthConfigs() => new()
    {
        { "a trailing comma", "{\"header\":\"X-K\"," + RefAuth + ",}" },
        { "a line comment", "{\"header\":\"X-K\", // the key\n" + RefAuth + "}" },
        { "a leading block comment", "/* header auth */ {\"header\":\"X-K\"," + RefAuth + "}" },
        { "a trailing comma in a nested array", "{" + RefAuth + ",\"scopes\":[\"read\",]}" },
    };

    [Theory]
    [MemberData(nameof(LenientOnlyAuthConfigs))]
    public async Task Spec_tools_refuse_an_auth_config_the_executor_could_not_parse(string how, string authConfig)
    {
        Assert.ThrowsAny<JsonException>(() => JsonDocument.Parse(authConfig)); // the executor's own parse
        Assert.True(ArgScreening.SpecAuthConfigCarriesMaterial(authConfig), how);

        await using var db = Kit.NewDb();
        var admin = new HardeningTestUser("admin");
        db.AiApiSpecs.Add(new AiApiSpec
        {
            AiApiSpecId = Guid.NewGuid(), Api = "noca-spec", Content = MinimalSpec, OperationCount = 1, AuthType = "header",
            AuthConfig = "{\"header\":\"X-K\"}", IsActive = true,
        });
        await db.SaveChangesAsync();
        var recorder = new CountingRecorder();

        var create = await new CreateSpecHandler(db, admin, new NoSpecs(), new TemplateSecurityValidator(), recorder)
            .ExecuteAsync(JsonSerializer.SerializeToElement(new { api = "noca-new", content = MinimalSpec, auth_type = "header", auth_config = authConfig }), default);
        var update = await new UpdateSpecHandler(db, admin, new NoSpecs(), new TemplateSecurityValidator(), recorder)
            .ExecuteAsync(JsonSerializer.SerializeToElement(new { api = "noca-spec", auth_config = authConfig }), default);

        foreach (var (tool, result) in new[] { ("create_spec", create), ("update_spec", update) })
        {
            Assert.Equal(ToolCallRefusal.ScreenRefused, result.GetProperty("error_code").GetString());
            Assert.Contains("no comments or trailing commas", result.GetProperty("error").GetString());
        }
        Assert.Equal(0, recorder.Calls);
        db.ChangeTracker.Clear();
        var stored = Assert.Single(await db.AiApiSpecs.AsNoTracking().ToListAsync());
        Assert.Equal("{\"header\":\"X-K\"}", stored.AuthConfig);
    }

    // Positive control: what both tools store parses with the executor's defaults, to the same reference.
    [Fact]
    public async Task Spec_tools_store_an_auth_config_the_executor_parses()
    {
        var authConfig = "{\n  \"header\": \"X-K\",\n  " + RefAuth + "\n}";
        await using var db = Kit.NewDb();
        var admin = new HardeningTestUser("admin");

        var created = await new CreateSpecHandler(db, admin, new NoSpecs(), new TemplateSecurityValidator(), new CountingRecorder())
            .ExecuteAsync(JsonSerializer.SerializeToElement(new { api = "noca-new", content = MinimalSpec, auth_type = "header", auth_config = authConfig }), default);
        Assert.False(created.TryGetProperty("error", out _), created.GetRawText());
        var updated = await new UpdateSpecHandler(db, admin, new NoSpecs(), new TemplateSecurityValidator(), new CountingRecorder())
            .ExecuteAsync(JsonSerializer.SerializeToElement(new { api = "noca-new", auth_config = authConfig }), default);
        Assert.False(updated.TryGetProperty("error", out _), updated.GetRawText());

        var stored = (await db.AiApiSpecs.AsNoTracking().SingleAsync()).AuthConfig!;
        using var parsed = JsonDocument.Parse(stored);
        Assert.Equal("${secret:secret:noca-canary:value}", parsed.RootElement.GetProperty("value").GetString());
    }

    // ═══ S3. a material slot's references, validated in order ═══

    private const string Ref = "${secret:secret:noca-canary:value}";
    private const string Ref2 = "${secret:secret:noca-other:value}";

    [Theory]
    [InlineData(Ref + " " + ShortValue)]
    [InlineData(Ref + ShortValue)]
    [InlineData(Ref + " Bearer")]
    [InlineData(Ref + " Bearer " + Ref2)]
    [InlineData("Bearer Token " + Ref)]
    [InlineData("Bearer " + Ref + " Token")]
    [InlineData("Bearer")]
    [InlineData(Ref + ":" + Ref2)]
    public void A_scheme_word_only_stands_before_the_references(string value)
    {
        var authConfig = JsonSerializer.Serialize(new { header = "X-K", value });
        Assert.True(ArgScreening.SpecAuthConfigCarriesMaterial(authConfig), value);
        Assert.True(ArgScreening.SpecAuthConfigCarriesMaterial(JsonSerializer.Serialize(new { password = value })), value);
    }

    [Theory]
    [InlineData(Ref)]
    [InlineData("Bearer " + Ref)]
    [InlineData("  Token   " + Ref + "  ")]
    [InlineData("Bearer" + Ref)]
    [InlineData(Ref + " " + Ref2)]
    [InlineData("AWS4-HMAC-SHA256 " + Ref + Ref2)]
    [InlineData("")]
    public void References_after_at_most_one_scheme_word_are_kept(string value)
    {
        Assert.False(ArgScreening.SpecAuthConfigCarriesMaterial(JsonSerializer.Serialize(new { header = "X-K", value })), value);
        Assert.False(ArgScreening.SpecAuthConfigCarriesMaterial(JsonSerializer.Serialize(new { password = value })), value);
    }

    // Through the tools: a literal after the reference is refused and never stored.
    [Fact]
    public async Task Spec_tools_refuse_a_literal_after_a_reference()
    {
        var authConfig = JsonSerializer.Serialize(new { header = "X-K", value = Ref + " " + ShortValue });
        await using var db = Kit.NewDb();
        var admin = new HardeningTestUser("admin");
        var result = await new CreateSpecHandler(db, admin, new NoSpecs(), new TemplateSecurityValidator(), new CountingRecorder())
            .ExecuteAsync(JsonSerializer.SerializeToElement(new { api = "noca-new", content = MinimalSpec, auth_type = "header", auth_config = authConfig }), default);
        Assert.Equal(ToolCallRefusal.ScreenRefused, result.GetProperty("error_code").GetString());
        AssertNoCanary(result.GetRawText(), "the create_spec result");
        Assert.Empty(await db.AiApiSpecs.AsNoTracking().ToListAsync());
    }

    // ═══ S4. the separator split does not read quotes, on purpose ═══

    // A separator inside a quoted search pattern splits the command like any other: the result can only be more severe
    // than the quoted reading (a mutation, or destructive when a part reads as one), never less.
    [Theory]
    [InlineData("show logging | include \"a; b\"", SshCommandPolicy.Mutation)]
    [InlineData("show run | include \"x && y\"", SshCommandPolicy.Mutation)]
    [InlineData("show run | include 'p || q'", SshCommandPolicy.Mutation)]
    [InlineData("show logging | include \"link; reload\"", SshCommandPolicy.Destructive)]
    [InlineData("show logging | include \"x;delete flash:\"", SshCommandPolicy.Destructive)]
    [InlineData("show logging | include \"link down\"", SshCommandPolicy.Read)]
    [InlineData("show run | include hostname", SshCommandPolicy.Read)]
    public void Quoted_separators_split_conservatively(string command, string intent)
    {
        var policy = RealSshPolicy();
        Assert.Equal(intent, policy.Classify(command));
        Assert.Equal(intent != SshCommandPolicy.Destructive, policy.Evaluate([command]).Allowed);
    }
}
