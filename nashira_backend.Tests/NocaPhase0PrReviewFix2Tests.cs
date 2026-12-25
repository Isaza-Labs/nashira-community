using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Conversation;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.Providers;
using nashira_backend.Services.Ai.RestExecutor;
using nashira_backend.Services.Ai.Secrets;
using nashira_backend.Services.Ai.Specs;
using nashira_backend.Services.Ai.Tools;
using nashira_backend.Services.Ssh;
using nashira_backend.Services.Worker.Handlers;
using nashira_backend.Services.Worker.Python;
using static nashira_backend.Tests.NocaPhase0;
using IntegrationEntity = nashira_backend.Data.Models.Integration;
using Kit = nashira_backend.Tests.Security.Integrations.EnforcementTestKit;
using World = nashira_backend.Tests.Security.Integrations.ReloadVisibilityTests;

namespace nashira_backend.Tests;

// NOCA Phase 0, PR review round 1, follow-up (verification of the round's fixes): M1, M2, S1-S7 and N1.
public partial class NocaPhase0PrReviewFixTests
{
    // ═══ M1 (B2). embedded JSON past the inspection limits fails closed; ordinary text stays text ═══

    private static string NestedObjects(int levels, string leaf) =>
        string.Concat(Enumerable.Repeat("{\"a\":", levels)) + leaf + new string('}', levels);

    private static string BodyWithString(string field, string embedded) =>
        JsonSerializer.Serialize(new Dictionary<string, string> { [field] = embedded });

    // A document nested past the parser's own bound, alone in one string: before, the parser's exception read it as
    // plain text and it passed unread. Depth is counted from the tool call's arguments (the body at 1, the string at 2,
    // its root at 3, the leaf at 3 + levels). The levels around the bound: 60 is read through and passes (nothing
    // secret in it, its leaf at 63); from 61 the leaf is at the budget (64, where ArgumentText.PastDepth says a node is
    // past it, for the outer arguments as for this) and the string is refused; from 65 the parser itself stops.
    [Theory]
    [InlineData(60, false)]
    [InlineData(61, true)]
    [InlineData(62, true)]
    [InlineData(63, true)]
    [InlineData(64, true)]
    [InlineData(65, true)]
    [InlineData(66, true)]
    [InlineData(500, true)]
    public void Embedded_json_at_the_depth_bound(int levels, bool refused)
    {
        var body = BodyWithString("payload", NestedObjects(levels, "\"x\""));
        Assert.Equal(refused, Refused(body));
        // The same string as an auth container (an API spec's auth_config, stored as sent) and under a write-only field.
        Assert.Equal(refused, Refused(BodyWithString("auth_config", NestedObjects(levels, "\"x\""))));
        var writeOnly = new HashSet<string>(StringComparer.Ordinal) { "value" };
        Assert.Equal(refused, ArgScreening.WriteOnlyFieldsCarryValue(Empty, Empty, JsonOf(body), writeOnly));
    }

    // Deep arrays are judged the same way, and text that only starts like JSON stays text, however deep it starts.
    [Fact]
    public void Deep_embedded_arrays_fail_closed_and_malformed_text_stays_text()
    {
        Assert.True(Refused(BodyWithString("payload", new string('[', 200) + new string(']', 200))));
        Assert.False(Refused(BodyWithString("payload", new string('[', 200))));
        Assert.False(Refused(BodyWithString("description", "{not json at all")));
        Assert.False(Refused(BodyWithString("description", "[a list, of words]")));
    }

    // A JSON-looking string longer than the inspection limit is not read as text: refused; one exactly at the limit is
    // read through (and passes, holding nothing); a long string that is not JSON-looking stays text.
    [Fact]
    public void Embedded_json_at_the_size_bound()
    {
        static string JsonOfLength(int n) => "{\"a\":" + new string(' ', n - 7) + "1}";
        var atLimit = JsonOfLength(ArgScreening.MaxEmbeddedJsonChars);
        var pastLimit = JsonOfLength(ArgScreening.MaxEmbeddedJsonChars + 1);
        Assert.Equal(ArgScreening.MaxEmbeddedJsonChars, atLimit.Length);
        Assert.Equal(ArgScreening.MaxEmbeddedJsonChars + 1, pastLimit.Length);

        Assert.False(Refused(BodyWithString("payload", atLimit)));
        Assert.True(Refused(BodyWithString("payload", pastLimit)));
        Assert.True(Refused(BodyWithString("auth_config", pastLimit)));
        var writeOnly = new HashSet<string>(StringComparer.Ordinal) { "value" };
        Assert.True(ArgScreening.WriteOnlyFieldsCarryValue(Empty, Empty, JsonOf(BodyWithString("payload", pastLimit)), writeOnly));
        Assert.False(ArgScreening.WriteOnlyFieldsCarryValue(Empty, Empty, JsonOf(BodyWithString("payload", atLimit)), writeOnly));
        // Not JSON-looking: text, whatever its length.
        Assert.False(Refused(BodyWithString("description", "words " + new string(' ', ArgScreening.MaxEmbeddedJsonChars) + "{")));
    }

