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
    // command around it is, so it is classified as a command of its own. An "&" that ends a redirection operator
    // ("2>&1", "<&0", ">&-") is not: it separates nothing, and the redirection is read past as one word in front of the
    // command (CommandPosition), so "2>&1 format /dev/sda" is format. An "&" before ">" ("&>file") does split: bash
    // reads "&>" as a redirection, but a POSIX sh (dash, BusyBox ash) runs what precedes it in the background and the
    // rest as a command, so "show version &>/dev/null format /dev/sda" runs format; the part after it starts with the
    // ">" redirection, which is read past. "|&" (a pipe of both streams) still splits, so what it pipes into is a
    // command of its own.
    private static readonly Regex InlineSeparators = new(@";|&&+|(?<![<>])&|\|\||\$\(|`", RegexOptions.Compiled | RegexOptions.CultureInvariant);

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
        // "\c`" is ANSI-C for NUL (` & 0x1F), which bash ends a $'...' word at ("re$'\c`'boot" runs reboot); and its
        // backtick is an inline separator, so the word would be split before it could be read (AnsiC fails closed on
        // NUL only for a word it reads whole). Refused as destructive wherever it stands: it means nothing else.
        if (c.Contains("\\c`", StringComparison.Ordinal)) return Destructive;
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
        CommandPosition(segment) is { } position
            ? Worst(ClassifyLine(StripDo(segment)), ClassifyLine(position))
            : Destructive; // a command that could not be read to its end (env -S nested past the bound): fail closed

    private static string StripDo(string segment) => DoPrefix.Replace(segment, string.Empty, 1);

    // Words that run the command after them (do, run, sudo, env, exec, command, nohup, builtin, time, nice, setsid,
    // timeout), with the options each takes and their arguments ("sudo -u root format …", "exec -c format …"),
    // environment assignments ("FOO=1 delete …", "FOO=\"a b\" delete …"), redirections ("</dev/null format …",
    // "2> /dev/null delete …") and the grouping or negation a shell reads before a command ("(delete …)",
    // "{ delete …; }", "! delete …"): read past, as many as there are (no count bounds it, so no number of them hides the
    // command), to the command that runs. Words are read as a shell reads them, through quotes ("sudo -p \"a b\" …" is one
    // option argument). The command word itself is read without its directory ("/sbin/format" is format). One forward
    // scan, linear in the segment; never throws.
    private static string? CommandPosition(string segment)
    {
        var s = segment;
        var i = 0;
        var expansions = 0;
        while (true)
        {
            i = SkipSpace(s, i);
            if (i >= s.Length) return string.Empty;
            if (s[i] is '(' or '{' or '!')
            {
                i++;
                continue;
            }
            var end = WordEnd(s, i);
            // The word as the shell passes it on: quotes removed, escapes read (f'o'rmat, "sudo", $'\x66ormat').
            // An escape that names no character ($'\UFFFFFFFF', a surrogate): what the shell makes of it cannot be told,
            // so the command is not read at all (the caller fails closed).
            if (Unquote(s.AsSpan(i, end - i)) is not { } word) return null;
            if (IsAssignment(word))
            {
                i = end;
                continue;
            }
            if (IsRedirection(word, out var needsTarget))
            {
                i = needsTarget ? WordEnd(s, SkipSpace(s, end)) : end;
                continue;
            }
            var name = Basename(word);
            // "command -v x" and "command -V x" look x up (print where it is, or what it is) and run nothing: the
            // segment is that lookup, classified as itself (an unknown command, so a mutation at most), never as x.
            // "command -p x" and a bare "command x" run x, and are read past as before.
            if (name.Equals("command", StringComparison.OrdinalIgnoreCase) && CommandLooksUp(s, end))
                return string.Concat(name, s.AsSpan(end));
            if (WrapperOptions(name) is { } options)
            {
                i = SkipOptions(s, end, options.Short, options.Long,
                    splitsString: name.Equals("env", StringComparison.OrdinalIgnoreCase), out var payload);
                if (i < 0) return null; // an option word or payload that cannot be read: fail closed
                if (payload is not null)
                {
                    // env -S / --split-string: its argument, split into words, is the command (followed by the rest of
                    // the segment). Read again from its start; a payload holding another env -S is read as many times as
                    // that nests, up to a bound past which the command is not read at all (the caller fails closed).
                    if (++expansions > MaxSplitStrings) return null;
                    s = string.Concat(payload, " ", s.AsSpan(i));
                    i = 0;
                    continue;
                }
                // timeout's duration comes before the command it runs.
                if (name.Equals("timeout", StringComparison.OrdinalIgnoreCase)) i = WordEnd(s, SkipSpace(s, i));
                continue;
            }
            return string.Concat(name, s.AsSpan(end));
        }
    }

    private const int MaxSplitStrings = 8;

    /// <summary>
    /// A shell word as the command it names receives it: outside quotes a backslash escapes the next character; '...'
    /// is literal; "..." and $"..." keep their contents with backslash escapes read; $'...' (ANSI-C quoting) reads its
    /// escapes (\n, \t, \', \\, \xHH, \uHHHH, \UHHHHHHHH, octal, \cX). A quote left open runs to the end. Null when a \u
    /// or \U escape names no Unicode scalar value (past U+10FFFF, or a surrogate), or an escape decodes to NUL (which
    /// bash ends the word at): the word cannot be read as the shell reads it, and every caller fails closed. Linear;
    /// never throws.
    /// </summary>
    internal static string? Unquote(ReadOnlySpan<char> w)
    {
        var sb = new System.Text.StringBuilder(w.Length);
        var k = 0;
        while (k < w.Length)
        {
            var c = w[k];
            if (c == '\\')
            {
                if (k + 1 < w.Length) sb.Append(w[k + 1]);
                k += 2;
                continue;
            }
            if (c == '\'')
            {
                var close = w[(k + 1)..].IndexOf('\'');
                if (close < 0)
                {
                    sb.Append(w[(k + 1)..]);
                    break;
                }
                sb.Append(w.Slice(k + 1, close));
                k += close + 2;
                continue;
            }
            if (c == '$' && k + 1 < w.Length && w[k + 1] == '\'')
            {
                k = AnsiC(w, k + 2, sb);
                if (k < 0) return null;
                continue;
            }
            if (c == '$' && k + 1 < w.Length && w[k + 1] == '"')
            {
                k++;
                continue;
            }
            if (c == '"')
            {
                k++;
                while (k < w.Length && w[k] != '"')
                {
                    if (w[k] == '\\' && k + 1 < w.Length)
                    {
                        sb.Append(w[k + 1]);
                        k += 2;
                    }
                    else sb.Append(w[k++]);
                }
                k++;
                continue;
            }
            sb.Append(c);
            k++;
        }
        return sb.ToString();
    }

    private static int HexValue(char c) => c <= '9' ? c - '0' : (c | 0x20) - 'a' + 10;

    // The contents of $'...' from `k` (after the opening quote) to its closing quote, escapes read, appended to `sb`;
    // returns the index past the closing quote (the end when it is left open), or -1 when a \u or \U escape names no
    // Unicode scalar value or an escape decodes to NUL.
    private static int AnsiC(ReadOnlySpan<char> w, int k, System.Text.StringBuilder sb)
    {
        while (k < w.Length && w[k] != '\'')
        {
            if (w[k] != '\\' || k + 1 >= w.Length)
            {
                sb.Append(w[k++]);
                continue;
            }
            var e = w[k + 1];
            k += 2;
            var decodedFrom = sb.Length;
            switch (e)
            {
                case 'n': sb.Append('\n'); break;
                case 't': sb.Append('\t'); break;
                case 'r': sb.Append('\r'); break;
                case 'a': sb.Append('\a'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'v': sb.Append('\v'); break;
                case 'e' or 'E': sb.Append((char)0x1B); break;
                case 'c':
                    if (k < w.Length) sb.Append((char)(w[k++] & 0x1F));
                    break;
                case 'x' or 'u' or 'U':
                {
                    var max = e == 'x' ? 2 : e == 'u' ? 4 : 8;
                    // At most 8 hex digits: a long holds any of them without overflow.
                    long value = 0;
                    var digits = 0;
                    while (digits < max && k < w.Length && char.IsAsciiHexDigit(w[k]))
                    {
                        value = value * 16 + HexValue(w[k]);
                        k++;
                        digits++;
                    }
                    if (digits == 0) sb.Append('\\').Append(e);
                    else if (e == 'x') sb.Append((char)value);
                    // Only a Unicode scalar value is a character; anything else is not read as one (fail closed).
                    else if (value is >= 0 and <= 0x10FFFF and (< 0xD800 or > 0xDFFF)) sb.Append(char.ConvertFromUtf32((int)value));
                    else return -1;
                    break;
                }
                case >= '0' and <= '7':
                {
                    var value = e - '0';
                    for (var d = 1; d < 3 && k < w.Length && w[k] is >= '0' and <= '7'; d++) value = value * 8 + (w[k++] - '0');
                    sb.Append((char)(value & 0xFF));
                    break;
                }
                default:
                    // \\ \' \" \? and any other: the character itself.
                    sb.Append(e);
                    break;
            }
            // An escape that decodes to NUL (\x00, \0, \000, \u0000, \U00000000, \c@): bash keeps $'...' as a C string,
            // so it ends the word there ("re$'\x00'boot" runs reboot), which no reading here reproduces. Not read (fail
            // closed): every caller then treats the command as destructive.
            for (var d = decodedFrom; d < sb.Length; d++)
                if (sb[d] == '\0') return -1;
        }
        return Math.Min(k + 1, w.Length);
    }

    // Whether the options of "command" from `i` (up to the first word that is not one, or "--") include -v or -V.
    private static bool CommandLooksUp(string s, int i)
    {
        while (true)
        {
            i = SkipSpace(s, i);
            if (i >= s.Length) return false;
            var end = WordEnd(s, i);
            // Read unquoted, as SkipOptions reads option words: '-v' and "-V" are the options -v and -V. A word that
            // cannot be read is not taken for a lookup (the command is then read as one that runs its argument).
            if (Unquote(s.AsSpan(i, end - i)) is not { } word || !word.StartsWith('-')) return false;
            if (word == "--") return false;
            if (!word.StartsWith("--", StringComparison.Ordinal) && (word.IndexOf('v') > 0 || word.IndexOf('V') > 0)) return true;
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
    // past "--"; -1 when an option word or a payload cannot be read (Unquote). Option words are read unquoted ("-u", '-u'). For env (splitsString), -S and --split-string take the
    // command as their argument, attached (-S'format …', --split-string=format) or as the next word: that argument is
    // returned as `payload`, unquoted, and the index is past it.
    private static int SkipOptions(string s, int i, string argumentOptions, HashSet<string> longArgumentOptions,
        bool splitsString, out string? payload)
    {
        payload = null;
        while (true)
        {
            i = SkipSpace(s, i);
            if (i >= s.Length) return i;
            var end = WordEnd(s, i);
            if (Unquote(s.AsSpan(i, end - i)) is not { } word) return -1;
            if (!word.StartsWith('-')) return i;
            i = end;
            if (word == "--") return i;
            if (word.StartsWith("--", StringComparison.Ordinal))
            {
                if (splitsString && (word == "--split-string" || word.StartsWith("--split-string=", StringComparison.Ordinal)))
                {
                    if (word.Length > "--split-string".Length)
                    {
                        payload = word["--split-string=".Length..];
                        return i;
                    }
                    var at = SkipSpace(s, i);
                    var argEnd = WordEnd(s, at);
                    payload = Unquote(s.AsSpan(at, argEnd - at));
                    return payload is null ? -1 : argEnd;
                }
                if (word.IndexOf('=') < 0 && longArgumentOptions.Contains(word)) i = WordEnd(s, SkipSpace(s, i));
                continue;
            }
            // A cluster of short options: the first that takes an argument takes the rest of the cluster, or the next
            // word when it ends the cluster.
            for (var j = 1; j < word.Length; j++)
            {
                if (splitsString && word[j] == 'S')
                {
                    if (j < word.Length - 1)
                    {
                        payload = word[(j + 1)..];
                        return i;
                    }
                    var at = SkipSpace(s, i);
                    var argEnd = WordEnd(s, at);
                    payload = Unquote(s.AsSpan(at, argEnd - at));
                    return payload is null ? -1 : argEnd;
                }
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
                case '$' when i + 1 < s.Length && s[i + 1] == '\'':
                {
                    // ANSI-C quoting: a backslash escapes the next character, \' included.
                    var k = i + 2;
                    while (k < s.Length && s[k] != '\'') k += s[k] == '\\' ? 2 : 1;
                    i = Math.Min(k + 1, s.Length);
                    continue;
                }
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

    private static string TrimTrailingWhitespace(string command) => command.TrimEnd();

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
            // Joined as they are sent: each with its trailing whitespace (line breaks included) stripped, then a line
            // break. So "re" + backslash + line break, then "boot", reaches the shell as "re" + backslash, a line break
            // and "boot": reboot.
            var intent = end < commands.Count
                ? Classify(string.Join("\n", commands.Skip(i).Take(end - i + 1).Select(TrimTrailingWhitespace)))
                : Worst(Classify(string.Join("\n", commands.Skip(i).Select(TrimTrailingWhitespace))), Mutation);
            for (var k = i; k <= Math.Min(end, commands.Count - 1); k++) classified[k] = Worst(classified[k], intent);
            i = end;
        }
        var intents = commands.Select((c, k) => new CommandIntent(c, classified[k])).ToList();
        IReadOnlyList<string> blocked = DestructiveAllowed
            ? []
            : intents.Where(i => i.Intent == Destructive).Select(i => i.Command).ToList();
        return new CommandPolicyDecision(blocked.Count == 0, intents, blocked);
    }

    // Whitespace after the backslashes (spaces, tabs and line breaks alike) is read past: a client that strips trailing
    // whitespace from each command it sends turns "rel" + backslash + space, or "re" + backslash + CR LF, into a line
    // ending in the backslash, which the shell then joins with the next command.
    private static bool EndsInContinuation(string? command)
    {
        if (string.IsNullOrEmpty(command)) return false;
        var k = command.Length - 1;
        while (k >= 0 && char.IsWhiteSpace(command[k])) k--;
        var run = 0;
        for (; k >= 0 && command[k] == '\\'; k--) run++;
        return run % 2 == 1;
    }
}
