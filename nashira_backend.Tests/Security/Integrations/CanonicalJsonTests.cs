using System.Text;
using System.Text.Json;
using nashira_backend.Services.Security;

namespace nashira_backend.Tests.Security.Integrations;

// Hybrid P0: RFC 8785 (JCS). Vectors are the RFC's own: §3.2.2 (the value example), §3.2.3
// (sorting), and Appendix B (IEEE-754 to ECMAScript number serialization).
public class CanonicalJsonTests
{
    [Fact]
    public void Rfc8785_section_3_2_2_example()
    {
        const string input = """
            {
              "numbers": [333333333.33333329, 1E30, 4.50, 2e-3, 0.000000000000000000000000001],
              "string": "\u20ac$\u000F\u000aA'\u0042\u0022\u005c\\\"\/",
              "literals": [null, true, false]
            }
            """;
        const string expected =
            "{\"literals\":[null,true,false],\"numbers\":[333333333.3333333,1e+30,4.5,0.002,1e-27]," +
            "\"string\":\"\u20ac$\\u000f\\nA'B\\\"\\\\\\\\\\\"/\"}";

        Assert.Equal(expected, CanonicalJson.Canonicalize(input));
    }

    [Fact]
    public void Rfc8785_section_3_2_3_sorting_by_utf16_code_units()
    {
        const string input = """
            {
              "\u20ac": "Euro Sign",
              "\r": "Carriage Return",
              "\ufb33": "Hebrew Letter Dalet With Dagesh",
              "1": "One",
              "\ud83d\ude00": "Emoji: Grinning Face",
              "\u0080": "Control",
              "\u00f6": "Latin Small Letter O With Diaeresis"
            }
            """;
        var expected =
            "{\"\\r\":\"Carriage Return\",\"1\":\"One\",\"\u0080\":\"Control\"," +
            "\"\u00f6\":\"Latin Small Letter O With Diaeresis\",\"\u20ac\":\"Euro Sign\"," +
            "\"\ud83d\ude00\":\"Emoji: Grinning Face\",\"\ufb33\":\"Hebrew Letter Dalet With Dagesh\"}";

        Assert.Equal(expected, CanonicalJson.Canonicalize(input));
    }

    // RFC 8785 Appendix B: IEEE-754 bit patterns and their ECMAScript serialization.
    [Theory]
    [InlineData(0x0000000000000000UL, "0")]
    [InlineData(0x8000000000000000UL, "0")]
    [InlineData(0x0000000000000001UL, "5e-324")]
    [InlineData(0x8000000000000001UL, "-5e-324")]
    [InlineData(0x7fefffffffffffffUL, "1.7976931348623157e+308")]
    [InlineData(0xffefffffffffffffUL, "-1.7976931348623157e+308")]
    [InlineData(0x4340000000000000UL, "9007199254740992")]
    [InlineData(0xc340000000000000UL, "-9007199254740992")]
    [InlineData(0x4430000000000000UL, "295147905179352830000")]
    [InlineData(0x44b52d02c7e14af5UL, "9.999999999999997e+22")]
    [InlineData(0x44b52d02c7e14af6UL, "1e+23")]
    [InlineData(0x44b52d02c7e14af7UL, "1.0000000000000001e+23")]
    [InlineData(0x444b1ae4d6e2ef4eUL, "999999999999999700000")]
    [InlineData(0x444b1ae4d6e2ef4fUL, "999999999999999900000")]
    [InlineData(0x444b1ae4d6e2ef50UL, "1e+21")]
    [InlineData(0x3eb0c6f7a0b5ed8cUL, "9.999999999999997e-7")]
    [InlineData(0x3eb0c6f7a0b5ed8dUL, "0.000001")]
    [InlineData(0x41b3de4355555553UL, "333333333.3333332")]
    [InlineData(0x41b3de4355555554UL, "333333333.33333325")]
    [InlineData(0x41b3de4355555555UL, "333333333.3333333")]
    [InlineData(0x41b3de4355555556UL, "333333333.3333334")]
    [InlineData(0x41b3de4355555557UL, "333333333.33333343")]
    [InlineData(0xbecbf647612f3696UL, "-0.0000033333333333333333")]
    [InlineData(0x43143ff3c1cb0959UL, "1424953923781206.2")]
    public void Rfc8785_appendix_b_numbers(ulong bits, string expected)
    {
        var value = BitConverter.UInt64BitsToDouble(bits);
        Assert.Equal(expected, CanonicalJson.FormatNumber(value));
        // And through the full path, from the shortest round-trip literal.
        Assert.Equal($"[{expected}]", CanonicalJson.Canonicalize($"[{value.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}]"));
    }

    [Fact]
    public void Equal_arguments_hash_equal_and_different_arguments_do_not()
    {
        var a = CanonicalJson.Sha256Hex("""{"b":[1,2],"a":{"y":1.0,"x":"v"}}""");
        var b = CanonicalJson.Sha256Hex("""{ "a" : { "x" : "v", "y" : 1 }, "b" : [ 1, 2 ] }""");
        var c = CanonicalJson.Sha256Hex("""{"a":{"x":"v","y":1},"b":[2,1]}""");

        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
        Assert.Matches("^[0-9a-f]{64}$", a);
        // SHA-256 of the canonical text, as UTF-8.
        Assert.Equal(
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("""{"a":{"x":"v","y":1},"b":[1,2]}"""))),
            a);
    }

    [Theory]
    [InlineData("""{"a":1,"a":2}""")]                 // duplicate member
    [InlineData("""["\ud800"]""")]                    // lone high surrogate
    [InlineData("""["\udc00x"]""")]                   // lone low surrogate
    [InlineData("""{"\ud800":1}""")]                  // lone surrogate in a name
    [InlineData("[1e400]")]                           // not a finite double
    [InlineData("{not json}")]
    public void Input_that_is_not_i_json_is_refused(string input)
        => Assert.Throws<CanonicalJsonException>(() => CanonicalJson.Canonicalize(input));

    [Fact]
    public void Depth_and_size_limits_are_enforced()
    {
        var deep = new string('[', CanonicalJson.MaxDepth + 2) + new string(']', CanonicalJson.MaxDepth + 2);
        Assert.Throws<CanonicalJsonException>(() => CanonicalJson.Canonicalize(deep));
        Assert.Throws<CanonicalJsonException>(() => CanonicalJson.Canonicalize("\"" + new string('a', 100) + "\"", maxBytes: 50));
    }
}