    // ═══ M2 (B6). a private key's whole PEM block is redacted from every record of a call ═══

    private const string PemShortLast = "Zm9vYg==";
    private const string PemWithShortLast =
        "-----BEGIN OPENSSH PRIVATE KEY-----\n" + PemLine1 + "\n" + PemLine2 + "\n" + PemShortLast + "\n-----END OPENSSH PRIVATE KEY-----";

    private static void AssertNoPemBody(string text, string where)
    {
        AssertNoCanary(text, where);
        Assert.DoesNotContain(PemLine2, text);
        Assert.DoesNotContain(PemShortLast, text);
        Assert.DoesNotContain("END OPENSSH PRIVATE KEY", text);
    }

    public static TheoryData<string, string> PemForms() => new()
    {
        { "LF", PemWithShortLast },
        { "CRLF", PemWithShortLast.Replace("\n", "\r\n") },
        { "inside other text", "here is the key:\n" + PemWithShortLast + "\nthanks" },
        { "no END line", PemWithShortLast[..PemWithShortLast.IndexOf("-----END", StringComparison.Ordinal)] },
        { "inside a JSON string", JsonSerializer.Serialize(new { note = PemWithShortLast }) },
    };

    [Theory]
    [MemberData(nameof(PemForms))]
    public void Telemetry_redacts_a_whole_pem_block_under_a_non_secret_name(string how, string pem)
    {
        var args = JsonSerializer.SerializeToElement(new { name = "edge-1", note = pem, items = new[] { pem } });

        var shown = ToolTelemetry.RedactedArguments(args).GetRawText();
        AssertNoPemBody(shown, $"the displayed arguments ({how})");
        Assert.Contains(ToolTelemetry.RedactedMarker, shown);
        Assert.Contains("edge-1", shown);

        var entry = new ToolTelemetryEntry("git_write_file", args, true, JsonOf("""{"ok":true}"""), 1);
        AssertNoPemBody(ToolTelemetry.Serialize([entry]), $"the serialized telemetry ({how})");
        AssertNoPemBody(JsonSerializer.Serialize(ToolRunRecord.FromTelemetry([entry])), $"the stored ToolRunRecord ({how})");
        var replayed = AgentConversationRunner.ReplayedCall(new ToolCallResult { Id = "c1", Name = "git_write_file", Arguments = args });
        AssertNoPemBody(replayed.Arguments.GetRawText(), $"the replayed call ({how})");
        Assert.Contains("edge-1", replayed.Arguments.GetRawText());
    }

    [Fact]
    public void Credential_shapes_redact_the_pem_block_through_its_end_line_and_keep_what_follows()
    {
        var redacted = CredentialShapes.Redact("before\n" + PemWithShortLast + "\nafter");
        Assert.Equal("before\n[redacted]\nafter", redacted);
        // Two blocks: each redacted whole, the text between them kept.
        Assert.Equal("[redacted] mid [redacted]", CredentialShapes.Redact(PemWithShortLast + " mid " + PemWithShortLast));
        // No END line: the header and the key-body lines after it (an encrypted key's headers, indentation included);
        // the first ordinary line, and text on the header's own line, are kept.
        var headless = "key:\n-----BEGIN RSA PRIVATE KEY-----\nProc-Type: 4,ENCRYPTED\nDEK-Info: AES-128-CBC,00FF\n\n  "
            + PemLine2 + "\n  " + PemShortLast + "\nthat was all of it";
        Assert.Equal("key:\n[redacted]\nthat was all of it", CredentialShapes.Redact(headless));
        Assert.Equal("[redacted] and words", CredentialShapes.Redact("-----BEGIN RSA PRIVATE KEY----- and words"));
    }

    // ═══ S1 (B2). ordinary request headers are not credentials ═══

