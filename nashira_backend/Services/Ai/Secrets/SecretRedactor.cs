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
    /// <para><paramref name="untrustedContainers"/>: properties (at any depth) whose value is an untrusted party's own
    /// structure rather than part of the envelope — a device's <c>parsed</c> output, whose property names are whatever
    /// the device printed (a <c>&lt;password&gt; : failed</c> line parses into a property NAMED by the password). Inside
    /// them names are masked like values (a masked name is numbered when it would repeat one already written).</para>
    public static JsonElement RedactValues(
        JsonElement element, IReadOnlyCollection<string> secrets, IReadOnlySet<string>? controlled = null,
        IReadOnlySet<string>? untrustedContainers = null)
    {
        if (secrets.Count == 0 || element.ValueKind == JsonValueKind.Undefined) return element;
        var plan = Plan.For(secrets);
        if (plan.IsEmpty) return element;

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
            Write(writer, element, plan, redactNames: false, controlled, untrustedContainers);
        using var doc = JsonDocument.Parse(buffer.ToArray());
        return doc.RootElement.Clone();
    }

    /// <summary>
    /// The containers of an SSH result envelope (the ssh step's output, <c>device_connect</c>'s result) that hold a
    /// device's own structure: <c>parsed</c> (a command's structured output). Every other property name of the envelope
    /// is written by the backend.
    /// </summary>
    public static readonly IReadOnlySet<string> SshUntrustedContainers =
        new HashSet<string>(StringComparer.Ordinal) { "parsed" };

    /// <summary>
    /// An SSH result envelope with <paramref name="material"/> masked: string values everywhere, and property names
    /// inside the device's own structures (<see cref="SshUntrustedContainers"/>); the envelope's names and the
    /// <paramref name="controlled"/> status identifiers are kept. Null when, even so, a property name still holds
    /// material (<see cref="NameEchoesSecret"/>): the result is then withheld by the caller rather than delivered.
    /// </summary>
    public static JsonElement? RedactSshEnvelope(JsonElement element, IReadOnlyCollection<string> material, IReadOnlySet<string> controlled)
    {
        var redacted = RedactValues(element, material, controlled, SshUntrustedContainers);
        return NameEchoesSecret(redacted, material, exactNames: false) ? null : redacted;
    }

    /// <summary>
    /// Below this length a secret found inside a property name is taken for a coincidence (a token "status", a
    /// password "data"); at or above it, for the secret itself echoed as a name.
    /// </summary>
    internal const int EchoedNameMinLength = 16;

    /// <summary>
    /// True when a property name anywhere in <paramref name="element"/> holds one of <paramref name="secrets"/> (in any
    /// of its <see cref="EncodedForms"/>) — material echoed as a name, which <see cref="RedactValues"/> (names
    /// untouched) would let through: a name that CONTAINS a secret of <see cref="EchoedNameMinLength"/> characters or
    /// more, or (with <paramref name="exactNames"/>) a name that IS a secret of <see cref="MinSubstringLength"/>
    /// characters or more (<c>{"sessions":{"p4ssw0rd":"active"}}</c>). Inside a longer name a short secret is taken
    /// for a coincidence (a token "data" in "metadata"); a whole name equal to it is not. A caller whose envelope names
    /// are its own (the SSH result: they are written by the backend, never echoed) passes <c>exactNames: false</c>.
    /// </summary>
    public static bool NameEchoesSecret(JsonElement element, IReadOnlyCollection<string> secrets, bool exactNames = true)
    {
        var forms = Forms(secrets);
        var contained = forms.Where(s => s.Length >= EchoedNameMinLength).ToList();
        var exact = exactNames
            ? forms.Where(s => s.Length >= MinSubstringLength).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        return (contained.Count > 0 || exact.Count > 0) && NameHoldsAny(element, contained, exact);
    }

    private static bool NameHoldsAny(JsonElement el, List<string> contained, HashSet<string> exact) => el.ValueKind switch
    {
        JsonValueKind.Object => el.EnumerateObject().Any(p =>
            exact.Contains(p.Name) || exact.Contains(p.Name.Trim())
            || contained.Any(n => p.Name.Contains(n, StringComparison.Ordinal))
            || NameHoldsAny(p.Value, contained, exact)),
        JsonValueKind.Array => el.EnumerateArray().Any(item => NameHoldsAny(item, contained, exact)),
        _ => false,
    };

    // `controlled` applies to the top level only: the same name deeper in (a device's parsed output) is device data.
    // `untrusted`: property names below which names are masked too (see RedactValues).
    private static void Write(Utf8JsonWriter writer, JsonElement el, Plan plan, bool redactNames = true,
        IReadOnlySet<string>? controlled = null, IReadOnlySet<string>? untrusted = null)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.String:
                writer.WriteStringValue(plan.Apply(el.GetString() ?? string.Empty));
                break;
            case JsonValueKind.Object:
                writer.WriteStartObject();
                HashSet<string>? written = null;
                var masked = 0;
                foreach (var prop in el.EnumerateObject())
                {
                    var name = redactNames ? plan.Apply(prop.Name) : prop.Name;
                    if (!string.Equals(name, prop.Name, StringComparison.Ordinal))
                    {
                        // A masked name that would repeat another of the object's names (an original one, or one masked
                        // before it) is numbered, so the object keeps distinct names.
                        written ??= new HashSet<string>(el.EnumerateObject().Select(p => p.Name), StringComparer.Ordinal);
                        while (written.Contains(name)) name = $"{Mask}#{++masked}";
                        written.Add(name);
                    }
                    writer.WritePropertyName(name);
                    if (controlled is not null && controlled.Contains(prop.Name)) prop.Value.WriteTo(writer);
                    else Write(writer, prop.Value, plan, redactNames || untrusted is not null && untrusted.Contains(prop.Name),
                        controlled: null, untrusted);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in el.EnumerateArray()) Write(writer, item, plan, redactNames, controlled: null, untrusted);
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
                foreach (var form in MultilineForms(secret))
                {
                    plan._needles.Add(form);
                    var escaped = JsonEscaped(form);
                    if (!string.Equals(escaped, form, StringComparison.Ordinal)) plan._needles.Add(escaped);
                }
            }
            // Longest first, so a secret that contains another one is masked whole.
            var ordered = plan._needles.Distinct(StringComparer.Ordinal).OrderByDescending(n => n.Length).ToList();
            plan._needles.Clear();
            plan._needles.AddRange(ordered);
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

    /// <summary>Below this length a line of a multi-line secret is not masked on its own (a short line is too common).</summary>
    internal const int MinSecretLineLength = 16;

    /// <summary>
    /// A secret as written, and — when it spans lines (a PEM private key) — the forms an echo of it can take: its line
    /// breaks as LF, CRLF or CR, its lines run together, and each line of <see cref="MinSecretLineLength"/> characters or
    /// more on its own (a key's base64 body lines; a device or terminal that rewraps the key echoes it line by line).
    /// The PEM armor lines (<c>-----BEGIN …-----</c>) are public and are not masked on their own. In recognized PEM
    /// material (a <c>-----BEGIN …-----</c> armor line) a shorter body line — the final base64 line usually is one — is
    /// key material too: masked on its own from <see cref="MinSubstringLength"/> characters, and, whatever its length,
    /// together with the body line before it and with the armor line after it, in each line-break form. An ordinary
    /// multi-line secret keeps the rule above: a short line of it is too common to mask on its own.
    /// </summary>
    internal static IEnumerable<string> MultilineForms(string secret)
    {
        yield return secret;
        if (secret.IndexOfAny(['\r', '\n']) < 0) yield break;
        var lines = secret.Split(["\r\n", "\n", "\r"], StringSplitOptions.None);
        yield return string.Join("\n", lines);
        yield return string.Join("\r\n", lines);
        yield return string.Join("\r", lines);
        var trimmed = lines.Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var body = trimmed.Where(l => !IsArmor(l)).ToList();
        var joined = string.Concat(body);
        if (joined.Length >= MinSecretLineLength) yield return joined;
        foreach (var line in body)
            if (line.Length >= MinSecretLineLength) yield return line;

        if (!trimmed.Any(l => l.StartsWith("-----BEGIN ", StringComparison.Ordinal))) yield break;
        string[] breaks = ["\n", "\r\n", "\r"];
        for (var i = 0; i < trimmed.Count; i++)
        {
            var line = trimmed[i];
            if (IsArmor(line) || line.Length >= MinSecretLineLength) continue;
            if (line.Length >= MinSubstringLength) yield return line;
            foreach (var br in breaks)
            {
                if (i > 0 && !IsArmor(trimmed[i - 1])) yield return trimmed[i - 1] + br + line;
                if (i + 1 < trimmed.Count && IsArmor(trimmed[i + 1])) yield return line + br + trimmed[i + 1];
            }
        }

        static bool IsArmor(string l) => l.StartsWith("-----", StringComparison.Ordinal);
    }

    /// <summary>
    /// The ways a response can spell <paramref name="secret"/> back: as is, JSON-escaped the way Python writes it
    /// (<see cref="JsonEscaped"/>) and the way .NET writes it (default and relaxed encoders), and percent-encoded.
    /// </summary>
    internal static IEnumerable<string> EncodedForms(string secret)
    {
        yield return secret;
        var jsonForms = new[]
        {
            JsonEscaped(secret),
            JsonEncodedText.Encode(secret).ToString(),
            JsonEncodedText.Encode(secret, System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString(),
        };
        foreach (var form in jsonForms)
        {
            yield return form;
            // A JSON writer that escapes the solidus (PHP's json_encode, some Java ones) writes "/" as "\/".
            if (form.Contains('/')) yield return form.Replace("/", "\\/", StringComparison.Ordinal);
            // A writer that spells \uXXXX escapes with lower-case hex digits (+, <: Python's json, Go's
            // encoding/json, most JavaScript ones), where .NET writes upper case.
            var lower = LowerUnicodeEscapes(form);
            if (!string.Equals(lower, form, StringComparison.Ordinal))
            {
                yield return lower;
                if (lower.Contains('/')) yield return lower.Replace("/", "\\/", StringComparison.Ordinal);
            }
        }
        if (secret.Contains('/')) yield return secret.Replace("/", "\\/", StringComparison.Ordinal);
        // Percent-encoded as a URI component (upper- and lower-case hex) and as a form value (space as '+').
        var uri = Uri.EscapeDataString(secret);
        yield return uri;
        yield return LowerHex(uri);
        // The percent-encoded value as a URI shows it (Uri.ToString(), the request line an upstream echoes): the escapes
        // whose character changes no meaning there (a space, a non-ASCII letter) shown decoded, the reserved ones kept
        // ("a b%2Fc%2Bd"). A value resolved into a request's query is sent encoded, so this is how its echo reads.
        if (ShownInQuery(uri) is { } shown && !string.Equals(shown, uri, StringComparison.Ordinal))
        {
            yield return shown;
            yield return LowerHex(shown);
        }
        var form1 = System.Net.WebUtility.UrlEncode(secret);
        yield return form1;
        yield return LowerHex(form1);
    }

    // Null when no URI can hold it (past the length a URI may have): the other forms still stand.
    private static string? ShownInQuery(string escaped)
    {
        try
        {
            return new Uri("http://h/?" + escaped).GetComponents(UriComponents.Query, UriFormat.SafeUnescaped);
        }
        catch (Exception ex) when (ex is UriFormatException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    // + → +: every \uXXXX escape of a JSON-escaped form with lower-case hex digits. Escapes are read in pairs,
    // so an escaped backslash followed by "u" (a literal backslash and "u0041") is left as it is.
    internal static string LowerUnicodeEscapes(string escaped)
    {
        if (!escaped.Contains("\\u", StringComparison.Ordinal)) return escaped;
        var chars = escaped.ToCharArray();
        for (var i = 0; i < chars.Length - 1; i++)
        {
            if (chars[i] != '\\') continue;
            if (chars[i + 1] == 'u' && i + 5 < chars.Length)
                for (var k = i + 2; k <= i + 5; k++)
                    chars[k] = char.ToLowerInvariant(chars[k]);
            i++;
        }
        return new string(chars);
    }

    // %2F → %2f: a percent-encoded form with lower-case hex digits, as some servers write it.
    private static string LowerHex(string encoded)
    {
        if (!encoded.Contains('%')) return encoded;
        var chars = encoded.ToCharArray();
        for (var i = 0; i + 2 < chars.Length; i++)
            if (chars[i] == '%')
            {
                chars[i + 1] = char.ToLowerInvariant(chars[i + 1]);
                chars[i + 2] = char.ToLowerInvariant(chars[i + 2]);
            }
        return new string(chars);
    }

    /// <summary>
    /// Every form in which <paramref name="secrets"/> can come back (<see cref="EncodedForms"/>), for masking a
    /// response's body and headers: each value as sent, JSON-escaped (solidus escaped or not), percent-encoded.
    /// </summary>
    public static IReadOnlyCollection<string> EchoForms(IReadOnlyCollection<string> secrets) => Forms(secrets);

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
