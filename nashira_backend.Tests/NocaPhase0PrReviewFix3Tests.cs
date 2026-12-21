using System.Text.Json;
using nashira_backend.Services.Ai.Conversation;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.Providers;
using static nashira_backend.Tests.NocaPhase0;

namespace nashira_backend.Tests;

// NOCA Phase 0, PR review round 1, second follow-up: the conversation records read JSON-in-a-string through the same
// inspection as argument screening (M1), keep a string with nothing redacted exactly as written (S1), and survive an
// escaped unpaired surrogate in embedded JSON (S2).
public partial class NocaPhase0PrReviewFixTests
{
    // Every surface a call's arguments are written out on: the displayed arguments (tool_start, confirmation), the
    // turn's serialized telemetry, the stored ToolRunRecord and the call replayed to the model.
    private static IEnumerable<(string Where, string Text)> RecordedSurfaces(JsonElement args, string tool = "execute_operation")
    {
        yield return ("the displayed arguments", ToolTelemetry.RedactedArguments(args).GetRawText());
        var entry = new ToolTelemetryEntry(tool, args, false, JsonOf("""{"ok":false}"""), 1);
        yield return ("the serialized telemetry", ToolTelemetry.Serialize([entry]));
        yield return ("the stored ToolRunRecord", JsonSerializer.Serialize(ToolRunRecord.FromTelemetry([entry])));
        yield return ("the replayed call",
            AgentConversationRunner.ReplayedCall(new ToolCallResult { Id = "c1", Name = tool, Arguments = args }).Arguments.GetRawText());
    }

    private static void AssertWithheldEverywhere(JsonElement args, string how)
    {
        foreach (var (where, text) in RecordedSurfaces(args))
        {
            AssertNoCanary(text, $"{where} ({how})");
            Assert.Contains(ToolTelemetry.RedactedMarker, text);
        }
    }

    // A short credential with no secret name and no credential shape: only the auth_config "value" slot says it is one.
    private const string ShortValue = "pw-" + Canary;

    private static string AuthDoc(int levels) =>
        "{\"value\":\"" + ShortValue + "\",\"type\":\"bearer\",\"x\":" + NestedObjects(levels, "1") + "}";

    // ═══ M1 (B6). JSON-in-a-string past the inspection limits is withheld from every record, as screening refuses it ═══

    // The auth document's own object plus `levels` nested ones, as execute_operation carries it: in the body (depth 1),
    // the string at depth 2, its root at 3, the innermost leaf at 4 + levels. Up to a leaf just inside the depth budget
    // (63, so 59 levels; a node at 64 is past it, ArgumentText.PastDepth) it is read (the value slot is redacted, the
    // rest kept); past it the whole string is withheld, at the same level the screening refuses an auth_config with no
    // material in it for its depth alone.
    [Theory]
    [InlineData(1)]
    [InlineData(59)]
    [InlineData(60)]
    [InlineData(61)]
    [InlineData(62)]
    [InlineData(63)]
    [InlineData(64)]
    [InlineData(65)]
    [InlineData(200)]
    public void Auth_config_json_string_at_the_depth_bound_never_shows_its_value(int levels)
    {
        var doc = AuthDoc(levels);
        Assert.True(Refused(BodyWithString("auth_config", doc)));
        // (operation_id left out: the stored record's 120-character preview, escaped twice once the arguments are long,
        // then still reaches the redacted value slot.)
        var args = JsonSerializer.SerializeToElement(new { body = new { auth_config = doc } });

        AssertWithheldEverywhere(args, $"auth_config nested {levels}");
        var shown = ToolTelemetry.RedactedArguments(args).GetProperty("body").GetProperty("auth_config").GetString();
        if (levels <= 59)
            Assert.Contains("bearer", shown);
        else
            Assert.Equal(ToolTelemetry.RedactedMarker, shown);
    }

