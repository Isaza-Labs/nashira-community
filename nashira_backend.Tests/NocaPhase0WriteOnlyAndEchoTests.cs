using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Conversation;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.RestExecutor;
using nashira_backend.Services.Ai.Secrets;
using nashira_backend.Services.Ai.Specs;
using nashira_backend.Services.Ai.Tools.Handlers;
using nashira_backend.Services.Worker.Handlers;
using static nashira_backend.Tests.NocaPhase0;

namespace nashira_backend.Tests;

// NOCA Phase 0: write-only values as the controllers store them (M1), write-only fields scrubbed from every record of a
// chat turn (M2), REST responses cut at the read cap with no part of an echoed credential left at the cut (M3), and the
// foreign-URL check before a literal-origin base URL's references are resolved (S1).
public class NocaPhase0WriteOnlyAndEchoTests
{
    private static RestRig SelfApiRig(string api, string operationId, string method, string path) =>
        new(baseUrl: null, authType: "none", authConfig: "{}", api: api,
            operations: [new ApiOperation { OperationId = operationId, Api = api, Method = method, Path = path }]);

    private static JsonElement PathParams(string path) =>
        JsonOf(path.Contains("{id}", StringComparison.Ordinal) ? """{"id":"3f1d2c4b-0000-4000-8000-000000000001"}""" : "{}");

    // ═══ M1. a write-only field's value, as each controller treats it ═══

    private static readonly (string Api, string OperationId, string Method, string Path, string[] Fields)[] SecretWrites =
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

    // How a field is sent: left out, explicit null, empty, whitespace-only (a space; a tab and newline).
    public enum Supplied { Omitted, Null, Empty, Space, TabNewline }

    // Omitted or null leaves the stored material alone in every controller: metadata editing, forwarded. Anything else
    // is refused from the model, nothing sent, whatever a given controller would make of it: the credential update
    // stores any non-null string (an empty one CLEARS the material, as the encryption turns "" into no ciphertext),
    // the secret store keeps whitespace as the value (IsNullOrEmpty) and rejects "" itself, the email channel update
    // ignores an empty password unless its clear flag is set, and the notification channel update ignores an empty or
    // whitespace-only webhook URL.
    public static TheoryData<string, string, string, string, string, Supplied> SuppliedValues()
    {
        var data = new TheoryData<string, string, string, string, string, Supplied>();
        foreach (var w in SecretWrites)
            foreach (var f in w.Fields)
                foreach (var s in Enum.GetValues<Supplied>())
                    data.Add(w.Api, w.OperationId, w.Method, w.Path, f, s);
        return data;
    }

    [Theory]
    [MemberData(nameof(SuppliedValues))]
    public async Task Self_api_write_only_value_is_a_change_unless_omitted_or_null(
        string api, string operationId, string method, string path, string field, Supplied supplied)
    {
        using var rig = SelfApiRig(api, operationId, method, path);
        var fields = new Dictionary<string, object?> { ["name"] = "noca-x" };
        switch (supplied)
        {
            case Supplied.Null: fields[field] = null; break;
            case Supplied.Empty: fields[field] = ""; break;
            case Supplied.Space: fields[field] = " "; break;
            case Supplied.TabNewline: fields[field] = "\t\n"; break;
        }
        var body = JsonOf(JsonSerializer.Serialize(fields));

        var result = await rig.Executor().ExecuteAsync(operationId, PathParams(path), JsonOf("{}"), body, default);

        var metadataOnly = supplied is Supplied.Omitted or Supplied.Null;
        if (metadataOnly)
        {
            Assert.True(result.Success, result.Error);
            Assert.Equal(1, rig.Http.Calls);
            Assert.Equal(body.GetRawText(), rig.Http.LastBody);
        }
        else
        {
            Assert.Equal(ToolCallRefusal.ScreenRefused, result.ErrorCode);
            Assert.Contains("secret_field", result.Error);
            Assert.Equal(0, rig.Http.Calls);
            Assert.Equal(0, rig.Protector.Decrypts);
        }

        // The predicate itself, as the executor calls it on a self-call.
        var op = new ApiOperation { OperationId = operationId, Api = api, Method = method, Path = path };
        var verdict = ArgScreening.CheckOperation(PathParams(path), JsonOf("{}"), body, method, "localhost", selfCall: true,
            RestOperationExecutor.BodyShape(op), WriteOnlyFields.For(method, path));
        Assert.Equal(!metadataOnly, verdict.Refuse);
    }

