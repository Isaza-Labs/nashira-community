using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Controllers;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Exceptions;
using nashira_backend.Services.Ai.Conversation;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.RestExecutor;
using nashira_backend.Services.Ai.Secrets;
using nashira_backend.Services.Engine;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Integration;
using nashira_backend.Services.Ssh;
using nashira_backend.Services.Worker;
using nashira_backend.Services.Worker.Handlers;
using nashira_backend.Services.Workflow;
using static nashira_backend.Tests.NocaPhase0;
using IntegrationEntity = nashira_backend.Data.Models.Integration;
using Kit = nashira_backend.Tests.Security.Integrations.EnforcementTestKit;

namespace nashira_backend.Tests;

// NOCA Phase 0, PR review round 4: a caller acting for others is refused by the services that act on a user's own rows
// (B1, the routes end to end in NocaPhase0HostedSelfApiTests); a property name that is escaped or JSON-shaped is read as
// a value is, in the opaque and tolerant reads and in the records' own walk (B2); an OAuth grant's child scope keeps
// acting for others (SF1); integration_action composes its URL as the REST executor does (SF2); the SSH policy reads
// continuations across commands, more IOS abbreviations, sudo's options and shell grouping (SF3); a linked credential
// is decrypted, and taints the step, only when it supplies what the request sends (SF4); the text cap is reached after
// masking (SF5, with the round-3 case fixed in place); a linked-credential step's HTTP failures are withheld as
// output_redacted (SF6).
public partial class NocaPhase0PrReviewFixTests
{
    // ═══ R4-B1. the services behind the personal routes refuse a caller acting for others ═══

