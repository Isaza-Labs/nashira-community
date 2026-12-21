using System.Text.RegularExpressions;
using nashira_backend.Services.Settings;

namespace nashira_backend.Services.Ssh;

public sealed record CommandIntent(string Command, string Intent);

public sealed record CommandPolicyDecision(bool Allowed, IReadOnlyList<CommandIntent> Intents, IReadOnlyList<string> Blocked);

// Per-command governance for SSH execution (the flow-weaver PolicyEvaluator equivalent):
// classifies each command as read / mutation / destructive and blocks destructive commands
// unless an admin opts in (Ssh:AllowDestructiveCommands). This is the safety net beyond the
// tool-level single_confirm gate on device_connect.
public interface ISshCommandPolicy
{
    string Classify(string command);
    CommandPolicyDecision Evaluate(IReadOnlyList<string> commands);
}

public sealed class SshCommandPolicy : ISshCommandPolicy
{
    public const string Read = "read";
    public const string Mutation = "mutation";
    public const string Destructive = "destructive";

    private static Regex R(string p) => new(p, RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Severity order: destructive wins, then mutation, then read. Unknown -> mutation (conservative).
    private static readonly Regex[] DestructivePatterns =
    [
        R(@"\b(reload|reboot)\b"),
        R(@"write\s+erase|erase\s+(startup-config|nvram:?|flash:?|config)"),
        R(@"^\s*(erase|delete|format)\b"),
        R(@"clear\s+config"),
        R(@"factory[\s-]?reset|\bzeroize\b"),
        // Cisco IOS takes any unambiguous abbreviation of a keyword: "wr er" is write erase, "del" delete, "era" erase,
        // "form" format, "relo" reload. Only these destructive verbs are matched by their prefixes, so "show …" and the
        // other read verbs keep their intent. An abbreviation is a command only in command position: at the start of a
        // segment (each line and each inline-separated command, with do/run/sudo already read past). Elsewhere it is an
        // argument (a file name, "dir flash:relo.txt") or a pipe filter's pattern ("show logging | include RELO"): what
        // follows an IOS "|" is a filter, not a command, and a POSIX shell expands no abbreviation (its "relo" is not
        // reload). The full words stay matched anywhere, as above.
        R(@"^\s*wr(?:i(?:te?)?)?\s+er(?:a(?:se?)?)?\b"),
        R(@"^\s*(?:del(?:e(?:te?)?)?|era(?:se?)?|form(?:at?)?)\b"),
        R(@"^\s*relo(?:ad?)?\b"),
    ];

    private static readonly Regex[] MutationPatterns =
    [
        R(@"^\s*conf(igure|t)?\b|^\s*config\b"),
        R(@"^\s*set\b"),
        R(@"copy\s+running-config\s+startup-config|write\s+mem(ory)?|^\s*wr\b|^\s*write\b"),
        R(@"\bcommit\b"),
        R(@"^\s*(no\s+)?shutdown\b"),
    ];

    private static readonly Regex[] ReadPatterns =
    [
        R(@"^\s*(show|display|sh\b|disp\b|get|dir|ping|traceroute|monitor|more|cat)\b"),
    ];

    private readonly AppSettingsProvider _settings;

    public SshCommandPolicy(AppSettingsProvider settings) => _settings = settings;

    // Read per call, not once at construction: this is a singleton, so a value captured
    // in the constructor could only be changed by restarting the process — and a safety
    // gate that needs a redeploy to open or close is one nobody adjusts when it matters.
    private bool DestructiveAllowed =>
        _settings.GetBool("Ssh:AllowDestructiveCommands", false);

    // What a device's CLI reads as the end of a command: a command string holding one of these is several commands
    // (a "show version\nerase startup-config" reaches the device as two), so each line is classified on its own and
    // the most severe one decides.
    private static readonly char[] LineBreaks = ['\r', '\n', '\v', '\f', (char)0x85, (char)0x2028, (char)0x2029];

    // Inline separators a shell (a Linux or network-OS shell behind the SSH session) reads as the end of one command:
    // "show version; delete /force flash:vlan.dat" is two commands, classified on their own like lines are.
    // Deliberately quote-unaware: device CLIs and shells disagree about quoting (IOS has none, a shell has several
    // forms and escapes), so no one reading of quotes is safe for every target. A separator inside a quoted pattern
    // splits too, which can only make a command more severe: `show logging | include "a; b"` counts as a mutation, and
    // `show logging | include "x; reload"` as destructive (refused unless destructive commands are allowed).
    // A single "&" (a POSIX shell runs what precedes it in the background and goes on with what follows) is one too,
    // as is the start of a command substitution ("$(" and a backtick): the command inside it runs, whatever the
    // command around it is, so it is classified as a command of its own.
    private static readonly Regex InlineSeparators = new(@";|&+|\|\||\$\(|`", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Prefixes that run the command after them: Cisco's "do" (an exec command from configuration mode: "do delete
    // flash:vlan.dat" deletes), Junos' "run", and "sudo". Read past (repeated, mixed or not) before the command after
    // them is classified.
    private static readonly Regex DoPrefix = R(@"^\s*(?:(?:do|run|sudo)\s+)+");

    // A POSIX shell joins a line that ends in a backslash with the next one ("rel\<newline>oad" runs reload), and
    // removes quotes and backslash escapes from a word ("re'lo'ad", "re\load"). Those readings are classified too.
    private static readonly Regex LineContinuation = new(
        "\\\\(?:\r\n|[\r\n\v\f\u0085\u2028\u2029])", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ShellQuoting = new("[\\\\'\"]", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public string Classify(string command)
    {
        var c = command ?? string.Empty;
        // A control character other than a tab or a line break is an editing or session key to a device's line editor
        // (^H and DEL erase, ^U kills the line, ^Z ends configuration mode, ^C interrupts, ESC starts a sequence): what
        // the device runs is then not the text that was classified ("show version^Udelete /force flash:vlan.dat" runs
        // the delete). C0, DEL and C1 alike: refused as destructive, whatever the rest of the text says.
        if (HasControlCharacter(c)) return Destructive;
        // The text as written, and as a POSIX shell reads it (continuation lines joined, then quotes and escapes
        // removed): the most severe reading decides, so a spelling only a shell undoes cannot lower the intent.
        var joined = LineContinuation.Replace(c, string.Empty);
        var worst = ClassifyText(c);
        foreach (var reading in new[] { joined, ShellQuoting.Replace(joined, string.Empty) })
        {
            if (worst == Destructive) break;
            if (string.Equals(reading, c, StringComparison.Ordinal)) continue;
            var intent = ClassifyText(reading);
            if (intent == Destructive || intent == Mutation && worst == Read) worst = intent;
        }
        return worst;
    }

    private static string ClassifyText(string c)
    {
        var segments = c.Split(LineBreaks).SelectMany(l => InlineSeparators.Split(l)).Select(StripDo).ToList();
        if (segments.Any(l => ClassifyLine(l) == Destructive)) return Destructive;
        // Blank lines (a trailing newline) add nothing; a command that is nothing but line breaks is still unknown.
        var meaningful = segments.Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
        if (meaningful.Count == 0) return Mutation;
        return meaningful.All(l => ClassifyLine(l) == Read) ? Read : Mutation;
    }

    private static string StripDo(string segment) => DoPrefix.Replace(segment, string.Empty, 1);

    // C0 (U+0000–U+001F), DEL (U+007F) and C1 (U+0080–U+009F), except a tab and the line breaks (which split commands).
    private static bool HasControlCharacter(string c)
    {
        foreach (var ch in c)
            if (char.IsControl(ch) && ch != '\t' && Array.IndexOf(LineBreaks, ch) < 0)
                return true;
        return false;
    }

    private static string ClassifyLine(string c)
    {
        if (DestructivePatterns.Any(p => p.IsMatch(c))) return Destructive;
        if (MutationPatterns.Any(p => p.IsMatch(c))) return Mutation;
        if (ReadPatterns.Any(p => p.IsMatch(c))) return Read;
        return Mutation; // unknown command: treat as a mutation, not a read
    }

    public CommandPolicyDecision Evaluate(IReadOnlyList<string> commands)
    {
        var intents = commands.Select(c => new CommandIntent(c, Classify(c))).ToList();
        IReadOnlyList<string> blocked = DestructiveAllowed
            ? []
            : intents.Where(i => i.Intent == Destructive).Select(i => i.Command).ToList();
        return new CommandPolicyDecision(blocked.Count == 0, intents, blocked);
    }
}
