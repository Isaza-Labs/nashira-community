using System.Text.Json;

namespace nashira_backend.Services.Ai.Conversation;

/// <summary>
/// An attached file's name as the model reads it outside a fence. The sender chose the name, so it is outside text: it
/// must not be able to spell a fence marker, end the line it is on, or fill the prompt. The stored name never changes;
/// parse_file accepts either the stored name or this display form (<see cref="Matches"/>).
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
    /// The name with control and format characters (C0 and C1 controls such as U+0085, bidi controls, zero-width
    /// characters) removed, the line and paragraph separators U+2028 and U+2029 written as spaces, '&lt;' and '&gt;' written as
    /// '‹' and '›' (no fence marker can be spelled without them, and no escape the model would read back as them is
    /// left), and cut to <see cref="MaxDisplayChars"/> characters with an ellipsis.
    /// </summary>
    public static string Display(string name)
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

    /// <summary>Whether <paramref name="requested"/> names the stored attachment <paramref name="stored"/>: by its name or its display form.</summary>
    public static bool Matches(string stored, string requested) =>
        string.Equals(stored, requested, StringComparison.OrdinalIgnoreCase)
        || string.Equals(Display(stored), requested, StringComparison.OrdinalIgnoreCase);
}
