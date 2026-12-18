using System.Text.RegularExpressions;
using nashira_backend.Data.Models;

namespace nashira_backend.Services.Ai.Enforcement;

/// <summary>
/// Nashira's own first guess at a tool's risk tier, from facts it can see: an API operation's HTTP
/// method, and the words in a tool's name and description. It is deterministic, does not believe
/// the server, and leans strict:
/// - a destructive verb anywhere in the name or the description makes the tool destructive;
/// - a write verb in the name makes it write;
/// - it is read only when the name's leading word is a read verb and the description has no write
///   verb; anything else (an unknown leading verb such as <c>clear_list</c> or <c>db_query</c>) is write.
/// Words are matched with their common inflections (deletes, deleting, dropped, applies, modified).
/// A server hint may only raise the tier (a destructive hint); a read-only hint never lowers it. An
/// admin can override the result (lowering is admin only).
/// </summary>
public static partial class TierHeuristic
{
    private static readonly HashSet<string> DestructiveWords = new(StringComparer.Ordinal)
    {
        "delete", "drop", "destroy", "remove", "purge", "wipe", "truncate", "revoke", "terminate",
        "shutdown", "reboot", "format", "kill", "erase", "uninstall", "deprovision", "decommission",
        // The same acts as nouns ("deletion of the database").
        "deletion", "removal", "destruction", "erasure", "termination", "truncation", "teardown", "wipeout",
        // B7 (auditoría hybrid-p1): acciones destructivas que faltaban.
        "expire", "quarantine",
    };

    private static readonly HashSet<string> WriteWords = new(StringComparer.Ordinal)
    {
        "create", "update", "set", "write", "put", "post", "patch", "send", "exec", "execute", "run",
        "apply", "deploy", "restart", "start", "stop", "move", "rename", "merge", "push", "assign",
        "add", "insert", "upload", "edit", "modify", "change", "enable", "disable", "approve",
        "reject", "close", "open", "submit", "trigger", "invoke", "sync", "import", "publish",
        "rollback", "reset", "commit", "grant", "transfer", "pay", "notify", "email", "message",
        "clear", "save", "flush", "replace", "upsert", "cancel", "toggle", "prune", "archive", "rotate",
        "mutate", "restore", "migrate", "lock", "unlock", "ban", "block", "unblock", "suspend", "resume",
        "deactivate", "activate", "register", "unregister", "increment", "decrement",
        // B7 (auditoría hybrid-p1): verbos de dinero, mensajería y cuentas que faltaban. Sin ellos un
        // nombre como `lookup_and_refund` quedaba en Read porque el verbo peligroso no estaba listado.
        // dinero y facturación
        "charge", "refund", "capture", "void", "chargeback", "payout", "withdraw", "deposit",
        "wire", "remit", "bill", "invoice", "subscribe", "unsubscribe",
        // mensajería y difusión
        "invite", "share", "forward", "reply", "broadcast", "comment", "dm", "dispatch",
        // cuentas, accesos y orquestación
        "escalate", "impersonate", "promote", "demote", "provision", "deprovision", "enqueue", "schedule",
    };

    // Verbs only: a read-sounding noun (status, info, health) as the leading word is not enough.
    private static readonly HashSet<string> ReadVerbs = new(StringComparer.Ordinal)
    {
        "get", "list", "read", "search", "describe", "show", "fetch", "query", "find", "lookup",
        "view", "inspect", "check", "count", "ping",
    };

    private static readonly HashSet<string> ReadMethods = new(StringComparer.OrdinalIgnoreCase) { "GET", "HEAD", "OPTIONS" };

    /// <summary>The tier for an MCP tool from its name and description, raised (never lowered) by a destructive hint.</summary>
    public static string ForMcpTool(string name, string? description, bool destructiveHint)
    {
        var cleanName = Normalize(name);
        var cleanDescription = Normalize(description);
        var tier = FromWords(Words(cleanName), WithNameStems(Words(cleanName)), WithStems(Words(cleanDescription)));
        // A word spelled with look-alike letters from another script cannot be read for what it says,
        // so it can never leave a tool at read.
        if (tier == ToolRiskTier.Read && (MixesScripts(cleanName) || MixesScripts(cleanDescription))) tier = ToolRiskTier.Write;
        return destructiveHint ? Max(tier, ToolRiskTier.Destructive) : tier;
    }

    /// <summary>
    /// The tier for an API operation: GET, HEAD and OPTIONS read; DELETE is destructive; anything else
    /// writes. The operation id's words can only raise it: a GET named <c>deleteUser</c> (or
    /// <c>deletesUser</c>) is destructive, and a POST named <c>searchDevices</c> stays write (lowering it
    /// is an admin override).
    /// </summary>
    public static string ForApiOperation(string method, string operationId)
    {
        var byMethod = ReadMethods.Contains(method)
            ? ToolRiskTier.Read
            : string.Equals(method, "DELETE", StringComparison.OrdinalIgnoreCase) ? ToolRiskTier.Destructive : ToolRiskTier.Write;
        var cleanId = Normalize(operationId);
        var words = WithNameStems(Words(cleanId));
        if (MixesScripts(cleanId)) byMethod = Max(byMethod, ToolRiskTier.Write);
        var byName = words.Overlaps(DestructiveWords) ? ToolRiskTier.Destructive
            : words.Overlaps(WriteWords) ? ToolRiskTier.Write
            : ToolRiskTier.Read;
        return Max(byMethod, byName);
    }

