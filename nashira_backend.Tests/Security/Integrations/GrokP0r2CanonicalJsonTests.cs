using System.Globalization;
using System.Text;
using System.Text.Json;
using nashira_backend.Services.Security;

namespace nashira_backend.Tests.Security.Integrations;

// Round 2: the integer-literal fix, the 1 MiB string cap, and RFC 8785's UTF-16 key order.
// Exponent forms are compared to FormatNumber. Their digit strings are not invented here.
public class GrokP0r2CanonicalJsonTests
{
    [Theory]
    [InlineData("9007199254740991")]
    [InlineData("9007199254740990")]
    [InlineData("-9007199254740991")]
    [InlineData("-9007199254740994")]
    [InlineData("9007199254740992")]
    [InlineData("9007199254740996")]
    public void GrokP0r2_exact_integers_around_2_to_the_53_round_trip(string literal)
        => Assert.Equal("[" + literal + "]", CanonicalJson.Canonicalize("[" + literal + "]"));

    [Theory]
    [InlineData("-9007199254740991.0", "-9007199254740991")]
    [InlineData("9007199254740996.0", "9007199254740996")]
    [InlineData("9007199254740996.000", "9007199254740996")]
    public void GrokP0r2_a_zero_fraction_on_an_exact_integer_canonicalizes_to_that_integer(string literal, string integer)
        => Assert.Equal("[" + integer + "]", CanonicalJson.Canonicalize("[" + literal + "]"));

    [Theory]
    [InlineData("9007199254740995")]
    [InlineData("9007199254740997")]
    [InlineData("-9007199254740995")]
    [InlineData("9007199254740995.0")]
    [InlineData("-9007199254740995.000")]
    [InlineData("9007199254740993")]
    public void GrokP0r2_integers_around_2_to_the_53_that_are_not_exact_are_refused(string literal)
        => Assert.Throws<CanonicalJsonException>(() => CanonicalJson.Canonicalize("[" + literal + "]"));

    [Theory]
    [InlineData("1e21", "1E+21", "1.0e21")]
    [InlineData("1E+2", "1e2", "100")]
    [InlineData("5e-324", "5E-324")]
    [InlineData("1.7976931348623157e308", "1.7976931348623157E+308")]
    [InlineData("-0", "-0.0", "-0e0", "-0E+0")]
    [InlineData("0.1", "1e-1")]
    public void GrokP0r2_exponent_spellings_of_one_double_canonicalize_the_same(params string[] literals)
    {
        var forms = literals.Select(literal => CanonicalJson.Canonicalize("[" + literal + "]")).ToArray();
        Assert.All(forms, form => Assert.Equal(forms[0], form));
        var parsed = double.Parse(literals[0], CultureInfo.InvariantCulture);
        Assert.Equal("[" + CanonicalJson.FormatNumber(parsed) + "]", forms[0]);
    }

    [Theory]
    [InlineData("1e309")]
    [InlineData("-1e309")]
    [InlineData("1E+400")]
    public void GrokP0r2_an_exponent_that_overflows_binary64_is_refused(string literal)
        => Assert.Throws<CanonicalJsonException>(() => CanonicalJson.Canonicalize("[" + literal + "]"));

    [Fact]
    public void GrokP0r2_an_exponent_on_a_non_representable_integer_keeps_double_semantics()
    {
        var canonical = CanonicalJson.Canonicalize("[9007199254740993e0]");
        var parsed = double.Parse("9007199254740993e0", CultureInfo.InvariantCulture);
        Assert.Equal("[" + CanonicalJson.FormatNumber(parsed) + "]", canonical);
        Assert.Equal(canonical, CanonicalJson.Canonicalize("[9007199254740993E+0]"));
    }

    [Fact]
    public void GrokP0r2_the_json_element_and_hash_overloads_refuse_the_raw_non_representable_literal()
    {
        using var doc = JsonDocument.Parse("[9007199254740993]");
        Assert.Equal("9007199254740993", doc.RootElement[0].GetRawText());
        Assert.Throws<CanonicalJsonException>(() => CanonicalJson.Canonicalize(doc.RootElement));
        Assert.Throws<CanonicalJsonException>(() => CanonicalJson.Sha256Hex(doc.RootElement));

        using var exact = JsonDocument.Parse("[9007199254740991]");
        Assert.Equal(CanonicalJson.Canonicalize("[9007199254740991]"), CanonicalJson.Canonicalize(exact.RootElement));
        Assert.Equal(CanonicalJson.Sha256Hex("[9007199254740991]"), CanonicalJson.Sha256Hex(exact.RootElement));
    }

