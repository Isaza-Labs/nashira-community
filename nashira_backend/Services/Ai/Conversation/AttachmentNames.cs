using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;

namespace nashira_backend.Services.Ai.Conversation;

/// <summary>
/// An attached file's name as the model reads it outside a fence. The sender chose the name, so it is outside text: it
/// must not be able to spell a fence marker, end the line it is on, or fill the prompt. The stored name never changes.
/// <para>
/// A shown name that differs from the stored one carries a suffix derived from the stored name (a SHA-256 prefix), so
/// two different files are never shown under the same name. The shown names of a conversation's attachments are
/// computed for the whole set at once (<see cref="ShownNames"/>): a shown name that would equal another attachment's
/// stored or shown name gets a longer suffix. The prompt, the history note, parse_file and its errors all use that one
/// computation.
/// </para>
/// <para>
/// parse_file finds a file by its shown name, or by its exact stored name unless that name ends the way a suffix does
/// (<see cref="CanBeNamedExactly"/>). That is what keeps a request from reaching another file: a shown name with a
/// suffix ends in "#" and at least 16 hex digits, so it can only equal a stored name that ends that way too (which is
/// never matched exactly), or another shown name, which differs in its suffix unless two SHA-256 prefixes collide.
/// </para>
/// </summary>
public static class AttachmentNames
{
    public const int MaxDisplayChars = 120;

    /// <summary>The suffix length a changed name starts with; a contested one doubles it, up to the whole hash.</summary>
    public const int SuffixChars = 16;
    private const int MaxSuffixChars = 64;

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
    /// The one name an attached file is kept under: trimmed, and "attachment" for a blank one. The prompt, the turn
    /// scope, the persisted row and the history note all use it.
    /// </summary>
    public static string Normalize(string? filename) =>
        string.IsNullOrWhiteSpace(filename) ? "attachment" : filename.Trim();

    /// <summary>
    /// A name that is shown as it is stored: <see cref="Bare"/> leaves it unchanged and it does not end the way a
    /// suffix does. Every ordinary file name is one.
    /// </summary>
    public static bool IsOrdinary(string name) => Bare(name) == name && !EndsLikeSuffix(name);

    /// <summary>
    /// Whether parse_file may find the file by its exact stored name: unless the name ends the way a suffix does (it
    /// could then be a name chosen to equal another file's shown name, now or in an earlier turn).
    /// </summary>
    public static bool CanBeNamedExactly(string name) => !EndsLikeSuffix(name);

    /// <summary>
    /// The name shown when the file is the only one considered (no contest): the stored name when ordinary, otherwise
    /// the bare form, " #" and a 16-character suffix ("#" and the suffix when nothing of the name is left to show).
    /// </summary>
    public static string Display(string name) => ShownAs(name, IsOrdinary(name) ? 0 : SuffixChars);

    /// <summary>
    /// The shown name of every attachment in the set (keys: the stored names, matched case-insensitively). An ordinary
    /// name is shown as it is. Any other starts with a 16-character suffix, and a shown name equal to another
    /// attachment's stored or shown name doubles its suffix until it is not (or the whole hash is used).
    /// </summary>
    public static IReadOnlyDictionary<string, string> ShownNames(IEnumerable<string> storedNames)
    {
        var names = storedNames.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var length = names.ToDictionary(n => n, n => IsOrdinary(n) ? 0 : SuffixChars, StringComparer.OrdinalIgnoreCase);
        string Shown(string n) => ShownAs(n, length[n]);

        while (true)
        {
            var contested = names
                .Where(n => length[n] is > 0 and < MaxSuffixChars
                    && names.Any(o => !Same(o, n) && (Same(Shown(n), o) || Same(Shown(n), Shown(o)))))
                .ToList();
            if (contested.Count == 0) break;
            foreach (var n in contested) length[n] *= 2;
        }
        return names.ToDictionary(n => n, Shown, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The names of every attachment of the conversation: this turn's first, then earlier turns' not replaced by one (a
    /// file of this turn that could not be read replaces one too, and is not listed itself).
    /// </summary>
    public static async Task<List<string>> CurrentAsync(AppDbContext db, AgentTurnScope turn, CancellationToken ct)
    {
        var current = turn.AttachmentNames.ToList();
        if (turn.ConversationId is not { } conversationId) return current;
        var persisted = await db.ConversationAttachments.AsNoTracking()
            .Where(a => a.ConversationId == conversationId && a.IsActive)
            .Select(a => a.Filename)
            .ToListAsync(ct);
        return current
            .Concat(persisted.Where(p => !current.Contains(p, StringComparer.OrdinalIgnoreCase)
                && !turn.UnreadableAttachmentNames.Contains(p, StringComparer.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// The first <paramref name="chars"/> lowercase hex characters of the SHA-256 of the stored name's UTF-8 bytes: hex
    /// digits only, so it can carry no angle bracket, line break or marker text.
    /// </summary>
    public static string Suffix(string name, int chars = SuffixChars) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..chars];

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

    /// <summary>A shown name as a quoted string literal, the way the prompt writes it (and parse_file takes it).</summary>
    public static string Quote(string shown) => JsonSerializer.Serialize(shown, Json);

    /// <summary>The <see cref="Display"/> form as a quoted string literal.</summary>
    public static string Literal(string name) => Quote(Display(name));

    private static string ShownAs(string name, int suffixChars)
    {
        if (suffixChars == 0) return name;
        var bare = Bare(name);
        return (bare.Length == 0 ? "#" : bare + " #") + Suffix(name, suffixChars);
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // "#" and at least 8 hex digits at the end, after a space or at the start: the shape a suffix gives a shown name,
    // at any of its lengths, and the 8-character suffix earlier shown names had. A stored name ending this way is never
    // matched exactly, so an old shown name can never reach a file stored under that string.
    private static readonly Regex EndsLikeASuffix = new("(?i)(?:^| )#[0-9a-f]{8,}$", RegexOptions.None, TimeSpan.FromMilliseconds(100));

    // A name too costly to search counts as one (it is then shown with a suffix and never matched exactly).
    private static bool EndsLikeSuffix(string name)
    {
        try { return EndsLikeASuffix.IsMatch(name); }
        catch (RegexMatchTimeoutException) { return true; }
    }
}
