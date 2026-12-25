using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Conversation;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.Providers;
using nashira_backend.Services.Ai.RestExecutor;
using nashira_backend.Services.Ai.Secrets;
using nashira_backend.Services.Ai.SelfCorrection;
using nashira_backend.Services.Ai.Specs;
using nashira_backend.Services.Ai.Tools;
using nashira_backend.Services.Ai.Tools.Handlers;
using nashira_backend.Services.Security;
using nashira_backend.Services.Ssh;
using nashira_backend.Services.Worker;
using nashira_backend.Services.Worker.Handlers;
using nashira_backend.Services.Worker.Python;
using static nashira_backend.Tests.NocaPhase0;
using World = nashira_backend.Tests.Security.Integrations.ReloadVisibilityTests;

namespace nashira_backend.Tests;

// NOCA Phase 0, PR review round 1: regression and canary tests for blockers B1-B7 and should-fix items SF1-SF8.
// (B1's are in NocaPhase0RegressionTests / NocaPhase0CanaryInvariantTests: the secret-authoring tool lists there now name
// all five human-only tools.)
public partial class NocaPhase0PrReviewFixTests
{
    private static readonly JsonElement Empty = JsonOf("{}");

    private static bool Refused(string body, bool selfCall = true, IReadOnlySet<string>? writeOnly = null) =>
        ArgScreening.CheckOperationArguments(Empty, Empty, JsonOf(body), selfCall, writeOnlyFields: writeOnly).Refuse;

    // ═══ B2. stringified JSON fields and auth containers on self-API writes ═══

    [Theory]
    // auth_config sent as a JSON string (JsonStringOrObjectConverter accepts it): its secret-named members are material.
    [InlineData("""{"name":"nb","auth_config":"{\"method\":\"bearer\",\"token\":\"my-short-secret\"}"}""")]
    [InlineData("""{"name":"nb","auth_config":"  {\"method\":\"basic\",\"username\":\"u\",\"password\":\"pw-plain\"}"}""")]
    [InlineData("""{"name":"nb","auth_config":"{\"client_secret\":\"plain words\"}"}""")]
    // An API spec's auth_config: its "value" slot holds the credential, as an object or a string.
    [InlineData("""{"api":"x","auth_config":{"value":"plain words"}}""")]
    [InlineData("""{"api":"x","auth_type":"header","auth_config":"{\"header\":\"X-K\",\"value\":\"plain words\"}"}""")]
    // headers: a credential-carrying header with a value, as a string or an object.
    [InlineData("""{"name":"nb","headers":"{\"Authorization\":\"Token plain\"}"}""")]
    [InlineData("""{"name":"nb","headers":{"X-API-Key":"plain"}}""")]
    [InlineData("""{"name":"nb","headers":"{\"PRIVATE-TOKEN\":\"plain\"}"}""")]
    // An MCP server's secret_headers: every member is material, whatever it is called.
    [InlineData("""{"name":"m","auth_config":{"secret_headers":{"X-Thing":"plain"}}}""")]
    [InlineData("""{"name":"m","auth_config":"{\"secret_headers\":{\"X-Thing\":\"plain\"}}"}""")]
    // JSON in a string in a string.
    [InlineData("""{"outer":"{\"inner\":\"{\\\"password\\\":\\\"pw-plain\\\"}\"}"}""")]
    // An array sent as a string.
    [InlineData("""{"items":"[{\"api_key\":\"plain\"}]"}""")]
    public void Self_api_material_in_stringified_json_or_an_auth_container_is_refused(string body) =>
        Assert.True(Refused(body), body);

    [Theory]
    [InlineData("""{"name":"nb","auth_config":"{\"method\":\"api_key\",\"header\":\"X-API-Key\"}"}""")]
    [InlineData("""{"name":"nb","auth_config":{"method":"token","prefix":"Token"}}""")]
    [InlineData("""{"name":"nb","headers":"{\"Accept\":\"application/json\"}"}""")]
    [InlineData("""{"name":"nb","headers":{"Accept":"application/json","User-Agent":"nashira"}}""")]
    [InlineData("""{"name":"nb","auth_config":{"value":null},"headers":{"Authorization":""}}""")]
    [InlineData("""{"description":"{not json at all"}""")]
    [InlineData("""{"description":"[1, 2, 3]"}""")]
    public void Self_api_metadata_with_auth_shape_only_still_passes(string body) =>
        Assert.False(Refused(body), body);

    [Fact]
    public void A_write_only_field_inside_stringified_json_is_refused()
    {
        var writeOnly = new HashSet<string>(StringComparer.Ordinal) { "value" };
        Assert.True(Refused("""{"payload":"{\"value\":\"plain words\"}"}""", writeOnly: writeOnly));
        Assert.True(Refused("""{"payload":"[{\"value\":\"\"}]"}""", writeOnly: writeOnly));
        Assert.False(Refused("""{"payload":"{\"value\":null}"}""", writeOnly: writeOnly));
        Assert.False(Refused("""{"payload":"value: plain"}""", writeOnly: writeOnly));
    }

    // Nesting past the bound fails closed (as an object nested past it already did): 40 levels of objects, then a string
    // holding 40 more — each document parses on its own, together they are past the bound.
    [Fact]
    public void Stringified_json_nested_past_the_bound_is_refused()
    {
        static string Nested(int levels, string leaf) =>
            string.Concat(Enumerable.Repeat("{\"a\":", levels)) + leaf + new string('}', levels);
        var inner = JsonSerializer.Serialize(Nested(40, "\"x\""));
        Assert.True(Refused(Nested(40, inner)));
        // The control: the same shape, shallow enough, holding nothing secret, passes.
        Assert.False(Refused(Nested(10, JsonSerializer.Serialize(Nested(10, "\"x\"")))));
    }

    // End to end: the integration create on the built-in API, with the token in a stringified auth_config, is refused
    // before anything is sent; the same call with only the auth shape runs.
    [Fact]
    public async Task Self_api_integration_create_with_a_stringified_auth_config_token_is_refused_and_nothing_is_sent()
    {
        using var rig = new RestRig(baseUrl: null, authType: "none", authConfig: "{}", api: "na_integrations",
            operations: [new ApiOperation { OperationId = "integrations_create", Api = "na_integrations", Method = "POST", Path = "/api/integrations" }]);
        var refused = await rig.Executor().ExecuteAsync("integrations_create", Empty, Empty,
            JsonOf("""{"name":"nb","base_url":"https://192.0.2.7","auth_config":"{\"method\":\"bearer\",\"token\":\"my-short-secret\"}"}"""), default);

        Assert.False(refused.Success);
        Assert.Equal(ToolCallRefusal.ScreenRefused, refused.ErrorCode);
        Assert.Contains("secret_field", refused.Error);
        Assert.Equal(0, rig.Http.Calls);

        var ok = await rig.Executor().ExecuteAsync("integrations_create", Empty, Empty,
            JsonOf("""{"name":"nb","base_url":"https://192.0.2.7","auth_config":"{\"method\":\"api_key\",\"header\":\"X-API-Key\"}"}"""), default);
        Assert.True(ok.Success, ok.Error);
        Assert.Equal(1, rig.Http.Calls);
    }