    [Theory]
    [InlineData("{\"a\":1,\"\\u0061\":2}")]
    [InlineData("{\"\\uD800\\uDC00\":1,\"\\uD800\\uDC00\":2}")]
    public void GrokP0r2_duplicate_keys_that_differ_only_by_escaping_are_refused(string input)
    {
        Assert.Throws<CanonicalJsonException>(() => CanonicalJson.Canonicalize(input));
        Assert.Throws<CanonicalJsonException>(() => CanonicalJson.Sha256Hex(input));
    }

    [Fact]
    public void GrokP0r2_the_hash_overload_refuses_a_raw_unpaired_surrogate()
    {
        var lone = "[\"" + (char)0xD800 + "\"]";
        Assert.Throws<CanonicalJsonException>(() => CanonicalJson.Sha256Hex(lone));
        Assert.Throws<CanonicalJsonException>(() => CanonicalJson.Canonicalize("[\"" + (char)0xDC00 + "\"]"));
    }

    [Fact]
    public void GrokP0r2_object_nesting_of_64_is_accepted_and_65_is_refused()
    {
        static string Nested(int depth)
        {
            var sb = new StringBuilder();
            for (var i = 0; i < depth; i++) sb.Append("{\"k\":");
            sb.Append('1');
            for (var i = 0; i < depth; i++) sb.Append('}');
            return sb.ToString();
        }

        Assert.Equal(Nested(CanonicalJson.MaxDepth), CanonicalJson.Canonicalize(Nested(CanonicalJson.MaxDepth)));
        Assert.Throws<CanonicalJsonException>(() => CanonicalJson.Canonicalize(Nested(CanonicalJson.MaxDepth + 1)));
        Assert.Throws<CanonicalJsonException>(() => CanonicalJson.Sha256Hex(Nested(CanonicalJson.MaxDepth + 1)));
    }

    [Fact]
    public void GrokP0r2_the_string_overload_accepts_exactly_one_mebibyte_and_refuses_one_more_byte()
    {
        var payload = new string('a', CanonicalJson.DefaultMaxBytes - 2);
        var exact = "\"" + payload + "\"";
        Assert.Equal(CanonicalJson.DefaultMaxBytes, Encoding.UTF8.GetByteCount(exact));
        Assert.Equal(exact, CanonicalJson.Canonicalize(exact));
        Assert.Equal(
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(exact))),
            CanonicalJson.Sha256Hex(exact));

        var over = "\"" + payload + "a\"";
        Assert.Equal(CanonicalJson.DefaultMaxBytes + 1, Encoding.UTF8.GetByteCount(over));
        Assert.Throws<CanonicalJsonException>(() => CanonicalJson.Canonicalize(over));
        Assert.Throws<CanonicalJsonException>(() => CanonicalJson.Sha256Hex(over));
    }

    [Fact]
    public void GrokP0r2_object_keys_sort_by_utf16_code_units()
    {
        var canon = CanonicalJson.Canonicalize("{\"\\uFFFF\":1,\"\\uD800\\uDC00\":2,\"a\":3,\"A\":4}");
        var supplementary = char.ConvertFromUtf32(0x10000);
        var ffff = "\uFFFF";
        Assert.True(canon.IndexOf(supplementary, StringComparison.Ordinal) >= 0);
        Assert.True(
            canon.IndexOf(supplementary, StringComparison.Ordinal) < canon.IndexOf(ffff, StringComparison.Ordinal));
        Assert.True(canon.IndexOf("\"A\"", StringComparison.Ordinal) < canon.IndexOf("\"a\"", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("[+1]")]
    [InlineData("[01]")]
    [InlineData("[-]")]
    public void GrokP0r2_a_number_outside_the_json_grammar_is_refused(string input)
        => Assert.Throws<CanonicalJsonException>(() => CanonicalJson.Canonicalize(input));
}
