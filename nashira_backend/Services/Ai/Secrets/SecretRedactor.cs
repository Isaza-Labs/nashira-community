using System.Text;
using System.Text.Json;

namespace nashira_backend.Services.Ai.Secrets;

// Masks exact secret values, including the JSON-string form, in text that did not come from a
// secret-consuming execution. It does not decide whether output may be stored. Steps that
// resolved secret material are withheld entirely before this runs.
internal static class SecretRedactor
{
    public const string Mask = "[redacted]";

    // Below this length a value is masked only when it is the whole string. A two-character
    // password found inside other text is far more likely to be coincidence than exposure, and
    // masking it would garble the output.
    internal const int MinSubstringLength = 4;

    public static string? Redact(string? text, IReadOnlyCollection<string> secrets)
    {
        if (string.IsNullOrEmpty(text) || secrets.Count == 0) return text;
        return Plan.For(secrets).Apply(text);
    }

    public static JsonElement Redact(JsonElement element, IReadOnlyCollection<string> secrets)
    {
        if (secrets.Count == 0 || element.ValueKind == JsonValueKind.Undefined) return element;
        var plan = Plan.For(secrets);
        if (plan.IsEmpty) return element;

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
            Write(writer, element, plan);
        using var doc = JsonDocument.Parse(buffer.ToArray());
        return doc.RootElement.Clone();
    }

    /// <summary>
    /// Like <see cref="Redact(JsonElement, IReadOnlyCollection{string})"/>, but only string VALUES are masked: every
    /// property name is written exactly as it was. For a result whose property names are a fixed contract (the ssh
    /// step's and <c>device_connect</c>'s envelopes: <c>error</c>, <c>status</c>, <c>results</c>, …) that a caller
    /// reads by name — the dispatcher recognises a failed tool call by its <c>error</c> property. A short secret that
    /// happens to equal, or occur in, one of those names (a password "error") must not rename the field and turn a
    /// failure into an apparent success. The material such a result can carry reaches it as values (device output,
    /// a runner's error text), which are masked as usual.
    /// <para><paramref name="controlled"/>: top-level properties whose values the caller wrote itself (status
    /// identifiers such as <c>error_kind</c>, not text an untrusted party sent back) and which are kept as they are,
    /// so a secret that collides with a status value cannot change it.</para>
    /// </summary>
    public static JsonElement RedactValues(
        JsonElement element, IReadOnlyCollection<string> secrets, IReadOnlySet<string>? controlled = null)
    {
        if (secrets.Count == 0 || element.ValueKind == JsonValueKind.Undefined) return element;
        var plan = Plan.For(secrets);
        if (plan.IsEmpty) return element;

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
            Write(writer, element, plan, redactNames: false, controlled);
        using var doc = JsonDocument.Parse(buffer.ToArray());
        return doc.RootElement.Clone();
    }

    /// <summary>
    /// Below this length a secret found inside a property name is taken for a coincidence (a token "status", a
    /// password "data"); at or above it, for the secret itself echoed as a name.
    /// </summary>
    internal const int EchoedNameMinLength = 16;

    /// <summary>
    /// True when a property name anywhere in <paramref name="element"/> contains one of <paramref name="secrets"/>
    /// that is at least <see cref="EchoedNameMinLength"/> characters long — material echoed as a name, which
    /// <see cref="RedactValues"/> (names untouched) would let through.
    /// </summary>
    public static bool NameEchoesSecret(JsonElement element, IReadOnlyCollection<string> secrets)
    {
        var needles = secrets.Where(s => s is { Length: >= EchoedNameMinLength })
            .SelectMany(s => new[] { s, JsonEscaped(s) }).Distinct(StringComparer.Ordinal).ToList();
        return needles.Count > 0 && NameContainsAny(element, needles);
    }

    private static bool NameContainsAny(JsonElement el, List<string> needles) => el.ValueKind switch
    {
        JsonValueKind.Object => el.EnumerateObject().Any(p =>
            needles.Any(n => p.Name.Contains(n, StringComparison.Ordinal)) || NameContainsAny(p.Value, needles)),
        JsonValueKind.Array => el.EnumerateArray().Any(item => NameContainsAny(item, needles)),
        _ => false,
    };

