using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Conversation;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.RestExecutor;
using nashira_backend.Services.Ai.Tools;
using nashira_backend.Services.Ai.Tools.Handlers;
using nashira_backend.Services.Engine;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Integration;
using nashira_backend.Services.Worker;
using nashira_backend.Services.Worker.Handlers;
using nashira_backend.Services.Workflow;
using IntegrationEntity = nashira_backend.Data.Models.Integration;
using Kit = nashira_backend.Tests.Security.Integrations.EnforcementTestKit;
using Mapping = nashira_backend.Tests.RedirectRefusalMappingTests;
using World = nashira_backend.Tests.Security.Integrations.ReloadVisibilityTests;

namespace nashira_backend.Tests.Security.Integrations;

// What a hub REST call runs and what comes back of it, with the real gate and executor: the operation that runs is the
// one the gate checked (a spec edited between the check and the call is refused before anything is read or sent), an
// operation that became hub-bound is never run past the gate, a body is read only up to the result cap and keeps no part
// of a secret the cap cuts through, a workflow step that withholds its output still reports the gate's refusal code, and
// secret material in a result is redacted before any sink sees it.
public class HubExecutionBindingTests
{
    private static readonly Guid Low = World.Low;
    private static readonly JsonElement Empty = World.EmptyObject;
    private static readonly JsonElement Null = World.JsonNull;

    // ── the operation that runs is the one the gate checked ─────────────────

    private static void Edit(World.ApiWorld world, string edit)
    {
        switch (edit)
        {
            case "none": break;
            case "method": world.Index.Replace("get_status", "DELETE", "/status"); break;
            case "path": world.Index.Replace("get_status", "GET", "/status/admin"); break;
            default: throw new ArgumentOutOfRangeException(nameof(edit));
        }
    }

    [Theory]
    [InlineData("none")]
    [InlineData("method")]
    [InlineData("path")]
    public async Task A_chat_call_runs_only_the_operation_the_gate_checked(string edit)
    {
        var world = await World.ApiWorldAsync();
        await using var _db = world.Db;
        var (secrets, http, auth) = (new World.CountingSecrets(), new World.OkHttp(), new World.CountingAuth());
        var gate = new World.FlippingGate(World.RealGate(world.Db, world.Me, world.Index)) { AfterEvaluate = () => Edit(world, edit) };
        var handler = new ExecuteOperationHandler(World.Executor(world.Db, world.Me, world.Index, secrets, http, auth));

        var output = await World.Dispatcher(world.Db, world.Me, handler, gate)
            .DispatchAsync("execute_operation", JsonSerializer.SerializeToElement(new { operation_id = "get_status" }), default);

        Assert.Equal(1, gate.Flipped);
        if (edit == "none")
        {
            Assert.True(output.Success, output.Result.GetRawText());
            Assert.Equal(1, http.Requests);
            return;
        }
        Assert.False(output.Success);
        Assert.Equal(ToolCallRefusal.ManifestMismatch, output.Result.GetProperty("error_code").GetString());
        Assert.Equal(ToolCallRefusal.Message(ToolCallRefusal.ManifestMismatch), output.Result.GetProperty("error").GetString());
        // Nothing was sent, and no credential or secret was read for it.
        Assert.Equal(0, http.Requests);
        Assert.Equal(0, auth.Calls);
        Assert.Equal(0, secrets.Calls);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("method")]
    [InlineData("path")]
    public async Task A_workflow_step_runs_only_the_operation_the_gate_checked(string edit)
    {
        var world = await World.ApiWorldAsync();
        await using var _db = world.Db;
        var (secrets, http, auth) = (new World.CountingSecrets(), new World.OkHttp(), new World.CountingAuth());
        var gate = new World.FlippingGate(World.RealGate(world.Db, world.Me, world.Index)) { AfterEvaluate = () => Edit(world, edit) };
        var step = new RestCallSnippetHandler(World.Executor(world.Db, world.Me, world.Index, secrets, http, auth), new Mapping.AllowAllGuard(),
            secrets, http, gate);

        var result = await step.ExecuteAsync(World.Step("rest_call", new { operation_id = "get_status" }), default);

        Assert.Equal(1, gate.Flipped);
        if (edit == "none")
        {
            Assert.True(result.Success, result.Error);
            Assert.Equal(1, http.Requests);
            return;
        }
        Assert.False(result.Success);
        Assert.Equal(ToolCallRefusal.ManifestMismatch, result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.Equal(0, http.Requests);
        Assert.Equal(0, auth.Calls);
        Assert.Equal(0, secrets.Calls);
    }

    // ── an ungated run of an operation that is (now) on a hub integration ───

    private static async Task SetOriginAsync(World.ApiWorld world, string origin)
    {
        await using var db = world.Other();
        (await db.Integrations.SingleAsync(i => i.IntegrationId == Low)).Origin = origin;
        await db.SaveChangesAsync();
    }

    [Theory]
    [InlineData(ConnectionOrigin.Legacy)]
    [InlineData(ConnectionOrigin.Hub)]
    public async Task An_ungated_run_never_runs_an_operation_of_a_hub_integration(string origin)
    {
        var world = await World.ApiWorldAsync();
        await using var _db = world.Db;
        await SetOriginAsync(world, origin);
        var empty = await World.ApiWorldAsync(withIntegration: false);
        await using var _empty = empty.Db;
        var unknown = await World.Executor(empty.Db, empty.Me, empty.Index, new(), new(), new())
            .ExecuteAsync("get_status", Empty, Empty, Null, default);
        var (secrets, http, auth) = (new World.CountingSecrets(), new World.OkHttp(), new World.CountingAuth());

        var result = await World.Executor(world.Db, world.Me, world.Index, secrets, http, auth).ExecuteAsync("get_status", Empty, Empty, Null, default);

        if (origin == ConnectionOrigin.Legacy)
        {
            Assert.True(result.Success, result.Error);
            Assert.Equal(1, http.Requests);
            return;
        }
        Assert.Equal(unknown.Error, result.Error);
        Assert.Equal(unknown.ErrorCode, result.ErrorCode);
        Assert.Equal(unknown.TargetMissing, result.TargetMissing);
        Assert.Equal(0, http.Requests);
        Assert.Equal(0, auth.Calls);
    }

    // The integration is legacy when the workflow step asks the gate (so the step runs ungated), and becomes a hub
    // integration immediately before the executor reads it: the step is answered as for an operation that does not
    // exist, and nothing is sent.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_workflow_step_resolved_as_legacy_does_not_run_once_the_integration_is_on_the_hub(bool change)
    {
        var world = await World.ApiWorldAsync();
        await using var _db = world.Db;
        await SetOriginAsync(world, ConnectionOrigin.Legacy);
        var empty = await World.ApiWorldAsync(withIntegration: false);
        await using var _empty = empty.Db;
        RestCallSnippetHandler StepFor(World.ApiWorld w, World.CountingSecrets s, World.OkHttp h, World.CountingAuth a) =>
            new(World.Executor(w.Db, w.Me, w.Index, s, h, a), new Mapping.AllowAllGuard(), s, h, World.RealGate(w.Db, w.Me, w.Index));
        var request = World.Step("rest_call", new { operation_id = "get_status" });
        var unknown = await StepFor(empty, new(), new(), new()).ExecuteAsync(request, default);
        // The executor's full read of the integration is the step's last opening of Integrations (measured unchanged).
        var before = world.Db.Opened<IntegrationEntity>();
        Assert.True((await StepFor(world, new(), new(), new()).ExecuteAsync(request, default)).Success);
        var last = world.Db.Opened<IntegrationEntity>() - before;
        world.Db.Watch = typeof(IntegrationEntity);
        world.Db.At = world.Db.Opened<IntegrationEntity>() + last;
        world.Db.Then = () => { if (change) SetOriginAsync(world, ConnectionOrigin.Hub).GetAwaiter().GetResult(); };
        var (secrets, http, auth) = (new World.CountingSecrets(), new World.OkHttp(), new World.CountingAuth());

        var result = await StepFor(world, secrets, http, auth).ExecuteAsync(request, default);

        Assert.True(world.Db.Fired);
        if (!change)
        {
            Assert.True(result.Success, result.Error);
            Assert.Equal(1, http.Requests);
            return;
        }
        World.SameAnswer(unknown, result);
        Assert.Equal(0, http.Requests);
        Assert.Equal(0, auth.Calls);
    }

    // ── the result cap applies while the body is read ──────────────────────

    private const int Cap = ResultScreening.MaxResultChars;
    private const string Words = "lorem ipsum dolor sit amet ";

    // n characters of lowercase words ending in a space: no digit, so no four characters of a secret below turn up in it
    // by chance.
    private static string Prose(int n)
    {
        var sb = new StringBuilder(n + Words.Length);
        while (sb.Length < n) sb.Append(Words);
        return sb.ToString(0, n - 1) + " ";
    }

    // A body, counting every byte read of it.
    private sealed class Counted(byte[] bytes) : Stream
    {
        public long BytesRead;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => BytesRead; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            count = (int)Math.Min(count, bytes.Length - BytesRead);
            Array.Copy(bytes, BytesRead, buffer, offset, count);
            BytesRead += count;
            return count;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // Answers every request with these bytes, as this media type; keeps each response's body to count what was read.
    private sealed class BodyHttp(byte[] bytes, string? media) : IHttpClientFactory
    {
        public readonly List<Counted> Bodies = [];
        public BodyHttp(string body, string? media) : this(Encoding.UTF8.GetBytes(body), media) { }
        public HttpClient CreateClient(string name) => new(new Handler(this));
        private sealed class Handler(BodyHttp owner) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var body = new Counted(owner.Bytes);
                lock (owner.Bodies) owner.Bodies.Add(body);
                var content = new StreamContent(body);
                if (owner.Media is not null) content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(owner.Media);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }
        }
        private byte[] Bytes => bytes;
        private string? Media => media;
    }