    // ═══ B3. write-only fields of the path a self-call actually reaches ═══

    [Theory]
    [InlineData("POST", "http://localhost:8080/api/secrets", "value")]
    [InlineData("POST", "http://localhost:8080/api/secrets/", "value")]
    [InlineData("POST", "http://localhost:8080/api//secrets", "value")]
    [InlineData("POST", "http://localhost:8080/api/v1/../secrets", "value")]
    [InlineData("POST", "http://localhost:8080/api/./secrets", "value")]
    [InlineData("POST", "http://localhost:8080/api/%73ecrets", "value")]
    [InlineData("POST", "http://localhost:8080/api/%2573ecrets", "value")]
    [InlineData("POST", "http://localhost:8080/API/Secrets", "value")]
    [InlineData("POST", "http://localhost:8080/proxy/prefix/api/secrets", "value")]
    [InlineData("POST", "http://localhost:8080/secrets", "value")]
    [InlineData("PUT", "http://localhost:8080/api/secrets/3f1d2c4b", "value")]
    [InlineData("PUT", "http://localhost:8080/api/credential/abc", "password")]
    [InlineData("PUT", "http://localhost:8080/api/credential/abc%2F..%2F..%2Fcredential%2Fdef", "password")]
    [InlineData("POST", "http://localhost:8080/api/notifications/channels", "webhookurl")]
    [InlineData("POST", "http://localhost:8080/api/email/channels?x=1", "imappassword")]
    public void Write_only_fields_follow_the_resolved_path(string method, string url, string field) =>
        Assert.Contains(field, WriteOnlyFields.ForResolvedUrl(method, url));

    [Theory]
    [InlineData("GET", "http://localhost:8080/api/secrets")]
    [InlineData("POST", "http://localhost:8080/api/workflows")]
    [InlineData("POST", "http://localhost:8080/api/secrets/x/y/z")]
    [InlineData("POST", "not a url at all")]
    public void Other_resolved_paths_carry_no_secret_store_write_only_fields(string method, string url) =>
        Assert.DoesNotContain("value", WriteOnlyFields.ForResolvedUrl(method, url));

    // A spec whose template hides the path: a base URL carrying it, or a {param} filling a static segment.
    [Theory]
    [InlineData("http://localhost:8080/api/secrets", "/", null)]
    [InlineData("http://localhost:8080/api", "/{res}", """{"res":"secrets"}""")]
    [InlineData("http://localhost:8080", "/api/{a}/{b}", """{"a":"x","b":"..%2Fsecrets"}""")]
    [InlineData("http://localhost:8080/api/", "//secrets", null)]
    [InlineData("http://localhost:8080/api", "/%73ecrets", null)]
    public async Task Self_api_secret_store_write_through_a_disguised_path_is_refused(string baseUrl, string path, string? pathParams)
    {
        using var rig = new RestRig(baseUrl: baseUrl, authType: "none", authConfig: "{}", api: "noca-copy",
            operations: [new ApiOperation { OperationId = "copy_post", Api = "noca-copy", Method = "POST", Path = path }]);

        var result = await rig.Executor().ExecuteAsync("copy_post", pathParams is null ? Empty : JsonOf(pathParams), Empty,
            JsonOf("""{"name":"noca","value":"plain words value"}"""), default);

        Assert.False(result.Success);
        Assert.Equal(ToolCallRefusal.ScreenRefused, result.ErrorCode);
        Assert.Equal(0, rig.Http.Calls);
    }

    [Fact]
    public async Task Self_api_a_disguised_path_still_runs_metadata_writes()
    {
        using var rig = new RestRig(baseUrl: "http://localhost:8080/api/secrets", authType: "none", authConfig: "{}", api: "noca-copy",
            operations: [new ApiOperation { OperationId = "copy_post", Api = "noca-copy", Method = "POST", Path = "/" }]);

        var result = await rig.Executor().ExecuteAsync("copy_post", Empty, Empty, JsonOf("""{"name":"noca","description":"d"}"""), default);

        Assert.True(result.Success, result.Error);
        Assert.Equal(1, rig.Http.Calls);
    }

    [Theory]
    [InlineData("imap_password")]
    [InlineData("imapPassword")]
    [InlineData("webhook_url")]
    [InlineData("WebhookUrl")]
    public void Channel_material_names_are_secret_names(string name) =>
        Assert.True(SecretRedaction.SensitiveName(name));

    // ═══ B4. ssh payload references: field and presence checked before anything is decrypted ═══

    [Theory]
    // A field the credential holds nothing in (the scoped credential has no token), after a valid reference.
    [InlineData("""{"password":"${secret:credential:noca-cred:password}","enable_secret":"${secret:credential:noca-cred:token}"}""", "secret_unresolved")]
    // A field no credential has.
    [InlineData("""{"password":"${secret:credential:noca-cred:password}","key_passphrase":"${secret:credential:noca-cred:bogus}"}""", "secret_unresolved")]
    // A username that references secret material.
    [InlineData("""{"username":"${secret:credential:noca-cred:password}","password":"${secret:credential:noca-cred:password}"}""", "bad_input")]
    [InlineData("""{"username":"${secret:credential:noca-cred:private_key}"}""", "bad_input")]
    public async Task Ssh_a_bad_reference_field_fails_before_any_reference_is_decrypted(string references, string code)
    {
        using var rig = new DeviceRig();
        var (handler, runner) = rig.Ssh();
        var input = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(references)!;
        input["device"] = JsonOf("\"edge-1\"");
        input["command"] = JsonOf("\"show version\"");

        var result = await handler.ExecuteAsync(Step("ssh", JsonSerializer.Serialize(input)), default);

        Assert.False(result.Success);
        Assert.Equal(code, result.ErrorCode);
        Assert.Equal(0, rig.Protector.Decrypts);
        Assert.Equal(0, runner.Calls);
        AssertNoCanary(result.Error, "the step error");
    }

    [Fact]
    public async Task Ssh_a_username_reference_resolves_the_username_and_is_masked_like_material()
    {
        using var rig = new DeviceRig();
        var (handler, runner) = rig.Ssh();

        var result = await handler.ExecuteAsync(Step("ssh",
            """{"device":"edge-1","command":"show version","username":"${secret:credential:noca-cred:username}","password":"${secret:credential:noca-cred:password}"}"""),
            default);

        Assert.True(result.Success, result.Error);
        Assert.Equal("noca-user", runner.Last!.Username);
        Assert.Equal(Canary, runner.Last.Password);
        Assert.Equal(1, rig.Protector.Decrypts);
        var text = result.Output.GetRawText() + result.Logs + result.Error;
        Assert.Contains($"login as {SecretRedactor.Mask}", text);
        Assert.DoesNotContain("noca-user", text);
        AssertNoCanary(text, "the step result");
    }

    [Fact]
    public async Task Ssh_a_referenced_username_under_four_characters_is_not_masked_inside_text()
    {
        using var rig = new DeviceRig(scopedUsername: "ops");
        var (handler, _) = rig.Ssh();

        var result = await handler.ExecuteAsync(Step("ssh",
            """{"device":"edge-1","command":"show version","username":"${secret:credential:noca-cred:username}","password":"${secret:credential:noca-cred:password}"}"""),
            default);

        Assert.True(result.Success, result.Error);
        Assert.Contains("login as ops", result.Output.GetRawText());
        AssertNoCanary(result.Output.GetRawText(), "the step output");
    }