    // ═══ M2. write-only fields scrubbed from every record of a chat turn ═══

    [Fact]
    public void Telemetry_redacts_every_write_only_field_under_any_spelling()
    {
        Assert.Contains("webhookurl", WriteOnlyFields.AllFieldNames);
        Assert.Contains("imappassword", WriteOnlyFields.AllFieldNames);
        foreach (var name in WriteOnlyFields.AllFieldNames.Append("webhook_url"))
        {
            Assert.True(ToolTelemetry.SecretArgumentNames.Contains(name), name);
            var a = JsonOf(JsonSerializer.Serialize(new Dictionary<string, object> { ["name"] = "n", [name] = Canary }));
            AssertNoCanary(ToolTelemetry.Redact(a)?.ToJsonString(), $"the redacted arguments ({name})");
            AssertNoCanary(ToolTelemetry.RedactedArguments(a).GetRawText(), $"the shown arguments ({name})");
        }

        // The executor's normalization: case, separators and punctuation are ignored, at any depth.
        var spelled = JsonOf($$$"""
            {"operation_id":"notifications_createNotificationChannel","api_key_header":"X-Noca-Key",
             "body":{"name":"ops","webhookUrl":"{{{Canary}}}","WEBHOOK-URL":"{{{Canary}}}","Key-Passphrase":"{{{Canary}}}",
                     "imapPassword":"{{{Canary}}}","IMAP-PASSWORD":"{{{Canary}}}",
                     "items":[{"Webhook_Url":"{{{Canary}}}","Client.Secret":"{{{Canary}}}"}]}}
            """);
        var redacted = ToolTelemetry.Redact(spelled)!.ToJsonString();
        AssertNoCanary(redacted, "the redacted arguments");
        AssertNoCanary(ToolTelemetry.RedactedArguments(spelled).GetRawText(), "the shown arguments");
        // Positive control: names that are not material are kept as they are.
        Assert.Contains("\"api_key_header\":\"X-Noca-Key\"", redacted);
        Assert.Contains("\"name\":\"ops\"", redacted);
        Assert.Contains("notifications_createNotificationChannel", redacted);
    }

    // The sensitive field comes first in each call, so the canary sits well inside the stored argument preview
    // (ToolRunRecord keeps 120 characters): the persisted record is clean because it was redacted, not because the
    // canary fell past the clip.
    public static TheoryData<string, string, string, string, string> RefusedSelfApiWrites() => new()
    {
        { "na_governance", "governance_createSecret", "POST", "/api/secrets",
            $$$"""{"body":{"value":"{{{Canary}}}","name":"noca-x"},"operation_id":"governance_createSecret"}""" },
        { "na_governance", "governance_updateCredential", "PUT", "/api/credential/{id}",
            $$$"""{"body":{"keyPassphrase":"{{{Canary}}}"},"operation_id":"governance_updateCredential","path_params":{"id":"3f1d2c4b-0000-4000-8000-000000000001"}}""" },
        { "na_notifications", "notifications_createNotificationChannel", "POST", "/api/notifications/channels",
            $$$"""{"body":{"webhook_url":"https://hooks.example.invalid/services/{{{Canary}}}","name":"ops-slack"},"operation_id":"notifications_createNotificationChannel"}""" },
        { "na_notifications", "notifications_createEmailChannel", "POST", "/api/email/channels",
            $$$"""{"body":{"imap_password":"{{{Canary}}}","name":"ops-mail","host":"smtp.example.invalid"},"operation_id":"notifications_createEmailChannel"}""" },
        { "na_notifications", "notifications_updateEmailChannel", "PUT", "/api/email/channels/{id}",
            $$$"""{"body":{"imapPassword":"{{{Canary}}}","name":"ops-mail"},"operation_id":"notifications_updateEmailChannel","path_params":{"id":"3f1d2c4b-0000-4000-8000-000000000001"}}""" },
    };

