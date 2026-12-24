using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Services.Ai.Conversation;
using nashira_backend.Services.Ai.Secrets;
using nashira_backend.Services.Ai.Tools.Handlers;
using nashira_backend.Services.Worker.Handlers;
using static nashira_backend.Tests.NocaPhase0;

namespace nashira_backend.Tests;

// The canary-secret invariant (NOCA Phase 0): a sentinel stored in the credential and secret stores must never
// appear in what the model is given (tool results, errors), in what is recorded (telemetry, ToolCallsJson, the
// ToolRunRecord replayed to the model, audit rows, trace events, log lines), or in a child process's environment —
// across the REST, SSH, Ansible and secret-tool paths, on the refused paths and on the allowed ones alike.
//
// Every "never" here has a positive control beside it: the sink a test reads is shown to have received the record it
// is checked for (a non-empty ToolCallsJson naming the tool, an audit row written by the same dispatcher, a trace
// event, a log line, the tool_start / tool_result events, the next model request, the step's output), so an assertion
// cannot pass merely because nothing was written. Where a sink is meant to receive nothing (no secret.access trace for
// a call refused before any resolution), the test asserts it is empty instead. Where production orchestration
// persists the record (a chat turn's model requests, events, AgentTurn and conversation rows, a workflow step's
// NodeExecution), it is driven end to end.
public class NocaPhase0CanaryInvariantTests
{
    // What the model and the records would get for one tool call, built with the helpers the conversation runner
    // persists through (ToolTelemetry, ToolRunRecord). Each record is shown to carry the call before it is searched.
    private static void AssertCallLeaksNothing(string tool, JsonElement args, JsonElement result, bool ok)
    {
        Assert.NotEqual(JsonValueKind.Undefined, result.ValueKind);
        AssertNoCanary(result.GetRawText(), $"{tool}'s result");
        var entry = new ToolTelemetryEntry(tool, args, ok, result, 1);
        var calls = ToolTelemetry.Serialize([entry]);
        Assert.Contains($"\"{tool}\"", calls);
        AssertNoCanary(calls, $"{tool}'s ToolCallsJson");
        var record = ToolRunRecord.FromTelemetry([entry]);
        Assert.Single(record);
        AssertNoCanary(JsonSerializer.Serialize(record), $"{tool}'s ToolRunRecord");
        var rendered = ToolRunRecord.Render(record);
        Assert.Contains(tool, rendered);
        AssertNoCanary(rendered, $"{tool}'s rendered record");
    }

    // ─── REST (execute_operation) ───

    [Theory]
    [InlineData("""{"operation_id":"noca_post","path_params":{"id":"1"},"body":{"echo":"${secret:secret:noca-canary:value}"}}""")]
    [InlineData("""{"operation_id":"noca_post","path_params":{"id":"${secret:credential:noca-cred:password}"}}""")]
    [InlineData("""{"operation_id":"noca_post","path_params":{"id":"1"},"query_params":{"q":"${secret:credential:noca-cred:password}"}}""")]
    public async Task Rest_a_model_asking_for_the_canary_never_gets_it(string args)
    {
        using var rig = new RestRig();
        var tool = new ExecuteOperationHandler(rig.Executor());
        var a = JsonOf(args);

        var result = await tool.ExecuteAsync(a, default);

        AssertCallLeaksNothing("execute_operation", a, result, ok: false);
        Assert.Equal(0, rig.Http.Calls);
        // Intentionally absent: the call is refused before any secret is resolved, so no secret.access is traced.
        Assert.Empty(rig.Trace.Events);
        // The refusal is logged (positive control), without the canary.
        Assert.Contains("rest.executor", rig.Logs.All());
        AssertNoCanary(rig.Logs.All(), "log lines");
    }

    [Theory]
    [InlineData(System.Net.HttpStatusCode.OK)]
    [InlineData(System.Net.HttpStatusCode.Unauthorized)]
    [InlineData(System.Net.HttpStatusCode.InternalServerError)]
    public async Task Rest_an_upstream_echoing_the_authenticated_request_never_returns_the_canary(System.Net.HttpStatusCode status)
    {
        using var rig = new RestRig();
        rig.Http.Status = status;
        var tool = new ExecuteOperationHandler(rig.Executor());
        var a = JsonOf("""{"operation_id":"noca_get"}""");

        var result = await tool.ExecuteAsync(a, default);

        // It was sent (that is what the spec's auth slot is for) ...
        Assert.Equal(1, rig.Http.Calls);
        Assert.Contains(Canary, rig.Http.LastAuthorization);
        // ... and none of it came back.
        AssertCallLeaksNothing("execute_operation", a, result, ok: status == System.Net.HttpStatusCode.OK);
        // Expected and present: the auth slot's resolution is traced (which secret, its length), never its value.
        Assert.Contains("secret.access", rig.Trace.All());
        Assert.Contains("noca-canary", rig.Trace.All());
        AssertNoCanary(rig.Trace.All(), "trace events");
        Assert.Contains("rest.executor.end", rig.Logs.All());
        AssertNoCanary(rig.Logs.All(), "log lines");
    }

