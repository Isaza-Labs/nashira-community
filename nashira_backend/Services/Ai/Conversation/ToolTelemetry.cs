using System.Text.Json;
using System.Text.Json.Nodes;

namespace nashira_backend.Services.Ai.Conversation;

// One tool call as it will be recorded: the arguments that went out, whether it
// worked, and what came back.
// Untrusted: the result is a hub connection's data (screened, read by the model only inside a fence).
public sealed record ToolTelemetryEntry(
    string Name, JsonElement Arguments, bool Ok, JsonElement Result, int ElapsedMs, bool Untrusted = false);

// Turns tool calls into something safe and bounded to store.
//
// Two hazards make this more than a JSON serialize. A tool's arguments can carry the
// very secret the platform exists to protect — `set_secret` takes the value, and
// `create_credential` takes a password — so recording them verbatim would put
// plaintext into a table built to be read by auditors. And a tool result can be a
// NetBox page with three hundred devices in it, which no forensic view needs and no
// database column should carry per turn.
public static class ToolTelemetry
{
    // ASCII on purpose: System.Text.Json escapes non-ASCII by default, so a prettier
    // marker would sit in the column as `«redacted»` for whoever reads the
    // raw row — which is exactly the person this record exists for.
    public const string RedactedMarker = "[redacted]";

    private const int MaxArgumentChars = 4_000;
    private const int MaxResultChars = 4_000;
    private const int MaxTotalChars = 128_000;
    public const int MaxTextChars = 16_000;

    // Argument names whose VALUE is secret material. Matched on the whole name, not as a
    // substring (`api_key_header` names a header, and redacting it would hide the very
    // thing an operator is trying to diagnose), compared as the executor's write-only
    // screening compares names: without case, separators or punctuation
    // (WriteOnlyFields.NormalizeName), so `webhookUrl`, `Key-Passphrase` and `VALUE` are
    // the same names as `webhook_url`, `key_passphrase` and `value`.
    //
    // Audited against every tool schema and snippet input that carries material
    // (NOCA Phase 0): `key_passphrase` (create/update_credential, the ssh step) was
    // missing, so an SSH key's passphrase reached the turn record, the audit row and
    // the replayed ToolRunRecord verbatim. The siblings below are the other spellings
    // the platform's own tools and snippets accept for the same kinds of material.
    //
    // Every write-only field the shipped self-API schemas declare (WriteOnlyFields) is in
    // the set too: an `execute_operation` the executor refuses for carrying one (a
    // secret's `value`, a channel's `webhook_url`, …) is recorded, shown and replayed
    // with that field redacted.
    internal static readonly HashSet<string> SecretArgumentNames = BuildSecretArgumentNames();

    private static HashSet<string> BuildSecretArgumentNames()
    {
        var names = new HashSet<string>(NormalizedNameComparer.Instance)
        {
            "value", "password", "new_password", "current_password", "old_password", "confirm_password",
            "token", "access_token", "refresh_token", "id_token", "auth_token", "bearer_token", "session_token",
            "api_key", "apikey", "api_token", "api_secret",
            "secret", "client_secret", "secret_value", "credential_value",
            "private_key", "private_key_pem", "ssh_private_key", "ssh_key",
            "passphrase", "key_passphrase", "private_key_passphrase",
            "enable_secret", "enable_password",
            "jwt", "cookie", "authorization",
            // A Slack or Teams incoming-webhook URL is the credential itself (na_notifications).
            "webhook_url",
        };
        names.UnionWith(Enforcement.WriteOnlyFields.AllFieldNames);
        return names;
    }

    private sealed class NormalizedNameComparer : IEqualityComparer<string>
    {
        public static readonly NormalizedNameComparer Instance = new();
        public bool Equals(string? x, string? y) =>
            x is null || y is null
                ? ReferenceEquals(x, y)
                : string.Equals(Enforcement.WriteOnlyFields.NormalizeName(x), Enforcement.WriteOnlyFields.NormalizeName(y), StringComparison.Ordinal);
        public int GetHashCode(string obj) => Enforcement.WriteOnlyFields.NormalizeName(obj).GetHashCode(StringComparison.Ordinal);
    }

    public static string Serialize(IReadOnlyList<ToolTelemetryEntry> calls)
    {
        if (calls.Count == 0) return "[]";

        var array = new JsonArray();
        foreach (var c in calls)
        {
            array.Add(new JsonObject
            {
                ["name"] = c.Name,
                ["ok"] = c.Ok,
                ["elapsed_ms"] = c.ElapsedMs,
                ["arguments"] = Redact(c.Arguments, MaxArgumentChars),
                ["result"] = RedactResult(c.Result, MaxResultChars),
            });
        }

        var json = array.ToJsonString();
        // A last-resort bound. Dropping the payloads but keeping the sequence of names
        // is more useful than a row that fails to write at all.
        if (json.Length <= MaxTotalChars) return json;

        var slim = new JsonArray();
        foreach (var c in calls)
            slim.Add(new JsonObject
            {
                ["name"] = c.Name,
                ["ok"] = c.Ok,
                ["elapsed_ms"] = c.ElapsedMs,
                ["result"] = JsonValue.Create($"[{calls.Count} calls: payloads omitted, turn exceeded {MaxTotalChars} chars]"),
            });
        return slim.ToJsonString();
    }

    /// <summary>
    /// A call's arguments as they are shown (the <c>tool_start</c> event) and replayed: every secret-named value
    /// redacted at any depth, exactly as the turn's records redact it, and nothing capped.
    /// </summary>
    public static JsonElement RedactedArguments(JsonElement args) =>
        args.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? args
            : System.Text.Json.JsonSerializer.SerializeToElement(RedactNode(args));

    // Replaces secret values anywhere in the argument object, at any depth, and caps
    // what survives. Returns a node rather than a string so the stored JSON stays
    // structured and greppable.
    public static JsonNode? Redact(JsonElement args, int maxChars = MaxArgumentChars)
    {
        if (args.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;

        var node = RedactNode(args);
        var json = node?.ToJsonString() ?? "null";
        return json.Length <= maxChars
            ? node
            : JsonValue.Create(json[..maxChars] + $"…[truncated {json.Length - maxChars} chars]");
    }

    private static JsonNode? RedactNode(JsonElement el)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var obj = new JsonObject();
                foreach (var p in el.EnumerateObject())
                    obj[p.Name] = SecretArgumentNames.Contains(p.Name)
                        ? JsonValue.Create(RedactedMarker)
                        : RedactNode(p.Value);
                return obj;
            }
            case JsonValueKind.Array:
            {
                var arr = new JsonArray();
                foreach (var item in el.EnumerateArray()) arr.Add(RedactNode(item));
                return arr;
            }
            default:
                return JsonNode.Parse(el.GetRawText());
        }
    }

    // What came back, with secret material redacted by the result screening's own rules (secret-named fields,
    // credential shapes, high-entropy tokens), and only then capped: a token cut in half by the cap would no
    // longer look like one.
    private static JsonNode? RedactResult(JsonElement value, int maxChars)
    {
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
        var raw = Enforcement.ResultScreening.Sanitize(value).GetRawText();
        return raw.Length <= maxChars
            ? JsonNode.Parse(raw)
            : JsonValue.Create(raw[..maxChars] + $"…[truncated {raw.Length - maxChars} chars]");
    }

    public static string Cap(string? text, int maxChars = MaxTextChars)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text.Length <= maxChars ? text : text[..maxChars] + $"\n…[truncated {text.Length - maxChars} chars]";
    }
}
