using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Conversation;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.Permissions;
using nashira_backend.Services.Ai.RestExecutor;
using nashira_backend.Services.Ai.Secrets;
using nashira_backend.Services.Ai.SelfCorrection;
using nashira_backend.Services.Ai.Tools;
using nashira_backend.Services.Ai.Tools.Handlers;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Security;
using nashira_backend.Services.Ssh;
using nashira_backend.Services.Trace;
using nashira_backend.Services.Worker;
using nashira_backend.Services.Worker.Handlers;
using static nashira_backend.Tests.NocaPhase0;

namespace nashira_backend.Tests;

// NOCA Phase 0, Control 1 (authority hardening): one regression per bypass. Each test is the bypass as it used to
// work, and asserts it now fails closed, next to the legitimate use that must keep working.
public class NocaPhase0RegressionTests
{
    // ═══ 1. execute_operation: every origin screened; no ${secret:} expansion in model-authored parts ═══

    [Fact]
    public async Task Rest_a_secret_reference_in_a_body_is_refused_on_a_non_hub_spec_and_nothing_is_sent()
    {
        using var rig = new RestRig();
        var result = await rig.Executor().ExecuteAsync("noca_post", JsonOf("""{"id":"1"}"""), JsonOf("{}"),
            JsonOf("""{"note":"${secret:credential:noca-cred:password}"}"""), default);

        Assert.False(result.Success);
        Assert.Equal(ToolCallRefusal.ScreenRefused, result.ErrorCode);
        // Refused as a credential (the marker's "secret:" already reads as a key=value secret) or as a reference.
        Assert.True(result.Error!.Contains("secret_reference") || result.Error.Contains("credential_value"), result.Error);
        Assert.Equal(0, rig.Http.Calls);
        Assert.Equal(0, rig.Protector.Decrypts);
    }

    [Theory]
    [InlineData("""{"id":"${secret:secret:noca-canary:value}"}""", "{}")]
    [InlineData("""{"id":"1"}""", """{"q":"${secret:secret:noca-canary:value}"}""")]
    [InlineData("""{"id":"1"}""", """{"${secret:secret:noca-canary:value}":"x"}""")]
    public async Task Rest_a_secret_reference_in_path_or_query_params_is_refused(string pathParams, string queryParams)
    {
        using var rig = new RestRig();
        var result = await rig.Executor().ExecuteAsync("noca_post", JsonOf(pathParams), JsonOf(queryParams), JsonOf("{}"), default);

        Assert.Equal(ToolCallRefusal.ScreenRefused, result.ErrorCode);
        Assert.Equal(0, rig.Http.Calls);
        Assert.Equal(0, rig.Protector.Decrypts);
    }

    // The na_* self-API (no base URL, no integration) is an origin too: it used to be expanded with the session switch on.
    [Fact]
    public async Task Rest_a_self_call_is_screened_too()
    {
        using var rig = new RestRig(baseUrl: null, authType: "none", authConfig: "{}");
        var result = await rig.Executor().ExecuteAsync("noca_post", JsonOf("""{"id":"1"}"""), JsonOf("{}"),
            JsonOf("""{"note":"${secret:credential:noca-cred:password}"}"""), default);

        Assert.Equal(ToolCallRefusal.ScreenRefused, result.ErrorCode);
        Assert.Equal(0, rig.Http.Calls);
    }

    // Raw secret material authored through an API call (e.g. POST a credential to this backend's own API) is refused
    // like the secret-authoring tools are.
    [Theory]
    [InlineData("""{"name":"x","password":"typed-by-the-model"}""")]
    [InlineData("""{"nested":{"private_key":"typed-by-the-model"}}""")]
    [InlineData("""[{"token":"typed-by-the-model"}]""")]
    public async Task Rest_a_secret_named_field_with_a_value_is_refused(string body)
    {
        using var rig = new RestRig(baseUrl: null, authType: "none", authConfig: "{}");
        var result = await rig.Executor().ExecuteAsync("noca_post", JsonOf("""{"id":"1"}"""), JsonOf("{}"), JsonOf(body), default);

        Assert.Equal(ToolCallRefusal.ScreenRefused, result.ErrorCode);
        Assert.Contains("secret_field", result.Error);
        Assert.Equal(0, rig.Http.Calls);
    }

    [Fact]
    public async Task Rest_a_clean_body_is_sent_exactly_as_written_with_the_spec_auth_attached()
    {
        using var rig = new RestRig();
        var result = await rig.Executor().ExecuteAsync("noca_post", JsonOf("""{"id":"7"}"""), JsonOf("""{"q":"a"}"""),
            JsonOf("""{"name":"edge-1","credential_id":"3f1d2c4b-0000-4000-8000-000000000001"}"""), default);

        Assert.True(result.Success, result.Error);
        Assert.Equal(1, rig.Http.Calls);
        Assert.Equal("""{"name":"edge-1","credential_id":"3f1d2c4b-0000-4000-8000-000000000001"}""", rig.Http.LastBody);
        Assert.Equal("https://203.0.113.20/echo/7?q=a", rig.Http.LastUri);
        // The spec's declared auth slot still resolves the stored secret, right before the wire.
        Assert.Equal($"Bearer {Canary}", rig.Http.LastAuthorization);
    }

    [Fact]
    public async Task Rest_auth_material_echoed_by_the_upstream_is_masked_in_body_and_headers()
    {
        using var rig = new RestRig();
        var result = await rig.Executor().ExecuteAsync("noca_get", JsonOf("{}"), JsonOf("{}"), default, default);

        Assert.True(result.Success, result.Error);
        Assert.Equal($"Bearer {Canary}", rig.Http.LastAuthorization);
        AssertNoCanary(result.Body.GetRawText(), "the response body");
        AssertNoCanary(JsonSerializer.Serialize(result.Headers), "the response headers");
        Assert.Contains(SecretRedactor.Mask, result.Body.GetRawText());
        // Ordinary headers are not secret material and are not masked.
        Assert.Equal("application/json; charset=utf-8", result.Headers!["Content-Type"]);
    }

    [Fact]
    public async Task Rest_a_basic_credential_is_masked_in_every_form_the_upstream_could_echo()
    {
        using var rig = new RestRig(authType: "basic",
            authConfig: """{"username":"noca-user","password":"${secret:credential:noca-cred:password}"}""");
        var result = await rig.Executor().ExecuteAsync("noca_get", JsonOf("{}"), JsonOf("{}"), default, default);

        Assert.True(result.Success, result.Error);
        Assert.StartsWith("Basic ", rig.Http.LastAuthorization);
        AssertNoCanary(result.Body.GetRawText(), "the response body");
        Assert.DoesNotContain(rig.Http.LastAuthorization!["Basic ".Length..], result.Body.GetRawText());
        AssertNoCanary(JsonSerializer.Serialize(result.Headers), "the response headers");
    }

    // ─── REST response redaction keeps the upstream's schema (S4) ───

    // A token that collides with property names: the response never renames a property — names are read by name by
    // downstream rest_call expressions — and only the values carrying the token are masked. A token too short to be
    // told from a coincidence ("id", under the 4-character floor) leaves the body as it is; one of 4 characters or
    // more that is a WHOLE property name is the token echoed as a name (PR review SF6), and the body is withheld
    // whole instead (Rest_a_short_credential_echoed_as_a_whole_property_name_withholds_the_body).
    [Theory]
    [InlineData("id")]
    public async Task Rest_a_secret_that_collides_with_a_property_name_never_renames_it(string token)
    {
        using var rig = new RestRig(authConfig: $$"""{"value":"{{token}}"}""");
        rig.Http.Reply = auth => JsonSerializer.Serialize(new
        {
            id = 7,
            status = "active",
            data = new { status = "up", items = new[] { new { id = "a", data = "x" } } },
            you_sent = auth,
        });

        var result = await rig.Executor().ExecuteAsync("noca_get", JsonOf("{}"), JsonOf("{}"), default, default);

        Assert.True(result.Success, result.Error);
        Assert.Equal($"Bearer {token}", rig.Http.LastAuthorization);
        var body = result.Body;
        Assert.Equal(["id", "status", "data", "you_sent"], body.EnumerateObject().Select(p => p.Name));
        Assert.Equal(7, body.GetProperty("id").GetInt32());
        Assert.Equal(["status", "items"], body.GetProperty("data").EnumerateObject().Select(p => p.Name));
        Assert.Equal(["id", "data"], body.GetProperty("data").GetProperty("items")[0].EnumerateObject().Select(p => p.Name));
        // The echoed header is masked as a value.
        Assert.Equal(SecretRedactor.Mask, body.GetProperty("you_sent").GetString());
        Assert.DoesNotContain(SecretRedactor.Mask, string.Join(",", body.EnumerateObject().Select(p => p.Name)));
    }

    // `tokn_a` masked as a name would become "[redacted]_a" — the very name of its sibling: one duplicate name, one
    // value lost to a reader. Names are never masked, so both stay distinct, and an upstream's own duplicate keys
    // pass through as they came.
    [Fact]
    public async Task Rest_masking_never_produces_duplicate_property_names_and_keeps_the_upstreams_own()
    {
        const string token = "tokn";
        using var rig = new RestRig(authConfig: $$"""{"value":"{{token}}"}""");
        rig.Http.Reply = _ => """{"tokn_a":1,"[redacted]_a":2,"dup":"tokn-x","dup":"y"}""";

        var result = await rig.Executor().ExecuteAsync("noca_get", JsonOf("{}"), JsonOf("{}"), default, default);

        Assert.True(result.Success, result.Error);
        Assert.Equal("""{"tokn_a":1,"[redacted]_a":2,"dup":"[redacted]-x","dup":"y"}""", result.Body.GetRawText());
        Assert.Equal(["tokn_a", "[redacted]_a", "dup", "dup"], result.Body.EnumerateObject().Select(p => p.Name));
    }

    // A non-JSON body is text: masked as text inside the raw wrapper.
    [Fact]
    public async Task Rest_a_text_response_is_masked_as_text()
    {
        using var rig = new RestRig();
        rig.Http.Reply = auth => $"plain text: you sent {auth}";

        var result = await rig.Executor().ExecuteAsync("noca_get", JsonOf("{}"), JsonOf("{}"), default, default);

        Assert.Equal($"plain text: you sent {SecretRedactor.Mask}", result.Body.GetProperty("raw").GetString());
        AssertNoCanary(result.Body.GetRawText(), "the response body");
    }