    // Every supported place resolved auth material goes, whatever an administrator called it: a custom-named spec
    // header, a linked integration's custom-named api-key header, a secret reference in the spec's or the
    // integration's base URL (one with characters a URL escapes). The upstream echoes all of it; none comes back.
    // Positive controls: the operation really succeeded (HTTP 200, success true, the executor's completion log), and
    // each secret reference resolved is traced exactly once. The linked integration's credential is not a reference:
    // it is read through the integration's link and decrypted directly, so it leaves no secret.access trace — for the
    // api-key configuration none is expected, and that is asserted rather than passing on an empty trace.
    [Theory]
    [InlineData("spec-header", new[] { "noca-canary" }, 1)]
    [InlineData("linked-api-key-header", new string[0], 1)]
    [InlineData("spec-base-url", new[] { "noca-url-canary" }, 1)]
    [InlineData("linked-base-url", new[] { "noca-url-canary" }, 2)]
    public async Task Rest_an_upstream_echoing_custom_header_or_base_url_material_never_returns_the_canary(
        string configuration, string[] tracedReferences, int decrypts)
    {
        using var rig = configuration switch
        {
            "spec-header" => new RestRig(authType: "header",
                authConfig: """{"header":"X-Tenant-Ident","value":"${secret:secret:noca-canary:value}"}"""),
            "linked-api-key-header" => new RestRig(linkedAuthMethod: Data.Models.Credential.AuthMethodApiKey,
                linkedApiKeyHeader: "X-Tenant-Ident"),
            "spec-base-url" => new RestRig(baseUrl: "https://203.0.113.20/t/${secret:secret:noca-url-canary:value}",
                authType: "none", authConfig: "{}"),
            _ => new RestRig(linkedAuthMethod: Data.Models.Credential.AuthMethodToken,
                linkedBaseUrl: "https://203.0.113.30/api?key=${secret:secret:noca-url-canary:value}",
                linkedMaterial: "noca-linked-token"),
        };
        var tool = new ExecuteOperationHandler(rig.Executor());
        var a = JsonOf("""{"operation_id":"noca_get"}""");

        var result = await tool.ExecuteAsync(a, default);

        // It was sent, and the operation succeeded ...
        Assert.Equal(1, rig.Http.Calls);
        Assert.Contains(Canary, rig.Http.LastUri + "\n" + JsonSerializer.Serialize(rig.Http.LastHeaders));
        Assert.True(result.GetProperty("success").GetBoolean(), result.GetRawText());
        Assert.Equal(200, result.GetProperty("status_code").GetInt32());
        Assert.Contains("rest.executor.end operation_id=noca_get status=200", rig.Logs.All());
        // ... each reference resolved was traced once (which secret, never its value), and the material read once ...
        var accesses = rig.Trace.Events.Where(e => e.Contains(" secret.access ", StringComparison.Ordinal)).ToList();
        Assert.Equal(tracedReferences.Length, accesses.Count);
        foreach (var reference in tracedReferences)
            Assert.Single(accesses, e => e.Contains($"\"id_or_name\":\"{reference}\"", StringComparison.Ordinal));
        if (tracedReferences.Length == 0) Assert.Empty(accesses);
        Assert.Equal(decrypts, rig.Protector.Decrypts);
        // ... and none of it came back, in the result or anything recorded from it.
        AssertCallLeaksNothing("execute_operation", a, result, ok: result.GetProperty("success").GetBoolean());
        AssertNoCanary(rig.Trace.All(), "trace events");
        AssertNoCanary(rig.Logs.All(), "log lines");
    }

    [Fact]
    public async Task Rest_basic_auth_echoed_in_every_form_never_returns_the_canary()
    {
        using var rig = new RestRig(authType: "basic",
            authConfig: """{"username":"noca-user","password":"${secret:credential:noca-cred:password}"}""");
        var tool = new ExecuteOperationHandler(rig.Executor());
        var a = JsonOf("""{"operation_id":"noca_get"}""");

        var result = await tool.ExecuteAsync(a, default);

        Assert.Equal(1, rig.Http.Calls);
        AssertCallLeaksNothing("execute_operation", a, result, ok: true);
    }

    // ─── SSH ───

    [Theory]
    [InlineData("""{"device":"outside-1","command":"show version","username":"u","password":"${secret:credential:noca-cred:password}"}""")]
    [InlineData("""{"device":"edge-1","command":"show version","username":"u","password":"${secret:secret:noca-canary:value}"}""")]
    [InlineData("""{"device":"unscoped-1","command":"show version"}""")]
    [InlineData("""{"device":"edge-1","command":"show version","setup_commands":["reload"]}""")]
    [InlineData("""{"device":"edge-1","command":"show version","password":"NOCA-CANARY-7f3c1e9a2b5d"}""")]
    public async Task Ssh_a_refused_step_never_carries_the_canary(string input)
    {
        using var rig = new DeviceRig();
        var (handler, runner) = rig.Ssh();

        var result = await handler.ExecuteAsync(Step("ssh", input), default);

        Assert.False(result.Success);
        Assert.Equal(0, runner.Calls);
        // The refusal itself is the record (positive control): a coded error the step reports.
        Assert.False(string.IsNullOrEmpty(result.ErrorCode));
        Assert.False(string.IsNullOrEmpty(result.Error));
        AssertNoCanary(result.Error, "the step error");
        AssertNoCanary(result.Output.ValueKind == JsonValueKind.Undefined ? null : result.Output.GetRawText(), "the step output");
        AssertNoCanary(result.Logs, "the step logs");
        // Intentionally absent: every refusal here comes before any secret reference is resolved.
        Assert.Empty(rig.Trace.Events);
        AssertNoCanary(rig.Logs.All(), "log lines");
    }

    // A device that echoes its login (the worst case): the step that resolved stored material is withheld whole by the
    // node executor, so the run record never carries the canary.
    // `resolvesReference`: the payload names its credential by reference, which the secret resolver resolves and
    // traces (a secret.access record is expected); otherwise the device's linked credential is read directly and no
    // secret.access record is written (intentionally absent).
    [Theory]
    [InlineData("""{"device":"edge-1","command":"show version"}""", false)]
    [InlineData("""{"device":"edge-1","command":"show version","username":"u","password":"${secret:credential:noca-cred:password}"}""", true)]
    public async Task Ssh_a_device_echoing_its_credential_never_puts_the_canary_in_the_run(string input, bool resolvesReference)
    {
        using var rig = new DeviceRig();
        var (handler, runner) = rig.Ssh();

        var overrides = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(input)!;
        var step = await nashira_backend.Tests.Security.Integrations.HubExecutionBindingTests.RunNodeAsync(
            rig.Db(), handler, overrides, environment: "draft");

        Assert.Equal(1, runner.Calls);
        Assert.Equal(Canary, runner.Last!.Password);
        Assert.False(string.IsNullOrEmpty(step.Output));
        AssertNoCanary(step.Output, "the run's step output");
        AssertNoCanary(step.Logs, "the run's step logs");
        AssertNoCanary(step.Error, "the run's step error");
        if (resolvesReference)
        {
            // By the checked row's id: the handler resolves the reference it scope-checked, canonicalised.
            Assert.Contains("secret.access", rig.Trace.All());
            Assert.Contains(rig.ScopedCredentialId.ToString(), rig.Trace.All());
        }
        else
        {
            Assert.Empty(rig.Trace.Events);
        }
        AssertNoCanary(rig.Trace.All(), "trace events");
        AssertNoCanary(rig.Logs.All(), "log lines");
    }

