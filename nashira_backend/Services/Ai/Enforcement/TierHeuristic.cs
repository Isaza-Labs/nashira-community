using System.Text.RegularExpressions;
using nashira_backend.Data.Models;

namespace nashira_backend.Services.Ai.Enforcement;

/// <summary>
/// Nashira's own first guess at a tool's risk tier, from facts it can see: an API operation's HTTP
/// method, and the words in a tool's name and description. It is deterministic and does not
/// believe the server. A server hint may only raise the tier (a destructive hint); a read-only hint
/// never lowers it. Unknown means write: a tool is <c>read</c> only when its name says it reads and
/// nothing in its name or description says it changes anything. An admin can override the result
/// (lowering is admin only).
/// </summary>
public static partial class TierHeuristic
{
    private static readonly HashSet<string> DestructiveWords = new(StringComparer.Ordinal)
    {
        "delete", "drop", "destroy", "remove", "purge", "wipe", "truncate", "revoke", "terminate",
        "shutdown", "reboot", "format", "kill", "erase", "uninstall", "deprovision", "decommission",
    };

    private static readonly HashSet<string> WriteWords = new(StringComparer.Ordinal)
    {
        "create", "update", "set", "write", "put", "post", "patch", "send", "exec", "execute", "run",
        "apply", "deploy", "restart", "start", "stop", "move", "rename", "merge", "push", "assign",
        "add", "insert", "upload", "edit", "modify", "change", "enable", "disable", "approve",
        "reject", "close", "open", "submit", "trigger", "invoke", "sync", "import", "publish",
        "rollback", "reset", "commit", "grant", "transfer", "pay", "notify", "email", "message",
    };

    private static readonly HashSet<string> ReadWords = new(StringComparer.Ordinal)
    {
        "get", "list", "read", "search", "describe", "show", "fetch", "query", "status", "count",
        "find", "lookup", "view", "inspect", "check", "info", "stat", "stats", "ping", "health",
    };

    private static readonly HashSet<string> ReadMethods = new(StringComparer.OrdinalIgnoreCase) { "GET", "HEAD", "OPTIONS" };

    /// <summary>The tier for an MCP tool from its name and description, raised (never lowered) by a destructive hint.</summary>
    public static string ForMcpTool(string name, string? description, bool destructiveHint)
    {
        var tier = FromWords(Words(name), WithStems(Words(description)));
        return destructiveHint ? Max(tier, ToolRiskTier.Destructive) : tier;
    }

    /// <summary>
    /// The tier for an API operation: GET, HEAD and OPTIONS read; DELETE is destructive; anything else
    /// writes. The operation id's words can only raise it: a GET named <c>deleteUser</c> is
    /// destructive, and a POST named <c>searchDevices</c> stays write (lowering it is an admin override).
    /// </summary>
    public static string ForApiOperation(string method, string operationId)
    {
        var byMethod = ReadMethods.Contains(method)
            ? ToolRiskTier.Read
            : string.Equals(method, "DELETE", StringComparison.OrdinalIgnoreCase) ? ToolRiskTier.Destructive : ToolRiskTier.Write;
        var words = Words(operationId);
        var byName = words.Overlaps(DestructiveWords) ? ToolRiskTier.Destructive
            : words.Overlaps(WriteWords) ? ToolRiskTier.Write
            : ToolRiskTier.Read;
        return Max(byMethod, byName);
    }

    private static string FromWords(HashSet<string> name, HashSet<string> description)
    {
        if (name.Overlaps(DestructiveWords)) return ToolRiskTier.Destructive;
        if (name.Overlaps(WriteWords)) return ToolRiskTier.Write;
        if (name.Overlaps(ReadWords) && !description.Overlaps(DestructiveWords) && !description.Overlaps(WriteWords))
            return ToolRiskTier.Read;
        return ToolRiskTier.Write;
    }

    private static string Max(string a, string b) => ToolRiskTier.Rank(a) >= ToolRiskTier.Rank(b) ? a : b;

    /// <summary>
    /// The words plus their likely base forms (deletes, deleted, deleting: delete), for prose. Only a
    /// description is stemmed: it can only stop a tool from counting as read, so a stem that is wrong
    /// costs an approval, never a missing one.
    /// </summary>
    internal static HashSet<string> WithStems(HashSet<string> words)
    {
        var all = new HashSet<string>(words, StringComparer.Ordinal);
        foreach (var w in words)
        {
            if (w.Length > 4 && w.EndsWith("ing", StringComparison.Ordinal)) { all.Add(w[..^3]); all.Add(w[..^3] + "e"); }
            if (w.Length > 3 && w.EndsWith("ed", StringComparison.Ordinal)) { all.Add(w[..^2]); all.Add(w[..^1]); }
            if (w.Length > 3 && w.EndsWith("es", StringComparison.Ordinal)) all.Add(w[..^2]);
            if (w.Length > 2 && w.EndsWith('s')) all.Add(w[..^1]);
        }
        return all;
    }

    /// <summary>Lower-case words: split on anything not a letter or digit, and at camelCase boundaries.</summary>
    internal static HashSet<string> Words(string? text)
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(text)) return words;
        foreach (Match m in WordPattern().Matches(text))
            words.Add(m.Value.ToLowerInvariant());
        return words;
    }

    // An upper-case run not followed by lower case (an acronym), a capitalized or lower-case word, or digits.
    [GeneratedRegex("[A-Z]+(?![a-z])|[A-Z]?[a-z]+|[0-9]+")]
    private static partial Regex WordPattern();
}