    // Credential-length material echoed as a property NAME is no collision: the body is withheld whole, never
    // renamed and never passed on.
    [Fact]
    public async Task Rest_a_credential_echoed_as_a_property_name_withholds_the_body()
    {
        using var rig = new RestRig();
        rig.Http.Reply = auth => JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["ok"] = true,
            ["sessions"] = new Dictionary<string, string> { [auth!["Bearer ".Length..]] = "active" },
        });

        var result = await rig.Executor().ExecuteAsync("noca_get", JsonOf("{}"), JsonOf("{}"), default, default);

        AssertNoCanary(result.Body.GetRawText(), "the response body");
        Assert.True(result.Body.TryGetProperty("withheld", out _));
    }

    // A catalogued rest_call workflow step (no hub connection) reaches the same executor: screened the same way.
    [Fact]
    public async Task Rest_a_workflow_rest_call_step_is_screened_too()
    {
        using var rig = new RestRig();
        var handler = new RestCallSnippetHandler(rig.Executor(), new RedirectRefusalMappingTests.AllowAllGuard(), rig.Secrets, rig.Http);

        var step = await handler.ExecuteAsync(Step("rest_call",
            """{"operation_id":"noca_post","path_params":{"id":"1"},"body":{"x":"${secret:secret:noca-canary:value}"}}"""), default);

        Assert.False(step.Success);
        Assert.Equal(ToolCallRefusal.ScreenRefused, step.ErrorCode);
        Assert.Equal(0, rig.Http.Calls);
    }

    [Fact]
    public void Screening_an_operation_refuses_credentials_references_and_secret_fields_and_flags_urls_on_self_calls()
    {
        var empty = JsonOf("{}");
        var reference = ArgScreening.CheckOperation(empty, empty,
            JsonOf("""{"a":"${secret:x:y:z}"}"""), "GET", "203.0.113.20", selfCall: false);
        Assert.True(reference.Refuse);
        Assert.Contains(reference.Category, new[] { "secret_reference", "credential_value" });
        // A marker split by a zero-width character is still a reference.
        Assert.True(ArgScreening.CheckOperation(empty, empty,
            JsonOf("{\"a\":\"$\u200b{secret:x:y:z}\"}"), "GET", "203.0.113.20", selfCall: false).Refuse);
        Assert.Equal("credential_value", ArgScreening.CheckOperation(empty, JsonOf("""{"q":"Bearer abcdefghijklmnopqrstu"}"""),
            default, "GET", "203.0.113.20", selfCall: false).Category);
        Assert.Equal("secret_field", ArgScreening.CheckOperation(empty, empty,
            JsonOf("""{"api_key":"k-1"}"""), "POST", "203.0.113.20", selfCall: true).Category);
        // An id is not material: a field named like a secret holding a GUID passes.
        Assert.False(ArgScreening.CheckOperation(empty, empty,
            JsonOf("""{"credential":"3f1d2c4b-0000-4000-8000-000000000001"}"""), "POST", "203.0.113.20", selfCall: true).Refuse);
        // A foreign URL: refused for a write to another system, only flagged for a read or a self-call.
        var url = JsonOf("""{"target":"https://192.0.2.50/hook"}""");
        Assert.True(ArgScreening.CheckOperation(empty, empty, url, "POST", "203.0.113.20", selfCall: false).Refuse);
        Assert.True(ArgScreening.CheckOperation(empty, empty, url, "GET", "203.0.113.20", selfCall: false).Flagged);
        Assert.True(ArgScreening.CheckOperation(empty, empty, url, "POST", "localhost", selfCall: true).Flagged);
        Assert.Equal(ArgVerdict.Clean, ArgScreening.CheckOperation(JsonOf("""{"id":"7"}"""), empty,
            JsonOf("""{"name":"edge-1"}"""), "POST", "203.0.113.20", selfCall: false));
    }

    // ═══ 1b. workflow definitions sent through the self-API keep their credential-name references (M1) ═══

    private static RestRig WorkflowsRig(string? baseUrl = null) =>
        new(baseUrl: baseUrl, authType: "none", authConfig: "{}", api: "na_workflows", operations: RestRig.WorkflowOperations);

    // A node naming its credential the portable way (bundle/SPEC.md §4, NodeReferences): by NAME.
    private static string WorkflowBody(string overrides, string extra = "") => $$"""
        {"name":"noca-wf","nodes":[{"id":"login","snippet_id":"3f1d2c4b-0000-4000-8000-0000000000aa",
          "config_overrides":{{overrides}}}],"edges":[]{{extra}}}
        """;

    private const string NamedCredential = """{"device":"edge-1","command":"show version","credential":"noca-cred"}""";

    [Fact]
    public async Task Rest_a_workflow_created_through_the_self_api_keeps_its_named_credential()
    {
        using var rig = WorkflowsRig();
        var body = JsonOf(WorkflowBody(NamedCredential));

        var result = await rig.Executor().ExecuteAsync("workflows_create", JsonOf("{}"), JsonOf("{}"), body, default);

        Assert.True(result.Success, result.Error);
        Assert.Equal(1, rig.Http.Calls);
        Assert.Equal(body.GetRawText(), rig.Http.LastBody);
        Assert.EndsWith("/api/workflows", new Uri(rig.Http.LastUri!).AbsolutePath);
    }

    [Fact]
    public async Task Rest_a_workflow_updated_through_the_self_api_keeps_its_named_credential()
    {
        using var rig = WorkflowsRig();
        var body = JsonOf(WorkflowBody(NamedCredential, extra: ""","change_summary":"use noca-cred" """));

        var result = await rig.Executor().ExecuteAsync("workflows_update",
            JsonOf("""{"id":"3f1d2c4b-0000-4000-8000-0000000000bb"}"""), JsonOf("{}"), body, default);

        Assert.True(result.Success, result.Error);
        Assert.Equal(body.GetRawText(), rig.Http.LastBody);
        Assert.EndsWith("/api/workflows/3f1d2c4b-0000-4000-8000-0000000000bb", new Uri(rig.Http.LastUri!).AbsolutePath);
    }

    // Only the reference position, and only a plain name: material anywhere in the definition is still refused.
    [Theory]
    [InlineData("""{"device":"edge-1","password":"typed-by-the-model"}""", "")]
    [InlineData("""{"device":"edge-1","token":"typed-by-the-model"}""", "")]
    [InlineData("""{"device":"edge-1","credential":"${secret:credential:noca-cred:password}"}""", "")]
    [InlineData("""{"device":"edge-1","credential":"Bearer abcdefghijklmnopqrstuvwxyz0123"}""", "")]
    [InlineData(NamedCredential, ""","credential":"noca-cred" """)]
    [InlineData(NamedCredential, ""","metadata":{"api_key":"typed-by-the-model"}""")]
    public async Task Rest_secret_material_in_a_workflow_definition_is_still_refused(string overrides, string extra)
    {
        using var rig = WorkflowsRig();

        var result = await rig.Executor().ExecuteAsync("workflows_create", JsonOf("{}"), JsonOf("{}"),
            JsonOf(WorkflowBody(overrides, extra)), default);

        Assert.Equal(ToolCallRefusal.ScreenRefused, result.ErrorCode);
        Assert.Equal(0, rig.Http.Calls);
    }

    // The credential-name contract has no length limit (CredentialRules; the controller and the column set none): a
    // long ordinary name — an existing credential's — is kept through the self-API exactly like a short one.
    [Theory]
    [InlineData(200)]
    [InlineData(201)]
    [InlineData(1024)]
    [InlineData(4000)]
    [InlineData(16384)]
    public async Task Rest_a_workflow_keeps_a_long_ordinary_credential_name(int length)
    {
        var name = ("core router admin credential " + new string('x', length))[..length];
        Assert.True(Data.Models.CredentialRules.IsValidName(name));
        using var rig = WorkflowsRig();
        var body = JsonOf(WorkflowBody(JsonSerializer.Serialize(new { device = "edge-1", command = "show version", credential = name })));

        var created = await rig.Executor().ExecuteAsync("workflows_create", JsonOf("{}"), JsonOf("{}"), body, default);
        var updated = await rig.Executor().ExecuteAsync("workflows_update",
            JsonOf("""{"id":"3f1d2c4b-0000-4000-8000-0000000000bb"}"""), JsonOf("{}"), body, default);

        Assert.True(created.Success, created.Error);
        Assert.True(updated.Success, updated.Error);
        Assert.Equal(body.GetRawText(), rig.Http.LastBody);
    }

    // The credential shapes run in time linear in the text: a long run of letters (what made the URL shape quadratic
    // under the backtracking engine and timed out — failing closed — on a loaded host) is checked many times over
    // well inside the shapes' own 100 ms bound, and is not a credential.
    [Fact]
    public void Credential_shapes_check_long_ordinary_text_in_linear_time()
    {
        var text = "core router admin credential " + new string('x', 64 * 1024);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 20; i++)
            Assert.False(CredentialShapes.LooksLikeCredential(text));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
        Assert.True(ArgScreening.IsPlainName(JsonOf(JsonSerializer.Serialize(text[..4000]))));
    }

    // Detection is unchanged by the engine: each shape is still found, at the end of a long ordinary text too — and
    // exactly the shape's span is masked: the ordinary text before and after it survives verbatim. (On a timeout the
    // shapes fail closed — LooksLikeCredential answers true and Redact returns "[redacted]" for the whole input — so
    // asserting the exact masked text is what tells real detection from that fallback.)
    [Theory]
    [InlineData("AKIAABCDEFGHIJKLMNOP", "[redacted]")]
    [InlineData("ghp_abcdefghijklmnopqrstuvwxyz0123", "[redacted]")]
    [InlineData("xoxb-1234567890-abcdef", "[redacted]")]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----", "[redacted]")]
    [InlineData("Bearer abcdefghijklmnop.qrs", "[redacted]")]
    [InlineData("eyJhbGciOiJIUzI1.eyJzdWIiOiIx.c2lnbmF0dXJl", "[redacted]")]
    [InlineData("sk-abcdefghijklmnopqrstuvwx", "[redacted]")]
    [InlineData("Password=hunter22;", "[redacted];")]
    [InlineData("https://admin:hunter22@198.51.100.10/", "[redacted]198.51.100.10/")]
    [InlineData("1abc+x.y://admin:hunter22@198.51.100.10/", "1[redacted]198.51.100.10/")]
    public void Credential_shapes_still_find_every_shape_in_long_text(string shape, string masked)
    {
        const string suffix = " then ordinary words after it";
        var prefix = "core router admin credential " + new string('x', 4000) + " ";
        Assert.True(CredentialShapes.LooksLikeCredential(shape));
        Assert.Equal(masked, CredentialShapes.Redact(shape));
        var padded = prefix + shape + suffix;
        Assert.True(CredentialShapes.LooksLikeCredential(padded));
        Assert.Equal(prefix + masked + suffix, CredentialShapes.Redact(padded));
        Assert.False(ArgScreening.IsPlainName(JsonOf(JsonSerializer.Serialize(padded))));
    }

    // The other side of each boundary: one character short, no word boundary, the public half of a key pair, a
    // keyword inside a longer word, `user:password@` outside the authority. Not a credential — alone or after the
    // same long ordinary text — and returned unchanged (a timeout would have answered true and masked it all).
    [Theory]
    [InlineData("AKIAABCDEFGHIJKLMNO")]
    [InlineData("XAKIAABCDEFGHIJKLMNOP")]
    [InlineData("ghp_abcdefghijklmnopqrs")]
    [InlineData("xoxb-123456789")]
    [InlineData("-----BEGIN RSA PUBLIC KEY-----")]
    [InlineData("Bearer abcdefghijk")]
    [InlineData("eyJhbGciOiJIUzI1.eyJzdWI.c2lnbmF0dXJl")]
    [InlineData("sk-abcdefghijklmnopqrs")]
    [InlineData("mypassword=hunter22")]
    [InlineData("https://198.51.100.10/admin:hunter22@edge")]
    public void Credential_shapes_leave_near_misses_alone_in_long_text(string nearMiss)
    {
        var padded = "core router admin credential " + new string('x', 4000) + " " + nearMiss + " and more words";
        foreach (var text in new[] { nearMiss, padded })
        {
            Assert.False(CredentialShapes.LooksLikeCredential(text));
            Assert.Equal(text, CredentialShapes.Redact(text));
        }
    }

    // What is not a name stays refused at any length: a template, a control character, a credential shape.
    [Theory]
    [InlineData("noca-cred\nsecond-line")]
    [InlineData("${secret:credential:noca-cred:password}")]
    [InlineData("password=hunter2-typed-by-the-model")]
    [InlineData("AKIAIOSFODNN7EXAMPLE")]
    public void Screening_a_credential_reference_that_is_not_a_plain_name_is_not_exempt(string value)
    {
        Assert.False(ArgScreening.IsPlainName(JsonOf(JsonSerializer.Serialize(value))));
        Assert.False(ArgScreening.IsPlainName(JsonOf(JsonSerializer.Serialize(new string('x', 300) + " " + value))));
        Assert.False(ArgScreening.IsPlainName(JsonOf("\"   \"")));
        Assert.False(ArgScreening.IsPlainName(JsonOf("42")));
    }

    [Fact]
    public async Task Rest_a_credential_named_outside_a_node_s_overrides_is_still_refused()
    {
        using var rig = WorkflowsRig();
        var body = JsonOf("""{"name":"noca-wf","nodes":[{"id":"login","credential":"noca-cred","config_overrides":{}}],"edges":[]}""");

        var result = await rig.Executor().ExecuteAsync("workflows_create", JsonOf("{}"), JsonOf("{}"), body, default);

        Assert.Equal(ToolCallRefusal.ScreenRefused, result.ErrorCode);
        Assert.Contains("secret_field", result.Error);
    }

    // The exemption is the workflow definition's schema, on this backend: another operation, or the same path on a
    // spec that is not a self-call, screens the same body as opaque.
    [Fact]
    public async Task Rest_the_name_exemption_holds_only_for_workflow_definitions_sent_to_this_backend()
    {
        var body = JsonOf(WorkflowBody(NamedCredential));

        using (var rig = WorkflowsRig())
        {
            var other = await rig.Executor().ExecuteAsync("workflows_simulate",
                JsonOf("""{"id":"3f1d2c4b-0000-4000-8000-0000000000bb"}"""), JsonOf("{}"), body, default);
            Assert.Contains("secret_field", other.Error);
        }
        using (var rig = WorkflowsRig(baseUrl: "https://203.0.113.20"))
        {
            var foreign = await rig.Executor().ExecuteAsync("workflows_create", JsonOf("{}"), JsonOf("{}"), body, default);
            Assert.Contains("secret_field", foreign.Error);
            Assert.Equal(0, rig.Http.Calls);
        }

        Assert.Equal(ArgScreening.OperationBody.WorkflowDefinition, RestOperationExecutor.BodyShape(RestRig.WorkflowOperations[0]));
        Assert.Equal(ArgScreening.OperationBody.WorkflowDefinition, RestOperationExecutor.BodyShape(RestRig.WorkflowOperations[1]));
        Assert.Equal(ArgScreening.OperationBody.Opaque, RestOperationExecutor.BodyShape(RestRig.WorkflowOperations[2]));
        Assert.Equal(ArgScreening.OperationBody.Opaque, RestOperationExecutor.BodyShape(
            new Services.Ai.Specs.ApiOperation { OperationId = "x", Api = "noca-api", Method = "POST", Path = "/api/workflows" }));
    }

    // ═══ 1c. a linked legacy integration: its own base URL and credential, screened and masked like the rest (S3) ═══

    [Theory]
    [InlineData(Credential.AuthMethodToken)]
    [InlineData(Credential.AuthMethodApiKey)]
    [InlineData(Credential.AuthMethodPassword)]
    public async Task Rest_a_linked_legacy_integration_authenticates_with_its_credential_and_masks_the_echo(string method)
    {
        using var rig = new RestRig(linkedAuthMethod: method);

        var result = await rig.Executor().ExecuteAsync("noca_post", JsonOf("""{"id":"7"}"""), JsonOf("""{"q":"a"}"""),
            JsonOf("""{"name":"edge-1"}"""), default);

        Assert.True(result.Success, result.Error);
        Assert.Equal(1, rig.Http.Calls);
        // The integration's base URL, the body as written.
        Assert.Equal("https://203.0.113.30/echo/7?q=a", rig.Http.LastUri);
        Assert.Equal("""{"name":"edge-1"}""", rig.Http.LastBody);
        // The integration's credential, in the slot its auth method selects.
        switch (method)
        {
            case Credential.AuthMethodToken:
                Assert.Equal($"Bearer {Canary}", rig.Http.LastAuthorization);
                break;
            case Credential.AuthMethodApiKey:
                Assert.Null(rig.Http.LastAuthorization);
                Assert.Equal(Canary, rig.Http.LastHeaders["X-API-Key"]);
                break;
            default:
                Assert.Equal("Basic " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"noca-user:{Canary}")),
                    rig.Http.LastAuthorization);
                break;
        }
        Assert.Equal(1, rig.Protector.Decrypts);
        // Echoed back in every form, and masked in all of them.
        AssertNoCanary(result.Body.GetRawText(), "the response body");
        AssertNoCanary(JsonSerializer.Serialize(result.Headers), "the response headers");
        Assert.Contains(SecretRedactor.Mask, result.Body.GetRawText());
        AssertNoCanary(rig.Logs.All(), "log lines");
    }

    // ─── response masking follows the material applied, not the header's name (round 4, M2) ───

    // An administrator names the header: the spec's `header` and `token` slots, and an integration's api-key header,
    // can be called anything — here a name with none of the words a credential header usually has. What was put in
    // it is masked out of the echo all the same, in the body and in the response headers.
    [Theory]
    [InlineData("header", """{"header":"X-Tenant-Ident","value":"${secret:secret:noca-canary:value}"}""")]
    [InlineData("token", """{"header":"X-Tenant-Ident","prefix":"Ident ","value":"${secret:secret:noca-canary:value}"}""")]
    public async Task Rest_spec_auth_under_a_custom_header_name_is_masked_in_the_echo(string authType, string authConfig)
    {
        using var rig = new RestRig(authType: authType, authConfig: authConfig);

        var result = await rig.Executor().ExecuteAsync("noca_get", JsonOf("{}"), JsonOf("{}"), default, default);

        Assert.True(result.Success, result.Error);
        Assert.Null(rig.Http.LastAuthorization);
        Assert.Contains(Canary, rig.Http.LastHeaders["X-Tenant-Ident"]);
        Assert.False(RestOperationExecutor.CarriesCredential("X-Tenant-Ident"));
        AssertNoCanary(result.Body.GetRawText(), "the response body");
        AssertNoCanary(JsonSerializer.Serialize(result.Headers), "the response headers");
        Assert.Contains(SecretRedactor.Mask, result.Body.GetRawText());
        Assert.Contains(SecretRedactor.Mask, result.Headers!["X-Echo-Headers"]);
    }

    [Fact]
    public async Task Rest_a_linked_api_key_under_a_custom_header_name_is_masked_in_the_echo()
    {
        using var rig = new RestRig(linkedAuthMethod: Credential.AuthMethodApiKey, linkedApiKeyHeader: "X-Tenant-Ident");

        var result = await rig.Executor().ExecuteAsync("noca_get", JsonOf("{}"), JsonOf("{}"), default, default);

        Assert.True(result.Success, result.Error);
        Assert.Equal(Canary, rig.Http.LastHeaders["X-Tenant-Ident"]);
        AssertNoCanary(result.Body.GetRawText(), "the response body");
        AssertNoCanary(JsonSerializer.Serialize(result.Headers), "the response headers");
        Assert.Contains(SecretRedactor.Mask, result.Headers!["X-Echo-Headers"]);
    }

    // A secret reference an administrator put in the base URL's path (the second secret has characters a URL
    // escapes): the operation path follows it, there is no query, the upstream echoes the request line (as sent, and as
    // text) and every form is masked. The spec's own base URL and a linked integration's alike.
    [Theory]
    [InlineData("https://203.0.113.20/t/${secret:secret:noca-canary:value}", false)]
    [InlineData("https://203.0.113.20/t/${secret:secret:noca-url-canary:value}", false)]
    [InlineData("https://203.0.113.30/t/${secret:secret:noca-url-canary:value}", true)]
    public async Task Rest_a_secret_in_the_configured_base_url_path_is_masked_in_the_echo(string baseUrl, bool linked)
    {
        using var rig = BaseUrlRig(baseUrl, linked);

        var result = await rig.Executor().ExecuteAsync("noca_get", JsonOf("{}"), JsonOf("{}"), default, default);

        Assert.True(result.Success, result.Error);
        // It was sent: the reference was resolved into the path, ahead of the operation's own path, with no query.
        Assert.Contains(Canary, rig.Http.LastUri);
        var sent = rig.Http.LastRequestUri!;
        Assert.StartsWith("/t/", sent.AbsolutePath);
        Assert.EndsWith("/echo", sent.AbsolutePath);
        Assert.Contains(Canary, Uri.UnescapeDataString(sent.AbsolutePath));
        Assert.Equal(string.Empty, sent.Query);
        AssertBaseUrlEchoMasked(rig, result);
    }

    // A secret reference in the base URL's query. This fixture tests RESPONSE MASKING ONLY: CombineUrl appends the
    // operation path after the whole base URL (a joining rule older than this work), so the request goes to the base
    // URL's own path with the operation path at the end of its query (`/api?key=<value>/echo`), and that is asserted as
    // it is, separately, rather than taken for a well-formed operation URL.
    [Theory]
    [InlineData("https://203.0.113.20/api?key=${secret:secret:noca-url-canary:value}", false)]
    [InlineData("https://203.0.113.30/api?key=${secret:secret:noca-canary:value}", true)]
    public async Task Rest_a_secret_in_the_configured_base_url_query_is_masked_in_the_echo(string baseUrl, bool linked)
    {
        using var rig = BaseUrlRig(baseUrl, linked);

        var result = await rig.Executor().ExecuteAsync("noca_get", JsonOf("{}"), JsonOf("{}"), default, default);

        Assert.True(result.Success, result.Error);
        var sent = rig.Http.LastRequestUri!;
        Assert.Equal("/api", sent.AbsolutePath);
        Assert.StartsWith("?key=", sent.Query);
        Assert.EndsWith("/echo", sent.Query);
        Assert.Contains(Canary, Uri.UnescapeDataString(sent.Query));
        AssertBaseUrlEchoMasked(rig, result);
    }

    private static RestRig BaseUrlRig(string baseUrl, bool linked) => linked
        // The linked token is not the canary: only the base URL carries it.
        ? new RestRig(linkedAuthMethod: Credential.AuthMethodToken, linkedBaseUrl: baseUrl, linkedMaterial: "noca-linked-token")
        : new RestRig(baseUrl: baseUrl, authType: "none", authConfig: "{}");

    private static void AssertBaseUrlEchoMasked(RestRig rig, RestExecutionResult result)
    {
        AssertNoCanary(result.Body.GetRawText(), "the response body");
        AssertNoCanary(JsonSerializer.Serialize(result.Headers), "the response headers");
        Assert.Contains(SecretRedactor.Mask, result.Headers!["X-Echo-Uri"]);
        Assert.Contains(SecretRedactor.Mask, result.Headers["X-Echo-Uri-Text"]);
        AssertNoCanary(rig.Logs.All(), "log lines");
    }

    // ─── what is masked is what was sent: one resolution per reference (round 5, M1) ───

    // A resolver whose answer changes between reads: the base URL's reference is resolved once, and the value in the
    // request line is the value masked out of the echo. (Resolved a second time for masking, the echo kept `-r1`.)
    [Theory]
    [InlineData("https://203.0.113.20/t/${secret:secret:noca-canary:value}", false)]
    [InlineData("https://203.0.113.20/api?key=${secret:secret:noca-canary:value}", false)]
    [InlineData("https://203.0.113.30/t/${secret:secret:noca-canary:value}", true)]
    public async Task Rest_a_base_url_reference_is_resolved_once_and_the_value_sent_is_the_value_masked(string baseUrl, bool linked)
    {
        using var rig = BaseUrlRig(baseUrl, linked);
        var rotating = new RotatingResolver(Canary);

        var result = await rig.Executor(rotating).ExecuteAsync("noca_get", JsonOf("{}"), JsonOf("{}"), default, default);

        Assert.True(result.Success, result.Error);
        Assert.Equal(1, rotating.Resolutions);
        Assert.Contains(Canary + "-r1", rig.Http.LastUri);
        AssertBaseUrlEchoMasked(rig, result);
    }

    // Basic auth whose username and password are both references, from a resolver that changes its answer: two
    // resolutions, and the username the upstream names back ("whoami") is masked as well as the pair.
    [Fact]
    public async Task Rest_basic_auth_references_are_resolved_once_each_and_masked_as_sent()
    {
        using var rig = new RestRig(authType: "basic",
            authConfig: """{"username":"${secret:secret:noca-canary:value}","password":"${secret:secret:noca-canary:value}"}""");
        rig.Http.Reply = WhoAmI;
        var rotating = new RotatingResolver(Canary);

        var result = await rig.Executor(rotating).ExecuteAsync("noca_get", JsonOf("{}"), JsonOf("{}"), default, default);

        Assert.True(result.Success, result.Error);
        Assert.Equal(2, rotating.Resolutions);
        Assert.Equal("Basic " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{Canary}-r1:{Canary}-r2")),
            rig.Http.LastAuthorization);
        Assert.Equal(SecretRedactor.Mask, result.Body.GetProperty("whoami").GetString());
        AssertNoCanary(result.Body.GetRawText(), "the response body");
        AssertNoCanary(JsonSerializer.Serialize(result.Headers), "the response headers");
    }

    // With the production resolver: each reference is looked up, decrypted and traced once — the base URL's and the
    // spec bearer's — never a second time to build the masking set.
    [Fact]
    public async Task Rest_each_reference_is_resolved_decrypted_and_traced_once()
    {
        using var rig = new RestRig(baseUrl: "https://203.0.113.20/t/${secret:secret:noca-url-canary:value}");

        var result = await rig.Executor().ExecuteAsync("noca_get", JsonOf("{}"), JsonOf("{}"), default, default);

        Assert.True(result.Success, result.Error);
        Assert.Equal(2, rig.Protector.Decrypts);
        var accesses = rig.Trace.Events.Where(e => e.Contains(" secret.access ", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, accesses.Count);
        Assert.Single(accesses, e => e.Contains("\"id_or_name\":\"noca-url-canary\"", StringComparison.Ordinal));
        Assert.Single(accesses, e => e.Contains("\"id_or_name\":\"noca-canary\"", StringComparison.Ordinal));
        AssertBaseUrlEchoMasked(rig, result);
    }

    // A Basic username that came from a secret reference is material: the spec's, and a linked integration's (its
    // auth_config's username, with the linked credential's password). The upstream names the login back and it is
    // masked. A literal username is configuration and stays readable (the control).
    [Theory]
    [InlineData("spec")]
    [InlineData("linked")]
    public async Task Rest_a_basic_username_resolved_from_a_secret_is_masked_in_the_echo(string where)
    {
        RestRig rig;
        if (where == "spec")
            rig = new RestRig(authType: "basic",
                authConfig: """{"username":"${secret:secret:noca-canary:value}","password":"noca-literal-pass-1"}""");
        else
        {
            rig = new RestRig(linkedAuthMethod: Credential.AuthMethodPassword, linkedMaterial: "noca-linked-pass");
            rig.Db.Integrations.Single().AuthConfig = """{"method":"basic","username":"${secret:secret:noca-canary:value}"}""";
            rig.Db.SaveChanges();
        }
        using var _ = rig;
        rig.Http.Reply = WhoAmI;

        var result = await rig.Executor().ExecuteAsync("noca_get", JsonOf("{}"), JsonOf("{}"), default, default);

        Assert.True(result.Success, result.Error);
        var password = where == "spec" ? "noca-literal-pass-1" : "noca-linked-pass";
        Assert.Equal("Basic " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{Canary}:{password}")),
            rig.Http.LastAuthorization);
        Assert.Equal(SecretRedactor.Mask, result.Body.GetProperty("whoami").GetString());
        Assert.Equal($"signed in as {SecretRedactor.Mask}", result.Body.GetProperty("greeting").GetString());
        AssertNoCanary(result.Body.GetRawText(), "the response body");
        AssertNoCanary(JsonSerializer.Serialize(result.Headers), "the response headers");
        AssertNoCanary(rig.Logs.All(), "log lines");
    }

    [Fact]
    public async Task Rest_a_literal_basic_username_is_not_masked()
    {
        using var rig = new RestRig(authType: "basic",
            authConfig: """{"username":"noca-literal-user","password":"${secret:secret:noca-canary:value}"}""");
        rig.Http.Reply = WhoAmI;

        var result = await rig.Executor().ExecuteAsync("noca_get", JsonOf("{}"), JsonOf("{}"), default, default);

        Assert.True(result.Success, result.Error);
        Assert.Equal("noca-literal-user", result.Body.GetProperty("whoami").GetString());
    }

    // The substitution reports exactly the values its markers resolved to: not the literal text around them, not a
    // marker left unresolved; each marker resolved (and decrypted) once.
    [Fact]
    public async Task Secret_substitution_records_each_resolved_value_from_the_same_resolution()
    {
        using var rig = new RestRig();
        var resolved = new List<string>();

        var text = await SecretResolver.SubstituteRecordingAsync(rig.Secrets,
            "https://203.0.113.20/${secret:secret:noca-canary:value}/x?k=${secret:secret:noca-absent:value}&lit=plain",
            allowSessionRefs: false, resolved, default);

        Assert.Equal($"https://203.0.113.20/{Canary}/x?k=${{secret:secret:noca-absent:value}}&lit=plain", text);
        Assert.Equal(new[] { Canary }, resolved);
        Assert.Equal(1, rig.Protector.Decrypts);
        Assert.Equal(2, rig.Trace.Events.Count(e => e.Contains(" secret.access ", StringComparison.Ordinal)));

        var rotating = new RotatingResolver("v");
        var rotated = new List<string>();
        Assert.Equal("a v-r1 b v-r2 c", await SecretResolver.SubstituteRecordingAsync(rotating,
            "a ${secret:secret:x:value} b ${secret:secret:y:value} c", allowSessionRefs: false, rotated, default));
        Assert.Equal(new[] { "v-r1", "v-r2" }, rotated);
        Assert.Equal(2, rotating.Resolutions);
        Assert.Equal("no markers", await SecretResolver.SubstituteRecordingAsync(rotating, "no markers", false, rotated, default));
        Assert.Equal(2, rotating.Resolutions);
    }

    // The material is recorded where it is applied, whatever the header is called; the name heuristic remains only
    // for an integration's static (literal) headers.
    [Fact]
    public void Rest_applied_material_is_collected_independently_of_header_names()
    {
        using var msg = new HttpRequestMessage(HttpMethod.Get, "https://203.0.113.20/echo");
        msg.Headers.TryAddWithoutValidation("X-Tenant-Ident", Canary);
        msg.Headers.TryAddWithoutValidation("Accept", "application/json");
        Assert.Empty(RestOperationExecutor.AppliedSecretMaterial(msg));

        Services.Integration.AppliedAuthMaterial.Record(msg, Canary);
        Services.Integration.AppliedAuthMaterial.RecordUrlValue(msg, UrlCanary);

        var material = RestOperationExecutor.AppliedSecretMaterial(msg);
        Assert.Contains(Canary, material);
        Assert.Contains(UrlCanary, material);
        Assert.Contains(Uri.EscapeDataString(UrlCanary), material);
        Assert.Contains(System.Net.WebUtility.UrlEncode(UrlCanary), material);
        Assert.DoesNotContain("application/json", material);
    }

    [Fact]
    public async Task Rest_a_linked_legacy_integration_is_screened_before_its_credential_is_read()
    {
        using var rig = new RestRig(linkedAuthMethod: Credential.AuthMethodToken);

        var result = await rig.Executor().ExecuteAsync("noca_post", JsonOf("""{"id":"1"}"""), JsonOf("{}"),
            JsonOf("""{"note":"${secret:secret:noca-canary:value}"}"""), default);

        Assert.Equal(ToolCallRefusal.ScreenRefused, result.ErrorCode);
        Assert.Equal(0, rig.Http.Calls);
        Assert.Equal(0, rig.Protector.Decrypts);
    }

    [Fact]
    public async Task Rest_a_workflow_rest_call_step_on_a_linked_integration_runs_and_never_returns_the_canary()
    {
        using var rig = new RestRig(linkedAuthMethod: Credential.AuthMethodToken);
        var handler = new RestCallSnippetHandler(rig.Executor(), new RedirectRefusalMappingTests.AllowAllGuard(), rig.Secrets, rig.Http);

        var step = await handler.ExecuteAsync(Step("rest_call", """{"operation_id":"noca_get"}"""), default);

        Assert.True(step.Success, step.Error);
        Assert.Equal(1, rig.Http.Calls);
        Assert.Equal($"Bearer {Canary}", rig.Http.LastAuthorization);
        Assert.Contains(SecretRedactor.Mask, step.Output.GetRawText());
        AssertNoCanary(step.Output.GetRawText(), "the step output");
        AssertNoCanary(step.Logs, "the step logs");
    }

    // ═══ 2b. redaction keeps the result contract: property names are never rewritten (M2) ═══

    [Fact]
    public void Redacting_values_never_renames_a_property()
    {
        var json = JsonOf("""{"error":"login error for error","error_kind":"auth","results":[{"output":"x error y","error":null}],"n":1234}""");

        var redacted = SecretRedactor.RedactValues(json, ["error", "1234"]);

        Assert.Equal(
            """{"error":"login [redacted] for [redacted]","error_kind":"auth","results":[{"output":"x [redacted] y","error":null}],"n":1234}""",
            redacted.GetRawText());
    }

    // A password equal to (or inside) a fixed property name: the failure is still a failure the dispatcher recognises
    // by its `error` property, and the material is still masked out of the values.
    [Theory]
    [InlineData("error")]
    [InlineData("error_kind")]
    [InlineData("device")]
    public async Task Device_connect_a_failed_run_keeps_its_result_schema_when_the_password_collides(string password)
    {
        using var rig = new DeviceRig(scopedPassword: password);
        var (tool, runner) = rig.DeviceConnect();
        runner.FailWith = "auth_failed";
        var d = new DispatchRig(tool, readsAreAutonomous: true);

        var output = await d.Dispatcher.DispatchAsync("device_connect",
            JsonOf("""{"device":"edge-1","commands":["show version"]}"""), default);

        Assert.Equal(1, runner.Calls);
        Assert.False(output.Success);
        var result = output.Result;
        Assert.Equal(JsonValueKind.String, result.GetProperty("error").ValueKind);
        Assert.Equal("auth_failed", result.GetProperty("error_kind").GetString());
        Assert.Equal("edge-1", result.GetProperty("device").GetString());
        Assert.Contains(SecretRedactor.Mask, result.GetProperty("error").GetString());
        Assert.DoesNotContain($"with {password} key", result.GetRawText());
    }

    [Theory]
    [InlineData("results")]
    [InlineData("output")]
    [InlineData("command")]
    public async Task Device_connect_a_successful_run_keeps_its_result_schema_when_the_password_collides(string password)
    {
        using var rig = new DeviceRig(scopedPassword: password);
        var (tool, runner) = rig.DeviceConnect();
        var d = new DispatchRig(tool, readsAreAutonomous: true);

        var output = await d.Dispatcher.DispatchAsync("device_connect",
            JsonOf("""{"device":"edge-1","commands":["show version"]}"""), default);

        Assert.True(output.Success, output.ErrorMessage);
        var row = Assert.Single(output.Result.GetProperty("results").EnumerateArray());
        Assert.Equal("show version", row.GetProperty("command").GetString());
        Assert.True(row.GetProperty("ok").GetBoolean());
        Assert.Contains(SecretRedactor.Mask, row.GetProperty("output").GetString());
        Assert.DoesNotContain($"with {password} key", output.Result.GetRawText());
    }

    [Theory]
    [InlineData("error", true)]
    [InlineData("error_kind", true)]
    [InlineData("stdout", false)]
    [InlineData("results", false)]
    public async Task Ssh_step_output_keeps_its_schema_when_the_password_collides(string password, bool fail)
    {
        using var rig = new DeviceRig(scopedPassword: password);
        var (handler, runner) = rig.Ssh();
        if (fail) runner.FailWith = "auth_failed";

        var result = await handler.ExecuteAsync(Step("ssh", """{"device":"edge-1","command":"show version"}"""), default);

        Assert.Equal(1, runner.Calls);
        Assert.Equal(!fail, result.Success);
        var output = result.Output;
        Assert.Equal("edge-1", output.GetProperty("device").GetString());
        if (fail)
        {
            Assert.Equal("auth_failed", result.ErrorCode);
            Assert.Equal("auth_failed", output.GetProperty("error_kind").GetString());
            Assert.Contains(SecretRedactor.Mask, output.GetProperty("error").GetString());
        }
        else
        {
            Assert.Contains(SecretRedactor.Mask, output.GetProperty("stdout").GetString());
            Assert.Contains(SecretRedactor.Mask, Assert.Single(output.GetProperty("results").EnumerateArray()).GetProperty("output").GetString());
        }
        Assert.DoesNotContain($"with {password} key", output.GetRawText());
        Assert.DoesNotContain($"with {password} key", result.Error);
    }

    // ─── a password that collides with a status VALUE: the backend's own identifiers are kept (S3) ───

    [Fact]
    public void Redacting_values_keeps_the_callers_controlled_top_level_values_only()
    {
        var json = JsonOf("""{"error_kind":"auth_failed","error":"auth_failed: refused","parsed":{"error_kind":"auth_failed"}}""");

        var redacted = SecretRedactor.RedactValues(json, ["auth_failed"], Services.Ssh.SshRunOutcome.ControlledFields);

        // Kept where this backend wrote it; masked where it is text or device data that only shares the name.
        Assert.Equal(
            """{"error_kind":"auth_failed","error":"[redacted]: refused","parsed":{"error_kind":"[redacted]"}}""",
            redacted.GetRawText());
    }

    [Theory]
    [InlineData("auth_failed")]
    [InlineData("failed")]
    [InlineData("error")]
    [InlineData("edge-1")]
    [InlineData("system")]
    public async Task Ssh_step_error_kind_matches_the_error_code_when_the_password_collides_with_a_status_value(string password)
    {
        using var rig = new DeviceRig(scopedPassword: password);
        var (handler, runner) = rig.Ssh();
        runner.FailWith = "auth_failed";

        var result = await handler.ExecuteAsync(Step("ssh", """{"device":"edge-1","command":"show version"}"""), default);

        Assert.False(result.Success);
        var output = result.Output;
        Assert.Equal("auth_failed", result.ErrorCode);
        Assert.Equal(result.ErrorCode, output.GetProperty("error_kind").GetString());
        Assert.Equal("edge-1", output.GetProperty("device").GetString());
        Assert.Equal(InScopeIp, output.GetProperty("host").GetString());
        Assert.Equal("system", output.GetProperty("python_environment").GetString());
        // The runner's text (it echoes the login) is untrusted, and masked.
        Assert.Contains(SecretRedactor.Mask, output.GetProperty("error").GetString());
        Assert.Contains(SecretRedactor.Mask, output.GetProperty("ssh_env_fallback_error").GetString());
        Assert.DoesNotContain($"with {password} key", output.GetRawText());
        Assert.DoesNotContain($"with {password} key", result.Error);
    }

    [Theory]
    [InlineData("auth_failed")]
    [InlineData("failed")]
    [InlineData("edge-1")]
    public async Task Device_connect_error_kind_survives_a_password_that_collides_with_a_status_value(string password)
    {
        using var rig = new DeviceRig(scopedPassword: password);
        var (tool, runner) = rig.DeviceConnect();
        runner.FailWith = "auth_failed";
        var d = new DispatchRig(tool, readsAreAutonomous: true);

        var output = await d.Dispatcher.DispatchAsync("device_connect",
            JsonOf("""{"device":"edge-1","commands":["show version"]}"""), default);

        Assert.False(output.Success);
        Assert.Equal("auth_failed", output.Result.GetProperty("error_kind").GetString());
        Assert.Equal("edge-1", output.Result.GetProperty("device").GetString());
        Assert.Contains(SecretRedactor.Mask, output.Result.GetProperty("error").GetString());
        Assert.DoesNotContain($"with {password} key", output.Result.GetRawText());
    }

    // A success: the controlled identifiers (device_type here) are kept, the device's output is masked.
    [Theory]
    [InlineData("cisco_ios")]
    [InlineData("edge-1")]
    public async Task Ssh_step_success_keeps_its_identifiers_and_masks_the_device_output(string password)
    {
        using var rig = new DeviceRig(scopedPassword: password);
        var (handler, _) = rig.Ssh();

        var result = await handler.ExecuteAsync(Step("ssh", """{"device":"edge-1","command":"show version"}"""), default);

        Assert.True(result.Success, result.Error);
        Assert.Null(result.ErrorCode);
        Assert.Equal("cisco_ios", result.Output.GetProperty("device_type").GetString());
        Assert.Equal("edge-1", result.Output.GetProperty("device").GetString());
        Assert.Contains(SecretRedactor.Mask, result.Output.GetProperty("stdout").GetString());
        Assert.DoesNotContain($"with {password} key", result.Output.GetRawText());
    }

    // ═══ 3b. the host-key scanner speaks with the device's SSH stack, and never outlives its caller (M3, M4) ═══

    private static Microsoft.Extensions.Configuration.IConfiguration PythonConfig(string executable) =>
        new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Python:Executable"] = executable }).Build();

    // A python3 stand-in: logs that it ran (with the host and port it was handed), then prints a key or fails.
    private static string Interpreter(StubDir stubs, string tag, SshHostKey? key, string? stderr = null) => $"""
        echo "{tag} $1 $4 $5" >> "{stubs.PathOf("calls")}"
        {(key is null ? "" : $"echo '{key.KeyType} {key.KeyBase64}'")}
        {(stderr is null ? "" : $"echo '{stderr}' >&2; exit 1")}
        """;

    private const string IncompatiblePeer =
        "paramiko.ssh_exception.IncompatiblePeer: Incompatible ssh peer (no acceptable host key)";

    [NocaLinuxFact]
    public async Task Scanner_runs_the_configured_python_executable()
    {
        using var stubs = new StubDir();
        var key = NewHostKey();
        var exe = stubs.Script("python-configured", Interpreter(stubs, "configured", key));

        var keys = await new ParamikoHostKeyScanner(PythonConfig(exe)).ScanAsync(InScopeIp, 22, null, default);

        Assert.Equal(key.KeyBase64, Assert.Single(keys).KeyBase64);
        Assert.Equal([$"configured -I {InScopeIp} 22"], stubs.Lines("calls"));
    }

    [NocaLinuxFact]
    public async Task Scanner_runs_the_devices_python_environment_and_refuses_an_unavailable_one()
    {
        using var stubs = new StubDir();
        var key = NewHostKey();
        var environments = new FakeEnvironments();
        var legacy = environments.Add("ssh-legacy", stubs.Dir("legacy"));
        stubs.Script(Path.Combine("legacy", "python3"), Interpreter(stubs, "legacy", key));
        var scanner = new ParamikoHostKeyScanner(PythonConfig(stubs.Script("python-system", Interpreter(stubs, "system", NewHostKey()))),
            environments: environments);

        var keys = await scanner.ScanAsync(InScopeIp, 22, legacy.Id, default);
        var unavailable = await scanner.ScanAsync(InScopeIp, 22, Guid.NewGuid(), default);

        Assert.Equal(key.KeyBase64, Assert.Single(keys).KeyBase64);
        // Never quietly swapped for the system interpreter.
        Assert.Empty(unavailable);
        Assert.Equal([$"legacy -I {InScopeIp} 22"], stubs.Lines("calls"));
    }

    [NocaLinuxFact]
    public async Task Scanner_retries_under_the_ssh_fallback_environment_on_an_incompatible_host_key_only()
    {
        using var stubs = new StubDir();
        var key = NewHostKey();
        var environments = new FakeEnvironments();
        environments.Fallback = environments.Add("ssh-fallback", stubs.Dir("fallback"));
        stubs.Script(Path.Combine("fallback", "python3"), Interpreter(stubs, "fallback", key));
        var incompatible = new ParamikoHostKeyScanner(
            PythonConfig(stubs.Script("python-system", Interpreter(stubs, "system", null, IncompatiblePeer))), environments: environments);
        var refused = new ParamikoHostKeyScanner(
            PythonConfig(stubs.Script("python-refused", Interpreter(stubs, "refused", null, "connection refused"))), environments: environments);

        var retried = await incompatible.ScanAsync(InScopeIp, 22, null, default);
        var notRetried = await refused.ScanAsync(InScopeIp, 22, null, default);
        // A device already on the fallback environment is not retried with it.
        var onFallback = await incompatible.ScanAsync(InScopeIp, 22, environments.Fallback.Id, default);

        Assert.Equal(key.KeyBase64, Assert.Single(retried).KeyBase64);
        Assert.Empty(notRetried);
        Assert.Equal(key.KeyBase64, Assert.Single(onFallback).KeyBase64);
        Assert.Equal(
            [$"system -I {InScopeIp} 22", $"fallback -I {InScopeIp} 22", $"refused -I {InScopeIp} 22", $"fallback -I {InScopeIp} 22"],
            stubs.Lines("calls"));
    }

    [NocaLinuxFact]
    public async Task Scanner_caller_cancellation_kills_the_child_and_still_cancels()
    {
        using var stubs = new StubDir();
        var exe = stubs.Script("python-hangs", $"""
            echo $$ > "{stubs.PathOf("pid")}"
            exec sleep 60
            """);
        using var caller = new CancellationTokenSource();

        var scan = new ParamikoHostKeyScanner(PythonConfig(exe)).ScanAsync(InScopeIp, 22, null, caller.Token);
        var pid = await stubs.PidAsync("pid");
        caller.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan);
        Assert.True(ProcessGone(pid), $"the scanner's child (pid {pid}) is still running");
    }

    [NocaLinuxFact]
    public async Task Scanner_timeout_kills_the_child_and_reads_no_key()
    {
        using var stubs = new StubDir();
        var exe = stubs.Script("python-hangs", $"""
            echo $$ > "{stubs.PathOf("pid")}"
            exec sleep 60
            """);
        var scanner = new ParamikoHostKeyScanner(PythonConfig(exe)) { Timeout = TimeSpan.FromMilliseconds(500) };

        var keys = await scanner.ScanAsync(InScopeIp, 22, null, default);

        Assert.Empty(keys);
        Assert.True(ProcessGone(await stubs.PidAsync("pid")), "the scanner's child is still running");
    }

    // The fallback environment's own interpreter fails with the incompatible-host-key error on a device already
    // pinned to that environment: it is run exactly once — never retried with itself.
    [NocaLinuxFact]
    public async Task Scanner_a_failing_fallback_interpreter_on_a_device_already_on_it_is_not_retried()
    {
        using var stubs = new StubDir();
        var environments = new FakeEnvironments();
        environments.Fallback = environments.Add("ssh-fallback", stubs.Dir("fallback"));
        stubs.Script(Path.Combine("fallback", "python3"), Interpreter(stubs, "fallback", null, IncompatiblePeer));
        var scanner = new ParamikoHostKeyScanner(
            PythonConfig(stubs.Script("python-system", Interpreter(stubs, "system", NewHostKey()))), environments: environments);

        var keys = await scanner.ScanAsync(InScopeIp, 22, environments.Fallback.Id, default);

        Assert.Empty(keys);
        Assert.Equal([$"fallback -I {InScopeIp} 22"], stubs.Lines("calls"));
    }

    // The interpreter prints its key and exits, leaving a background process holding its stdout and stderr: the scan
    // returns the key without waiting for that process, and does not leave it running.
    [NocaLinuxFact]
    public async Task Scanner_a_descendant_holding_the_output_open_is_stopped_and_the_key_read()
    {
        using var stubs = new StubDir();
        var key = NewHostKey();
        var exe = stubs.Script("python-forks", $"""
            sleep 60 &
            echo $! > "{stubs.PathOf("descendant")}"
            echo '{key.KeyType} {key.KeyBase64}'
            exit 0
            """);
        var started = System.Diagnostics.Stopwatch.StartNew();

        var keys = await new ParamikoHostKeyScanner(PythonConfig(exe)).ScanAsync(InScopeIp, 22, null, default);

        Assert.True(started.Elapsed < TimeSpan.FromSeconds(15), $"took {started.Elapsed}");
        Assert.Equal(key.KeyBase64, Assert.Single(keys).KeyBase64);
        var descendant = await stubs.PidAsync("descendant");
        Assert.True(ProcessGone(descendant), $"the scanner's descendant (pid {descendant}) is still running");
    }

    // Past the scan's deadline with a hung interpreter and a hung descendant: both stopped, no key, bounded.
    [NocaLinuxFact]
    public async Task Scanner_timeout_stops_the_child_and_its_descendant()
    {
        using var stubs = new StubDir();
        var exe = stubs.Script("python-hangs", $"""
            sleep 60 &
            echo $! > "{stubs.PathOf("descendant")}"
            echo $$ > "{stubs.PathOf("pid")}"
            exec sleep 60
            """);
        var scanner = new ParamikoHostKeyScanner(PythonConfig(exe)) { Timeout = TimeSpan.FromMilliseconds(500) };
        var started = System.Diagnostics.Stopwatch.StartNew();

        var keys = await scanner.ScanAsync(InScopeIp, 22, null, default);

        Assert.Empty(keys);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(15), $"took {started.Elapsed}");
        Assert.True(ProcessGone(await stubs.PidAsync("pid")), "the scanner's child is still running");
        Assert.True(ProcessGone(await stubs.PidAsync("descendant")), "the scanner's descendant is still running");
    }

    // ═══ 2. ssh step: payload credentials are scope-checked; setup_commands obey the command policy ═══

    [Theory]
    [InlineData("password", "${secret:credential:noca-cred:password}")]
    [InlineData("private_key", "${secret:credential:noca-cred:private_key}")]
    [InlineData("key_passphrase", "${secret:credential:noca-cred:passphrase}")]
    [InlineData("enable_secret", "${secret:credential:noca-cred:password}")]
    [InlineData("enable", "${secret:credential:noca-cred:password}")]
    public async Task Ssh_an_explicit_username_and_credential_reference_no_longer_skip_the_scope(string key, string reference)
    {
        using var rig = new DeviceRig();
        var (handler, runner) = rig.Ssh();

        var input = new Dictionary<string, object>
        {
            ["device"] = "outside-1", ["command"] = "show version", ["username"] = "local", [key] = reference,
        };
        var result = await handler.ExecuteAsync(Step("ssh", JsonSerializer.Serialize(input)), default);

        Assert.False(result.Success);
        Assert.Equal(CredentialScope.OutOfScopeCode, result.ErrorCode);
        Assert.Equal(0, runner.Calls);
        Assert.Equal(0, rig.Protector.Decrypts);
    }

    [Fact]
    public async Task Ssh_a_username_reference_is_scope_checked_too()
    {
        using var rig = new DeviceRig();
        var (handler, runner) = rig.Ssh();

        var result = await handler.ExecuteAsync(Step("ssh", """
            {"device":"outside-1","command":"show version","username":"${secret:credential:noca-cred:username}"}
            """), default);

        Assert.Equal(CredentialScope.OutOfScopeCode, result.ErrorCode);
        Assert.Equal(0, runner.Calls);
    }

    [Theory]
    [InlineData("${secret:secret:noca-canary:value}")]
    [InlineData("${secret:integration:netbox:token}")]
    [InlineData("${secret:ai_provider:openai:api_key}")]
    [InlineData("${secret:session:current:jwt}")]
    public async Task Ssh_a_reference_to_a_source_with_no_host_scope_is_refused(string reference)
    {
        using var rig = new DeviceRig();
        var (handler, runner) = rig.Ssh();

        var input = new Dictionary<string, object>
        {
            ["device"] = "edge-1", ["command"] = "show version", ["username"] = "local", ["password"] = reference,
        };
        var result = await handler.ExecuteAsync(Step("ssh", JsonSerializer.Serialize(input)), default);

        Assert.Equal(SshSnippetHandler.UnscopedSecretSourceCode, result.ErrorCode);
        Assert.Equal(0, runner.Calls);
        Assert.Equal(0, rig.Protector.Decrypts);
    }

    // Every payload reference is checked before any is resolved: a valid, in-scope credential reference earlier in
    // the payload is not decrypted when a later one is refused — whatever the refusal (unscoped source, plain value,
    // out-of-scope credential, unknown credential).
    [Theory]
    [InlineData("enable_secret", "${secret:secret:noca-canary:value}", SshSnippetHandler.UnscopedSecretSourceCode)]
    [InlineData("key_passphrase", "${secret:integration:noca:token}", SshSnippetHandler.UnscopedSecretSourceCode)]
    [InlineData("enable", "${secret:ai_provider:noca:api_key}", SshSnippetHandler.UnscopedSecretSourceCode)]
    [InlineData("enable_secret", "typed-in-plain", "bad_input")]
    [InlineData("enable_secret", "${secret:credential:noca-unscoped:password}", CredentialScope.OutOfScopeCode)]
    [InlineData("enable_secret", "${secret:credential:no-such-credential:password}", "secret_unresolved")]
    public async Task Ssh_every_payload_reference_is_checked_before_any_is_resolved(string key, string reference, string code)
    {
        using var rig = new DeviceRig();
        var (handler, runner) = rig.Ssh();

        var input = new Dictionary<string, object>
        {
            ["device"] = "edge-1", ["command"] = "show version",
            ["username"] = "${secret:credential:noca-cred:username}",
            ["password"] = "${secret:credential:noca-cred:password}",
            [key] = reference,
        };
        var result = await handler.ExecuteAsync(Step("ssh", JsonSerializer.Serialize(input)), default);

        Assert.Equal(code, result.ErrorCode);
        Assert.Equal(0, runner.Calls);
        Assert.Equal(0, rig.Protector.Decrypts);
    }

    // A non-Admin gets the stored-secret denial before any lookup: the same answer for an existing in-scope, an
    // existing out-of-scope and a missing credential, so it reveals neither existence nor scope.
    [Theory]
    [InlineData("edge-1", "noca-cred")]
    [InlineData("outside-1", "noca-cred")]
    [InlineData("edge-1", "no-such-credential")]
    public async Task Ssh_a_non_admin_payload_reference_is_denied_before_anything_is_looked_up(string device, string credential)
    {
        using var rig = new DeviceRig();
        var (handler, runner) = rig.Ssh(role: "operator");

        var input = new Dictionary<string, object>
        {
            ["device"] = device, ["command"] = "show version", ["username"] = "u",
            ["password"] = $"${{secret:credential:{credential}:password}}",
        };
        var result = await handler.ExecuteAsync(Step("ssh", JsonSerializer.Serialize(input)), default);

        Assert.Equal(SecretResolver.AccessDeniedCode, result.ErrorCode);
        Assert.Equal(SecretAccessPolicy.DeniedMessage, result.Error);
        Assert.Equal(0, runner.Calls);
        Assert.Equal(0, rig.Protector.Decrypts);
    }

    [Fact]
    public async Task Ssh_a_credential_reference_in_scope_is_resolved_and_sent()
    {
        using var rig = new DeviceRig();
        var (handler, runner) = rig.Ssh();

        var result = await handler.ExecuteAsync(Step("ssh", """
            {"device":"edge-1","command":"show version","username":"local",
             "password":"${secret:credential:noca-cred:password}"}
            """), default);

        Assert.True(result.Success, result.Error);
        Assert.Equal("local", runner.Last!.Username);
        Assert.Equal(Canary, runner.Last!.Password);
        Assert.Equal(InScopeIp, runner.Last!.Host);
    }

    [Theory]
    [InlineData("reload")]
    [InlineData("write erase")]
    [InlineData("erase startup-config")]
    [InlineData("format flash:")]
    public async Task Ssh_a_destructive_setup_command_is_blocked_like_a_command(string setup)
    {
        using var rig = new DeviceRig();
        var (handler, runner) = rig.Ssh();

        var input = new Dictionary<string, object>
        {
            ["device"] = "edge-1", ["command"] = "show version", ["setup_commands"] = new[] { "terminal length 0", setup },
        };
        var result = await handler.ExecuteAsync(Step("ssh", JsonSerializer.Serialize(input)), default);

        Assert.False(result.Success);
        Assert.Equal("policy_blocked", result.ErrorCode);
        Assert.Contains(setup, result.Error);
        Assert.Equal(0, runner.Calls);
        Assert.Equal(0, rig.Protector.Decrypts);
    }

    [Fact]
    public async Task Ssh_ordinary_setup_commands_still_reach_the_runner()
    {
        using var rig = new DeviceRig();
        var (handler, runner) = rig.Ssh();

        var result = await handler.ExecuteAsync(Step("ssh",
            """{"device":"edge-1","command":"show version","setup_commands":["terminal length 0"]}"""), default);

        Assert.True(result.Success, result.Error);
        Assert.Equal(new[] { "terminal length 0" }, runner.Last!.SetupCommands!);
    }

    // ═══ 3. ansible_playbook: no inherited env, host keys verified, no literal hosts ═══

    [Fact]
    public async Task Ansible_a_literal_host_outside_inventory_is_refused()
    {
        using var rig = new DeviceRig();
        var (targets, failure) = await rig.Ansible().ResolveTargetsAsync(JsonOf("""{"host":"192.0.2.99"}"""), "draft", default);

        Assert.Equal("not_found", failure!.ErrorCode);
        Assert.Empty(targets);
        Assert.Equal(0, rig.Protector.Decrypts);
    }

    [Fact]
    public async Task Ansible_host_names_an_inventory_device_by_ip_and_gets_its_checks()
    {
        using var rig = new DeviceRig();
        var (targets, failure) = await rig.Ansible().ResolveTargetsAsync(JsonOf($$"""{"host":"{{InScopeIp}}"}"""), "draft", default);

        Assert.Null(failure);
        var t = Assert.Single(targets);
        Assert.Equal("edge-1", t.Device);
        Assert.Equal(DeviceRig.Pin, t.HostKeyFingerprint);

        // The same checks as a named device: an address whose device's credential is out of scope is refused.
        var (_, outside) = await rig.Ansible().ResolveTargetsAsync(JsonOf($$"""{"host":"{{OutOfScopeIp}}"}"""), "draft", default);
        Assert.Equal(CredentialScope.OutOfScopeCode, outside!.ErrorCode);
    }

    [Theory]
    [InlineData("ansible_host")]
    [InlineData("ansible_ssh_host")]
    [InlineData("ansible_ssh_common_args")]
    [InlineData("ansible_host_key_checking")]
    [InlineData("ANSIBLE_PASSWORD")]
    public async Task Ansible_payload_connection_variables_are_refused(string key)
    {
        using var rig = new DeviceRig();
        var input = new Dictionary<string, object> { ["hosts"] = new[] { "edge-1" }, [key] = "192.0.2.66" };

        var (_, failure) = await rig.Ansible().ResolveTargetsAsync(JsonOf(JsonSerializer.Serialize(input)), "draft", default);

        Assert.Equal("bad_input", failure!.ErrorCode);
        Assert.Contains(key, failure.Error);
        Assert.Equal(0, rig.Protector.Decrypts);
    }

    [Fact]
    public async Task Ansible_an_unpinned_or_mismatched_host_key_fails_closed_and_a_matching_one_is_written()
    {
        var presented = NewHostKey();
        var other = NewHostKey();
        var target = new AnsiblePlaybookSnippetHandler.Target(InScopeIp, "u", "p", presented.Fingerprint, "edge-1");
        using var rig = new DeviceRig();

        var (_, unpinned) = await rig.Ansible(new FixedScanner([presented]))
            .VerifiedKnownHostsAsync([target with { HostKeyFingerprint = null }], default);
        Assert.Equal(AnsiblePlaybookSnippetHandler.HostKeyUnverifiedCode, unpinned!.ErrorCode);

        var (_, mismatch) = await rig.Ansible(new FixedScanner([other])).VerifiedKnownHostsAsync([target], default);
        Assert.Equal(AnsiblePlaybookSnippetHandler.HostKeyUnverifiedCode, mismatch!.ErrorCode);

        var (_, unreachable) = await rig.Ansible(new FixedScanner([], new IOException("no route")))
            .VerifiedKnownHostsAsync([target], default);
        Assert.Equal(AnsiblePlaybookSnippetHandler.HostKeyUnverifiedCode, unreachable!.ErrorCode);

        var (knownHosts, ok) = await rig.Ansible(new FixedScanner([other, presented])).VerifiedKnownHostsAsync([target], default);
        Assert.Null(ok);
        Assert.Equal($"{InScopeIp} ssh-ed25519 {presented.KeyBase64}\n", knownHosts);
    }

    [Fact]
    public void Ansible_pins_compare_like_the_ssh_runner()
    {
        var key = NewHostKey();
        var fp = key.Fingerprint!;
        Assert.True(SshHostKeyPins.Matches(fp, fp));
        Assert.True(SshHostKeyPins.Matches(fp[7..] + "=", fp));
        Assert.True(SshHostKeyPins.Matches("sha256:" + fp[7..], fp));
        Assert.False(SshHostKeyPins.Matches(NewHostKey().Fingerprint, fp));
        Assert.False(SshHostKeyPins.Matches(null, fp));
        Assert.False(SshHostKeyPins.Matches("", ""));
        Assert.Equal(2, ParamikoHostKeyScanner.Parse($"ssh-ed25519 {key.KeyBase64}\nnoise\nssh-rsa {NewHostKey().KeyBase64}\n").Count);
    }

    [Fact]
    public async Task Ansible_child_environment_is_an_allowlist_with_host_key_checking_on()
    {
        var host = new System.Collections.Hashtable
        {
            ["PATH"] = "/usr/bin:/bin",
            ["LANG"] = "C.UTF-8",
            ["HOME"] = "/root",
            ["ConnectionStrings__Default"] = "Host=192.0.2.5;Password=x",
            ["ASPNETCORE_URLS"] = "http://+:8080",
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["NASHIRA_DATA_PROTECTION_KEYS"] = "/keys",
            ["DataProtection__KeyPath"] = "/keys",
            ["Jwt__Key"] = "jwt",
            ["ANSIBLE_HOST_KEY_CHECKING"] = "False",
            ["ANSIBLE_SSH_ARGS"] = "-o StrictHostKeyChecking=no",
        };
        var root = Path.Combine(Path.GetTempPath(), $"noca-env-{Guid.NewGuid():N}");
        try
        {
            var layout = await AnsiblePlaybookSnippetHandler.PrepareRunDirectoryAsync(root, "", default);
            var env = AnsiblePlaybookSnippetHandler.ChildEnvironment(host, layout, null, null);

            Assert.Equal("/usr/bin:/bin", env["PATH"]);
            Assert.Equal(layout.Home, env["HOME"]);
            Assert.StartsWith(root, env["TMPDIR"]);
            Assert.StartsWith(root, env["ANSIBLE_LOCAL_TEMP"]);
            Assert.Equal("~/.ansible/tmp", env["ANSIBLE_REMOTE_TEMP"]);
            Assert.Equal("True", env["ANSIBLE_HOST_KEY_CHECKING"]);
            Assert.Contains("StrictHostKeyChecking=yes", env["ANSIBLE_SSH_COMMON_ARGS"]);
            Assert.Contains(layout.KnownHostsFile, env["ANSIBLE_SSH_COMMON_ARGS"]);
            Assert.Equal(layout.ConfigFile, env["ANSIBLE_CONFIG"]);
            Assert.Contains("host_key_checking = True", await File.ReadAllTextAsync(layout.ConfigFile));
            // The host's ANSIBLE_SSH_ARGS is not inherited: the run sets its own, with OpenSSH multiplexing off (SF3).
            Assert.Equal(AnsiblePlaybookSnippetHandler.SshArgs, env["ANSIBLE_SSH_ARGS"]);
            Assert.Contains("ControlMaster=no", env["ANSIBLE_SSH_ARGS"]);
            Assert.Contains("ControlPersist=no", env["ANSIBLE_SSH_ARGS"]);
            Assert.False(env.ContainsKey("ANSIBLE_SSH_PASS"));
            Assert.DoesNotContain(env.Keys, k => k.StartsWith("ASPNETCORE_", StringComparison.Ordinal)
                || k.StartsWith("ConnectionStrings", StringComparison.Ordinal)
                || k.StartsWith("NASHIRA_", StringComparison.Ordinal)
                || k.StartsWith("DataProtection", StringComparison.Ordinal)
                || k.StartsWith("Jwt", StringComparison.Ordinal));
            Assert.DoesNotContain(env.Values, v => v.Contains("StrictHostKeyChecking=no", StringComparison.OrdinalIgnoreCase));
            Assert.Equal("False", env["ANSIBLE_PARAMIKO_HOST_KEY_AUTO_ADD"]);
            Assert.Subset(new HashSet<string>(AnsiblePlaybookSnippetHandler.InheritedVariables
                    .Concat(["HOME", "TMPDIR", "ANSIBLE_CONFIG", "ANSIBLE_LOCAL_TEMP", "ANSIBLE_REMOTE_TEMP",
                        "ANSIBLE_HOST_KEY_CHECKING", "ANSIBLE_PARAMIKO_HOST_KEY_AUTO_ADD", "ANSIBLE_PARAMIKO_RECORD_HOST_KEYS",
                        "ANSIBLE_SSH_COMMON_ARGS", "ANSIBLE_SSH_ARGS", "ANSIBLE_STDOUT_CALLBACK", "VIRTUAL_ENV"])),
                env.Keys.ToHashSet());

            var withVenv = AnsiblePlaybookSnippetHandler.ChildEnvironment(host, layout, "/opt/venv/bin", "/opt/venv");
            Assert.StartsWith("/opt/venv/bin" + Path.PathSeparator, withVenv["PATH"]);
            Assert.Equal("/opt/venv", withVenv["VIRTUAL_ENV"]);
            // No password travels in the environment: Ansible's connection plugins read none from it.
            Assert.DoesNotContain(withVenv.Keys, k => k.Contains("PASS", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Ansible_start_info_replaces_the_inherited_environment()
    {
        var psi = AnsiblePlaybookSnippetHandler.StartInfo("ansible-playbook", ["-i", "inv"], Path.GetTempPath(),
            new Dictionary<string, string> { ["PATH"] = "/usr/bin", ["HOME"] = "/tmp/h" });

        Assert.Equal(new[] { "HOME", "PATH" }, psi.Environment.Keys.Order(StringComparer.Ordinal).ToArray());
        Assert.False(psi.UseShellExecute);
    }

    [NocaLinuxFact]
    public async Task Ansible_on_linux_an_unpinned_target_stops_the_step_before_anything_starts()
    {
        using var rig = new DeviceRig(edgePin: null);
        var scanner = new FixedScanner([NewHostKey()]);

        var step = await rig.Ansible(scanner).ExecuteAsync(Step("ansible_playbook", """{"hosts":["edge-1"]}""", code: "---"), default);

        Assert.Equal(AnsiblePlaybookSnippetHandler.HostKeyUnverifiedCode, step.ErrorCode);
        Assert.Equal(0, scanner.Scans);
    }

    // A verified target runs the play: a deterministic ansible-playbook (a tiny sh script standing in for the
    // environment's own) completes with a structured recap, and the step reports exactly that run.
    [NocaLinuxFact]
    public async Task Ansible_on_linux_a_verified_target_runs_the_play_and_cleans_up()
    {
        var key = NewHostKey();
        using var rig = new DeviceRig(edgePin: key.Fingerprint);
        using var play = new AnsibleStub();
        var scanner = new FixedScanner([key]);
        play.Playbook($"""
            echo run >> "{play.Stubs.PathOf("invocations")}"
            echo "cwd=$(pwd)"
            echo "mode=$(stat -c %a .)"
            echo "home_mode=$(stat -c %a "$HOME")"
            echo "checking=$ANSIBLE_HOST_KEY_CHECKING"
            echo "known_hosts=$(cat "$HOME/.ssh/known_hosts")"
            echo "pass={AnsibleStub.InventoryPassword}"
            echo ""
            echo "PLAY RECAP *********************************************************************"
            echo "{InScopeIp}              : ok=2    changed=1    unreachable=0    failed=0    skipped=0"
            exit 0
            """);

        var step = await play.Handler(rig, scanner).ExecuteAsync(play.Step("""{"hosts":["edge-1"]}"""), default);

        Assert.True(step.Success, step.Error);
        Assert.Null(step.ErrorCode);
        Assert.Equal(StepChange.Changed, step.Change);
        var output = step.Output;
        Assert.True(output.GetProperty("ok").GetBoolean());
        Assert.True(output.GetProperty("changed").GetBoolean());
        Assert.Equal(0, output.GetProperty("exit_code").GetInt32());
        Assert.Equal(InScopeIp, output.GetProperty("host").GetString());
        Assert.StartsWith(InScopeIp, output.GetProperty("recap").GetProperty("raw").GetString());
        Assert.Equal(1, output.GetProperty("stats").GetProperty(InScopeIp).GetProperty("Changed").GetInt32());
        var stdout = output.GetProperty("stdout").GetString()!;
        // The run's own directory, owner-only; host key checking on, against the verified key only.
        Assert.Contains("mode=700", stdout);
        Assert.Contains("home_mode=700", stdout);
        Assert.Contains("checking=True", stdout);
        Assert.Contains($"known_hosts={InScopeIp} ssh-ed25519 {key.KeyBase64}", stdout);
        // The password reached the play through its inventory, and is masked out of what the step reports.
        Assert.Contains("pass=[redacted]", stdout);
        AssertNoCanary(output.GetRawText(), "the step output");
        AssertNoCanary(step.Logs, "the step logs");
        Assert.Equal(1, scanner.Scans);
        Assert.Single(play.Stubs.Lines("invocations"));
        // The run's temp dir is gone once the step returns.
        var cwd = stdout.Split('\n').Single(l => l.StartsWith("cwd=", StringComparison.Ordinal))["cwd=".Length..];
        Assert.StartsWith(play.TempRoot, cwd);
        Assert.False(Directory.Exists(cwd));
        Assert.Empty(Directory.EnumerateFileSystemEntries(play.TempRoot));
        Assert.DoesNotContain("workflow.ansible.temp_cleanup_failed", rig.Logs.All());
        Assert.DoesNotContain("workflow.ansible.child_still_running", rig.Logs.All());
    }

    [NocaLinuxFact]
    public async Task Ansible_on_linux_a_failed_play_is_reported_as_failed_and_cleaned_up()
    {
        var key = NewHostKey();
        using var rig = new DeviceRig(edgePin: key.Fingerprint);
        using var play = new AnsibleStub();
        play.Playbook($"""
            echo "PLAY RECAP ***"
            echo "{InScopeIp}              : ok=0    changed=0    unreachable=1    failed=0"
            echo "fatal: could not log in with {AnsibleStub.InventoryPassword}" >&2
            exit 4
            """);

        var step = await play.Handler(rig, new FixedScanner([key])).ExecuteAsync(play.Step("""{"hosts":["edge-1"]}"""), default);

        Assert.False(step.Success);
        Assert.Equal("playbook_failed", step.ErrorCode);
        Assert.Equal(4, step.Output.GetProperty("exit_code").GetInt32());
        Assert.Contains("[redacted]", step.Error);
        AssertNoCanary(step.Error, "the step error");
        AssertNoCanary(step.Logs, "the step logs");
        Assert.Empty(Directory.EnumerateFileSystemEntries(play.TempRoot));
    }

    // ─── the device password reaches the play the way Ansible reads it ───

    // Ansible's ssh and paramiko connection plugins read the login password from inventory variables only
    // (`ansible_password`, `ansible_ssh_pass`, …; checked against ansible-core 2.16 — neither has an environment
    // binding, so the ANSIBLE_SSH_PASS a shared password used to travel in was ignored and no password was tried).
    // Two targets sharing one credential — the case that used to go to that variable — each get it as their own host
    // variable, in an inventory that is owner-only (0600) inside the owner-only run dir, never on the command line or
    // in the environment, and removed with the run.
    [NocaLinuxFact]
    public async Task Ansible_on_linux_a_shared_password_reaches_the_play_as_each_host_s_inventory_variable()
    {
        var key = NewHostKey();
        using var rig = new DeviceRig(edgePin: key.Fingerprint);
        rig.AddDevice("edge-2", "198.51.100.11", key.Fingerprint);
        using var play = new AnsibleStub();
        play.Playbook($"""
            printf '%s\n' "$@" > "{play.Stubs.PathOf("argv")}"
            env > "{play.Stubs.PathOf("environment")}"
            stat -c %a "$2" > "{play.Stubs.PathOf("inventory-mode")}"
            echo "$2" > "{play.Stubs.PathOf("inventory-path")}"
            grep -c 'ansible_password: !unsafe "{Canary}"' "$2" > "{play.Stubs.PathOf("inventory-passwords")}"
            grep -c 'ansible_user: !unsafe "noca-user"' "$2" > "{play.Stubs.PathOf("inventory-users")}"
            echo "PLAY RECAP ***"
            echo "{InScopeIp}              : ok=1    changed=0    unreachable=0    failed=0"
            echo "198.51.100.11              : ok=1    changed=0    unreachable=0    failed=0"
            """);

        var step = await play.Handler(rig, new FixedScanner([key])).ExecuteAsync(
            play.Step("""{"hosts":["edge-1","edge-2"]}"""), default);

        Assert.True(step.Success, step.Error);
        Assert.Equal("600", Assert.Single(play.Stubs.Lines("inventory-mode")));
        Assert.Equal("2", Assert.Single(play.Stubs.Lines("inventory-passwords")));
        Assert.Equal("2", Assert.Single(play.Stubs.Lines("inventory-users")));
        var argv = play.Stubs.Lines("argv");
        Assert.Equal("-i", argv[0]);
        AssertNoCanary(string.Join("\n", argv), "the play's command line");
        AssertNoCanary(File.ReadAllText(play.Stubs.PathOf("environment")), "the play's environment");
        Assert.DoesNotContain(play.Stubs.Lines("environment"), l => l.StartsWith("ANSIBLE_SSH_PASS=", StringComparison.Ordinal));
        Assert.False(File.Exists(Assert.Single(play.Stubs.Lines("inventory-path"))));
        Assert.Empty(Directory.EnumerateFileSystemEntries(play.TempRoot));
    }

    // A device with no credential beside one with a password: the inventory carries a password for that one host
    // only, and every value is a quoted, never-templated YAML string so it cannot add variables of its own. (The
    // values' round trip through a YAML parser and through Ansible itself: NocaPhase0AnsibleInventoryTests.)
    [Fact]
    public void Ansible_inventory_quotes_values_and_gives_a_host_without_a_credential_no_password()
    {
        var inventory = AnsiblePlaybookSnippetHandler.Inventory(
        [
            new AnsiblePlaybookSnippetHandler.Target(InScopeIp, "ops ansible_host=203.0.113.9", "p'w \"d\\"),
            new AnsiblePlaybookSnippetHandler.Target("198.51.100.11", null, null),
        ]);

        Assert.Equal(
            "targets:\n  hosts:\n"
            + $"    \"{InScopeIp}\":\n"
            + "      ansible_user: !unsafe \"ops ansible_host=203.0.113.9\"\n"
            + "      ansible_password: !unsafe \"p'w \\\"d\\\\\"\n"
            + "    \"198.51.100.11\": {}\n",
            inventory);
    }

    // ─── the recap's counts are read before the password is masked ───

    // A password that is also a recap key: masking the output first turned `changed=2` into `[redacted]=2`, and a
    // play that changed the device was reported unchanged. The counts come from the play's own output; everything
    // the step returns (the recap line included) is still masked. (A password shorter than 4 characters, such as
    // `ok`, is not masked at all; it must not disturb the counts either.)
    [NocaLinuxTheory]
    [InlineData("changed")]
    [InlineData("failed")]
    [InlineData("ok")]
    [InlineData("unreachable")]
    public async Task Ansible_on_linux_a_password_that_is_a_recap_key_does_not_hide_the_counts(string password)
    {
        var key = NewHostKey();
        using var rig = new DeviceRig(edgePin: key.Fingerprint, scopedPassword: password);
        using var play = new AnsibleStub();
        play.Playbook($"""
            echo "TASK [login] as {AnsibleStub.InventoryPassword}"
            echo "PLAY RECAP ***"
            echo "{InScopeIp}              : ok=3    changed=2    unreachable=0    failed=1"
            """);

        var step = await play.Handler(rig, new FixedScanner([key])).ExecuteAsync(play.Step("""{"hosts":["edge-1"]}"""), default);

        Assert.True(step.Success, step.Error);
        Assert.Equal(StepChange.Changed, step.Change);
        Assert.True(step.Output.GetProperty("changed").GetBoolean());
        var stats = step.Output.GetProperty("stats").GetProperty(InScopeIp);
        Assert.Equal((3, 2, 0, 1), (stats.GetProperty("Ok").GetInt32(), stats.GetProperty("Changed").GetInt32(),
            stats.GetProperty("Unreachable").GetInt32(), stats.GetProperty("Failed").GetInt32()));
        if (password.Length >= 4)
        {
            // Still masked wherever it is text: the output, the recap line, the logs.
            Assert.Contains("TASK [login] as [redacted]", step.Output.GetProperty("stdout").GetString());
            Assert.Contains($"{AnsiblePlaybookSnippetHandler.Redacted}=", step.Output.GetProperty("recap").GetProperty("raw").GetString());
            Assert.DoesNotContain(password + "=", step.Output.GetProperty("recap").GetProperty("raw").GetString());
            Assert.DoesNotContain(password + "=", stats.GetProperty("Raw").GetString());
            Assert.DoesNotContain($"as {password}", step.Logs);
        }
    }

    // ─── a deadline or cancellation during the output cleanup is not a success (M1) ───

    // The play exits, a descendant keeps its output open past a short grace, and while that descendant is being
    // stopped the caller cancels: the readers then end, but the cancellation still reaches the caller as one.
    [NocaLinuxFact]
    public async Task Ansible_on_linux_caller_cancellation_during_the_output_cleanup_still_cancels()
    {
        var key = NewHostKey();
        using var rig = new DeviceRig(edgePin: key.Fingerprint);
        using var play = new AnsibleStub();
        play.Playbook($"""
            sleep 60 &
            echo $! > "{play.Stubs.PathOf("descendant")}"
            echo "PLAY RECAP ***"
            echo "{InScopeIp}              : ok=1    changed=1    unreachable=0    failed=0"
            exit 0
            """);
        using var caller = new CancellationTokenSource();
        var killer = new HookedKiller { OnPipeHolders = caller.Cancel };

        var run = play.Handler(rig, new FixedScanner([key]), outputGrace: TimeSpan.FromMilliseconds(100), killer: killer)
            .ExecuteAsync(play.Step("""{"hosts":["edge-1"]}"""), caller.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal(1, killer.PipeHolderKills);
        var descendant = await play.Stubs.PidAsync("descendant");
        Assert.True(ProcessGone(descendant), $"the play's descendant (pid {descendant}) is still running");
        Assert.Empty(Directory.EnumerateFileSystemEntries(play.TempRoot));
    }

    // Same, but the step's own deadline passes while the descendant is being stopped: a timeout, not the play's
    // success.
    [NocaLinuxFact]
    public async Task Ansible_on_linux_a_deadline_passing_during_the_output_cleanup_is_a_timeout()
    {
        var key = NewHostKey();
        using var rig = new DeviceRig(edgePin: key.Fingerprint);
        using var play = new AnsibleStub();
        play.Playbook($"""
            sleep 60 &
            echo $! > "{play.Stubs.PathOf("descendant")}"
            echo "PLAY RECAP ***"
            echo "{InScopeIp}              : ok=1    changed=1    unreachable=0    failed=0"
            exit 0
            """);
        var started = System.Diagnostics.Stopwatch.StartNew();
        // The cleanup outlasts the step's three-second deadline (which started before the play did).
        var killer = new HookedKiller { OnPipeHolders = () => Thread.Sleep(TimeSpan.FromSeconds(3.5)) };

        var step = await play.Handler(rig, new FixedScanner([key]), minimumTimeoutSeconds: 1,
                outputGrace: TimeSpan.FromMilliseconds(100), killer: killer)
            .ExecuteAsync(play.Step("""{"hosts":["edge-1"]}""", timeoutSeconds: 3), default);

        Assert.Equal("timeout", step.ErrorCode);
        Assert.False(step.Success);
        Assert.True(started.Elapsed >= TimeSpan.FromSeconds(3), $"took {started.Elapsed}");
        Assert.Equal(1, killer.PipeHolderKills);
        var descendant = await play.Stubs.PidAsync("descendant");
        Assert.True(ProcessGone(descendant), $"the play's descendant (pid {descendant}) is still running");
        Assert.Empty(Directory.EnumerateFileSystemEntries(play.TempRoot));
    }

    // ─── a tree kill that did not take keeps the temp dir (M2) ───

    // Past the deadline, the tree kill reaches the play but not a descendant that holds none of its output: the play
    // exits and its output ends, yet something it started still runs — its temp dir is kept, not removed under it.
    [NocaLinuxFact]
    public async Task Ansible_on_linux_a_partial_tree_kill_keeps_the_temp_dir()
    {
        var key = NewHostKey();
        using var rig = new DeviceRig(edgePin: key.Fingerprint);
        using var play = new AnsibleStub();
        play.Playbook($"""
            sleep 60 </dev/null >/dev/null 2>&1 &
            echo $! > "{play.Stubs.PathOf("descendant")}"
            echo $$ > "{play.Stubs.PathOf("pid")}"
            exec sleep 60
            """);
        var killer = new HookedKiller { PartialTree = true };
        var descendant = 0;
        try
        {
            var run = play.Handler(rig, new FixedScanner([key]), minimumTimeoutSeconds: 1, killer: killer)
                .ExecuteAsync(play.Step("""{"hosts":["edge-1"]}""", timeoutSeconds: 1), default);
            descendant = await play.Stubs.PidAsync("descendant");
            var pid = await play.Stubs.PidAsync("pid");
            var step = await run;

            Assert.Equal("timeout", step.ErrorCode);
            Assert.Equal(1, killer.TreeKills);
            Assert.True(ProcessGone(pid), "the play itself is still running");
            Assert.False(ProcessGone(descendant), "the stand-in kill was meant to miss the descendant");
            var kept = Assert.Single(Directory.GetDirectories(play.TempRoot));
            Assert.Equal(PrivateMode, File.GetUnixFileMode(kept));
            Assert.Contains("workflow.ansible.child_still_running", rig.Logs.All());
            Assert.DoesNotContain("workflow.ansible.temp_cleanup_failed", rig.Logs.All());
        }
        finally
        {
            if (descendant > 0) KillLeftover(descendant);
        }
    }

    // The play exits and a descendant holding its output outlives the grace; stopping that holder reports a failure
    // (a process the backend could not signal): the output that was read is the step's, but the temp dir stays.
    [NocaLinuxFact]
    public async Task Ansible_on_linux_a_pipe_holder_kill_that_fails_keeps_the_temp_dir()
    {
        var key = NewHostKey();
        using var rig = new DeviceRig(edgePin: key.Fingerprint);
        using var play = new AnsibleStub();
        play.Playbook($"""
            sleep 60 &
            echo $! > "{play.Stubs.PathOf("descendant")}"
            echo "PLAY RECAP ***"
            echo "{InScopeIp}              : ok=1    changed=1    unreachable=0    failed=0"
            exit 0
            """);
        var killer = new HookedKiller { FailPipeHolders = true };

        var step = await play.Handler(rig, new FixedScanner([key]), outputGrace: TimeSpan.FromMilliseconds(100), killer: killer)
            .ExecuteAsync(play.Step("""{"hosts":["edge-1"]}"""), default);

        Assert.True(step.Success, step.Error);
        Assert.Equal(1, killer.PipeHolderKills);
        Assert.Single(Directory.GetDirectories(play.TempRoot));
        Assert.Contains("workflow.ansible.kill_incomplete", rig.Logs.All());
        Assert.Contains("workflow.ansible.child_still_running", rig.Logs.All());
        Assert.DoesNotContain("workflow.ansible.temp_cleanup_failed", rig.Logs.All());
    }

    // ─── ChildProcessExit on its own ───

    private static System.Diagnostics.Process StartShell(string script)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("/bin/sh")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(script);
        return System.Diagnostics.Process.Start(psi)!;
    }

    [NocaLinuxFact]
    public async Task Child_exit_cancellation_during_the_output_cleanup_is_not_finished()
    {
        using var stubs = new StubDir();
        using var proc = StartShell($"sleep 60 & echo $! > '{stubs.PathOf("descendant")}'; echo done; exit 0");
        using var deadline = new CancellationTokenSource();
        var killer = new HookedKiller { OnPipeHolders = deadline.Cancel };

        var run = await ChildProcessExit.RunAsync(proc, deadline.Token, TimeSpan.FromMilliseconds(100), killer);

        Assert.False(run.Finished);
        Assert.True(run.Gone);
        Assert.Equal(1, killer.PipeHolderKills);
        Assert.True(ProcessGone(await stubs.PidAsync("descendant")));
    }

    [NocaLinuxFact]
    public async Task Child_exit_a_deadline_expiring_during_the_output_cleanup_is_not_finished()
    {
        using var stubs = new StubDir();
        using var proc = StartShell($"sleep 60 & echo $! > '{stubs.PathOf("descendant")}'; echo done; exit 0");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var killer = new HookedKiller { OnPipeHolders = () => Thread.Sleep(TimeSpan.FromSeconds(2.5)) };

        var run = await ChildProcessExit.RunAsync(proc, deadline.Token, TimeSpan.FromMilliseconds(100), killer);

        Assert.False(run.Finished);
        Assert.True(run.Gone);
        Assert.Equal(1, killer.PipeHolderKills);
    }

    // Without a deadline in the way, the same cleanup is a finished run with the whole output (positive control).
    [NocaLinuxFact]
    public async Task Child_exit_the_output_cleanup_within_the_deadline_is_finished()
    {
        using var stubs = new StubDir();
        using var proc = StartShell($"sleep 60 & echo $! > '{stubs.PathOf("descendant")}'; echo done; exit 0");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var killer = new HookedKiller();

        var run = await ChildProcessExit.RunAsync(proc, deadline.Token, TimeSpan.FromMilliseconds(100), killer);

        Assert.True(run.Finished);
        Assert.True(run.Gone);
        Assert.Equal("done\n", run.Stdout);
        Assert.Equal(1, killer.PipeHolderKills);
    }

    [NocaLinuxFact]
    public async Task Child_exit_a_partial_tree_kill_is_not_gone_even_when_the_child_exits_and_its_output_ends()
    {
        using var stubs = new StubDir();
        using var proc = StartShell(
            $"sleep 60 </dev/null >/dev/null 2>&1 & echo $! > '{stubs.PathOf("descendant")}'; exec sleep 60");
        var descendant = await stubs.PidAsync("descendant");
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            var killer = new HookedKiller { PartialTree = true };

            var run = await ChildProcessExit.RunAsync(proc, deadline.Token, killer: killer);

            Assert.False(run.Finished);
            Assert.False(run.Gone);
            Assert.True(proc.HasExited);
            Assert.False(ProcessGone(descendant), "the stand-in kill was meant to miss the descendant");
        }
        finally
        {
            KillLeftover(descendant);
        }
    }

    // The real killer on a tree it may signal: everything stopped, and Gone says so.
    [NocaLinuxFact]
    public async Task Child_exit_a_complete_tree_kill_is_gone()
    {
        using var stubs = new StubDir();
        using var proc = StartShell(
            $"sleep 60 </dev/null >/dev/null 2>&1 & echo $! > '{stubs.PathOf("descendant")}'; exec sleep 60");
        var descendant = await stubs.PidAsync("descendant");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        var run = await ChildProcessExit.RunAsync(proc, deadline.Token);

        Assert.False(run.Finished);
        Assert.True(run.Gone);
        for (var waited = 0; !ProcessGone(descendant) && waited < 250; waited++) await Task.Delay(20);
        Assert.True(ProcessGone(descendant), $"the descendant (pid {descendant}) is still running");
    }

    // ─── caller cancellation reaches the caller through the production workflow path (S2) ───

    // A handler that honours its token, as the ansible and scanner paths do: it rethrows the caller's cancellation,
    // or (when told to) throws a cancellation of its own with nobody having cancelled it.
    private sealed class CancellableHandler(bool ownCancellation = false) : ISnippetHandler
    {
        public const string TypeName = "noca_cancellable";
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Type => TypeName;
        public async Task<SnippetResult> ExecuteAsync(SnippetRequest request, CancellationToken ct)
        {
            Started.TrySetResult();
            if (ownCancellation) throw new TaskCanceledException("an internal timeout");
            await Task.Delay(Timeout.Infinite, ct);
            return SnippetResult.Ok(new { }, StepChange.Unchanged);
        }
    }

    private sealed class OneHandler(ISnippetHandler handler) : ISnippetHandlerRegistry
    {
        public IReadOnlyCollection<string> KnownTypes => [handler.Type];
        public ISnippetHandler? Resolve(string type, IServiceProvider services) => handler;
    }

    // A two-node run (the cancellable step, then an `always` follower) through the production SnippetNodeExecutor
    // and WorkflowExecutor.
    private static async Task<Services.Workflow.WorkflowRunResult> RunCancellableAsync(
        DeviceRig rig, ISnippetHandler handler, CancellationToken ct)
    {
        var db = rig.Db();
        var step = new Snippet { SnippetId = Guid.NewGuid(), Name = "noca-cancellable", Type = CancellableHandler.TypeName };
        var after = new Snippet { SnippetId = Guid.NewGuid(), Name = "noca-after", Type = CancellableHandler.TypeName };
        db.Snippets.AddRange(step, after);
        await db.SaveChangesAsync();
        using var services = new ServiceCollection().BuildServiceProvider();
        var executor = new Services.Workflow.SnippetNodeExecutor(db, new OneHandler(handler), services,
            new Services.Engine.VariableResolver(NullLogger<Services.Engine.VariableResolver>.Instance),
            new Services.Workflow.WorkflowExecutionScope(), NullLogger<Services.Workflow.SnippetNodeExecutor>.Instance);
        var nodes = JsonSerializer.SerializeToElement(new object[]
        {
            new { id = "play", snippet_id = step.SnippetId },
            new { id = "after", snippet_id = after.SnippetId },
        });
        var edges = JsonSerializer.SerializeToElement(new[] { new { source = "play", target = "after", type = "always" } });
        return await new Services.Workflow.WorkflowExecutor().RunAsync(Services.Workflow.Dag.Parse(nodes, edges), executor,
            new Services.Workflow.WorkflowExecutionContext(Guid.NewGuid(), "test", "admin", DateTime.UtcNow), true, ct);
    }

    [Fact]
    public async Task Workflow_caller_cancellation_propagates_through_the_snippet_node_executor()
    {
        using var rig = new DeviceRig();
        var handler = new CancellableHandler();
        using var caller = new CancellationTokenSource();

        var run = RunCancellableAsync(rig, handler, caller.Token);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        caller.Cancel();

        // A cancellation, not a run that "completed" with a failed step and went on to its `always` follower.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    // A cancellation nobody asked for (the handler's own, the caller's token untouched) is still the step's failure:
    // the run ends normally with it recorded.
    [Fact]
    public async Task Workflow_a_handlers_own_cancellation_is_still_a_failed_step()
    {
        using var rig = new DeviceRig();

        var run = await RunCancellableAsync(rig, new CancellableHandler(ownCancellation: true), default);

        var step = Assert.Single(run.Steps, s => s.NodeId == "play");
        Assert.Equal("exception", step.ErrorCode);
        Assert.Equal("failed", run.Status);
    }

    // End to end with the real ansible handler: the caller cancels the play mid-run through the production
    // SnippetNodeExecutor, and the cancellation (not a failed step) reaches the caller.
    [NocaLinuxFact]
    public async Task Workflow_caller_cancellation_of_an_ansible_step_propagates_through_the_snippet_node_executor()
    {
        var key = NewHostKey();
        using var rig = new DeviceRig(edgePin: key.Fingerprint);
        using var play = new AnsibleStub();
        play.Playbook($"""
            echo $$ > "{play.Stubs.PathOf("pid")}"
            exec sleep 60
            """);
        var handler = new CancelObserver(play.Handler(rig, new FixedScanner([key])), play.Step("""{"hosts":["edge-1"]}"""));
        using var caller = new CancellationTokenSource();

        var run = RunCancellableAsync(rig, handler, caller.Token);
        var pid = await play.Stubs.PidAsync("pid");
        caller.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.True(ProcessGone(pid), $"ansible-playbook (pid {pid}) is still running");
        Assert.Empty(Directory.EnumerateFileSystemEntries(play.TempRoot));
    }

    // Runs the production ansible handler with the stub's request (its environment and code), under the token the
    // SnippetNodeExecutor hands the step.
    private sealed class CancelObserver(AnsiblePlaybookSnippetHandler inner, Services.Worker.SnippetRequest request) : ISnippetHandler
    {
        public string Type => CancellableHandler.TypeName;
        public Task<SnippetResult> ExecuteAsync(Services.Worker.SnippetRequest _, CancellationToken ct) => inner.ExecuteAsync(request, ct);
    }

    // ─── the PLAY RECAP line is the whole address followed by the recap delimiter ───

    private const string MixedRecap = """
        PLAY RECAP *********************************************************************
        198.51.100.10              : ok=5    changed=3    unreachable=0    failed=0    skipped=0
        198.51.100.1               : ok=2    changed=1    unreachable=0    failed=0    skipped=0
        2001:db8::10               : ok=4    changed=0    unreachable=0    failed=1    skipped=0
        2001:db8::1                : ok=3    changed=2    unreachable=0    failed=0    skipped=0
        2001:db8:0:1::2 : ok=1 changed=0 unreachable=1 failed=0
        """;

    [Theory]
    [InlineData("198.51.100.10", 5, 3, 0, 0)]
    [InlineData("198.51.100.1", 2, 1, 0, 0)]
    [InlineData("2001:db8::10", 4, 0, 0, 1)]
    [InlineData("2001:db8::1", 3, 2, 0, 0)]
    [InlineData("2001:db8:0:1::2", 1, 0, 1, 0)]
    public void Ansible_recap_is_matched_on_the_whole_address_ipv4_ipv6_and_mixed(
        string host, int ok, int changed, int unreachable, int failed)
    {
        var recap = AnsiblePlaybookSnippetHandler.ParsePlayRecap(MixedRecap, host);

        Assert.NotNull(recap);
        Assert.StartsWith(host + " ", recap.Raw);
        Assert.Equal((ok, changed, unreachable, failed), (recap.Ok, recap.Changed, recap.Unreachable, recap.Failed));
    }

    [Theory]
    [InlineData("198.51.100.100")] // a longer IPv4 address sharing the prefix
    [InlineData("198.51.100")] // a prefix of one
    [InlineData("2001:db8::")] // an IPv6 prefix of 2001:db8::1 and 2001:db8::10
    [InlineData("2001")] // the first group alone (what splitting on ':' used to compare)
    [InlineData("2001:db8:0:1")]
    public void Ansible_recap_never_lends_a_line_to_a_prefix_of_its_address(string host) =>
        Assert.Null(AnsiblePlaybookSnippetHandler.ParsePlayRecap(MixedRecap, host));

    // End to end, a mixed IPv4 + IPv6 inventory: each target's stats come from its own line, and a change reported
    // only by the IPv6 device is the step's change.
    [NocaLinuxFact]
    public async Task Ansible_on_linux_an_ipv6_target_s_recap_is_read_and_its_change_counted()
    {
        var key = NewHostKey();
        using var rig = new DeviceRig(edgePin: key.Fingerprint);
        using (var db = rig.Db())
        {
            db.Credentials.Single(c => c.CredentialId == rig.ScopedCredentialId).AllowedHosts = $"{Scope},2001:db8::/32";
            db.SaveChanges();
        }
        rig.AddDevice("edge-v6", "2001:db8::1", key.Fingerprint);
        rig.AddDevice("edge-v6-10", "2001:db8::10", key.Fingerprint);
        rig.AddDevice("edge-1-short", "198.51.100.1", key.Fingerprint);
        using var play = new AnsibleStub();
        play.Playbook($"""
            echo "PLAY RECAP ***"
            echo "{InScopeIp}              : ok=2    changed=0    unreachable=0    failed=0"
            echo "198.51.100.1               : ok=2    changed=0    unreachable=0    failed=0"
            echo "2001:db8::10               : ok=1    changed=0    unreachable=0    failed=0"
            echo "2001:db8::1                : ok=3    changed=2    unreachable=0    failed=0"
            exit 0
            """);

        var step = await play.Handler(rig, new FixedScanner([key])).ExecuteAsync(
            play.Step("""{"hosts":["edge-v6","edge-1","edge-v6-10","edge-1-short"]}"""), default);

        Assert.True(step.Success, step.Error);
        Assert.Equal(StepChange.Changed, step.Change);
        Assert.True(step.Output.GetProperty("changed").GetBoolean());
        Assert.Equal("2001:db8::1", step.Output.GetProperty("host").GetString());
        Assert.StartsWith("2001:db8::1 ", step.Output.GetProperty("recap").GetProperty("raw").GetString());
        var stats = step.Output.GetProperty("stats");
        Assert.Equal(2, stats.GetProperty("2001:db8::1").GetProperty("Changed").GetInt32());
        Assert.Equal(3, stats.GetProperty("2001:db8::1").GetProperty("Ok").GetInt32());
        Assert.Equal(1, stats.GetProperty("2001:db8::10").GetProperty("Ok").GetInt32());
        Assert.Equal(2, stats.GetProperty(InScopeIp).GetProperty("Ok").GetInt32());
        Assert.Equal(2, stats.GetProperty("198.51.100.1").GetProperty("Ok").GetInt32());
        Assert.Empty(Directory.EnumerateFileSystemEntries(play.TempRoot));
    }

    // ─── a descendant holding the play's output open cannot stretch the step ───

    // The play exits at once, leaving a background process that inherited its stdout and stderr: the step neither
    // waits for that process nor leaves it running, reads the play's whole output, and removes its temp dir.
    [NocaLinuxFact]
    public async Task Ansible_on_linux_a_descendant_holding_the_output_open_is_stopped_and_the_play_reported()
    {
        var key = NewHostKey();
        using var rig = new DeviceRig(edgePin: key.Fingerprint);
        using var play = new AnsibleStub();
        play.Playbook($"""
            sleep 60 &
            echo $! > "{play.Stubs.PathOf("descendant")}"
            echo "PLAY RECAP ***"
            echo "{InScopeIp}              : ok=1    changed=1    unreachable=0    failed=0"
            exit 0
            """);
        var started = System.Diagnostics.Stopwatch.StartNew();

        var step = await play.Handler(rig, new FixedScanner([key])).ExecuteAsync(play.Step("""{"hosts":["edge-1"]}"""), default);

        Assert.True(started.Elapsed < TimeSpan.FromSeconds(15), $"took {started.Elapsed}");
        Assert.True(step.Success, step.Error);
        Assert.Equal(StepChange.Changed, step.Change);
        Assert.Contains("PLAY RECAP", step.Output.GetProperty("stdout").GetString());
        var descendant = await play.Stubs.PidAsync("descendant");
        Assert.True(ProcessGone(descendant), $"the play's descendant (pid {descendant}) is still running");
        Assert.Empty(Directory.EnumerateFileSystemEntries(play.TempRoot));
    }

    // Same, past the step's timeout: the play hangs and so does what it spawned; both are stopped, the step is a
    // timeout well within bounds, and the temp dir is removed only once nothing is left running in it.
    [NocaLinuxFact]
    public async Task Ansible_on_linux_a_play_and_its_descendant_past_the_timeout_are_both_stopped()
    {
        var key = NewHostKey();
        using var rig = new DeviceRig(edgePin: key.Fingerprint);
        using var play = new AnsibleStub();
        play.Playbook($"""
            sleep 60 &
            echo $! > "{play.Stubs.PathOf("descendant")}"
            echo $$ > "{play.Stubs.PathOf("pid")}"
            exec sleep 60
            """);
        var started = System.Diagnostics.Stopwatch.StartNew();

        var step = await play.Handler(rig, new FixedScanner([key]), minimumTimeoutSeconds: 1)
            .ExecuteAsync(play.Step("""{"hosts":["edge-1"]}""", timeoutSeconds: 2), default);

        Assert.Equal("timeout", step.ErrorCode);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(15), $"took {started.Elapsed}");
        Assert.True(ProcessGone(await play.Stubs.PidAsync("pid")), "ansible-playbook is still running");
        Assert.True(ProcessGone(await play.Stubs.PidAsync("descendant")), "the play's descendant is still running");
        Assert.Empty(Directory.EnumerateFileSystemEntries(play.TempRoot));
    }

    // The caller cancels while the play has already exited but a descendant still holds its output: the
    // cancellation reaches the caller as one, and the descendant does not outlive it.
    [NocaLinuxFact]
    public async Task Ansible_on_linux_caller_cancellation_while_a_descendant_holds_the_output_still_cancels()
    {
        var key = NewHostKey();
        using var rig = new DeviceRig(edgePin: key.Fingerprint);
        using var play = new AnsibleStub();
        play.Playbook($"""
            sleep 60 &
            echo $! > "{play.Stubs.PathOf("descendant")}"
            echo $$ > "{play.Stubs.PathOf("pid")}"
            exit 0
            """);
        using var caller = new CancellationTokenSource();

        // A long grace, so the cancellation lands while the step is still waiting on the held output.
        var run = play.Handler(rig, new FixedScanner([key]), outputGrace: TimeSpan.FromMinutes(1))
            .ExecuteAsync(play.Step("""{"hosts":["edge-1"]}"""), caller.Token);
        var descendant = await play.Stubs.PidAsync("descendant");
        var pid = await play.Stubs.PidAsync("pid");
        for (var waited = 0; !ProcessGone(pid) && waited < 500; waited++) await Task.Delay(20);
        Assert.True(ProcessGone(pid), "the play itself never exited");
        caller.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.True(ProcessGone(descendant), $"the play's descendant (pid {descendant}) is still running");
        Assert.Empty(Directory.EnumerateFileSystemEntries(play.TempRoot));
    }

    // The process cannot start (here: not executable): binary_missing, and the temp dir written for it is removed.
    [NocaLinuxFact]
    public async Task Ansible_on_linux_a_playbook_binary_that_cannot_start_leaves_no_temp_dir()
    {
        var key = NewHostKey();
        using var rig = new DeviceRig(edgePin: key.Fingerprint);
        using var play = new AnsibleStub();
        play.Playbook("exit 0", executable: false);

        var step = await play.Handler(rig, new FixedScanner([key])).ExecuteAsync(play.Step("""{"hosts":["edge-1"]}"""), default);

        Assert.Equal("binary_missing", step.ErrorCode);
        Assert.Empty(Directory.EnumerateFileSystemEntries(play.TempRoot));
    }

    // The step's timeout: the play (and what it spawned) is killed and gone before its temp dir is removed.
    [NocaLinuxFact]
    public async Task Ansible_on_linux_a_play_past_the_timeout_is_killed_before_its_temp_dir_is_removed()
    {
        var key = NewHostKey();
        using var rig = new DeviceRig(edgePin: key.Fingerprint);
        using var play = new AnsibleStub();
        play.Playbook($"""
            echo $$ > "{play.Stubs.PathOf("pid")}"
            exec sleep 60
            """);
        var started = System.Diagnostics.Stopwatch.StartNew();

        var run = play.Handler(rig, new FixedScanner([key]), minimumTimeoutSeconds: 1)
            .ExecuteAsync(play.Step("""{"hosts":["edge-1"]}""", timeoutSeconds: 2), default);
        var pid = await play.Stubs.PidAsync("pid");
        Assert.Equal(PrivateMode, File.GetUnixFileMode(Assert.Single(Directory.GetDirectories(play.TempRoot))));
        var step = await run;

        Assert.Equal("timeout", step.ErrorCode);
        Assert.True(step.Retryable);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(15), $"took {started.Elapsed}");
        Assert.True(ProcessGone(pid), $"ansible-playbook (pid {pid}) is still running");
        Assert.Empty(Directory.EnumerateFileSystemEntries(play.TempRoot));
    }

    // The caller's cancellation: the same kill-then-clean-up, and the cancellation reaches the caller as one.
    [NocaLinuxFact]
    public async Task Ansible_on_linux_caller_cancellation_kills_the_play_and_still_cancels()
    {
        var key = NewHostKey();
        using var rig = new DeviceRig(edgePin: key.Fingerprint);
        using var play = new AnsibleStub();
        play.Playbook($"""
            echo $$ > "{play.Stubs.PathOf("pid")}"
            exec sleep 60
            """);
        using var caller = new CancellationTokenSource();

        var run = play.Handler(rig, new FixedScanner([key])).ExecuteAsync(play.Step("""{"hosts":["edge-1"]}"""), caller.Token);
        var pid = await play.Stubs.PidAsync("pid");
        var dir = Assert.Single(Directory.GetDirectories(play.TempRoot));
        Assert.Equal(PrivateMode, File.GetUnixFileMode(dir));
        caller.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.True(ProcessGone(pid), $"ansible-playbook (pid {pid}) is still running");
        Assert.False(Directory.Exists(dir));
        Assert.Empty(Directory.EnumerateFileSystemEntries(play.TempRoot));
    }

    // One deadline covers verification and the play: three targets each slow to answer the key exchange cannot
    // stretch the step past its timeout, and the play never starts.
    [NocaLinuxFact]
    public async Task Ansible_on_linux_host_key_verification_shares_the_step_timeout()
    {
        var key = NewHostKey();
        using var rig = new DeviceRig(edgePin: key.Fingerprint);
        rig.AddDevice("edge-2", "198.51.100.11", key.Fingerprint);
        rig.AddDevice("edge-3", "198.51.100.12", key.Fingerprint);
        using var play = new AnsibleStub();
        play.Playbook($"echo run >> \"{play.Stubs.PathOf("invocations")}\"");
        var scanner = new SlowScanner(TimeSpan.FromMilliseconds(1500), [key]);
        var started = System.Diagnostics.Stopwatch.StartNew();

        var step = await play.Handler(rig, scanner, minimumTimeoutSeconds: 1)
            .ExecuteAsync(play.Step("""{"hosts":["edge-1","edge-2","edge-3"]}""", timeoutSeconds: 1), default);

        Assert.Equal("timeout", step.ErrorCode);
        // 3 × 1.5 s of scans would be 4.5 s; the step's 1 s deadline cut them short during the first.
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(3), $"took {started.Elapsed}");
        Assert.InRange(scanner.Scans, 1, 2);
        Assert.Empty(play.Stubs.Lines("invocations"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(play.TempRoot));
    }

    // ─── duplicate addresses: refused before anything starts ───

    [Fact]
    public async Task Ansible_two_devices_sharing_an_address_are_refused_before_the_second_credential_is_read()
    {
        using var rig = new DeviceRig();
        rig.AddDevice("edge-1-twin", InScopeIp, DeviceRig.Pin);

        var (_, failure) = await rig.Ansible().ResolveTargetsAsync(
            JsonOf("""{"hosts":["edge-1","edge-1-twin"]}"""), "draft", default);

        Assert.Equal(AnsiblePlaybookSnippetHandler.DuplicateTargetAddressCode, failure!.ErrorCode);
        Assert.Contains("edge-1-twin", failure.Error);
        Assert.Equal(1, rig.Protector.Decrypts);
    }

    [Fact]
    public async Task Ansible_an_address_shared_by_two_devices_is_ambiguous_and_a_name_is_not()
    {
        using var rig = new DeviceRig();
        rig.AddDevice("edge-1-twin", InScopeIp, DeviceRig.Pin);

        var (_, byHost) = await rig.Ansible().ResolveTargetsAsync(JsonOf($$"""{"host":"{{InScopeIp}}"}"""), "draft", default);
        var (_, byAddress) = await rig.Ansible().ResolveTargetsAsync(JsonOf($$"""{"hosts":["{{InScopeIp}}"]}"""), "draft", default);
        var (targets, byName) = await rig.Ansible().ResolveTargetsAsync(JsonOf("""{"device":"edge-1-twin"}"""), "draft", default);

        Assert.Equal(AnsiblePlaybookSnippetHandler.DuplicateTargetAddressCode, byHost!.ErrorCode);
        Assert.Equal(AnsiblePlaybookSnippetHandler.DuplicateTargetAddressCode, byAddress!.ErrorCode);
        Assert.Null(byName);
        Assert.Equal("edge-1-twin", Assert.Single(targets).Device);
    }

    [NocaLinuxFact]
    public async Task Ansible_on_linux_two_devices_sharing_an_address_never_reach_the_play()
    {
        var key = NewHostKey();
        using var rig = new DeviceRig(edgePin: key.Fingerprint);
        rig.AddDevice("edge-1-twin", InScopeIp, key.Fingerprint);
        using var play = new AnsibleStub();
        play.Playbook($"echo run >> \"{play.Stubs.PathOf("invocations")}\"");
        var scanner = new FixedScanner([key]);

        var step = await play.Handler(rig, scanner).ExecuteAsync(play.Step("""{"hosts":["edge-1","edge-1-twin"]}"""), default);

        Assert.False(step.Success);
        Assert.Equal(AnsiblePlaybookSnippetHandler.DuplicateTargetAddressCode, step.ErrorCode);
        Assert.Equal(0, scanner.Scans);
        Assert.Empty(play.Stubs.Lines("invocations"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(play.TempRoot));
    }

    // The host key is read with the device's own Python environment, as the SSH runner that pinned it would.
    [Fact]
    public async Task Ansible_scans_each_target_with_its_devices_python_environment()
    {
        var key = NewHostKey();
        var legacy = Guid.NewGuid();
        using var rig = new DeviceRig(edgePin: key.Fingerprint);
        rig.AddDevice("edge-legacy", "198.51.100.13", key.Fingerprint, pythonEnvironmentId: legacy);
        var scanner = new FixedScanner([key]);
        var handler = rig.Ansible(scanner);
        var (targets, failure) = await handler.ResolveTargetsAsync(
            JsonOf("""{"hosts":["edge-1","edge-legacy"]}"""), "draft", default);
        Assert.Null(failure);

        var (_, refused) = await handler.VerifiedKnownHostsAsync(targets, default);

        Assert.Null(refused);
        Assert.Equal(new Guid?[] { null, legacy }, scanner.Environments);
    }

    // ═══ 4. secret-authoring tools: human_only, refused before execution, not offered to the model ═══

    public static TheoryData<string> SecretAuthoringTools() =>
        new("set_secret", "create_credential", "update_credential", "create_ai_provider", "update_ai_provider");

    [Theory]
    [MemberData(nameof(SecretAuthoringTools))]
    public void Secret_authoring_tools_are_human_only(string tool)
    {
        var classifier = new PermissionClassifier(NullLogger<PermissionClassifier>.Instance);
        Assert.Equal(PermissionClassifier.TierHumanOnly, classifier.GetPermission(tool).Tier);
        Assert.True(PermissionClassifier.IsHumanOnly(tool));
        Assert.True(PermissionClassifier.IsHumanOnly(tool.ToUpperInvariant()));
    }

    [Theory]
    [InlineData("clear_secret")]
    [InlineData("delete_credential")]
    [InlineData("list_credentials")]
    [InlineData("list_secrets")]
    [InlineData("delete_ai_provider")]
    [InlineData("list_ai_providers")]
    public void Tools_that_carry_no_material_keep_their_tier(string tool) =>
        Assert.False(PermissionClassifier.IsHumanOnly(tool));

    [Theory]
    [MemberData(nameof(SecretAuthoringTools))]
    public async Task Secret_authoring_tools_are_refused_by_dispatch_before_any_handler_runs(string tool)
    {
        var d = new DispatchRig(tool);
        var args = JsonOf($$"""{"name":"n","value":"{{Canary}}","password":"{{Canary}}","api_key":"{{Canary}}"}""");

        Assert.Null(await d.Dispatcher.RequiresConfirmationAsync(tool, args, default));
        var output = await d.Dispatcher.DispatchAsync(tool, args, default);

        Assert.False(output.Success);
        Assert.Contains("human_only", output.Result.GetRawText());
        Assert.Equal(0, d.Handler.Calls);
        Assert.Equal(0, d.Audit.Writes);
        // A differently-cased name is the same tool.
        var upper = await d.Dispatcher.DispatchAsync(tool.ToUpperInvariant(), args, default);
        Assert.False(upper.Success);
        Assert.Equal(0, d.Handler.Calls);
    }

    [Fact]
    public void Secret_authoring_tools_are_not_offered_to_the_model()
    {
        var registry = new ToolRegistry(NullLogger<ToolRegistry>.Instance);
        foreach (var type in typeof(IToolHandler).Assembly.GetTypes()
                     .Where(t => typeof(IToolHandler).IsAssignableFrom(t) && t is { IsClass: true, IsAbstract: false }))
            registry.Register((IToolHandler)RuntimeHelpers.GetUninitializedObject(type));

        var offered = AgentConversationRunner.ModelToolDefinitions(registry).Select(t => t.Name).ToHashSet();

        Assert.DoesNotContain("set_secret", offered);
        Assert.DoesNotContain("create_credential", offered);
        Assert.DoesNotContain("update_credential", offered);
        Assert.DoesNotContain("create_ai_provider", offered);
        Assert.DoesNotContain("update_ai_provider", offered);
        foreach (var tool in new[] { "set_secret", "create_credential", "update_credential", "create_ai_provider", "update_ai_provider" })
            Assert.DoesNotContain(tool, offered);
        Assert.Contains("delete_ai_provider", offered);
        Assert.Contains("list_ai_providers", offered);
        Assert.Contains("clear_secret", offered);
        Assert.Contains("list_credentials", offered);
        Assert.Contains("execute_operation", offered);
        // Registered still (the dispatcher must find them to refuse them by name).
        Assert.NotNull(registry.Get("set_secret"));
    }

    // ═══ 5. telemetry: every secret-bearing argument name is redacted ═══

    [Theory]
    [InlineData("key_passphrase")]
    [InlineData("passphrase")]
    [InlineData("private_key")]
    [InlineData("enable_secret")]
    [InlineData("enable_password")]
    [InlineData("access_token")]
    [InlineData("refresh_token")]
    [InlineData("api_token")]
    [InlineData("client_secret")]
    [InlineData("secret_value")]
    [InlineData("ssh_private_key")]
    public void Telemetry_redacts_secret_argument_names(string name)
    {
        var args = JsonOf($$$"""{"name":"n","nested":{"{{{name}}}":"{{{Canary}}}"}}""");

        AssertNoCanary(ToolTelemetry.Redact(args)?.ToJsonString(), "the redacted arguments");
        var entry = new ToolTelemetryEntry("update_credential", args, true, JsonOf("""{"ok":true}"""), 1);
        AssertNoCanary(ToolTelemetry.Serialize([entry]), "ToolCallsJson");
        AssertNoCanary(JsonSerializer.Serialize(ToolRunRecord.FromTelemetry([entry])), "the ToolRunRecord");
    }

    [Fact]
    public void Telemetry_covers_every_secret_argument_of_the_credential_and_secret_tool_schemas()
    {
        foreach (var handler in new IToolHandler[]
                 {
                     (IToolHandler)RuntimeHelpers.GetUninitializedObject(typeof(CreateCredentialHandler)),
                     (IToolHandler)RuntimeHelpers.GetUninitializedObject(typeof(UpdateCredentialHandler)),
                     (IToolHandler)RuntimeHelpers.GetUninitializedObject(typeof(SetSecretHandler)),
                     (IToolHandler)RuntimeHelpers.GetUninitializedObject(typeof(CreateAiProviderHandler)),
                     (IToolHandler)RuntimeHelpers.GetUninitializedObject(typeof(UpdateAiProviderHandler)),
                 })
        {
            foreach (var p in handler.ParametersSchema.GetProperty("properties").EnumerateObject())
            {
                if (!SecretRedaction.SensitiveName(p.Name) && p.Name is not ("value" or "key_passphrase")) continue;
                Assert.True(ToolTelemetry.SecretArgumentNames.Contains(p.Name), $"{handler.Name}.{p.Name} is not redacted");
            }
        }
    }

    // ═══ 6. CredentialScope: blank fails closed at every send-time check ═══

    [Fact]
    public async Task Scope_an_unscoped_device_credential_is_refused_by_the_ssh_step()
    {
        using var rig = new DeviceRig();
        var (handler, runner) = rig.Ssh();

        var result = await handler.ExecuteAsync(Step("ssh", """{"device":"unscoped-1","command":"show version"}"""), default);

        Assert.Equal(CredentialScope.OutOfScopeCode, result.ErrorCode);
        Assert.Equal(0, runner.Calls);
        Assert.Equal(0, rig.Protector.Decrypts);
    }

    [Fact]
    public async Task Scope_an_unscoped_named_or_referenced_credential_is_refused_by_the_ssh_step()
    {
        using var rig = new DeviceRig();
        var (handler, runner) = rig.Ssh();

        var named = await handler.ExecuteAsync(Step("ssh",
            """{"device":"edge-1","command":"show version","credential":"noca-unscoped"}"""), default);
        var referenced = await handler.ExecuteAsync(Step("ssh",
            """{"device":"edge-1","command":"show version","username":"u","password":"${secret:credential:noca-unscoped:password}"}"""), default);

        Assert.Equal(CredentialScope.OutOfScopeCode, named.ErrorCode);
        Assert.Equal(CredentialScope.OutOfScopeCode, referenced.ErrorCode);
        Assert.Equal(0, runner.Calls);
    }

    [Fact]
    public async Task Scope_an_unscoped_device_credential_is_refused_by_device_connect()
    {
        using var rig = new DeviceRig();
        var (tool, runner) = rig.DeviceConnect();

        var result = await tool.ExecuteAsync(JsonOf("""{"device":"unscoped-1","commands":["show version"]}"""), default);

        Assert.Equal(CredentialScope.OutOfScopeCode, result.GetProperty("error_kind").GetString());
        Assert.Equal(0, runner.Calls);
        Assert.Equal(0, rig.Protector.Decrypts);
    }

    [Fact]
    public async Task Scope_an_unscoped_device_credential_is_refused_by_ansible()
    {
        using var rig = new DeviceRig();

        var (_, failure) = await rig.Ansible().ResolveTargetsAsync(JsonOf("""{"hosts":["unscoped-1"]}"""), "draft", default);

        Assert.Equal(CredentialScope.OutOfScopeCode, failure!.ErrorCode);
        Assert.Equal(0, rig.Protector.Decrypts);
    }

    [Fact]
    public void Scope_linking_an_unscoped_credential_is_still_allowed_for_an_admin_but_it_is_inert()
    {
        var unscoped = new Credential { CredentialId = Guid.NewGuid(), Name = "c", IsActive = true };
        // Not a validation error at link time (an Admin may link first and scope later) ...
        Assert.Null(DeviceTrustPolicy.ScopeMismatch(unscoped, InScopeIp));
        // ... and never a send.
        Assert.False(CredentialScope.Permits(unscoped, InScopeIp));
        // A non-Admin still may not link or use it.
        Assert.False(DeviceTrustPolicy.IsDelegable(unscoped));
    }

    // ─── dispatcher rig ───

    // A real ToolDispatcher over one registered handler (a counting stand-in by default, or a production handler),
    // with audit, trace and log sinks a test can read. `readsAreAutonomous`: every call counts as a read for the
    // confirmation step (so a single_confirm tool runs in a scripted conversation without an approval round).
    internal sealed class DispatchRig
    {
        public CountingHandler Handler { get; }
        public IToolHandler Tool { get; }
        public CountingAudit Audit { get; } = new();
        public CapturingTrace Trace { get; } = new();
        public CapturingLoggerProvider Logs { get; } = new();
        public ToolRegistry Registry { get; }
        public ToolDispatcher Dispatcher { get; }

        public DispatchRig(string tool) : this(new CountingHandler(tool)) { }

        /// <summary>A second tool registered in the same dispatcher (of another handler type), when one was given.</summary>
        public IToolHandler? Also { get; }

        /// <param name="learnings">The self-correction engine's learning store (one that finds nothing, by default).</param>
        public DispatchRig(IToolHandler tool, ICurrentUser? user = null, bool readsAreAutonomous = false, IToolHandler? also = null,
            ILearningsStore? learnings = null)
        {
            Tool = tool;
            Also = also;
            Handler = tool as CountingHandler ?? new CountingHandler(tool.Name);
            Registry = new ToolRegistry(NullLogger<ToolRegistry>.Instance);
            Registry.Register(tool);
            var collection = new ServiceCollection().AddSingleton(tool.GetType(), tool);
            if (also is not null)
            {
                if (also.GetType() == tool.GetType())
                    throw new ArgumentException("the dispatcher resolves handlers by type: give the second tool another type");
                Registry.Register(also);
                collection.AddSingleton(also.GetType(), also);
            }
            var services = collection.BuildServiceProvider();
            Dispatcher = new ToolDispatcher(Registry, services, user ?? new HardeningTestUser("admin"),
                new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), new OpenGuard(),
                readsAreAutonomous ? new AllReads() : new NoAutonomy(), Audit,
                new SelfCorrectionEngine(learnings ?? new NoLearnings(), NullLogger<SelfCorrectionEngine>.Instance),
                Logs.For<ToolDispatcher>(), Trace);
        }
    }

    private sealed class AllReads : IToolAutonomyResolver
    {
        public Task<bool> IsReadOnlyCallAsync(string toolName, JsonElement args, CancellationToken ct) => Task.FromResult(true);
    }

    // An ansible-playbook stand-in installed as a Python environment's own, a temp root to watch, and the request.
    internal sealed class AnsibleStub : IDisposable
    {
        public StubDir Stubs { get; } = new();
        public FakeEnvironments Environments { get; } = new();
        public string TempRoot { get; }
        private readonly Guid _environmentId;

        public AnsibleStub()
        {
            TempRoot = Stubs.Dir("temp-root");
            _environmentId = Environments.Add("noca-ansible", Stubs.Dir("bin")).Id;
        }

        public void Playbook(string body, bool executable = true) =>
            Stubs.Script(Path.Combine("bin", "ansible-playbook"), body, executable);

        public AnsiblePlaybookSnippetHandler Handler(DeviceRig rig, ISshHostKeyScanner scanner, int minimumTimeoutSeconds = 10,
            TimeSpan? outputGrace = null, ChildProcessExit.Killer? killer = null, Action<string>? deleteDirectory = null) =>
            rig.Ansible(scanner, environments: Environments, tempRoot: TempRoot, minimumTimeoutSeconds: minimumTimeoutSeconds,
                outputGrace: outputGrace, killer: killer, deleteDirectory: deleteDirectory);

        /// <summary>Shell text, for a stand-in play, that prints the `ansible_password` its inventory (`-i "$2"`)
        /// gives the first host carrying one — what Ansible's connection plugins would log in with.</summary>
        public const string InventoryPassword = """$(sed -n 's/^ *ansible_password: !unsafe "\(.*\)"$/\1/p' "$2" | head -n 1)""";

        public Services.Worker.SnippetRequest Step(string input, int timeoutSeconds = 60) =>
            NocaPhase0.Step("ansible_playbook", input, code: "- hosts: all\n  tasks: []\n",
                pythonEnvironmentId: _environmentId, timeoutSeconds: timeoutSeconds);

        public void Dispose() => Stubs.Dispose();
    }

    private const UnixFileMode PrivateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>
    /// Signals like the real killer, with hooks at fixed points of a stop: <see cref="OnPipeHolders"/> runs once the
    /// processes holding the output were signalled (inside the output-grace cleanup); <see cref="PartialTree"/>
    /// kills only the immediate child and reports the tree kill as failed — a descendant the backend could not
    /// signal survives, holding no output pipe; <see cref="FailPipeHolders"/> reports a holder that could not be
    /// signalled.
    /// </summary>
    internal sealed class HookedKiller : ChildProcessExit.Killer
    {
        public Action? OnPipeHolders;
        public bool PartialTree;
        public bool FailPipeHolders;
        public int TreeKills;
        public int PipeHolderKills;

        public override bool KillTree(System.Diagnostics.Process process)
        {
            Interlocked.Increment(ref TreeKills);
            if (!PartialTree) return base.KillTree(process);
            try { process.Kill(entireProcessTree: false); } catch (InvalidOperationException) { }
            return false;
        }

        public override bool KillPipeHolders(string[] pipes)
        {
            Interlocked.Increment(ref PipeHolderKills);
            var killed = base.KillPipeHolders(pipes);
            OnPipeHolders?.Invoke();
            return killed && !FailPipeHolders;
        }
    }

    // Kills a process a test left running on purpose (a descendant the stand-in kill did not reach).
    private static void KillLeftover(int pid)
    {
        try { using var p = System.Diagnostics.Process.GetProcessById(pid); p.Kill(entireProcessTree: true); }
        catch (Exception) { /* already gone */ }
    }

    internal sealed class CountingHandler(string name) : IToolHandler
    {
        public int Calls;
        public string Name => name;
        public string Description => "test";
        public JsonElement ParametersSchema => JsonOf("""{"type":"object"}""");
        public Task<JsonElement> ExecuteAsync(JsonElement args, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(JsonOf("""{"ok":true}"""));
        }
    }

    // A mutating stand-in of its own handler type, so it can sit in one dispatcher beside a CountingHandler.
    internal sealed class AuditedTool(string name) : IToolHandler
    {
        public int Calls;
        public string Name => name;
        public string Description => "test";
        public JsonElement ParametersSchema => JsonOf("""{"type":"object"}""");
        public Task<JsonElement> ExecuteAsync(JsonElement args, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(JsonOf("""{"ok":true}"""));
        }
    }

    internal sealed class CountingAudit : IAuditLogger
    {
        public int Writes;
        public readonly List<string> Rows = [];
        public Task LogAsync(string entityType, Guid? entityId, string action,
            object? before = null, object? after = null, CancellationToken ct = default)
        {
            Writes++;
            Rows.Add(JsonSerializer.Serialize(new { entityType, action, before, after }));
            return Task.CompletedTask;
        }
    }

    private sealed class OpenGuard : IToolResourceGuard
    {
        public Task<string?> DenyReasonAsync(string toolName, JsonElement args, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class NoAutonomy : IToolAutonomyResolver
    {
        public Task<bool> IsReadOnlyCallAsync(string toolName, JsonElement args, CancellationToken ct) => Task.FromResult(false);
    }

    private sealed class NoLearnings : ILearningsStore
    {
        public Task<AgentLearning?> FindBestFixAsync(string toolName, string serviceType, string errorMessage, CancellationToken ct) =>
            Task.FromResult<AgentLearning?>(null);
        public Task RecordOutcomeAsync(Guid learningId, bool success, CancellationToken ct) => Task.CompletedTask;
        public Task RecordDiscoveredAsync(string errorPattern, string errorCategory, string serviceType,
            string toolName, string fixStrategy, string? fixParamsJson, CancellationToken ct) => Task.CompletedTask;
    }
}