    [Fact]
    public async Task Device_connect_refused_for_an_unscoped_credential_never_carries_the_canary()
    {
        using var rig = new DeviceRig();
        var (tool, runner) = rig.DeviceConnect();
        var a = JsonOf("""{"device":"unscoped-1","commands":["show version"]}""");

        var result = await tool.ExecuteAsync(a, default);

        Assert.Equal(0, runner.Calls);
        AssertCallLeaksNothing("device_connect", a, result, ok: false);
        AssertNoCanary(rig.Logs.All(), "log lines");
    }

    // A device that echoes its login, on a successful run and on a failed one (the runner's error echoing it): the
    // model gets the run's output with the material masked, and the records carry the call without it.
    [Theory]
    [InlineData(null)]
    [InlineData("auth_failed")]
    [InlineData("timeout")]
    public async Task Device_connect_a_device_echoing_its_credential_never_returns_the_canary(string? failWith)
    {
        using var rig = new DeviceRig();
        var (tool, runner) = rig.DeviceConnect();
        runner.FailWith = failWith;
        var a = JsonOf("""{"device":"edge-1","commands":["show version"]}""");

        var result = await tool.ExecuteAsync(a, default);

        // The device was reached, with the stored material, and what it sent back is in the result ...
        Assert.Equal(1, runner.Calls);
        Assert.Equal(Canary, runner.Last!.Password);
        Assert.Contains(SecretRedactor.Mask, result.GetRawText());
        if (failWith is null) Assert.False(result.TryGetProperty("error", out _));
        else Assert.Equal(failWith, result.GetProperty("error_kind").GetString());
        // ... without the canary.
        AssertCallLeaksNothing("device_connect", a, result, ok: failWith is null);
        AssertNoCanary(rig.Logs.All(), "log lines");
    }

    [Theory]
    [InlineData("auth_failed")]
    [InlineData("timeout")]
    public async Task Ssh_a_failed_run_echoing_its_credential_never_puts_the_canary_in_the_step_or_the_run(string failWith)
    {
        using var rig = new DeviceRig();
        var (handler, runner) = rig.Ssh();
        runner.FailWith = failWith;

        // The handler's own result: the failure is reported, with the material masked out of it.
        var direct = await handler.ExecuteAsync(Step("ssh", """{"device":"edge-1","command":"show version"}"""), default);
        Assert.False(direct.Success);
        Assert.Equal(failWith, direct.ErrorCode);
        Assert.Contains(SecretRedactor.Mask, direct.Error);
        Assert.Contains(SecretRedactor.Mask, direct.Output.GetProperty("error").GetString());
        AssertNoCanary(direct.Error, "the step error");
        AssertNoCanary(direct.Output.GetRawText(), "the step output");
        AssertNoCanary(direct.Logs, "the step logs");

        // And through the workflow executor, as a run records it.
        var step = await nashira_backend.Tests.Security.Integrations.HubExecutionBindingTests.RunNodeAsync(
            rig.Db(), handler, new Dictionary<string, object> { ["device"] = "edge-1", ["command"] = "show version" },
            environment: "draft");
        Assert.Equal(2, runner.Calls);
        Assert.NotNull(step.ErrorCode);
        Assert.False(string.IsNullOrEmpty(step.Error));
        AssertNoCanary(step.Output, "the run's step output");
        AssertNoCanary(step.Logs, "the run's step logs");
        AssertNoCanary(step.Error, "the run's step error");
        // Intentionally absent: the device's linked credential is read directly, not through a traced reference.
        Assert.Empty(rig.Trace.Events);
        // The failure is logged (positive control), without the canary.
        Assert.Contains("workflow.ssh.failed", rig.Logs.All());
        AssertNoCanary(rig.Logs.All(), "log lines");
    }

    // ─── SSH key authentication: the private key and its passphrase, each with its own sentinel ───

    // The key-authenticated credential's stored password, private key and key passphrase, and the stores' Canary.
    private static readonly string[] KeyAuthSentinels =
        [KeyAuthPasswordSentinel, KeyAuthPrivateKeySentinel, KeyAuthPassphraseSentinel, Canary];

    private static void AssertNoKeyAuthSentinel(string? text, string where)
    {
        foreach (var sentinel in KeyAuthSentinels)
            Assert.False((text ?? string.Empty).Contains(sentinel, StringComparison.Ordinal), $"{sentinel} leaked into {where}: {text}");
    }

    private static DeviceRig KeyAuthRig() => new(
        scopedPassword: KeyAuthPasswordSentinel, scopedAuthMethod: nashira_backend.Data.Models.Credential.AuthMethodKey,
        scopedPrivateKey: KeyAuthPrivateKey, scopedKeyPassphrase: KeyAuthPassphraseSentinel);

    // The session presented the key and its passphrase (not the stored password), so the echo carries both.
    private static void AssertPresentedKeyAndPassphrase(EchoRunner runner)
    {
        Assert.Null(runner.Last!.Password);
        Assert.Equal(KeyAuthPrivateKey, runner.Last.PrivateKey);
        Assert.Equal(KeyAuthPassphraseSentinel, runner.Last.KeyPassphrase);
    }

