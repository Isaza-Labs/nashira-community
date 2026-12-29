using System.Text.Json;
using System.Text.Json.Nodes;

namespace nashira_backend.Services.Ai.Conversation;

// One tool call as it will be recorded: the arguments that went out, whether it
// worked, and what came back.
// Untrusted: the result is outside data, read by the model only inside a fence: a hub connection's (screened
// first), or a built-in tool's that carries outside content (ToolResultTrust).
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
        // Every name argument screening refuses as secret-named (passwd, secret_key, x_api_key, signing_secret, …): a
        // call refused for carrying one is recorded, shown and replayed without its value.
        names.UnionWith(Enforcement.SecretRedaction.NormalizedNames);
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
    /// redacted at any depth, exactly as the turn's records redact it, and nothing capped. Arguments that cannot be
    /// read (a name or string that does not decode, nesting past <see cref="Enforcement.ArgumentText.MaxDepth"/>) are
    /// <see cref="WithheldArguments"/>: the dispatcher refuses such a call before anything else, and nothing of it is
    /// shown, recorded or replayed (reading it here would throw, and end the turn before that refusal).
    /// </summary>
    public static JsonElement RedactedArguments(JsonElement args)
    {
        if (args.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return args;
        if (!Enforcement.ArgumentText.Readable(args)) return WithheldArguments;
        var redacted = false;
        var exceeded = false;
        var node = RedactNode(args, ref redacted, ref exceeded);
        return exceeded ? WithheldArguments : System.Text.Json.JsonSerializer.SerializeToElement(node);
    }

    /// <summary>What is shown, recorded and replayed of arguments that cannot be read: an object, as a tool call's arguments are.</summary>
    public static JsonElement WithheldArguments => System.Text.Json.JsonSerializer.SerializeToElement(
        new Dictionary<string, string> { ["unreadable_arguments"] = RedactedMarker });

    // Replaces secret values anywhere in the argument object, at any depth, and caps
    // what survives. Returns a node rather than a string so the stored JSON stays
    // structured and greppable.
    public static JsonNode? Redact(JsonElement args, int maxChars = MaxArgumentChars)
    {
        if (args.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;

        var redacted = false;
        var exceeded = false;
        var node = Enforcement.ArgumentText.Readable(args) ? RedactNode(args, ref redacted, ref exceeded) : null;
        if (node is null || exceeded) node = JsonNode.Parse(WithheldArguments.GetRawText());
        var json = node?.ToJsonString() ?? "null";
        return json.Length <= maxChars
            ? node
            : JsonValue.Create(json[..maxChars] + $"…[truncated {json.Length - maxChars} chars]");
    }

    // The depth budget, counted as argument screening counts it (Enforcement.ArgScreening.MaxDepth): from the tool
    // call's argument object (depth 0), so an execute_operation's parts (path_params, query_params, body) sit at
    // depth 1 in both, and a JSON document in a string continues from the string's own depth.
    // A node is past it where Enforcement.ArgumentText.PastDepth says so: the one predicate the readability check, argument
    // screening and these records share, so a node exactly at the budget is judged the same way by all three.

    // Authentication containers (an auth_config's "value" slot, every member of secret_headers, a credential-named
    // member of headers) are read as argument screening reads them: Enforcement.SecretRedaction.AuthContainerOf.
    // `redacted` is set when anything is replaced, so a caller knows that independently of how the node was rebuilt
    // (a rebuilt object keeps one of two members with the same name, which is no redaction). `exceeded` is set when
    // the walk goes past the depth budget: the caller then withholds the whole string the walk was reading (a node
    // past the budget is one argument screening refuses the call for), never just the part past it.
    private static JsonNode? RedactNode(JsonElement el, ref bool redacted, ref bool exceeded, int depth = 0,
        Enforcement.SecretRedaction.AuthContainer container = Enforcement.SecretRedaction.AuthContainer.None)
    {
        if (Enforcement.ArgumentText.PastDepth(depth))
        {
            redacted = true;
            exceeded = true;
            return JsonValue.Create(RedactedMarker);
        }
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var obj = new JsonObject();
                foreach (var p in el.EnumerateObject())
                {
                    var material = SecretArgumentNames.Contains(p.Name)
                                   || Enforcement.SecretRedaction.AuthContainerMemberIsMaterial(container, p.Name, p.Value)
                                   && p.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.True or JsonValueKind.False);
                    // A name that is itself credential-shaped is not kept either (numbered, so the object stays valid).
                    var name = p.Name;
                    // So is a name the string rule would change (an escaped or JSON-shaped name holding an auth_config,
                    // a secret-named pair or a credential shape), read as a value at this depth is.
                    if (Enforcement.ArgScreening.SensitiveValue(name)
                        || !string.Equals(RedactString(name, depth + 1, Enforcement.SecretRedaction.AuthContainer.None), name, StringComparison.Ordinal))
                    {
                        name = $"{RedactedMarker}#{obj.Count + 1}";
                        redacted = true;
                    }
                    if (material) redacted = true;
                    obj[name] = material
                        ? JsonValue.Create(RedactedMarker)
                        : RedactNode(p.Value, ref redacted, ref exceeded, depth + 1, Enforcement.SecretRedaction.AuthContainerOf(p.Name));
                }
                return obj;
            }
            case JsonValueKind.Array:
            {
                var arr = new JsonArray();
                foreach (var item in el.EnumerateArray()) arr.Add(RedactNode(item, ref redacted, ref exceeded, depth + 1));
                return arr;
            }
            case JsonValueKind.String:
            {
                var text = el.GetString()!;
                var shown = RedactString(text, depth, container);
                if (!string.Equals(shown, text, StringComparison.Ordinal)) redacted = true;
                return JsonValue.Create(shown);
            }
            default:
                return JsonNode.Parse(el.GetRawText());
        }
    }

    // A string argument, read through the same inspection argument screening reads it with
    // (Enforcement.ArgScreening.InspectEmbeddedJson), so the records never show what the screening could not inspect:
    // - a JSON object or array (an auth_config or headers sent as text) is redacted as that JSON and, when that redacts
    //   something, written back as the redacted JSON;
    // - one that holds a name or string that does not decode (an escaped unpaired surrogate) is redacted the same way,
    //   read with U+FFFD in its place, unless it sits in an authentication container: that is withheld whole (the
    //   marker), as screening refuses it;
    // - one past the inspection limits (longer than MaxEmbeddedJsonChars once trimmed, nested too deep to parse, or
    //   parsed but nested past the depth budget once its own depth is counted) is read as an opaque document
    //   (Opaque): withheld whole where it is authentication material, shown as text where it is not;
    // - any other string, and a JSON one in which nothing is redacted, has its credential-shaped values (a private key's
    //   whole PEM block included), secret-named JSON pairs and high-entropy tokens replaced (the result screening's text
    //   rule). So a string that holds no material is shown and replayed exactly as the model wrote it — formatting,
    //   comments, trailing commas and repeated names included: a git_write_file's content is confirmed as the very text
    //   that will be written.
    private static string RedactString(string text, int depth, Enforcement.SecretRedaction.AuthContainer container)
    {
        switch (Enforcement.ArgScreening.InspectEmbeddedJson(text, depth, out var inner))
        {
            case Enforcement.ArgScreening.Embedded.PastLimits:
                return Opaque(text, depth, container);
            case Enforcement.ArgScreening.Embedded.Undecodable when container != Enforcement.SecretRedaction.AuthContainer.None:
                return RedactedMarker;
            case Enforcement.ArgScreening.Embedded.Parsed or Enforcement.ArgScreening.Embedded.Undecodable:
                var redacted = false;
                var exceeded = false;
                var node = RedactNode(inner, ref redacted, ref exceeded, depth + 1, container);
                if (exceeded) return Opaque(text, depth, container);
                if (redacted) return node?.ToJsonString() ?? "null";
                break;
        }
        return Enforcement.SecretRedaction.RedactText(text);
    }

    // A string that may be a JSON document but is past the inspection limits. In an authentication container it is
    // withheld whole: what it holds is the container's material, and a short credential in its value slot has no
    // secret name and no credential shape to be found by. Anywhere else (a git_write_file's large JSON content, text
    // that only starts with "[", prose) it is shown as text — its credential shapes, secret-named pairs and
    // high-entropy tokens replaced — unless a bounded, non-recursive read of it (Enforcement.ArgScreening.
    // OpaqueDocumentHoldsMaterial) finds what that text rule could miss: a secret-named, authentication-container or
    // credential-shaped name, or an escaped or JSON-in-a-string value that redaction would change once decoded. Then
    // it is withheld whole too.
    private static string Opaque(string text, int depth, Enforcement.SecretRedaction.AuthContainer container)
    {
        if (container != Enforcement.SecretRedaction.AuthContainer.None) return RedactedMarker;
        var holdsMaterial = Enforcement.ArgScreening.OpaqueDocumentHoldsMaterial(text, depth,
            SecretArgumentNames.Contains,
            (value, valueDepth) => !string.Equals(
                RedactString(value, valueDepth, Enforcement.SecretRedaction.AuthContainer.None), value, StringComparison.Ordinal));
        return holdsMaterial ? RedactedMarker : Enforcement.SecretRedaction.RedactText(text);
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
