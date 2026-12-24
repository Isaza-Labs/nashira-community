using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.RestExecutor;
using nashira_backend.Services.Ai.Secrets;
using nashira_backend.Services.Ai.Specs;
using nashira_backend.Services.Integration;
using nashira_backend.Services.Ssh;
using nashira_backend.Services.Worker.Handlers;
using static nashira_backend.Tests.NocaPhase0;
using IntegrationEntity = nashira_backend.Data.Models.Integration;
using Kit = nashira_backend.Tests.Security.Integrations.EnforcementTestKit;

namespace nashira_backend.Tests;

// NOCA Phase 0, PR review round 7: an "&" before ">" splits a command, as a POSIX sh reads it (SF1); an ANSI-C escape
// that decodes to NUL fails closed (SF2); this backend's write-only fields apply only to calls that land on it (SF3);
// a plain-text response is masked before it is capped, so masking cannot grow it past the cap (SF4).
public partial class NocaPhase0PrReviewFixTests
{
    // ═══ R7-SF1. "&>" splits: what follows it runs as a command of its own ═══

    private static readonly string[] AmpersandBeforeRedirection =
    [
        "show version &>/dev/null format /dev/sda",
        "show version &>>/tmp/log format /dev/sda",
        "show clock &> /dev/null delete flash:vlan.dat",
        "&>/dev/null delete flash:vlan.dat",
    ];

    [Fact]
    public void An_ampersand_before_a_redirection_splits_the_command()
    {
        var policy = RealSshPolicy();
        foreach (var command in AmpersandBeforeRedirection)
        {
            Assert.True(policy.Classify(command) == SshCommandPolicy.Destructive, command);
            Assert.False(policy.Evaluate([command]).Allowed, command);
        }
        // An "&" that ends a redirection operator still splits nothing, and reads around a split stay allowed.
        foreach (var command in new[] { "show logging 2>&1", "show version >&2", "show clock <&0", "show version && show clock" })
            Assert.True(policy.Classify(command) == SshCommandPolicy.Read, command);
        foreach (var command in new[] { "&>/dev/null show version", "show version &>/dev/null show clock", "2>&1 cat /etc/hosts" })
        {
            Assert.NotEqual(SshCommandPolicy.Destructive, policy.Classify(command));
            Assert.True(policy.Evaluate([command]).Allowed, command);
        }
        Assert.Equal(SshCommandPolicy.Destructive, policy.Classify("2>&1 format /dev/sda"));
    }