    private static RestOperationExecutor Executor(World.ApiWorld world, IHttpClientFactory http) =>
        new(world.Db, world.Index, new World.CountingSecrets(), new Mapping.AllowAllGuard(), world.Me, http,
            new World.CountingAuth(), new ConfigurationBuilder().Build(), NullLogger<RestOperationExecutor>.Instance);

    [Fact]
    public async Task A_large_body_is_read_only_up_to_the_result_cap_and_marked_truncated()
    {
        var world = await World.ApiWorldAsync();
        await using var _db = world.Db;
        // Benign text far larger than the cap (4 MiB).
        var text = Prose(4 * 1024 * 1024);
        var http = new BodyHttp(text, "text/plain");

        var result = await Executor(world, http).ExecuteGatedAsync(World.Checked(world), "get_status", Empty, Empty, Null, null, default);

        Assert.True(result.Success, result.Error);
        // At most the cap and one byte more (to know there is more) was read of the 4 MiB.
        Assert.InRange(Assert.Single(http.Bodies).BytesRead, Cap, Cap + 1);
        Assert.True(result.Truncated);
        var raw = result.Body.GetProperty("raw").GetString()!;
        Assert.EndsWith(RestOperationExecutor.TruncatedMarker, raw);
        // Kept whole up to the last word the cut did not reach into.
        var cut = text[..Cap];
        Assert.Equal(cut[..(cut.LastIndexOf(' ') + 1)] + RestOperationExecutor.TruncatedMarker, raw);
        Assert.True(raw.Length > Cap - Words.Length);
        Assert.True(ExecuteOperationHandler.Output(result).GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task A_body_within_the_cap_is_read_whole_and_parsed()
    {
        var world = await World.ApiWorldAsync();
        await using var _db = world.Db;
        var http = new World.OkHttp();

        var result = await World.Executor(world.Db, world.Me, world.Index, new(), http, new())
            .ExecuteGatedAsync(World.Checked(world), "get_status", Empty, Empty, Null, null, default);

        Assert.True(result.Success, result.Error);
        Assert.False(result.Truncated);
        Assert.True(result.Body.GetProperty("ok").GetBoolean());
        Assert.False(ExecuteOperationHandler.Output(result).TryGetProperty("truncated", out _));
    }

    // ── a body cut at the cap keeps no part of a secret ────────────────────

    // Built at run time: a punctuated value that only its field name marks as a secret (no character the default JSON
    // encoder escapes, so a fragment would show as written).
    private static readonly string Spiky = string.Concat("Tq2!Lz6#", "Yp9X-c3V", "b7?Hm5Jd", "1Gs0Fa*R");

    // A body with a 32-character secret placed so that exactly `inside` of its characters fall inside the cap (32: it
    // ends exactly at the cap), with far more after it. ASCII, so characters are bytes. Kept: how much of the body the
    // cut-back keeps (everything before the secret, or before the open value of its secret-named field).
    private static (string Body, string Media, string Secret, int Kept) CutBody(string kind, int inside)
    {
        var after = Prose(64 * 1024);
        var (head, secret, tail) = kind switch
        {
            "cut-text-token" => ("", Opaque, " " + after),
            "cut-text-password" => ("upstream said {\"password\": \"", Spiky, "\"} " + after),
            "cut-json-access_token" => ("\",\"access_token\":\"", Opaque, "\",\"after\":\"" + after + "\"}"),
            "cut-json-client_secret" => ("\",\"client_secret\":\"", Opaque, "\",\"after\":\"" + after + "\"}"),
            "cut-json-password" => ("\",\"password\":\"", Spiky, "\",\"after\":\"" + after + "\"}"),
            "cut-json-credentials" => ("\",\"credentials\":{\"user\":\"svc\",\"note\":\"", Spiky, "\"},\"after\":\"" + after + "\"}"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        var json = kind.StartsWith("cut-json", StringComparison.Ordinal);
        var open = json ? "{\"status\":\"all good\",\"note\":\"" : "all good ";
        var body = open + Prose(Cap - inside - open.Length - head.Length) + head + secret + tail;
        Assert.Equal(Cap - inside, body.IndexOf(secret, StringComparison.Ordinal));
        var kept = kind switch
        {
            "cut-text-token" => Cap - inside,
            // Up to the open value's opening quote.
            "cut-text-password" or "cut-json-access_token" or "cut-json-client_secret" or "cut-json-password" => Cap - inside - 1,
            // Up to the open object value of "credentials".
            _ => body.IndexOf("\"credentials\":", StringComparison.Ordinal) + "\"credentials\":".Length,
        };
        return (body, json ? "application/json" : "text/plain", secret, kept);
    }

    public static TheoryData<string, int> Cuts()
    {
        var data = new TheoryData<string, int>();
        foreach (var kind in new[] { "cut-text-token", "cut-text-password", "cut-json-access_token", "cut-json-client_secret", "cut-json-password", "cut-json-credentials" })
            foreach (var inside in new[] { 1, 2, 3, 8, 16, 31, 32 })
                data.Add(kind, inside);
        return data;
    }

    // Everything a hub REST result reaches, for one body: the chat result (what the model reads, fenced), the event
    // stream, the stored telemetry preview, and a workflow step's output (redact_output=false), each with the real gate,
    // executor and screening.
    private sealed record Sinks(JsonElement Chat, string Model, string Events, string Stored, JsonElement Step, string StepText, BodyHttp Http);

    private static async Task<Sinks> RunEverywhereAsync(World.ApiWorld world, BodyHttp http)
    {
        var output = await World.Dispatcher(world.Db, world.Me, new ExecuteOperationHandler(Executor(world, http)), World.RealGate(world.Db, world.Me, world.Index))
            .DispatchAsync("execute_operation", JsonSerializer.SerializeToElement(new { operation_id = "get_status" }), default);
        Assert.True(output.Success, output.Result.GetRawText());
        using var events = new MemoryStream();
        await new SseAgentEventSink(events).ToolResultAsync("execute_operation", output, default);
        var stored = ToolTelemetry.Serialize([new ToolTelemetryEntry("execute_operation", Empty, output.Success, output.Result, 1)]);
        var step = await RunStepAsync(world, world.Me, http, redact: false);
        Assert.Null(step.ErrorCode);
        Assert.NotNull(step.Output);
        return new Sinks(output.Result, ResultScreening.Fence(output.Result.GetRawText(), output.UntrustedWarning), Encoding.UTF8.GetString(events.ToArray()),
            stored, JsonDocument.Parse(step.Output!).RootElement.Clone(), step.Output!, http);
    }

    // The kept text of a cut body (the first "raw" field at any depth).
    private static string Raw(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.Object)
            foreach (var p in e.EnumerateObject())
            {
                if (p.Name == "raw" && p.Value.ValueKind == JsonValueKind.String) return p.Value.GetString()!;
                if (Raw(p.Value) is { Length: > 0 } inner) return inner;
            }
        if (e.ValueKind == JsonValueKind.Array)
            foreach (var v in e.EnumerateArray())
                if (Raw(v) is { Length: > 0 } inner) return inner;
        return string.Empty;
    }

    // The kept text of the result in an event stream (each data frame decoded).
    private static string SseRaw(string events)
    {
        foreach (var line in events.Split('\n'))
            if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                using var frame = JsonDocument.Parse(line["data: ".Length..]);
                if (Raw(frame.RootElement) is { Length: > 0 } raw) return raw;
            }
        return string.Empty;
    }

    private static void NoFragment(string text, string secret)
    {
        for (var i = 0; i + 4 <= secret.Length; i++)
            Assert.DoesNotContain(secret.Substring(i, 4), text);
    }

    [Theory]
    [MemberData(nameof(Cuts))]
    public async Task A_secret_the_cap_cuts_through_leaves_no_fragment_in_any_sink(string kind, int inside)
    {
        var world = await World.ApiWorldAsync();
        await using var _db = world.Db;
        var (body, media, secret, kept) = CutBody(kind, inside);
        Assert.True(body.Length > Cap + 60_000);

        var seen = await RunEverywhereAsync(world, new BodyHttp(body, media));

        // Two calls (chat and workflow), each read only up to the cap and one byte more.
        Assert.Equal(2, seen.Http.Bodies.Count);
        Assert.All(seen.Http.Bodies, b => Assert.InRange(b.BytesRead, Cap, Cap + 1));
        // Exactly what the cut-back keeps, in the decoded chat result, event stream frame and workflow output: nothing of
        // the secret, not even its first character (a cut of 1, 2 or 3 characters included).
        var expected = body[..kept] + RestOperationExecutor.TruncatedMarker;
        Assert.Equal(expected, Raw(seen.Chat));
        Assert.Equal(expected, SseRaw(seen.Events));
        Assert.Equal(expected, Raw(seen.Step));
        foreach (var text in new[] { seen.Chat.GetRawText(), seen.Events, seen.StepText })
            NoFragment(text, secret);
        // Downstream only: the stored preview (4,000 characters) and the model's fence end before the cut, so these two
        // cannot show the boundary; the fixtures below with a secret early in a cut body cover what they show.
        NoFragment(seen.Stored, secret);
        NoFragment(seen.Model, secret);
        Assert.True(seen.Chat.GetProperty("truncated").GetBoolean());
        foreach (var result in new[] { seen.Chat, seen.Step })
        {
            var raw = Raw(result);
            Assert.EndsWith(RestOperationExecutor.TruncatedMarker, raw);
            NoFragment(raw, secret);
            // What came before the secret is kept: the call completed and was cut, not withheld.
            Assert.Contains("all good", raw);
            Assert.True(raw.Length > Cap - 200, $"kept {raw.Length}");
        }
    }

    // ── what screening strips cannot hide a token's start from the cut ─────

    // A token whose first 16 characters end right before a character screening strips (a carriage return, a zero-width
    // space, a byte-order mark), placed so that character is the last byte kept. Screening removes it, so the cut-back
    // must judge the text without it: the 16 characters are an unfinished token. In text, in a JSON string raw, and in
    // a JSON string escaped. Complete: the same text in a body under the cap (ordinary screening joins and redacts it).
    public static TheoryData<string, bool> Splits()
    {
        var data = new TheoryData<string, bool>();
        foreach (var kind in new[] { "split-text-cr", "split-text-zwsp", "split-text-bom", "split-jsonesc-cr", "split-jsonesc-zwsp", "split-jsonraw-zwsp" })
            foreach (var complete in new[] { false, true })
                data.Add(kind, complete);
        return data;
    }

    private static (byte[] Body, string Media, string Kept) SplitBody(string kind, bool complete)
    {
        var json = kind.StartsWith("split-json", StringComparison.Ordinal);
        var sep = kind switch
        {
            "split-text-cr" => "\r",
            "split-text-zwsp" or "split-jsonraw-zwsp" => "\u200B",
            "split-text-bom" => "\uFEFF",
            "split-jsonesc-cr" => "\\r",
            "split-jsonesc-zwsp" => "\\u200b",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        var open = json ? "{\"status\":\"all good\",\"note\":\"" : "all good ";
        var close = json ? "\"}" : "";
        var head = Opaque[..16] + sep;
        var pad = complete ? "lorem " : Prose(Cap - Encoding.UTF8.GetByteCount(open) - Encoding.UTF8.GetByteCount(head));
        var body = open + pad + head + Opaque[16..] + " " + (complete ? "more" : Prose(64 * 1024)) + close;
        var bytes = Encoding.UTF8.GetBytes(body);
        if (!complete) Assert.Equal(Cap, Encoding.UTF8.GetByteCount(open + pad + head));
        return (bytes, json ? "application/json" : "text/plain; charset=utf-8", open + pad);
    }

    [Theory]
    [MemberData(nameof(Splits))]
    public async Task A_token_split_by_a_character_screening_strips_leaves_no_fragment_at_the_cut(string kind, bool complete)
    {
        var world = await World.ApiWorldAsync();
        await using var _db = world.Db;
        var (body, media, kept) = SplitBody(kind, complete);

        var seen = await RunEverywhereAsync(world, new BodyHttp(body, media));

        foreach (var text in new[] { seen.Chat.GetRawText(), seen.Events, seen.StepText, seen.Stored, seen.Model })
            NoFragment(text, Opaque);
        if (complete)
        {
            // Under the cap: ordinary screening sees the whole token (the stripped character removed) and redacts it.
            Assert.False(seen.Chat.TryGetProperty("truncated", out _));
            Assert.Contains(ResultScreening.Redacted, seen.Chat.GetRawText());
            return;
        }
        var expected = kept + RestOperationExecutor.TruncatedMarker;
        Assert.Equal(expected, Raw(seen.Chat));
        Assert.Equal(expected, SseRaw(seen.Events));
        Assert.Equal(expected, Raw(seen.Step));
    }

    // A cut JSON body whose first string (well inside the stored preview and the model's fence) holds a token split by an
    // escaped character screening strips: the kept string is screened decoded, as the complete body's is, in every sink.
    [Theory]
    [InlineData("\\r", false)]
    [InlineData("\\r", true)]
    [InlineData("\\u200b", false)]
    [InlineData("\\u200b", true)]
    public async Task An_early_string_of_a_cut_body_is_screened_decoded_in_every_sink(string sep, bool complete)
    {
        var world = await World.ApiWorldAsync();
        await using var _db = world.Db;
        var body = "{\"status\":\"all good\",\"note\":\"see " + Opaque[..16] + sep + Opaque[16..] + " here\",\"pad\":\""
            + Prose(complete ? 100 : Cap + 50_000) + "\"}";

        var seen = await RunEverywhereAsync(world, new BodyHttp(body, "application/json"));

        Assert.Equal(!complete, seen.Chat.TryGetProperty("truncated", out _));
        Assert.True(seen.Stored.Length < Cap && seen.Model.Length > 0);
        foreach (var text in new[] { seen.Chat.GetRawText(), seen.Events, seen.StepText, seen.Stored, seen.Model })
        {
            NoFragment(text, Opaque);
            Assert.Contains("all good", text);
        }
        Assert.Contains(ResultScreening.Redacted, seen.Stored);
    }

    // A property name written entirely in escapes that spells a credential, early in a JSON body (inside the stored
    // preview and the model's fence), then a long benign field past the cap. Built at run time. The complete-body
    // screening writes such a name as a numbered marker; the cut body must too: neither the decoded name nor its escaped
    // spelling reaches any sink.
    private static string CredentialName => string.Concat("gh", "p_", Opaque);
    private static string EscapedName => string.Concat(CredentialName.Select(c => $"\\u{(int)c:x4}"));

    // Backslash runs collapsed, so an escaped spelling shows the same however many times a sink escaped it again.
    private static string Collapsed(string text) => System.Text.RegularExpressions.Regex.Replace(text, @"\\+", @"\");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_escaped_credential_property_name_reaches_no_sink(bool complete)
    {
        Assert.True(CredentialShapes.LooksLikeCredential(CredentialName));
        var world = await World.ApiWorldAsync();
        await using var _db = world.Db;
        var body = "{\"" + EscapedName + "\":\"ok\",\"status\":\"all good\",\"pad\":\"" + Prose(complete ? 100 : Cap + 50_000) + "\"}";

        var seen = await RunEverywhereAsync(world, new BodyHttp(body, "application/json"));

        Assert.Equal(!complete, seen.Chat.TryGetProperty("truncated", out _));
        foreach (var text in new[] { seen.Chat.GetRawText(), seen.Events, seen.StepText, seen.Stored, seen.Model })
        {
            var flat = Collapsed(text);
            Assert.DoesNotContain(EscapedName[..24], flat, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(EscapedName[24..48], flat, StringComparison.OrdinalIgnoreCase);
            NoFragment(text, Opaque);
            Assert.DoesNotContain(CredentialName[..6], text);
            Assert.Contains("all good", text);
        }
        // Written as the complete-body screening writes it.
        Assert.Contains(ResultScreening.Redacted + "#1", complete ? seen.Chat.GetRawText() : Raw(seen.Chat));
    }

    // ── a body whose root is a JSON string is read decoded ─────────────────

    // A JSON body that is a single string, with a credential written entirely in escapes near its start (inside the stored
    // preview and the model's fence), then benign prose past the cap. The complete body is parsed and its string screened
    // decoded; the cut body must be too: neither the escaped spelling nor the decoded credential reaches any sink.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_escaped_credential_in_a_root_json_string_reaches_no_sink(bool complete)
    {
        Assert.True(CredentialShapes.LooksLikeCredential(CredentialName));
        var world = await World.ApiWorldAsync();
        await using var _db = world.Db;
        var body = "\"all good, see " + EscapedName + " here " + Prose(complete ? 100 : Cap + 50_000) + "\"";

        var seen = await RunEverywhereAsync(world, new BodyHttp(body, "application/json"));

        Assert.Equal(!complete, seen.Chat.TryGetProperty("truncated", out _));
        Assert.True(seen.Stored.Length < Cap && seen.Model.Length > 0);
        foreach (var text in new[] { seen.Chat.GetRawText(), seen.Events, seen.StepText, seen.Stored, seen.Model })
        {
            var flat = Collapsed(text);
            Assert.DoesNotContain(EscapedName[..24], flat, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(EscapedName[24..48], flat, StringComparison.OrdinalIgnoreCase);
            NoFragment(text, Opaque);
            Assert.DoesNotContain(CredentialName[..6], text);
            Assert.Contains("all good", text);
        }
        Assert.Contains(ResultScreening.Redacted, seen.Stored);
        if (complete) return;
        // Cut, and kept up to the cut (not withheld), the same in the chat result, event stream and workflow output.
        var raw = Raw(seen.Chat);
        Assert.StartsWith("\"all good, see ", raw);
        Assert.Contains(ResultScreening.Redacted, raw);
        Assert.EndsWith(RestOperationExecutor.TruncatedMarker, raw);
        Assert.True(raw.Length > Cap - 200, $"kept {raw.Length}");
        Assert.Equal(raw, SseRaw(seen.Events));
        Assert.Equal(raw, Raw(seen.Step));
    }

    // A benign root string with an escape, cut through a word: read decoded and written again, it is kept exactly as it
    // was up to that word.
    [Fact]
    public async Task A_benign_root_json_string_cut_at_the_cap_is_kept_up_to_the_cut()
    {
        var world = await World.ApiWorldAsync();
        await using var _db = world.Db;
        var body = "\"all good\\nline two " + Prose(Cap + 50_000) + "\"";
        var cut = body[..Cap];

        var seen = await RunEverywhereAsync(world, new BodyHttp(body, "application/json"));

        var expected = cut[..(cut.LastIndexOf(' ') + 1)] + RestOperationExecutor.TruncatedMarker;
        Assert.Equal(expected, Raw(seen.Chat));
        Assert.Equal(expected, SseRaw(seen.Events));
        Assert.Equal(expected, Raw(seen.Step));
    }

    // ── a secret field written inside a string the cap cuts open ───────────

    // A long string holding an early "password": "<value>" pair written inside it (its quotes escaped), with prose after
    // it past the cap, so the cap cuts that same string open. Decoded, the pair is a secret-named field, which the
    // complete body's screening redacts; written back escaped, the screening that follows could not see it. In an object's
    // field and as the root string. The value is the punctuated fixture: only its field name marks it as a secret.
    [Theory]
    [InlineData("object", false)]
    [InlineData("object", true)]
    [InlineData("root", false)]
    [InlineData("root", true)]
    public async Task A_secret_field_written_inside_a_string_the_cap_cuts_open_reaches_no_sink(string at, bool complete)
    {
        var world = await World.ApiWorldAsync();
        await using var _db = world.Db;
        var text = "all good, upstream said {\\\"password\\\": \\\"" + Spiky + "\\\"} then " + Prose(complete ? 100 : Cap + 50_000);
        var body = at == "object" ? "{\"status\":\"ok\",\"note\":\"" + text + "\"}" : "\"" + text + "\"";

        var seen = await RunEverywhereAsync(world, new BodyHttp(body, "application/json"));

        Assert.Equal(!complete, seen.Chat.TryGetProperty("truncated", out _));
        Assert.True(seen.Stored.Length < Cap && seen.Model.Length > 0);
        foreach (var sink in new[] { seen.Chat.GetRawText(), seen.Events, seen.StepText, seen.Stored, seen.Model })
        {
            NoFragment(sink, Spiky);
            Assert.Contains("all good", sink);
        }
        Assert.Contains(ResultScreening.Redacted, seen.Stored);
        if (complete) return;
        // Cut, kept up to the cut, and the pair written as the complete body's screening writes it.
        var raw = Raw(seen.Chat);
        Assert.Contains("{\\\"password\\\": \\\"" + ResultScreening.Redacted + "\\\"} then ", raw);
        Assert.EndsWith(RestOperationExecutor.TruncatedMarker, raw);
        Assert.True(raw.Length > Cap - 200, $"kept {raw.Length}");
        Assert.Equal(raw, SseRaw(seen.Events));
        Assert.Equal(raw, Raw(seen.Step));
    }

    // Benign text cut through a word, through the same path: kept as it was up to that word.
    [Fact]
    public async Task A_benign_body_cut_at_the_cap_is_kept_up_to_the_cut()
    {
        var world = await World.ApiWorldAsync();
        await using var _db = world.Db;
        var text = "all good " + Prose(Cap + 50_000);

        var seen = await RunEverywhereAsync(world, new BodyHttp(text, "text/plain; charset=utf-8"));

        var cut = text[..Cap];
        var kept = cut[..(cut.LastIndexOf(' ') + 1)];
        Assert.Equal(kept + RestOperationExecutor.TruncatedMarker, Raw(seen.Chat));
        Assert.Equal(kept + RestOperationExecutor.TruncatedMarker, Raw(seen.Step));
    }

    // A cut through a multi-byte character: the half character is dropped, nothing is withheld.
    [Fact]
    public async Task A_cut_through_a_multibyte_character_drops_the_half_character()
    {
        var world = await World.ApiWorldAsync();
        await using var _db = world.Db;
        var sb = new StringBuilder("all good ");
        while (Encoding.UTF8.GetByteCount(sb.ToString()) < Cap + 1000) sb.Append("é€ ");
        var bytes = Encoding.UTF8.GetBytes(sb.ToString());
        var decodedAtCap = Encoding.UTF8.GetString(bytes, 0, Cap);
        // The cap falls inside a character.
        Assert.EndsWith("�", decodedAtCap);

        var seen = await RunEverywhereAsync(world, new BodyHttp(bytes, "text/plain; charset=utf-8"));

        var raw = Raw(seen.Chat);
        Assert.DoesNotContain("�", raw);
        Assert.Equal(decodedAtCap.TrimEnd('�') + RestOperationExecutor.TruncatedMarker, raw);
        Assert.Equal(raw, Raw(seen.Step));
    }

    // A cut body that is not text, or does not decode cleanly, cannot be cut back safely: withheld whole, marked.
    [Theory]
    [InlineData("cut-octet-stream")]
    [InlineData("cut-png")]
    [InlineData("cut-undecodable")]
    public async Task A_cut_body_that_is_not_clean_text_is_withheld_whole(string kind)
    {
        var world = await World.ApiWorldAsync();
        await using var _db = world.Db;
        var bytes = Encoding.UTF8.GetBytes("all good " + Prose(Cap + 50_000));
        if (kind == "cut-undecodable") bytes[20] = 0xFF;
        var media = kind switch { "cut-octet-stream" => "application/octet-stream", "cut-png" => "image/png", _ => "text/plain; charset=utf-8" };

        var seen = await RunEverywhereAsync(world, new BodyHttp(bytes, media));

        Assert.Equal(RestOperationExecutor.TruncatedMarker, Raw(seen.Chat));
        Assert.Equal(RestOperationExecutor.TruncatedMarker, Raw(seen.Step));
        Assert.True(seen.Chat.GetProperty("truncated").GetBoolean());
        Assert.DoesNotContain("lorem", seen.Events);
        Assert.DoesNotContain("lorem", seen.Stored);
    }

    // ── a withheld workflow step still reports the gate's refusal ──────────

    private sealed class Registry(ISnippetHandler handler) : ISnippetHandlerRegistry
    {
        public IReadOnlyCollection<string> KnownTypes => [handler.Type];
        public ISnippetHandler? Resolve(string type, IServiceProvider services) => handler;
    }

    private static Task<NodeExecution> RunWithheldStepAsync(World.ApiWorld world, ICurrentUser caller, World.OkHttp http) =>
        RunStepAsync(world, caller, http, redact: true);

    // One rest_call step through the outer workflow executor, with the real gate and executor.
    private static async Task<NodeExecution> RunStepAsync(World.ApiWorld world, ICurrentUser caller, IHttpClientFactory http, bool redact)
    {
        var snippet = new Snippet { SnippetId = Guid.NewGuid(), Name = "call", Type = Snippet.TypeRestCall, Idempotency = "idempotent", ChangesState = false };
        await using (var db = world.Other())
        {
            db.Snippets.Add(snippet);
            await db.SaveChangesAsync();
        }
        var executor = new RestOperationExecutor(world.Db, world.Index, new World.CountingSecrets(), new Mapping.AllowAllGuard(), caller, http,
            new World.CountingAuth(), new ConfigurationBuilder().Build(), NullLogger<RestOperationExecutor>.Instance);
        var handler = new RestCallSnippetHandler(executor, new Mapping.AllowAllGuard(), new World.CountingSecrets(), http, World.RealGate(world.Db, caller, world.Index));
        await using var services = new ServiceCollection().BuildServiceProvider();
        var nodes = new SnippetNodeExecutor(world.Db, new Registry(handler), services,
            new VariableResolver(NullLogger<VariableResolver>.Instance), new WorkflowExecutionScope(), NullLogger<SnippetNodeExecutor>.Instance);
        var config = JsonSerializer.SerializeToElement(new[]
        {
            new { id = "step", snippet_id = snippet.SnippetId, config_overrides = new { operation_id = "get_status", redact_output = redact } },
        });
        using var edges = JsonDocument.Parse("[]");
        var run = await new WorkflowExecutor().RunAsync(Dag.Parse(config, edges.RootElement), nodes,
            new WorkflowExecutionContext(Guid.NewGuid(), "test", "operator", DateTime.UtcNow), stopOnFailure: true, CancellationToken.None);
        return Assert.Single(run.Steps);
    }

    [Fact]
    public async Task A_withheld_step_the_gate_refuses_reports_the_gates_code_and_nothing_else()
    {
        var world = await World.ApiWorldAsync();
        await using var _db = world.Db;
        var http = new World.OkHttp();
        // Someone who may see the shared integration but holds no grant for its tools.
        var stranger = Kit.NewUser("operator");

        var step = await RunWithheldStepAsync(world, stranger, http);

        Assert.Equal(ToolCallRefusal.NotGranted, step.ErrorCode);
        Assert.False(step.Retryable);
        Assert.Equal(StepOutputPrivacy.Redacted, step.Error);
        Assert.Equal(0, http.Requests);
        Assert.DoesNotContain(ToolCallRefusal.Message(ToolCallRefusal.NotGranted), (step.Output ?? "") + step.Logs);
    }

    [Fact]
    public async Task A_withheld_step_that_runs_still_withholds_what_came_back()
    {
        var world = await World.ApiWorldAsync();
        await using var _db = world.Db;
        var http = new World.OkHttp();

        var step = await RunWithheldStepAsync(world, world.Me, http);

        Assert.Null(step.ErrorCode);
        Assert.Equal(1, http.Requests);
        Assert.Contains(StepOutputPrivacy.Redacted, step.Output);
        Assert.DoesNotContain("\"ok\"", step.Output ?? "");
    }

    // ── every host-decided code survives withholding ────────────────────────

    // A step that fails with this code, nothing else.
    private sealed class Failing(string code) : ISnippetHandler
    {
        public string Type => Snippet.TypeRestCall;
        public IdempotencyKind DefaultIdempotency => IdempotencyKind.Idempotent;
        public Task<SnippetResult> ExecuteAsync(SnippetRequest request, CancellationToken ct) =>
            Task.FromResult(SnippetResult.Fail("refused, with upstream text", code));
    }

    // One node of this handler's type, through the real node executor and workflow executor, with these settings (and,
    // when given, the snippet's code and the environment the run executes in).
    internal static async Task<NodeExecution> RunNodeAsync(AppDbContext db, ISnippetHandler handler, object overrides,
        string? environment = null, string? code = null)
    {
        var snippet = new Snippet { SnippetId = Guid.NewGuid(), Name = "node", Type = handler.Type, Idempotency = "idempotent", ChangesState = false, Code = code };
        db.Snippets.Add(snippet);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await using var services = new ServiceCollection().BuildServiceProvider();
        var scope = new WorkflowExecutionScope();
        using var entered = environment is null ? null : scope.Enter(environment);
        var nodes = new SnippetNodeExecutor(db, new Registry(handler), services,
            new VariableResolver(NullLogger<VariableResolver>.Instance), scope, NullLogger<SnippetNodeExecutor>.Instance);
        var config = JsonSerializer.SerializeToElement(new[] { new { id = "step", snippet_id = snippet.SnippetId, config_overrides = overrides } });
        using var edges = JsonDocument.Parse("[]");
        var run = await new WorkflowExecutor().RunAsync(Dag.Parse(config, edges.RootElement), nodes,
            new WorkflowExecutionContext(Guid.NewGuid(), "test", "operator", DateTime.UtcNow), stopOnFailure: true, CancellationToken.None);
        return Assert.Single(run.Steps);
    }

    // Every code in the set, not a hand-kept list: a step whose output is withheld (redact_output=true) still reports it,
    // and nothing else of the failure.
    public static TheoryData<string> HostCodes() => new(ToolCallRefusal.HostCodes.Order(StringComparer.Ordinal));

    [Theory]
    [MemberData(nameof(HostCodes))]
    public async Task Every_host_decided_hub_refusal_survives_withholding(string code)
    {
        await using var db = Kit.NewDb();

        var step = await RunNodeAsync(db, new Failing(code), new { redact_output = true });

        Assert.Equal(code, step.ErrorCode);
        Assert.Equal(StepOutputPrivacy.Redacted, step.Error);
        Assert.DoesNotContain("upstream text", (step.Output ?? "") + step.Logs + step.Error);
    }

    // The constants the hub and workflow paths report a host decision with: the gate's refusals, the codes of the egress
    // and redirect refusals, an incomplete failure search, an unavailable OAuth authorization, an ambiguous reference, a
    // credential refused outside its allowed hosts, and every code the dispatcher treats as final. A new one that is not kept under withholding fails here.
    private static IEnumerable<string> HostDecidedConstants()
    {
        static IEnumerable<string> Consts(Type t, bool all) =>
            t.GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                .Where(f => f.IsLiteral && f.FieldType == typeof(string) && (all || f.Name.EndsWith("Code", StringComparison.Ordinal)))
                .Select(f => (string)f.GetRawConstantValue()!);
        var codes = Consts(typeof(ToolCallRefusal), all: true)
            .Concat(Consts(typeof(nashira_backend.Services.Net.EgressRefusedException), all: false))
            .Concat(Consts(typeof(nashira_backend.Services.Net.RedirectRefusedException), all: false))
            .Concat(Consts(typeof(nashira_backend.Services.Net.RedirectSearch), all: false))
            .Concat(Consts(typeof(nashira_backend.Services.Mcp.McpAuthUnavailableException), all: false))
            .Concat(Consts(typeof(ConnectionVisibilityFilters), all: false))
            .Concat(Consts(typeof(nashira_backend.Services.Security.CredentialScope), all: false))
            // NOCA Phase 0: a payload secret reference with no host scope (ssh); an unverified host key, two targets
            // sharing one address and a login the inventory cannot carry exactly (ansible).
            .Concat(Consts(typeof(nashira_backend.Services.Worker.Handlers.SshSnippetHandler), all: false))
            .Concat(Consts(typeof(nashira_backend.Services.Worker.Handlers.AnsiblePlaybookSnippetHandler), all: false));
        var final = (IEnumerable<string>)typeof(ToolFailure).GetField("FinalCodes", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        return codes.Concat(final).Concat(LiteralPolicyRefusals).Distinct();
    }

    // The host's policy refusals that their emitters write as literals (no constant for reflection to find), written out
    // here on their own, not read from the allow-list: a destructive command the SSH command policy blocks, a device the
    // run's environment may not reach (SSH and Ansible), and dynamic import machinery or an import off the allowlist
    // (Python).
    internal static readonly string[] LiteralPolicyRefusals = ["policy_blocked", "environment_denied", "dynamic_import", "module_denied"];

    [Fact]
    public void Every_host_decided_code_constant_is_kept_under_withholding()
    {
        var codes = HostDecidedConstants().ToList();
        Assert.Contains(nashira_backend.Services.Net.RedirectSearch.IncompleteCode, codes);
        Assert.Contains(nashira_backend.Services.Security.CredentialScope.OutOfScopeCode, codes);
        foreach (var literal in LiteralPolicyRefusals) Assert.Contains(literal, codes);
        Assert.True(codes.Count >= 20, string.Join(", ", codes));
        foreach (var code in codes)
            Assert.True(StepOutputPrivacy.Withhold(SnippetResult.Fail("x", code)).ErrorCode == code, $"{code} is replaced under withholding");
    }

    // An MCP failure whose exception graph is too deep to inspect, through the real step and workflow executor with the
    // output withheld: the step still says failure_unclassified (final), and nothing of the failure.
    private sealed class Unsearchable : nashira_backend.Services.Mcp.IMcpClient
    {
        public Task<IReadOnlyList<nashira_backend.Services.Mcp.McpToolDescriptor>> ListToolsAsync(McpServer server, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<nashira_backend.Services.Mcp.McpToolDescriptor>>([]);
        public Task<nashira_backend.Services.Mcp.McpCallResult> CallToolAsync(McpServer server, string toolName, JsonElement arguments, CancellationToken ct)
        {
            Exception inner = new TimeoutException("upstream text");
            for (var i = 0; i < nashira_backend.Services.Net.RedirectRefusedException.MaxSearchDepth + 4; i++)
                inner = new IOException("upstream text " + i, inner);
            throw inner;
        }
    }

    [Fact]
    public async Task A_withheld_mcp_step_whose_failure_could_not_be_inspected_still_reports_failure_unclassified()
    {
        var world = await World.McpWorldAsync();
        await using var _db = world.Db;
        var service = new nashira_backend.Services.Mcp.McpServerService(world.Db, new Unsearchable(), NullLogger<nashira_backend.Services.Mcp.McpServerService>.Instance);
        var handler = new McpCallSnippetHandler(world.Db, service, World.RealGate(world.Db, world.Me, new World.TwoOperationIndex()));

        var step = await RunNodeAsync(world.Db, handler, new { server = "srv", tool = "list_vms", redact_output = true });

        Assert.Equal(nashira_backend.Services.Net.RedirectSearch.IncompleteCode, step.ErrorCode);
        Assert.False(step.Retryable);
        Assert.Equal(StepOutputPrivacy.Redacted, step.Error);
        Assert.DoesNotContain("upstream text", (step.Output ?? "") + step.Logs + step.Error);
    }

    // ── the action a workflow step runs is the one the gate checked ─────────

    private static readonly Guid ActionId = new("00000000-0000-0000-0000-0000000000d1");
    private static readonly SnippetRequest ActionRequest = World.Step("integration_action", new { integration = "example-api", action = "check_status" });

    private static void SetAction(Func<AppDbContext> other, string method, string path)
    {
        using var db = other();
        var a = db.IntegrationActions.Single(x => x.IntegrationActionId == ActionId);
        (a.Method, a.Path) = (method, path);
        db.SaveChanges();
    }

    private static IntegrationActionSnippetHandler ActionStep(World.ApiWorld world, IToolCallGate gate, World.CountingSecrets secrets,
        IHttpClientFactory http, World.CountingAuth auth) =>
        new(world.Db, auth, secrets, new Mapping.AllowAllGuard(), http, NullLogger<IntegrationActionSnippetHandler>.Instance, gate);

    // The shared hub integration with a catalogued read action (GET /status): pinned by the real gate on a first use (which
    // the caller, holding no grant yet, is refused), then granted to the caller as pinned.
    private static async Task<World.ApiWorld> ActionWorldAsync()
    {
        var world = await World.ApiWorldAsync();
        await using (var db = world.Other())
        {
            db.IntegrationActions.Add(new IntegrationAction
            {
                IntegrationActionId = ActionId, IntegrationId = Low, Name = "check_status", Method = "GET", Path = "/status", Enabled = true, IsActive = true,
            });
            await db.SaveChangesAsync();
        }
        var first = await ActionStep(world, World.RealGate(world.Db, world.Me, world.Index), new(), new World.OkHttp(), new()).ExecuteAsync(ActionRequest, default);
        Assert.Equal(ToolCallRefusal.NotGranted, first.ErrorCode);
        var admin = Kit.NewUser("admin");
        await new ToolGrantService(world.Db, admin, Kit.Audit(world.Db, admin)).SetGrantAsync(Low, ToolCallGate.ActionTool("check_status"), world.Me.UserId, true, default);
        world.Db.ChangeTracker.Clear();
        return world;
    }

    // The step reads its action (before the gate) while it is edited (another method or path under the same name); the
    // gate, right after, reads the checked definition again and allows it. What the step holds is not what the gate
    // checked: refused as manifest_mismatch, final, with no secret or credential read and nothing sent. Unchanged, it runs.
    [Theory]
    [InlineData("none")]
    [InlineData("method")]
    [InlineData("path")]
    public async Task A_workflow_action_step_runs_only_the_action_the_gate_checked(string edit)
    {
        var world = await ActionWorldAsync();
        await using var _db = world.Db;
        if (edit != "none") SetAction(world.Other, edit == "method" ? "DELETE" : "GET", edit == "path" ? "/status/admin" : "/status");
        var (secrets, http, auth) = (new World.CountingSecrets(), new World.OkHttp(), new World.CountingAuth());
        var gate = new World.FlippingGate(World.RealGate(world.Db, world.Me, world.Index)) { BeforeEvaluate = () => SetAction(world.Other, "GET", "/status") };

        var result = await ActionStep(world, gate, secrets, http, auth).ExecuteAsync(ActionRequest, default);

        Assert.Equal(1, gate.Flipped);
        if (edit == "none")
        {
            Assert.True(result.Success, result.Error);
            Assert.Equal(1, http.Requests);
            return;
        }
        Assert.False(result.Success);
        Assert.Equal(ToolCallRefusal.ManifestMismatch, result.ErrorCode);
        Assert.Equal(ToolCallRefusal.Message(ToolCallRefusal.ManifestMismatch), result.Error);
        Assert.False(result.Retryable);
        Assert.Equal(0, http.Requests);
        Assert.Equal(0, auth.Calls);
        Assert.Equal(0, secrets.Calls);
    }

    // ── the caller cancels while an action's body is read ──────────────────

    // Answers at once with headers, then a body whose first read runs `onRead` and fails as a broken connection does.
    private sealed class BrokenBodyHttp(Action onRead) : IHttpClientFactory
    {
        public int Requests;
        public HttpClient CreateClient(string name) => new(new Handler(this));
        private sealed class Handler(BrokenBodyHttp owner) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Interlocked.Increment(ref owner.Requests);
                var content = new StreamContent(new BrokenBody(owner.OnRead));
                content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse("application/json");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }
        }
        private Action OnRead => onRead;
    }

    private sealed class BrokenBody(Action onRead) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Fail();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => Task.FromResult(Fail());
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct) => ValueTask.FromResult(Fail());
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        private int Fail()
        {
            onRead();
            throw new IOException("connection reset, upstream text");
        }
    }

    // The caller cancels while the step reads the body, and the read then fails as an I/O error: the step is cancelled
    // (a fixed cancellation carrying nothing of the failure), never a retryable error result. Without the cancellation the
    // same failure is the fixed, retryable http_error.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_broken_action_body_read_after_the_caller_cancelled_is_cancellation_not_an_error(bool cancelled)
    {
        var world = await ActionWorldAsync();
        await using var _db = world.Db;
        using var caller = new CancellationTokenSource();
        var http = new BrokenBodyHttp(() => { if (cancelled) caller.Cancel(); });
        var step = ActionStep(world, World.RealGate(world.Db, world.Me, world.Index), new(), http, new());

        if (cancelled)
        {
            var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => step.ExecuteAsync(ActionRequest, caller.Token));
            Assert.Equal(nashira_backend.Services.Net.CallerCancellation.Message, ex.Message);
            Assert.Null(ex.InnerException);
            Assert.Equal(1, http.Requests);
            return;
        }
        var result = await step.ExecuteAsync(ActionRequest, caller.Token);

        Assert.False(result.Success);
        Assert.Equal("http_error", result.ErrorCode);
        Assert.True(result.Retryable);
        Assert.Equal("http error: the response body could not be read", result.Error);
        Assert.Equal(1, http.Requests);
    }

    // ── an action's and an MCP tool's result is held to its cap safely ─────

    private static Task<NodeExecution> RunActionStepAsync(World.ApiWorld world, IHttpClientFactory http) =>
        RunNodeAsync(world.Db, ActionStep(world, World.RealGate(world.Db, world.Me, world.Index), new(), http, new()),
            new { integration = "example-api", action = "check_status", redact_output = false });

    // The first string property of this name at any depth.
    private static string Field(JsonElement e, string name)
    {
        if (e.ValueKind == JsonValueKind.Object)
            foreach (var p in e.EnumerateObject())
            {
                if (p.Name == name && p.Value.ValueKind == JsonValueKind.String) return p.Value.GetString()!;
                if (Field(p.Value, name) is { Length: > 0 } inner) return inner;
            }
        if (e.ValueKind == JsonValueKind.Array)
            foreach (var v in e.EnumerateArray())
                if (Field(v, name) is { Length: > 0 } inner) return inner;
        return string.Empty;
    }

    // A body over the read cap with a secret the cap cuts through: the action step reads only up to the cap, and its output
    // keeps exactly what the shared cut-back keeps (nothing of the secret, not one character), through the workflow.
    public static TheoryData<string, int> ActionCuts()
    {
        var data = new TheoryData<string, int>();
        foreach (var kind in new[] { "cut-text-token", "cut-json-access_token", "cut-json-password" })
            foreach (var inside in new[] { 1, 2, 3, 8, 16, 31, 32 })
                data.Add(kind, inside);
        return data;
    }

    [Theory]
    [MemberData(nameof(ActionCuts))]
    public async Task An_action_body_the_read_cap_cuts_keeps_no_part_of_a_secret(string kind, int inside)
    {
        var world = await ActionWorldAsync();
        await using var _db = world.Db;
        var (body, media, secret, kept) = CutBody(kind, inside);
        var http = new BodyHttp(body, media);

        var step = await RunActionStepAsync(world, http);

        Assert.Null(step.ErrorCode);
        Assert.InRange(Assert.Single(http.Bodies).BytesRead, Cap, Cap + 1);
        using var output = JsonDocument.Parse(step.Output!);
        Assert.Equal(body[..kept] + RestOperationExecutor.TruncatedMarker, Raw(output.RootElement));
        NoFragment(step.Output!, secret);
    }

    // A text body under the read cap but over the action's 8,000-character text cap, with a secret the text cap cuts
    // through: kept exactly up to the secret, marked. A benign body is kept up to its last whole word.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(0)]
    public async Task An_action_text_body_the_text_cap_cuts_keeps_no_part_of_a_secret(int inside)
    {
        const int TextCap = IntegrationActionSnippetHandler.MaxTextChars;
        var world = await ActionWorldAsync();
        await using var _db = world.Db;
        var body = inside == 0
            ? "all good " + Prose(20_000)
            : "all good " + Prose(TextCap - inside - 9) + Opaque + " " + Prose(4_000);
        if (inside > 0) Assert.Equal(TextCap - inside, body.IndexOf(Opaque, StringComparison.Ordinal));
        var cut = body[..TextCap];
        var kept = inside == 0 ? cut[..(cut.LastIndexOf(' ') + 1)] : body[..(TextCap - inside)];

        var step = await RunActionStepAsync(world, new BodyHttp(body, "text/plain; charset=utf-8"));

        Assert.Null(step.ErrorCode);
        using var output = JsonDocument.Parse(step.Output!);
        Assert.Equal(kept + RestOperationExecutor.TruncatedMarker, Field(output.RootElement, "text"));
        NoFragment(step.Output!, Opaque);
    }

    // Everything an MCP result reaches, for one normalized result: the chat result, the model's fence, the event stream,
    // the stored telemetry preview, and a workflow step's output (redact_output=false), with the real gate and screening.
    private sealed record McpSinks(JsonElement Chat, string Model, string Events, string Stored, JsonElement Step, string StepText);

    private static async Task<McpSinks> McpEverywhereAsync(nashira_backend.Services.Mcp.McpCallResult answer)
    {
        var world = await World.McpWorldAsync();
        await using var _db = world.Db;
        world.Transport.Answer = answer;
        var service = new nashira_backend.Services.Mcp.McpServerService(world.Db, world.Transport, NullLogger<nashira_backend.Services.Mcp.McpServerService>.Instance);
        var gate = World.RealGate(world.Db, world.Me, new World.TwoOperationIndex());
        var args = JsonSerializer.SerializeToElement(new { server = "srv", tool = "list_vms", arguments = new { } });
        var output = await World.Dispatcher(world.Db, world.Me, new McpCallHandler(world.Db, world.Me, service, NullLogger<McpCallHandler>.Instance), gate)
            .DispatchAsync("mcp_call", args, default);
        Assert.True(output.Success, output.Result.GetRawText());
        using var events = new MemoryStream();
        await new SseAgentEventSink(events).ToolResultAsync("mcp_call", output, default);
        var stored = ToolTelemetry.Serialize([new ToolTelemetryEntry("mcp_call", Empty, output.Success, output.Result, 1)]);
        var step = await RunNodeAsync(world.Db, new McpCallSnippetHandler(world.Db, service, gate), new { server = "srv", tool = "list_vms", redact_output = false });
        Assert.Null(step.ErrorCode);
        return new McpSinks(output.Result, ResultScreening.Fence(output.Result.GetRawText(), output.UntrustedWarning), Encoding.UTF8.GetString(events.ToArray()),
            stored, JsonDocument.Parse(step.Output!).RootElement.Clone(), step.Output!);
    }

    // The decoded "content" of the first event stream frame that has one.
    private static string SseField(string events, string name)
    {
        foreach (var line in events.Split('\n'))
            if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                using var frame = JsonDocument.Parse(line["data: ".Length..]);
                if (Field(frame.RootElement, name) is { Length: > 0 } value) return value;
            }
        return string.Empty;
    }

    private const int McpCap = ResultScreening.MaxResultChars;
    private const string McpMarker = "\n…(truncated)";

    // An MCP tool's text over the cap with a secret the cap cuts through, through the real client's normalization: exactly
    // what the shared cut-back keeps, in the chat result, the event stream and the workflow output, and nothing of the
    // secret in any sink.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(31)]
    [InlineData(32)]
    public async Task An_mcp_text_result_the_cap_cuts_keeps_no_part_of_a_secret_in_any_sink(int inside)
    {
        var body = "all good " + Prose(McpCap - inside - 9) + Opaque + " " + Prose(2_000);
        Assert.Equal(McpCap - inside, body.IndexOf(Opaque, StringComparison.Ordinal));
        var normalized = nashira_backend.Services.Mcp.McpClient.Normalize(new ModelContextProtocol.Protocol.CallToolResult
        {
            Content = [new ModelContextProtocol.Protocol.TextContentBlock { Text = body }],
        });

        var seen = await McpEverywhereAsync(normalized);

        var expected = body[..(McpCap - inside)] + McpMarker;
        Assert.Equal(expected, normalized.Content);
        Assert.Equal(expected, Field(seen.Chat, "content"));
        Assert.Equal(expected, SseField(seen.Events, "content"));
        Assert.Equal(expected, Field(seen.Step, "content"));
        foreach (var text in new[] { seen.Chat.GetRawText(), seen.Events, seen.StepText, seen.Stored, seen.Model })
            NoFragment(text, Opaque);
    }

    // The same for structured content over the cap: kept as the cut JSON text (never parsed again), exactly what the
    // cut-back keeps, marked. Structured content within the cap is kept as it came.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(0)]
    public async Task An_mcp_structured_result_the_cap_cuts_keeps_no_part_of_a_secret_in_any_sink(int inside)
    {
        const string head = "{\"status\":\"all good\",\"note\":\"";
        var raw = inside == 0
            ? head + "short and fine\"}"
            : head + Prose(McpCap - inside - head.Length) + Opaque + " " + Prose(2_000) + "\"}";
        using var doc = JsonDocument.Parse(raw);
        var normalized = nashira_backend.Services.Mcp.McpClient.Normalize(new ModelContextProtocol.Protocol.CallToolResult
        {
            Content = [new ModelContextProtocol.Protocol.TextContentBlock { Text = "ok" }],
            StructuredContent = doc.RootElement.Clone(),
        });

        var seen = await McpEverywhereAsync(normalized);

        if (inside == 0)
        {
            Assert.Equal(raw, normalized.Structured!.Value.GetRawText());
            Assert.Equal("short and fine", Field(seen.Chat, "note"));
            return;
        }
        Assert.Equal(McpCap - inside, raw.IndexOf(Opaque, StringComparison.Ordinal));
        var expected = raw[..(McpCap - inside)] + McpMarker;
        Assert.Equal(expected, Field(normalized.Structured!.Value, "raw"));
        Assert.Equal(expected, Raw(seen.Chat));
        Assert.Equal(expected, SseRaw(seen.Events));
        Assert.Equal(expected, Raw(seen.Step));
        foreach (var text in new[] { seen.Chat.GetRawText(), seen.Events, seen.StepText, seen.Stored, seen.Model })
            NoFragment(text, Opaque);
    }

    // ── secret material in a hub REST result ────────────────────────────────

    // Built at run time: an opaque high-entropy value, and an opaque low-entropy one that only its field name marks.
    private static readonly string Opaque = string.Concat("Rk4Wn8Tq", "2Lz6Yp9X", "c3Vb7Hm5", "Jd1Gs0Fa");
    private const string Session = "sess-alpha-alpha-0001";

    private sealed class SecretHttp : IHttpClientFactory
    {
        public int Requests;
        public HttpClient CreateClient(string name) => new(new Handler(this));
        private sealed class Handler(SecretHttp owner) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Interlocked.Increment(ref owner.Requests);
                var body = JsonSerializer.Serialize(new
                {
                    access_token = Session, status = "all good", items = new object[] { new { id = 7, note = Opaque }, new { id = 8, note = $"see {Opaque} here" } },
                });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
            }
        }
    }