    // The same holds under the other authentication containers, and for a document that is not itself in one but holds
    // one (a body sent as a string): past the limits it cannot be read, so it is withheld whole.
    [Theory]
    [InlineData("secret_headers", "{\"X-Thing\":\"" + ShortValue + "\",\"x\":")]
    [InlineData("headers", "{\"X-Api-Key\":\"" + ShortValue + "\",\"x\":")]
    [InlineData("body", "{\"auth_config\":{\"value\":\"" + ShortValue + "\"},\"x\":")]
    [InlineData("payload", "{\"api\":\"x\",\"auth_config\":\"{\\\"value\\\":\\\"" + ShortValue + "\\\"}\",\"x\":")]
    public void Json_strings_past_the_depth_bound_are_withheld_whole(string field, string head)
    {
        var doc = head + NestedObjects(80, "1") + "}";
        Assert.True(Refused(BodyWithString(field, doc)));
        var args = JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["operation_id"] = "x", [field] = doc });

        AssertWithheldEverywhere(args, field);
        Assert.Equal(ToolTelemetry.RedactedMarker, ToolTelemetry.RedactedArguments(args).GetProperty(field).GetString());
    }

    // The size bound is counted in UTF-16 characters of the trimmed string: at it the document is read (value redacted,
    // the rest kept), whitespace around it included; one character past it the whole string is withheld.
    [Fact]
    public void Auth_config_json_string_at_the_size_bound_never_shows_its_value()
    {
        static string AuthDocOfLength(int n)
        {
            var head = "{\"value\":\"" + ShortValue + "\",\"type\":\"bearer\",\"pad\":\"";
            return head + new string('.', n - head.Length - 2) + "\"}";
        }
        var atLimit = AuthDocOfLength(ArgScreening.MaxEmbeddedJsonChars);
        var pastLimit = AuthDocOfLength(ArgScreening.MaxEmbeddedJsonChars + 1);
        Assert.Equal(ArgScreening.MaxEmbeddedJsonChars, atLimit.Length);
        Assert.Equal(ArgScreening.MaxEmbeddedJsonChars + 1, pastLimit.Length);

        foreach (var (how, doc, readThrough) in new[]
                 {
                     ("at the limit", atLimit, true),
                     ("at the limit, padded with whitespace", "  \n" + atLimit + "\n  ", true),
                     ("past the limit", pastLimit, false),
                 })
        {
            Assert.True(Refused(BodyWithString("auth_config", doc)), how);
            var args = JsonSerializer.SerializeToElement(new { operation_id = "create_spec", auth_config = doc });
            AssertWithheldEverywhere(args, how);
            var shown = ToolTelemetry.RedactedArguments(args).GetProperty("auth_config").GetString()!;
            if (readThrough)
                Assert.Contains("bearer", shown);
            else
                Assert.Equal(ToolTelemetry.RedactedMarker, shown);
        }

        // Not in an auth container, past the limit: withheld whole as well (it cannot be inspected for one).
        var payload = JsonSerializer.SerializeToElement(new { operation_id = "x", payload = pastLimit });
        AssertWithheldEverywhere(payload, "payload past the limit");
        Assert.Equal(ToolTelemetry.RedactedMarker, ToolTelemetry.RedactedArguments(payload).GetProperty("payload").GetString());
    }

    // ═══ S1 (S4). repeated property names are kept: a string with nothing redacted is the original string ═══

    private const string DuplicateKeysFile = "{\n  \"port\": 22,\n  \"port\": 443,\n  \"name\": \"edge-1\"\n}\n";

    [Fact]
    public void A_json_string_with_repeated_names_and_nothing_to_redact_is_kept_exactly()
    {
        var args = JsonSerializer.SerializeToElement(new { repo = "net", path = "edge.json", content = DuplicateKeysFile });

        Assert.Equal(DuplicateKeysFile, ToolTelemetry.RedactedArguments(args).GetProperty("content").GetString());
        var replayed = AgentConversationRunner.ReplayedCall(new ToolCallResult { Id = "c1", Name = "git_write_file", Arguments = args });
        Assert.Equal(DuplicateKeysFile, replayed.Arguments.GetProperty("content").GetString());
        var stored = JsonDocument.Parse(ToolTelemetry.Serialize([new ToolTelemetryEntry("git_write_file", args, true, JsonOf("{}"), 1)]));
        Assert.Equal(DuplicateKeysFile, stored.RootElement[0].GetProperty("arguments").GetProperty("content").GetString());
        // The stored record keeps a clipped prefix of the arguments' JSON: the first "port" is still in it, as written.
        var record = ToolRunRecord.FromTelemetry([new ToolTelemetryEntry("git_write_file", args, true, JsonOf("{}"), 1)])[0].Args!;
        Assert.Contains("\\n  \\\"port\\\": 22,\\n  \\\"port\\\": 443", record.Replace("\\u0022", "\\\""));

        // Repeated names next to material: still redacted.
        var withPassword = "{\"port\":22,\"port\":443,\"password\":\"" + ShortValue + "\"}";
        foreach (var (where, text) in RecordedSurfaces(JsonSerializer.SerializeToElement(new { content = withPassword }), "git_write_file"))
            AssertNoCanary(text, where);
    }

    // ═══ S2. an escaped unpaired surrogate in embedded JSON neither aborts the call nor passes authentication material ═══

    // A JSON Unicode-validation fixture, as a git_write_file would carry it: lone high and low surrogates escaped in
    // strings and in a name, next to a well-formed pair and an escaped backslash that only looks like an escape.
    private const string SurrogateFixtureFile =
        "{\n  \"lone_high\": \"\\ud800\",\n  \"lone_low\": \"\\uDC00 tail\",\n  \"pair\": \"\\ud83d\\ude00\",\n"
        + "  \"\\udbff key\": 1,\n  \"not_an_escape\": \"\\\\ud800\"\n}\n";

    [Fact]
    public void A_json_file_with_unpaired_surrogate_escapes_is_shown_and_replayed_as_written()
    {
        // The fixture is JSON whose strings do not decode: the case the records and the screening must survive.
        using (var fixture = JsonDocument.Parse(SurrogateFixtureFile))
            Assert.Throws<InvalidOperationException>(() => fixture.RootElement.GetProperty("lone_high").GetString());

        var args = JsonSerializer.SerializeToElement(new { repo = "net", path = "unicode.json", content = SurrogateFixtureFile, message = "fixture" });

        foreach (var (where, text) in RecordedSurfaces(args, "git_write_file"))
            Assert.DoesNotContain(ToolTelemetry.RedactedMarker, text);
        Assert.Equal(SurrogateFixtureFile, ToolTelemetry.RedactedArguments(args).GetProperty("content").GetString());
        var replayed = AgentConversationRunner.ReplayedCall(new ToolCallResult { Id = "c1", Name = "git_write_file", Arguments = args });
        Assert.Equal(SurrogateFixtureFile, replayed.Arguments.GetProperty("content").GetString());
        var stored = JsonDocument.Parse(ToolTelemetry.Serialize([new ToolTelemetryEntry("git_write_file", args, true, JsonOf("{}"), 1)]));
        Assert.Equal(SurrogateFixtureFile, stored.RootElement[0].GetProperty("arguments").GetProperty("content").GetString());

        // Screening reads it too, without throwing: the generic check and an operation body holding it.
        Assert.False(ArgScreening.Check(args, null, "write", null).Refuse);
        Assert.False(Refused(BodyWithString("payload", SurrogateFixtureFile)));
        Assert.False(ArgScreening.WriteOnlyFieldsCarryValue(Empty, Empty, JsonOf(BodyWithString("payload", SurrogateFixtureFile)),
            new HashSet<string>(StringComparer.Ordinal) { "value" }));
    }

    // Material next to an undecodable escape is still found (the escape is read as U+FFFD) and redacted.
    [Fact]
    public void A_json_string_with_unpaired_surrogate_escapes_and_material_is_still_redacted()
    {
        var doc = "{\"note\":\"\\ud800\",\"password\":\"" + ShortValue + "\"}";
        Assert.True(Refused(BodyWithString("payload", doc)));
        var args = JsonSerializer.SerializeToElement(new { repo = "net", path = "x.json", content = doc });
        foreach (var (where, text) in RecordedSurfaces(args, "git_write_file"))
        {
            AssertNoCanary(text, where);
            Assert.Contains(ToolTelemetry.RedactedMarker, text);
        }
    }

    // An authentication container holding a name or string that does not decode is refused by screening and withheld
    // whole from every record, whichever member holds the escape.
    [Theory]
    [InlineData("auth_config", "{\"type\":\"bearer\",\"value\":\"" + ShortValue + "\\ud800\"}")]
    [InlineData("auth_config", "{\"type\":\"\\udfff\",\"value\":\"" + ShortValue + "\"}")]
    [InlineData("auth_config", "{\"\\ud800\":1,\"value\":\"" + ShortValue + "\"}")]
    [InlineData("secret_headers", "{\"X-Thing\\udc00\":\"" + ShortValue + "\"}")]
    [InlineData("headers", "{\"Authorization\":\"Basic " + ShortValue + "\\ud800\"}")]
    public void An_auth_container_with_unpaired_surrogate_escapes_is_refused_and_withheld(string field, string doc)
    {
        Assert.True(Refused(BodyWithString(field, doc)));
        var args = JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["operation_id"] = "x", [field] = doc });

        AssertWithheldEverywhere(args, field);
        Assert.Equal(ToolTelemetry.RedactedMarker, ToolTelemetry.RedactedArguments(args).GetProperty(field).GetString());
    }

    // End to end (the confirmation, the write and the replay of such a file, through the production Git handler):
    // Chat_turn_git_write_file_confirms_writes_and_replays_the_exact_content, in NocaPhase0PrReviewFix4Tests.cs.
}
