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
        // "wr e" is already unambiguous (write's keywords are erase, memory, network and terminal), as is "er" for
        // erase. "fo"/"for" is format only before a file system ("for flash:"); a POSIX "for x in …" loop has none.
        R(@"^\s*wr(?:i(?:te?)?)?\s+e(?:r(?:a(?:se?)?)?)?\b"),
        R(@"^\s*(?:del(?:e(?:te?)?)?|er(?:a(?:se?)?)?|form(?:at?)?)\b"),
        R(@"^\s*for?\s+[a-z0-9_-]+:"),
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
    // removes quotes and backslash escapes from a word ("re'lo'ad", "re\load"). Those readings are classified too. Spaces
    // or tabs between the backslash and the line break count as a continuation too: a client that strips trailing
    // whitespace from each line it sends (as SSH automation libraries do) turns "rel\ " into "rel\".
    private static readonly Regex LineContinuation = new(
        "\\\\[ \\t]*(?:\r\n|[\r\n\v\f\u0085\u2028\u2029])", RegexOptions.Compiled | RegexOptions.CultureInvariant);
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
        var segments = c.Split(LineBreaks).SelectMany(l => InlineSeparators.Split(l)).ToList();
        var intents = segments.Select(ClassifySegment).ToList();
        if (intents.Contains(Destructive)) return Destructive;
        // Blank lines (a trailing newline) add nothing; a command that is nothing but line breaks is still unknown.
        var meaningful = segments.Select((l, i) => (l, i)).Where(x => !string.IsNullOrWhiteSpace(StripDo(x.l))).ToList();
        if (meaningful.Count == 0) return Mutation;
        return meaningful.All(x => intents[x.i] == Read) ? Read : Mutation;
    }

    // A segment read with do/run/sudo stripped (as before), and as a POSIX shell and sudo read the words in front of the
    // command (CommandPosition): the more severe reading decides, so the second can only raise the intent.
    private static string ClassifySegment(string segment) =>
        Worst(ClassifyLine(StripDo(segment)), ClassifyLine(CommandPosition(segment)));

    private static string StripDo(string segment) => DoPrefix.Replace(segment, string.Empty, 1);

    // Words that run the command after them (do, run, sudo, env, exec, command, nohup, builtin, time, nice, setsid,
    // timeout), with the options each takes and their arguments ("sudo -u root format …", "exec -c format …"),
    // environment assignments ("FOO=1 delete …", "FOO=\"a b\" delete …"), redirections ("</dev/null format …",
    // "2> /dev/null delete …") and the grouping or negation a shell reads before a command ("(delete …)",
    // "{ delete …; }", "! delete …"): read past, as many as there are (no count bounds it, so no number of them hides the
    // command), to the command that runs. Words are read as a shell reads them, through quotes ("sudo -p \"a b\" …" is one
    // option argument). The command word itself is read without its directory ("/sbin/format" is format). One forward
    // scan, linear in the segment; never throws.
    private static string CommandPosition(string segment)
    {
        var i = 0;
        while (true)
        {
            i = SkipSpace(segment, i);
            if (i >= segment.Length) return string.Empty;
            if (segment[i] is '(' or '{' or '!')
            {
                i++;
                continue;
            }
            var end = WordEnd(segment, i);
            var word = segment.AsSpan(i, end - i);
            if (IsAssignment(word))
            {
                i = end;
                continue;
            }
            if (IsRedirection(word, out var needsTarget))
            {
                i = needsTarget ? WordEnd(segment, SkipSpace(segment, end)) : end;
                continue;
            }
            var name = Basename(word);
            // "command -v x" and "command -V x" look x up (print where it is, or what it is) and run nothing: the
            // segment is that lookup, classified as itself (an unknown command, so a mutation at most), never as x.
            // "command -p x" and a bare "command x" run x, and are read past as before.
            if (name.Equals("command", StringComparison.OrdinalIgnoreCase) && CommandLooksUp(segment, end))
                return segment[i..];
            if (WrapperOptions(name) is { } options)
            {
                i = SkipOptions(segment, end, options.Short, options.Long);
                // timeout's duration comes before the command it runs.
                if (name.Equals("timeout", StringComparison.OrdinalIgnoreCase)) i = WordEnd(segment, SkipSpace(segment, i));
                continue;
            }
            return name.Length == word.Length ? segment[i..] : string.Concat(name, segment.AsSpan(end));
        }
    }

    // Whether the options of "command" from `i` (up to the first word that is not one, or "--") include -v or -V.
    private static bool CommandLooksUp(string s, int i)
    {
        while (true)
        {
            i = SkipSpace(s, i);
            if (i >= s.Length || s[i] != '-') return false;
            var end = WordEnd(s, i);
            var word = s.AsSpan(i, end - i);
            if (word.SequenceEqual("--")) return false;
            if (!word.StartsWith("--") && (word.IndexOf('v') > 0 || word.IndexOf('V') > 0)) return true;
            i = end;
        }
    }

    private static readonly HashSet<string> NoLongArguments = new(StringComparer.Ordinal);

    // The short options that take an argument, and the long ones, of each word that runs the command after it; null
    // for any other word. sudo: -u user, -g group, -h host, -p prompt, -C fd, -D dir, -r role, -t type, -T timeout,
    // -U user, -R dir. env: -u name, -C dir (its -S takes the command as its argument, read as the rest of the
    // segment). exec: -a name. nice: -n adjustment. timeout: -s signal, -k duration.
    private static (string Short, HashSet<string> Long)? WrapperOptions(ReadOnlySpan<char> name)
    {
        if (name.Equals("sudo", StringComparison.OrdinalIgnoreCase)) return (SudoArgumentOptions, SudoLongArgumentOptions);
        if (name.Equals("env", StringComparison.OrdinalIgnoreCase)) return (EnvArgumentOptions, EnvLongArgumentOptions);
        if (name.Equals("exec", StringComparison.OrdinalIgnoreCase)) return ("a", NoLongArguments);
        if (name.Equals("nice", StringComparison.OrdinalIgnoreCase)) return ("n", NiceLongArgumentOptions);
        if (name.Equals("timeout", StringComparison.OrdinalIgnoreCase)) return ("sk", TimeoutLongArgumentOptions);
        foreach (var w in Wrappers)
            if (name.Equals(w, StringComparison.OrdinalIgnoreCase)) return (string.Empty, NoLongArguments);
        return null;
    }

    private static readonly string[] Wrappers = ["do", "run", "command", "nohup", "builtin", "time", "setsid"];
    private static readonly HashSet<string> NiceLongArgumentOptions = new(StringComparer.Ordinal) { "--adjustment" };
    private static readonly HashSet<string> TimeoutLongArgumentOptions = new(StringComparer.Ordinal) { "--signal", "--kill-after" };

    // A word that is a redirection: an optional file descriptor number, then an operator (<, >, >>, <>, >&, <&, >|, &>,
    // &>>, <<, <<<) and its target, attached or (needsTarget) the next word.
    private static bool IsRedirection(ReadOnlySpan<char> word, out bool needsTarget)
    {
        needsTarget = false;
        var k = 0;
        while (k < word.Length && char.IsAsciiDigit(word[k])) k++;
        if (k >= word.Length || !(word[k] is '<' or '>' || (word[k] == '&' && k + 1 < word.Length && word[k + 1] == '>'))) return false;
        while (k < word.Length && word[k] is '<' or '>' or '&' or '|') k++;
        // "<&3", ">&-": a descriptor to duplicate or close is the whole target.
        needsTarget = k == word.Length;
        return true;
    }

    // The word without a directory in front of it, as a shell runs "/sbin/format" as format.
    private static ReadOnlySpan<char> Basename(ReadOnlySpan<char> word)
    {
        var slash = word.LastIndexOf('/');
        return slash >= 0 && slash < word.Length - 1 ? word[(slash + 1)..] : word;
    }

    // NAME=value, NAME a shell variable name.
    private static bool IsAssignment(ReadOnlySpan<char> word)
    {
        var eq = word.IndexOf('=');
        if (eq <= 0 || !(char.IsAsciiLetter(word[0]) || word[0] == '_')) return false;
        foreach (var c in word[..eq])
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_')) return false;
        return true;
    }

    // sudo's short options that take an argument (-u user, -g group, -h host, -p prompt, -C fd, -D dir, -r role,
    // -t type, -T timeout, -U user, -R dir), and the long ones; env's (-u name, -C dir). env's -S (split string) is not
    // among them: its argument is the command, read as the rest of the segment.
    private const string SudoArgumentOptions = "ughpCDrtTUR";
    private static readonly HashSet<string> SudoLongArgumentOptions = new(StringComparer.Ordinal)
    {
        "--user", "--group", "--host", "--prompt", "--close-from", "--chdir", "--role", "--type",
        "--command-timeout", "--other-user", "--chroot",
    };
    private const string EnvArgumentOptions = "uC";
    private static readonly HashSet<string> EnvLongArgumentOptions = new(StringComparer.Ordinal) { "--unset", "--chdir" };

    // The index past the options (and the arguments they take) from `i`: at the first word that is not an option, or
    // past "--".
    private static int SkipOptions(string s, int i, string argumentOptions, HashSet<string> longArgumentOptions)
    {
        while (true)
        {
            i = SkipSpace(s, i);
            if (i >= s.Length || s[i] != '-') return i;
            var end = WordEnd(s, i);
            var word = s.AsSpan(i, end - i);
            i = end;
            if (word.SequenceEqual("--")) return i;
            if (word.StartsWith("--"))
            {
                if (word.IndexOf('=') < 0 && longArgumentOptions.Contains(word.ToString())) i = WordEnd(s, SkipSpace(s, i));
                continue;
            }
            // A cluster of short options: the first that takes an argument takes the rest of the cluster, or the next
            // word when it ends the cluster.
            for (var j = 1; j < word.Length; j++)
            {
                if (argumentOptions.IndexOf(word[j]) < 0) continue;
                if (j == word.Length - 1) i = WordEnd(s, SkipSpace(s, i));
                break;
            }
        }
    }

    private static int SkipSpace(string s, int i)
    {
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        return i;
    }

    // The end of the shell word at `i`: whitespace ends it only outside quotes; a quote left open runs to the end, and a
    // backslash escapes the character after it (inside double quotes too). Linear; never throws.
    private static int WordEnd(string s, int i)
    {
        while (i < s.Length && !char.IsWhiteSpace(s[i]))
        {
            switch (s[i])
            {
                case '\\':
                    i = Math.Min(i + 2, s.Length);
                    continue;
                case '\'':
                {
                    var close = s.IndexOf('\'', i + 1);
                    i = close < 0 ? s.Length : close + 1;
                    continue;
                }
                case '"':
                {
                    var k = i + 1;
                    while (k < s.Length && s[k] != '"') k += s[k] == '\\' ? 2 : 1;
                    i = Math.Min(k + 1, s.Length);
                    continue;
                }
                default:
                    i++;
                    continue;
            }
        }
        return i;
    }

    private static string Worst(string a, string b) =>
        a == Destructive || b == Destructive ? Destructive : a == Mutation || b == Mutation ? Mutation : Read;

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
        var classified = commands.Select(Classify).ToArray();
        // Each command reaches the device as a line of its own, so one that ends in a line continuation (an odd run of
        // backslashes) is joined by a shell with the next one: "rel\" then "oad" runs reload. Each such run of commands
        // is classified joined too, and every command in it takes the more severe intent. The last command's
        // continuation joins whatever the session sends next: never a read.
        for (var i = 0; i < commands.Count; i++)
        {
            var end = i;
            while (end < commands.Count && EndsInContinuation(commands[end])) end++;
            if (end == i) continue;
            var intent = end < commands.Count
                ? Classify(string.Join("\n", commands.Skip(i).Take(end - i + 1)))
                : Worst(Classify(string.Join("\n", commands.Skip(i))), Mutation);
            for (var k = i; k <= Math.Min(end, commands.Count - 1); k++) classified[k] = Worst(classified[k], intent);
            i = end;
        }
        var intents = commands.Select((c, k) => new CommandIntent(c, classified[k])).ToList();
        IReadOnlyList<string> blocked = DestructiveAllowed
            ? []
            : intents.Where(i => i.Intent == Destructive).Select(i => i.Command).ToList();
        return new CommandPolicyDecision(blocked.Count == 0, intents, blocked);
    }

    // Spaces and tabs after the backslashes are read past: a client that strips trailing whitespace from each command it
    // sends turns "rel\ " into "rel\", which the shell then joins with the next command.
    private static bool EndsInContinuation(string? command)
    {
        if (string.IsNullOrEmpty(command)) return false;
        var k = command.Length - 1;
        while (k >= 0 && command[k] is ' ' or '\t') k--;
        var run = 0;
        for (; k >= 0 && command[k] == '\\'; k--) run++;
        return run % 2 == 1;
    }
}