    private static void NoSecrets(string text)
    {
        Assert.DoesNotContain(Session, text);
        for (var i = 0; i + 8 <= Opaque.Length; i++)
            Assert.DoesNotContain(Opaque.Substring(i, 8), text);
    }

    [Fact]
    public async Task A_hub_rest_results_secret_material_is_redacted_before_the_model_the_event_stream_and_the_workflow_see_it()
    {
        Assert.True(ArgScreening.HighEntropy(Opaque));
        Assert.False(ArgScreening.SensitiveValue(Session));
        var world = await World.ApiWorldAsync();
        await using var _db = world.Db;
        var http = new SecretHttp();
        RestOperationExecutor Executor() => new(world.Db, world.Index, new World.CountingSecrets(), new Mapping.AllowAllGuard(), world.Me, http,
            new World.CountingAuth(), new ConfigurationBuilder().Build(), NullLogger<RestOperationExecutor>.Instance);

        var output = await World.Dispatcher(world.Db, world.Me, new ExecuteOperationHandler(Executor()), World.RealGate(world.Db, world.Me, world.Index))
            .DispatchAsync("execute_operation", JsonSerializer.SerializeToElement(new { operation_id = "get_status" }), default);
        using var events = new MemoryStream();
        await new SseAgentEventSink(events).ToolResultAsync("execute_operation", output, default);
        var step = await new RestCallSnippetHandler(Executor(), new Mapping.AllowAllGuard(), new World.CountingSecrets(), http,
            World.RealGate(world.Db, world.Me, world.Index)).ExecuteAsync(World.Step("rest_call", new { operation_id = "get_status" }), default);

        Assert.Equal(2, http.Requests);
        Assert.True(output.Success, output.Result.GetRawText());
        Assert.True(step.Success, step.Error);
        foreach (var text in new[] { output.Result.GetRawText(), Encoding.UTF8.GetString(events.ToArray()), step.Output.GetRawText() })
        {
            NoSecrets(text);
            // Ordinary data is kept.
            Assert.Contains("all good", text);
            Assert.Contains("\"id\":7", text);
            Assert.Contains("access_token", text);
        }
    }

    [Fact]
    public async Task A_stored_result_preview_is_redacted_before_it_is_bounded()
    {
        // The stored preview's cap (ToolTelemetry): the opaque value at the end starts before it and ends after it in the
        // result as it comes in, so bounding first would keep its first half, which no longer looks like a token.
        const int Preview = 4_000;
        static string Result(int pad) => JsonSerializer.Serialize(new
        {
            access_token = Session, status = "all good", note = Opaque, padding = new string('x', pad), tail = Opaque, after = new string('y', 300),
        });
        var pad = Preview - 16 - Result(0).LastIndexOf(Opaque, StringComparison.Ordinal);
        var text = Result(pad);
        var at = text.LastIndexOf(Opaque, StringComparison.Ordinal);
        Assert.True(at < Preview && at + Opaque.Length > Preview, $"the tail runs from {at} to {at + Opaque.Length}");
        var raw = JsonDocument.Parse(text).RootElement.Clone();
        Assert.Equal(text, raw.GetRawText());

        var stored = ToolTelemetry.Serialize([new ToolTelemetryEntry("execute_operation", Empty, true, raw, 1)]);

        NoSecrets(stored);
        Assert.Contains("all good", stored);
        Assert.Contains("truncated", stored);
    }
}