    [Fact]
    public void Stored_field_presence_is_read_without_decrypting()
    {
        var row = new Credential { Username = "u", EncryptedPassword = [1], EncryptedToken = null, ClientId = "" };
        Assert.True(SshSnippetHandler.StoredFieldPresent(row, "username"));
        Assert.True(SshSnippetHandler.StoredFieldPresent(row, "PASSWORD"));
        Assert.False(SshSnippetHandler.StoredFieldPresent(row, "token"));
        Assert.False(SshSnippetHandler.StoredFieldPresent(row, "client_id"));
        Assert.False(SshSnippetHandler.StoredFieldPresent(row, "private_key"));
        Assert.False(SshSnippetHandler.StoredFieldPresent(row, "anything"));
    }

    // ═══ B5. a device's own structure (parsed output) and multi-line keys ═══

    // A device whose structured output parses a "<secret> : failed" line into a property NAMED by the secret, and whose
    // text output echoes the private key with CRLF line ends and its body line by line.
    private sealed class ParsedEchoRunner : ISshCommandRunner
    {
        public int Calls;
        public bool Fail;

        public Task<SshRunOutcome> RunAsync(SshRunRequest request, CancellationToken ct)
        {
            Calls++;
            var secret = request.Password ?? request.KeyPassphrase ?? "none";
            var key = request.PrivateKey ?? string.Empty;
            var lines = key.Split('\n');
            if (Fail)
                return Task.FromResult(SshRunOutcome.Fail("auth_failed",
                    $"refused: {key.Replace("\n", "\r\n")} / {string.Join(" ", lines)}", 2));
            var parsed = JsonSerializer.SerializeToElement(new Dictionary<string, object>
            {
                [secret] = "failed",
                ["status"] = new Dictionary<string, string> { [secret + " : failed"] = "x", ["ok"] = secret },
            });
            return Task.FromResult(SshRunOutcome.Success(new SshRunResult
            {
                DeviceType = "cisco_ios",
                Results = request.Commands.Select(c => new SshCommandResult
                {
                    Command = c, Ok = true, ElapsedMs = 1, Parsed = parsed,
                    Output = $"crlf: {key.Replace("\n", "\r\n")}\nlines: {string.Join("\n", lines.Skip(1).Reverse())}\nconcat: {string.Concat(lines.Skip(1).Take(lines.Length - 2))}",
                }).ToList(),
            }));
        }
    }

    private const string PemLine1 = "NOCA-PEM-LINE-ONE-" + Canary;
    private const string PemLine2 = "NOCA-PEM-LINE-TWO-7c04d1e9a95b2f64";
    private const string Pem = "-----BEGIN OPENSSH PRIVATE KEY-----\n" + PemLine1 + "\n" + PemLine2 + "\n-----END OPENSSH PRIVATE KEY-----";

    private static DeviceConnectHandler DeviceConnect(DeviceRig rig, ISshCommandRunner runner) =>
        new(rig.Db(), new HardeningTestUser("admin"), rig.Protector, runner, RealSshPolicy(),
            new Services.Workflow.WorkflowExecutionScope(), rig.Logs.For<DeviceConnectHandler>());

    private static SshSnippetHandler SshStep(DeviceRig rig, ISshCommandRunner runner)
    {
        var db = rig.Db();
        var user = new HardeningTestUser("admin");
        return new SshSnippetHandler(db, rig.Protector, Resolver(db, rig.Protector, user, rig.Trace), runner, RealSshPolicy(), user,
            rig.Logs.For<SshSnippetHandler>());
    }

    [Fact]
    public async Task Device_connect_masks_a_password_parsed_into_a_property_name_and_keeps_the_envelope()
    {
        using var rig = new DeviceRig();
        var runner = new ParsedEchoRunner();

        var result = await DeviceConnect(rig, runner).ExecuteAsync(JsonOf("""{"device":"edge-1","commands":["show version"]}"""), default);

        var text = result.GetRawText();
        Assert.Equal(1, runner.Calls);
        AssertNoCanary(text, "the device_connect result");
        // The envelope's own names survive; inside `parsed` the echoed name is masked (positive control).
        Assert.Equal("edge-1", result.GetProperty("device").GetString());
        var row = Assert.Single(result.GetProperty("results").EnumerateArray());
        Assert.True(row.GetProperty("ok").GetBoolean());
        var parsed = row.GetProperty("parsed");
        Assert.True(parsed.TryGetProperty(SecretRedactor.Mask, out _));
        Assert.True(parsed.GetProperty("status").TryGetProperty($"{SecretRedactor.Mask} : failed", out _));
        Assert.Equal(SecretRedactor.Mask, parsed.GetProperty("status").GetProperty("ok").GetString());
    }