    [Theory]
    [InlineData("Idempotency-Key")]
    [InlineData("X-Idempotency-Key")]
    [InlineData("IdempotencyKey")]
    [InlineData("X-Cache-Key")]
    [InlineData("X-Partition-Key")]
    [InlineData("X-Public-Key")]
    [InlineData("X-Request-Id")]
    [InlineData("X-Correlation-Id")]
    [InlineData("X-Author")]
    [InlineData("Accept")]
    [InlineData("User-Agent")]
    [InlineData("Prefer")]
    public void Ordinary_request_headers_with_a_value_pass(string header)
    {
        Assert.False(SecretRedaction.CredentialRequestHeaderName(header), header);
        Assert.False(Refused($$$"""{"name":"nb","headers":{"{{{header}}}":"3f1d2c4b-0000-4000-8000-000000000001"}}"""), header);
        Assert.False(Refused(BodyWithString("headers", $$"""{"{{header}}":"order-77"}""")), header);
        // Kept in the records too: the value is not credential material.
        var shown = ToolTelemetry.RedactedArguments(JsonOf($$$"""{"headers":{"{{{header}}}":"order-77"}}""")).GetRawText();
        Assert.Contains("order-77", shown);
    }

    [Theory]
    [InlineData("Authorization")]
    [InlineData("Proxy-Authorization")]
    [InlineData("Cookie")]
    [InlineData("X-API-Key")]
    [InlineData("XApiKey")]
    [InlineData("Api-Key")]
    [InlineData("Key")]
    [InlineData("Ocp-Apim-Subscription-Key")]
    [InlineData("X-Functions-Key")]
    [InlineData("X-Auth")]
    [InlineData("X-Auth-Token")]
    [InlineData("PRIVATE-TOKEN")]
    [InlineData("X-Vault-Token")]
    [InlineData("X-CSRF-Token")]
    [InlineData("X-Session-Id")]
    [InlineData("X-Hub-Signature")]
    [InlineData("X-Client-Secret")]
    [InlineData("X-Pass")]
    public void Credential_request_headers_with_a_value_are_refused(string header)
    {
        Assert.True(SecretRedaction.CredentialRequestHeaderName(header), header);
        Assert.True(Refused($$$"""{"name":"nb","headers":{"{{{header}}}":"plain"}}"""), header);
        Assert.True(Refused(BodyWithString("headers", $$"""{"{{header}}":"plain"}""")), header);
    }

    // ═══ S2 (B4/SF2). the production runner masks a referenced username in its fallback log ═══

    private const string ReferencedLogin = "noca-ref-login-5d2e";