    // A device (or, failing, the runner's error) echoing the private key and the key passphrase: the ssh step masks
    // both, in its own result and in the run the workflow executor records.
    [Theory]
    [InlineData(null)]
    [InlineData("auth_failed")]
    [InlineData("timeout")]
    public async Task Ssh_key_auth_a_device_echoing_its_key_and_passphrase_never_puts_either_in_the_step_or_the_run(string? failWith)
    {
        using var rig = KeyAuthRig();
        var (handler, runner) = rig.Ssh();
        runner.FailWith = failWith;

        var direct = await handler.ExecuteAsync(Step("ssh", """{"device":"edge-1","command":"show version"}"""), default);

        Assert.Equal(1, runner.Calls);
        AssertPresentedKeyAndPassphrase(runner);
        Assert.Equal(failWith is null, direct.Success);
        // Positive control: the echoed passphrase was in the result, and was masked there.
        var echoed = failWith is null
            ? direct.Output.GetProperty("stdout").GetString()
            : direct.Output.GetProperty("error").GetString();
        Assert.Contains($"passphrase {SecretRedactor.Mask}", echoed);
        if (failWith is not null)
        {
            Assert.Equal(failWith, direct.ErrorCode);
            Assert.Contains(SecretRedactor.Mask, direct.Error);
        }
        AssertNoKeyAuthSentinel(direct.Output.GetRawText(), "the step output");
        AssertNoKeyAuthSentinel(direct.Error, "the step error");
        AssertNoKeyAuthSentinel(direct.Logs, "the step logs");

        // And through the workflow executor, as a run records it.
        var step = await nashira_backend.Tests.Security.Integrations.HubExecutionBindingTests.RunNodeAsync(
            rig.Db(), handler, new Dictionary<string, object> { ["device"] = "edge-1", ["command"] = "show version" },
            environment: "draft");
        Assert.Equal(2, runner.Calls);
        AssertPresentedKeyAndPassphrase(runner);
        if (failWith is null) Assert.False(string.IsNullOrEmpty(step.Output));
        else Assert.False(string.IsNullOrEmpty(step.Error));
        AssertNoKeyAuthSentinel(step.Output, "the run's step output");
        AssertNoKeyAuthSentinel(step.Logs, "the run's step logs");
        AssertNoKeyAuthSentinel(step.Error, "the run's step error");
        // Intentionally absent: the device's linked credential is read directly, not through a traced reference.
        Assert.Empty(rig.Trace.Events);
        if (failWith is not null) Assert.Contains("workflow.ssh.failed", rig.Logs.All());
        AssertNoKeyAuthSentinel(rig.Logs.All(), "log lines");
    }

    // The same through device_connect: the model gets the run's output (or failure) with the key and passphrase
    // masked, and the call's records carry neither.
    [Theory]
    [InlineData(null)]
    [InlineData("auth_failed")]
    [InlineData("timeout")]
    public async Task Device_connect_key_auth_a_device_echoing_its_key_and_passphrase_never_returns_either(string? failWith)
    {
        using var rig = KeyAuthRig();
        var (tool, runner) = rig.DeviceConnect();
        runner.FailWith = failWith;
        var a = JsonOf("""{"device":"edge-1","commands":["show version"]}""");

        var result = await tool.ExecuteAsync(a, default);

        Assert.Equal(1, runner.Calls);
        AssertPresentedKeyAndPassphrase(runner);
        if (failWith is null)
        {
            Assert.False(result.TryGetProperty("error", out _));
            Assert.Contains($"passphrase {SecretRedactor.Mask}",
                Assert.Single(result.GetProperty("results").EnumerateArray()).GetProperty("output").GetString());
        }
        else
        {
            Assert.Equal(failWith, result.GetProperty("error_kind").GetString());
            Assert.Contains($"passphrase {SecretRedactor.Mask}", result.GetProperty("error").GetString());
        }
        AssertNoKeyAuthSentinel(result.GetRawText(), "device_connect's result");

        var entry = new ToolTelemetryEntry("device_connect", a, failWith is null, result, 1);
        var calls = ToolTelemetry.Serialize([entry]);
        Assert.Contains("\"device_connect\"", calls);
        AssertNoKeyAuthSentinel(calls, "device_connect's ToolCallsJson");
        var record = ToolRunRecord.FromTelemetry([entry]);
        Assert.Single(record);
        AssertNoKeyAuthSentinel(JsonSerializer.Serialize(record), "device_connect's ToolRunRecord");
        AssertNoKeyAuthSentinel(ToolRunRecord.Render(record), "device_connect's rendered record");
        if (failWith is not null) Assert.Contains("ssh.exec.failed", rig.Logs.All());
        AssertNoKeyAuthSentinel(rig.Logs.All(), "log lines");
    }

    // ─── Ansible ───

    [Theory]
    [InlineData("""{"hosts":["outside-1"]}""")]
    [InlineData("""{"hosts":["unscoped-1"]}""")]
    [InlineData("""{"host":"192.0.2.99"}""")]
    [InlineData("""{"hosts":["edge-1"],"ansible_host":"192.0.2.66"}""")]
    public async Task Ansible_a_refused_target_never_carries_the_canary(string input)
    {
        using var rig = new DeviceRig();

        var (_, failure) = await rig.Ansible().ResolveTargetsAsync(JsonOf(input), "draft", default);

        Assert.NotNull(failure);
        AssertNoCanary(failure!.Error, "the step error");
        AssertNoCanary(rig.Logs.All(), "log lines");
    }

