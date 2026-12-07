using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace nashira_backend.Services.Security;

// RFC 8785 JSON Canonicalization Scheme (JCS), and a SHA-256 over it.
//
// The Hybrid integrations work binds approvals to "this exact call" by hashing the call's
// arguments. Two encodings of the same arguments ({"a":1,"b":2} and {"b":2,"a":1}, or 1.0 and 1)
// must give the same hash, and two different argument sets must not. JCS fixes the encoding:
//   - object members sorted by name, comparing UTF-16 code units;
//   - no insignificant whitespace;
//   - strings escaped exactly as ECMAScript JSON.stringify does;
//   - numbers written as ECMAScript Number.prototype.toString writes the IEEE-754 double.
//
// Input must be I-JSON (RFC 7493). This class refuses, rather than guesses at:
// duplicate member names (also when one is spelled with escapes), unpaired surrogates (escaped
// or raw), numbers that are not finite doubles, nesting deeper than MaxDepth, and input or
// canonical output larger than the byte limit (1 MiB by default, on every overload). A refusal
// is a CanonicalJsonException; a caller that binds approvals must treat it as "no approval
// possible".
//
// Numbers. RFC 8785 serializes the IEEE-754 double a number parses to, so two literals that
// round to the same double share one canonical form. For approval binding that is only
// acceptable where the literal's author could not have meant two different values. The rule
// (a looser one accepted 2^64 written out, changed its digits, and then refused its own output):
//   - an INTEGER literal written without an exponent (an optional all-zero fraction allowed) is
//     accepted only if it is already canonical: its digits equal the canonical text of the
//     double it parses to. Canonicalization therefore never changes the digits of such a
//     literal. 9007199254740993 (canonical 9007199254740992), 18446744073709551616 (canonical
//     18446744073709552000) and 1000000000000000000000 (canonical 1e+21) are refused;
//     9007199254740994 and 18446744073709552000 are accepted unchanged;
//   - a literal with a fraction or an exponent (0.1, 333333333.33333329, 1E30) is a floating-
//     point value by its own spelling and keeps the RFC's shortest-double serialization. The
//     RFC's 3.2.2 example contains exactly such literals (1E30 is not exactly representable),
//     so refusing them would not be RFC 8785.
// Every canonical output is accepted again and canonicalizes to itself (idempotence), so stored
// canonical arguments can be re-hashed. Consequence for P1: execute the canonical arguments
// (what was hashed and approved), not the raw text, so a consumer never sees digits the
// approval did not cover.
public static class CanonicalJson
{
    public const int MaxDepth = 64;

    /// <summary>The message for a member name that appears twice in one object.</summary>
    public const string DuplicateMemberMessage = "duplicate member name";

    /// <summary>The default size limit, in UTF-8 bytes, of the input (string overloads) and of the canonical output (all overloads): 1 MiB.</summary>
    public const int DefaultMaxBytes = 1024 * 1024;