    [Fact]
    public async Task Ssh_step_masks_a_password_parsed_into_a_property_name()
    {
        using var rig = new DeviceRig();
        var runner = new ParsedEchoRunner();

        var result = await SshStep(rig, runner).ExecuteAsync(Step("ssh", """{"device":"edge-1","command":"show version"}"""), default);

        Assert.True(result.Success, result.Error);
        var text = result.Output.GetRawText();
        AssertNoCanary(text, "the ssh step output");
        Assert.True(Assert.Single(result.Output.GetProperty("results").EnumerateArray()).GetProperty("parsed")
            .TryGetProperty(SecretRedactor.Mask, out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Device_connect_masks_a_multi_line_private_key_echoed_with_crlf_or_line_by_line(bool fail)
    {
        using var rig = new DeviceRig(scopedAuthMethod: Credential.AuthMethodKey, scopedPassword: KeyAuthPasswordSentinel,
            scopedPrivateKey: Pem, scopedKeyPassphrase: KeyAuthPassphraseSentinel);
        var runner = new ParsedEchoRunner { Fail = fail };

        var result = await DeviceConnect(rig, runner).ExecuteAsync(JsonOf("""{"device":"edge-1","commands":["show version"]}"""), default);

        var text = result.GetRawText();
        Assert.Equal(1, runner.Calls);
        AssertNoCanary(text, "the device_connect result");
        Assert.DoesNotContain(PemLine2, text);
        Assert.DoesNotContain(KeyAuthPassphraseSentinel, text);
        Assert.Contains(SecretRedactor.Mask, text);
    }

    [Fact]
    public void Multi_line_secret_forms_cover_crlf_each_body_line_and_the_body_run_together_but_not_the_armor()
    {
        string[] material = [Pem];
        Assert.Equal(SecretRedactor.Mask, SecretRedactor.Redact(Pem.Replace("\n", "\r\n"), material));
        Assert.Equal(SecretRedactor.Mask, SecretRedactor.Redact(Pem.Replace("\n", "\r"), material));
        Assert.Equal($"a {SecretRedactor.Mask} b", SecretRedactor.Redact($"a {PemLine2} b", material));
        Assert.Equal($"a {SecretRedactor.Mask} b", SecretRedactor.Redact($"a {PemLine1 + PemLine2} b", material));
        // JSON-escaped in text, as a runner's JSON error would carry it.
        Assert.DoesNotContain(PemLine1, SecretRedactor.Redact(SecretRedactor.JsonEscaped(Pem.Replace("\n", "\r\n")), material));
        // The armor alone is public: left as it is.
        Assert.Equal("-----BEGIN OPENSSH PRIVATE KEY-----", SecretRedactor.Redact("-----BEGIN OPENSSH PRIVATE KEY-----", material));
        // A short line of a multi-line secret is not masked inside other text.
        Assert.Equal("a short b", SecretRedactor.Redact("a short b", ["first line long enough\nshort"]));
    }

    [Fact]
    public void Ssh_envelope_redaction_masks_names_only_inside_parsed_and_withholds_a_name_it_cannot_mask()
    {
        const string pw = "error";
        var envelope = JsonOf("""{"device":"edge-1","error":"error here","results":[{"command":"c","output":"error","parsed":{"error":1}}]}""");

        var redacted = SecretRedactor.RedactSshEnvelope(envelope, [pw], SshRunOutcome.ControlledFields)!.Value;

        // The envelope's names are kept even where they equal the password; inside parsed they are masked.
        Assert.Equal(
            """{"device":"edge-1","error":"[redacted] here","results":[{"command":"c","output":"[redacted]","parsed":{"[redacted]":1}}]}""",
            redacted.GetRawText());

        // A long secret in a name the redaction does not reach (outside parsed): withheld, not delivered.
        var odd = JsonOf($$$"""{"device":"edge-1","results":[{"other":{"{{{Canary}}}":1}}]}""");
        Assert.Null(SecretRedactor.RedactSshEnvelope(odd, [Canary], SshRunOutcome.ControlledFields));
    }

    [Fact]
    public void Masked_names_that_would_repeat_are_numbered()
    {
        var redacted = SecretRedactor.RedactValues(JsonOf("""{"parsed":{"aaaa":1,"bbbb":2,"[redacted]":3}}"""), ["aaaa", "bbbb"],
            untrustedContainers: SecretRedactor.SshUntrustedContainers);
        var names = redacted.GetProperty("parsed").EnumerateObject().Select(p => p.Name).ToList();
        Assert.Equal(3, names.Distinct().Count());
        Assert.DoesNotContain("aaaa", names);
        Assert.DoesNotContain("bbbb", names);
    }

    // ═══ B6. telemetry: every secret name, credential-shaped values, and every replayed call ═══

    [Fact]
    public void Telemetry_redacts_every_name_argument_screening_treats_as_secret()
    {
        foreach (var name in SecretRedaction.NormalizedNames)
            Assert.True(ToolTelemetry.SecretArgumentNames.Contains(name), $"{name} is not redacted from telemetry");
        foreach (var name in new[] { "passwd", "secret_key", "secret_access_key", "x_api_key", "X-Auth-Token", "private_token",
                     "signing_secret", "webhook_secret", "master_key", "imap_password" })
            Assert.True(ToolTelemetry.SecretArgumentNames.Contains(name), name);
    }

    private static readonly string HighEntropy = string.Concat("Zq8LmN2pXr7TvB4k", "Jd9WsF6hYc3GuA1e", "Qx5Rt0");

    private static JsonElement CanaryArgs() => JsonOf($$"""
        {
          "name": "edge-1",
          "body": {
            "passwd": "{{Canary}}",
            "x-api-key": "{{Canary}}",
            "note": "Authorization: Bearer {{Canary}}",
            "blob": "{{HighEntropy}}",
            "auth_config": "{\"method\":\"header\",\"value\":\"{{Canary}}\"}",
            "headers": {"X-Api-Token": "{{Canary}}", "Accept": "application/json"},
            "secret_headers": "{\"X-Thing\":\"{{Canary}}\"}",
            "deep": "{\"inner\":\"{\\\"signing_secret\\\":\\\"{{Canary}}\\\"}\"}"
          }
        }
        """);

    [Fact]
    public void Telemetry_redacts_credential_shaped_values_and_auth_containers_in_any_form()
    {
        var args = CanaryArgs();

        var shown = ToolTelemetry.RedactedArguments(args).GetRawText();
        AssertNoCanary(shown, "the redacted arguments");
        Assert.DoesNotContain(HighEntropy, shown);
        // Positive controls: ordinary values are kept.
        Assert.Contains("\"name\":\"edge-1\"", shown);
        Assert.Contains("application/json", shown);

        var entry = new ToolTelemetryEntry("execute_operation", args, false, JsonOf("""{"error":"refused"}"""), 1);
        AssertNoCanary(ToolTelemetry.Serialize([entry]), "ToolCallsJson");
        AssertNoCanary(JsonSerializer.Serialize(ToolRunRecord.FromTelemetry([entry])), "the ToolRunRecord");
    }

    [Theory]
    [InlineData("made_up_tool")]
    [InlineData("list_devices")]
    [InlineData("create_workflow")]
    [InlineData("execute_operation")]
    public void Every_replayed_call_is_redacted_whatever_the_tool(string tool)
    {
        var replayed = AgentConversationRunner.ReplayedCall(new ToolCallResult { Id = "c1", Name = tool, Arguments = CanaryArgs() });

        Assert.Equal(tool, replayed.Name);
        Assert.Equal("c1", replayed.Id);
        AssertNoCanary(replayed.Arguments.GetRawText(), $"the replayed {tool} call");
        Assert.Contains(ToolTelemetry.RedactedMarker, replayed.Arguments.GetRawText());
        Assert.Contains("edge-1", replayed.Arguments.GetRawText());
    }

    // ═══ B7. a command string holding line breaks is several commands ═══

    [Theory]
    [InlineData("terminal length 0\nerase startup-config")]
    [InlineData("show version\r\ndelete flash:vlan.dat")]
    [InlineData("show version\rreload")]
    [InlineData("show clock\n\nformat flash:")]
    [InlineData("show clock\u000bwrite erase")]
    public void A_destructive_line_anywhere_in_a_command_makes_it_destructive(string command)
    {
        var policy = RealSshPolicy();
        Assert.Equal(SshCommandPolicy.Destructive, policy.Classify(command));
        Assert.False(policy.Evaluate([command]).Allowed);
    }

    [Theory]
    [InlineData("show version\nshow clock", "read")]
    [InlineData("show version\n", "read")]
    [InlineData("show version\nconfigure terminal", "mutation")]
    [InlineData("\n\n", "mutation")]
    public void Multi_line_commands_take_the_most_severe_line(string command, string intent) =>
        Assert.Equal(intent, RealSshPolicy().Classify(command));

    [Fact]
    public void A_unicode_line_separator_splits_commands_too()
    {
        var command = "show version" + (char)0x2028 + "reload";
        Assert.Equal(SshCommandPolicy.Destructive, RealSshPolicy().Classify(command));
    }

    [Theory]
    [InlineData("""{"device":"edge-1","command":"show version","setup_commands":["terminal length 0\nerase startup-config"]}""")]
    [InlineData("""{"device":"edge-1","commands":["show version\r\nreload"]}""")]
    public async Task Ssh_step_refuses_a_destructive_line_injected_with_a_newline(string input)
    {
        using var rig = new DeviceRig();
        var (handler, runner) = rig.Ssh();

        var result = await handler.ExecuteAsync(Step("ssh", input), default);

        Assert.False(result.Success);
        Assert.Equal("policy_blocked", result.ErrorCode);
        Assert.Equal(0, runner.Calls);
        Assert.Equal(0, rig.Protector.Decrypts);
    }

    [Fact]
    public async Task Device_connect_refuses_a_destructive_line_injected_with_a_newline()
    {
        using var rig = new DeviceRig();
        var (tool, runner) = rig.DeviceConnect();

        var result = await tool.ExecuteAsync(JsonOf("""{"device":"edge-1","commands":["show version\nreload"]}"""), default);

        Assert.True(result.TryGetProperty("error", out _), result.GetRawText());
        Assert.Equal(0, runner.Calls);
    }

    // ═══ SF1. screening refusals and out-of-scope credentials are final: never corrected or retried ═══

    private sealed class CountingLearnings : ILearningsStore
    {
        public int Finds;
        public Task<AgentLearning?> FindBestFixAsync(string toolName, string serviceType, string errorMessage, CancellationToken ct)
        {
            Interlocked.Increment(ref Finds);
            return Task.FromResult<AgentLearning?>(null);
        }
        public Task RecordOutcomeAsync(Guid learningId, bool success, CancellationToken ct) => Task.CompletedTask;
        public Task RecordDiscoveredAsync(string errorPattern, string errorCategory, string serviceType,
            string toolName, string fixStrategy, string? fixParamsJson, CancellationToken ct) => Task.CompletedTask;
    }

    // A tool that fails with a fixed error (and code, when given).
    private sealed class FailingHandler(string name, string? code) : IToolHandler
    {
        public int Calls;
        public string Name => name;
        public string Description => "fails";
        public JsonElement ParametersSchema => JsonOf("""{"type":"object"}""");
        public Task<JsonElement> ExecuteAsync(JsonElement args, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(code is null
                ? JsonSerializer.SerializeToElement(new { error = "the call failed: field x has the wrong type" })
                : JsonSerializer.SerializeToElement(new { error = "the call failed", error_code = code }));
        }
    }

    [Fact]
    public void Screen_refusals_and_out_of_scope_credentials_are_final_codes()
    {
        Assert.True(ToolFailure.IsFinalCode(ToolCallRefusal.ScreenRefused));
        Assert.True(ToolFailure.IsFinalCode(CredentialScope.OutOfScopeCode));
    }

    [Theory]
    [InlineData("screen_refused", 0)]
    [InlineData("credential_out_of_scope", 0)]
    [InlineData(null, 1)]
    public async Task A_final_failure_never_reaches_self_correction(string? code, int expectedFinds)
    {
        var learnings = new CountingLearnings();
        var handler = new FailingHandler("delete_credential", code);
        var d = new NocaPhase0RegressionTests.DispatchRig(handler, learnings: learnings);

        var output = await d.Dispatcher.DispatchAsync("delete_credential", JsonOf("""{"credential_id":"x"}"""), default);

        Assert.False(output.Success);
        Assert.Equal(1, handler.Calls);
        // The positive control (no code: an ordinary failure) shows the store is consulted when correction applies.
        Assert.Equal(expectedFinds, learnings.Finds);
    }

    [Fact]
    public async Task A_screened_execute_operation_is_final_and_its_arguments_never_reach_self_correction()
    {
        using var rig = new RestRig();
        var learnings = new CountingLearnings();
        var d = new NocaPhase0RegressionTests.DispatchRig(new ExecuteOperationHandler(rig.Executor()), learnings: learnings);

        var output = await d.Dispatcher.DispatchAsync("execute_operation",
            JsonOf("""{"operation_id":"noca_post","path_params":{"id":"1"},"body":{"x":"${secret:secret:noca-canary:value}"}}"""), default);

        Assert.False(output.Success);
        Assert.Equal(ToolCallRefusal.ScreenRefused, output.Result.GetProperty("error_code").GetString());
        Assert.Equal(0, learnings.Finds);
        Assert.Equal(0, rig.Http.Calls);
    }

    [Fact]
    public async Task Device_connect_reports_an_out_of_scope_credential_as_final()
    {
        using var rig = new DeviceRig();
        var (tool, runner) = rig.DeviceConnect();
        var learnings = new CountingLearnings();
        var d = new NocaPhase0RegressionTests.DispatchRig(tool, learnings: learnings);

        var output = await d.Dispatcher.DispatchAsync("device_connect", JsonOf("""{"device":"outside-1","commands":["show version"]}"""), default);

        Assert.False(output.Success);
        Assert.Equal(CredentialScope.OutOfScopeCode, output.Result.GetProperty("error_code").GetString());
        Assert.Equal(CredentialScope.OutOfScopeCode, output.Result.GetProperty("error_kind").GetString());
        Assert.Equal(0, learnings.Finds);
        Assert.Equal(0, runner.Calls);
        Assert.Equal(0, rig.Protector.Decrypts);
    }

    // ═══ SF2. the production SSH runner masks the first attempt's error before logging the fallback ═══

    [NocaLinuxFact]
    public async Task Ssh_runner_masks_session_material_in_the_fallback_log_and_outcome()
    {
        using var stubs = new StubDir();
        // A "runner" that fails the way paramiko refuses an ssh-rsa-only peer, echoing the login it was handed.
        var runnerScript = stubs.Script("runner.sh", $"""
            cat > /dev/null
            echo "connect failed: Incompatible ssh peer (no acceptable host key) logging in with {Canary} / {PemLine2}" >&2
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
        var runner = new SshCommandRunner(config, logs.For<SshCommandRunner>(), environments);

        var outcome = await runner.RunAsync(new SshRunRequest
        {
            Host = InScopeIp, Username = "noca-user", Password = Canary, PrivateKey = Pem, Commands = ["show version"], TimeoutSeconds = 5,
        }, default);

        Assert.False(outcome.Ok);
        // The fallback ran (positive control), and its log line and the outcome's record of the first error are masked.
        Assert.Contains("ssh.runner.env_fallback", logs.All());
        // The runner's stderr is classified, never logged: nothing of it (masked or not) is in the log lines.
        Assert.Contains("stderr_class=incompatible_host_key", logs.All());
        AssertNoCanary(logs.All(), "the runner's log lines");
        Assert.DoesNotContain(PemLine2, logs.All());
        Assert.NotNull(outcome.SshEnvFallbackError);
        AssertNoCanary(outcome.SshEnvFallbackError, "the fallback error on the outcome");
    }

    // ═══ SF3. Ansible: no OpenSSH multiplexing, extra-vars from a private file ═══

    [Fact]
    public async Task Ansible_config_turns_off_openssh_multiplexing()
    {
        var root = Path.Combine(Path.GetTempPath(), $"noca-cfg-{Guid.NewGuid():N}");
        try
        {
            var layout = await AnsiblePlaybookSnippetHandler.PrepareRunDirectoryAsync(root, "", default);
            var cfg = await File.ReadAllTextAsync(layout.ConfigFile);
            Assert.Contains("[ssh_connection]", cfg);
            Assert.Contains("ssh_args = -F /dev/null -o ControlMaster=no -o ControlPersist=no", cfg);
            var env = AnsiblePlaybookSnippetHandler.ChildEnvironment(new System.Collections.Hashtable(), layout, null, null);
            Assert.Equal(AnsiblePlaybookSnippetHandler.SshArgs, env["ANSIBLE_SSH_ARGS"]);
            Assert.Contains($"UserKnownHostsFile=\"{layout.KnownHostsFile}\"", env["ANSIBLE_SSH_COMMON_ARGS"]);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [NocaLinuxFact]
    public async Task Ansible_on_linux_extra_vars_reach_the_play_from_an_owner_only_file_never_the_command_line()
    {
        const string marker = "noca-extra-var-91c2e5";
        var key = NewHostKey();
        using var rig = new DeviceRig(edgePin: key.Fingerprint);
        using var play = new NocaPhase0RegressionTests.AnsibleStub();
        play.Playbook($"""
            printf '%s\n' "$@" > "{play.Stubs.PathOf("argv")}"
            f=$(printf '%s' "$5" | cut -c2-)
            stat -c %a "$f" > "{play.Stubs.PathOf("extra-mode")}"
            cat "$f" > "{play.Stubs.PathOf("extra-content")}"
            echo "$f" > "{play.Stubs.PathOf("extra-path")}"
            grep -c 'ControlMaster=no' "$ANSIBLE_CONFIG" > "{play.Stubs.PathOf("cfg")}"
            echo "$ANSIBLE_SSH_ARGS" > "{play.Stubs.PathOf("ssh-args")}"
            echo "PLAY RECAP ***"
            echo "{InScopeIp}              : ok=1    changed=0    unreachable=0    failed=0"
            """);

        var step = await play.Handler(rig, new FixedScanner([key])).ExecuteAsync(
            play.Step($$"""{"hosts":["edge-1"],"marker":"{{marker}}"}"""), default);

        Assert.True(step.Success, step.Error);
        var argv = play.Stubs.Lines("argv");
        Assert.Equal("--extra-vars", argv[3]);
        Assert.StartsWith("@", argv[4]);
        Assert.EndsWith("extra-vars.json", argv[4]);
        Assert.DoesNotContain(argv, a => a.Contains(marker, StringComparison.Ordinal));
        Assert.Equal("600", Assert.Single(play.Stubs.Lines("extra-mode")));
        Assert.Contains(marker, Assert.Single(play.Stubs.Lines("extra-content")));
        Assert.Equal("1", Assert.Single(play.Stubs.Lines("cfg")));
        Assert.Equal(AnsiblePlaybookSnippetHandler.SshArgs, Assert.Single(play.Stubs.Lines("ssh-args")));
        Assert.False(File.Exists(Assert.Single(play.Stubs.Lines("extra-path"))));
        Assert.Empty(Directory.EnumerateFileSystemEntries(play.TempRoot));
    }

    // ═══ SF4. Ansible: decrypt failures fail closed; one address in any spelling is one address ═══

    private sealed class ThrowingProtector : ISecretProtector
    {
        public byte[]? Encrypt(string? plaintext) => throw new InvalidOperationException("no");
        public string? Decrypt(byte[]? ciphertext) => throw new System.Security.Cryptography.CryptographicException("bad key ring");
    }

    private sealed class NullProtector : ISecretProtector
    {
        public byte[]? Encrypt(string? plaintext) => null;
        public string? Decrypt(byte[]? ciphertext) => null;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ansible_a_password_that_cannot_be_decrypted_fails_the_step_before_anything_starts(bool throws)
    {
        using var rig = new DeviceRig();
        var scanner = new FixedScanner([]);
        var handler = new AnsiblePlaybookSnippetHandler(rig.Db(), throws ? new ThrowingProtector() : new NullProtector(),
            new HardeningTestUser("admin"), rig.Logs.For<AnsiblePlaybookSnippetHandler>(), null, hostKeys: scanner);

        var (_, failure) = await handler.ResolveTargetsAsync(JsonOf("""{"hosts":["edge-1"]}"""), "draft", default);

        Assert.NotNull(failure);
        Assert.False(failure!.Success);
        Assert.Equal(AnsiblePlaybookSnippetHandler.DecryptFailedCode, failure.ErrorCode);
        Assert.Equal(0, scanner.Scans);
        Assert.Contains("workflow.ansible.decrypt_failed", rig.Logs.All());
        // A host decision with a fixed message: kept when a step's output is withheld.
        Assert.Equal(AnsiblePlaybookSnippetHandler.DecryptFailedCode, StepOutputPrivacy.Withhold(failure).ErrorCode);
    }

    [Theory]
    [InlineData("2001:db8::1", "2001:0db8:0000:0000:0000:0000:0000:0001", true)]
    [InlineData("2001:db8::1", "2001:DB8::1", true)]
    [InlineData("[2001:db8::1]", "2001:db8::1", true)]
    [InlineData("10.0.0.1", "::ffff:10.0.0.1", true)]
    [InlineData(" 10.0.0.1 ", "10.0.0.1", true)]
    [InlineData("10.0.0.1", "10.0.0.2", false)]
    [InlineData("2001:db8::1", "2001:db8::2", false)]
    [InlineData("edge.example", "EDGE.example", true)]
    public void Ansible_addresses_compare_as_addresses(string a, string b, bool same) =>
        Assert.Equal(same, AnsiblePlaybookSnippetHandler.SameAddress(a, b));

    [Theory]
    [InlineData("2001:db8::1", "2001:0db8::1")]
    [InlineData(InScopeIp, "::ffff:" + InScopeIp)]
    public async Task Ansible_two_devices_on_one_address_in_different_spellings_are_refused(string first, string second)
    {
        var key = NewHostKey();
        using var rig = new DeviceRig(edgePin: key.Fingerprint);
        rig.AddDevice("edge-a", first, key.Fingerprint);
        rig.AddDevice("edge-b", second, key.Fingerprint);
        // The scoped credential covers both documentation ranges, so the first device is a valid target.
        await using (var db = rig.Db())
        {
            (await db.Credentials.SingleAsync(c => c.CredentialId == rig.ScopedCredentialId)).AllowedHosts = Scope + ",2001:db8::/32";
            await db.SaveChangesAsync();
        }
        var before = rig.Protector.Decrypts;

        var (_, failure) = await rig.Ansible().ResolveTargetsAsync(JsonOf("""{"hosts":["edge-a","edge-b"]}"""), "draft", default);

        Assert.NotNull(failure);
        Assert.Equal(AnsiblePlaybookSnippetHandler.DuplicateTargetAddressCode, failure!.ErrorCode);
        // Refused before the second device's credential was read.
        Assert.Equal(before + 1, rig.Protector.Decrypts);
    }

    // ═══ SF5. hub-gated API operations are screened for secret authoring too ═══

    [Theory]
    [InlineData("""{"password":"plain words"}""")]
    [InlineData("""{"auth_config":"{\"value\":\"plain words\"}"}""")]
    [InlineData("""{"headers":{"Authorization":"Token plain"}}""")]
    public async Task Hub_gate_refuses_secret_named_fields_on_an_api_operation_before_anything_is_sent(string body)
    {
        var world = await World.ApiWorldAsync();
        await using var _db = world.Db;
        var (secrets, http, auth) = (new World.CountingSecrets(), new World.OkHttp(), new World.CountingAuth());
        var handler = new ExecuteOperationHandler(World.Executor(world.Db, world.Me, world.Index, secrets, http, auth));
        var dispatcher = World.Dispatcher(world.Db, world.Me, handler, World.RealGate(world.Db, world.Me, world.Index));

        var output = await dispatcher.DispatchAsync("execute_operation",
            JsonSerializer.SerializeToElement(new { operation_id = "get_status", body = JsonOf(body) }), default);

        Assert.False(output.Success);
        Assert.Equal(ToolCallRefusal.ScreenRefused, output.Result.GetProperty("error_code").GetString());
        Assert.Equal(0, http.Requests);
        Assert.Equal(0, auth.Calls);
    }

    [Fact]
    public async Task Hub_gated_executor_refuses_a_secret_named_field_even_past_the_gate()
    {
        var world = await World.ApiWorldAsync();
        await using var _db = world.Db;
        var (secrets, http, auth) = (new World.CountingSecrets(), new World.OkHttp(), new World.CountingAuth());
        var executor = World.Executor(world.Db, world.Me, world.Index, secrets, http, auth);

        var refused = await executor.ExecuteGatedAsync(World.Checked(world), "get_status", Empty, Empty,
            JsonOf("""{"token":"plain words"}"""), null, default);
        Assert.False(refused.Success);
        Assert.Equal(ToolCallRefusal.ScreenRefused, refused.ErrorCode);
        Assert.Equal(0, http.Requests);

        // Positive control: the same gated call without the field runs.
        var ok = await executor.ExecuteGatedAsync(World.Checked(world), "get_status", Empty, Empty, JsonOf("""{"name":"x"}"""), null, default);
        Assert.True(ok.Success, ok.Error);
        Assert.Equal(1, http.Requests);
    }

    [Fact]
    public void Write_only_and_secret_named_helpers_answer_on_every_part()
    {
        var writeOnly = new HashSet<string>(StringComparer.Ordinal) { "value" };
        Assert.True(ArgScreening.WriteOnlyFieldsCarryValue(Empty, JsonOf("""{"value":""}"""), default, writeOnly));
        Assert.True(ArgScreening.WriteOnlyFieldsCarryValue(Empty, Empty, JsonOf("""{"a":{"value":"x"}}"""), writeOnly));
        Assert.False(ArgScreening.WriteOnlyFieldsCarryValue(Empty, Empty, JsonOf("""{"value":null}"""), writeOnly));
        Assert.True(ArgScreening.SecretNamedFieldsCarryValue(JsonOf("""{"api_key":"k"}"""), Empty, default));
        Assert.False(ArgScreening.SecretNamedFieldsCarryValue(Empty, Empty, JsonOf("""{"name":"k"}""")));
    }

    // ═══ SF6. GUID-shaped secrets; encoded echoes; short secrets echoed as a whole property name ═══

    [Theory]
    [InlineData("token")]
    [InlineData("api_key")]
    [InlineData("password")]
    [InlineData("client_secret")]
    public void A_guid_under_a_secret_name_is_material(string name) =>
        Assert.True(Refused($$"""{"{{name}}":"3f1d2c4b-0000-4000-8000-000000000001"}""", selfCall: false));

    [Fact]
    public void A_guid_naming_a_credential_row_is_a_reference()
    {
        Assert.False(Refused("""{"credential":"3f1d2c4b-0000-4000-8000-000000000001"}""", selfCall: false));
        Assert.True(Refused("""{"credential":"some literal material"}""", selfCall: false));
    }

    private static string LowerHex(string s) =>
        System.Text.RegularExpressions.Regex.Replace(s, "%[0-9A-F]{2}", m => m.Value.ToLowerInvariant());

    public static TheoryData<string, string> EncodedEchoes() => new()
    {
        { "solidus-escaped JSON", SecretRedactor.JsonEscaped(UrlCanary).Replace("/", "\\/") },
        { "solidus-escaped JSON (.NET encoder)", JsonEncodedText.Encode(UrlCanary).ToString().Replace("/", "\\/") },
        { "lower-case percent-encoding", LowerHex(Uri.EscapeDataString(UrlCanary)) },
        { "form encoding", System.Net.WebUtility.UrlEncode(UrlCanary) },
        { "lower-case form encoding", LowerHex(System.Net.WebUtility.UrlEncode(UrlCanary)) },
    };

    private static RestRig UrlCanaryHeaderRig() =>
        new(baseUrl: "https://203.0.113.20", authType: "token",
            authConfig: """{"value":"${secret:secret:noca-url-canary:value}","header":"X-Noca-Key","prefix":""}""");

    [Theory]
    [MemberData(nameof(EncodedEchoes))]
    public async Task Rest_an_encoded_echo_of_the_credential_is_masked_in_a_text_body(string how, string echo)
    {
        using var rig = UrlCanaryHeaderRig();
        rig.Http.Reply = _ => $"you sent {echo} ({how})";
        rig.Http.ReplyMediaType = "text/plain";

        var result = await rig.Executor().ExecuteAsync("noca_get", Empty, Empty, default, default);

        Assert.True(result.Success, result.Error);
        Assert.Equal(UrlCanary, rig.Http.LastHeaders["X-Noca-Key"]);
        Assert.Contains(SecretRedactor.Mask, result.Body.GetRawText());
        AssertNoCanary(result.Body.GetRawText(), $"the response body ({how})");
        AssertNoCanary(JsonSerializer.Serialize(result.Headers), "the response headers");
    }

    [Theory]
    [MemberData(nameof(EncodedEchoes))]
    public async Task Rest_an_encoded_echo_of_the_credential_is_masked_in_a_json_value(string how, string echo)
    {
        using var rig = UrlCanaryHeaderRig();
        // Written into the JSON as is (each form is valid JSON string content), so the value reads back decoded only
        // where the form is a JSON escape.
        rig.Http.Reply = _ => "{\"note\":\"you sent " + echo.Replace("\"", "\\\"") + "\"}";

        var result = await rig.Executor().ExecuteAsync("noca_get", Empty, Empty, default, default);

        Assert.True(result.Success, result.Error);
        AssertNoCanary(result.Body.GetRawText(), $"the response body ({how})");
    }

    [Theory]
    [InlineData(5)]
    [InlineData(9)]
    [InlineData(14)]
    public async Task Rest_a_cut_through_a_solidus_escaped_echo_leaves_no_part_of_it(int cutAt)
    {
        const string secret = "violet/harbor lantern quietly";
        using var rig = new RestRig(baseUrl: "https://203.0.113.20", authType: "token",
            authConfig: """{"value":"${secret:secret:noca-slash:value}","header":"X-Noca-Key","prefix":""}""");
        rig.Db.Secrets.Add(new Secret { SecretId = Guid.NewGuid(), Name = "noca-slash", EncryptedValue = Encoding.UTF8.GetBytes(secret) });
        rig.Db.SaveChanges();
        var enc = secret.Replace("/", "\\/");
        var head = "{\"note\":\"you sent " + enc + " then ";
        var padLength = ResultScreening.MaxResultChars - head.Length - cutAt;
        var pad = string.Concat(Enumerable.Repeat("lorem ", padLength / 6 + 1))[..(padLength - 1)] + " ";
        rig.Http.Reply = _ => head + pad + enc + " and more\"}";

        var result = await rig.Executor().ExecuteAsync("noca_get", Empty, Empty, default, default);

        Assert.True(result.Success, result.Error);
        Assert.True(result.Truncated);
        var text = result.Body.GetRawText();
        Assert.Contains(SecretRedactor.Mask, text);
        Assert.Contains("lorem lorem", text);
        Assert.DoesNotContain("violet", text);
        Assert.DoesNotContain("harbor", text);
    }

    [Theory]
    [InlineData("p4ssw0rd")]
    [InlineData("status")]
    [InlineData("tokn")]
    public async Task Rest_a_short_credential_echoed_as_a_whole_property_name_withholds_the_body(string token)
    {
        using var rig = new RestRig(authConfig: $$"""{"value":"{{token}}"}""");
        rig.Http.Reply = _ => JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["ok"] = true,
            ["sessions"] = new Dictionary<string, string> { [token] = "active" },
        });

        var result = await rig.Executor().ExecuteAsync("noca_get", Empty, Empty, default, default);

        Assert.True(result.Body.TryGetProperty("withheld", out _), result.Body.GetRawText());
        Assert.DoesNotContain(token, result.Body.GetRawText());
    }

    [Fact]
    public async Task Rest_a_short_credential_inside_a_longer_property_name_is_a_coincidence()
    {
        using var rig = new RestRig(authConfig: """{"value":"data"}""");
        rig.Http.Reply = _ => """{"metadata":{"count":1},"note":"data"}""";

        var result = await rig.Executor().ExecuteAsync("noca_get", Empty, Empty, default, default);

        Assert.True(result.Success, result.Error);
        Assert.Equal("""{"metadata":{"count":1},"note":"[redacted]"}""", result.Body.GetRawText());
    }

    // ═══ SF7. a stored tool record keeps a screened result ═══

    [Fact]
    public void Tool_run_record_screens_a_platform_result_before_clipping_it()
    {
        var entry = new ToolTelemetryEntry("list_devices", Empty, true,
            JsonOf($$"""{"access_token":"{{Canary}}","note":"Authorization: Bearer {{Canary}}","blob":"{{HighEntropy}}","name":"edge-1"}"""), 1);

        var stored = Assert.Single(ToolRunRecord.FromTelemetry([entry]));

        Assert.True(stored.Trusted);
        Assert.NotNull(stored.Result);
        Assert.Contains(SecretRedaction.Marker, stored.Result);
        AssertNoCanary(stored.Result, "the stored tool record");
        Assert.DoesNotContain(HighEntropy, stored.Result);
        AssertNoCanary(ToolRunRecord.Render([stored]), "the rendered tool record");
    }

    // ═══ SF8. OAuth echo masking; exact retained prefixes at any byte boundary ═══

    [Fact]
    public async Task Rest_an_oauth_access_token_is_masked_out_of_the_response()
    {
        using var rig = new RestRig(linkedAuthMethod: Credential.AuthMethodOAuth2);

        var result = await rig.Executor().ExecuteAsync("noca_get", Empty, Empty, default, default);

        Assert.True(result.Success, result.Error);
        // The grant ran and its token was sent (positive controls).
        Assert.Equal(1, rig.OAuth.Grants);
        Assert.Equal($"Bearer {RestRig.OAuthToken}", rig.Http.LastAuthorization);
        Assert.Contains(SecretRedactor.Mask, result.Body.GetRawText());
        AssertNoCanary(result.Body.GetRawText(), "the response body");
        AssertNoCanary(JsonSerializer.Serialize(result.Headers), "the response headers");
        Assert.DoesNotContain(RestRig.OAuthToken, result.Body.GetRawText());
    }

    private static RestRig HeaderSecretRig(string secret)
    {
        var rig = new RestRig(baseUrl: "https://203.0.113.20", authType: "token",
            authConfig: """{"value":"${secret:secret:noca-cut:value}","header":"X-Noca-Key","prefix":""}""");
        rig.Db.Secrets.Add(new Secret { SecretId = Guid.NewGuid(), Name = "noca-cut", EncryptedValue = Encoding.UTF8.GetBytes(secret) });
        rig.Db.SaveChanges();
        return rig;
    }

    // A text body that echoes the secret whole, then again so that the read cap (in BYTES) falls `cutBytes` bytes into
    // the second echo. Returns the body and exactly what the cut-back must keep: everything before the second echo,
    // the first one masked.
    private static (string Body, string Kept) CutAtByte(string secret, int cutBytes)
    {
        var head = "you sent " + secret + " then ";
        var echoStart = ResultScreening.MaxResultChars - cutBytes;
        var padLength = echoStart - Encoding.UTF8.GetByteCount(head);
        var pad = string.Concat(Enumerable.Repeat("lorem ", padLength / 6 + 1))[..(padLength - 1)] + " ";
        return (head + pad + secret + " and more text", "you sent " + SecretRedactor.Mask + " then " + pad);
    }

    private static readonly string Multibyte = "ñandú €" + char.ConvertFromUtf32(0x1F511) + " olé señal";

    [Theory]
    [InlineData("violet harbor lantern quietly")]
    [InlineData("ñandú € olé señal")]
    [InlineData("multibyte-with-emoji")]
    public async Task Rest_a_cut_at_every_byte_of_an_echo_keeps_exactly_the_text_before_it(string which)
    {
        var secret = which == "multibyte-with-emoji" ? Multibyte : which;
        var bytes = Encoding.UTF8.GetByteCount(secret);
        for (var cut = 1; cut < bytes; cut++)
        {
            using var rig = HeaderSecretRig(secret);
            var (body, kept) = CutAtByte(secret, cut);
            rig.Http.Reply = _ => body;
            rig.Http.ReplyMediaType = "text/plain";

            var result = await rig.Executor().ExecuteAsync("noca_get", Empty, Empty, default, default);

            Assert.True(result.Success, result.Error);
            Assert.True(result.Truncated, $"cut {cut}");
            Assert.Equal(kept + RestOperationExecutor.TruncatedMarker, result.Body.GetProperty("raw").GetString());
        }
    }

    [Fact]
    public async Task Rest_a_json_body_cut_at_every_byte_of_a_multibyte_echo_keeps_no_part_of_it()
    {
        var bytes = Encoding.UTF8.GetByteCount(Multibyte);
        for (var cut = 1; cut < bytes; cut++)
        {
            using var rig = HeaderSecretRig(Multibyte);
            var (text, _) = CutAtByte(Multibyte, cut + "{\"note\":\"".Length);
            rig.Http.Reply = _ => "{\"note\":\"" + text + "\"}";

            var result = await rig.Executor().ExecuteAsync("noca_get", Empty, Empty, default, default);

            Assert.True(result.Success, result.Error);
            Assert.True(result.Truncated);
            var raw = result.Body.GetProperty("raw").GetString()!;
            foreach (var part in new[] { "ñ", "ú", "€", char.ConvertFromUtf32(0x1F511), "señ", "olé" })
                Assert.False(raw.Contains(part, StringComparison.Ordinal), $"'{part}' survived a cut at byte {cut}");
            Assert.Contains("lorem lorem", raw);
        }
    }
}
