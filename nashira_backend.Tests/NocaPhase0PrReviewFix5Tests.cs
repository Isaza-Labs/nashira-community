using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Conversation;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.Loader;
using nashira_backend.Services.Ai.Permissions;
using nashira_backend.Services.Ai.RestExecutor;
using nashira_backend.Services.Ai.Secrets;
using nashira_backend.Services.Ai.Specs;
using nashira_backend.Services.Ai.Tools;
using nashira_backend.Services.Ai.Tools.Handlers;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Security;
using nashira_backend.Services.Ssh;
using nashira_backend.Services.Worker.Handlers;
using static nashira_backend.Tests.NocaPhase0;
using IntegrationEntity = nashira_backend.Data.Models.Integration;
using Kit = nashira_backend.Tests.Security.Integrations.EnforcementTestKit;

namespace nashira_backend.Tests;

// NOCA Phase 0, PR review round 2: an approval card shows the arguments as the records redact them and a self-API
// write-only field is refused before an approval is minted (B1); a cut JSON body is masked in every escape spelling
// (B2); a syntax-broken oversize document and a JSON document after leading comments are read for material (B3); an
// Ansible address matches in any spelling (SF1); the SSH command policy reads control characters, inline separators and
// Cisco "do" (SF2); device_connect's policy and withheld-output failures are final (SF3); the spec tools screen
// auth_config and base_url (SF4); one depth predicate, credential header names and the trailing root dot (SF5); and the
// test gaps (SF6).
public partial class NocaPhase0PrReviewFixTests
{
    // ═══ R2-B1. the approval card is rendered from the redacted arguments ═══

    // Argument shapes that carry a credential no key word of the preview's own rule names: a self-API secret's "value",
    // an MCP tool's auth_config value slot (as an object and as a JSON string), a credential header, and a stringified
    // JSON object under an ordinary name.
    public static TheoryData<string, string> ApprovalCardMaterial() => new()
    {
        { "a self-API secret value", "{\"body\":{\"name\":\"edge-key\",\"value\":\"" + ShortValue + "\"}}" },
        { "an MCP auth_config value", "{\"name\":\"vm-1\",\"auth_config\":{\"type\":\"header\",\"header\":\"X-K\",\"value\":\"" + ShortValue + "\"}}" },
        { "a stringified auth_config", "{\"name\":\"vm-1\",\"auth_config\":\"{\\\"type\\\":\\\"header\\\",\\\"value\\\":\\\"" + ShortValue + "\\\"}\"}" },
        { "an X-Functions-Key header", "{\"name\":\"vm-1\",\"headers\":{\"X-Functions-Key\":\"" + ShortValue + "\"}}" },
        { "stringified JSON with a secret", "{\"name\":\"vm-1\",\"config\":\"{\\\"api_secret\\\":\\\"" + ShortValue + "\\\"}\"}" },
    };

    [Theory]
    [MemberData(nameof(ApprovalCardMaterial))]
    public void Approval_preview_never_shows_material_the_records_redact(string how, string args)
    {
        Assert.True(ArgsPreview.TryForApproval(JsonOf(args), out var preview), how);
        AssertNoCanary(preview, $"the approval preview ({how})");
        Assert.Contains(ArgsPreview.Redacted, preview);
        // Positive control: what is not material is still on the card.
        Assert.True(preview.Contains("vm-1", StringComparison.Ordinal) || preview.Contains("edge-key", StringComparison.Ordinal), preview);
    }

    private sealed class OneOperation(ApiOperation op) : IApiSpecIndex
    {
        public Task EnsureLoadedAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task ReloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public IReadOnlyList<ApiOperation> All() => [op];
        public IReadOnlyList<ApiOperation> Search(string keyword, string? api = null, string? method = null) => [op];
        public ApiOperation? GetByOperationId(string operationId) => operationId == op.OperationId ? op : null;
    }

    private const string SelfOrigin = "https://nashira.example.test";

