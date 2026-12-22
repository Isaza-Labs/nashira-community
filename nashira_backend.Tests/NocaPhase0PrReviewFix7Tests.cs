using System.Diagnostics;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using nashira_backend.Configuration;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Conversation;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.Loader;
using nashira_backend.Services.Ai.RestExecutor;
using nashira_backend.Services.Ai.Secrets;
using nashira_backend.Services.Ai.Specs;
using nashira_backend.Services.Ai.Tools;
using nashira_backend.Services.Ai.Tools.Handlers;
using nashira_backend.Services.Auth;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Integration;
using nashira_backend.Services.Security;
using nashira_backend.Services.Ssh;
using nashira_backend.Services.Worker.Handlers;
using static nashira_backend.Tests.NocaPhase0;
using IntegrationEntity = nashira_backend.Data.Models.Integration;
using Kit = nashira_backend.Tests.Security.Integrations.EnforcementTestKit;

namespace nashira_backend.Tests;

// NOCA Phase 0, PR review round 3: the tolerant read looks past comments between a name and its colon (B1); a run
// acting for others stays so in a subflow and in its self-API calls (B2, the subflow half in SubflowCallerAndPrivacyTests);
// a spec's auth_config meets one depth bound in every slot (SF1), holds at most a scheme word in its prefix (SF2) and is
// never cleared by a blank string (SF4); a base URL's query stays a query (SF3); the SSH policy reads shell and IOS
// spellings (SF5); integration_action masks what it sent and taints the step when a linked credential is used (SF6); a
// mixed-case reference is resolved as it is validated (SF7); device_connect's decrypt and environment refusals are final,
// and the gate's resolved-path write-only check is exercised on its own (SF8).
public partial class NocaPhase0PrReviewFixTests
{
    // ═══ R3-B1. a comment between a name and its colon ═══

    // Syntax-broken (the "{!"), so the strict reader stops at once and the tolerant read decides; each holds a refused
    // name whose colon is behind a // or /* */ comment.
    public static TheoryData<string, string> CommentBeforeColonHeads() => new()
    {
        { "password, block comment", "{! {\"password\"/*c*/:\"" + ShortValue + "\"}" },
        { "escaped password, spaced block comment", "{! {\"pa\\u0073sword\" /* c */ : \"" + ShortValue + "\"}" },
        { "auth_config, line comment", "{! {\"auth_config\" // the auth\n:{\"value\":\"" + ShortValue + "\"}}" },
        { "headers, two comments", "{! {\"headers\"/*a*//*b*/\n:{\"X-K\":\"" + ShortValue + "\"}}" },
    };

    [Theory]
    [MemberData(nameof(CommentBeforeColonHeads))]
    public void Loose_read_finds_a_name_behind_a_comment(string how, string head) =>
        Assert.True(Loose(head) == ArgScreening.LooseRead.Material, how);

    // Past the size limit (a megabyte of spaces after the head): refused by screening, withheld from every record and
    // from the approval card.
    [Theory]
    [MemberData(nameof(CommentBeforeColonHeads))]
    public void Oversize_comment_before_colon_material_is_withheld_everywhere(string how, string head)
    {
        var doc = Oversize(head);
        Assert.Equal(ArgScreening.Embedded.PastLimits, ArgScreening.InspectEmbeddedJson(doc, 2, out _));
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

    // Small (a few hundred bytes) but deep: the string sits at depth 63 of the tool call's arguments, so its document's
    // root is at 64 and the refused name at 65, past the depth budget. Screening refuses it for the depth; every record
    // withholds it.
    [Theory]
    [MemberData(nameof(CommentBeforeColonHeads))]
    public void Deep_comment_before_colon_material_is_withheld_everywhere(string how, string head)
    {
        var args = JsonOf(NestedObjects(63, JsonSerializer.Serialize(head)));
        Assert.InRange(args.GetRawText().Length, 300, 600);
        var verdict = ArgScreening.Check(args, null, ToolRiskTier.Write, "api.example.test");
        Assert.True(verdict.Refuse, how);
        Assert.Equal("past_limits", verdict.Category);
        foreach (var tool in new[] { "execute_operation", "git_write_file" })
            foreach (var (where, text) in RecordedSurfaces(args, tool))
                AssertNoCanary(text, $"{where} ({tool}, {how})");
        Assert.Contains(ToolTelemetry.RedactedMarker, ToolTelemetry.RedactedArguments(args).GetRawText());
        if (ArgsPreview.TryForApproval(args, out var preview)) AssertNoCanary(preview, $"the approval preview ({how})");
    }

    // Positive controls: an ordinary name behind a comment, and a large commented document, are read through and shown
    // as written; a block comment left open after a name is not a finished read.
    [Fact]
    public void Ordinary_names_behind_comments_stay_text()
    {
        Assert.Equal(ArgScreening.LooseRead.Clean, Loose("{! {\"name\" /* the device */ : \"edge-1\", \"site\" // where\n:\"dc-1\"}"));
        var many = "{! [" + string.Concat(Enumerable.Repeat("{\"name\"/*c*/:\"edge-1\"},", 30_000)) + "]";
        Assert.Equal(ArgScreening.LooseRead.Clean, Loose(many));
        var doc = Oversize("{! {\"name\"/*c*/:\"edge-1\"}");
        var args = JsonSerializer.SerializeToElement(new { path = "notes.json", content = doc });
        Assert.Equal(doc, ToolTelemetry.RedactedArguments(args).GetProperty("content").GetString());
        Assert.NotEqual(ArgScreening.LooseRead.Clean, Loose("{! {\"name\" /* left open : \"edge-1\"}"));
    }

    // Text built so that every quoted run looks past the same long comment: the read stays linear (its budget runs
    // out) and what it could not finish is withheld, not taken for clean.
    [Fact]
    public void Loose_read_over_adversarial_comments_is_bounded_and_fails_closed()
    {
        var text = "{! " + string.Concat(Enumerable.Repeat("\"/*", 200_000)) + "*/ }";
        var sw = Stopwatch.StartNew();
        var read = Loose(text);
        sw.Stop();
        Assert.NotEqual(ArgScreening.LooseRead.Clean, read);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"took {sw.Elapsed}");
    }