    public static string Canonicalize(string json, int maxBytes = DefaultMaxBytes)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        // A raw unpaired surrogate in the .NET string cannot be UTF-8; refuse it before the size
        // count (which would substitute U+FFFD) and before the parser (which throws its own type).
        CheckWellFormed(json);
        if (Encoding.UTF8.GetByteCount(json) > maxBytes)
            throw new CanonicalJsonException("input exceeds the size limit");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = MaxDepth });
        }
        catch (JsonException)
        {
            throw new CanonicalJsonException("input is not valid JSON");
        }
        using (doc)
        {
            return Canonicalize(doc.RootElement, maxBytes);
        }
    }

    public static string Canonicalize(JsonElement element, int maxBytes = DefaultMaxBytes)
    {
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        var sb = new StringBuilder();
        try
        {
            Write(element, sb, depth: 0, maxBytes);
        }
        catch (InvalidOperationException)
        {
            // System.Text.Json refuses to materialize some malformed strings (an escaped lone
            // surrogate) as a .NET string; that is the same refusal as CheckWellFormed's.
            throw new CanonicalJsonException("string is not well-formed UTF-16");
        }
        var canonical = sb.ToString();
        if (Encoding.UTF8.GetByteCount(canonical) > maxBytes)
            throw new CanonicalJsonException("canonical form exceeds the size limit");
        return canonical;
    }

    /// <summary>Lower-case hex SHA-256 of the UTF-8 canonical form.</summary>
    public static string Sha256Hex(string json, int maxBytes = DefaultMaxBytes) => HashOf(Canonicalize(json, maxBytes));

    /// <summary>Lower-case hex SHA-256 of the UTF-8 canonical form.</summary>
    public static string Sha256Hex(JsonElement element, int maxBytes = DefaultMaxBytes) => HashOf(Canonicalize(element, maxBytes));

    private static string HashOf(string canonical) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));

    private static void Write(JsonElement e, StringBuilder sb, int depth, int maxBytes)
    {
        if (depth > MaxDepth) throw new CanonicalJsonException("input is nested too deeply");
        // The same container limit as the string overload's parser (MaxDepth containers deep), so an
        // element parsed with a looser limit is judged the same way.
        if (depth >= MaxDepth && e.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            throw new CanonicalJsonException("input is nested too deeply");
        // Every char is at least one UTF-8 byte, so more chars than maxBytes is already too large.
        if (sb.Length > maxBytes) throw new CanonicalJsonException("canonical form exceeds the size limit");

        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var members = new List<(string Name, JsonElement Value)>();
                var names = (long)sb.Length;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var p in e.EnumerateObject())
                {
                    var name = p.Name;
                    CheckWellFormed(name);
                    if (!seen.Add(name)) throw new CanonicalJsonException(DuplicateMemberMessage);
                    members.Add((name, p.Value));
                    names += name.Length;
                    if (names > maxBytes) throw new CanonicalJsonException("canonical form exceeds the size limit");
                }
                // UTF-16 code unit order, which is what string.CompareOrdinal compares.
                members.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));

                sb.Append('{');
                for (var i = 0; i < members.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    WriteString(members[i].Name, sb);
                    sb.Append(':');
                    Write(members[i].Value, sb, depth + 1, maxBytes);
                }
                sb.Append('}');
                break;
            }
            case JsonValueKind.Array:
            {
                sb.Append('[');
                var first = true;
                foreach (var item in e.EnumerateArray())
                {
                    if (!first) sb.Append(',');
                    first = false;
                    Write(item, sb, depth + 1, maxBytes);
                }
                sb.Append(']');
                break;
            }
            case JsonValueKind.String:
            {
                var value = e.GetString()!;
                if (sb.Length + (long)value.Length > maxBytes) throw new CanonicalJsonException("canonical form exceeds the size limit");
                CheckWellFormed(value);
                WriteString(value, sb);
                break;
            }
            case JsonValueKind.Number:
            {
                if (!e.TryGetDouble(out var d) || !double.IsFinite(d))
                    throw new CanonicalJsonException("number is not a finite IEEE-754 double");
                if (!PreservesIntegerLiteral(e.GetRawText(), d))
                    throw new CanonicalJsonException("integer literal is not in canonical form (not exactly representable, or its digits would change)");
                sb.Append(FormatNumber(d));
                break;
            }
            case JsonValueKind.True:
                sb.Append("true");
                break;
            case JsonValueKind.False:
                sb.Append("false");
                break;
            case JsonValueKind.Null:
                sb.Append("null");
                break;
            default:
                throw new CanonicalJsonException("unsupported JSON value");
        }
    }

    // The integer-literal rule (see the class comment). JSON number grammar: -? int frac? exp?.
    // A literal with an exponent, or with a non-zero fraction, is left to the RFC's double
    // semantics. One without, whose fraction is all zeros, must already be canonical: its integer
    // digits must equal FormatNumber of the double it parses to ("-0" counts as "0").
    internal static bool PreservesIntegerLiteral(string literal, double value)
    {
        if (literal.AsSpan().IndexOfAny('e', 'E') >= 0) return true;
        var dot = literal.IndexOf('.');
        if (dot >= 0 && literal.AsSpan(dot + 1).IndexOfAnyExcept('0') >= 0) return true; // has a real fraction
        var integerText = dot >= 0 ? literal[..dot] : literal;
        if (integerText == "-0") integerText = "0";
        return string.Equals(integerText, FormatNumber(value), StringComparison.Ordinal);
    }

    // I-JSON forbids unpaired surrogates; JSON.stringify would escape them, but two different
    // inputs could then canonicalize to text that decodes to the same replacement character.
    private static void CheckWellFormed(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1]))
                    throw new CanonicalJsonException("string contains an unpaired surrogate");
                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                throw new CanonicalJsonException("string contains an unpaired surrogate");
            }
        }
    }

    // ECMAScript JSON.stringify string escaping (RFC 8785 §3.2.2.2).
    private static void WriteString(string s, StringBuilder sb)
    {
        sb.Append('"');
        foreach (var c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20)
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else
                        sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }

    // ECMAScript Number.prototype.toString for a finite double (RFC 8785 §3.2.2.3).
    // .NET's "R" format gives the shortest digit string that round-trips, which is the digit
    // string ECMAScript uses; only the layout (where the decimal point and exponent go) differs.
    internal static string FormatNumber(double value)
    {
        if (!double.IsFinite(value)) throw new CanonicalJsonException("number is not a finite IEEE-754 double");
        if (value == 0) return "0"; // both +0 and -0

        var negative = value < 0;
        var r = Math.Abs(value).ToString("R", CultureInfo.InvariantCulture);

        // Split "d.dddE+xx" / "ddd.ddd" into a digit string and a decimal exponent n such that
        // value = 0.d1d2...dk x 10^n.
        var exponent = 0;
        var ePos = r.IndexOfAny(['E', 'e']);
        var mantissa = r;
        if (ePos >= 0)
        {
            exponent = int.Parse(r.AsSpan(ePos + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            mantissa = r[..ePos];
        }
        var dot = mantissa.IndexOf('.');
        var intLen = dot >= 0 ? dot : mantissa.Length;
        var digits = dot >= 0 ? mantissa.Remove(dot, 1) : mantissa;

        var n = intLen + exponent;
        var leading = 0;
        while (leading < digits.Length - 1 && digits[leading] == '0') leading++;
        digits = digits[leading..];
        n -= leading;
        digits = digits.TrimEnd('0');
        if (digits.Length == 0) return "0";

        var k = digits.Length;
        var sb = new StringBuilder();
        if (negative) sb.Append('-');

        if (k <= n && n <= 21)
        {
            sb.Append(digits).Append('0', n - k);
        }
        else if (0 < n && n <= 21)
        {
            sb.Append(digits, 0, n).Append('.').Append(digits, n, k - n);
        }
        else if (-6 < n && n <= 0)
        {
            sb.Append("0.").Append('0', -n).Append(digits);
        }
        else
        {
            var e = n - 1;
            sb.Append(digits[0]);
            if (k > 1) sb.Append('.').Append(digits, 1, k - 1);
            sb.Append('e').Append(e < 0 ? '-' : '+').Append(Math.Abs(e).ToString(CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }
}

public sealed class CanonicalJsonException(string message) : Exception(message);