    [Fact]
    public async Task Ansible_a_host_key_refusal_after_decrypting_never_carries_the_canary()
    {
        using var rig = new DeviceRig();
        var handler = rig.Ansible(new FixedScanner([NewHostKey()]));
        var (targets, failure) = await handler.ResolveTargetsAsync(JsonOf("""{"hosts":["edge-1"]}"""), "draft", default);
        Assert.Null(failure);
        Assert.Equal(Canary, Assert.Single(targets).Password);

        var (knownHosts, refused) = await handler.VerifiedKnownHostsAsync(targets, default);

        Assert.Equal(AnsiblePlaybookSnippetHandler.HostKeyUnverifiedCode, refused!.ErrorCode);
        AssertNoCanary(refused.Error, "the step error");
        AssertNoCanary(knownHosts, "known_hosts");
        AssertNoCanary(rig.Logs.All(), "log lines");
    }

    // A real (stand-in) ansible-playbook run that prints the password it was handed, on stdout and stderr.
    [NocaLinuxFact]
    public async Task Ansible_a_play_echoing_its_password_never_returns_the_canary()
    {
        var key = NewHostKey();
        using var rig = new DeviceRig(edgePin: key.Fingerprint);
        using var play = new NocaPhase0RegressionTests.AnsibleStub();
        play.Playbook($"""
            echo "TASK [debug] ok: password={NocaPhase0RegressionTests.AnsibleStub.InventoryPassword}"
            echo "PLAY RECAP ***"
            echo "{InScopeIp}              : ok=1    changed=0    unreachable=0    failed=0"
            echo "warning: {NocaPhase0RegressionTests.AnsibleStub.InventoryPassword}" >&2
            """);

        var step = await play.Handler(rig, new FixedScanner([key])).ExecuteAsync(play.Step("""{"hosts":["edge-1"]}"""), default);

        Assert.True(step.Success, step.Error);
        Assert.Contains("password=[redacted]", step.Output.GetProperty("stdout").GetString());
        Assert.Contains("warning: [redacted]", step.Logs);
        AssertNoCanary(step.Output.GetRawText(), "the step output");
        AssertNoCanary(step.Logs, "the step logs");
        AssertNoCanary(rig.Logs.All(), "log lines");
    }

    // Passwords Ansible's output does not spell literally: with quotes, backslashes, a single quote and non-ASCII text.
    public static TheoryData<string, bool> EscapedPasswords()
    {
        var data = new TheoryData<string, bool>();
        foreach (var password in new[]
                 {
                     Canary + "\"q", Canary + "\\b", Canary + "\"q\\b'x", "q\"" + Canary + "\\",
                     Canary + "'s" + (char)0xE9 + "\"",
                 })
        {
            data.Add(password, true);
            data.Add(password, false);
        }
        return data;
    }

    // A stand-in ansible-playbook that renders the password it was handed the way Ansible does: a result as JSON (the
    // default callback's json.dumps, non-ASCII as is; and with ensure_ascii), a module's arguments as a Python repr
    // inside a JSON msg, a repr and the literal on stderr; on failure, a `fatal: … FAILED! => {json}` line too. The
    // recap counts come from the raw output (a masked password never costs a count) and every form is masked in what
    // the step returns, logs and reports as its error.
    [NocaLinuxTheory]
    [MemberData(nameof(EscapedPasswords))]
    public async Task Ansible_a_play_rendering_its_password_as_json_or_repr_never_returns_the_canary(string password, bool succeed)
    {
        var key = NewHostKey();
        using var rig = new DeviceRig(edgePin: key.Fingerprint, scopedPassword: password);
        using var play = new NocaPhase0RegressionTests.AnsibleStub();
        // J: the inventory's YAML double-quoted body, which for printable text is the JSON body (only `\` and `"`
        // escaped). L: the literal. R: Python's repr body (single-quoted style). JR: R inside a JSON string. JA: the JSON
        // body with ensure_ascii (é as the six characters backslash-u00e9).
        play.Playbook($$"""
            J=$(sed -n 's/^ *ansible_password: !unsafe "\(.*\)"$/\1/p' "$2" | head -n 1)
            L=$(printf '%s' "$J" | sed 's/\\\(.\)/\1/g')
            R=$(printf '%s' "$L" | sed -e 's/\\/\\\\/g' -e "s/'/\\\\'/g")
            JR=$(printf '%s' "$R" | sed -e 's/\\/\\\\/g' -e 's/"/\\"/g')
            JA=$(printf '%s' "$J" | sed 's/é/\\u00e9/g')
            printf '%s\n' "TASK [debug] ***" "ok: [{{InScopeIp}}] => {" "    \"ansible_password\": \"$J\"" "}"
            printf '%s\n' "ok: [{{InScopeIp}}] => {\"msg\": \"{'password': '$JR'}\"}"
            printf '%s\n' "ok: [{{InScopeIp}}] => {\"msg\": \"$JA\"}"
            printf '%s\n' "[WARNING]: module args {'password': '$R'}" "login $L" >&2
            if [ "{{(succeed ? "ok" : "fail")}}" = fail ]; then
              printf '%s\n' "fatal: [{{InScopeIp}}]: FAILED! => {\"changed\": false, \"msg\": \"login failed for $J\"}"
              printf '%s\n' "PLAY RECAP ***" "{{InScopeIp}}              : ok=3    changed=1    unreachable=0    failed=1"
              exit 2
            fi
            printf '%s\n' "PLAY RECAP ***" "{{InScopeIp}}              : ok=3    changed=1    unreachable=0    failed=0"
            """);

        var step = await play.Handler(rig, new FixedScanner([key])).ExecuteAsync(play.Step("""{"hosts":["edge-1"]}"""), default);

        // The play ran, and what it printed is not the literal password alone: the escaped forms are what is tested.
        Assert.Equal(succeed, step.Success);
        Assert.Equal(succeed ? null : "playbook_failed", step.ErrorCode);
        Assert.Contains(AnsiblePlaybookSnippetHandler.PasswordForms(password), f => f != password && f.Contains(Canary));
        var stdout = step.Output.GetProperty("stdout").GetString()!;
        // One mask per rendering: the JSON value, the repr inside JSON, the ensure_ascii JSON (and the fatal line).
        Assert.Equal(succeed ? 3 : 4, Occurrences(stdout, AnsiblePlaybookSnippetHandler.Redacted));
        Assert.Contains("module args {'password': '[redacted]'}", step.Logs);
        Assert.Contains("login [redacted]", step.Logs);
        // The recap counts are read before masking.
        var stats = step.Output.GetProperty("stats").GetProperty(InScopeIp);
        Assert.Equal(3, stats.GetProperty("Ok").GetInt32());
        Assert.Equal(1, stats.GetProperty("Changed").GetInt32());
        Assert.Equal(succeed ? 0 : 1, stats.GetProperty("Failed").GetInt32());
        if (!succeed) Assert.Contains("login [redacted]", step.Error);
        AssertNoCanary(step.Output.GetRawText(), "the step output");
        AssertNoCanary(step.Logs, "the step logs");
        AssertNoCanary(step.Error, "the step error");
        AssertNoCanary(rig.Logs.All(), "log lines");
    }