    // ═══ R3-SF1. material and ordinary leaves meet the spec walker's depth bound at the same level ═══

    // auth_config's root at 2, "x" at 3, the innermost object at 3 + levels and its member's value at 4 + levels: a
    // leaf at 63 (59 levels) is read, one at 64 (60 levels) refused, whether the member is a material slot or not.
    [Theory]
    [InlineData(59, false)]
    [InlineData(60, true)]
    public void Spec_auth_config_material_and_ordinary_leaves_share_the_depth_bound(int levels, bool refused)
    {
        var material = "{\"type\":\"header\",\"x\":" + NestedObjects(levels, "{\"password\":\"" + Ref + "\"}") + "}";
        var ordinary = "{\"type\":\"header\",\"x\":" + NestedObjects(levels, "{\"name\":\"edge-1\"}") + "}";
        foreach (var (how, authConfig) in new[] { ("material", material), ("ordinary", ordinary) })
        {
            Assert.True(refused == ArgScreening.SpecAuthConfigCarriesMaterial(authConfig), how);
            var args = JsonSerializer.SerializeToElement(new { api = "noca-new", auth_config = authConfig });
            Assert.True(refused == CreateSpecHandler.ScreenAuthAndBaseUrl(args) is not null, how);
        }
        var ordinaryArgs = JsonSerializer.SerializeToElement(new { api = "noca-new", auth_config = ordinary });
        Assert.Equal(refused, ArgScreening.Check(ordinaryArgs, null, ToolRiskTier.Write, "api.example.test").Refuse);
    }

    // ═══ R3-SF2. a token auth prefix holds nothing or one scheme word ═══

    // One word of letters, digits and hyphens (up to 32 characters) is the scheme-word form, as before a reference in
    // a value slot, and is kept; anything else is not.
    public static TheoryData<string, string> MaterialPrefixes() => new()
    {
        { "a literal with an underscore", "\"pw_" + Canary + "\"" },
        { "a scheme word and a literal", "\"Token " + ShortValue + "\"" },
        { "a literal and a colon", "\"" + ShortValue + ":\"" },
        { "a word past 32 characters", "\"" + ShortValue + "-and-more-of-it\"" },
        { "a reference", "\"" + Ref + "\"" },
        { "two words", "\"Token Bearer\"" },
        { "a number", "12345" },
        { "an object", "{\"a\":\"" + ShortValue + "\"}" },
    };

    private static string TokenAuthConfig(string prefixJson) =>
        "{\"header\":\"Authorization\",\"prefix\":" + prefixJson + ",\"value\":\"" + Ref + "\"}";

    [Theory]
    [MemberData(nameof(MaterialPrefixes))]
    public async Task Spec_tools_refuse_a_prefix_that_is_not_one_scheme_word(string how, string prefixJson)
    {
        var authConfig = TokenAuthConfig(prefixJson);
        Assert.True(ArgScreening.SpecAuthConfigCarriesMaterial(authConfig), how);

        await using var db = Kit.NewDb();
        var admin = new HardeningTestUser("admin");
        db.AiApiSpecs.Add(new AiApiSpec
        {
            AiApiSpecId = Guid.NewGuid(), Api = "noca-spec", Content = MinimalSpec, OperationCount = 1, AuthType = "token",
            AuthConfig = "{\"header\":\"Authorization\"}", IsActive = true,
        });
        await db.SaveChangesAsync();
        var create = await new CreateSpecHandler(db, admin, new NoSpecs(), new TemplateSecurityValidator(), new CountingRecorder())
            .ExecuteAsync(JsonSerializer.SerializeToElement(new { api = "noca-new", content = MinimalSpec, auth_type = "token", auth_config = authConfig }), default);
        var update = await new UpdateSpecHandler(db, admin, new NoSpecs(), new TemplateSecurityValidator(), new CountingRecorder())
            .ExecuteAsync(JsonSerializer.SerializeToElement(new { api = "noca-spec", auth_config = authConfig }), default);
        foreach (var (tool, result) in new[] { ("create_spec", create), ("update_spec", update) })
        {
            Assert.Equal(ToolCallRefusal.ScreenRefused, result.GetProperty("error_code").GetString());
            AssertNoCanary(result.GetRawText(), $"the {tool} result ({how})");
        }
        db.ChangeTracker.Clear();
        var stored = Assert.Single(await db.AiApiSpecs.AsNoTracking().ToListAsync());
        Assert.Equal("{\"header\":\"Authorization\"}", stored.AuthConfig);
    }