    private static MutableCurrentUser Tainted(Guid id, string role = "admin")
    {
        var user = new MutableCurrentUser();
        user.Bind(id, "alice", [role]);
        user.MarkActingForOthers();
        return user;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_approval_is_not_found_by_its_requester_acting_for_others(bool actsForOthers)
    {
        await using var db = Kit.NewDb();
        var alice = Guid.NewGuid();
        var server = await Kit.McpServerAsync(db, Guid.NewGuid());
        var approval = new CallApproval
        {
            ApprovalId = Guid.NewGuid(), RequesterUserId = alice, ConnectionKind = ConnectionKind.Mcp, ConnectionId = server.McpServerId,
            ToolName = "create_vm", Tier = ToolRiskTier.Write, ExpiresAt = DateTime.UtcNow.AddMinutes(30),
        };
        db.CallApprovals.Add(approval);
        await db.SaveChangesAsync();
        ICurrentUser user = actsForOthers ? Tainted(alice) : new Kit.User(alice, "admin");
        var service = new CallApprovalService(db, user, Kit.Audit(db, user), TimeProvider.System);

        if (actsForOthers)
        {
            await Assert.ThrowsAsync<NotFoundException>(() => service.DecideAsync(approval.ApprovalId, true, null, default));
            Assert.Equal(CallApprovalStatus.Pending, (await db.CallApprovals.AsNoTracking().SingleAsync()).Status);
            return;
        }
        Assert.Equal(CallApprovalStatus.Approved, (await service.DecideAsync(approval.ApprovalId, true, null, default)).Status);
    }

    // Behind the global filter: the controller itself never hands a trigger's secret to a caller acting for others, an
    // admin's token included.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_trigger_secret_is_not_rotated_for_its_creator_acting_for_others(bool actsForOthers)
    {
        await using var db = Kit.NewDb();
        var alice = Guid.NewGuid();
        var workflow = new Data.Models.Workflow { WorkflowId = Guid.NewGuid(), Name = "wf", SchemaHash = "H", CreatedByUserId = alice };
        var trigger = new WorkflowTrigger
        {
            WorkflowTriggerId = Guid.NewGuid(), WorkflowId = workflow.WorkflowId, Name = "hook", Type = WorkflowTrigger.TypeWebhook,
            CreatedBy = alice, UpdatedBy = alice, EncryptedSecret = Encoding.UTF8.GetBytes("old-secret"),
        };
        db.Workflows.Add(workflow);
        db.WorkflowTriggers.Add(trigger);
        await db.SaveChangesAsync();
        ICurrentUser user = actsForOthers ? Tainted(alice) : new Kit.User(alice, "operator");
        var controller = new WorkflowTriggerController(db, user, new Protector());

        if (actsForOthers)
        {
            var refused = await Assert.ThrowsAsync<ForbiddenException>(() =>
                controller.RotateSecret(workflow.WorkflowId, trigger.WorkflowTriggerId, default));
            Assert.Equal(WorkflowTriggerController.OwnerRequiredCode, refused.Code);
            Assert.Equal("old-secret", Encoding.UTF8.GetString((await db.WorkflowTriggers.AsNoTracking().SingleAsync()).EncryptedSecret!));
            return;
        }
        await controller.RotateSecret(workflow.WorkflowId, trigger.WorkflowTriggerId, default);
        Assert.NotEqual("old-secret", Encoding.UTF8.GetString((await db.WorkflowTriggers.AsNoTracking().SingleAsync()).EncryptedSecret!));
    }

    [Theory]
    [InlineData("GET", false, false)]
    [InlineData("HEAD", false, false)]
    [InlineData("GET", true, true)]
    [InlineData("POST", false, true)]
    [InlineData("PUT", false, true)]
    [InlineData("PATCH", false, true)]
    [InlineData("DELETE", false, true)]
    public void The_filter_refuses_writes_and_personal_reads_only_when_acting_for_others(string method, bool personal, bool refusedWhenTainted)
    {
        Assert.Equal(refusedWhenTainted, ActingForOthersFilter.Refuses(Tainted(Guid.NewGuid()), method, personal));
        Assert.False(ActingForOthersFilter.Refuses(new Kit.User(Guid.NewGuid(), "admin"), method, personal));
        Assert.False(ActingForOthersFilter.Refuses(new HardeningTestUser(authenticated: false), method, personal));
    }

    // ═══ R4-B2. an escaped or JSON-shaped property name is read as a value is ═══

    // A whole auth_config, spelled as a property NAME, holding a short, low-entropy credential in its value slot: no
    // secret name, no credential shape and no high-entropy run for the text rule to find, and only escaped in the raw
    // text. (The canary itself is long and random enough for the text rule's token check, so it would not tell.)
    private const string LowEntropyValue = "s3cr3t-v4l-99";
    private static readonly string AuthConfigAsName = "{\"auth_config\":{\"value\":\"" + LowEntropyValue + "\"}}";

    private static void AssertNoValue(string? text, string where)
    {
        AssertNoCanary(text, where);
        Assert.False((text ?? string.Empty).Contains(LowEntropyValue, StringComparison.Ordinal), $"the value leaked into {where}: {text?[..Math.Min(text.Length, 300)]}");
    }
    private static readonly string NamedDocument = "{" + JsonSerializer.Serialize(AuthConfigAsName) + ":1}";
    private static readonly string BrokenNamedDocument = "{! {\"x\":" + JsonSerializer.Serialize(AuthConfigAsName) + ":1}";

    [Fact]
    public void Opaque_and_tolerant_reads_check_an_escaped_or_json_shaped_name_as_a_value()
    {
        bool Changes(string value, int depth) => value.Contains(LowEntropyValue, StringComparison.Ordinal);
        Assert.True(ArgScreening.OpaqueDocumentHoldsMaterial(NamedDocument, 2, _ => false, Changes));
        Assert.Equal(ArgScreening.LooseRead.Material, ArgScreening.ReadLoosely(BrokenNamedDocument, 2, _ => false, Changes));
        // A name with neither escapes nor a JSON shape is in the raw text as it reads: not handed on.
        var asked = new List<string>();
        Assert.False(ArgScreening.OpaqueDocumentHoldsMaterial("{\"site\":\"dc-1\"}", 2, _ => false, (v, _) => { asked.Add(v); return true; }));
        Assert.Equal(ArgScreening.LooseRead.Clean, ArgScreening.ReadLoosely("{! {\"site\":1}", 2, _ => false, (v, _) => { asked.Add(v); return true; }));
        Assert.Empty(asked);
    }

    public static TheoryData<string, string> NameHidingDocuments() => new()
    {
        { "valid JSON past the size limit", "{" + JsonSerializer.Serialize(AuthConfigAsName) + ":1,\"pad\":\"" + new string('x', ArgScreening.MaxEmbeddedJsonChars) + "\"}" },
        { "syntax-broken JSON past the size limit", Oversize(BrokenNamedDocument) },
    };

    private static void AssertWithheldFromRecordsAndPreview(JsonElement args, string how)
    {
        foreach (var tool in new[] { "execute_operation", "git_write_file" })
            foreach (var (where, text) in RecordedSurfaces(args, tool))
            {
                AssertNoValue(text, $"{where} ({tool}, {how})");
                Assert.Contains(ToolTelemetry.RedactedMarker, text);
            }
        // An approval card is always produced, never skipped: the material is redacted in it.
        Assert.True(ArgsPreview.TryForApproval(args, out var preview), $"no approval preview ({how})");
        AssertNoValue(preview, $"the approval preview ({how})");
    }

    [Theory]
    [MemberData(nameof(NameHidingDocuments))]
    public void An_oversize_document_with_material_in_a_name_is_withheld_everywhere(string how, string doc)
    {
        Assert.Equal(ArgScreening.Embedded.PastLimits, ArgScreening.InspectEmbeddedJson(doc, 2, out _));
        AssertWithheldFromRecordsAndPreview(JsonSerializer.SerializeToElement(new { body = new { payload = doc } }), how);
        AssertWithheldFromRecordsAndPreview(JsonSerializer.SerializeToElement(new { path = "inventory.json", content = doc }), how);
    }

    // Past the depth budget: a valid document nested 65 levels inside an ordinary string (the name near its root), and
    // a document (valid or syntax-broken) in a string at depth 63 of the tool call's arguments, its root at 64. Every
    // record withholds it (the deepest arguments are withheld whole by some records, so the marker is checked where
    // they are shown).
    public static TheoryData<string, string> DeepNameHidingArguments() => new()
    {
        { "a valid document nested 65 deep", JsonSerializer.Serialize(new { path = "inventory.json", content = "[" + NamedDocument + "," + NestedObjects(65, "1") + "]" }) },
        { "a valid document at depth 63", NestedObjects(63, JsonSerializer.Serialize(NamedDocument)) },
        { "a syntax-broken document at depth 63", NestedObjects(63, JsonSerializer.Serialize(BrokenNamedDocument)) },
    };

    [Theory]
    [MemberData(nameof(DeepNameHidingArguments))]
    public void A_deep_document_with_material_in_a_name_is_withheld_everywhere(string how, string raw)
    {
        var args = JsonOf(raw);
        foreach (var tool in new[] { "execute_operation", "git_write_file" })
            foreach (var (where, text) in RecordedSurfaces(args, tool))
                AssertNoValue(text, $"{where} ({tool}, {how})");
        Assert.Contains(ToolTelemetry.RedactedMarker, ToolTelemetry.RedactedArguments(args).GetRawText());
        // An approval card is always produced, never skipped: the material is redacted in it.
        Assert.True(ArgsPreview.TryForApproval(args, out var preview), $"no approval preview ({how})");
        AssertNoValue(preview, $"the approval preview ({how})");
    }

    // Within the limits the records' own walk reads the name: in a JSON string, and as a property name of the arguments.
    [Fact]
    public void A_name_holding_material_within_the_limits_is_replaced_in_every_record()
    {
        AssertWithheldFromRecordsAndPreview(JsonSerializer.SerializeToElement(new { path = "inventory.json", content = NamedDocument }), "in a string");
        AssertWithheldFromRecordsAndPreview(JsonOf("{\"body\":" + NamedDocument + "}"), "as an argument name");
        var shown = ToolTelemetry.RedactedArguments(JsonOf("{\"body\":" + NamedDocument + "}")).GetProperty("body");
        Assert.Equal(JsonValueKind.Object, shown.ValueKind);
        Assert.Equal(1, Assert.Single(shown.EnumerateObject()).Value.GetInt32());
    }

    // Ordinary JSON-shaped and escaped names are shown as written, within the limits and past them.
    [Fact]
    public void Ordinary_json_shaped_and_escaped_names_stay_shown()
    {
        var small = "{" + JsonSerializer.Serialize("{\"site\":\"dc-1\"}") + ":1,\"na\\u006de\":\"edge-1\"}";
        var large = "{" + JsonSerializer.Serialize("{\"site\":\"dc-1\"}") + ":1,\"pad\":\"" + new string('x', ArgScreening.MaxEmbeddedJsonChars) + "\"}";
        foreach (var doc in new[] { small, large })
        {
            var args = JsonSerializer.SerializeToElement(new { path = "notes.json", content = doc });
            Assert.Equal(doc, ToolTelemetry.RedactedArguments(args).GetProperty("content").GetString());
        }
        var named = JsonOf("{\"body\":{\"{\\\"site\\\":\\\"dc-1\\\"}\":1}}");
        Assert.Equal("{\"site\":\"dc-1\"}", Assert.Single(ToolTelemetry.RedactedArguments(named).GetProperty("body").EnumerateObject()).Name);
    }

    // ═══ R4-SF1. an OAuth grant's child scope keeps acting for others ═══

    private sealed class CapturingTokenEndpoint : IHttpClientFactory
    {
        public readonly List<string> Sent = [];

        public HttpClient CreateClient(string name) => new(new Handler(this));

        private sealed class Handler(CapturingTokenEndpoint owner) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var basic = request.Headers.Authorization is { Scheme: "Basic", Parameter: { } p }
                    ? Encoding.UTF8.GetString(Convert.FromBase64String(p)) : string.Empty;
                var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(ct);
                lock (owner.Sent) owner.Sent.Add(basic + "\n" + Uri.UnescapeDataString(body));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"access_token":"at","token_type":"Bearer","expires_in":3600}""", Encoding.UTF8, "application/json"),
                };
            }
        }
    }

    // The client secret is a reference to the caller's own owner-only hub integration. Acting for others, the grant's
    // child scope cannot see it (the reference stays literal and the secret is never read); not acting for others, the
    // control, it resolves.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_oauth_grant_resolves_as_a_caller_acting_for_others(bool actsForOthers)
    {
        var alice = Guid.NewGuid();
        var personal = Guid.NewGuid();
        var dbName = $"noca-oauth-{Guid.NewGuid()}";
        var protector = new Protector();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName));
        services.AddScoped<MutableCurrentUser>();
        services.AddScoped<ICurrentUser>(sp => sp.GetRequiredService<MutableCurrentUser>());
        services.AddScoped<ISecretResolver>(sp =>
            Resolver(sp.GetRequiredService<AppDbContext>(), protector, sp.GetRequiredService<MutableCurrentUser>(), new CapturingTrace()));
        await using var root = services.BuildServiceProvider();
        using (var seed = root.CreateScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Integrations.Add(new IntegrationEntity
            {
                IntegrationId = personal, Name = "personal", Slug = "personal", Type = "generic", BaseUrl = "https://203.0.113.50",
                IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = alice, Visibility = ConnectionVisibility.OwnerOnly,
                AuthConfig = JsonSerializer.Serialize(new { client_secret = Canary }),
            });
            await db.SaveChangesAsync();
        }
        var caller = new MutableCurrentUser();
        caller.Bind(alice, "alice", ["admin"]);
        if (actsForOthers) caller.MarkActingForOthers();
        var endpoint = new CapturingTokenEndpoint();
        var tokens = new IntegrationOAuthTokenService(root.GetRequiredService<IServiceScopeFactory>(),
            new Security.Integrations.PermissiveGuard(), endpoint, NullLogger<IntegrationOAuthTokenService>.Instance);
        var called = new IntegrationEntity
        {
            IntegrationId = Guid.NewGuid(), Name = "shared-api", Slug = "shared-api", Type = "generic", BaseUrl = "https://203.0.113.51",
            VerifySsl = true,
        };

        using var scope = new SecretResolutionScope();
        await tokens.GetAccessTokenAsync(called, new IntegrationAuthConfig
        {
            Method = IntegrationAuthConfig.MethodOAuthClientCredentials, TokenUrl = "https://203.0.113.52/token", ClientId = "cid",
            ClientSecret = $"${{secret:integration:{personal}:client_secret}}",
        }, caller, default);

        var sent = string.Join("\n", endpoint.Sent);
        Assert.NotEmpty(endpoint.Sent);
        Assert.Equal(!actsForOthers, sent.Contains(Canary, StringComparison.Ordinal));
        // Acting for others, the reference is sent unresolved: the personal integration was never read.
        Assert.Equal(actsForOthers, sent.Contains("${secret:integration:", StringComparison.Ordinal));
    }

    // ═══ R4-SF2. integration_action composes its URL as the REST executor does ═══

    private static async Task<(SnippetResult Result, EchoHttp Http)> RunActionAsync(string baseUrl, object query, string? storedUrlSecret = null)
    {
        await using var db = Kit.NewDb();
        var integrationId = Guid.NewGuid();
        if (storedUrlSecret is not null)
            db.Secrets.Add(new Secret { SecretId = Guid.NewGuid(), Name = "noca-url-key", EncryptedValue = Encoding.UTF8.GetBytes(storedUrlSecret) });
        db.Integrations.Add(new IntegrationEntity
        {
            IntegrationId = integrationId, Name = "noca-url", Slug = "noca-url", Type = "generic", BaseUrl = baseUrl,
            AuthConfig = "{\"method\":\"none\"}", IsActive = true, Enabled = true, Origin = ConnectionOrigin.Legacy,
        });
        db.IntegrationActions.Add(new IntegrationAction
        {
            IntegrationActionId = Guid.NewGuid(), IntegrationId = integrationId, OperationId = "get_status",
            Name = "get-status", Method = "GET", Path = "/status", ReadOnly = true,
        });
        await db.SaveChangesAsync();
        var http = new EchoHttp();
        var user = new HardeningTestUser("admin");
        var protector = new Protector();
        var secrets = Resolver(db, protector, user, new CapturingTrace());
        var applier = new IntegrationAuthApplier(secrets, new RestRig.FixedOAuth(), db, protector, user, NullLogger<IntegrationAuthApplier>.Instance);
        var handler = new IntegrationActionSnippetHandler(db, applier, secrets, new RedirectRefusalMappingTests.AllowAllGuard(), http,
            NullLogger<IntegrationActionSnippetHandler>.Instance);
        var result = await handler.ExecuteAsync(RedirectRefusalMappingTests.Request(Snippet.TypeIntegrationAction,
            new { integration = "noca-url", action = "get-status", query }), default);
        return (result, http);
    }

    [Theory]
    [InlineData("https://203.0.113.60/v1?region=west", "/v1/status", "region=west|limit=5")]
    [InlineData("https://203.0.113.60/v1/?region=west", "/v1/status", "region=west|limit=5")]
    [InlineData("https://203.0.113.60/api/", "/api/status", "limit=5")]
    [InlineData("https://203.0.113.60/v1?next=/", "/v1/status", "next=/|limit=5")]
    [InlineData("https://203.0.113.60/v1#frag", "/v1/status", "limit=5")]
    public async Task Integration_action_keeps_the_base_query_a_query(string baseUrl, string path, string pairs)
    {
        var (result, http) = await RunActionAsync(baseUrl, new { limit = 5 });

        Assert.True(result.Success, result.Error);
        Assert.Equal(path, http.LastRequestUri!.AbsolutePath);
        Assert.Equal(pairs, string.Join("|", QueryPairs(http.LastRequestUri).Select(kv => $"{kv.Key}={kv.Value}")));
    }

    [Fact]
    public async Task Integration_action_sends_a_resolved_base_query_secret_as_one_encoded_value()
    {
        var (result, http) = await RunActionAsync("https://203.0.113.61/v1?key=${secret:secret:noca-url-key:value}", new { limit = 5 }, UrlCanary);

        Assert.True(result.Success, result.Error);
        Assert.Equal("/v1/status", http.LastRequestUri!.AbsolutePath);
        var pairs = QueryPairs(http.LastRequestUri);
        Assert.Equal(new[] { "key", "limit" }, pairs.Select(kv => kv.Key));
        Assert.Equal(UrlCanary, pairs[0].Value);
        Assert.Equal("5", pairs[1].Value);
        AssertNoCanary(result.Output.GetRawText(), "the integration_action output");
    }

    // ═══ R4-SF3. continuations across commands, IOS abbreviations, sudo's options, shell grouping ═══

    private static IEnumerable<(string How, string Command)> R4Bypasses()
    {
        yield return ("wr e", "wr e");
        yield return ("wri e", "wri e");
        yield return ("write e", "write e");
        yield return ("er", "er startup-config");
        yield return ("er nvram", "er nvram:");
        yield return ("for", "for flash:");
        yield return ("fo", "fo bootflash:");
        yield return ("sudo -u", "sudo -u root format /dev/sda");
        yield return ("sudo -E -u", "sudo -E -u root format /dev/sda");
        yield return ("sudo -uroot", "sudo -uroot delete flash:vlan.dat");
        yield return ("sudo --user=", "sudo --user=root format /dev/sda");
        yield return ("sudo --user", "sudo --user root format /dev/sda");
        yield return ("sudo --", "sudo -- format /dev/sda");
        yield return ("sudo with an assignment", "sudo LANG=C format /dev/sda");
        yield return ("an assignment", "LANG=C delete flash:vlan.dat");
        yield return ("env -i", "env -i delete flash:vlan.dat");
        yield return ("env -u", "env -u HOME erase startup-config");
        yield return ("nohup", "nohup format /dev/sda");
        yield return ("a subshell", "(delete flash:vlan.dat)");
        yield return ("a subshell after a read", "show version; (erase startup-config)");
        yield return ("a group", "{ delete flash:vlan.dat; }");
        yield return ("a negation", "! delete flash:vlan.dat");
        yield return ("nested grouping", "( { sudo -u root format /dev/sda; } )");
        // No number of prefixes hides the command after them.
        yield return ("a hundred subshells", string.Concat(Enumerable.Repeat("( ", 100)) + "delete flash:vlan.dat");
        yield return ("a hundred sudo flags", "sudo " + string.Concat(Enumerable.Repeat("-E ", 100)) + "format /dev/sda");
        yield return ("a hundred assignments", string.Concat(Enumerable.Repeat("A=1 ", 100)) + "erase startup-config");
    }

    private static IEnumerable<(string How, string[] Commands)> ContinuationsAcrossCommands()
    {
        yield return ("reload split over two commands", ["rel\\", "oad"]);
        yield return ("delete split after a read", ["show version", "del\\", "ete flash:vlan.dat"]);
        yield return ("three commands", ["show clock", "e\\", "ra\\", "se startup-config"]);
    }

    private static readonly string[] R4ReadControls =
    [
        "show version",
        "show running-config | include for",
        "show run | section for flash",
        "show logging | include er",
        "sh ip int br",
        "dir flash:",
        "more flash:config.txt",
        "sudo cat /etc/hosts",
        "show interfaces | include error",
        "do show ip route",
        "show version\\\\",
    ];

    [Fact]
    public void Ssh_policy_reads_round_four_spellings_as_destructive_and_keeps_reads()
    {
        var policy = RealSshPolicy();
        foreach (var (how, command) in R4Bypasses())
        {
            Assert.True(policy.Classify(command) == SshCommandPolicy.Destructive, how);
            Assert.False(policy.Evaluate([command]).Allowed, how);
        }
        foreach (var (how, commands) in ContinuationsAcrossCommands())
        {
            var decision = policy.Evaluate(commands);
            Assert.False(decision.Allowed, how);
            Assert.Contains(commands[^1], decision.Blocked);
        }
        foreach (var command in R4ReadControls)
            Assert.True(policy.Classify(command) == SshCommandPolicy.Read, command);
        Assert.True(policy.Evaluate(R4ReadControls).Allowed);
        // Allowed, not destructive (a mutation at most, as before: reading past sudo's options never lowers an intent).
        string[] allowed = ["sudo -u netops cat /var/log/messages", "env", "LANG=C show version", "for f in a b; do echo $f; done"];
        foreach (var command in allowed) Assert.NotEqual(SshCommandPolicy.Destructive, policy.Classify(command));
        Assert.True(policy.Evaluate(allowed).Allowed);
        // Linear in the command: a long run of prefixes is read in time.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(SshCommandPolicy.Destructive, policy.Classify(string.Concat(Enumerable.Repeat("( sudo -E A=1 ", 20_000)) + "format /dev/sda"));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"took {sw.Elapsed}");
        // A trailing continuation on the last command joins whatever the session sends next: never a read.
        Assert.Equal(SshCommandPolicy.Mutation, policy.Evaluate(["show version", "show clock\\"]).Intents[1].Intent);
        Assert.Equal(SshCommandPolicy.Read, policy.Evaluate(["show version", "show clock\\\\"]).Intents[1].Intent);
    }

    [Fact]
    public async Task Ssh_step_and_device_connect_refuse_round_four_spellings()
    {
        var cases = R4Bypasses().Select(b => (b.How, Setup: (string[]?)null, Commands: new[] { b.Command }))
            .Concat(ContinuationsAcrossCommands().Select(c => (c.How, Setup: (string[]?)null, Commands: c.Commands)))
            // The setup commands reach the device first, as lines of the same session.
            .Append(("a continuation from setup_commands into commands", new[] { "rel\\" }, new[] { "oad" }));
        foreach (var (how, setup, commands) in cases)
        {
            using var rig = new DeviceRig();
            var (handler, sshRunner) = rig.Ssh();
            var input = setup is null
                ? JsonSerializer.Serialize(new { device = "edge-1", commands })
                : JsonSerializer.Serialize(new { device = "edge-1", setup_commands = setup, commands });
            var step = await handler.ExecuteAsync(Step("ssh", input), default);
            Assert.False(step.Success, how);
            Assert.Equal(SshSnippetHandler.PolicyBlockedCode, step.ErrorCode);
            Assert.Equal(0, sshRunner.Calls);
            Assert.Equal(0, rig.Protector.Decrypts);

            if (setup is not null) continue; // device_connect has no setup commands
            var (tool, connectRunner) = rig.DeviceConnect();
            var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { device = "edge-1", commands }), default);
            Assert.Equal(SshSnippetHandler.PolicyBlockedCode, result.GetProperty("error_code").GetString());
            Assert.Equal(0, connectRunner.Calls);
        }
    }

    [Fact]
    public async Task Ssh_step_and_device_connect_still_run_round_four_read_controls()
    {
        using var rig = new DeviceRig();
        var (handler, sshRunner) = rig.Ssh();
        var step = await handler.ExecuteAsync(Step("ssh", JsonSerializer.Serialize(new
        {
            device = "edge-1", setup_commands = new[] { "terminal length 0" }, commands = R4ReadControls,
        })), default);
        Assert.True(step.Success, step.Error);
        Assert.Equal(1, sshRunner.Calls);

        var (tool, connectRunner) = rig.DeviceConnect();
        var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { device = "edge-1", commands = R4ReadControls }), default);
        Assert.False(result.TryGetProperty("error_code", out _), result.GetRawText());
        Assert.Equal(1, connectRunner.Calls);
    }

    // ═══ R4-SF4. a linked credential taints only when it supplies what the request sends ═══

    // (credential auth method, integration auth_config, whether the link supplies material, the header that shows it)
    public static TheoryData<string, string, bool, string> LinkedCredentialCases() => new()
    {
        { Credential.AuthMethodApiKey, """{"method":"api_key","header":"X-Api-Key","token":"inline-literal-key"}""", false, "X-Api-Key" },
        { Credential.AuthMethodApiKey, """{"method":"api_key","header":"X-Api-Key"}""", true, "X-Api-Key" },
        { Credential.AuthMethodToken, """{"method":"bearer","token":"inline-literal-token"}""", false, "Authorization" },
        { Credential.AuthMethodToken, """{"method":"bearer"}""", true, "Authorization" },
        // A token credential linked to a basic-auth config: basic sends a password, which the credential does not have.
        { Credential.AuthMethodToken, """{"method":"basic","username":"svc","password":"inline-pw"}""", false, "Authorization" },
        { Credential.AuthMethodPassword, """{"method":"basic","username":"svc","password":"inline-pw"}""", false, "Authorization" },
        { Credential.AuthMethodPassword, """{"method":"basic","username":"svc"}""", true, "Authorization" },
        { Credential.AuthMethodOAuth2, """{"method":"oauth2_client_credentials","client_secret":"inline-client-secret","token_url":"https://203.0.113.71/token"}""", false, "Authorization" },
        { Credential.AuthMethodOAuth2, """{"method":"oauth2_client_credentials","token_url":"https://203.0.113.71/token"}""", true, "Authorization" },
    };

    [Theory]
    [MemberData(nameof(LinkedCredentialCases))]
    public async Task A_linked_credential_taints_only_when_it_supplies_the_material_sent(
        string credentialMethod, string authConfig, bool supplies, string header)
    {
        await using var db = Kit.NewDb();
        var credentialId = Guid.NewGuid();
        db.Credentials.Add(new Credential
        {
            CredentialId = credentialId, Name = "noca-linked", AuthMethod = credentialMethod, Username = "svc", ClientId = "cid",
            EncryptedToken = Encoding.UTF8.GetBytes(Canary), EncryptedPassword = Encoding.UTF8.GetBytes(Canary),
            EncryptedClientSecret = Encoding.UTF8.GetBytes(Canary), ApiKeyHeader = "X-Api-Key", IsActive = true,
        });
        var integration = new IntegrationEntity
        {
            IntegrationId = Guid.NewGuid(), Name = "noca-linked", Slug = "noca-linked", Type = "generic", BaseUrl = "https://203.0.113.70",
            AuthCredentialId = credentialId, AuthConfig = authConfig, IsActive = true, Enabled = true, Origin = ConnectionOrigin.Legacy,
        };
        db.Integrations.Add(integration);
        await db.SaveChangesAsync();
        var user = new HardeningTestUser("admin");
        var protector = new Protector();
        var applier = new IntegrationAuthApplier(Resolver(db, protector, user, new CapturingTrace()), new RestRig.FixedOAuth(), db, protector,
            user, NullLogger<IntegrationAuthApplier>.Instance);

        using var scope = new SecretResolutionScope();
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://203.0.113.70/status");
        await applier.ApplyAsync(request, integration, default);

        Assert.Equal(supplies, scope.HasResolvedMaterial);
        Assert.Equal(supplies, protector.Decrypts > 0);
        Assert.True(request.Headers.Contains(header), $"no {header} header was sent");
        // What was sent: the credential's material only where it supplied it (an OAuth grant sends its own token).
        if (credentialMethod != Credential.AuthMethodOAuth2)
        {
            var sent = string.Join(",", request.Headers.GetValues(header));
            if (sent.StartsWith("Basic ", StringComparison.Ordinal)) sent = Encoding.UTF8.GetString(Convert.FromBase64String(sent["Basic ".Length..]));
            Assert.Equal(supplies, sent.Contains(Canary, StringComparison.Ordinal));
        }
    }

    // A password credential may have no username. With none from the integration's auth_config either, Basic sends no
    // Authorization header, so the linked password is not decrypted and does not withhold the step's output; with a
    // username (from the credential or the config) it is decrypted, sent and withholds it. Both an explicit basic
    // method and the method the credential implies (no auth_config) are checked, at the applier and through a workflow
    // step.
    [Theory]
    [InlineData(null, "{\"method\":\"basic\"}", false)]
    [InlineData(null, null, false)]
    [InlineData(null, "{\"method\":\"basic\",\"username\":\"svc\"}", true)]
    [InlineData("svc", "{\"method\":\"basic\"}", true)]
    [InlineData("svc", null, true)]
    public async Task A_linked_basic_password_is_used_only_with_a_username(string? credentialUsername, string? authConfig, bool sent)
    {
        await using var db = Kit.NewDb();
        var credentialId = Guid.NewGuid();
        var integrationId = Guid.NewGuid();
        db.Credentials.Add(new Credential
        {
            CredentialId = credentialId, Name = "noca-basic", AuthMethod = Credential.AuthMethodPassword, Username = credentialUsername,
            EncryptedPassword = Encoding.UTF8.GetBytes(Canary), IsActive = true,
        });
        var integration = new IntegrationEntity
        {
            IntegrationId = integrationId, Name = "noca-basic", Slug = "noca-basic", Type = "generic", BaseUrl = "https://203.0.113.90",
            AuthCredentialId = credentialId, AuthConfig = authConfig, IsActive = true, Enabled = true, Origin = ConnectionOrigin.Legacy,
        };
        db.Integrations.Add(integration);
        db.IntegrationActions.Add(new IntegrationAction
        {
            IntegrationActionId = Guid.NewGuid(), IntegrationId = integrationId, OperationId = "get_status",
            Name = "get-status", Method = "GET", Path = "/status", ReadOnly = true,
        });
        var snippet = new Snippet { SnippetId = Guid.NewGuid(), Name = "act", Slug = "act", Type = Snippet.TypeIntegrationAction };
        db.Snippets.Add(snippet);
        await db.SaveChangesAsync();
        var user = new HardeningTestUser("admin");

        // The applier on its own.
        var protector = new Protector();
        var applier = new IntegrationAuthApplier(Resolver(db, protector, user, new CapturingTrace()), new RestRig.FixedOAuth(), db, protector,
            user, NullLogger<IntegrationAuthApplier>.Instance);
        using (var scope = new SecretResolutionScope())
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://203.0.113.90/status");
            await applier.ApplyAsync(request, integration, default);
            Assert.Equal(sent, scope.HasResolvedMaterial);
            Assert.Equal(sent ? 1 : 0, protector.Decrypts);
            Assert.Equal(sent, request.Headers.Authorization is not null);
            if (sent)
                Assert.Contains(Canary, Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)));
        }

        // Through a workflow step with redact_output false: its output is withheld only when the password was sent.
        var stepProtector = new Protector();
        var secrets = Resolver(db, stepProtector, user, new CapturingTrace());
        var http = new EchoHttp { Reply = _ => "{\"status\":\"up\"}" };
        var handler = new IntegrationActionSnippetHandler(db,
            new IntegrationAuthApplier(secrets, new RestRig.FixedOAuth(), db, stepProtector, user, NullLogger<IntegrationAuthApplier>.Instance),
            secrets, new RedirectRefusalMappingTests.AllowAllGuard(), http, NullLogger<IntegrationActionSnippetHandler>.Instance);
        using var services = new ServiceCollection().BuildServiceProvider();
        var executor = new SnippetNodeExecutor(db, new OneHandler(handler), services,
            new VariableResolver(NullLogger<VariableResolver>.Instance), new WorkflowExecutionScope(), NullLogger<SnippetNodeExecutor>.Instance);

        var outcome = await executor.ExecuteAsync(new WorkflowNode("act", snippet.SnippetId.ToString(), "task",
            JsonOf("""{"integration":"noca-basic","action":"get-status","redact_output":false}""")), default);

        Assert.Equal(1, http.Calls);
        Assert.Equal(sent ? 1 : 0, stepProtector.Decrypts);
        Assert.Equal(sent, http.LastAuthorization is not null);
        Assert.Null(outcome.ErrorCode);
        if (sent) Assert.Equal("\"[redacted]\"", outcome.Output);
        else Assert.Contains("\"up\"", outcome.Output);
        AssertNoCanary(outcome.Output, "the step output");
    }

    // ═══ R4-SF5. the text cap, reached after masking ═══

    // A text body with the credential echoed after some prose and ordinary words after it, sized so that once the echo
    // is masked (as the handler masks a text past the cap before capping it) it is exactly `length` characters.
    [Theory]
    [InlineData(7_999)]
    [InlineData(8_000)]
    [InlineData(8_001)]
    public async Task Integration_action_text_cap_is_applied_after_masking(int length)
    {
        Assert.Equal(8_000, IntegrationActionSnippetHandler.MaxTextChars);
        string[] applied = ["Bearer " + Canary, Canary];
        string Body(string? auth)
        {
            var head = "upstream says you sent " + auth + " ";
            var maskedHead = SecretRedactor.RedactCut(head, applied);
            return head + string.Concat(Enumerable.Repeat("ordinary words ", length / 15 + 1))[..(length - maskedHead.Length)];
        }
        var expected = SecretRedactor.RedactCut(Body("Bearer " + Canary), applied);
        Assert.Equal(length, expected.Length);
        Assert.True(Body("Bearer " + Canary).Length > IntegrationActionSnippetHandler.MaxTextChars, "the raw text is past the cap");

        var run = await RunIntegrationActionAsync(Body, "text/plain");

        Assert.Equal("Bearer " + Canary, run.Http.LastAuthorization);
        var text = run.Result.Output.GetProperty("body").GetProperty("text").GetString()!;
        AssertNoCanaryStart(text, $"the text body ({length})");
        if (length <= IntegrationActionSnippetHandler.MaxTextChars)
        {
            Assert.Equal(expected, text);
            Assert.DoesNotContain(RestOperationExecutor.TruncatedMarker, text);
        }
        else
        {
            // Cut at the cap, then back past the word the cut went through: the ordinary text before it stays shown.
            Assert.EndsWith(RestOperationExecutor.TruncatedMarker, text);
            var kept = text[..^RestOperationExecutor.TruncatedMarker.Length];
            Assert.StartsWith(kept, expected[..IntegrationActionSnippetHandler.MaxTextChars], StringComparison.Ordinal);
            Assert.InRange(kept.Length, IntegrationActionSnippetHandler.MaxTextChars - 20, IntegrationActionSnippetHandler.MaxTextChars);
            Assert.Contains(SecretRedactor.Mask, kept);
        }
    }

    // ═══ R4-SF6. a linked-credential step's HTTP failure is withheld as output_redacted ═══

    private sealed class OneHandler(ISnippetHandler handler) : ISnippetHandlerRegistry
    {
        public IReadOnlyCollection<string> KnownTypes => [handler.Type];
        public ISnippetHandler? Resolve(string type, IServiceProvider services) => handler;
    }

    // Retry eligibility, which withholding keeps as each handler set it (docs/workflow-output-privacy.md):
    // integration_action and a rest_call to a raw URL mark a 429 and a 5xx retryable; a rest_call running a catalogued
    // operation only a 5xx. Eligibility is not a retry: the default policy makes one attempt.
    private sealed class StatusExecutor(int status) : IRestOperationExecutor
    {
        public int Calls;

        public Task<RestExecutionResult> ExecuteAsync(string operationId, JsonElement pathParams, JsonElement queryParams, JsonElement body,
            CancellationToken ct, string? source = null)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new RestExecutionResult { StatusCode = status, Body = JsonOf("{}"), Method = "GET" });
        }
    }

    [Theory]
    [InlineData(400, false, false)]
    [InlineData(429, false, true)]
    [InlineData(500, true, true)]
    [InlineData(503, true, true)]
    public async Task Rest_call_retry_eligibility_differs_for_catalogued_and_raw_requests(int status, bool catalogued, bool raw)
    {
        var operation = new StatusExecutor(status);
        var http = new EchoHttp { Status = (HttpStatusCode)status };
        var secrets = new RedirectRefusalMappingTests.PassthroughSecrets();
        var handler = new RestCallSnippetHandler(operation, new RedirectRefusalMappingTests.AllowAllGuard(), secrets, http);

        var byOperation = await handler.ExecuteAsync(Step("rest_call", """{"operation_id":"noca_get"}"""), default);
        var byUrl = await handler.ExecuteAsync(Step("rest_call", """{"url":"https://203.0.113.95/status","method":"GET"}"""), default);

        Assert.Equal(1, operation.Calls);
        Assert.Equal(1, http.Calls);
        Assert.Equal($"http_{status}", byOperation.ErrorCode);
        Assert.Equal($"http_{status}", byUrl.ErrorCode);
        Assert.Equal(catalogued, byOperation.Retryable);
        Assert.Equal(raw, byUrl.Retryable);
        // Withheld, each keeps the eligibility its handler set.
        Assert.Equal(catalogued, StepOutputPrivacy.Withhold(byOperation).Retryable);
        Assert.Equal(raw, StepOutputPrivacy.Withhold(byUrl).Retryable);
        Assert.Equal("output_redacted", StepOutputPrivacy.Withhold(byOperation).ErrorCode);
    }

    // The default retry policy makes one attempt, retryable or not.
    [Fact]
    public void A_retryable_failure_is_not_retried_under_the_default_policy() =>
        Assert.False(RetryPolicy.Parse(null).ShouldRetry(1, retryable: true, IdempotencyKind.Idempotent));

    [Theory]
    [InlineData(400, true)]
    [InlineData(429, true)]
    [InlineData(500, true)]
    [InlineData(400, false)]
    [InlineData(429, false)]
    [InlineData(500, false)]
    public async Task A_linked_credential_step_reports_its_http_failure_as_output_redacted(int status, bool linked)
    {
        await using var db = Kit.NewDb();
        var credentialId = Guid.NewGuid();
        var integrationId = Guid.NewGuid();
        db.Credentials.Add(new Credential
        {
            CredentialId = credentialId, Name = "noca-step-cred", AuthMethod = Credential.AuthMethodToken,
            EncryptedToken = Encoding.UTF8.GetBytes(Canary), IsActive = true,
        });
        db.Integrations.Add(new IntegrationEntity
        {
            IntegrationId = integrationId, Name = "noca-step", Slug = "noca-step", Type = "generic", BaseUrl = "https://203.0.113.80",
            AuthCredentialId = linked ? credentialId : null, AuthConfig = linked ? null : "{\"method\":\"none\"}",
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Legacy,
        });
        db.IntegrationActions.Add(new IntegrationAction
        {
            IntegrationActionId = Guid.NewGuid(), IntegrationId = integrationId, OperationId = "get_status",
            Name = "get-status", Method = "GET", Path = "/status", ReadOnly = true,
        });
        var snippet = new Snippet { SnippetId = Guid.NewGuid(), Name = "act", Slug = "act", Type = Snippet.TypeIntegrationAction };
        db.Snippets.Add(snippet);
        await db.SaveChangesAsync();
        var http = new EchoHttp { Status = (HttpStatusCode)status };
        var user = new HardeningTestUser("admin");
        var protector = new Protector();
        var secrets = Resolver(db, protector, user, new CapturingTrace());
        var applier = new IntegrationAuthApplier(secrets, new RestRig.FixedOAuth(), db, protector, user, NullLogger<IntegrationAuthApplier>.Instance);
        var handler = new IntegrationActionSnippetHandler(db, applier, secrets, new RedirectRefusalMappingTests.AllowAllGuard(), http,
            NullLogger<IntegrationActionSnippetHandler>.Instance);
        using var services = new ServiceCollection().BuildServiceProvider();
        var executor = new SnippetNodeExecutor(db, new OneHandler(handler), services,
            new VariableResolver(NullLogger<VariableResolver>.Instance), new WorkflowExecutionScope(), NullLogger<SnippetNodeExecutor>.Instance);

        var outcome = await executor.ExecuteAsync(new WorkflowNode("act", snippet.SnippetId.ToString(), "task",
            JsonOf("""{"integration":"noca-step","action":"get-status","redact_output":false}""")), default);

        Assert.Equal(NodeResult.Failed, outcome.Result);
        Assert.Equal(linked ? "output_redacted" : $"http_{status}", outcome.ErrorCode);
        // Whether it is retried is unchanged: a 429 or a 5xx is, a 400 is not.
        Assert.Equal(status != 400, outcome.Retryable);
        Assert.Equal(1, http.Calls);
        AssertNoCanary(JsonSerializer.Serialize(outcome), $"the step outcome ({status}, linked={linked})");
        if (linked) Assert.Equal("\"[redacted]\"", outcome.Output);
    }
}
