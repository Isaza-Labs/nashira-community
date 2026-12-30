using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace nashira_backend.Services.Ai.Conversation;

/// <summary>
/// An attached file's name as the model reads it outside a fence. The sender chose the name, so it is outside text: it
/// must not be able to spell a fence marker, end the line it is on, or fill the prompt. The stored name never changes.
/// A shown name that differs from the stored one carries a short suffix derived from the stored name, so two different
/// files are never shown under the same name; parse_file takes the stored name or the shown one.
/// </summary>
public static class AttachmentNames
{
    public const int MaxDisplayChars = 120;

    // Written by code, not as escapes: a line or paragraph separator would break the header line it is shown on.
    private const char LineSeparator = (char)0x2028;
    private const char ParagraphSeparator = (char)0x2029;

    private static readonly JsonSerializerOptions Json = new()
    {
        // Quotes, backslashes and control characters are escaped; apostrophes, ampersands and non-ASCII letters are
        // written as they are, so an ordinary name reads as itself.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// The name as the model is shown it: the stored name itself when <see cref="Bare"/> leaves it as it is (an ordinary
    /// name reads as before), otherwise the bare form followed by " #" and <see cref="Suffix"/> (only "#" and the suffix
    /// when nothing of the name is left to show). A stored name that already ends the way a suffix does gets one of its
    /// own too, so no stored name can pass for another file's shown name. Deterministic, and unique to the stored name
    /// up to the suffix.
    /// </summary>
    public static string Display(string name)
    {
        var bare = Bare(name);
        if (bare == name && !EndsLikeSuffix(name)) return name;
        return (bare.Length == 0 ? "#" : bare + " #") + Suffix(name);
    }

    // " #" or a leading "#", then 8 hex digits, at the end: the shape Display gives a shown name.
    private static readonly Regex EndsLikeASuffix = new("(?i)(?:^| )#[0-9a-f]{8}$", RegexOptions.None, TimeSpan.FromMilliseconds(100));

    // A name too costly to search gets a suffix (it is then shown under a name of its own either way).
    private static bool EndsLikeSuffix(string name)
    {
        try { return EndsLikeASuffix.IsMatch(name); }
        catch (RegexMatchTimeoutException) { return true; }
    }

    /// <summary>
    /// The first 8 lowercase hex characters of the SHA-256 of the stored name's UTF-8 bytes: hex digits only, so it can
    /// carry no angle bracket, line break or marker text.
    /// </summary>
    public static string Suffix(string name) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..8];

    /// <summary>
    /// The name with control and format characters (C0 and C1 controls such as U+0085, bidi controls, zero-width
    /// characters) removed, the line and paragraph separators U+2028 and U+2029 written as spaces, '&lt;' and '&gt;' written as
    /// '‹' and '›' (no fence marker can be spelled without them, and no escape the model would read back as them is
    /// left), and cut to <see cref="MaxDisplayChars"/> characters with an ellipsis.
    /// </summary>
    public static string Bare(string name)
    {
        var text = Enforcement.ResultScreening.Strip(name)
            .Replace(LineSeparator, ' ').Replace(ParagraphSeparator, ' ')
            .Replace('<', '‹').Replace('>', '›');
        if (text.Length <= MaxDisplayChars) return text;
        var cut = char.IsHighSurrogate(text[MaxDisplayChars - 1]) ? MaxDisplayChars - 1 : MaxDisplayChars;
        return text[..cut] + "…";
    }

    /// <summary>The display form as a quoted string literal, the way the prompt shows it (and parse_file takes it).</summary>
    public static string Literal(string name) => JsonSerializer.Serialize(Display(name), Json);
}