    [Fact]
    public async Task Ssh_step_and_device_connect_refuse_a_command_after_an_ampersand_redirection()
    {
        foreach (var command in AmpersandBeforeRedirection)
        {
            using var rig = new DeviceRig();
            var (handler, sshRunner) = rig.Ssh();
            var step = await handler.ExecuteAsync(Step("ssh", JsonSerializer.Serialize(new { device = "edge-1", commands = new[] { command } })), default);
            Assert.Equal(SshSnippetHandler.PolicyBlockedCode, step.ErrorCode);
            Assert.Equal(0, sshRunner.Calls);
            var (tool, connectRunner) = rig.DeviceConnect();
            var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { device = "edge-1", commands = new[] { command } }), default);
            Assert.Equal(SshSnippetHandler.PolicyBlockedCode, result.GetProperty("error_code").GetString());
            Assert.Equal(0, connectRunner.Calls);
        }
    }

    // ═══ R7-SF2. an ANSI-C escape that decodes to NUL fails closed ═══

    // bash keeps $'...' as a C string, so a NUL ends it there: "re$'\x00'boot" runs reboot. Every escape form of NUL.
    [Theory]
    [InlineData(@"re$'\x00'boot")]
    [InlineData(@"re$'\x0'boot")]
    [InlineData(@"re$'\0'load")]
    [InlineData(@"re$'\000'load")]
    [InlineData(@"re$'\400'load")]
    [InlineData(@"ze$'\x00'roize")]
    [InlineData(@"$'reboot\x00/x'")]
    [InlineData(@"re$'\u0000'boot")]
    [InlineData(@"re$'\U00000000'boot")]
    [InlineData(@"re$'\c@'boot")]
    [InlineData(@"re$'\c`'boot")]
    public void An_ansi_c_nul_escape_fails_closed(string word)
    {
        Assert.Null(SshCommandPolicy.Unquote(word));
        var policy = RealSshPolicy();
        foreach (var command in new[] { word, "sudo " + word, "show clock; " + word, "env -S " + word })
        {
            Assert.True(policy.Classify(command) == SshCommandPolicy.Destructive, command);
            var decision = policy.Evaluate([command, "show clock"]);
            Assert.Equal([command], decision.Blocked);
        }
    }

    [Fact]
    public async Task Ssh_step_and_device_connect_refuse_an_ansi_c_nul_escape()
    {
        string[] commands = [@"re$'\x00'boot"];
        using var rig = new DeviceRig();
        var (handler, sshRunner) = rig.Ssh();
        var step = await handler.ExecuteAsync(Step("ssh", JsonSerializer.Serialize(new { device = "edge-1", commands })), default);
        Assert.Equal(SshSnippetHandler.PolicyBlockedCode, step.ErrorCode);
        Assert.Equal(0, sshRunner.Calls);
        var (tool, connectRunner) = rig.DeviceConnect();
        var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { device = "edge-1", commands }), default);
        Assert.Equal(SshSnippetHandler.PolicyBlockedCode, result.GetProperty("error_code").GetString());
        Assert.Equal(0, connectRunner.Calls);
    }

    // Ordinary escapes decode and classify as before.
    [Fact]
    public void Ordinary_ansi_c_escapes_decode_and_classify_as_before()
    {
        Assert.Equal("r", SshCommandPolicy.Unquote(@"$'\x72'"));
        Assert.Equal("a\nb", SshCommandPolicy.Unquote(@"$'a\nb'"));
        Assert.Equal("A", SshCommandPolicy.Unquote(@"$'\101'"));
        Assert.Equal("\u001b[0m", SshCommandPolicy.Unquote(@"$'\e[0m'"));
        var policy = RealSshPolicy();
        Assert.Equal(SshCommandPolicy.Destructive, policy.Classify(@"$'\x72'eboot"));
        Assert.Equal(SshCommandPolicy.Destructive, policy.Classify(@"$'\146'ormat /dev/sda"));
        Assert.Equal(SshCommandPolicy.Mutation, policy.Classify(@"echo $'\101\n'"));
        Assert.Equal(SshCommandPolicy.Read, policy.Classify(@"show logging | include $'\x72'"));
        // A NUL in an argument the scan never decodes changes nothing.
        Assert.Equal(SshCommandPolicy.Read, policy.Classify(@"show logging | include $'\x00'"));
    }

    // ═══ R7-SF3. this backend's write-only fields apply only to a call that lands on it ═══

    private static readonly ApiOperation[] SecretRouteLookalike =
        [new() { OperationId = "noca_put_secret", Api = RestRig.Api, Method = "PUT", Path = "/api/secrets/{id}" }];

    private const string TagsBody = """{"tags":[{"name":"env","value":"prod"}]}""";

    private static Task<RestExecutionResult> PutSecretRouteAsync(RestRig rig, string body) =>
        rig.Executor().ExecuteAsync("noca_put_secret", JsonOf("""{"id":"item-1"}"""), JsonOf("{}"), JsonOf(body), default);

    // A third-party API whose route looks like this backend's PUT /api/secrets/{id}: ordinary metadata with a "value"
    // member is sent, as the gated path sends it. A secret-named field is still refused there.
    [Fact]
    public async Task An_external_route_that_looks_like_a_self_api_route_is_not_held_to_its_write_only_fields()
    {
        using (var rig = new RestRig(baseUrl: "https://203.0.113.20", authType: "none", authConfig: "{}", operations: SecretRouteLookalike))
        {
            var result = await PutSecretRouteAsync(rig, TagsBody);
            Assert.True(result.Success, result.Error);
            Assert.Equal(1, rig.Http.Calls);
            Assert.Contains("\"prod\"", rig.Http.LastBody);
        }
        using (var rig = new RestRig(baseUrl: "https://203.0.113.20", authType: "none", authConfig: "{}", operations: SecretRouteLookalike))
        {
            var refused = await PutSecretRouteAsync(rig, """{"password":"pw-example-1"}""");
            Assert.Equal(ToolCallRefusal.ScreenRefused, refused.ErrorCode);
            Assert.Equal(0, rig.Http.Calls);
        }
    }

    // The same route on this backend (the na_* fallback, and a spec that types this backend's address): the write-only
    // "value" carries a value, so it is refused before anything is sent.
    [Theory]
    [InlineData(null)]
    [InlineData(RestOperationExecutor.DefaultSelfBaseUrl)]
    public async Task A_self_api_route_still_refuses_a_value_in_its_write_only_field(string? baseUrl)
    {
        using var rig = new RestRig(baseUrl: baseUrl, authType: "none", authConfig: "{}", operations: SecretRouteLookalike);

        var refused = await PutSecretRouteAsync(rig, TagsBody);

        Assert.Equal(ToolCallRefusal.ScreenRefused, refused.ErrorCode);
        Assert.Equal(0, rig.Http.Calls);
    }

    // A base URL whose host is a secret reference is not known before it is resolved, and may be this backend: it is held
    // to the write-only fields (the stricter reading), refused before the reference is decrypted or anything is sent.
    [Fact]
    public async Task A_templated_origin_is_held_to_the_write_only_fields_before_it_is_resolved()
    {
        using var rig = new RestRig(baseUrl: "https://${secret:secret:noca-canary:value}/v1", authType: "none", authConfig: "{}",
            operations: SecretRouteLookalike);

        var refused = await PutSecretRouteAsync(rig, TagsBody);

        Assert.Equal(ToolCallRefusal.ScreenRefused, refused.ErrorCode);
        Assert.Equal(0, rig.Http.Calls);
        Assert.Equal(0, rig.Protector.Decrypts);
    }

    // ═══ R7-SF4. a plain-text response is masked before it is capped ═══

    // An integration_action whose base URL carries a short stored value in its query (applied material), answered with
    // `reply` as plain text.
    private static async Task<string> RunShortSecretActionAsync(string secret, string reply)
    {
        await using var db = Kit.NewDb();
        var integrationId = Guid.NewGuid();
        db.Secrets.Add(new Secret { SecretId = Guid.NewGuid(), Name = "noca-short", EncryptedValue = Encoding.UTF8.GetBytes(secret) });
        db.Integrations.Add(new IntegrationEntity
        {
            IntegrationId = integrationId, Name = "noca-short", Slug = "noca-short", Type = "generic",
            BaseUrl = "https://203.0.113.66/v1?key=${secret:secret:noca-short:value}", AuthConfig = "{\"method\":\"none\"}",
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Legacy,
        });
        db.IntegrationActions.Add(new IntegrationAction
        {
            IntegrationActionId = Guid.NewGuid(), IntegrationId = integrationId, OperationId = "get_status", Name = "get-status",
            Method = "GET", Path = "/status", ReadOnly = true,
        });
        await db.SaveChangesAsync();
        var http = new EchoHttp { Reply = _ => reply, ReplyMediaType = "text/plain" };
        var user = new HardeningTestUser("admin");
        var protector = new Protector();
        var secrets = Resolver(db, protector, user, new CapturingTrace());
        var handler = new IntegrationActionSnippetHandler(db,
            new IntegrationAuthApplier(secrets, new RestRig.FixedOAuth(), db, protector, user, NullLogger<IntegrationAuthApplier>.Instance),
            secrets, new RedirectRefusalMappingTests.AllowAllGuard(), http, NullLogger<IntegrationActionSnippetHandler>.Instance);
        var result = await handler.ExecuteAsync(RedirectRefusalMappingTests.Request(Snippet.TypeIntegrationAction,
            new { integration = "noca-short", action = "get-status" }), default);
        Assert.True(result.Success, result.Error);
        Assert.Contains(secret, http.LastUri); // it was sent, so it is applied material
        return result.Output.GetProperty("body").GetProperty("text").GetString()!;
    }

    // A complete 7,995-character text that repeats a 4-character applied value: each occurrence becomes the longer
    // marker, so the masked text is past the cap. It is cut there and marked, never shown at twice the cap.
    [Fact]
    public async Task A_masked_text_within_the_cap_is_still_held_to_the_cap()
    {
        // Prose first: a text that starts with the marker reads as JSON to the cut-back, which withholds it whole (also
        // within the cap and leaking nothing); this one is kept up to the cut.
        var reply = "status: " + string.Concat(Enumerable.Repeat("demo ", 1_597));
        Assert.Equal(7_993, reply.Length);

        var text = await RunShortSecretActionAsync("demo", reply);

        Assert.DoesNotContain("demo", text);
        Assert.EndsWith(RestOperationExecutor.TruncatedMarker, text);
        Assert.InRange(text.Length - RestOperationExecutor.TruncatedMarker.Length, IntegrationActionSnippetHandler.MaxTextChars - 20,
            IntegrationActionSnippetHandler.MaxTextChars);
        Assert.StartsWith("status: " + SecretRedactor.Mask + " " + SecretRedactor.Mask, text);

        // Starting with the value: withheld whole, still within the cap and marked.
        var withheld = await RunShortSecretActionAsync("demo", string.Concat(Enumerable.Repeat("demo ", 1_599)));
        Assert.DoesNotContain("demo", withheld);
        Assert.True(withheld.Length <= IntegrationActionSnippetHandler.MaxTextChars + RestOperationExecutor.TruncatedMarker.Length);
        Assert.EndsWith(RestOperationExecutor.TruncatedMarker, withheld);
    }

    // Masked within the cap: shown whole, unmarked, nothing of the value left.
    [Fact]
    public async Task A_masked_text_that_stays_within_the_cap_is_shown_whole()
    {
        var text = await RunShortSecretActionAsync("demo", "the key demo was used: demo, then demo again");

        Assert.Equal($"the key {SecretRedactor.Mask} was used: {SecretRedactor.Mask}, then {SecretRedactor.Mask} again", text);
    }
    // An applied value that is part of the marker text ("dact" in "[redacted]"): the first pass leaves the text within
    // the cap (3,508 characters become 7,708), and the final masking pass finds the value again inside every marker
    // (11,908). Held to the cap after that pass: the masked text never settles (each pass finds the value in the
    // markers it writes), so it is withheld whole, marked as cut; never shown past the cap or unmarked.
    [Fact]
    public async Task A_text_masked_twice_is_still_held_to_the_cap()
    {
        var reply = "status: " + string.Concat(Enumerable.Repeat("dact ", 700));
        Assert.Equal(3_508, reply.Length);

        var text = await RunShortSecretActionAsync("dact", reply);

        Assert.True(text.Length <= IntegrationActionSnippetHandler.MaxTextChars + RestOperationExecutor.TruncatedMarker.Length,
            $"{text.Length} characters shown");
        Assert.EndsWith(RestOperationExecutor.TruncatedMarker, text);
        Assert.Equal(RestOperationExecutor.TruncatedMarker, text);
    }

    // JSON Lines past the cap: the cut-back writes each record's secret-named number as the quoted marker, so the 8,000
    // characters the cap kept became 13,500. Held to the cap after that: cut again from what is shown, marked, every
    // record's value still masked, and no record cut open at its value.
    [Fact]
    public async Task Json_lines_past_the_cap_are_held_to_the_cap_after_the_cut_back()
    {
        var reply = string.Concat(Enumerable.Repeat("{\"password\":1} \n", 501));
        Assert.Equal(8_016, reply.Length);

        var text = await RunShortSecretActionAsync("demo", reply);

        Assert.EndsWith(RestOperationExecutor.TruncatedMarker, text);
        var kept = text[..^RestOperationExecutor.TruncatedMarker.Length];
        Assert.InRange(kept.Length, IntegrationActionSnippetHandler.MaxTextChars - 40, IntegrationActionSnippetHandler.MaxTextChars);
        Assert.StartsWith("{\"password\":\"" + SecretRedactor.Mask + "\"}", kept);
        Assert.DoesNotContain("\"password\":1", kept);
        Assert.DoesNotContain("\"password\":\"[re\"", kept);
    }

    // The final hold on its own: within the cap (marked or not) a text is returned as it is; anything that is not a
    // { text } string is left alone; past the cap it is cut and marked.
    [Fact]
    public void Hold_text_to_cap_returns_what_fits_and_cuts_what_does_not()
    {
        string[] applied = ["Bearer " + Canary, Canary];
        var fits = JsonSerializer.SerializeToElement(new { text = new string('a', 10) + " ok" });
        Assert.Equal(fits.GetRawText(), IntegrationActionSnippetHandler.HoldTextToCap(fits, applied).GetRawText());
        var markedFits = JsonSerializer.SerializeToElement(new { text = new string('w', 7_990) + " ok" + RestOperationExecutor.TruncatedMarker });
        Assert.Equal(markedFits.GetRawText(), IntegrationActionSnippetHandler.HoldTextToCap(markedFits, applied).GetRawText());
        var json = JsonSerializer.SerializeToElement(new { text = 5, other = new string('x', 20_000) });
        Assert.Equal(json.GetRawText(), IntegrationActionSnippetHandler.HoldTextToCap(json, applied).GetRawText());

        var over = JsonSerializer.SerializeToElement(new { text = "status " + string.Concat(Enumerable.Repeat("word ", 3_000)) });
        var held = IntegrationActionSnippetHandler.HoldTextToCap(over, applied).GetProperty("text").GetString()!;
        Assert.EndsWith(RestOperationExecutor.TruncatedMarker, held);
        Assert.InRange(held.Length - RestOperationExecutor.TruncatedMarker.Length, IntegrationActionSnippetHandler.MaxTextChars - 10,
            IntegrationActionSnippetHandler.MaxTextChars);
    }
}
