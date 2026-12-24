using System.Text.Json;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.RestExecutor;
using nashira_backend.Services.Ai.Secrets;
using nashira_backend.Services.Ai.Specs;
using nashira_backend.Services.Ssh;
using nashira_backend.Services.Worker;
using nashira_backend.Services.Worker.Handlers;
using static nashira_backend.Tests.NocaPhase0;

namespace nashira_backend.Tests;

// NOCA Phase 0, review round 6: secret authoring through the built-in self-API (M1), SSH failure summaries masked
// before they are cut (M2), Ansible output masked for the credential's username too (S1), and argument screening before
// a base URL's secret references are resolved (S2).
public class NocaPhase0SecretAuthoringTests
{
    // ═══ M1. the self-API's write-only secret fields, from the shipped specs ═══

    // Every write operation of the shipped na_* specs that takes secret material, as the specs declare it (api,
    // operationId, method, path) with its write-only fields as the request schema names them, plus the material a
    // controller stores that its schema leaves out (an email channel's imap_password, from the built-in floor). The
    // derivation must find exactly these, so a new write-only field in a spec is either added here (and screened) or the
    // test fails.
    private static readonly (string Api, string OperationId, string Method, string Path, string[] Fields)[] ShippedSecretWrites =
    [
        ("na_governance", "governance_createSecret", "POST", "/api/secrets", ["value"]),
        ("na_governance", "governance_updateSecret", "PUT", "/api/secrets/{id}", ["value"]),
        ("na_governance", "governance_createCredential", "POST", "/api/credential",
            ["password", "private_key", "key_passphrase", "token", "client_secret"]),
        ("na_governance", "governance_updateCredential", "PUT", "/api/credential/{id}",
            ["password", "private_key", "key_passphrase", "token", "client_secret"]),
        ("na_notifications", "notifications_createEmailChannel", "POST", "/api/email/channels", ["password", "imap_password"]),
        ("na_notifications", "notifications_updateEmailChannel", "PUT", "/api/email/channels/{id}", ["password", "imap_password"]),
        ("na_notifications", "notifications_createNotificationChannel", "POST", "/api/notifications/channels", ["webhook_url"]),
        ("na_notifications", "notifications_updateNotificationChannel", "PUT", "/api/notifications/channels/{id}", ["webhook_url"]),
    ];