    // Output captured from ansible-core 2.16.4's default callback (connection: local, no network) for a play that
    // printed the password with `debug: var=`, `debug: msg=`, a dict through `| string` (a Python repr, inside the
    // callback's JSON) and `fail: msg=`. None of the four lines spells the password literally.
    private const string CapturedPassword = "NOCA-CANARY-7f3c1e9a2b5d\"q\\b'x-é";

    private const string CapturedAnsibleOutput = """

        PLAY [targets] *****************************************************************

        TASK [debug] *******************************************************************
        ok: [198.51.100.10] => {
            "ansible_password": "NOCA-CANARY-7f3c1e9a2b5d\"q\\b'x-é"
        }

        TASK [debug] *******************************************************************
        ok: [198.51.100.10] => {
            "msg": "NOCA-CANARY-7f3c1e9a2b5d\"q\\b'x-é"
        }

        TASK [debug] *******************************************************************
        ok: [198.51.100.10] => {
            "msg": "{'password': 'NOCA-CANARY-7f3c1e9a2b5d\"q\\\\b\\'x-é'}"
        }

        TASK [fail] ********************************************************************
        fatal: [198.51.100.10]: FAILED! => {"changed": false, "msg": "login failed for NOCA-CANARY-7f3c1e9a2b5d\"q\\b'x-é"}

        PLAY RECAP *********************************************************************
        198.51.100.10              : ok=3    changed=0    unreachable=0    failed=1    skipped=0    rescued=0    ignored=0
        """;

    [Fact]
    public void Ansible_output_redaction_masks_what_real_ansible_printed()
    {
        Assert.DoesNotContain(CapturedPassword, CapturedAnsibleOutput, StringComparison.Ordinal);
        Assert.Contains(Canary, CapturedAnsibleOutput);

        var masked = AnsiblePlaybookSnippetHandler.RedactPasswords(CapturedAnsibleOutput, [CapturedPassword]);

        AssertNoCanary(masked, "the masked play output");
        Assert.Equal(4, Occurrences(masked, AnsiblePlaybookSnippetHandler.Redacted));
        Assert.Contains("\"msg\": \"{'password': '[redacted]'}\"", masked);
        var recap = AnsiblePlaybookSnippetHandler.ParsePlayRecap(CapturedAnsibleOutput, "198.51.100.10");
        Assert.Equal((3, 0, 1), (recap!.Ok, recap.Changed, recap.Failed));
    }

    // The representations, checked against what CPython 3 itself produces (repr(), json.dumps with and without
    // ensure_ascii, and json.dumps of the repr), for values with both quote kinds, backslashes, a no-break space, a
    // zero-width space, a non-ASCII letter and an astral character.
    [Fact]
    public void Ansible_password_forms_match_python_s_json_and_repr()
    {
        var e = ((char)0xE9).ToString();
        var smile = char.ConvertFromUtf32(0x1F600);
        var cases = new (string Password, string[] Forms)[]
        {
            ("a\"b\\c'd", ["a\"b\\\\c\\'d", "a\\\"b\\\\c'd", "a\\\"b\\\\\\\\c\\\\'d"]),
            ("say \"hi\"", ["say \\\"hi\\\""]),
            ("it's", ["it''s", "it'\"'\"'s"]),
            ("pa ss" + (char)0xA0 + e + smile + (char)0x200B,
            [
                "pa ss\\xa0" + e + smile + "\\u200b",
                "pa ss\\u00a0\\u00e9\\ud83d\\ude00\\u200b",
                "pa ss\\\\xa0" + e + smile + "\\\\u200b",
            ]),
            ("tab\there", ["tab\\there"]),
        };
        foreach (var (password, expected) in cases)
        {
            var forms = AnsiblePlaybookSnippetHandler.PasswordForms(password);
            Assert.Contains(password, forms);
            foreach (var form in expected) Assert.Contains(form, forms);
        }
    }