    // The same prefix in an auth_config a self-API write carries (execute_operation), as an object and as a JSON
    // string: refused by screening, and withheld from every record.
    [Theory]
    [MemberData(nameof(MaterialPrefixes))]
    public void Execute_operation_auth_config_prefix_is_refused_and_redacted(string how, string prefixJson)
    {
        var inner = "{\"type\":\"token\",\"prefix\":" + prefixJson + "}";
        foreach (var body in new[]
                 {
                     "{\"auth_config\":" + inner + ",\"name\":\"nb\"}",
                     "{\"auth_config\":" + JsonSerializer.Serialize(inner) + ",\"name\":\"nb\"}",
                 })
        {
            Assert.True(Refused(body), $"{how}: {body}");
            var args = JsonOf("{\"body\":" + body + "}");
            foreach (var (where, text) in RecordedSurfaces(args))
                AssertNoCanary(text, $"{where} ({how})");
            AssertNoCanary(ToolTelemetry.RedactedArguments(args).GetRawText(), $"the displayed arguments ({how})");
        }
        // A spec tool's arguments in the records: the prefix is withheld there too.
        var specArgs = JsonSerializer.SerializeToElement(new { api = "noca-new", auth_type = "token", auth_config = TokenAuthConfig(prefixJson) });
        foreach (var (where, text) in RecordedSurfaces(specArgs, "create_spec"))
            AssertNoCanary(text, $"{where} (create_spec, {how})");
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"\"")]
    [InlineData("\"   \"")]
    [InlineData("\"Token \"")]
    [InlineData("\"Bearer\"")]
    [InlineData("\"X-Scheme-1\"")]
    public async Task A_blank_or_single_scheme_word_prefix_is_kept(string prefixJson)
    {
        var authConfig = TokenAuthConfig(prefixJson);
        Assert.False(ArgScreening.SpecAuthConfigCarriesMaterial(authConfig), prefixJson);
        Assert.False(Refused("{\"auth_config\":{\"type\":\"token\",\"prefix\":" + prefixJson + "},\"name\":\"nb\"}"), prefixJson);

        await using var db = Kit.NewDb();
        var created = await new CreateSpecHandler(db, new HardeningTestUser("admin"), new NoSpecs(), new TemplateSecurityValidator(), new CountingRecorder())
            .ExecuteAsync(JsonSerializer.SerializeToElement(new { api = "noca-new", content = MinimalSpec, auth_type = "token", auth_config = authConfig }), default);
        Assert.False(created.TryGetProperty("error", out _), created.GetRawText());
        Assert.Equal(authConfig, (await db.AiApiSpecs.AsNoTracking().SingleAsync()).AuthConfig);

        // The records keep a scheme word as written.
        if (prefixJson.Contains("Token", StringComparison.Ordinal))
        {
            var args = JsonOf("{\"body\":{\"auth_config\":{\"type\":\"token\",\"prefix\":" + prefixJson + "},\"name\":\"nb\"}}");
            Assert.Equal("Token ", ToolTelemetry.RedactedArguments(args).GetProperty("body").GetProperty("auth_config").GetProperty("prefix").GetString());
        }
    }

    // ═══ R3-SF3. a base URL's query stays a query ═══

    [Theory]
    [InlineData("https://api.example.test/v1?api_key=example", "/status", null, "https://api.example.test/v1/status?api_key=example")]
    [InlineData("https://api.example.test/v1/?api_key=example", "status", "limit=5", "https://api.example.test/v1/status?api_key=example&limit=5")]
    [InlineData("https://api.example.test/v1", "/status?x=1", "limit=5", "https://api.example.test/v1/status?x=1&limit=5")]
    [InlineData("https://api.example.test/v1?a=1&", "/status", null, "https://api.example.test/v1/status?a=1")]
    [InlineData("https://api.example.test/v1#part", "/status", null, "https://api.example.test/v1/status")]
    [InlineData("https://api.example.test", "/status", "limit=5", "https://api.example.test/status?limit=5")]
    [InlineData("https://api.example.test/", "/status", null, "https://api.example.test/status")]
    public void Combine_url_composes_path_and_query_independently(string baseUrl, string path, string? query, string expected)
    {
        var q = query is null ? [] : new List<KeyValuePair<string, string>> { new(query.Split('=')[0], query.Split('=')[1]) };
        Assert.Equal(expected, RestOperationExecutor.CombineUrl(baseUrl, path, q));
    }

    private static Dictionary<string, string> QueryOf(Uri uri) =>
        uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p.Length > 1 ? p[1] : string.Empty));

    [Fact]
    public async Task Executor_sends_the_operation_path_after_the_base_path_and_keeps_the_base_query()
    {
        using var rig = new RestRig(baseUrl: "https://203.0.113.20/v1?api_key=example", authType: "none", authConfig: "{}");

        var result = await rig.Executor().ExecuteAsync("noca_get", Empty, JsonOf("{\"limit\":\"5\"}"), default, default);

        Assert.True(result.Success, result.Error);
        var sent = rig.Http.LastRequestUri!;
        Assert.Equal("/v1/echo", sent.AbsolutePath);
        var query = QueryOf(sent);
        Assert.Equal(2, query.Count);
        Assert.Equal("example", query["api_key"]);
        Assert.Equal("5", query["limit"]);
    }

    [Fact]
    public async Task Executor_keeps_a_secret_reference_in_the_base_query_as_a_query_parameter()
    {
        using var rig = new RestRig(baseUrl: "https://203.0.113.20/v1?api_key=${secret:secret:noca-canary:value}", authType: "none", authConfig: "{}");

        var result = await rig.Executor().ExecuteAsync("noca_get", Empty, Empty, default, default);

        Assert.True(result.Success, result.Error);
        var sent = rig.Http.LastRequestUri!;
        Assert.Equal("/v1/echo", sent.AbsolutePath);
        Assert.Equal(Canary, QueryOf(sent)["api_key"]);
        AssertNoCanary(result.Body.GetRawText(), "the response body");
        AssertNoCanary(JsonSerializer.Serialize(result.Headers), "the response headers");
    }

    // ═══ R3-SF4. a blank auth_config never clears the stored one ═══

    private const string StoredAuth = "{\"header\":\"X-K\",\"value\":\"" + Ref + "\"}";

    [Theory]
    [InlineData("omitted", false)]
    [InlineData("null", false)]
    [InlineData("empty", true)]
    [InlineData("whitespace", true)]
    [InlineData("line breaks", true)]
    public async Task Update_spec_keeps_the_stored_auth_config_unless_given_an_object(string form, bool refused)
    {
        await using var db = Kit.NewDb();
        db.AiApiSpecs.Add(new AiApiSpec
        {
            AiApiSpecId = Guid.NewGuid(), Api = "noca-spec", Content = MinimalSpec, OperationCount = 1, AuthType = "header",
            AuthConfig = StoredAuth, IsActive = true, VerifySsl = true,
        });
        await db.SaveChangesAsync();
        var args = new Dictionary<string, object?> { ["api"] = "noca-spec", ["verify_ssl"] = false };
        if (form != "omitted")
            args["auth_config"] = form switch { "null" => null, "empty" => "", "whitespace" => "   ", _ => "\n\t " };

        var result = await new UpdateSpecHandler(db, new HardeningTestUser("admin"), new NoSpecs(), new TemplateSecurityValidator(), new CountingRecorder())
            .ExecuteAsync(JsonSerializer.SerializeToElement(args), default);

        db.ChangeTracker.Clear();
        var stored = await db.AiApiSpecs.AsNoTracking().SingleAsync();
        Assert.Equal(StoredAuth, stored.AuthConfig);
        if (refused)
        {
            Assert.Equal(ToolCallRefusal.ScreenRefused, result.GetProperty("error_code").GetString());
            Assert.True(stored.VerifySsl, "a refused update changes nothing");
        }
        else
        {
            Assert.False(result.TryGetProperty("error", out _), result.GetRawText());
            Assert.False(stored.VerifySsl);
        }
    }

    [Theory]
    [InlineData("omitted", false)]
    [InlineData("null", false)]
    [InlineData("empty", true)]
    [InlineData("whitespace", true)]
    public async Task Create_spec_refuses_a_blank_auth_config(string form, bool refused)
    {
        await using var db = Kit.NewDb();
        var args = new Dictionary<string, object?> { ["api"] = "noca-new", ["content"] = MinimalSpec, ["auth_type"] = "none" };
        if (form != "omitted") args["auth_config"] = form switch { "null" => null, "empty" => "", _ => "   " };

        var result = await new CreateSpecHandler(db, new HardeningTestUser("admin"), new NoSpecs(), new TemplateSecurityValidator(), new CountingRecorder())
            .ExecuteAsync(JsonSerializer.SerializeToElement(args), default);

        if (refused)
        {
            Assert.Equal(ToolCallRefusal.ScreenRefused, result.GetProperty("error_code").GetString());
            Assert.Empty(await db.AiApiSpecs.AsNoTracking().ToListAsync());
        }
        else
        {
            Assert.False(result.TryGetProperty("error", out _), result.GetRawText());
            Assert.Null((await db.AiApiSpecs.AsNoTracking().SingleAsync()).AuthConfig);
        }
        Assert.False(ArgScreening.SpecAuthConfigCarriesMaterial(null));
    }

    // ═══ R3-SF5. shell and IOS spellings of a destructive command ═══

    private static IEnumerable<(string How, string Command)> ShellAndIosBypasses()
    {
        yield return ("a line continuation", "rel\\\noad");
        yield return ("a CRLF line continuation", "del\\\r\nete flash:vlan.dat");
        yield return ("a continuation after a read", "show version\nre\\\nload");
        yield return ("wr er", "wr er");
        yield return ("wri era", "wri era");
        yield return ("write er", "write er");
        yield return ("del", "del flash:vlan.dat");
        yield return ("dele", "dele /force flash:vlan.dat");
        yield return ("era", "era startup-config");
        yield return ("form", "form flash:");
        yield return ("relo", "relo");
        yield return ("relo in", "relo in 5");
        yield return ("a standalone &", "show version & delete flash:vlan.dat");
        yield return ("& without spaces", "show clock&delete flash:vlan.dat");
        yield return ("$()", "show version $(delete flash:vlan.dat)");
        yield return ("backticks", "show version `delete flash:vlan.dat`");
        yield return ("run", "run delete /force flash:vlan.dat");
        yield return ("sudo", "sudo format flash:");
        yield return ("mixed prefixes", "do run sudo delete flash:vlan.dat");
        yield return ("quotes inside a word", "de'le'te flash:vlan.dat");
        yield return ("a backslash inside a word", "de\\lete flash:vlan.dat");
    }

    private static readonly string[] ReadControls =
    [
        "show version",
        "show running-config | include hostname",
        "show ip interface brief",
        "show logging | include link",
        "show run | include \"description uplink\"",
        "sh ver",
        "display current-configuration",
        "show interfaces status",
        "dir flash:",
        "show ip route 198.51.100.0",
        "do show ip interface brief",
        "show clock",
    ];

    [Fact]
    public void Ssh_policy_classifies_shell_and_ios_spellings_as_destructive()
    {
        var policy = RealSshPolicy();
        foreach (var (how, command) in ShellAndIosBypasses())
        {
            Assert.True(policy.Classify(command) == SshCommandPolicy.Destructive, how);
            Assert.False(policy.Evaluate([command]).Allowed, how);
        }
        foreach (var command in ReadControls)
            Assert.True(policy.Classify(command) == SshCommandPolicy.Read, command);
        Assert.True(policy.Evaluate(ReadControls).Allowed);
        // Mutations stay mutations (allowed), not destructive.
        foreach (var command in new[] { "configure terminal", "wr", "write memory", "copy running-config startup-config" })
            Assert.True(policy.Classify(command) == SshCommandPolicy.Mutation, command);
        // A background job and a redirection around reads: allowed, not destructive. (Its "&" in "2>&1" is part of the
        // redirection, not a separator, since R6-SF2; it used to leave a stray "1" command that read as a mutation.)
        Assert.NotEqual(SshCommandPolicy.Destructive, policy.Classify("show version & show clock 2>&1"));
        Assert.True(policy.Evaluate(["show version & show clock 2>&1"]).Allowed);
    }

    [Fact]
    public async Task Ssh_step_and_device_connect_refuse_shell_and_ios_spellings()
    {
        foreach (var (how, command) in ShellAndIosBypasses())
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

    [Fact]
    public async Task Ssh_step_and_device_connect_still_run_read_commands()
    {
        using var rig = new DeviceRig();
        var (handler, sshRunner) = rig.Ssh();
        var step = await handler.ExecuteAsync(Step("ssh", JsonSerializer.Serialize(new { device = "edge-1", commands = ReadControls })), default);
        Assert.True(step.Success, step.Error);
        Assert.Equal(1, sshRunner.Calls);

        var (tool, connectRunner) = rig.DeviceConnect();
        var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { device = "edge-1", commands = ReadControls }), default);
        Assert.False(result.TryGetProperty("error_code", out _), result.GetRawText());
        Assert.Equal(1, connectRunner.Calls);
    }

    // ═══ R3-SF6. integration_action masks what it sent; a linked credential taints the step ═══

    private sealed record ActionRun(Services.Worker.SnippetResult Result, bool Tainted, EchoHttp Http);

    // A legacy integration whose token credential (linked, not inline) is the canary, and one catalogued GET action.
    // The production auth applier attaches it; the upstream echoes the request.
    private static async Task<ActionRun> RunIntegrationActionAsync(Func<string?, string>? reply = null, string mediaType = "application/json",
        System.Net.HttpStatusCode status = System.Net.HttpStatusCode.OK)
    {
        await using var db = Kit.NewDb();
        var credentialId = Guid.NewGuid();
        var integrationId = Guid.NewGuid();
        db.Credentials.Add(new Credential
        {
            CredentialId = credentialId, Name = "noca-action-cred", AuthMethod = Credential.AuthMethodToken,
            EncryptedToken = Encoding.UTF8.GetBytes(Canary), IsActive = true,
        });
        db.Integrations.Add(new IntegrationEntity
        {
            IntegrationId = integrationId, Name = "noca-action", Slug = "noca-action", Type = "generic",
            BaseUrl = "https://203.0.113.40", AuthCredentialId = credentialId, IsActive = true, Enabled = true,
            Origin = ConnectionOrigin.Legacy,
        });
        db.IntegrationActions.Add(new IntegrationAction
        {
            IntegrationActionId = Guid.NewGuid(), IntegrationId = integrationId, OperationId = "get_status",
            Name = "get-status", Method = "GET", Path = "/status", ReadOnly = true,
        });
        await db.SaveChangesAsync();
        var http = new EchoHttp { Reply = reply, ReplyMediaType = mediaType, Status = status };
        var user = new HardeningTestUser("admin");
        var protector = new Protector();
        var secrets = Resolver(db, protector, user, new CapturingTrace());
        var applier = new IntegrationAuthApplier(secrets, new RestRig.FixedOAuth(), db, protector, user, NullLogger<IntegrationAuthApplier>.Instance);
        var handler = new IntegrationActionSnippetHandler(db, applier, secrets, new RedirectRefusalMappingTests.AllowAllGuard(), http,
            NullLogger<IntegrationActionSnippetHandler>.Instance);

        using var scope = new SecretResolutionScope();
        var result = await handler.ExecuteAsync(
            RedirectRefusalMappingTests.Request(Snippet.TypeIntegrationAction, new { integration = "noca-action", action = "get-status" }), default);
        return new ActionRun(result, scope.HasResolvedMaterial, http);
    }

    private static void AssertNoCanaryStart(string text, string where)
    {
        AssertNoCanary(text, where);
        Assert.False(text.Contains(Canary[..6], StringComparison.Ordinal), $"the start of the canary survived in {where}");
    }

    [Fact]
    public async Task Integration_action_masks_the_linked_credential_in_a_full_response_and_taints_the_step()
    {
        var run = await RunIntegrationActionAsync();

        Assert.True(run.Result.Success, run.Result.Error);
        Assert.Equal("Bearer " + Canary, run.Http.LastAuthorization); // it was sent (a token credential's default method)
        var output = run.Result.Output.GetRawText();
        AssertNoCanaryStart(output, "the integration_action output (body and headers)");
        Assert.Contains(SecretRedactor.Mask, output);
        Assert.True(run.Tainted, "a step that sent a linked credential's stored material is tainted");
    }

    public static TheoryData<string> TruncatedReplies() => new()
    {
        "echo first",
        "cut through the echo",
        "text past the text cap",
    };

    // A body past the read cap that echoes the credential whole before the cut, or that the cut goes through; and a
    // text body past the shown-text cap that does the same. The padding of a cut-through fixture is derived from the
    // text around it and the authorization it echoes, so the cut lands inside the canary (checked on its own first).
    [Theory]
    [MemberData(nameof(TruncatedReplies))]
    public async Task Integration_action_masks_the_linked_credential_in_a_truncated_response(string how)
    {
        var cap = ResultScreening.MaxResultChars;
        var textCap = IntegrationActionSnippetHandler.MaxTextChars;
        var (reply, media, cut) = how switch
        {
            "echo first" => ((Func<string?, string>)(auth => "{\"echo\":\"" + auth + "\",\"pad\":\"" + new string('x', cap) + "\"}"),
                "application/json", (int?)null),
            // Cut at the read cap (bytes; the body is ASCII).
            "cut through the echo" => (auth => PaddedToCutInsideCanary("{\"pad\":\"", 'x', "\",\"echo\":\"", auth, "\"}", cap),
                "application/json", cap),
            // Within the read cap, cut at the shown-text cap (characters), inside the second echo as sent; ordinary text
            // follows it, so the text is still past the cap once both echoes are masked (R4-SF5) and the cap cuts it.
            // (Prose before the first echo: a text that starts with the masked echo starts with "[", and the cut-back
            // reads such a text as JSON, which it is not, and withholds it whole.)
            _ => (auth => PaddedToCutInsideCanary("upstream says you sent " + auth + " ", 'l', " ", auth, TextCapTail, textCap), "text/plain", textCap),
        };

        if (cut is { } at)
        {
            // The precondition, on the body the upstream sends for the authorization the request carries.
            var body = reply("Bearer " + Canary);
            var canaryAt = body.LastIndexOf(Canary, StringComparison.Ordinal);
            Assert.True(canaryAt >= 0 && canaryAt + 6 <= at && at < canaryAt + Canary.Length,
                $"the cut at {at} is not inside the canary at {canaryAt} ({how})");
            Assert.Equal(body.Length, Encoding.UTF8.GetByteCount(body)); // ASCII: a character offset is a byte offset
            Assert.True(body.Length > at, $"the body is not cut ({how})");
            if (media == "text/plain")
            {
                Assert.True(body.Length <= cap, "the text fixture is within the read cap");
                // Masked as the handler masks it before the cap: still past the cap, so the cut-back is what runs.
                Assert.True(SecretRedactor.RedactCut(body, ["Bearer " + Canary, Canary]).Length > textCap,
                    "the masked text fixture is not past the text cap");
            }
        }

        var run = await RunIntegrationActionAsync(reply, media);

        Assert.Equal("Bearer " + Canary, run.Http.LastAuthorization);
        AssertNoCanaryStart(run.Result.Output.GetRawText(), $"the integration_action output ({how})");
        Assert.True(run.Tainted);
        if (media == "text/plain")
        {
            var text = run.Result.Output.GetProperty("body").GetProperty("text").GetString()!;
            Assert.EndsWith(RestOperationExecutor.TruncatedMarker, text);
            Assert.True(text.Length - RestOperationExecutor.TruncatedMarker.Length <= textCap, $"{text.Length} characters shown");
            Assert.Contains(SecretRedactor.Mask, text);
        }
    }

    // Ordinary text after the second echo: what keeps the masked text past the cap.
    private static readonly string TextCapTail = " " + string.Concat(Enumerable.Repeat("ordinary-tail ", 20));

    // head + padding + between + auth + tail, the padding sized so that offset `cut` falls in the middle of the canary
    // inside `auth` (the last canary of the text when head holds one too).
    private static string PaddedToCutInsideCanary(string head, char fill, string between, string? auth, string tail, int cut)
    {
        auth ??= string.Empty;
        var inAuth = auth.IndexOf(Canary, StringComparison.Ordinal);
        var pad = cut - head.Length - between.Length - Math.Max(inAuth, 0) - Canary.Length / 2;
        return head + new string(fill, Math.Max(pad, 0)) + between + auth + tail;
    }

    // The applier on its own: a linked credential taints the execution it is applied in; an integration with no
    // credential and nothing stored in its auth_config does not (the control).
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Integration_auth_applier_taints_only_when_a_linked_credential_is_applied(bool linked)
    {
        await using var db = Kit.NewDb();
        var credentialId = Guid.NewGuid();
        db.Credentials.Add(new Credential
        {
            CredentialId = credentialId, Name = "noca-applier-cred", AuthMethod = Credential.AuthMethodApiKey,
            EncryptedToken = Encoding.UTF8.GetBytes(Canary), ApiKeyHeader = "X-Api-Key", IsActive = true,
        });
        var integration = new IntegrationEntity
        {
            IntegrationId = Guid.NewGuid(), Name = "noca-applier", Slug = "noca-applier", Type = "generic",
            BaseUrl = "https://203.0.113.41", AuthCredentialId = linked ? credentialId : null, IsActive = true, Enabled = true,
            Origin = ConnectionOrigin.Legacy, AuthConfig = linked ? null : "{\"method\":\"none\"}",
        };
        db.Integrations.Add(integration);
        await db.SaveChangesAsync();
        var user = new HardeningTestUser("admin");
        var protector = new Protector();
        var applier = new IntegrationAuthApplier(Resolver(db, protector, user, new CapturingTrace()), new RestRig.FixedOAuth(), db, protector,
            user, NullLogger<IntegrationAuthApplier>.Instance);

        using var scope = new SecretResolutionScope();
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://203.0.113.41/status");
        await applier.ApplyAsync(request, integration, default);

        Assert.Equal(linked, scope.HasResolvedMaterial);
        Assert.Equal(linked, AppliedAuthMaterial.Of(request).Contains(Canary));
    }

    // ═══ R3-SF7. a mixed-case reference is resolved as it is validated ═══

    [Theory]
    [InlineData("${SECRET:secret:noca-canary:value}")]
    [InlineData("${Secret:SECRET:noca-canary:value}")]
    public async Task A_mixed_case_reference_is_validated_and_resolved_alike(string reference)
    {
        var authConfig = "{\"value\":\"" + reference + "\"}";
        // Validation accepts it as a reference ...
        Assert.False(ArgScreening.SpecAuthConfigCarriesMaterial(authConfig));
        Assert.Single(SecretResolver.References(reference));
        Assert.True(SecretResolver.IsSecretReference(reference));
        // ... and the executor resolves it: the credential is sent, never the marker, and masked in the echo.
        using var rig = new RestRig(authType: "bearer", authConfig: authConfig);

        var result = await rig.Executor().ExecuteAsync("noca_get", Empty, Empty, default, default);

        Assert.True(result.Success, result.Error);
        Assert.Equal("Bearer " + Canary, rig.Http.LastAuthorization);
        Assert.DoesNotContain("${", rig.Http.LastAuthorization);
        AssertNoCanary(result.Body.GetRawText(), "the response body");
        AssertNoCanary(JsonSerializer.Serialize(result.Headers), "the response headers");
        // The resolver on its own: the substitution of a mixed-case marker, in text.
        Assert.Equal("k=" + Canary, await rig.Secrets.SubstituteAsync("k=" + reference, default));
    }

    // ═══ R3-SF8. device_connect: decrypt and environment refusals are final ═══

    [Fact]
    public void Decrypt_failed_and_environment_denied_are_final_codes()
    {
        Assert.True(ToolFailure.IsFinalCode(SshSnippetHandler.DecryptFailedCode));
        Assert.True(ToolFailure.IsFinalCode(SshSnippetHandler.EnvironmentDeniedCode));
    }

    [Fact]
    public async Task Device_connect_decrypt_failed_is_coded_final_and_never_corrected()
    {
        using var rig = new DeviceRig();
        rig.Protector.OnDecrypt = () => throw new System.Security.Cryptography.CryptographicException("the key ring was rotated");
        var (tool, runner) = rig.DeviceConnect();
        var learnings = new CountingLearnings();
        var d = new NocaPhase0RegressionTests.DispatchRig(tool, learnings: learnings);

        var output = await d.Dispatcher.DispatchAsync("device_connect", JsonOf("""{"device":"edge-1","commands":["show version"]}"""), default);

        Assert.False(output.Success);
        Assert.Equal(SshSnippetHandler.DecryptFailedCode, output.Result.GetProperty("error_code").GetString());
        Assert.Equal(0, learnings.Finds);
        Assert.Equal(0, runner.Calls);
        AssertNoCanary(output.Result.GetRawText(), "the decrypt failure");
    }

    [Fact]
    public async Task Device_connect_environment_denied_is_coded_final_and_never_corrected()
    {
        using var rig = new DeviceRig();
        var scope = new Services.Workflow.WorkflowExecutionScope();
        using var _ = scope.Enter(Data.Models.Workflow.EnvQa); // edge-1 does not allow qa
        var runner = new EchoRunner();
        var tool = new DeviceConnectHandler(rig.Db(), new HardeningTestUser("admin"), rig.Protector, runner, RealSshPolicy(), scope,
            NullLogger<DeviceConnectHandler>.Instance);
        var learnings = new CountingLearnings();
        var d = new NocaPhase0RegressionTests.DispatchRig(tool, learnings: learnings);

        var output = await d.Dispatcher.DispatchAsync("device_connect", JsonOf("""{"device":"edge-1","commands":["show version"]}"""), default);

        Assert.False(output.Success);
        Assert.Equal(SshSnippetHandler.EnvironmentDeniedCode, output.Result.GetProperty("error_code").GetString());
        Assert.Equal(0, learnings.Finds);
        Assert.Equal(0, runner.Calls);
        Assert.Equal(0, rig.Protector.Decrypts);
    }

    // The gate's resolved-path check on its own: an operation whose template (POST /api/{collection}) has no write-only
    // field, filled in to the self-API's secret store (POST /api/secrets). Only the resolved URL names the write-only
    // "value", so only ForResolvedUrl can refuse it before an approval is minted. Another collection is approvable.
    [Theory]
    [InlineData("secrets", true)]
    [InlineData("notes", false)]
    public async Task Hub_self_api_write_only_value_on_a_parameterized_path_is_refused_by_the_resolved_url(string collection, bool refused)
    {
        const string template = "/api/{collection}";
        Assert.Empty(WriteOnlyFields.For("POST", template));
        Assert.Contains("value", WriteOnlyFields.ForResolvedUrl("POST", "/api/secrets"));

        await using var db = Kit.NewDb();
        var caller = Kit.NewUser();
        var op = new ApiOperation { OperationId = "create_item", Api = "noca-hub-api", Method = "POST", Path = template };
        var index = new OneOperation(op);
        var owner = Kit.NewUser();
        var integration = new IntegrationEntity
        {
            IntegrationId = Guid.NewGuid(), Name = "noca-hub", Slug = "noca-hub", Type = "generic", BaseUrl = SelfOrigin,
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = owner.UserId, Visibility = ConnectionVisibility.Shared,
        };
        db.Integrations.Add(integration);
        db.AiApiSpecs.Add(new AiApiSpec
        {
            AiApiSpecId = Guid.NewGuid(), Api = op.Api, Content = "openapi: 3.0.0", OperationCount = 1,
            IntegrationId = integration.IntegrationId, AuthType = "none", IsActive = true,
        });
        await db.SaveChangesAsync();
        var args = JsonOf("{\"path_params\":{\"collection\":\"" + collection + "\"},\"body\":{\"name\":\"edge-key\",\"value\":\"" + ShortValue + "\"}}");
        var pinning = ApprovalGate(db, caller, index);
        var call = (await pinning.ResolveOperationAsync("create_item", null, args, default))!;
        await pinning.EvaluateAsync(call, ToolCallSurface.Chat, default); // pins the operation
        await new ToolGrantService(db, owner, Kit.Audit(db, owner))
            .SetGrantAsync(integration.IntegrationId, "operation:create_item", caller.UserId, true, default);
        var admin = Kit.NewUser("admin");
        await new ToolGrantService(db, admin, Kit.Audit(db, admin))
            .SetTierAsync(integration.IntegrationId, "operation:create_item", ToolRiskTier.Write, default);
        var gate = ApprovalGate(db, caller, index);

        var evaluated = await gate.EvaluateAsync(call, ToolCallSurface.Chat, default);

        if (refused)
        {
            Assert.Equal(ToolCallRefusal.ScreenRefused, evaluated.RefusalCode);
            Assert.False(evaluated.ApprovalPossible);
            Assert.Null((await gate.AuthorizeOrRequestAsync(call, evaluated, [], Guid.NewGuid(), default)).Ticket);
            Assert.Empty(await db.CallApprovals.AsNoTracking().ToListAsync());
        }
        else
        {
            Assert.True(evaluated.ApprovalPossible, evaluated.RefusalCode);
        }
        foreach (var row in await db.AuditEvents.AsNoTracking().ToListAsync())
            AssertNoCanary(JsonSerializer.Serialize(row), "an audit row");
    }

    // ═══ R3-B2. the session token a run acting for others lends says so ═══

    private const string JwtKey = "test-signing-key-that-is-long-enough-for-hmac-256";

    // An accessor that holds its context in a field: HttpContextAccessor keeps it in an async-local, which an async
    // helper's assignment does not hand back to its caller.
    private sealed class FixedAccessor(HttpContext? context) : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get => context; set { } }
    }

    // The token as the API's bearer authentication reads it (Program.cs: issuer, audience, key, lifetime; inbound claim
    // names mapped, as JwtBearer maps them), and the ICurrentUser a request authenticated with it gets.
    private static async Task<CurrentUser> AuthenticateAsync(string token)
    {
        var validated = await new JsonWebTokenHandler { MapInboundClaims = true }.ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidateIssuer = true, ValidateAudience = true, ValidateLifetime = true, ValidateIssuerSigningKey = true,
            ValidIssuer = "nashira", ValidAudience = "nashira",
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtKey)),
        });
        Assert.True(validated.IsValid, validated.Exception?.Message);
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(validated.ClaimsIdentity) };
        return new CurrentUser(new FixedAccessor(http));
    }

    private static SecretResolver SessionResolver(MutableCurrentUser user, HttpContext? http) =>
        new(Kit.NewDb(), new Protector(), user, new FixedAccessor(http),
            new JwtTokenService(Options.Create(new JwtOptions { Issuer = "nashira", Audience = "nashira", AccessTokenMinutes = 15, Key = JwtKey }),
                NullLogger<JwtTokenService>.Instance),
            new CapturingTrace(), NullLogger<SecretResolver>.Instance);

    // R4-B1: a run acting for others is refused the session token outright (a coded, final denial with fixed text),
    // rather than lent one that says so; a run that is not still gets one, untainted. A token minted with the claim
    // (before this change, or by any future path) still authenticates as acting for others.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Self_api_session_token_is_refused_to_a_run_acting_for_others(bool actsForOthers)
    {
        var user = new MutableCurrentUser();
        var userId = Guid.NewGuid();
        user.Bind(userId, "admin-1", ["admin"]);
        if (actsForOthers) user.MarkActingForOthers();
        var resolver = SessionResolver(user, http: null);

        if (actsForOthers)
        {
            var refused = await Assert.ThrowsAsync<nashira_backend.Exceptions.ForbiddenException>(() =>
                resolver.SubstituteAsync(SecretResolver.SessionJwtRef, allowSessionRefs: true, default));
            Assert.Equal(SecretResolver.AccessDeniedCode, refused.Code);
            Assert.Equal(SecretResolver.ActingForOthersSessionMessage, refused.Message);
            Assert.DoesNotContain("eyJ", refused.Message, StringComparison.Ordinal);
            return;
        }

        var token = await resolver.SubstituteAsync(SecretResolver.SessionJwtRef, allowSessionRefs: true, default);
        Assert.NotEqual(SecretResolver.SessionJwtRef, token);
        var loopback = await AuthenticateAsync(token);
        Assert.Equal(userId, loopback.UserId);
        Assert.False(loopback.ActsForOthers);
        Assert.Equal(userId, ConnectionAccess.OwnerIdentity(loopback));

        // A token that carries the claim (minted before this change) still authenticates as acting for others, and
        // reaches nothing personal.
        var minted = new JwtTokenService(Options.Create(new JwtOptions { Issuer = "nashira", Audience = "nashira", AccessTokenMinutes = 15, Key = JwtKey }),
            NullLogger<JwtTokenService>.Instance).CreateAccessToken(userId, "admin-1", ["admin"], actsForOthers: true, out _);
        var tainted = await AuthenticateAsync(minted);
        Assert.True(tainted.ActsForOthers);
        Assert.Null(ConnectionAccess.OwnerIdentity(tainted));
        var owned = new ConnectionRef(ConnectionKind.Api, Guid.NewGuid(), "personal", userId, ConnectionVisibility.OwnerOnly,
            "trusted", ConnectionOrigin.Hub, true);
        Assert.False(ConnectionAccess.CanUse(owned, tainted));
    }

    // Inside a request (a test host, or any future path that binds a tainted user while a request is in flight), a
    // caller acting for others lends neither the request's bearer nor a token of its own.
    [Fact]
    public async Task A_caller_acting_for_others_never_lends_an_untainted_request_bearer()
    {
        var user = new MutableCurrentUser();
        user.Bind(Guid.NewGuid(), "admin-1", ["admin"]);
        var http = new DefaultHttpContext();
        http.Request.Headers.Authorization = "Bearer request-bearer-token";

        Assert.Equal("request-bearer-token",
            await SessionResolver(user, http).SubstituteAsync(SecretResolver.SessionJwtRef, allowSessionRefs: true, default));

        user.MarkActingForOthers();
        var refused = await Assert.ThrowsAsync<nashira_backend.Exceptions.ForbiddenException>(() =>
            SessionResolver(user, http).SubstituteAsync(SecretResolver.SessionJwtRef, allowSessionRefs: true, default));
        Assert.Equal(SecretResolver.AccessDeniedCode, refused.Code);
        Assert.DoesNotContain("request-bearer-token", refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("1", true)]
    [InlineData("false", false)]
    public void Current_user_reads_the_acting_for_others_claim(string value, bool expected)
    {
        var identity = new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
            new Claim(CurrentUser.ActsForOthersClaim, value),
        ], "test");
        var user = new CurrentUser(new FixedAccessor(new DefaultHttpContext { User = new ClaimsPrincipal(identity) }));
        Assert.Equal(expected, user.ActsForOthers);
        Assert.False(new CurrentUser(new FixedAccessor(null)).ActsForOthers);
    }
}