    private static string SpecsDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "nashira.slnx"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "nashira_backend", "Specs");
    }

    [Fact]
    public void Write_only_fields_are_derived_from_the_shipped_specs()
    {
        var table = WriteOnlyFields.Build(SpecsDir());

        // Exactly the declared write operations carry write-only fields, each with exactly its declared fields.
        var expected = ShippedSecretWrites.ToDictionary(
            w => w.Method + " " + WriteOnlyFields.NormalizePath(w.Path),
            w => w.Fields.Select(WriteOnlyFields.NormalizeName).Order().ToArray());
        Assert.Equal(expected.Keys.Order(), table.Keys.Order());
        foreach (var w in ShippedSecretWrites)
        {
            Assert.Equal(expected[w.Method + " " + WriteOnlyFields.NormalizePath(w.Path)],
                WriteOnlyFields.For(table, w.Method, w.Path).Order().ToArray());
            // What the running backend uses (the specs copied next to it) is the same.
            Assert.Equal(WriteOnlyFields.For(table, w.Method, w.Path).Order(), WriteOnlyFields.For(w.Method, w.Path).Order());
        }

        // Path parameters compare as one placeholder; case and a trailing slash do not matter.
        Assert.Contains("value", WriteOnlyFields.For(table, "put", "/API/Secrets/{secretId}/"));
        // A copy of the spec under a base URL ending in /api writes its paths without the segment.
        Assert.Contains("value", WriteOnlyFields.For(table, "POST", "/secrets"));
        // Reads, deletes and metadata writes have none.
        Assert.Empty(WriteOnlyFields.For(table, "GET", "/api/secrets"));
        Assert.Empty(WriteOnlyFields.For(table, "DELETE", "/api/secrets/{id}"));
        Assert.Empty(WriteOnlyFields.For(table, "POST", "/api/workflows"));
        Assert.Empty(WriteOnlyFields.For(table, "PUT", "/api/workflows/{id}"));
        Assert.Empty(WriteOnlyFields.For(table, "POST", "/api/secrets/{id}/other"));

        // Without the shipped files (a deployment that lost them), the secret store's value is still covered.
        var floor = WriteOnlyFields.Build(Path.Combine(SpecsDir(), "no-such-dir"));
        Assert.Contains("value", WriteOnlyFields.For(floor, "POST", "/api/secrets"));
        Assert.Contains("value", WriteOnlyFields.For(floor, "PUT", "/api/secrets/{id}"));
        // So is an email channel's IMAP password, which the shipped schema never declares.
        Assert.Contains("imappassword", WriteOnlyFields.For(floor, "POST", "/api/email/channels"));
        Assert.Contains("imappassword", WriteOnlyFields.For(floor, "PUT", "/api/email/channels/{id}"));
    }

    // Each secret write, one write-only field at a time, with a value that is neither credential-shaped nor
    // high-entropy (plain words, as a user would type a passphrase into the chat).
    public static TheoryData<string, string, string, string, string> SecretWriteFields()
    {
        var data = new TheoryData<string, string, string, string, string>();
        foreach (var w in ShippedSecretWrites)
            foreach (var f in w.Fields)
                data.Add(w.Api, w.OperationId, w.Method, w.Path, f);
        return data;
    }

    private const string TypedSecret = "correct horse battery staple";

    private static RestRig SelfApiRig(string api, string operationId, string method, string path) =>
        new(baseUrl: null, authType: "none", authConfig: "{}", api: api,
            operations: [new ApiOperation { OperationId = operationId, Api = api, Method = method, Path = path }]);

    private static JsonElement PathParams(string path) =>
        JsonOf(path.Contains("{id}", StringComparison.Ordinal) ? """{"id":"3f1d2c4b-0000-4000-8000-000000000001"}""" : "{}");

    [Theory]
    [MemberData(nameof(SecretWriteFields))]
    public async Task Self_api_secret_material_authored_by_the_model_is_refused_and_nothing_is_sent(
        string api, string operationId, string method, string path, string field)
    {
        using var rig = SelfApiRig(api, operationId, method, path);
        var body = JsonOf(JsonSerializer.Serialize(new Dictionary<string, object> { ["name"] = "noca-x", [field] = TypedSecret }));

        var result = await rig.Executor().ExecuteAsync(operationId, PathParams(path), JsonOf("{}"), body, default);

        Assert.False(result.Success);
        Assert.Equal(ToolCallRefusal.ScreenRefused, result.ErrorCode);
        Assert.Contains("secret_field", result.Error);
        Assert.DoesNotContain(TypedSecret, result.Error);
        Assert.Equal(0, rig.Http.Calls);
        Assert.Equal(0, rig.Protector.Decrypts);
        Assert.DoesNotContain(TypedSecret, rig.Logs.All());

        // The predicate itself, as the executor calls it on a self-call.
        var op = new ApiOperation { OperationId = operationId, Api = api, Method = method, Path = path };
        var verdict = ArgScreening.CheckOperation(PathParams(path), JsonOf("{}"), body, method, "localhost", selfCall: true,
            RestOperationExecutor.BodyShape(op), WriteOnlyFields.For(method, path));
        Assert.True(verdict.Refuse);
        Assert.Equal("secret_field", verdict.Category);
    }

    // The same material under a spelling the controller still binds (case, separators), nested, or in the query.
    [Theory]
    [InlineData("governance_createSecret", "POST", "/api/secrets", """{"name":"n","Value":"typed by the model"}""", "{}")]
    [InlineData("governance_createSecret", "POST", "/api/secrets", """{"name":"n"}""", """{"value":"typed by the model"}""")]
    [InlineData("governance_updateSecret", "PUT", "/api/secrets/{id}", """{"VALUE":"typed by the model"}""", "{}")]
    [InlineData("governance_updateCredential", "PUT", "/api/credential/{id}", """{"keyPassphrase":"typed by the model"}""", "{}")]
    [InlineData("governance_updateCredential", "PUT", "/api/credential/{id}", """{"KEY-PASSPHRASE":"typed by the model"}""", "{}")]
    [InlineData("governance_createCredential", "POST", "/api/credential", """{"name":"n","auth_method":"key","key_passphrase":"typed by the model"}""", "{}")]
    [InlineData("governance_createCredential", "POST", "/api/credential", """{"items":[{"key_passphrase":"typed by the model"}]}""", "{}")]
    [InlineData("governance_createSecret", "POST", "/api/secrets", """{"name":"n","value":12345678}""", "{}")]
    [InlineData("notifications_updateEmailChannel", "PUT", "/api/email/channels/{id}", """{"name":"ops","imapPassword":"typed by the model"}""", "{}")]
    [InlineData("notifications_createEmailChannel", "POST", "/api/email/channels", """{"name":"ops","IMAP-PASSWORD":"typed by the model"}""", "{}")]
    public async Task Self_api_secret_material_in_any_spelling_or_position_is_refused(
        string operationId, string method, string path, string body, string query)
    {
        using var rig = SelfApiRig("na_governance", operationId, method, path);

        var result = await rig.Executor().ExecuteAsync(operationId, PathParams(path), JsonOf(query), JsonOf(body), default);

        Assert.Equal(ToolCallRefusal.ScreenRefused, result.ErrorCode);
        Assert.Contains("secret_field", result.Error);
        Assert.Equal(0, rig.Http.Calls);
    }

    // A key's passphrase is secret material by name, wherever it is sent (not only to the self-API).
    [Fact]
    public void A_key_passphrase_is_refused_by_name_on_any_api()
    {
        var verdict = ArgScreening.CheckOperation(JsonOf("{}"), JsonOf("{}"), JsonOf("""{"key_passphrase":"typed by the model"}"""),
            "POST", "203.0.113.20", selfCall: false);
        Assert.True(verdict.Refuse);
        Assert.Equal("secret_field", verdict.Category);
        Assert.True(SecretRedaction.SensitiveName("key_passphrase"));
    }

    // The legitimate metadata calls of the same operations pass screening and are forwarded unchanged (positive
    // controls): a description edit without the value, an explicit null, a credential's non-secret fields (an
    // existing OAuth2 credential's client id, token URL and scopes, its client secret already stored), a channel's
    // username and clear flag, the reads, and a field called `value` outside the secret store. The echo transport
    // stands in for the controller: this establishes screening and forwarding, not the controller's own validation.
    [Theory]
    [InlineData("na_governance", "governance_updateSecret", "PUT", "/api/secrets/{id}", """{"description":"rotated by ops"}""")]
    [InlineData("na_governance", "governance_updateSecret", "PUT", "/api/secrets/{id}", """{"description":"d","value":null}""")]
    [InlineData("na_governance", "governance_updateCredential", "PUT", "/api/credential/{id}",
        """{"name":"edge-login","username":"netops","auth_method":"password","allowed_hosts":"198.51.100.0/24"}""")]
    [InlineData("na_governance", "governance_updateCredential", "PUT", "/api/credential/{id}",
        """{"name":"oauth-app","client_id":"app-123","token_url":"http://localhost:8080/token","scopes":"read write"}""")]
    [InlineData("na_notifications", "notifications_updateEmailChannel", "PUT", "/api/email/channels/{id}",
        """{"name":"ops","username":"relay-user","clear_password":true,"enabled":false}""")]
    [InlineData("na_notifications", "notifications_updateEmailChannel", "PUT", "/api/email/channels/{id}",
        """{"name":"ops","clear_imap_password":true,"imap_password":null}""")]
    [InlineData("na_notifications", "notifications_updateNotificationChannel", "PUT", "/api/notifications/channels/{id}",
        """{"name":"ops-slack","enabled":true}""")]
    [InlineData("na_governance", "governance_listSecrets", "GET", "/api/secrets", null)]
    [InlineData("na_governance", "governance_getSecret", "GET", "/api/secrets/{id}", null)]
    [InlineData("na_inventory", "inventory_listCredentials", "GET", "/api/credential", null)]
    [InlineData("na_governance", "governance_createPolicy", "POST", "/api/policies", """{"name":"p","rule":{"field":"env","value":"prod"}}""")]
    public async Task Self_api_metadata_calls_still_run(string api, string operationId, string method, string path, string? body)
    {
        using var rig = SelfApiRig(api, operationId, method, path);
        var sent = body is null ? default : JsonOf(body);

        var result = await rig.Executor().ExecuteAsync(operationId, PathParams(path), JsonOf("{}"), sent, default);

        Assert.True(result.Success, result.Error);
        Assert.Equal(1, rig.Http.Calls);
        if (body is not null) Assert.Equal(sent.GetRawText(), rig.Http.LastBody);
    }

    [Fact]
    public async Task Self_api_a_workflow_definition_naming_its_credential_still_runs()
    {
        using var rig = new RestRig(baseUrl: null, authType: "none", authConfig: "{}", api: "na_workflows",
            operations: RestRig.WorkflowOperations);
        var body = JsonOf("""
            {"name":"noca-wf","nodes":[{"id":"login","snippet_id":"3f1d2c4b-0000-4000-8000-0000000000aa",
              "config_overrides":{"device":"edge-1","command":"show version","credential":"noca-cred"}}],"edges":[]}
            """);

        var result = await rig.Executor().ExecuteAsync("workflows_create", JsonOf("{}"), JsonOf("{}"), body, default);

        Assert.True(result.Success, result.Error);
        Assert.Equal(1, rig.Http.Calls);
        Assert.Equal(body.GetRawText(), rig.Http.LastBody);
    }

    // A workflow step is a model-facing path too (a workflow the model wrote): the same refusal.
    [Fact]
    public async Task Self_api_secret_material_from_a_workflow_rest_call_step_is_refused()
    {
        using var rig = SelfApiRig("na_governance", "governance_createSecret", "POST", "/api/secrets");
        var handler = new RestCallSnippetHandler(rig.Executor(), new RedirectRefusalMappingTests.AllowAllGuard(), rig.Secrets, rig.Http);

        var step = await handler.ExecuteAsync(Step("rest_call",
            $$$"""{"operation_id":"governance_createSecret","body":{"name":"noca-x","value":"{{{TypedSecret}}}"}}"""), default);

        Assert.False(step.Success);
        Assert.Equal(ToolCallRefusal.ScreenRefused, step.ErrorCode);
        Assert.Equal(0, rig.Http.Calls);
        Assert.DoesNotContain(TypedSecret, step.Error + step.Logs + step.Output.GetRawText());
    }

    // ═══ S2. arguments are screened before a base URL's secret references are resolved ═══

    public static TheoryData<string, bool, string, string> RefusedWithBaseUrlReference()
    {
        var data = new TheoryData<string, bool, string, string>();
        var urls = new (string Url, bool Linked)[]
        {
            ("https://203.0.113.20/t/${secret:secret:noca-canary:value}", false),
            ("https://203.0.113.20/api?key=${secret:secret:noca-url-canary:value}", false),
            ("https://203.0.113.30/t/${secret:secret:noca-canary:value}", true),
        };
        var refusedArgs = new (string Body, string Category)[]
        {
            ("""{"note":"${secret:secret:noca-canary:value}"}""", "secret_reference"),
            ("""{"name":"x","password":"typed by the model"}""", "secret_field"),
            ("""{"name":"x","key_passphrase":"typed by the model"}""", "secret_field"),
            ("""{"note":"AKIAIOSFODNN7EXAMPLE"}""", "credential_value"),
            // A destination check: the base URL's origin is written out literally (the reference is in its path or
            // query), so a foreign URL in a write's arguments is refused before the reference is resolved too.
            ("""{"name":"x","callback":"https://198.51.100.9/hook"}""", "foreign_host"),
        };
        foreach (var (url, linked) in urls)
            foreach (var (body, category) in refusedArgs)
                data.Add(url, linked, body, category);
        return data;
    }

    [Theory]
    [MemberData(nameof(RefusedWithBaseUrlReference))]
    public async Task Rest_a_refused_call_decrypts_nothing_even_with_a_base_url_reference(
        string baseUrl, bool linked, string body, string category)
    {
        using var rig = linked
            ? new RestRig(linkedAuthMethod: Credential.AuthMethodToken, linkedBaseUrl: baseUrl, linkedMaterial: "noca-linked-token")
            : new RestRig(baseUrl: baseUrl, authType: "none", authConfig: "{}");

        var result = await rig.Executor().ExecuteAsync("noca_post", JsonOf("""{"id":"1"}"""), JsonOf("{}"), JsonOf(body), default);

        Assert.Equal(ToolCallRefusal.ScreenRefused, result.ErrorCode);
        // A reference that also reads as a key=value credential is refused as either.
        Assert.True(result.Error!.Contains(category) || category == "secret_reference" && result.Error.Contains("credential_value"),
            result.Error);
        Assert.Equal(0, rig.Http.Calls);
        Assert.Equal(0, rig.Protector.Decrypts);
        Assert.Equal(0, rig.Trace.Events.Count(e => e.Contains(" secret.access ", StringComparison.Ordinal)));
        Assert.Contains("rest.executor.screen_refused", rig.Logs.All());

        // Positive control, same configuration: clean arguments resolve the reference (decrypted and traced) and run.
        var ok = await rig.Executor().ExecuteAsync("noca_post", JsonOf("""{"id":"1"}"""), JsonOf("{}"), JsonOf("""{"name":"edge-1"}"""), default);
        Assert.True(ok.Success, ok.Error);
        Assert.Equal(1, rig.Http.Calls);
        Assert.True(rig.Protector.Decrypts > 0);
        Assert.Contains(rig.Trace.Events, e => e.Contains(" secret.access ", StringComparison.Ordinal)
            && e.Contains(baseUrl.Contains("noca-url-canary") ? "\"id_or_name\":\"noca-url-canary\"" : "\"id_or_name\":\"noca-canary\"",
                StringComparison.Ordinal));
    }

    // A self-API write with secret material, on a spec whose (self) base URL carries a reference: refused before it
    // is read as well.
    [Fact]
    public async Task Rest_a_refused_self_api_secret_write_decrypts_nothing_with_a_base_url_reference()
    {
        using var rig = new RestRig(baseUrl: "http://localhost:8080/api?tenant=${secret:secret:noca-canary:value}", authType: "none",
            authConfig: "{}", api: "na_governance",
            operations: [new ApiOperation { OperationId = "governance_createSecret", Api = "na_governance", Method = "POST", Path = "/api/secrets" }]);

        var result = await rig.Executor().ExecuteAsync("governance_createSecret", JsonOf("{}"), JsonOf("{}"),
            JsonOf($$"""{"name":"noca-x","value":"{{TypedSecret}}"}"""), default);

        Assert.Equal(ToolCallRefusal.ScreenRefused, result.ErrorCode);
        Assert.Contains("secret_field", result.Error);
        Assert.Equal(0, rig.Http.Calls);
        Assert.Equal(0, rig.Protector.Decrypts);
        Assert.Equal(0, rig.Trace.Events.Count(e => e.Contains(" secret.access ", StringComparison.Ordinal)));
    }

    // ═══ M2. SSH: an unsuccessful command in a completed session, masked before its summary is cut ═══

    public static TheoryData<string> CommandFailureTexts() => new()
    {
        // The canary straddles the 200-character cut of the first line (it starts at 185).
        "boundary",
        // On a later line, which becomes the summary once the blank lines before it are skipped; and again after it.
        "later-line",
        // On a later, long line, across the cut.
        "later-line-boundary",
        // No error text: the summary is taken from the command's output.
        "output-only",
    };

    private static (Func<SshRunRequest, string?> Error, Func<SshRunRequest, string?> Output) FailureText(string shape) => shape switch
    {
        "boundary" => (r => new string('x', 184) + " " + r.Password + " rejected\nsecond line " + r.Password, _ => null),
        "later-line" => (r => "\n   \n% Login invalid for " + r.Password + "\nthen " + r.Password, _ => null),
        "later-line-boundary" => (r => "\r\n\t\r\n" + new string('z', 185) + r.Password + "\nlast " + r.Password, _ => null),
        "output-only" => (_ => null, r => new string('y', 185) + r.Password),
        _ => throw new ArgumentOutOfRangeException(nameof(shape)),
    };

    [Theory]
    [MemberData(nameof(CommandFailureTexts))]
    public async Task Ssh_a_failed_command_in_a_completed_session_is_masked_before_it_is_summarized(string shape)
    {
        using var rig = new DeviceRig();
        var (handler, runner) = rig.Ssh();
        runner.FailingCommand = "show version";
        (runner.FailingError, runner.FailingOutput) = FailureText(shape);

        // The test is meaningful: cutting the raw text at 200 characters leaves a fragment the exact-value mask cannot
        // find (boundary shapes), or the canary sits on a later line.
        var probe = new SshRunRequest { Host = InScopeIp, Username = "u", Password = Canary, Commands = [] };
        var raw = runner.FailingError!(probe) ?? runner.FailingOutput!(probe)!;
        Assert.Contains(Canary, raw);

        var direct = await handler.ExecuteAsync(Step("ssh", """{"device":"edge-1","command":"show version"}"""), default);

        Assert.Equal(1, runner.Calls);
        Assert.Equal(Canary, runner.Last!.Password);
        Assert.False(direct.Success);
        Assert.Equal("command_failed", direct.ErrorCode);
        Assert.StartsWith("`show version` failed on edge-1: ", direct.Error);
        Assert.Contains(SecretRedactor.Mask, direct.Error);
        AssertNoFragment(direct.Error, "the step error");
        AssertNoFragment(direct.Logs, "the step logs");
        AssertNoFragment(direct.Output.GetRawText(), "the step output");
        Assert.Contains(SecretRedactor.Mask, direct.Output.GetRawText());

        // Through the workflow executor, as the run records it.
        var step = await nashira_backend.Tests.Security.Integrations.HubExecutionBindingTests.RunNodeAsync(
            rig.Db(), handler, new Dictionary<string, object> { ["device"] = "edge-1", ["command"] = "show version" },
            environment: "draft");
        Assert.Equal(2, runner.Calls);
        Assert.Equal("command_failed", step.ErrorCode);
        Assert.Contains("failed on edge-1", step.Error);
        AssertNoFragment(step.Error, "the run's step error");
        AssertNoFragment(step.Logs, "the run's step logs");
        AssertNoFragment(step.Output, "the run's step output");
        AssertNoFragment(rig.Logs.All(), "log lines");
    }

    // The SSH-fallback retry's first error, summarized into the step's logs: masked before it is cut as well.
    [Fact]
    public async Task Ssh_the_fallback_error_in_the_logs_is_masked_before_it_is_summarized()
    {
        using var rig = new DeviceRig();
        var (handler, runner) = rig.Ssh();
        runner.FallbackFrom = r => "\n" + new string('w', 185) + r.Password + "\nsecond " + r.Password;

        var direct = await handler.ExecuteAsync(Step("ssh", """{"device":"edge-1","command":"show version"}"""), default);

        Assert.True(direct.Success, direct.Error);
        Assert.Contains("SSH fallback after: ", direct.Logs);
        Assert.Contains(SecretRedactor.Mask, direct.Logs);
        AssertNoFragment(direct.Logs, "the step logs");
        AssertNoFragment(direct.Output.GetRawText(), "the step output");
    }

    [Fact]
    public void Ssh_summarize_masks_the_whole_text_first()
    {
        var text = new string('x', 185) + Canary + "\nnext";
        Assert.Contains("NOCA-CANARY", text[..200]);
        Assert.DoesNotContain(Canary, text[..200]);

        var summary = SshSnippetHandler.Summarize(text, [Canary]);

        Assert.Equal(new string('x', 185) + SecretRedactor.Mask, summary);
        Assert.Equal("no output", SshSnippetHandler.Summarize(" \n ", [Canary]));
        Assert.Equal("plain failure", SshSnippetHandler.Summarize("\n plain failure \nmore", [Canary]));
    }

    // No part of the canary's distinctive prefix: a truncated canary is a leak too.
    private static void AssertNoFragment(string? text, string where) =>
        Assert.False((text ?? string.Empty).Contains("NOCA-CANARY", StringComparison.Ordinal), $"a canary fragment leaked into {where}: {text}");

    // ═══ S1. Ansible: the credential's username is masked as well as its password ═══

    private const string UserSentinel = "noca-usr-41c9-é";
    private const string UserPrefix = "noca-usr-41c9";

    // A stand-in play that prints the inventory's username and password the way Ansible renders them: in a result's
    // JSON (as is, and with ensure_ascii), in a module's arguments (a repr, on stderr), literally, and on failure in
    // the `fatal: … FAILED! => {json}` line. The recap counts come from the raw output.
    [NocaLinuxTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ansible_the_credential_username_and_password_are_masked_on_success_and_failure(bool succeed)
    {
        var key = NewHostKey();
        using var rig = new DeviceRig(edgePin: key.Fingerprint, scopedPassword: Canary, scopedUsername: UserSentinel);
        using var play = new NocaPhase0RegressionTests.AnsibleStub();
        play.Playbook($$"""
            U=$(sed -n 's/^ *ansible_user: !unsafe "\(.*\)"$/\1/p' "$2" | head -n 1)
            P={{NocaPhase0RegressionTests.AnsibleStub.InventoryPassword}}
            UA=$(printf '%s' "$U" | sed 's/é/\\u00e9/g')
            printf '%s\n' "TASK [debug] ***" "ok: [{{InScopeIp}}] => {" "    \"ansible_user\": \"$U\"" "}"
            printf '%s\n' "ok: [{{InScopeIp}}] => {\"msg\": \"connected as $UA\"}"
            printf '%s\n' "[WARNING]: module args {'remote_user': '$U', 'password': '$P'}" "login $U / $P" >&2
            if [ "{{(succeed ? "ok" : "fail")}}" = fail ]; then
              printf '%s\n' "fatal: [{{InScopeIp}}]: FAILED! => {\"changed\": false, \"msg\": \"Authentication failed for $U with $P\"}"
              printf '%s\n' "PLAY RECAP ***" "{{InScopeIp}}              : ok=2    changed=1    unreachable=0    failed=1"
              exit 2
            fi
            printf '%s\n' "PLAY RECAP ***" "{{InScopeIp}}              : ok=2    changed=1    unreachable=0    failed=0"
            """);

        var step = await play.Handler(rig, new FixedScanner([key])).ExecuteAsync(play.Step("""{"hosts":["edge-1"]}"""), default);

        Assert.Equal(succeed, step.Success);
        Assert.Equal(succeed ? null : "playbook_failed", step.ErrorCode);
        var stdout = step.Output.GetProperty("stdout").GetString()!;
        // Each rendering is masked: the JSON value, the ensure_ascii JSON (and, failing, the fatal line's user and password).
        Assert.Contains("\"ansible_user\": \"[redacted]\"", stdout);
        Assert.Contains("connected as [redacted]", stdout);
        Assert.Contains("module args {'remote_user': '[redacted]', 'password': '[redacted]'}", step.Logs);
        Assert.Contains("login [redacted] / [redacted]", step.Logs);
        if (!succeed)
        {
            Assert.Contains("Authentication failed for [redacted] with [redacted]", stdout);
            Assert.Contains("login [redacted] / [redacted]", step.Error);
        }
        // The counts were read before masking; the controlled fields are the targets' addresses.
        var stats = step.Output.GetProperty("stats").GetProperty(InScopeIp);
        Assert.Equal(2, stats.GetProperty("Ok").GetInt32());
        Assert.Equal(1, stats.GetProperty("Changed").GetInt32());
        Assert.Equal(succeed ? 0 : 1, stats.GetProperty("Failed").GetInt32());
        Assert.Equal(InScopeIp, step.Output.GetProperty("host").GetString());
        Assert.Equal(InScopeIp, Assert.Single(step.Output.GetProperty("hosts").EnumerateArray()).GetString());
        Assert.True(step.Output.GetProperty("changed").GetBoolean());
        foreach (var (text, where) in new[]
                 {
                     (step.Output.GetRawText(), "the step output"), (step.Logs, "the step logs"), (step.Error, "the step error"),
                     (rig.Logs.All(), "log lines"),
                 })
        {
            Assert.False((text ?? string.Empty).Contains(UserPrefix, StringComparison.Ordinal), $"the username leaked into {where}: {text}");
            AssertNoCanary(text, where);
        }
    }

    // A username that collides with a recap key or with part of the target's address: the counts and the controlled
    // fields (host, hosts, the stats keys, changed) are what they were, and the recap's raw text is masked like the rest.
    [NocaLinuxTheory]
    [InlineData("changed")]
    [InlineData("51.100")]
    public async Task Ansible_a_username_colliding_with_recap_text_costs_no_count_and_no_field(string username)
    {
        var key = NewHostKey();
        using var rig = new DeviceRig(edgePin: key.Fingerprint, scopedPassword: Canary, scopedUsername: username);
        using var play = new NocaPhase0RegressionTests.AnsibleStub();
        play.Playbook($$"""
            printf '%s\n' "PLAY RECAP ***" "{{InScopeIp}}              : ok=4    changed=3    unreachable=0    failed=0"
            """);

        var step = await play.Handler(rig, new FixedScanner([key])).ExecuteAsync(play.Step("""{"hosts":["edge-1"]}"""), default);

        Assert.True(step.Success, step.Error);
        Assert.Equal(StepChange.Changed, step.Change);
        var stats = step.Output.GetProperty("stats").GetProperty(InScopeIp);
        Assert.Equal(4, stats.GetProperty("Ok").GetInt32());
        Assert.Equal(3, stats.GetProperty("Changed").GetInt32());
        Assert.Equal(InScopeIp, step.Output.GetProperty("host").GetString());
        Assert.True(step.Output.GetProperty("changed").GetBoolean());
        var recapRaw = step.Output.GetProperty("recap").GetProperty("raw").GetString()!;
        Assert.Contains(SecretRedactor.Mask, recapRaw);
        Assert.DoesNotContain(username, recapRaw);
    }

    [Fact]
    public void Ansible_redaction_masks_a_username_in_every_form_and_leaves_short_ones_inside_text()
    {
        var user = "ops" + (char)0xE9 + "-admin";
        var text = $"user={user} json=\"ops\\u00e9-admin\" repr='{user}' and adm stays";

        var masked = AnsiblePlaybookSnippetHandler.RedactPasswords(text, [user, "adm"]);

        Assert.Equal("user=[redacted] json=\"[redacted]\" repr='[redacted]' and adm stays", masked);
    }
}