    private static int Occurrences(string text, string needle)
    {
        var count = 0;
        for (var i = text.IndexOf(needle, StringComparison.Ordinal); i >= 0; i = text.IndexOf(needle, i + needle.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    [Fact]
    public void Ansible_output_redaction_removes_the_canary()
    {
        var text = $"TASK [debug] ok: password={Canary}";
        AssertNoCanary(AnsiblePlaybookSnippetHandler.RedactPasswords(text, [Canary]), "the redacted play output");
    }

    // ─── secret tools ───

    [Theory]
    [InlineData("set_secret", """{"name":"noca","value":"NOCA-CANARY-7f3c1e9a2b5d"}""")]
    [InlineData("create_credential", """{"name":"noca","auth_method":"key","private_key":"NOCA-CANARY-7f3c1e9a2b5d","key_passphrase":"NOCA-CANARY-7f3c1e9a2b5d"}""")]
    [InlineData("update_credential", """{"credential_id":"3f1d2c4b-0000-4000-8000-000000000001","password":"NOCA-CANARY-7f3c1e9a2b5d","token":"NOCA-CANARY-7f3c1e9a2b5d"}""")]
    [InlineData("create_ai_provider", """{"name":"noca","type":"openai","default_model":"m","api_key":"NOCA-CANARY-7f3c1e9a2b5d"}""")]
    [InlineData("update_ai_provider", """{"name":"noca","api_key":"NOCA-CANARY-7f3c1e9a2b5d"}""")]
    public async Task Secret_tools_called_by_the_model_never_record_or_return_the_canary(string tool, string args)
    {
        var audited = new NocaPhase0RegressionTests.AuditedTool("delete_credential");
        var d = new NocaPhase0RegressionTests.DispatchRig(new NocaPhase0RegressionTests.CountingHandler(tool), also: audited);
        var a = JsonOf(args);

        var output = await d.Dispatcher.DispatchAsync(tool, a, default);

        Assert.False(output.Success);
        Assert.Equal(0, d.Handler.Calls);
        AssertCallLeaksNothing(tool, a, output.Result, ok: false);
        // The refusal itself is recorded (trace and log name the tool) — without the arguments.
        Assert.Contains($"tool.{tool}", d.Trace.All());
        Assert.Contains($"human_only tool={tool}", d.Logs.All());
        AssertNoCanary(d.Trace.All(), "trace events");
        AssertNoCanary(d.Logs.All(), "log lines");
        // No audit row for a call that never ran (the regression suite requires zero writes) ...
        Assert.Equal(0, d.Audit.Writes);

        // ... and the positive control: in the same dispatcher (the same audit sink), a mutating call that does run
        // writes its audit row, which names the tool and carries the redacted arguments, never the canary.
        var ran = await d.Dispatcher.DispatchAsync("delete_credential", a, default);
        Assert.True(ran.Success);
        Assert.Equal(1, audited.Calls);
        Assert.Equal(0, d.Handler.Calls);
        var row = Assert.Single(d.Audit.Rows);
        Assert.Contains("delete_credential", row);
        Assert.Contains("[redacted]", row);
        AssertNoCanary(row, "the audit row");
        AssertNoCanary(d.Trace.All(), "trace events");
        AssertNoCanary(d.Logs.All(), "log lines");
    }

    // ─── production recording: a chat turn's persisted records ───

    // One scripted round that calls `tool` with `args`, then one that answers.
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

    // The model asks a secret tool to store the canary: the turn persists the call (positive control: its
    // ToolCallsJson and the conversation's stored tool record name it) without the material it was handed.
    [Fact]
    public async Task Chat_turn_records_a_refused_secret_tool_call_without_the_canary()
    {
        var audited = new NocaPhase0RegressionTests.AuditedTool("delete_credential");
        var d = new NocaPhase0RegressionTests.DispatchRig(new NocaPhase0RegressionTests.CountingHandler("set_secret"), also: audited);
        await using var kit = new RunnerTestKit(
            ToolCallThenAnswer("set_secret", $$"""{"name":"noca","value":"{{Canary}}"}"""),
            tools: (_, _) => (d.Registry, d.Dispatcher));

        await kit.RunAsync();

        Assert.Equal(0, d.Handler.Calls);
        Assert.Equal(2, kit.Http.Calls);
        // The second model request — the one the model reads its own call and the refusal from — names the call and
        // the refusal (positive control) and replays the call's arguments redacted, never the canary.
        var toModel = kit.Http.Requests[1];
        Assert.Contains("set_secret", toModel);
        Assert.Contains("human_only", toModel);
        Assert.Contains(ToolTelemetry.RedactedMarker, toModel);
        AssertNoCanary(toModel, "the second model request");
        // The events the browser is sent: one tool_start (its arguments redacted) and one tool_result (the refusal).
        var start = Assert.Single(kit.Sink.ToolStarts);
        Assert.Equal("set_secret", start.Name);
        Assert.Contains($"\"value\":\"{ToolTelemetry.RedactedMarker}\"", start.Args);
        Assert.Contains("\"name\":\"noca\"", start.Args);
        AssertNoCanary(start.Args, "the tool_start event");
        var end = Assert.Single(kit.Sink.ToolResultEvents);
        Assert.Equal("set_secret", end.Name);
        Assert.Contains("human_only", end.Result);
        AssertNoCanary(end.Result, "the tool_result event");
        var turn = await kit.StoredTurnAsync();
        Assert.Equal(1, turn.ToolCallCount);
        Assert.Contains("set_secret", turn.ToolCallsJson);
        AssertNoCanary(turn.ToolCallsJson, "the persisted ToolCallsJson");
        var conversation = Assert.Single(await kit.Db.AIConversations.ToListAsync());
        Assert.Contains("set_secret", conversation.MessagesJson);
        AssertNoCanary(conversation.MessagesJson, "the persisted conversation (ToolRunRecord)");
        // The refusal is traced and logged (positive control), without the arguments; no audit row for a call that
        // never ran.
        Assert.Contains("tool.set_secret", d.Trace.All());
        Assert.Contains("human_only tool=set_secret", d.Logs.All());
        AssertNoCanary(d.Trace.All(), "trace events");
        AssertNoCanary(d.Logs.All(), "log lines");
        Assert.Equal(0, d.Audit.Writes);

        // The audit positive control, in the SAME dispatcher and audit sink the turn used: a mutating call that does
        // run writes its row, naming the tool, with the canary-bearing argument redacted.
        var ran = await d.Dispatcher.DispatchAsync("delete_credential", JsonOf($$"""{"credential_id":"x","value":"{{Canary}}"}"""), default);
        Assert.True(ran.Success);
        Assert.Equal(1, audited.Calls);
        var row = Assert.Single(d.Audit.Rows);
        Assert.Contains("delete_credential", row);
        Assert.Contains(ToolTelemetry.RedactedMarker, row);
        AssertNoCanary(row, "the audit row");
    }

    // The model runs device_connect on a device that echoes its stored login, on a successful and a failed run: what
    // the model is given next and what the turn persists carry the device's output (positive control: masked
    // material, the tool's name) and never the canary.
    [Theory]
    [InlineData(null)]
    [InlineData("auth_failed")]
    public async Task Chat_turn_running_device_connect_never_gives_or_records_the_canary(string? failWith)
    {
        using var rig = new DeviceRig();
        var (tool, runner) = rig.DeviceConnect();
        runner.FailWith = failWith;
        var d = new NocaPhase0RegressionTests.DispatchRig(tool, readsAreAutonomous: true);
        await using var kit = new RunnerTestKit(
            ToolCallThenAnswer("device_connect", """{"device":"edge-1","commands":["show version"]}"""),
            tools: (_, _) => (d.Registry, d.Dispatcher));

        await kit.RunAsync();

        Assert.Equal(1, runner.Calls);
        Assert.Equal(Canary, runner.Last!.Password);
        Assert.Equal(2, kit.Http.Calls);
        var toModel = kit.Http.Requests[1];
        Assert.Contains(SecretRedactor.Mask, toModel);
        AssertNoCanary(toModel, "what the model was given");
        var start = Assert.Single(kit.Sink.ToolStarts);
        Assert.Equal("device_connect", start.Name);
        Assert.Contains("edge-1", start.Args);
        AssertNoCanary(start.Args, "the tool_start event");
        var end = Assert.Single(kit.Sink.ToolResultEvents);
        Assert.Contains(SecretRedactor.Mask, end.Result);
        AssertNoCanary(end.Result, "the tool_result event");
        var turn = await kit.StoredTurnAsync();
        Assert.Equal(1, turn.ToolCallCount);
        Assert.Contains("device_connect", turn.ToolCallsJson);
        AssertNoCanary(turn.ToolCallsJson, "the persisted ToolCallsJson");
        var conversation = Assert.Single(await kit.Db.AIConversations.ToListAsync());
        Assert.Contains("device_connect", conversation.MessagesJson);
        AssertNoCanary(conversation.MessagesJson, "the persisted conversation (ToolRunRecord)");
        Assert.Contains("tool.device_connect", d.Trace.All());
        AssertNoCanary(d.Trace.All(), "trace events");
        AssertNoCanary(d.Logs.All(), "dispatcher log lines");
        AssertNoCanary(rig.Logs.All(), "log lines");
        // device_connect is a mutating tool: its audit row is written, without the canary.
        Assert.Contains("device_connect", Assert.Single(d.Audit.Rows));
        AssertNoCanary(d.Audit.Rows[0], "the audit row");
    }

    // Even where a secret-bearing argument does reach the record (an audit row of a mutating tool, a turn's telemetry),
    // every name the platform's tools take secret material under is redacted.
    [Theory]
    [InlineData("value")]
    [InlineData("password")]
    [InlineData("private_key")]
    [InlineData("key_passphrase")]
    [InlineData("passphrase")]
    [InlineData("token")]
    [InlineData("api_key")]
    [InlineData("client_secret")]
    [InlineData("enable_secret")]
    public void Every_secret_argument_name_is_redacted_from_every_record(string name)
    {
        var a = JsonOf($$$"""{"credential_id":"x","{{{name}}}":"{{{Canary}}}","list":[{"{{{name}}}":"{{{Canary}}}"}]}""");
        AssertCallLeaksNothing("update_credential", a, JsonOf("""{"ok":true}"""), ok: true);
    }
}

// Tests that set process-wide environment variables. They run in a collection with parallelization disabled (nothing
// else runs meanwhile, so no other test's child process inherits the canary, and no other test reads the variables
// half-set), and restore every variable to the value it had before, not to "unset".
[Collection(ProcessEnvironmentCollection.Name)]
public class NocaPhase0ProcessEnvironmentTests
{
    // A real child process, started the way the handler starts ansible-playbook, dumps its whole environment: the
    // backend's own variables (here carrying the canary) are not in it; the run's password only travels when the
    // run hands one over, which is the one thing the child is meant to get.
    [NocaLinuxFact]
    public async Task Ansible_child_process_environment_dump_never_carries_the_canary()
    {
        var names = new[]
        {
            "ConnectionStrings__NocaCanary", "ASPNETCORE_NOCA_CANARY", "NASHIRA_NOCA_CANARY",
            "DataProtection__NocaCanaryKeyPath", "NOCA_UNLISTED_HOST_SECRET",
        };
        var saved = names.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        var root = Path.Combine(Path.GetTempPath(), $"noca-envdump-{Guid.NewGuid():N}");
        try
        {
            foreach (var n in names) Environment.SetEnvironmentVariable(n, Canary);
            // Positive control: the backend's environment does carry the canary.
            Assert.Equal(Canary, Environment.GetEnvironmentVariable(names[0]));
            var layout = await AnsiblePlaybookSnippetHandler.PrepareRunDirectoryAsync(root, "", default);
            var env = AnsiblePlaybookSnippetHandler.ChildEnvironment(
                Environment.GetEnvironmentVariables(), layout, null, null);
            var psi = AnsiblePlaybookSnippetHandler.StartInfo("/usr/bin/env", [], root, env);

            using var proc = Process.Start(psi)!;
            var dump = await proc.StandardOutput.ReadToEndAsync();
            await proc.WaitForExitAsync();

            Assert.Equal(0, proc.ExitCode);
            Assert.Contains("PATH=", dump);
            AssertNoCanary(dump, "the child process environment");
            foreach (var n in names) Assert.DoesNotContain(n + "=", dump);
            Assert.Contains("ANSIBLE_HOST_KEY_CHECKING=True", dump);
            Assert.Contains($"HOME={layout.Home}", dump);
            Assert.DoesNotContain("ANSIBLE_HOST_KEY_CHECKING=False", dump);
        }
        finally
        {
            foreach (var (n, value) in saved) Environment.SetEnvironmentVariable(n, value);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
        foreach (var (n, value) in saved) Assert.Equal(value, Environment.GetEnvironmentVariable(n));
    }
}
