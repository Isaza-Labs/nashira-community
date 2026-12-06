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
// duplicate member names, lone surrogates, numbers that are not finite doubles, nesting deeper
// than MaxDepth, and input larger than the caller's byte limit. A refusal is a
// CanonicalJsonException; a caller that binds approvals must treat it as "no approval possible".
public static class CanonicalJson
{
    public const int MaxDepth = 64;

    /// <summary>The default input size limit for <see cref="Canonicalize(string,int)"/>: 1 MiB of UTF-8.</summary>
    public const int DefaultMaxBytes = 1024 * 1024;

    public static string Canonicalize(string json, int maxBytes = DefaultMaxBytes)
    {
        ArgumentNullException.ThrowIfNull(json);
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
            return Canonicalize(doc.RootElement);
        }
    }

    public static string Canonicalize(JsonElement element)
    {
        var sb = new StringBuilder();
        try
        {
            Write(element, sb, depth: 0);
        }
        catch (InvalidOperationException)
        {
            // System.Text.Json refuses to materialize some malformed strings (an escaped lone
            // surrogate) as a .NET string; that is the same refusal as CheckWellFormed's.
            throw new CanonicalJsonException("string is not well-formed UTF-16");
        }
        return sb.ToString();
    }

    /// <summary>Lower-case hex SHA-256 of the UTF-8 canonical form.</summary>
    public static string Sha256Hex(string json, int maxBytes = DefaultMaxBytes) => HashOf(Canonicalize(json, maxBytes));

    /// <summary>Lower-case hex SHA-256 of the UTF-8 canonical form.</summary>
    public static string Sha256Hex(JsonElement element) => HashOf(Canonicalize(element));

    private static string HashOf(string canonical) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));

    private static void Write(JsonElement e, StringBuilder sb, int depth)
    {
        if (depth > MaxDepth) throw new CanonicalJsonException("input is nested too deeply");

        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var members = new List<(string Name, JsonElement Value)>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var p in e.EnumerateObject())
                {
                    var name = p.Name;
                    CheckWellFormed(name);
                    if (!seen.Add(name)) throw new CanonicalJsonException("duplicate member name");
                    members.Add((name, p.Value));
                }
                // UTF-16 code unit order, which is what string.CompareOrdinal compares.
                members.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));

                sb.Append('{');
                for (var i = 0; i < members.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    WriteString(members[i].Name, sb);
                    sb.Append(':');
                    Write(members[i].Value, sb, depth + 1);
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
                    Write(item, sb, depth + 1);
                }
                sb.Append(']');
                break;
            }
            case JsonValueKind.String:
            {
                var value = e.GetString()!;
                CheckWellFormed(value);
                WriteString(value, sb);
                break;
            }
            case JsonValueKind.Number:
            {
                if (!e.TryGetDouble(out var d) || !double.IsFinite(d))
                    throw new CanonicalJsonException("number is not a finite IEEE-754 double");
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