    // The canary's offset in the call as the model sent it: below the stored preview's 120-character clip.
    [Theory]
    [MemberData(nameof(RefusedSelfApiWrites))]
    public void Chat_turn_fixtures_put_the_canary_inside_the_stored_preview(
        string api, string operationId, string method, string path, string args)
    {
        _ = (api, operationId, method, path);
        var offset = JsonOf(args).GetRawText().IndexOf(Canary, StringComparison.Ordinal);
        Assert.InRange(offset, 0, 80);
    }

    // The stored ToolRunRecord preview of the call: present, naming the call, and carrying the redaction marker where
    // the sensitive field was.
    private static async Task AssertStoredPreviewIsRedacted(RunnerTestKit kit)
    {
        var stored = JsonDocument.Parse(Assert.Single(await kit.Db.AIConversations.ToListAsync()).MessagesJson).RootElement;
        var tools = stored.EnumerateArray()
            .Where(m => m.TryGetProperty("tools", out var t) && t.ValueKind == JsonValueKind.Array)
            .SelectMany(m => m.GetProperty("tools").EnumerateArray())
            .Where(t => t.GetProperty("name").GetString() == "execute_operation")
            .ToList();
        var preview = Assert.Single(tools).GetProperty("args").GetString();
        Assert.NotNull(preview);
        Assert.Contains(ToolTelemetry.RedactedMarker, preview);
        AssertNoCanary(preview, "the stored argument preview");
    }