    private static IConfiguration SelfConfig() => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["Ai:SelfBaseUrl"] = SelfOrigin }).Build();

    private static ToolCallGate ApprovalGate(Data.Db.AppDbContext db, ICurrentUser user, IApiSpecIndex index, bool configured = true) =>
        new(db, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), new HubOpenGuard(), Kit.Audit(db, user), index,
            NullLogger<ToolCallGate>.Instance, new CallApprovalService(db, user, Kit.Audit(db, user), TimeProvider.System),
            configured ? SelfConfig() : null);

    // A shared hub API connection at `baseUrl` with one write-tier operation (POST /api/secrets, the self-API's secret
    // store write), pinned and granted to the caller.
    private static async Task<(HubToolCall Call, ToolCallGate Gate)> HubSecretWriteAsync(
        Data.Db.AppDbContext db, Kit.User caller, string baseUrl, string body, bool configured = true)
    {
        var op = new ApiOperation { OperationId = "create_secret", Api = "noca-hub-api", Method = "POST", Path = "/api/secrets" };
        var index = new OneOperation(op);
        var owner = Kit.NewUser();
        var integration = new IntegrationEntity
        {
            IntegrationId = Guid.NewGuid(), Name = "noca-hub", Slug = "noca-hub", Type = "generic", BaseUrl = baseUrl,
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = owner.UserId, Visibility = ConnectionVisibility.Shared,
        };
        db.Integrations.Add(integration);
        db.AiApiSpecs.Add(new AiApiSpec
        {
            AiApiSpecId = Guid.NewGuid(), Api = op.Api, Content = "openapi: 3.0.0", OperationCount = 1,
            IntegrationId = integration.IntegrationId, AuthType = "none", IsActive = true,
        });
        await db.SaveChangesAsync();
        var gate = ApprovalGate(db, caller, index, configured);
        var call = (await gate.ResolveOperationAsync("create_secret", null, JsonOf("{\"body\":" + body + "}"), default))!;
        await gate.EvaluateAsync(call, ToolCallSurface.Chat, default); // pins the operation
        await new ToolGrantService(db, owner, Kit.Audit(db, owner))
            .SetGrantAsync(integration.IntegrationId, "operation:create_secret", caller.UserId, true, default);
        var admin = Kit.NewUser("admin");
        await new ToolGrantService(db, admin, Kit.Audit(db, admin))
            .SetTierAsync(integration.IntegrationId, "operation:create_secret", ToolRiskTier.Write, default);
        return (call, ApprovalGate(db, caller, index, configured));
    }

    private static async Task<string> SseCardAsync(ApprovalTicket ticket)
    {
        using var stream = new MemoryStream();
        await new SseAgentEventSink(stream).ApprovalRequiredAsync("execute_operation", ticket, default);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    // The self-API's secret store write through a hub connection that reaches this backend (its base URL is the self
    // origin, with the /api segment, with a trailing root dot, or the gate has no self origin to compare with): the gate
    // refuses the write-only "value" before an approval can be minted, so nothing is persisted or streamed.
    [Theory]
    [InlineData(SelfOrigin, true)]
    [InlineData(SelfOrigin + "/api", true)]
    [InlineData("https://nashira.example.test./api", true)]
    [InlineData("https://api.example.test", false)]
    public async Task Hub_self_api_write_only_value_is_refused_before_an_approval_is_minted(string baseUrl, bool configured)
    {
        await using var db = Kit.NewDb();
        var caller = Kit.NewUser();
        var (call, gate) = await HubSecretWriteAsync(db, caller, baseUrl,
            "{\"name\":\"edge-key\",\"value\":\"" + ShortValue + "\"}", configured);

        var evaluated = await gate.EvaluateAsync(call, ToolCallSurface.Chat, default);

        Assert.Equal(ToolCallRefusal.ScreenRefused, evaluated.RefusalCode);
        Assert.False(evaluated.ApprovalPossible);
        Assert.Empty(await db.CallApprovals.AsNoTracking().ToListAsync());
        var outcome = await gate.AuthorizeOrRequestAsync(call, evaluated, [], Guid.NewGuid(), default);
        Assert.Null(outcome.Ticket);
        Assert.Empty(await db.CallApprovals.AsNoTracking().ToListAsync());
        foreach (var row in await db.AuditEvents.AsNoTracking().ToListAsync())
            AssertNoCanary(JsonSerializer.Serialize(row), "an audit row");
    }

    // The same operation on a connection whose base URL names another origin is not a self-call: no write-only rule, so
    // the approval is minted — and its persisted preview and SSE card carry the value redacted. A null value (keep the
    // stored one) is approvable on the self-API too (positive control). Each approval runs the exact call it was minted
    // for: its binding is the canonical arguments' hash, not the preview.
    [Theory]
    [InlineData("https://api.example.test", "{\"name\":\"edge-key\",\"value\":\"" + ShortValue + "\"}", true)]
    [InlineData(SelfOrigin, "{\"name\":\"edge-key\",\"value\":null}", false)]
    public async Task Hub_write_approval_card_and_row_carry_no_secret_and_bind_the_canonical_arguments(string baseUrl, string body, bool hasSecret)
    {
        await using var db = Kit.NewDb();
        var caller = Kit.NewUser();
        var (call, gate) = await HubSecretWriteAsync(db, caller, baseUrl, body);
        var conversation = Guid.NewGuid();

        var evaluated = await gate.EvaluateAsync(call, ToolCallSurface.Chat, default);
        Assert.True(evaluated.ApprovalPossible, evaluated.RefusalCode);
        var ticket = (await gate.AuthorizeOrRequestAsync(call, evaluated, [], conversation, default)).Ticket!;

        var row = await db.CallApprovals.AsNoTracking().SingleAsync();
        var card = await SseCardAsync(ticket);
        foreach (var (where, text) in new[] { ("the ticket", ticket.RedactedArgsPreview), ("the persisted row", row.RedactedArgsPreview), ("the SSE card", card) })
        {
            AssertNoCanary(text, where);
            Assert.Contains("edge-key", text);
            if (hasSecret) Assert.Contains(ArgsPreview.Redacted, text);
        }
        Assert.Contains("confirmation_required", card);
        Assert.Equal(CanonicalJson.Sha256Hex(CanonicalJson.Canonicalize(call.Args)), row.ArgsSha256);
        Assert.Equal(evaluated.ArgsSha256, row.ArgsSha256);

        await new CallApprovalService(db, caller, Kit.Audit(db, caller), TimeProvider.System).DecideAsync(ticket.ApprovalId, true, null, default);
        var again = await gate.EvaluateAsync(call, ToolCallSurface.Chat, default);
        Assert.True((await gate.AuthorizeOrRequestAsync(call, again, [ticket.ApprovalId], conversation, default)).Authorized);
    }

    // A hub MCP write tool: the gate passes material it has no rule for (an auth_config value slot, a credential header,
    // a stringified document), and the approval is minted; its persisted preview and SSE card never show it.
    [Theory]
    [MemberData(nameof(ApprovalCardMaterial))]
    public async Task Hub_mcp_write_approval_card_and_row_carry_no_secret(string how, string args)
    {
        await using var db = Kit.NewDb();
        var caller = Kit.NewUser();
        var server = await Kit.McpServerAsync(db, Guid.NewGuid());
        db.McpTools.Add(new McpTool { McpToolId = Guid.NewGuid(), McpServerId = server.McpServerId, Name = "create_vm", Enabled = true, IsActive = true });
        await db.SaveChangesAsync();
        await Kit.PinAsync(db, ConnectionKind.Mcp, server.McpServerId, ("create_vm", null, ToolRiskTier.Write));
        var admin = Kit.NewUser("admin");
        await new ToolGrantService(db, admin, Kit.Audit(db, admin)).SetGrantAsync(server.McpServerId, "create_vm", null, true, default);
        var gate = ApprovalGate(db, caller, new OneOperation(new ApiOperation { OperationId = "unused", Api = "x", Method = "GET", Path = "/" }));
        var call = await gate.ResolveMcpAsync(server, "create_vm", JsonOf(args), default);

        var evaluated = await gate.EvaluateAsync(call!, ToolCallSurface.Chat, default);
        Assert.True(evaluated.ApprovalPossible, $"{how}: {evaluated.RefusalCode}");
        var ticket = (await gate.AuthorizeOrRequestAsync(call!, evaluated, [], Guid.NewGuid(), default)).Ticket!;

        var row = await db.CallApprovals.AsNoTracking().SingleAsync();
        foreach (var (where, text) in new[] { ("the ticket", ticket.RedactedArgsPreview), ("the persisted row", row.RedactedArgsPreview), ("the SSE card", await SseCardAsync(ticket)) })
        {
            AssertNoCanary(text, $"{where} ({how})");
            Assert.Contains(ArgsPreview.Redacted, text);
        }
        Assert.Equal(CanonicalJson.Sha256Hex(CanonicalJson.Canonicalize(call!.Args)), row.ArgsSha256);
    }

    // ═══ R2-B2. a cut JSON body is masked whichever escapes spell the echo ═══

    private const string EscapedSecret = "violet&harbor+lantern<quietly>";

    // The secret as a JSON writer with lower-case \u escapes writes it (Python's json, Go's encoding/json).
    private const string LowerEscaped = "violet\\u0026harbor\\u002blantern\\u003cquietly\\u003e";

    [Fact]
    public void Encoded_forms_include_lower_case_unicode_escapes()
    {
        var forms = SecretRedactor.EncodedForms(EscapedSecret).ToList();
        Assert.Contains(LowerEscaped, forms);
        Assert.Contains("violet\\u0026harbor\\u002Blantern\\u003Cquietly\\u003E", forms);
        // An escaped backslash before "u" is a backslash and a letter, not an escape: left alone.
        Assert.Equal("a\\\\u00AB", SecretRedactor.LowerUnicodeEscapes("a\\\\u00AB"));
        Assert.Equal("a\\u00ab", SecretRedactor.LowerUnicodeEscapes("a\\u00AB"));
    }

    [Fact]
    public void Truncated_text_writes_a_closed_escaped_string_and_name_back_decoded()
    {
        var cut = "{\"" + LowerEscaped + "\":1,\"note\":\"" + LowerEscaped + "\",\"tail\":\"open";
        var safe = TruncatedText.SafePrefix(cut);
        Assert.NotNull(safe);
        Assert.DoesNotContain("\\u0026", safe);
        Assert.Contains(EscapedSecret, safe);
        // Without escapes, a closed string is kept as written (positive control).
        Assert.StartsWith("{\"plain\":\"text\"", TruncatedText.SafePrefix("{\"plain\":\"text\",\"x\":\"op")!);
    }

    // A truncated JSON response whose echo of the request's secret is spelled with lower-case \u escapes, as a value
    // and as a name: the body that comes back is masked.
    [Theory]
    [InlineData("value")]
    [InlineData("name")]
    public async Task Rest_a_truncated_json_echo_in_lower_case_unicode_escapes_is_masked(string where)
    {
        using var rig = HeaderSecretRig(EscapedSecret);
        var head = where == "value"
            ? "{\"note\":\"you sent " + LowerEscaped + " then \",\"pad\":\""
            : "{\"" + LowerEscaped + "\":\"seen\",\"pad\":\"";
        var pad = string.Concat(Enumerable.Repeat("lorem ", ResultScreening.MaxResultChars / 6 + 10));
        rig.Http.Reply = _ => head + pad + "\"}";

        var result = await rig.Executor().ExecuteAsync("noca_get", Empty, Empty, default, default);

        Assert.True(result.Success, result.Error);
        Assert.True(result.Truncated);
        var raw = result.Body.GetProperty("raw").GetString()!;
        Assert.Contains("lorem lorem", raw);
        foreach (var part in new[] { "violet", "harbor", "lantern", "quietly" })
            Assert.False(raw.Contains(part, StringComparison.Ordinal), $"'{part}' survived ({where}): {raw[..Math.Min(raw.Length, 200)]}");
    }

    // ═══ R2-B3. syntax-broken oversize documents and leading comments ═══

    private static string Oversize(string head) =>
        head + new string(' ', ArgScreening.MaxEmbeddedJsonChars) + "}";

    // Past the size limit, with a syntax error before the material (so a strict read stops before reaching it): an
    // escaped secret name, an auth_config's value slot, a secret name further on.
    public static TheoryData<string> BrokenOversizeHeads() => new()
    {
        "{! {\"pa\\u0073sword\":\"" + ShortValue + "\"}",
        "{! {\"auth_config\":{\"value\":\"" + ShortValue + "\"}}",
        "[1 2, {\"api_secret\":\"" + ShortValue + "\"}]",
        "{\"name\":\"edge-1\",, \"pass\\u0077ord\" : \"" + ShortValue + "\"",
    };

    [Theory]
    [MemberData(nameof(BrokenOversizeHeads))]
    public void Syntax_broken_oversize_material_is_withheld_everywhere(string head)
    {
        var doc = Oversize(head);
        Assert.Equal(ArgScreening.Embedded.PastLimits, ArgScreening.InspectEmbeddedJson(doc, 2, out _));
        Assert.True(Refused(BodyWithString("payload", doc)));
        foreach (var (tool, args) in new[]
                 {
                     ("execute_operation", JsonSerializer.SerializeToElement(new { body = new { payload = doc } })),
                     ("git_write_file", JsonSerializer.SerializeToElement(new { path = "inventory.json", content = doc })),
                 })
        {
            foreach (var (where, text) in RecordedSurfaces(args, tool))
            {
                AssertNoCanary(text, $"{where} ({tool})");
                Assert.Contains(ToolTelemetry.RedactedMarker, text);
            }
            Assert.True(ArgsPreview.TryForApproval(args, out var preview));
            AssertNoCanary(preview, $"the approval preview ({tool})");
        }
    }

    // Positive control: a syntax-broken oversize text that quotes nothing secret is still shown as written.
    [Fact]
    public void Syntax_broken_oversize_text_without_material_stays_text()
    {
        var doc = Oversize("{! {\"name\":\"edge-1\",\"site\":\"dc-1\"}");
        var args = JsonSerializer.SerializeToElement(new { path = "notes.txt", content = doc });
        Assert.Equal(doc, ToolTelemetry.RedactedArguments(args).GetProperty("content").GetString());
    }

    // A JSON document after leading // or /* */ comments (the parser skips them): read as the document it is.
    public static TheoryData<string, string> CommentedDocuments() => new()
    {
        { "payload", "// exported\n{\"pa\\u0073sword\":\"" + ShortValue + "\",\"name\":\"edge-1\"}" },
        { "payload", "/* exported */ {\"api_secret\":\"" + ShortValue + "\",\"name\":\"edge-1\"}" },
        { "payload", "  /* a */ // b\n [ {\"pass\\u0077ord\":\"" + ShortValue + "\",\"name\":\"edge-1\"} ]" },
        { "auth_config", "// header auth\n{\"type\":\"header\",\"value\":\"" + ShortValue + "\",\"name\":\"edge-1\"}" },
    };

    [Theory]
    [MemberData(nameof(CommentedDocuments))]
    public void Leading_comment_json_is_screened_and_redacted_as_json(string field, string doc)
    {
        Assert.Equal(ArgScreening.Embedded.Parsed, ArgScreening.InspectEmbeddedJson(doc, 2, out _));
        Assert.True(Refused(BodyWithString(field, doc)));
        foreach (var (tool, args) in new[]
                 {
                     ("execute_operation", JsonSerializer.SerializeToElement(new { body = new Dictionary<string, string> { [field] = doc } })),
                     ("git_write_file", JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["path"] = "x.jsonc", [field] = doc })),
                 })
        {
            foreach (var (where, text) in RecordedSurfaces(args, tool))
            {
                AssertNoCanary(text, $"{where} ({tool}, {field})");
                Assert.Contains(ToolTelemetry.RedactedMarker, text);
            }
            Assert.True(ArgsPreview.TryForApproval(args, out var preview));
            AssertNoCanary(preview, $"the approval preview ({tool}, {field})");
        }
    }

    [Theory]
    [InlineData("// only a comment", false)]
    [InlineData("/* never closed {\"a\":1}", false)]
    [InlineData("/ {\"a\":1}", false)]
    [InlineData("// note\n{\"a\":1}", true)]
    [InlineData("/**/[1]", true)]
    [InlineData("\r\n /* x */\t// y\r{}", true)]
    public void Json_shape_reads_past_leading_comments(string text, bool shaped) =>
        Assert.Equal(shaped, ArgScreening.JsonShaped(text));

    // ═══ R2-SF1. Ansible: an address matches an inventory device in any spelling ═══

    private static async Task CoverV6Async(DeviceRig rig)
    {
        await using var db = rig.Db();
        (await db.Credentials.SingleAsync(c => c.CredentialId == rig.ScopedCredentialId)).AllowedHosts = Scope + ",2001:db8::/32";
        await db.SaveChangesAsync();
    }

    [Theory]
    [InlineData("host", "::ffff:" + InScopeIp, "edge-1")]
    [InlineData("host", "2001:0db8:0:0::1", "edge-v6")]
    [InlineData("device", "2001:DB8::1", "edge-v6")]
    [InlineData("hosts", "[2001:db8::1]", "edge-v6")]
    public async Task Ansible_an_address_in_another_spelling_finds_its_device(string key, string reference, string device)
    {
        var key6 = NewHostKey();
        using var rig = new DeviceRig();
        rig.AddDevice("edge-v6", "2001:db8::1", key6.Fingerprint);
        await CoverV6Async(rig);
        var input = key == "hosts"
            ? JsonSerializer.SerializeToElement(new Dictionary<string, string[]> { [key] = [reference] })
            : JsonSerializer.SerializeToElement(new Dictionary<string, string> { [key] = reference });

        var (targets, failure) = await rig.Ansible().ResolveTargetsAsync(input, "draft", default);

        Assert.Null(failure);
        Assert.Equal(device, Assert.Single(targets).Device);
    }

    [Theory]
    [InlineData("host", "2001:db8::5")]
    [InlineData("device", "2001:0db8::5")]
    [InlineData("hosts", "::ffff:198.51.100.77")]
    public async Task Ansible_an_address_two_devices_share_in_different_spellings_is_refused(string key, string reference)
    {
        using var rig = new DeviceRig();
        if (reference.Contains("198.51.100.77", StringComparison.Ordinal))
        {
            rig.AddDevice("edge-a", "198.51.100.77", DeviceRig.Pin);
            rig.AddDevice("edge-b", "::ffff:198.51.100.77", DeviceRig.Pin);
        }
        else
        {
            rig.AddDevice("edge-a", "2001:db8::5", DeviceRig.Pin);
            rig.AddDevice("edge-b", "2001:0db8:0000::5", DeviceRig.Pin);
        }
        await CoverV6Async(rig);
        var before = rig.Protector.Decrypts;
        var input = key == "hosts"
            ? JsonSerializer.SerializeToElement(new Dictionary<string, string[]> { [key] = [reference] })
            : JsonSerializer.SerializeToElement(new Dictionary<string, string> { [key] = reference });

        var (_, failure) = await rig.Ansible().ResolveTargetsAsync(input, "draft", default);

        Assert.NotNull(failure);
        Assert.Equal(AnsiblePlaybookSnippetHandler.DuplicateTargetAddressCode, failure!.ErrorCode);
        Assert.Equal(before, rig.Protector.Decrypts);
    }

    // ═══ R2-SF2. control characters, inline separators and Cisco "do" ═══

    // Built in a Fact: control characters are written numerically (theory data and typed escapes are not reliable).
    private static IEnumerable<(string How, string Command)> PolicyBypasses()
    {
        yield return ("Cisco do", "do delete flash:vlan.dat");
        yield return ("Cisco do, repeated", "  do do erase flash:");
        yield return ("a semicolon", "show version; delete /force flash:vlan.dat");
        yield return ("&&", "show version && delete flash:vlan.dat");
        yield return ("||", "show version || format flash:");
        yield return ("do after a separator", "show clock;do delete flash:vlan.dat");
        foreach (var c in new[] { 0x00, 0x03, 0x08, 0x15, 0x1a, 0x1b, 0x7f, 0x9b })
            yield return ($"U+{c:X4}", "show version" + (char)c + "delete /force flash:vlan.dat");
        yield return ("a control character alone", "show version" + (char)0x15);
    }

    [Fact]
    public void Ssh_policy_classifies_control_characters_separators_and_do_as_destructive()
    {
        var policy = RealSshPolicy();
        foreach (var (how, command) in PolicyBypasses())
        {
            Assert.True(policy.Classify(command) == SshCommandPolicy.Destructive, how);
            Assert.False(policy.Evaluate([command]).Allowed, how);
        }
        // Positive controls: ordinary commands keep their intent (a tab, a trailing separator, "do show").
        Assert.Equal(SshCommandPolicy.Read, policy.Classify("show version"));
        Assert.Equal(SshCommandPolicy.Read, policy.Classify("show run" + (char)0x09 + "| include hostname"));
        Assert.Equal(SshCommandPolicy.Read, policy.Classify("show version;"));
        Assert.Equal(SshCommandPolicy.Read, policy.Classify("do show ip interface brief"));
        Assert.Equal(SshCommandPolicy.Mutation, policy.Classify("configure terminal"));
        Assert.Equal(SshCommandPolicy.Mutation, policy.Classify("show version; configure terminal"));
    }

    [Fact]
    public async Task Ssh_step_and_device_connect_refuse_control_characters_separators_and_do()
    {
        foreach (var (how, command) in PolicyBypasses())
        {
            using var rig = new DeviceRig();
            var (handler, sshRunner) = rig.Ssh();
            var step = await handler.ExecuteAsync(
                Step("ssh", JsonSerializer.Serialize(new { device = "edge-1", commands = new[] { command } })), default);
            Assert.False(step.Success, how);
            Assert.Equal(SshSnippetHandler.PolicyBlockedCode, step.ErrorCode);
            Assert.Equal(0, sshRunner.Calls);

            var (tool, connectRunner) = rig.DeviceConnect();
            var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { device = "edge-1", commands = new[] { command } }), default);
            Assert.Equal(SshSnippetHandler.PolicyBlockedCode, result.GetProperty("error_code").GetString());
            Assert.Equal(0, connectRunner.Calls);
            Assert.Equal(0, rig.Protector.Decrypts);
        }
    }

    // ═══ R2-SF3. device_connect's policy and withheld-output failures are final ═══

    [Fact]
    public void Policy_blocked_and_output_withheld_are_final_codes()
    {
        Assert.True(ToolFailure.IsFinalCode(SshSnippetHandler.PolicyBlockedCode));
        Assert.True(ToolFailure.IsFinalCode(SshSnippetHandler.OutputWithheldCode));
    }

    [Fact]
    public async Task Device_connect_policy_blocked_is_final_and_never_corrected()
    {
        using var rig = new DeviceRig();
        var (tool, runner) = rig.DeviceConnect();
        var learnings = new CountingLearnings();
        var d = new NocaPhase0RegressionTests.DispatchRig(tool, learnings: learnings);

        var output = await d.Dispatcher.DispatchAsync("device_connect", JsonOf("""{"device":"edge-1","commands":["delete flash:vlan.dat"]}"""), default);

        Assert.False(output.Success);
        Assert.Equal(SshSnippetHandler.PolicyBlockedCode, output.Result.GetProperty("error_code").GetString());
        Assert.Equal(0, learnings.Finds);
        Assert.Equal(0, runner.Calls);
    }

    // A password equal to one of the envelope's own long property names: the masking cannot reach a name it does not
    // own, so the output is withheld. The commands ran once; the failure is final, so they are not run again.
    [Fact]
    public async Task Device_connect_withheld_output_is_final_and_never_rerun()
    {
        using var rig = new DeviceRig(scopedPassword: "host_key_fingerprint");
        var (tool, runner) = rig.DeviceConnect();
        var learnings = new CountingLearnings();
        var d = new NocaPhase0RegressionTests.DispatchRig(tool, learnings: learnings);

        var output = await d.Dispatcher.DispatchAsync("device_connect", JsonOf("""{"device":"edge-1","commands":["show version"]}"""), default);

        Assert.False(output.Success);
        Assert.Equal(SshSnippetHandler.OutputWithheldCode, output.Result.GetProperty("error_code").GetString());
        Assert.Equal(SshSnippetHandler.OutputWithheldCode, output.Result.GetProperty("error_kind").GetString());
        Assert.Equal(0, learnings.Finds);
        Assert.Equal(1, runner.Calls);
    }

    // ═══ R2-SF4. create_spec / update_spec screen auth_config and base_url ═══

    private sealed class CountingRecorder : IValidationRecorder
    {
        public int Calls;
        public Task RecordAsync(string kind, string targetName, TemplateValidationResult result, CancellationToken ct)
        {
            Calls++;
            return Task.CompletedTask;
        }
    }

    private sealed class NoSpecs : IApiSpecIndex
    {
        public Task EnsureLoadedAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task ReloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public IReadOnlyList<ApiOperation> All() => [];
        public IReadOnlyList<ApiOperation> Search(string keyword, string? api = null, string? method = null) => [];
        public ApiOperation? GetByOperationId(string operationId) => null;
    }

    private const string MinimalSpec = "openapi: 3.0.0\ninfo:\n  title: t\n  version: \"1\"\npaths:\n  /status:\n    get:\n      operationId: get_status\n      summary: status\n";

    public static TheoryData<string, string?, string?> RefusedSpecFields() => new()
    {
        { "a literal value slot", "{\"value\":\"" + ShortValue + "\"}", null },
        { "a literal value slot after a scheme", "{\"header\":\"X-K\",\"value\":\"Token " + ShortValue + "\"}", null },
        { "a secret-named member", "{\"username\":\"u\",\"password\":\"" + ShortValue + "\"}", null },
        { "a nested token", "{\"oauth\":{\"client_secret\":\"" + ShortValue + "\"}}", null },
        { "a number in the value slot", "{\"value\":123456}", null },
        { "a document that is not an object", "[\"" + ShortValue + "\"]", null },
        { "text that is not JSON", ShortValue, null },
        { "an escaped secret name", "{\"pa\\u0073sword\":\"" + ShortValue + "\"}", null },
        { "a base URL with user information", null, "https://noca-user:" + ShortValue + "@api.example.test" },
        { "a base URL with a key in its query", null, "https://api.example.test/v1?api_key=" + ShortValue },
    };

    [Theory]
    [MemberData(nameof(RefusedSpecFields))]
    public async Task Spec_tools_refuse_literal_material_in_auth_config_and_base_url(string how, string? authConfig, string? baseUrl)
    {
        await using var db = Kit.NewDb();
        var admin = new HardeningTestUser("admin");
        db.AiApiSpecs.Add(new AiApiSpec
        {
            AiApiSpecId = Guid.NewGuid(), Api = "noca-spec", Content = MinimalSpec, OperationCount = 1, AuthType = "none", IsActive = true,
        });
        await db.SaveChangesAsync();
        var fields = new Dictionary<string, string>();
        if (authConfig is not null) fields["auth_config"] = authConfig;
        if (baseUrl is not null) fields["base_url"] = baseUrl;

        var recorder = new CountingRecorder();
        var create = await new CreateSpecHandler(db, admin, new NoSpecs(), new TemplateSecurityValidator(), recorder)
            .ExecuteAsync(JsonSerializer.SerializeToElement(new Dictionary<string, string>(fields) { ["api"] = "noca-new", ["content"] = MinimalSpec }), default);
        var update = await new UpdateSpecHandler(db, admin, new NoSpecs(), new TemplateSecurityValidator(), recorder)
            .ExecuteAsync(JsonSerializer.SerializeToElement(new Dictionary<string, string>(fields) { ["api"] = "noca-spec" }), default);

        foreach (var (tool, result) in new[] { ("create_spec", create), ("update_spec", update) })
        {
            Assert.Equal(ToolCallRefusal.ScreenRefused, result.GetProperty("error_code").GetString());
            AssertNoCanary(result.GetRawText(), $"the {tool} result ({how})");
        }
        Assert.Equal(0, recorder.Calls);
        db.ChangeTracker.Clear();
        var stored = await db.AiApiSpecs.AsNoTracking().ToListAsync();
        Assert.Single(stored);
        foreach (var s in stored) AssertNoCanary($"{s.AuthConfig} {s.BaseUrl}", $"the stored spec ({how})");
    }

    // Positive control: stored-secret references (alone or after a scheme word) and ordinary members are stored.
    [Theory]
    [InlineData("{\"value\":\"${secret:secret:noca-canary:value}\"}", "https://api.example.test")]
    [InlineData("{\"header\":\"X-K\",\"value\":\"Token ${secret:secret:noca-canary:value}\"}", "https://api.example.test/v1?api_key=${secret:secret:noca-canary:value}")]
    [InlineData("{\"username\":\"svc\",\"password\":\"${secret:secret:noca-canary:value}\"}", null)]
    [InlineData("{\"value\":null,\"header\":\"X-K\"}", null)]
    public async Task Spec_tools_store_secret_references_and_ordinary_members(string authConfig, string? baseUrl)
    {
        await using var db = Kit.NewDb();
        var admin = new HardeningTestUser("admin");
        var fields = new Dictionary<string, string> { ["api"] = "noca-new", ["content"] = MinimalSpec, ["auth_type"] = "header", ["auth_config"] = authConfig };
        if (baseUrl is not null) fields["base_url"] = baseUrl;

        var created = await new CreateSpecHandler(db, admin, new NoSpecs(), new TemplateSecurityValidator(), new CountingRecorder())
            .ExecuteAsync(JsonSerializer.SerializeToElement(fields), default);
        Assert.False(created.TryGetProperty("error", out _), created.GetRawText());

        var updated = await new UpdateSpecHandler(db, admin, new NoSpecs(), new TemplateSecurityValidator(), new CountingRecorder())
            .ExecuteAsync(JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["api"] = "noca-new", ["auth_config"] = authConfig }), default);
        Assert.False(updated.TryGetProperty("error", out _), updated.GetRawText());
        Assert.Equal(authConfig, (await db.AiApiSpecs.AsNoTracking().SingleAsync()).AuthConfig);
    }

    // ═══ R2-SF5. one depth predicate; credential header names; the trailing root dot ═══

    private static JsonElement NestedArgs(int levels, string leaf) =>
        JsonDocument.Parse(NestedObjects(levels, leaf), new JsonDocumentOptions { MaxDepth = 256 }).RootElement.Clone();

    // The outer arguments' root at depth 0, the innermost value at `levels`. Just inside the budget (63) every walk reads
    // it; at the budget (64), a leaf or a populated object alike, each of them refuses or withholds it.
    [Theory]
    [InlineData(63, "1", true)]
    [InlineData(63, "{}", true)]
    [InlineData(62, "{\"b\":1}", true)]
    [InlineData(64, "1", false)]
    [InlineData(64, "{}", false)]
    [InlineData(63, "{\"b\":1}", false)]
    [InlineData(63, "[1]", false)]
    public void Readability_screening_and_records_share_one_depth_boundary(int levels, string leaf, bool within)
    {
        var args = NestedArgs(levels, leaf);
        Assert.Equal(within, ArgumentText.Readable(args));
        Assert.Equal(!within, ArgScreening.SecretNamedFieldsCarryValue(args));
        Assert.Equal(!within, ToolTelemetry.RedactedArguments(args).GetRawText() == ToolTelemetry.WithheldArguments.GetRawText());
    }

    [Theory]
    [InlineData("X-ApiKey1", true)]
    [InlineData("X-Token2", true)]
    [InlineData("AuthHeader", true)]
    [InlineData("XAuthToken", true)]
    [InlineData("X-API-Key", true)]
    [InlineData("APIKey", true)]
    [InlineData("X-Functions-Key", true)]
    [InlineData("PRIVATE-TOKEN", true)]
    [InlineData("Content-Type", false)]
    [InlineData("X-Request-Id", false)]
    [InlineData("Idempotency-Key", false)]
    [InlineData("IdempotencyKey", false)]
    [InlineData("X-Cache-Key", false)]
    [InlineData("X-Author", false)]
    [InlineData("X-B3-TraceId", false)]
    [InlineData("Auth0-Client", false)]
    [InlineData("User-Agent", false)]
    [InlineData("X-Correlation-Id2", false)]
    public void Credential_request_header_names_split_camel_case_and_trailing_digits(string header, bool credential) =>
        Assert.Equal(credential, SecretRedaction.CredentialRequestHeaderName(header));

    [Theory]
    [InlineData("https://nashira.example.test./api", "https://nashira.example.test", true)]
    [InlineData("https://nashira.example.test", "https://NASHIRA.example.test.", true)]
    [InlineData("https://nashira.example.test.", "https://other.example.test", false)]
    [InlineData("https://nashira.example.test.:8443", "https://nashira.example.test", false)]
    public void Same_origin_ignores_a_trailing_root_dot(string a, string b, bool same) =>
        Assert.Equal(same, RestOperationExecutor.IsSameOrigin(a, b));

    // ═══ R2-SF6. the test gaps ═══

    // The whole step, not only target resolution: a password that cannot be decrypted fails the step before any host
    // key is scanned, anything is written to disk or the playbook is started.
    [NocaLinuxFact]
    public async Task Ansible_on_linux_a_decrypt_failure_fails_the_step_before_any_scan_or_run()
    {
        var key = NewHostKey();
        using var rig = new DeviceRig(edgePin: key.Fingerprint);
        using var play = new NocaPhase0RegressionTests.AnsibleStub();
        play.Playbook($"""
            echo ran > "{play.Stubs.PathOf("ran")}"
            echo "PLAY RECAP ***"
            """);
        var scanner = new FixedScanner([key]);
        var handler = new AnsiblePlaybookSnippetHandler(rig.Db(), new ThrowingProtector(), new HardeningTestUser("admin"),
            rig.Logs.For<AnsiblePlaybookSnippetHandler>(), play.Environments, hostKeys: scanner)
        {
            TempRoot = play.TempRoot,
            MinimumTimeoutSeconds = 10,
        };

        var step = await handler.ExecuteAsync(play.Step("""{"hosts":["edge-1"]}"""), default);

        Assert.False(step.Success);
        Assert.Equal(AnsiblePlaybookSnippetHandler.DecryptFailedCode, step.ErrorCode);
        Assert.Equal(0, scanner.Scans);
        Assert.False(File.Exists(play.Stubs.PathOf("ran")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(play.TempRoot));
        Assert.Contains("workflow.ansible.decrypt_failed", rig.Logs.All());
    }

    // A secret that straddles the stored record's 160-character result clip: screened before the clip, so no part of it
    // is kept, whatever shape made it a secret (a secret name, a bearer token in text, a high-entropy token).
    [Theory]
    [InlineData("access_token")]
    [InlineData("note")]
    [InlineData("blob")]
    public void Tool_run_record_screens_a_secret_that_straddles_the_clip(string field)
    {
        const int clip = 160;
        var secret = field == "blob" ? HighEntropy : Canary;
        var shown = field == "note" ? "Authorization: Bearer " + secret : secret;
        var head = "{\"pad\":\"";
        var middle = "\",\"" + field + "\":\"";
        // The secret starts 10 characters before the clip in the unscreened text.
        var pad = new string('p', clip - 10 - head.Length - middle.Length - (shown.Length - secret.Length));
        var result = JsonOf(head + pad + middle + shown + "\",\"name\":\"edge-1\"}");
        Assert.Equal(clip - 10, result.GetRawText().IndexOf(secret, StringComparison.Ordinal));

        var stored = Assert.Single(ToolRunRecord.FromTelemetry([new ToolTelemetryEntry("list_devices", Empty, true, result, 1)]));

        Assert.NotNull(stored.Result);
        foreach (var len in new[] { 6, 8, 10 })
            Assert.False(stored.Result!.Contains(secret[..len], StringComparison.Ordinal), $"{len} characters of the secret survived: {stored.Result}");
        Assert.DoesNotContain(secret[..6], ToolRunRecord.Render([stored]));
    }

    // Line-start-anchored destructive verbs (delete matches only at the start of a command), so only a split at the line
    // break makes them destructive: a step's setup and commands, device_connect, and every line break kind.
    private static IEnumerable<(string How, string Command)> AnchoredMultiline()
    {
        foreach (var br in new[] { "\n", "\r\n", "\r", "\v", "\f", ((char)0x85).ToString(), ((char)0x2028).ToString(), ((char)0x2029).ToString() })
            yield return ($"U+{(int)br[^1]:X4}", "show version" + br + "delete flash:vlan.dat");
    }

    [Fact]
    public async Task Multiline_anchored_destructive_verbs_are_refused_on_every_ssh_path()
    {
        var policy = RealSshPolicy();
        // The verb is anchored: on one line after another command it is not destructive (the control), split it is.
        Assert.NotEqual(SshCommandPolicy.Destructive, policy.Classify("show version delete flash:vlan.dat"));
        foreach (var (how, command) in AnchoredMultiline())
        {
            Assert.True(policy.Classify(command) == SshCommandPolicy.Destructive, how);
            foreach (var field in new[] { "commands", "setup_commands" })
            {
                using var rig = new DeviceRig();
                var (handler, runner) = rig.Ssh();
                var input = field == "commands"
                    ? JsonSerializer.Serialize(new { device = "edge-1", commands = new[] { command } })
                    : JsonSerializer.Serialize(new { device = "edge-1", commands = new[] { "show clock" }, setup_commands = new[] { command } });
                var step = await handler.ExecuteAsync(Step("ssh", input), default);
                Assert.False(step.Success, $"{how} in {field}");
                Assert.Equal(SshSnippetHandler.PolicyBlockedCode, step.ErrorCode);
                Assert.Equal(0, runner.Calls);
                Assert.Equal(0, rig.Protector.Decrypts);
            }
            using var connectRig = new DeviceRig();
            var (tool, connectRunner) = connectRig.DeviceConnect();
            var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { device = "edge-1", commands = new[] { command } }), default);
            Assert.Equal(SshSnippetHandler.PolicyBlockedCode, result.GetProperty("error_code").GetString());
            Assert.Equal(0, connectRunner.Calls);
        }
    }
}