    // `controlled` applies to the top level only: the same name deeper in (a device's parsed output) is device data.
    private static void Write(Utf8JsonWriter writer, JsonElement el, Plan plan, bool redactNames = true,
        IReadOnlySet<string>? controlled = null)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.String:
                writer.WriteStringValue(plan.Apply(el.GetString() ?? string.Empty));
                break;
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var prop in el.EnumerateObject())
                {
                    writer.WritePropertyName(redactNames ? plan.Apply(prop.Name) : prop.Name);
                    if (controlled is not null && controlled.Contains(prop.Name)) prop.Value.WriteTo(writer);
                    else Write(writer, prop.Value, plan, redactNames);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in el.EnumerateArray()) Write(writer, item, plan, redactNames);
                writer.WriteEndArray();
                break;
            default:
                // Numbers, booleans, null: a four-digit secret must not turn a port into a mask.
                el.WriteTo(writer);
                break;
        }
    }

    private sealed class Plan
    {
        private readonly List<string> _needles = [];
        private readonly HashSet<string> _wholeOnly = new(StringComparer.Ordinal);

        public bool IsEmpty => _needles.Count == 0 && _wholeOnly.Count == 0;

        public static Plan For(IReadOnlyCollection<string> secrets)
        {
            var plan = new Plan();
            foreach (var secret in secrets)
            {
                if (string.IsNullOrEmpty(secret)) continue;
                if (secret.Length < MinSubstringLength)
                {
                    plan._wholeOnly.Add(secret);
                    continue;
                }
                plan._needles.Add(secret);
                var escaped = JsonEscaped(secret);
                if (!string.Equals(escaped, secret, StringComparison.Ordinal)) plan._needles.Add(escaped);
            }
            // Longest first, so a secret that contains another one is masked whole.
            plan._needles.Sort((a, b) => b.Length.CompareTo(a.Length));
            return plan;
        }

        // One left-to-right pass rather than a Replace per value: a value that happens to be
        // part of the mask text must not be masked again inside it.
        public string Apply(string text)
        {
            if (_wholeOnly.Contains(text)) return Mask;
            if (_needles.Count == 0) return text;

            StringBuilder? sb = null;
            var i = 0;
            var copiedUpTo = 0;
            while (i < text.Length)
            {
                var hit = 0;
                foreach (var needle in _needles)
                {
                    if (string.CompareOrdinal(text, i, needle, 0, needle.Length) == 0)
                    {
                        hit = needle.Length;
                        break;
                    }
                }
                if (hit == 0)
                {
                    i++;
                    continue;
                }
                sb ??= new StringBuilder(text.Length);
                sb.Append(text, copiedUpTo, i - copiedUpTo).Append(Mask);
                i += hit;
                copiedUpTo = i;
            }
            if (sb is null) return text;
            return sb.Append(text, copiedUpTo, text.Length - copiedUpTo).ToString();
        }
    }

    /// <summary>
    /// The ways a response can spell <paramref name="secret"/> back: as is, JSON-escaped the way Python writes it
    /// (<see cref="JsonEscaped"/>) and the way .NET writes it (default and relaxed encoders), and percent-encoded.
    /// </summary>
    internal static IEnumerable<string> EncodedForms(string secret)
    {
        yield return secret;
        yield return JsonEscaped(secret);
        yield return JsonEncodedText.Encode(secret).ToString();
        yield return JsonEncodedText.Encode(secret, System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString();
        yield return Uri.EscapeDataString(secret);
    }

    /// <summary>
    /// A body cut at a read cap, with <paramref name="secrets"/> masked: every complete occurrence (in any of its
    /// <see cref="EncodedForms"/>) is masked on the whole cut text first, and then whatever the cut left at the end
    /// that is the start of one of them is dropped (<see cref="TrimPartialEcho"/>). A secret the cut went through is
    /// no longer the exact value the masking looks for, so without the second step its first part would survive.
    /// </summary>
    public static string RedactCut(string text, IReadOnlyCollection<string> secrets)
    {
        if (string.IsNullOrEmpty(text) || secrets.Count == 0) return text;
        var forms = Forms(secrets);
        return TrimPartialEcho(Plan.For(forms).Apply(text), forms);
    }

    /// <summary>
    /// <paramref name="text"/> without its longest ending that is a proper, non-empty start of one of
    /// <paramref name="secrets"/> (or of one of its <see cref="EncodedForms"/>): what a cut through an echoed secret
    /// leaves at the cut. Secrets shorter than <see cref="MinSubstringLength"/> are masked only whole, so they are not
    /// looked for here either.
    /// </summary>
    public static string TrimPartialEcho(string text, IReadOnlyCollection<string> secrets)
    {
        if (string.IsNullOrEmpty(text) || secrets.Count == 0) return text;
        var cut = 0;
        foreach (var form in Forms(secrets))
        {
            if (form.Length < MinSubstringLength) continue;
            // Only the last (form.Length - 1) characters can hold a proper start of the form; the longest wins.
            var longest = Math.Min(form.Length - 1, text.Length);
            for (var k = longest; k > cut; k--)
            {
                if (text[^k] != form[0]) continue;
                if (string.CompareOrdinal(text, text.Length - k, form, 0, k) == 0)
                {
                    cut = k;
                    break;
                }
            }
        }
        return cut == 0 ? text : text[..^cut];
    }

    private static List<string> Forms(IReadOnlyCollection<string> secrets) =>
        secrets.Where(s => !string.IsNullOrEmpty(s)).SelectMany(EncodedForms).Distinct(StringComparer.Ordinal).ToList();

    // The body of a JSON string literal as Python's json.dumps writes it (ensure_ascii on):
    // quotes, backslashes, control characters and non-ASCII escaped, everything else as is.
    internal static string JsonEscaped(string value)
    {
        var sb = new StringBuilder(value.Length + 8);
        foreach (var c in value)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                default:
                    if (c < 0x20 || c > 0x7F) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }
}