    private static async Task<(SshRunOutcome Outcome, string Logs)> FallbackRunAsync(bool usernameIsMaterial)
    {
        using var stubs = new StubDir();
        var runnerScript = stubs.Script("runner.sh", $"""
            cat > /dev/null
            echo "connect failed: Incompatible ssh peer (no acceptable host key) for user {ReferencedLogin}" >&2
            exit 5
            """);
        var logs = new CapturingLoggerProvider();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Python:Executable"] = "/bin/sh",
            ["Python:SshRunnerPath"] = runnerScript,
        }).Build();
        var environments = new FakeEnvironments
        {
            Fallback = new ResolvedPythonEnvironment(Guid.NewGuid(), "noca-fallback", stubs.Root, "/bin/sh", stubs.Root),
        };
        var outcome = await new SshCommandRunner(config, logs.For<SshCommandRunner>(), environments).RunAsync(new SshRunRequest
        {
            Host = InScopeIp, Username = ReferencedLogin, Password = Canary, Commands = ["show version"], TimeoutSeconds = 5,
            UsernameIsMaterial = usernameIsMaterial,
        }, default);
        return (outcome, logs.All());
    }

    [NocaLinuxFact]
    public async Task Ssh_runner_masks_a_referenced_username_echoed_in_the_fallback_error()
    {
        var (outcome, logs) = await FallbackRunAsync(usernameIsMaterial: true);

        Assert.Contains("ssh.runner.env_fallback", logs);
        Assert.DoesNotContain(ReferencedLogin, logs);
        Assert.Contains("stderr_class=incompatible_host_key", logs);
        Assert.DoesNotContain(ReferencedLogin, outcome.SshEnvFallbackError);

        // The control: a login that was not resolved from a reference is not masked as material, but the runner's
        // stderr is never logged or carried at all now (only a fixed class is logged), so it does not appear either.
        var (plain, plainLogs) = await FallbackRunAsync(usernameIsMaterial: false);
        Assert.Contains("ssh.runner.env_fallback", plainLogs);
        Assert.DoesNotContain(ReferencedLogin, plainLogs);
        Assert.DoesNotContain(ReferencedLogin, plain.SshEnvFallbackError);
        Assert.Equal(SshCommandRunner.ExitMessage("connect_failed", 5), plain.SshEnvFallbackError);
    }

    [Theory]
    [InlineData("""{"device":"edge-1","command":"show version","username":"${secret:credential:noca-cred:username}","password":"${secret:credential:noca-cred:password}"}""", true)]
    [InlineData("""{"device":"edge-1","command":"show version","username":"literal-login","password":"${secret:credential:noca-cred:password}"}""", false)]
    [InlineData("""{"device":"edge-1","command":"show version"}""", false)]
    public async Task Ssh_step_hands_the_runner_whether_its_username_is_material(string input, bool material)
    {
        using var rig = new DeviceRig();
        var (handler, runner) = rig.Ssh();

        var result = await handler.ExecuteAsync(Step("ssh", input), default);

        Assert.True(result.Success, result.Error);
        Assert.Equal(material, runner.Last!.UsernameIsMaterial);
    }

    [Fact]
    public async Task Ssh_step_a_referenced_username_under_four_characters_is_not_handed_on_as_material()
    {
        using var rig = new DeviceRig(scopedUsername: "ops");
        var (handler, runner) = rig.Ssh();

        var result = await handler.ExecuteAsync(Step("ssh",
            """{"device":"edge-1","command":"show version","username":"${secret:credential:noca-cred:username}","password":"${secret:credential:noca-cred:password}"}"""),
            default);

        Assert.True(result.Success, result.Error);
        Assert.False(runner.Last!.UsernameIsMaterial);
    }

    [Fact]
    public void The_username_material_flag_is_not_part_of_the_runner_contract() =>
        Assert.DoesNotContain("username_is_material",
            SshCommandRunner.SerializeRequest(new SshRunRequest { Host = "h", Username = "u", Commands = [], UsernameIsMaterial = true }));

    // ═══ S3 (B5). a PEM's short final body line is protected ═══

    [Fact]
    public void A_pem_short_final_line_echoed_on_its_own_is_masked()
    {
        string[] material = [PemWithShortLast];
        // A device that rewraps the key and echoes it line by line.
        var echo = string.Join("\n", PemWithShortLast.Split('\n').Select(l => "> " + l));
        var masked = SecretRedactor.Redact(echo, material)!;
        Assert.DoesNotContain(PemShortLast, masked);
        Assert.DoesNotContain(PemLine2, masked);
        AssertNoCanary(masked, "the line-by-line echo");
        Assert.DoesNotContain(PemShortLast, SecretRedactor.Redact($"last line was {PemShortLast}.", material));
        Assert.DoesNotContain(PemShortLast, SecretRedactor.Redact(SecretRedactor.JsonEscaped(PemShortLast + "\r\n-----END OPENSSH PRIVATE KEY-----"), material));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\r")]
    public void A_pem_final_line_too_short_to_mask_alone_is_masked_next_to_its_neighbours(string lineBreak)
    {
        const string tiny = "QQ";
        var pem = "-----BEGIN RSA PRIVATE KEY-----\n" + PemLine1 + "\n" + tiny + "\n-----END RSA PRIVATE KEY-----";
        string[] material = [pem];

        var beforeEnd = SecretRedactor.Redact($"x {tiny}{lineBreak}-----END RSA PRIVATE KEY----- y", material)!;
        Assert.DoesNotContain(tiny + lineBreak, beforeEnd);
        var afterBody = SecretRedactor.Redact($"x {PemLine1}{lineBreak}{tiny} y", material)!;
        Assert.DoesNotContain(tiny, afterBody);
        AssertNoCanary(afterBody, "the body echo");
        // The positive control: two letters on their own are not masked everywhere.
        Assert.Equal("QQ is a word", SecretRedactor.Redact("QQ is a word", material));
    }

    [Fact]
    public void An_ordinary_multi_line_secret_keeps_its_short_lines_unmasked_on_their_own()
    {
        string[] material = ["first line of a long secret phrase\nok-1"];
        Assert.Equal("status ok-1", SecretRedactor.Redact("status ok-1", material));
        Assert.DoesNotContain("first line of a long secret phrase", SecretRedactor.Redact("x first line of a long secret phrase y", material));
    }

    // ═══ S4 (B6). a string argument with nothing to redact is shown, recorded and replayed exactly as written ═══

    private const string FormattedJsonFile = "{\n  // the edge config\n  \"name\": \"edge-1\",\n  \"ports\": [22, 443,],\n}\n";

    [Fact]
    public void A_json_looking_string_with_nothing_to_redact_is_kept_byte_for_byte()
    {
        var args = JsonSerializer.SerializeToElement(new { repo = "net", path = "edge.json", content = FormattedJsonFile });

        Assert.Equal(FormattedJsonFile, ToolTelemetry.RedactedArguments(args).GetProperty("content").GetString());
        var replayed = AgentConversationRunner.ReplayedCall(new ToolCallResult { Id = "c1", Name = "git_write_file", Arguments = args });
        Assert.Equal(FormattedJsonFile, replayed.Arguments.GetProperty("content").GetString());
        var stored = JsonDocument.Parse(ToolTelemetry.Serialize([new ToolTelemetryEntry("git_write_file", args, true, JsonOf("{}"), 1)]));
        Assert.Equal(FormattedJsonFile, stored.RootElement[0].GetProperty("arguments").GetProperty("content").GetString());
    }

    [Fact]
    public void A_json_looking_string_with_material_is_still_redacted()
    {
        var withPassword = "{\n  \"password\": \"pw-" + Canary + "\",\n  \"name\": \"edge-1\",\n}";
        var shown = ToolTelemetry.RedactedArguments(JsonSerializer.SerializeToElement(new { content = withPassword })).GetRawText();
        AssertNoCanary(shown, "a JSON file with a password");
        Assert.Contains("edge-1", shown);

        // Material only in a comment: the parsed document drops comments, so the text itself is redacted.
        var inComment = "{\n  // token: Bearer " + Canary + "\n  \"name\": \"edge-1\"\n}";
        var shownComment = ToolTelemetry.RedactedArguments(JsonSerializer.SerializeToElement(new { content = inComment })).GetRawText();
        AssertNoCanary(shownComment, "a JSON file with a token in a comment");
        Assert.Contains("the edge config", ToolTelemetry.RedactedArguments(
            JsonSerializer.SerializeToElement(new { content = FormattedJsonFile })).GetRawText());
    }

    private static ScriptedHttp ToolCallThenAnswer(string tool, string args) => new(
        RunnerTestKit.Sse(
            JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new { delta = new { tool_calls = new[] { new { index = 0, id = "call_1", function = new { name = tool, arguments = args } } } } },
                },
            }),
            """{"choices":[{"delta":{},"finish_reason":"tool_calls"}]}""",
            "[DONE]"),
        RunnerTestKit.Sse("""{"choices":[{"delta":{"content":"Done."},"finish_reason":"stop"}]}""", "[DONE]"));

    // Every "arguments" value in a model request (a JSON string, as the chat API carries a call), parsed.
    private static IEnumerable<JsonElement> RequestArguments(JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var p in e.EnumerateObject())
                {
                    if (p.Name == "arguments" && p.Value.ValueKind == JsonValueKind.String)
                        yield return JsonOf(p.Value.GetString()!);
                    else if (p.Name == "arguments" && p.Value.ValueKind == JsonValueKind.Object)
                        yield return p.Value;
                    foreach (var inner in RequestArguments(p.Value)) yield return inner;
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in e.EnumerateArray())
                foreach (var inner in RequestArguments(item))
                    yield return inner;
                break;
        }
    }

    [Fact]
    public async Task Chat_turn_git_write_file_is_confirmed_and_replayed_with_its_content_as_written()
    {
        var args = JsonSerializer.Serialize(new { repo = "net", path = "edge.json", content = FormattedJsonFile, message = "edge" });

        // Before approval: the confirmation shows the content that would be written, exactly.
        var pending = new NocaPhase0RegressionTests.DispatchRig("git_write_file");
        await using (var kit = new RunnerTestKit(ToolCallThenAnswer("git_write_file", args), tools: (_, _) => (pending.Registry, pending.Dispatcher)))
        {
            await kit.RunAsync();
            var confirmation = Assert.Single(kit.Sink.Confirmations);
            Assert.Equal("git_write_file", confirmation.Name);
            Assert.Equal(FormattedJsonFile, JsonOf(confirmation.Args).GetProperty("content").GetString());
            Assert.Equal(0, pending.Handler.Calls);
        }

        // Approved: it runs, and the next model request replays the call with the same content.
        var approved = new NocaPhase0RegressionTests.DispatchRig("git_write_file");
        await using (var kit = new RunnerTestKit(ToolCallThenAnswer("git_write_file", args), tools: (_, _) => (approved.Registry, approved.Dispatcher)))
        {
            await kit.RunApprovedAsync("git_write_file");
            Assert.Equal(1, approved.Handler.Calls);
            var start = Assert.Single(kit.Sink.ToolStarts);
            Assert.Equal(FormattedJsonFile, JsonOf(start.Args).GetProperty("content").GetString());
            Assert.Equal(2, kit.Http.Calls);
            var replayed = RequestArguments(JsonOf(kit.Http.Requests[1])).Single(a => a.TryGetProperty("content", out _));
            Assert.Equal(FormattedJsonFile, replayed.GetProperty("content").GetString());
        }
    }

    // ═══ S5 (SF4). an IPv6 zone is part of the destination ═══

    [Theory]
    [InlineData("fe80::1%eth8", "fe80::1%eth9", false)]
    [InlineData("fe80::1%3", "fe80::1%4", false)]
    [InlineData("fe80::1%eth8", "fe80::2%eth8", false)]
    [InlineData("fe80::1%eth8", "fe80::0001%eth8", true)]
    [InlineData("fe80::1%3", "fe80:0:0:0::1%3", true)]
    [InlineData("fe80::1%3", "fe80::1%03", true)]
    [InlineData("[fe80::1%eth8]", "FE80::1%eth8", true)]
    // Written without a zone: it cannot be told apart from the zoned one, so it is the same destination (refused).
    [InlineData("fe80::1", "fe80::1%eth8", true)]
    // The equivalent-spelling and IPv4-mapped comparisons are kept.
    [InlineData("2001:db8::1", "2001:0db8::1", true)]
    [InlineData("10.0.0.1", "::ffff:10.0.0.1", true)]
    public void Ansible_addresses_keep_their_ipv6_zone(string a, string b, bool same)
    {
        Assert.Equal(same, AnsiblePlaybookSnippetHandler.SameAddress(a, b));
        Assert.Equal(same, AnsiblePlaybookSnippetHandler.SameAddress(b, a));
    }

    // ═══ S6 (SF5). a hub-gated self-call reaching a write-only field is refused by the executor ═══

    private sealed class SelfWriteIndex(params ApiOperation[] ops) : IApiSpecIndex
    {
        public Task EnsureLoadedAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task ReloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public IReadOnlyList<ApiOperation> All() => ops;
        public IReadOnlyList<ApiOperation> Search(string keyword, string? api = null, string? method = null) => ops;
        public ApiOperation? GetByOperationId(string operationId) => ops.FirstOrDefault(o => o.OperationId == operationId);
    }

    // A shared hub integration someone else owns whose base URL is this backend (Ai:SelfBaseUrl's default): its
    // operation is a self-call. The template path is the secret store's, or a {param} that reaches it.
    private static async Task<(AppDbContextHolder World, RestOperationExecutor Executor, ApiOperation Op,
        World.OkHttp Http, World.CountingAuth Auth)> GatedSelfWorldAsync(string baseUrl, string templatePath)
    {
        var db = Kit.NewDb();
        var owner = Kit.NewUser("operator");
        var me = Kit.NewUser("operator");
        var op = new ApiOperation { OperationId = "hub_store_write", Api = "self-copy", Method = "POST", Path = templatePath };
        var credentialId = Guid.NewGuid();
        db.Credentials.Add(new Credential
        {
            CredentialId = credentialId, Name = "self-cred", Type = "token", AuthMethod = Credential.AuthMethodToken, EncryptedToken = [1, 2, 3], IsActive = true,
        });
        db.Integrations.Add(new IntegrationEntity
        {
            IntegrationId = World.Low, Name = "self-copy", Slug = "self-copy", Type = "generic", BaseUrl = baseUrl,
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = owner.UserId, Visibility = ConnectionVisibility.Shared,
            AuthCredentialId = credentialId,
        });
        db.AiApiSpecs.Add(new AiApiSpec
        {
            AiApiSpecId = Guid.NewGuid(), Api = "self-copy", Content = "openapi: 3.0.0", OperationCount = 1, IntegrationId = World.Low,
            AuthType = "none", AuthConfig = "{}", IsActive = true,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var (http, auth) = (new World.OkHttp(), new World.CountingAuth());
        var executor = new RestOperationExecutor(db, new SelfWriteIndex(op), new World.CountingSecrets(),
            new RedirectRefusalMappingTests.AllowAllGuard(), me, http, auth, new ConfigurationBuilder().Build(),
            NullLogger<RestOperationExecutor>.Instance);
        return (new AppDbContextHolder(db), executor, op, http, auth);
    }

    private sealed class AppDbContextHolder(Data.Db.AppDbContext db) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => db.DisposeAsync();
    }

    [Theory]
    [InlineData("http://localhost:8080", "/api/secrets", "{}")]
    [InlineData("http://localhost:8080/api", "/{collection}", """{"collection":"secrets"}""")]
    [InlineData("http://localhost:8080", "/api/{collection}", """{"collection":"%73ecrets"}""")]
    public async Task Hub_gated_self_call_with_a_write_only_value_is_refused_and_nothing_is_sent(
        string baseUrl, string templatePath, string pathParams)
    {
        var (world, executor, op, http, auth) = await GatedSelfWorldAsync(baseUrl, templatePath);
        await using var _ = world;
        var gated = new CheckedOperation(World.Low, ToolCallGate.OperationToolSha256(op));

        // "value" is not a secret NAME: only the write-only rule of the path the call reaches refuses it.
        Assert.False(ArgScreening.SecretNamedFieldsCarryValue(Empty, Empty, JsonOf("""{"name":"noca-x","value":"plain words"}""")));
        var refused = await executor.ExecuteGatedAsync(gated, op.OperationId, JsonOf(pathParams), Empty,
            JsonOf("""{"name":"noca-x","value":"plain words"}"""), null, default);

        Assert.False(refused.Success);
        Assert.Equal(ToolCallRefusal.ScreenRefused, refused.ErrorCode);
        Assert.Contains("secret_field", refused.Error);
        Assert.Equal(0, http.Requests);
        Assert.Equal(0, auth.Calls);

        // Positive control: the same gated self-call editing metadata only (no value) is sent.
        var ok = await executor.ExecuteGatedAsync(gated, op.OperationId, JsonOf(pathParams), Empty,
            JsonOf("""{"name":"noca-x","description":"rotated quarterly"}"""), null, default);
        Assert.True(ok.Success, ok.Error);
        Assert.Equal(1, http.Requests);
    }

    // ═══ S7 (SF6). response headers that carry only an encoded echo are masked ═══

    [Theory]
    [MemberData(nameof(EncodedEchoes))]
    public async Task Rest_an_encoded_echo_of_the_credential_is_masked_in_a_response_header(string how, string echo)
    {
        using var rig = UrlCanaryHeaderRig();
        rig.Http.Reply = _ => """{"ok":true}""";
        // The headers carry the encoded form only (not the value as sent), so only the encoded-form masking can catch it.
        rig.Http.ReplyHeaders = sent =>
        [
            new("X-Echo-Encoded", echo),
            new("X-Echo-Note", $"you sent {echo} ({how})"),
            new("X-Plain", "nothing to see"),
        ];

        var result = await rig.Executor().ExecuteAsync("noca_get", Empty, Empty, default, default);

        Assert.True(result.Success, result.Error);
        Assert.Equal(UrlCanary, rig.Http.LastHeaders["X-Noca-Key"]);
        var headers = result.Headers!;
        Assert.DoesNotContain(UrlCanary, string.Join("\n", headers.Values));
        Assert.Equal(SecretRedactor.Mask, headers["X-Echo-Encoded"]);
        Assert.Contains(SecretRedactor.Mask, headers["X-Echo-Note"]);
        AssertNoCanary(JsonSerializer.Serialize(result.Headers), $"the response headers ({how})");
        // The control: an ordinary header is kept.
        Assert.Equal("nothing to see", headers["X-Plain"]);
    }

    // ═══ N1. the run's known_hosts path survives Ansible's shlex.split and OpenSSH's own word splitting ═══

    // Python's shlex.split (POSIX mode, whitespace splitting), as Ansible's ssh plugin applies it to
    // ANSIBLE_SSH_COMMON_ARGS, followed by its strip-and-drop-empty pass.
    private static List<string> AnsibleSplit(string s)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        var inWord = false;
        for (var i = 0; i < s.Length;)
        {
            var c = s[i];
            if (c is ' ' or '\t' or '\r' or '\n')
            {
                if (inWord) words.Add(word.ToString());
                word.Clear();
                inWord = false;
                i++;
                continue;
            }
            inWord = true;
            if (c == '\'')
            {
                for (i++; s[i] != '\''; i++) word.Append(s[i]);
                i++;
            }
            else if (c == '"')
            {
                for (i++; s[i] != '"'; i++)
                {
                    if (s[i] == '\\' && s[i + 1] is '"' or '\\') i++;
                    word.Append(s[i]);
                }
                i++;
            }
            else if (c == '\\')
            {
                word.Append(s[i + 1]);
                i += 2;
            }
            else
            {
                word.Append(c);
                i++;
            }
        }
        if (inWord) words.Add(word.ToString());
        return words.Select(w => w.Trim()).Where(w => w.Length > 0).ToList();
    }

    // Paths the review found broken (two spaces, a space before '#') and the other characters either layer reads.
    public static TheoryData<string> AwkwardTempRoots() => new()
    {
        "/tmp/noca a  b",
        "/tmp/noca a #b",
        "/tmp/noca 'single' quote",
        "/tmp/noca \"double\" quote",
        "/tmp/noca back\\slash",
        "/tmp/noca %d percent %%",
        "/tmp/noca $HOME dollar",
        "/tmp/plain",
    };

    private static AnsiblePlaybookSnippetHandler.RunLayout LayoutUnder(string root) =>
        new(root, Path.Combine(root, "home"), Path.Combine(root, "tmp"), Path.Combine(root, "home", ".ssh", "known_hosts"),
            Path.Combine(root, "ansible.cfg"));

    [Theory]
    [MemberData(nameof(AwkwardTempRoots))]
    public void Ansible_known_hosts_option_is_one_shlex_word_quoted_for_openssh(string root)
    {
        var layout = LayoutUnder(root);
        var env = AnsiblePlaybookSnippetHandler.ChildEnvironment(new System.Collections.Hashtable(), layout, null, null);
        var argv = AnsibleSplit(env["ANSIBLE_SSH_COMMON_ARGS"]);

        var expected = "UserKnownHostsFile=\"" + layout.KnownHostsFile.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("%", "%%") + "\"";
        Assert.Equal(new[] { "-o", "StrictHostKeyChecking=yes", "-o", expected, "-o", "GlobalKnownHostsFile=/dev/null" }, argv);
        Assert.True(AnsiblePlaybookSnippetHandler.KnownHostsPathSupported(layout.KnownHostsFile));
    }

    [Theory]
    [InlineData("/tmp/noca ${HOME} brace")]
    [InlineData("/tmp/noca\nnewline")]
    [InlineData("/tmp/noca\ttab")]
    public void Ansible_known_hosts_paths_openssh_would_expand_are_not_supported(string root) =>
        Assert.False(AnsiblePlaybookSnippetHandler.KnownHostsPathSupported(LayoutUnder(root).KnownHostsFile));

    // OpenSSH's own reading, offline (`ssh -F /dev/null -G <args> <TEST-NET address>`): the words Ansible hands ssh
    // name exactly the run's known_hosts. The negative control is the earlier form (double quotes only), which shlex
    // consumes, so OpenSSH splits the path into words — the probe can tell.
    [RequiresSshFact]
    public async Task Ssh_reads_the_known_hosts_path_back_exactly()
    {
        foreach (var root in AwkwardTempRoots().Cast<object[]>().Select(row => (string)row[0]))
        {
            var layout = LayoutUnder(root);
            var env = AnsiblePlaybookSnippetHandler.ChildEnvironment(new System.Collections.Hashtable(), layout, null, null);
            var (exit, files, stderr) = await SshKnownHostsAsync(AnsibleSplit(env["ANSIBLE_SSH_COMMON_ARGS"]));
            Assert.True(exit == 0 && files == layout.KnownHostsFile, $"ssh read [{layout.KnownHostsFile}] as [{files}] (exit {exit}): {stderr}");
        }

        var awkward = LayoutUnder("/tmp/noca a  b #c").KnownHostsFile;
        var (_, before, _) = await SshKnownHostsAsync(AnsibleSplit($"-o UserKnownHostsFile=\"{awkward}\""));
        Assert.NotEqual(awkward, before);
    }

    private static async Task<(int Exit, string? Files, string Stderr)> SshKnownHostsAsync(IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(RequiresSshFactAttribute.Ssh!)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var a in new[] { "-F", "/dev/null", "-G" }.Concat(args).Append("192.0.2.1")) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await p.WaitForExitAsync(timeout.Token);
        const string key = "userknownhostsfile ";
        var files = (await stdout).Split('\n').FirstOrDefault(l => l.StartsWith(key, StringComparison.Ordinal))?[key.Length..];
        return (p.ExitCode, files, await stderr);
    }

    // End to end: a temp root the play's ssh could not be given literally stops the step before anything is scanned,
    // written or started.
    [NocaLinuxFact]
    public async Task Ansible_on_linux_an_unsupported_temp_root_stops_the_play_before_it_starts()
    {
        var key = NewHostKey();
        using var rig = new DeviceRig(edgePin: key.Fingerprint);
        using var play = new NocaPhase0RegressionTests.AnsibleStub();
        play.Playbook($"echo run >> \"{play.Stubs.PathOf("invocations")}\"");
        var root = Path.Combine(play.Stubs.Root, "temp ${HOME} root");
        var scanner = new FixedScanner([key]);
        var handler = rig.Ansible(scanner, environments: play.Environments, tempRoot: root);

        var result = await handler.ExecuteAsync(play.Step("""{"hosts":["edge-1"]}"""), default);

        Assert.False(result.Success);
        Assert.Equal(AnsiblePlaybookSnippetHandler.UnsupportedTempPathCode, result.ErrorCode);
        Assert.Equal(0, scanner.Scans);
        Assert.Empty(play.Stubs.Lines("invocations"));
        Assert.False(Directory.Exists(root));
    }
}