    private static string FromWords(List<string> nameInOrder, HashSet<string> name, HashSet<string> description)
    {
        if (name.Overlaps(DestructiveWords) || description.Overlaps(DestructiveWords)) return ToolRiskTier.Destructive;
        if (name.Overlaps(WriteWords)) return ToolRiskTier.Write;
        var leading = nameInOrder.Count > 0 ? nameInOrder[0] : null;
        if (leading is not null && WithNameStems([leading]).Overlaps(ReadVerbs) && !description.Overlaps(WriteWords))
            return ToolRiskTier.Read;
        return ToolRiskTier.Write;
    }

    private static string Max(string a, string b) => ToolRiskTier.Rank(a) >= ToolRiskTier.Rank(b) ? a : b;

    /// <summary>
    /// Base forms for prose: -s, -es, -ies, -ing, -ed, -ied, with doubled consonants (dropped, running)
    /// and a dropped final e (deleting). In a description a wrong stem can only add a word, which can
    /// only make a tool stricter. In a name the leading word's stem is also checked against the read
    /// verbs, so there a stem can make a tool read; names are therefore not stemmed for -ed.
    /// </summary>
    internal static HashSet<string> WithStems(IEnumerable<string> words) => Stem(words, pastTense: true);

    /// <summary>
    /// Base forms for names and operation ids: as for prose, but past-tense forms are kept as they are,
    /// so <c>list_deleted_items</c> is not a delete.
    /// </summary>
    internal static HashSet<string> WithNameStems(IEnumerable<string> words) => Stem(words, pastTense: false);

    private static HashSet<string> Stem(IEnumerable<string> words, bool pastTense)
    {
        var all = new HashSet<string>(StringComparer.Ordinal);
        foreach (var w in words)
        {
            all.Add(w);
            if (w.Length > 4 && w.EndsWith("ies", StringComparison.Ordinal)) all.Add(w[..^3] + "y");
            if (w.Length > 3 && w.EndsWith("es", StringComparison.Ordinal)) all.Add(w[..^2]);
            if (w.Length > 2 && w.EndsWith('s')) all.Add(w[..^1]);
            if (w.Length > 4 && w.EndsWith("ing", StringComparison.Ordinal)) AddBase(all, w[..^3]);
            if (!pastTense) continue;
            if (w.Length > 4 && w.EndsWith("ied", StringComparison.Ordinal)) all.Add(w[..^3] + "y");
            if (w.Length > 3 && w.EndsWith("ed", StringComparison.Ordinal)) AddBase(all, w[..^2]);
        }
        return all;
    }

    // "delet" -> delet, delete; "dropp" -> dropp, drop; "runn" -> run.
    private static void AddBase(HashSet<string> all, string stem)
    {
        all.Add(stem);
        all.Add(stem + "e");
        if (stem.Length > 2 && stem[^1] == stem[^2] && !"aeiou".Contains(stem[^1])) all.Add(stem[..^1]);
    }

    /// <summary>
    /// Removes Unicode format characters (category Cf: zero-width spaces and joiners, bidi controls), which
    /// a reader does not see and which would otherwise split a word in two ("dr" ZWSP "opping").
    /// </summary>
    internal static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var sb = new System.Text.StringBuilder(text.Length);
        foreach (var r in text.EnumerateRunes())
            if (System.Text.Rune.GetUnicodeCategory(r) != System.Globalization.UnicodeCategory.Format) sb.Append(r.ToString());
        return sb.ToString();
    }

    /// <summary>True when some word mixes ASCII letters with letters outside ASCII (a Cyrillic "o" in "drop").</summary>
    internal static bool MixesScripts(string text)
    {
        var ascii = false;
        var other = false;
        foreach (var r in text.EnumerateRunes())
        {
            if (!System.Text.Rune.IsLetter(r))
            {
                if (ascii && other) return true;
                ascii = other = false;
                continue;
            }
            if (r.Value < 128) ascii = true;
            else other = true;
        }
        return ascii && other;
    }

    /// <summary>Lower-case words in order: split on anything not a letter or digit, and at camelCase boundaries.</summary>
    internal static List<string> Words(string? text)
    {
        var words = new List<string>();
        if (string.IsNullOrEmpty(text)) return words;
        foreach (Match m in WordPattern().Matches(text))
            words.Add(m.Value.ToLowerInvariant());
        return words;
    }

    // An upper-case run not followed by lower case (an acronym), a capitalized or lower-case word, or digits.
    [GeneratedRegex("[A-Z]+(?![a-z])|[A-Z]?[a-z]+|[0-9]+")]
    private static partial Regex WordPattern();
}