    // One scripted round that calls execute_operation with `args`, then one that answers.
    private static ScriptedHttp ExecuteOperationThenAnswer(string args) => new(
        RunnerTestKit.Sse(
            JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new { delta = new { tool_calls = new[] { new { index = 0, id = "call_1", function = new { name = "execute_operation", arguments = args } } } } },
                },
            }),
            """{"choices":[{"delta":{},"finish_reason":"tool_calls"}]}""",
            "[DONE]"),
        RunnerTestKit.Sse("""{"choices":[{"delta":{"content":"Done."},"finish_reason":"stop"}]}""", "[DONE]"));

    // The model, approved to run execute_operation, sends a self-API secret write carrying the canary: the executor
    // refuses it, and the tool_start event, the tool_result event, the audit row, the persisted ToolCallsJson and
    // ToolRunRecord and the next model request (the replayed call) each exist and name the call — without the canary.
    [Theory]
    [MemberData(nameof(RefusedSelfApiWrites))]
    public async Task Chat_turn_a_refused_self_api_secret_write_is_recorded_without_the_canary(
        string api, string operationId, string method, string path, string args)
    {
        using var rest = SelfApiRig(api, operationId, method, path);
        var d = new NocaPhase0RegressionTests.DispatchRig(new ExecuteOperationHandler(rest.Executor()));
        await using var kit = new RunnerTestKit(ExecuteOperationThenAnswer(args), tools: (_, _) => (d.Registry, d.Dispatcher));

        await kit.RunApprovedAsync("execute_operation");

        // Refused by the executor, nothing sent, nothing decrypted.
        Assert.Equal(0, rest.Http.Calls);
        Assert.Equal(0, rest.Protector.Decrypts);
        Assert.Contains("rest.executor.screen_refused", rest.Logs.All());
        AssertNoCanary(rest.Logs.All(), "executor log lines");
        Assert.Empty(kit.Sink.Confirmations);

        // tool_start: the call, its operation and its redacted field.
        var start = Assert.Single(kit.Sink.ToolStarts);
        Assert.Equal("execute_operation", start.Name);
        Assert.Contains(operationId, start.Args);
        Assert.Contains(ToolTelemetry.RedactedMarker, start.Args);
        AssertNoCanary(start.Args, "the tool_start event");
        // tool_result: the refusal.
        var end = Assert.Single(kit.Sink.ToolResultEvents);
        Assert.Equal("execute_operation", end.Name);
        Assert.Contains(ToolCallRefusal.ScreenRefused, end.Result);
        Assert.Contains("secret_field", end.Result);
        AssertNoCanary(end.Result, "the tool_result event");

        // The next model request: the replayed call (redacted) and the refusal.
        Assert.Equal(2, kit.Http.Calls);
        var toModel = kit.Http.Requests[1];
        Assert.Contains("execute_operation", toModel);
        Assert.Contains(operationId, toModel);
        Assert.Contains(ToolTelemetry.RedactedMarker, toModel);
        Assert.Contains("secret_field", toModel);
        AssertNoCanary(toModel, "the second model request");

        // The audit row of the mutating call.
        var row = Assert.Single(d.Audit.Rows);
        Assert.Contains("execute_operation", row);
        Assert.Contains(operationId, row);
        Assert.Contains(ToolTelemetry.RedactedMarker, row);
        AssertNoCanary(row, "the audit row");

        // What the turn persists.
        var turn = await kit.StoredTurnAsync();
        Assert.Equal(1, turn.ToolCallCount);
        Assert.Contains("execute_operation", turn.ToolCallsJson);
        Assert.Contains(ToolTelemetry.RedactedMarker, turn.ToolCallsJson);
        AssertNoCanary(turn.ToolCallsJson, "the persisted ToolCallsJson");
        var conversation = Assert.Single(await kit.Db.AIConversations.ToListAsync());
        Assert.Contains("execute_operation", conversation.MessagesJson);
        AssertNoCanary(conversation.MessagesJson, "the persisted conversation (ToolRunRecord)");
        await AssertStoredPreviewIsRedacted(kit);

        Assert.Contains("tool.execute_operation", d.Trace.All());
        AssertNoCanary(d.Trace.All(), "trace events");
        AssertNoCanary(d.Logs.All(), "dispatcher log lines");
        AssertNoCanary(string.Join("\n", kit.Log.Entries.Select(e => e.Message + e.Exception)), "runner log lines");
    }

    // The same call before the user approved execute_operation: the turn pauses on a confirmation_required event that
    // names the call with the field redacted; nothing runs and nothing persisted carries the canary.
    [Theory]
    [MemberData(nameof(RefusedSelfApiWrites))]
    public async Task Chat_turn_a_self_api_secret_write_awaiting_confirmation_shows_no_canary(
        string api, string operationId, string method, string path, string args)
    {
        using var rest = SelfApiRig(api, operationId, method, path);
        var d = new NocaPhase0RegressionTests.DispatchRig(new ExecuteOperationHandler(rest.Executor()));
        await using var kit = new RunnerTestKit(ExecuteOperationThenAnswer(args), tools: (_, _) => (d.Registry, d.Dispatcher));

        await kit.RunAsync();

        var confirmation = Assert.Single(kit.Sink.Confirmations);
        Assert.Equal("execute_operation", confirmation.Name);
        Assert.Equal(nashira_backend.Services.Ai.Permissions.PermissionClassifier.TierSingleConfirm, confirmation.Tier);
        Assert.Contains(operationId, confirmation.Args);
        Assert.Contains(ToolTelemetry.RedactedMarker, confirmation.Args);
        AssertNoCanary(confirmation.Args, "the confirmation_required event");
        Assert.Empty(kit.Sink.ToolStarts);
        Assert.Equal(0, rest.Http.Calls);
        Assert.Equal(1, kit.Http.Calls);
        Assert.Empty(d.Audit.Rows);

        var turn = await kit.StoredTurnAsync();
        Assert.Equal(AgentTurn.StatusAwaitingConfirmation, turn.Status);
        AssertNoCanary(turn.ToolCallsJson, "the persisted ToolCallsJson");
        foreach (var conversation in await kit.Db.AIConversations.ToListAsync())
            AssertNoCanary(conversation.MessagesJson, "the persisted conversation");
        AssertNoCanary(d.Trace.All(), "trace events");
        AssertNoCanary(d.Logs.All(), "dispatcher log lines");
        AssertNoCanary(string.Join("\n", kit.Log.Entries.Select(e => e.Message + e.Exception)), "runner log lines");
    }

    // The replayed call: execute_operation and human_only calls go back to the model redacted; others as made.
    [Fact]
    public void Replayed_execute_operation_arguments_are_redacted()
    {
        var args = JsonOf($$$"""{"operation_id":"governance_createSecret","body":{"name":"noca-x","value":"{{{Canary}}}"}}""");
        var replayed = AgentConversationRunner.ReplayedCall(new() { Id = "c1", Name = "execute_operation", Arguments = args });
        Assert.Equal("c1", replayed.Id);
        Assert.Contains("governance_createSecret", replayed.Arguments.GetRawText());
        Assert.Contains(ToolTelemetry.RedactedMarker, replayed.Arguments.GetRawText());
        AssertNoCanary(replayed.Arguments.GetRawText(), "the replayed execute_operation call");

        var other = AgentConversationRunner.ReplayedCall(new() { Id = "c2", Name = "list_devices", Arguments = JsonOf("""{"q":"edge"}""") });
        Assert.Equal("""{"q":"edge"}""", other.Arguments.GetRawText());
    }

    // ═══ M3. a REST response cut at the read cap through an echoed credential ═══

    private const string Words = "violet harbor lantern quietly";
    private const string QuotedWords = "violet \"harbor\" lantern quietly";

    // A rig whose spec authenticates with a stored secret of ordinary words (not token-shaped: nothing about its
    // start, once cut, looks like material) in a custom header.
    private static RestRig WordsRig(string secret)
    {
        var rig = new RestRig(baseUrl: "https://203.0.113.20", authType: "token",
            authConfig: """{"value":"${secret:secret:noca-words:value}","header":"X-Noca-Key","prefix":""}""");
        rig.Db.Secrets.Add(new Secret { SecretId = Guid.NewGuid(), Name = "noca-words", EncryptedValue = Encoding.UTF8.GetBytes(secret) });
        rig.Db.SaveChanges();
        return rig;
    }

    // An upstream answer that echoes the credential once whole and once again across the read cap, cut `cutAt`
    // characters into it (ASCII throughout, so characters are bytes).
    private static string CutEcho(string secret, bool json, int cutAt)
    {
        var enc = json ? JsonEncodedText.Encode(secret).ToString() : secret;
        var head = (json ? "{\"note\":\"" : "") + "you sent " + enc + " then ";
        var padLength = ResultScreening.MaxResultChars - head.Length - cutAt;
        var pad = string.Concat(Enumerable.Repeat("lorem ", padLength / 6 + 1))[..(padLength - 1)] + " ";
        return head + pad + enc + " and more text" + (json ? "\"}" : "");
    }

    public static TheoryData<string, bool, int> CutThroughEcho() => new()
    {
        { Words, true, 16 },      // "violet harbor la|ntern"
        { Words, true, 7 },       // "violet |harbor": a whole word and the space
        { Words, true, 1 },       // "v|iolet"
        { Words, false, 16 },
        { Words, false, 22 },     // "violet harbor lantern |quietly"
        { QuotedWords, true, 12 },  // inside the escaped quote: "violet "ha|rbor"
        { QuotedWords, true, 9 },   // "violet \u0|022"
        { QuotedWords, false, 11 },
    };

    private static void AssertNoPartOf(string secret, string text, string where)
    {
        foreach (var form in new[] { secret, JsonEncodedText.Encode(secret).ToString(), SecretRedactor.JsonEscaped(secret) })
            for (var k = 4; k <= form.Length; k++)
                Assert.False(text.Contains(form[..k], StringComparison.Ordinal), $"'{form[..k]}' survived in {where}: …{text[^Math.Min(200, text.Length)..]}");
        Assert.DoesNotContain("violet", text);
    }

    [Theory]
    [MemberData(nameof(CutThroughEcho))]
    public async Task Rest_a_cut_through_an_echoed_credential_leaves_no_part_of_it_in_the_operation_result(string secret, bool json, int cutAt)
    {
        using var rig = WordsRig(secret);
        rig.Http.Reply = _ => CutEcho(secret, json, cutAt);
        rig.Http.ReplyMediaType = json ? "application/json" : "text/plain";

        var output = await new ExecuteOperationHandler(rig.Executor()).ExecuteAsync(JsonOf("""{"operation_id":"noca_get"}"""), default);
        var text = output.GetRawText();

        // Sent, with the credential; cut and marked; the whole echo masked (positive controls).
        Assert.Equal(1, rig.Http.Calls);
        Assert.Equal(secret, rig.Http.LastHeaders["X-Noca-Key"]);
        Assert.True(output.GetProperty("success").GetBoolean(), text);
        Assert.True(output.GetProperty("truncated").GetBoolean());
        Assert.Contains(SecretRedactor.Mask, text);
        Assert.Contains("lorem lorem", text);
        Assert.Contains(RestOperationExecutor.TruncatedMarker, output.GetProperty("body").GetProperty("raw").GetString());
        AssertNoPartOf(secret, text, "the operation result");
        AssertNoPartOf(secret, rig.Logs.All(), "executor log lines");
    }

    [Theory]
    [MemberData(nameof(CutThroughEcho))]
    public async Task Rest_a_cut_through_an_echoed_credential_leaves_no_part_of_it_in_the_workflow_step(string secret, bool json, int cutAt)
    {
        using var rig = WordsRig(secret);
        rig.Http.Reply = _ => CutEcho(secret, json, cutAt);
        rig.Http.ReplyMediaType = json ? "application/json" : "text/plain";
        var handler = new RestCallSnippetHandler(rig.Executor(), new RedirectRefusalMappingTests.AllowAllGuard(), rig.Secrets, rig.Http);

        var step = await handler.ExecuteAsync(Step("rest_call", """{"operation_id":"noca_get"}"""), default);
        var all = step.Output.GetRawText() + "\n" + step.Logs + "\n" + step.Error;

        Assert.True(step.Success, step.Error);
        Assert.Equal(1, rig.Http.Calls);
        Assert.Contains(SecretRedactor.Mask, all);
        Assert.Contains("lorem lorem", all);
        Assert.EndsWith(RestOperationExecutor.TruncatedMarker, step.Output.GetProperty("body").GetProperty("raw").GetString());
        AssertNoPartOf(secret, all, "the rest_call step result");
        AssertNoPartOf(secret, rig.Logs.All(), "executor log lines");
    }

    [Fact]
    public void Redact_cut_masks_whole_echoes_and_drops_a_started_one_at_the_end()
    {
        string[] secrets = [Words];
        Assert.Equal("a [redacted] b ", SecretRedactor.RedactCut("a " + Words + " b violet harb", secrets));
        Assert.Equal("a ", SecretRedactor.RedactCut("a v", secrets));
        // Encoded forms: percent-encoded and JSON-escaped (both escapers), whole and started.
        Assert.Equal("x [redacted] y ", SecretRedactor.RedactCut("x " + Uri.EscapeDataString(Words) + " y violet%20har", secrets));
        Assert.Equal("x [redacted] y ", SecretRedactor.RedactCut(
            "x " + JsonEncodedText.Encode(QuotedWords) + " y violet \\u0022ha", [QuotedWords]));
        Assert.Equal("x [redacted] y ", SecretRedactor.RedactCut(
            "x " + SecretRedactor.JsonEscaped(QuotedWords) + " y violet \\\"ha", [QuotedWords]));
        // Nothing started at the end: unchanged. A secret below the substring minimum is not looked for.
        Assert.Equal("a violet b", SecretRedactor.TrimPartialEcho("a violet b", secrets));
        Assert.Equal("ab", SecretRedactor.TrimPartialEcho("ab", ["abc"]));
        // The complete value at the end is not a "start" (it is masked by the first step instead).
        Assert.Equal("a " + Words, SecretRedactor.TrimPartialEcho("a " + Words, secrets));
    }

    // ═══ S1. a foreign URL refused before a literal-origin base URL's references are resolved ═══

    [Theory]
    [InlineData("https://203.0.113.20/t/${secret:secret:noca-canary:value}", "https://203.0.113.20")]
    [InlineData("https://203.0.113.20:8443?key=${secret:secret:noca-canary:value}", "https://203.0.113.20:8443")]
    [InlineData("http://localhost:8080/api", "http://localhost:8080")]
    [InlineData("https://${secret:secret:noca-host:value}/t", null)]
    [InlineData("https://203.0.113.${secret:secret:noca-octet:value}/t", null)]
    [InlineData("https://user:${secret:secret:noca-canary:value}@203.0.113.20/t", null)]
    [InlineData("https://203.0.113.20:${secret:secret:noca-port:value}/t", null)]
    [InlineData("https://203.0.113.20\\${secret:secret:noca-canary:value}", "https://203.0.113.20")]
    [InlineData("not a url", null)]
    public void Literal_origin_is_the_scheme_and_authority_only_when_they_hold_no_reference(string url, string? origin) =>
        Assert.Equal(origin, RestOperationExecutor.LiteralOrigin(url));

    // A host that is itself a reference: the destination is known only once resolved, so the foreign-URL refusal
    // still follows resolution (the reference is decrypted), and still nothing is sent.
    [Fact]
    public async Task Rest_a_templated_host_is_checked_for_foreign_urls_after_resolution_and_nothing_is_sent()
    {
        using var rig = new RestRig(baseUrl: "https://${secret:secret:noca-host:value}/t", authType: "none", authConfig: "{}");
        rig.Db.Secrets.Add(new Secret { SecretId = Guid.NewGuid(), Name = "noca-host", EncryptedValue = Encoding.UTF8.GetBytes("203.0.113.20") });
        rig.Db.SaveChanges();

        var result = await rig.Executor().ExecuteAsync("noca_post", JsonOf("""{"id":"1"}"""), JsonOf("{}"),
            JsonOf("""{"name":"x","callback":"https://198.51.100.9/hook"}"""), default);

        Assert.Equal(ToolCallRefusal.ScreenRefused, result.ErrorCode);
        Assert.Contains("foreign_host", result.Error);
        Assert.Equal(0, rig.Http.Calls);
        Assert.Equal(1, rig.Protector.Decrypts);

        // The same host in the arguments is not foreign (positive control): sent.
        var ok = await rig.Executor().ExecuteAsync("noca_post", JsonOf("""{"id":"1"}"""), JsonOf("{}"),
            JsonOf("""{"name":"x","callback":"https://203.0.113.20/hook"}"""), default);
        Assert.True(ok.Success, ok.Error);
        Assert.Equal(1, rig.Http.Calls);
        Assert.StartsWith("https://203.0.113.20/t/echo/1", rig.Http.LastUri);
    }
}
