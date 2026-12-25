using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace nashira_backend.Tests.Security;

// Build supply chain pins, checked against the files in the repository:
//   - every external image a Dockerfile, the compose file, a workflow or the local scan script pulls (FROM,
//     COPY --from, RUN --mount from=, the BuildKit syntax directive, compose `image:` of a service that is not built
//     locally, compose inline Dockerfiles and additional contexts, workflow job containers and services, `docker run`,
//     `docker create` and `docker pull` images) names a tag AND a sha256 digest, and a remote ADD is checksum pinned;
//   - every pip install in a Dockerfile, in whatever form it is written (shell or exec form RUN, a here-document,
//     a wrapper such as env or sh -c, python -m pip, uv pip), verifies hashes, takes wheels only, installs exactly
//     the pinned set from a copied checked requirements file (deploy/python/requirements.txt for the system Python,
//     deploy/python/requirements-ssh-legacy.txt for the pre-built ssh-legacy environment), fails the build when it
//     fails, and is followed by a pip check; no Dockerfile sets a PIP_* or UV_* variable that changes what an install
//     fetches;
//   - every requirement in each checked requirements file is an exact ==-pin followed only by sha256 hashes, every
//     file its committed lock (pylock.toml, pylock.ssh-legacy.toml) lists for it is hashed and named for that package
//     and version, and wheels exist for the runtime Python on x86_64 and aarch64;
//   - the ssh-legacy set keeps paramiko below 5 and pins the versions the seeded ssh-legacy row names;
//   - every `uses:` in a workflow is pinned to a full 40-hex commit SHA (docker:// to a digest);
//   - the CI Trivy scan covers the whole repository with all three scanners, fails the job on findings, and its
//     SARIF upload still runs when it does;
//   - the frontend image installs node dependencies with `npm ci --ignore-scripts` and nothing else.
// Each checker returns its violations, and is also run against small bad inputs so a checker that silently stops
// finding anything fails here too.
public partial class SupplyChainPinningTests
{
    // ── repository files ───────────────────────────────────────────────────────────────────────────

    // The repository root: walked up from this file's compile-time path, else from the test assembly's directory.
    private static string RepoRoot([CallerFilePath] string thisFile = "")
    {
        foreach (var start in new[] { Path.GetDirectoryName(thisFile), AppContext.BaseDirectory })
        {
            for (var dir = string.IsNullOrEmpty(start) ? null : new DirectoryInfo(start); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "nashira_backend", "nashira_backend.csproj"))
                    && Directory.Exists(Path.Combine(dir.FullName, "deploy")))
                    return dir.FullName;
        }
        throw new InvalidOperationException("could not locate the repository root (nashira_backend/ next to deploy/)");
    }

    private static string ReadRepoFile(string relative)
    {
        var path = Path.Combine(RepoRoot(), relative.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(path), $"required file is missing: {relative}");
        Assert.False(IsLink(new FileInfo(path)), $"{relative} is a symbolic link; these checks read repository files only");
        return File.ReadAllText(path);
    }

    // Directory names that never hold repository-controlled files: build output, dependencies, tool caches and
    // runtime state (all git-ignored). Skipped wherever they appear.
    private static readonly HashSet<string> SkippedDirNames = new(StringComparer.Ordinal)
    {
        ".git", "node_modules", "bin", "obj", "publish", ".svelte-kit", "build", "dist", ".vs", ".idea", ".vscode",
        "__pycache__", ".pytest_cache", ".ruff_cache", ".venv", "venv", "keyring", "uploads", "TestResults",
    };

    // Runtime state that is git-ignored only at the repository root (nashira_backend/Data is source).
    private static readonly HashSet<string> SkippedRootDirs = new(StringComparer.Ordinal) { "data", "reports" };

    // Runtime repository checkouts, git-ignored at any depth (`**/data/git/` in .gitignore).
    private static bool IsSkippedDir(string name, string relative) =>
        SkippedDirNames.Contains(name) || SkippedRootDirs.Contains(relative)
        || relative == "data/git" || relative.EndsWith("/data/git", StringComparison.Ordinal);

    private static bool IsLink(FileSystemInfo info) =>
        (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null;

    // Repo-relative paths (forward slashes) of files whose name matches. Symbolic links (to directories or files) are
    // never followed, so discovery stays inside the repository and a link cycle cannot loop. A directory that cannot be
    // read fails the test with its path rather than being skipped silently.
    private static List<string> FindRepoFiles(Func<string, bool> nameMatches) =>
        FindFiles(new DirectoryInfo(RepoRoot()), nameMatches);

    internal static List<string> FindFiles(DirectoryInfo root, Func<string, bool> nameMatches)
    {
        var found = new List<string>();
        var pending = new Stack<DirectoryInfo>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            List<FileSystemInfo> entries;
            try
            {
                entries = dir.EnumerateFileSystemInfos().ToList();
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException)
            {
                throw new InvalidOperationException(
                    $"cannot read {Path.GetRelativePath(root.FullName, dir.FullName)} while looking for build files; "
                    + "fix its permissions or, if it is not repository content, add it to the skipped directories", e);
            }
            foreach (var entry in entries)
            {
                if (IsLink(entry)) continue;
                var relative = Path.GetRelativePath(root.FullName, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');
                if (entry is DirectoryInfo sub)
                {
                    if (!IsSkippedDir(sub.Name, relative)) pending.Push(sub);
                }
                else if (nameMatches(entry.Name))
                {
                    found.Add(relative);
                }
            }
        }
        found.Sort(StringComparer.Ordinal);
        return found;
    }

    private static bool IsDockerfileName(string name) =>
        name.StartsWith("Dockerfile", StringComparison.Ordinal)
        || name.StartsWith("Containerfile", StringComparison.Ordinal)
        || name.EndsWith(".Dockerfile", StringComparison.Ordinal);

    private static bool IsComposeName(string name) =>
        Regex.IsMatch(name, @"^(docker-)?compose(\.[\w-]+)?\.ya?ml$");

    [Fact]
    public void File_discovery_skips_ignored_directories()
    {
        var root = Directory.CreateTempSubdirectory("supply-chain-discovery-");
        try
        {
            void Write(string relative)
            {
                var path = Path.Combine(root.FullName, relative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "FROM x\n");
            }
            Write("deploy/Dockerfile");
            Write("frontend/node_modules/pkg/Dockerfile");
            Write("data/Dockerfile");
            Write("nashira_backend/data/git/checkout/Dockerfile");
            Write("deploy/tools/Dockerfile.tools");

            Assert.Equal(new[] { "deploy/Dockerfile", "deploy/tools/Dockerfile.tools" }, FindFiles(root, IsDockerfileName));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    /// <summary>A <see cref="FactAttribute"/> that is skipped on hosts where this process cannot create symbolic links.</summary>
    public sealed class SymlinkFactAttribute : FactAttribute
    {
        private static readonly Lazy<bool> CanCreateSymlinks = new(() =>
        {
            var probe = Directory.CreateTempSubdirectory("supply-chain-symlink-probe-");
            try
            {
                Directory.CreateSymbolicLink(Path.Combine(probe.FullName, "link"), probe.FullName);
                return true;
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            {
                return false;
            }
            finally
            {
                probe.Delete(recursive: true);
            }
        });

        public SymlinkFactAttribute()
        {
            if (!CanCreateSymlinks.Value) Skip = "this host cannot create symbolic links";
        }
    }

    [SymlinkFact]
    public void File_discovery_skips_links()
    {
        var root = Directory.CreateTempSubdirectory("supply-chain-discovery-");
        var outside = Directory.CreateTempSubdirectory("supply-chain-outside-");
        try
        {
            Directory.CreateDirectory(Path.Combine(root.FullName, "deploy"));
            File.WriteAllText(Path.Combine(root.FullName, "deploy", "Dockerfile"), "FROM scratch\n");
            File.WriteAllText(Path.Combine(outside.FullName, "Dockerfile"), "FROM x\n");
            Directory.CreateSymbolicLink(Path.Combine(root.FullName, "loop"), root.FullName);
            Directory.CreateSymbolicLink(Path.Combine(root.FullName, "elsewhere"), outside.FullName);
            File.CreateSymbolicLink(Path.Combine(root.FullName, "Dockerfile.link"), Path.Combine(outside.FullName, "Dockerfile"));

            Assert.Equal(new[] { "deploy/Dockerfile" }, FindFiles(root, IsDockerfileName));
        }
        finally
        {
            root.Delete(recursive: true);
            outside.Delete(recursive: true);
        }
    }

    // ── image references ───────────────────────────────────────────────────────────────────────────

    [GeneratedRegex(@"@sha256:[0-9a-f]{64}$")]
    private static partial Regex DigestSuffix();

    [GeneratedRegex(@"^[\w][\w.-]{0,127}$")]
    private static partial Regex TagPattern();

    /// <summary>
    /// True when <paramref name="imageRef"/> is <c>name:tag@sha256:&lt;64 hex&gt;</c>. The tag is required too: it is
    /// what a reader and Dependabot go by, while the digest is what the build actually pulls.
    /// </summary>
    internal static bool IsTagAndDigestPinned(string imageRef)
    {
        if (!DigestSuffix().IsMatch(imageRef)) return false;
        var name = imageRef[..imageRef.IndexOf('@')];
        var lastSlash = name.LastIndexOf('/');
        var colon = name.IndexOf(':', lastSlash + 1);
        return colon > lastSlash + 1 && TagPattern().IsMatch(name[(colon + 1)..]);
    }

    // ── shell commands ─────────────────────────────────────────────────────────────────────────────

    internal static List<List<string>> ShellCommands(string text) => ShellCommands(text, out _);

    /// <summary>
    /// Splits shell text into simple commands, each a list of words with quotes removed, and reports the operator that
    /// ended each one (<c>&amp;&amp;</c>, <c>||</c>, <c>;</c>, <c>|</c>, <c>&amp;</c>, a parenthesis, a backquote, a line
    /// break, or "" at the end of the text). A backslash line continuation joins lines; a <c>#</c> that starts a word
    /// comments out the rest of the line; <c>&gt;&amp;</c>, <c>&lt;&amp;</c> and <c>&amp;&gt;</c> are redirections.
    /// </summary>
    internal static List<List<string>> ShellCommands(string text, out List<string> separators)
    {
        var commands = new List<List<string>>();
        var ends = new List<string>();
        var words = new List<string>();
        var word = new StringBuilder();
        var inWord = false;
        var quote = '\0';

        void EndWord()
        {
            if (!inWord) return;
            words.Add(word.ToString());
            word.Clear();
            inWord = false;
        }

        void EndCommand(string separator)
        {
            EndWord();
            if (words.Count == 0) return;
            commands.Add(words);
            ends.Add(separator);
            words = new List<string>();
        }

        text = text.Replace("\r\n", "\n");
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var next = i + 1 < text.Length ? text[i + 1] : '\0';
            if (quote == '\'')
            {
                if (c == '\'') quote = '\0'; else word.Append(c);
                continue;
            }
            if (quote == '"')
            {
                if (c == '"') quote = '\0';
                else if (c == '\\' && next is '"' or '\\' or '$' or '`') word.Append(text[++i]);
                else word.Append(c);
                continue;
            }
            switch (c)
            {
                case '\'' or '"':
                    quote = c;
                    inWord = true;
                    break;
                case '\\' when i + 1 < text.Length:
                    if (next != '\n')
                    {
                        word.Append(next);
                        inWord = true;
                    }
                    i++;
                    break;
                case '#' when !inWord:
                    while (i + 1 < text.Length && text[i + 1] != '\n') i++;
                    break;
                case '&' when next == '>' || (inWord && word.Length > 0 && word[^1] is '>' or '<'):
                    word.Append(c);
                    inWord = true;
                    break;
                case '&' or '|' when next == c:
                    EndCommand(new string(c, 2));
                    i++;
                    break;
                case '|' when next == '&':
                    EndCommand("|");
                    i++;
                    break;
                case ';' or '|' or '&' or '\n' or '(' or ')' or '`':
                    EndCommand(c.ToString());
                    break;
                case ' ' or '\t':
                    EndWord();
                    break;
                default:
                    word.Append(c);
                    inWord = true;
                    break;
            }
        }
        EndCommand("");
        separators = ends;
        return commands;
    }

    /// <summary>
    /// One simple command a RUN executes: its leading NAME=value assignments, its words, the operator after it, and
    /// whether it was read from inside a command substitution.
    /// </summary>
    internal sealed record ShellCommand(int Run, List<string> Assignments, List<string> Words, string Separator, bool Substituted = false)
    {
        public override string ToString() => string.Join(' ', Assignments.Concat(Words));
    }

    private static bool IsAssignment(string word) => Regex.IsMatch(word, @"^[A-Za-z_][A-Za-z0-9_]*=");

    private static readonly HashSet<string> Shells = new(StringComparer.Ordinal) { "sh", "bash", "dash", "ash", "zsh", "ksh", "mksh" };

    // Programs that run the command given after their own options, with those options that take a separate value.
    private static readonly Dictionary<string, HashSet<string>> CommandWrappers = new(StringComparer.Ordinal)
    {
        ["exec"] = new(StringComparer.Ordinal) { "-a" },
        ["command"] = new(StringComparer.Ordinal),
        ["builtin"] = new(StringComparer.Ordinal),
        ["nohup"] = new(StringComparer.Ordinal),
        ["time"] = new(StringComparer.Ordinal) { "-f", "--format", "-o", "--output" },
        ["nice"] = new(StringComparer.Ordinal) { "-n", "--adjustment" },
        ["stdbuf"] = new(StringComparer.Ordinal) { "-i", "-o", "-e" },
        ["timeout"] = new(StringComparer.Ordinal) { "-s", "--signal", "-k", "--kill-after" },
        ["sudo"] = new(StringComparer.Ordinal)
        {
            "-u", "--user", "-g", "--group", "-h", "--host", "-p", "--prompt", "-C", "--close-from", "-D", "--chdir",
            "-R", "--chroot", "-r", "--role", "-t", "--type", "-U", "--other-user", "-T", "--command-timeout",
        },
        ["xargs"] = new(StringComparer.Ordinal)
        {
            "-a", "--arg-file", "-d", "--delimiter", "-E", "-I", "-L", "--max-lines", "-n", "--max-args", "-P",
            "--max-procs", "-s", "--max-chars",
        },
    };

    /// <summary>
    /// The commands one shell command really runs. Leading NAME=value assignments are split off (and passed on to
    /// what a wrapper runs); env, exec, command, nohup, time, nice, stdbuf, timeout, sudo and xargs run the command after
    /// their options; sh/bash -c and eval run their script; uvx, uv run and uv tool run are followed to a pip or python
    /// they run; and a command substitution (<c>$(...)</c> or a backquote) left inside a quoted word is read as
    /// commands too. The last command of a script takes the separator of the command that ran the script.
    /// </summary>
    internal static List<ShellCommand> Expand(int run, List<string> command, string separator, int depth = 0, bool substituted = false)
    {
        var results = new List<ShellCommand>();
        if (depth > 8) return results;

        foreach (var word in command)
            foreach (var marker in new[] { "$(", "`" })
            {
                var at = word.IndexOf(marker, StringComparison.Ordinal);
                if (at < 0) continue;
                foreach (var inner in ShellCommands(word[(at + marker.Length)..].TrimEnd(')', '`')))
                    results.AddRange(Expand(run, inner, ";", depth + 1, substituted: true));
            }

        var assignments = command.TakeWhile(IsAssignment).ToList();
        var words = command.Skip(assignments.Count).ToList();
        if (words.Count == 0)
        {
            if (assignments.Count > 0) results.Add(new ShellCommand(run, assignments, words, separator, substituted));
            return results;
        }

        List<string> With(IEnumerable<string> rest) => assignments.Concat(rest).ToList();
        var program = Path.GetFileName(words[0]);
        var script = Shells.Contains(program) ? ShellScript(words)
            : program == "eval" && words.Count > 1 ? string.Join(' ', words.Skip(1))
            : null;
        if (program == "env")
        {
            results.AddRange(Expand(run, With(EnvCommand(words)), separator, depth + 1, substituted));
            return results;
        }
        if (CommandWrappers.TryGetValue(program, out var valueOptions))
        {
            var j = 1;
            var lookupOnly = false;
            while (j < words.Count && words[j].Length > 1 && words[j].StartsWith('-'))
            {
                var option = words[j++];
                if (option == "--") break;
                if (program == "command" && option is "-v" or "-V") lookupOnly = true;
                if (valueOptions.Contains(option)) j++;
            }
            if (program == "timeout") j++; // the duration
            if (!lookupOnly && j < words.Count)
            {
                results.AddRange(Expand(run, With(words.Skip(j)), separator, depth + 1, substituted));
                return results;
            }
        }
        else if (script is not null)
        {
            var inner = ShellCommands(script, out var separators);
            for (var k = 0; k < inner.Count; k++)
                results.AddRange(Expand(run, With(inner[k]), k == inner.Count - 1 ? separator : separators[k], depth + 1, substituted));
            return results;
        }
        else if (program == "uvx" || (program == "uv" && words.Skip(1).FirstOrDefault(w => !w.StartsWith('-')) is "run" or "tool"))
        {
            var k = words.FindIndex(1, w => PipProgram().IsMatch(Path.GetFileName(w)) || PythonProgram().IsMatch(Path.GetFileName(w)));
            if (k > 0)
            {
                results.AddRange(Expand(run, With(words.Skip(k)), separator, depth + 1, substituted));
                return results;
            }
        }
        results.Add(new ShellCommand(run, assignments, words, separator, substituted));
        return results;
    }

    // The words env runs: its options removed (with -S/--split-string split into words), its NAME=value kept.
    private static List<string> EnvCommand(List<string> words)
    {
        var j = 1;
        var split = new List<string>();
        while (j < words.Count && words[j].Length > 1 && words[j].StartsWith('-'))
        {
            var option = words[j++];
            if (option == "--") break;
            if (option is "-u" or "--unset" or "-C" or "--chdir") j++;
            else if (option is "-S" or "--split-string")
            {
                if (j < words.Count) split.AddRange(Tokens(words[j++]));
                break;
            }
            else if (option.StartsWith("--split-string=", StringComparison.Ordinal))
            {
                split.AddRange(Tokens(option["--split-string=".Length..]));
                break;
            }
            else if (option.StartsWith("-S", StringComparison.Ordinal))
            {
                split.AddRange(Tokens(option[2..]));
                break;
            }
        }
        return split.Concat(words.Skip(j)).ToList();
    }

    // The script of `sh -c script` (options may be grouped, as in -ec), or null when the shell reads a file or stdin.
    private static string? ShellScript(List<string> words)
    {
        var hasCommandOption = false;
        var j = 1;
        for (; j < words.Count && words[j].Length > 1 && words[j][0] is '-' or '+'; j++)
        {
            var option = words[j];
            if (option == "--")
            {
                j++;
                break;
            }
            if (option is "-o" or "+o" or "-O" or "+O" or "--rcfile" or "--init-file")
            {
                j++;
                continue;
            }
            if (option[0] == '-' && !option.StartsWith("--", StringComparison.Ordinal) && option[1..].Contains('c'))
                hasCommandOption = true;
        }
        return hasCommandOption && j < words.Count ? words[j] : null;
    }

    // ── Dockerfile ─────────────────────────────────────────────────────────────────────────────────

    [GeneratedRegex(@"^\s*#\s*syntax\s*=\s*(?<ref>\S+)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex SyntaxDirective();

    [GeneratedRegex(@"^\s*#\s*\w+\s*=")]
    private static partial Regex AnyParserDirective();

    [GeneratedRegex(@"(?<!<)<<(?<strip>-?)(?<quote>[""']?)(?<word>[A-Za-z_][A-Za-z0-9_]*)\k<quote>")]
    private static partial Regex HeredocMarker();

    /// <summary>
    /// The Dockerfile's instructions, comments removed and line continuations joined. A RUN, COPY or ADD that opens
    /// here-documents (<c>&lt;&lt;EOF</c> ... <c>EOF</c>) keeps their bodies, one line each after the first line, so a
    /// body line is never read as an instruction. An unterminated here-document is left as ordinary lines.
    /// </summary>
    internal static List<string> DockerInstructions(string text)
    {
        var instructions = new List<string>();
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var current = "";
        for (var n = 0; n < lines.Length; n++)
        {
            var line = lines[n].TrimEnd();
            if (line.TrimStart().StartsWith('#')) continue;
            if (line.EndsWith('\\'))
            {
                current += line[..^1] + " ";
                continue;
            }
            current = (current + line).Trim();
            if (current.Length == 0) continue;
            if (Regex.IsMatch(current, @"^(RUN|COPY|ADD)\s", RegexOptions.IgnoreCase))
            {
                var bodies = new StringBuilder();
                var end = n;
                var terminated = true;
                foreach (Match marker in HeredocMarker().Matches(current))
                {
                    var strip = marker.Groups["strip"].Value == "-";
                    var delimiter = marker.Groups["word"].Value;
                    var k = end + 1;
                    while (k < lines.Length && (strip ? lines[k].TrimEnd().TrimStart('\t') : lines[k].TrimEnd()) != delimiter)
                        bodies.Append('\n').Append(lines[k++]);
                    if (k >= lines.Length)
                    {
                        terminated = false;
                        break;
                    }
                    end = k;
                }
                if (terminated)
                {
                    current += bodies.ToString();
                    n = end;
                }
            }
            instructions.Add(current);
            current = "";
        }
        if (current.Trim().Length > 0) instructions.Add(current.Trim());
        return instructions;
    }

    private static string FirstLine(string instruction) => instruction.Split('\n')[0];

    private static string[] Tokens(string instruction) =>
        instruction.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    // The words of a JSON array (exec form) argument, or null; Docker reads an argument that is not a valid JSON array of
    // strings as shell form.
    private static List<string>? JsonArray(string text)
    {
        var trimmed = text.Trim();
        if (!trimmed.StartsWith('[')) return null;
        try
        {
            var words = JsonSerializer.Deserialize<List<string?>>(trimmed);
            return words is null || words.Any(w => w is null) ? null : words.Select(w => w!).ToList();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // The source and destination paths of a COPY or ADD (its --flags removed), in shell or JSON form.
    private static List<string> InstructionPaths(string firstLine)
    {
        var rest = Regex.Replace(firstLine, @"^\S+\s+(--\S+\s+)*", "");
        return JsonArray(rest) ?? Tokens(rest).ToList();
    }

    /// <summary>The commands of one RUN instruction (RUN's own --flags removed), exec form and here-documents included.</summary>
    internal static List<ShellCommand> InstructionCommands(string instruction, int run)
    {
        var body = Regex.Replace(instruction, @"^RUN\s+(--\S+\s+)*", "", RegexOptions.IgnoreCase);
        if (JsonArray(body) is { Count: > 0 } exec) return Expand(run, exec, "");
        var commands = ShellCommands(body, out var separators);
        return commands.SelectMany((c, k) => Expand(run, c, separators[k])).ToList();
    }

    /// <summary>The commands of every RUN instruction, in order, numbered by RUN.</summary>
    internal static List<ShellCommand> RunCommands(string dockerfile)
    {
        var commands = new List<ShellCommand>();
        var run = 0;
        foreach (var instruction in DockerInstructions(dockerfile))
            if (Regex.IsMatch(instruction, @"^RUN\s", RegexOptions.IgnoreCase))
                commands.AddRange(InstructionCommands(instruction, ++run));
        return commands;
    }

    [GeneratedRegex(@"^(?:git@|git://|ssh://|github\.com/)|^[A-Za-z][A-Za-z0-9+.-]*://[^#]*\.git(?:#|$)")]
    private static partial Regex GitSource();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9+.-]*://")]
    private static partial Regex UrlSource();

    // What is wrong with one ADD source: a git source must name a commit, a URL must carry a sha256 checksum, and a
    // variable could be either.
    private static string? AddSourceViolation(string source, string? checksum)
    {
        if (source.Contains('$')) return "a variable ADD source cannot be checked";
        if (GitSource().IsMatch(source))
            return Regex.IsMatch(source, @"#[0-9a-f]{40}(:|$)") ? null : "a git source must name a full commit SHA (#<40 hex>)";
        if (UrlSource().IsMatch(source))
            return checksum is not null && Regex.IsMatch(checksum, "^sha256:[0-9a-f]{64}$") ? null : "a remote URL needs --checksum=sha256:<64 hex>";
        return null;
    }

    /// <summary>
    /// Every external input in a Dockerfile that is not pinned, with where it appears: an image (FROM, COPY/ADD --from,
    /// RUN --mount from=, the syntax directive) without a tag and digest, or a remote ADD without a checksum or commit.
    /// </summary>
    internal static List<string> DockerfileViolations(string text)
    {
        var violations = new List<string>();

        // Parser directives are only recognised in the leading comment block.
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (!AnyParserDirective().IsMatch(line)) break;
            var syntax = SyntaxDirective().Match(line);
            if (syntax.Success && !IsTagAndDigestPinned(syntax.Groups["ref"].Value))
                violations.Add($"syntax directive: {syntax.Groups["ref"].Value}");
        }

        var stages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stageCount = 0;

        void CheckSource(string kind, string source)
        {
            if (stages.Contains(source) || (int.TryParse(source, out var index) && index >= 0 && index < stageCount))
                return;
            if (!IsTagAndDigestPinned(source)) violations.Add($"{kind}: {source}");
        }

        foreach (var instruction in DockerInstructions(text))
        {
            var firstLine = FirstLine(instruction);
            var tokens = Tokens(firstLine);
            var keyword = tokens[0].ToUpperInvariant();
            var args = tokens.Skip(1).ToList();

            if (keyword == "FROM")
            {
                var positional = args.Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToList();
                if (positional.Count == 0)
                {
                    violations.Add($"FROM without an image: {instruction}");
                    continue;
                }
                var image = positional[0];
                // A variable cannot be verified here, so it is a violation rather than a pass.
                if (!image.Equals("scratch", StringComparison.OrdinalIgnoreCase)) CheckSource("FROM", image);
                if (positional.Count >= 3 && positional[1].Equals("AS", StringComparison.OrdinalIgnoreCase))
                    stages.Add(positional[2]);
                stageCount++;
            }
            else if (keyword is "COPY" or "ADD")
            {
                var flags = args.TakeWhile(a => a.StartsWith("--", StringComparison.Ordinal)).ToList();
                foreach (var flag in flags)
                    if (flag.StartsWith("--from=", StringComparison.OrdinalIgnoreCase))
                        CheckSource($"{keyword} --from", flag["--from=".Length..]);
                if (keyword == "ADD")
                {
                    var checksum = flags.FirstOrDefault(f => f.StartsWith("--checksum=", StringComparison.OrdinalIgnoreCase))?["--checksum=".Length..];
                    foreach (var source in InstructionPaths(firstLine).SkipLast(1))
                        if (AddSourceViolation(source, checksum) is { } problem) violations.Add($"ADD {source}: {problem}");
                }
            }
            else if (keyword == "RUN")
            {
                foreach (var flag in args.TakeWhile(a => a.StartsWith("--", StringComparison.Ordinal)))
                {
                    if (!flag.StartsWith("--mount=", StringComparison.OrdinalIgnoreCase)) continue;
                    foreach (var option in flag["--mount=".Length..].Split(','))
                        if (option.StartsWith("from=", StringComparison.OrdinalIgnoreCase))
                            CheckSource("RUN --mount from", option["from=".Length..]);
                }
            }
        }
        return violations;
    }

    [Fact]
    public void Dockerfiles_pin_every_external_image_to_tag_and_digest()
    {
        var dockerfiles = FindRepoFiles(IsDockerfileName);
        Assert.Contains("deploy/Dockerfile", dockerfiles);
        Assert.Contains("deploy/Dockerfile.frontend", dockerfiles);

        var violations = dockerfiles
            .SelectMany(f => DockerfileViolations(ReadRepoFile(f)).Select(v => $"{f}: {v}"))
            .ToList();
        Assert.True(violations.Count == 0, "unpinned image references:\n" + string.Join("\n", violations));
    }

    [Fact]
    public void Dockerfiles_declare_a_pinned_syntax_directive()
    {
        foreach (var file in new[] { "deploy/Dockerfile", "deploy/Dockerfile.frontend" })
        {
            var first = ReadRepoFile(file).Replace("\r\n", "\n").Split('\n')[0];
            var syntax = SyntaxDirective().Match(first);
            Assert.True(syntax.Success, $"{file}: first line is not a syntax directive");
            Assert.True(IsTagAndDigestPinned(syntax.Groups["ref"].Value), $"{file}: syntax directive is not digest pinned");
        }
    }

    private const string Digest = "@sha256:83d923b3c7447fd998cbada9d918d67f64efc7375a104f4ce681f0e8cd496400";
    private const string Sha256 = "83d923b3c7447fd998cbada9d918d67f64efc7375a104f4ce681f0e8cd496400";
    private const string CommitSha = "3d3c42e5aac5ba805825da76410c181273ba90b1";

    [Theory]
    [InlineData("FROM node:22-alpine AS deps")]
    [InlineData("FROM node@sha256:83d923b3c7447fd998cbada9d918d67f64efc7375a104f4ce681f0e8cd496400")]
    [InlineData("FROM node:22-alpine@sha256:83d923b3c7447fd998cbada9d918d67f64efc7375a104f4ce681f0e8cd49640")]
    [InlineData("FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build")]
    [InlineData("ARG BASE=node:22\nFROM $BASE")]
    [InlineData("FROM busybox:1" + Digest + " AS a\nCOPY --from=ghcr.io/astral-sh/uv:0.13.8 /uv /bin/")]
    [InlineData("FROM busybox:1" + Digest + "\nCOPY --chown=app:app \\\n  --from=alpine:3 /x /y")]
    [InlineData("FROM busybox:1" + Digest + "\nRUN --mount=type=bind,from=alpine:3,target=/m true")]
    [InlineData("# syntax=docker/dockerfile:1.7\nFROM scratch")]
    // remote ADD sources
    [InlineData("FROM busybox:1" + Digest + "\nADD https://example.invalid/tool.tgz /opt/")]
    [InlineData("FROM busybox:1" + Digest + "\nADD --checksum=sha256:abc https://example.invalid/tool.tgz /opt/")]
    [InlineData("FROM busybox:1" + Digest + "\nADD --chown=1:1 [\"https://example.invalid/a\", \"/a\"]")]
    [InlineData("FROM busybox:1" + Digest + "\nADD git@github.com:example/repo.git#main /src")]
    [InlineData("FROM busybox:1" + Digest + "\nADD https://github.com/example/repo.git#v1.0 /src")]
    [InlineData("FROM busybox:1" + Digest + "\nARG URL\nADD $URL /opt/")]
    // an unpinned FROM after a here-document is still read as an instruction
    [InlineData("FROM busybox:1" + Digest + "\nRUN <<EOF\ntrue\nEOF\nFROM alpine:3")]
    public void Dockerfile_checker_flags_unpinned_references(string dockerfile)
    {
        Assert.NotEmpty(DockerfileViolations(dockerfile));
    }

    [Fact]
    public void Dockerfile_checker_accepts_pinned_images_and_local_stages()
    {
        var dockerfile = string.Join('\n',
            $"# syntax=docker/dockerfile:1.7{Digest}",
            "",
            $"FROM node:22-alpine{Digest} AS deps",
            "RUN npm ci --ignore-scripts",
            $"FROM registry.example:5000/team/img:1.2{Digest} AS build",
            "COPY --from=deps /app /app",
            "COPY --from=0 /x /y",
            $"COPY --from=ghcr.io/astral-sh/uv:0.13.8{Digest} /uv /bin/",
            "RUN --mount=type=cache,target=/c --mount=type=bind,from=build,target=/b true",
            $"ADD --checksum=sha256:{Sha256} https://example.invalid/tool.tgz /opt/",
            $"ADD https://github.com/example/repo.git#{CommitSha} /src",
            "ADD vendor/local.tar.gz /opt/",
            // a here-document body is file content, not an instruction
            "COPY <<EOF /etc/motd",
            "FROM alpine:3",
            "EOF",
            "FROM scratch",
            "COPY --from=build /app /app");
        Assert.Empty(DockerfileViolations(dockerfile));
    }

    // ── compose ────────────────────────────────────────────────────────────────────────────────────

    private static YamlMappingNode? LoadMapping(string yaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        return stream.Documents.Count == 0 ? null : stream.Documents[0].RootNode as YamlMappingNode;
    }

    private static YamlNode? Child(YamlMappingNode? map, string key) =>
        map is not null && map.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;

    private static string? Scalar(YamlMappingNode? map, string key) => (Child(map, key) as YamlScalarNode)?.Value;

    [GeneratedRegex(@"^(?:[A-Za-z][A-Za-z0-9+.-]*://|git@|github\.com/)")]
    private static partial Regex RemoteContext();

    /// <summary>
    /// Compose services whose image may be pulled without a tag and digest, or whose build cannot be checked. A
    /// service built from this repository (<c>build:</c>) must set <c>pull_policy: build</c>: under any other policy
    /// (<c>never</c> included, which neither builds nor pulls) Compose may run an existing image with that tag instead
    /// of building it. Its build must be local, an inline Dockerfile must pin its images, a named Dockerfile must be
    /// one the Dockerfile checks discover, and an additional <c>docker-image://</c> context must be pinned. Every
    /// other service's <c>image:</c> must carry a tag and digest.
    /// </summary>
    internal static List<string> ComposeViolations(string yaml)
    {
        var violations = new List<string>();
        if (Child(LoadMapping(yaml), "services") is not YamlMappingNode services)
        {
            violations.Add("no services mapping");
            return violations;
        }
        foreach (var (key, value) in services.Children)
        {
            var name = (key as YamlScalarNode)?.Value ?? "?";
            var service = value as YamlMappingNode;
            var pullPolicy = Scalar(service, "pull_policy");
            if (Child(service, "build") is { } build)
            {
                if (pullPolicy != "build")
                    violations.Add($"service {name}: built locally with pull_policy {pullPolicy ?? "unset"}, not build");
                violations.AddRange(BuildViolations(build).Select(v => $"service {name}: {v}"));
                continue;
            }
            var image = Scalar(service, "image");
            if (image is null || !IsTagAndDigestPinned(image))
                violations.Add($"service {name}: image {image ?? "(none)"} (pull_policy {pullPolicy ?? "unset"})");
        }
        return violations;
    }

    private static IEnumerable<string> BuildViolations(YamlNode build)
    {
        var map = build as YamlMappingNode;
        var context = build is YamlScalarNode scalar ? scalar.Value : Scalar(map, "context");
        if (context is not null && RemoteContext().IsMatch(context))
            yield return $"remote build context {context}: its Dockerfile cannot be checked here";
        if (map is null) yield break;
        if (Scalar(map, "dockerfile_inline") is { } inline)
            foreach (var v in DockerfileViolations(inline)) yield return $"dockerfile_inline: {v}";
        if (Scalar(map, "dockerfile") is { } dockerfile && !IsDockerfileName(Path.GetFileName(dockerfile)))
            yield return $"dockerfile {dockerfile} is not named Dockerfile*, Containerfile* or *.Dockerfile, so no Dockerfile check reads it";
        IEnumerable<string> contexts = Child(map, "additional_contexts") switch
        {
            YamlMappingNode m => m.Children.Values.OfType<YamlScalarNode>().Select(v => v.Value ?? ""),
            YamlSequenceNode s => s.Children.OfType<YamlScalarNode>().Select(v => (v.Value ?? "").Split('=', 2)[^1]),
            _ => [],
        };
        foreach (var extra in contexts)
        {
            if (extra.StartsWith("docker-image://", StringComparison.Ordinal))
            {
                if (!IsTagAndDigestPinned(extra["docker-image://".Length..])) yield return $"additional context {extra} is not pinned to a tag and digest";
            }
            else if (RemoteContext().IsMatch(extra))
            {
                yield return $"remote additional context {extra} cannot be checked here";
            }
        }
    }

    [Fact]
    public void Compose_files_pin_every_pulled_image_to_tag_and_digest()
    {
        var composeFiles = FindRepoFiles(IsComposeName);
        Assert.Contains("deploy/docker-compose.yml", composeFiles);

        var violations = composeFiles
            .SelectMany(f => ComposeViolations(ReadRepoFile(f)).Select(v => $"{f}: {v}"))
            .ToList();
        Assert.True(violations.Count == 0, "compose images that may be pulled unpinned:\n" + string.Join("\n", violations));
    }

    [Theory]
    [InlineData("services:\n  db:\n    image: postgres:17-alpine\n")]
    [InlineData("services:\n  db:\n    image: postgres@sha256:84962f84a57fd2e6333de040999ad81cb6497e10bbf428579955fec06c5db325\n")]
    [InlineData("services:\n  db:\n    restart: always\n")]
    [InlineData("volumes: {}\n")]
    [InlineData("services:\n  backend:\n    build:\n      context: ..\n    image: nashira-backend:latest\n")]
    [InlineData("services:\n  backend:\n    build: ..\n    image: nashira-backend:latest\n    pull_policy: always\n")]
    [InlineData("services:\n  backend:\n    build: ..\n    image: nashira-backend:latest\n    pull_policy: missing\n")]
    [InlineData("services:\n  backend:\n    build: ..\n    image: nashira-backend:latest\n    pull_policy: if_not_present\n")]
    [InlineData("services:\n  backend:\n    build: ..\n    image: nashira-backend:latest\n    pull_policy: never\n")]
    [InlineData("services:\n  backend:\n    build: ..\n    image: nashira-backend:1" + Digest + "\n")]
    [InlineData("services:\n  backend:\n    image: nashira-backend:latest\n    pull_policy: build\n")]
    [InlineData("services:\n  backend:\n    image: nashira-backend:latest\n    pull_policy: never\n")]
    [InlineData("services:\n  backend:\n    build:\n      context: ..\n      dockerfile_inline: |\n        FROM alpine:3\n    pull_policy: build\n")]
    [InlineData("services:\n  backend:\n    build: https://github.com/example/repo.git#main\n    pull_policy: build\n")]
    [InlineData("services:\n  backend:\n    build:\n      context: git@github.com:example/repo.git\n    pull_policy: build\n")]
    [InlineData("services:\n  backend:\n    build:\n      context: ..\n      additional_contexts:\n        base: docker-image://alpine:3\n    pull_policy: build\n")]
    [InlineData("services:\n  backend:\n    build:\n      context: ..\n      additional_contexts:\n        - src=https://example.invalid/src.tar.gz\n    pull_policy: build\n")]
    [InlineData("services:\n  backend:\n    build:\n      context: ..\n      dockerfile: deploy/backend.build\n    pull_policy: build\n")]
    public void Compose_checker_flags_images_that_may_be_pulled_unpinned(string yaml)
    {
        Assert.NotEmpty(ComposeViolations(yaml));
    }

    [Fact]
    public void Compose_checker_accepts_pinned_and_build_only_services()
    {
        const string yaml = """
            services:
              db:
                image: postgres:17-alpine@sha256:84962f84a57fd2e6333de040999ad81cb6497e10bbf428579955fec06c5db325
              backend:
                build:
                  context: ..
                  dockerfile: deploy/Dockerfile
                  additional_contexts:
                    base: docker-image://alpine:3@sha256:84962f84a57fd2e6333de040999ad81cb6497e10bbf428579955fec06c5db325
                    vendor: ./vendor
                image: nashira-backend:latest
                pull_policy: build
              frontend:
                build: ..
                image: nashira-frontend:latest
                pull_policy: build
              tool:
                build:
                  context: .
                  dockerfile_inline: |
                    FROM alpine:3@sha256:84962f84a57fd2e6333de040999ad81cb6497e10bbf428579955fec06c5db325
                pull_policy: build
            """;
        Assert.Empty(ComposeViolations(yaml));
    }

    // ── docker commands in scripts ─────────────────────────────────────────────────────────────────

    // docker's own options before the subcommand: those that take a separate value, and flags.
    private static readonly HashSet<string> DockerGlobalValueOptions = new(StringComparer.Ordinal)
    {
        "--config", "-c", "--context", "-H", "--host", "-l", "--log-level", "--tlscacert", "--tlscert", "--tlskey",
    };

    private static readonly HashSet<string> DockerGlobalFlagOptions = new(StringComparer.Ordinal)
    {
        "-D", "--debug", "--tls", "--tlsverify", "-v", "--version", "-h", "--help",
    };

    // docker run / create options that take a separate value (`--opt value`); `--opt=value` takes none.
    private static readonly HashSet<string> DockerRunValueOptions = new(StringComparer.Ordinal)
    {
        "-a", "--attach", "--add-host", "--cap-add", "--cap-drop", "--cidfile", "--cpus", "--cpu-shares", "-c",
        "--device", "--dns", "-e", "--env", "--env-file", "--entrypoint", "--gpus", "--group-add", "-h", "--hostname",
        "--ipc", "-l", "--label", "--label-file", "--log-driver", "--log-opt", "-m", "--memory", "--memory-swap",
        "--mount", "--name", "--network", "--net", "-p", "--publish", "--pid", "--platform", "--pull", "--restart",
        "--runtime", "--security-opt", "--shm-size", "--stop-signal", "--stop-timeout", "--tmpfs", "-u", "--user",
        "--ulimit", "-v", "--volume", "--volumes-from", "-w", "--workdir",
    };

    // docker run / create options that take no value.
    private static readonly HashSet<string> DockerRunFlagOptions = new(StringComparer.Ordinal)
    {
        "--rm", "-i", "--interactive", "-t", "--tty", "-it", "-ti", "-d", "--detach", "--init", "--privileged",
        "--read-only", "-P", "--publish-all", "--no-healthcheck", "-q", "--quiet",
    };

    // docker pull options (-a/--all-tags is refused: it pulls every tag of an unpinned name).
    private static readonly HashSet<string> DockerPullValueOptions = new(StringComparer.Ordinal) { "--platform" };
    private static readonly HashSet<string> DockerPullFlagOptions = new(StringComparer.Ordinal) { "-q", "--quiet", "--disable-content-trust" };

    // How many words an option takes (1 or 2), or 0 when it is not a known option.
    private static int OptionWords(string word, HashSet<string> valueOptions, HashSet<string> flagOptions)
    {
        var option = word.Split('=', 2)[0];
        if (word.Contains('=') && option.StartsWith("--", StringComparison.Ordinal)
            && (valueOptions.Contains(option) || flagOptions.Contains(option))) return 1;
        if (flagOptions.Contains(word)) return 1;
        return valueOptions.Contains(word) ? 2 : 0;
    }

    /// <summary>
    /// The image of every <c>docker run</c>, <c>docker create</c> and <c>docker pull</c> (also as <c>docker container
    /// run|create</c> and <c>docker image pull</c>, and after docker's own options such as <c>--context</c>) in shell
    /// text, comments ignored; and the commands whose image cannot be determined: an unknown option, a variable, or no
    /// image at all.
    /// </summary>
    internal static List<string> DockerRunImages(string script, out List<string> problems)
    {
        var images = new List<string>();
        problems = new List<string>();
        foreach (var command in ShellCommands(script))
        {
            for (var i = 0; i < command.Count; i++)
            {
                if (Path.GetFileName(command[i]) != "docker") continue;
                var shown = string.Join(' ', command);
                var j = i + 1;
                var unknown = false;
                while (j < command.Count && command[j].StartsWith('-'))
                {
                    var n = OptionWords(command[j], DockerGlobalValueOptions, DockerGlobalFlagOptions);
                    if (n == 0)
                    {
                        problems.Add($"docker with an unrecognized option {command[j]}: {shown}");
                        unknown = true;
                        break;
                    }
                    j += n;
                }
                if (unknown || j >= command.Count)
                {
                    i = j;
                    continue;
                }
                if (command[j] is "container" or "image" && j + 1 < command.Count) j++;
                var subcommand = command[j];
                var (valueOptions, flagOptions) = subcommand switch
                {
                    "run" or "create" => (DockerRunValueOptions, DockerRunFlagOptions),
                    "pull" => (DockerPullValueOptions, DockerPullFlagOptions),
                    _ => (null, null),
                };
                if (valueOptions is null || flagOptions is null) continue;

                string? image = null;
                for (j++; j < command.Count;)
                {
                    var word = command[j];
                    if (!word.StartsWith('-'))
                    {
                        image = word;
                        break;
                    }
                    var n = subcommand == "pull" && word is "-a" or "--all-tags" ? 0 : OptionWords(word, valueOptions, flagOptions);
                    if (n == 0)
                    {
                        problems.Add($"docker {subcommand} with an unrecognized or refused option {word}: {shown}");
                        image = "";
                        break;
                    }
                    j += n;
                }
                if (image is null) problems.Add($"docker {subcommand} without an image: {shown}");
                else if (image.Contains('$')) problems.Add($"docker {subcommand} image is a variable: {image}");
                else if (image.Length > 0) images.Add(image);
                i = j;
            }
        }
        return images;
    }

    [Fact]
    public void Security_scan_script_pins_every_scanner_image()
    {
        var images = DockerRunImages(ReadRepoFile("scripts/security-scan.sh"), out var problems);
        Assert.True(problems.Count == 0, "scripts/security-scan.sh:\n" + string.Join("\n", problems));

        foreach (var scanner in new[] { "gitleaks", "semgrep", "trivy" })
            Assert.True(images.Any(r => r.Contains($"/{scanner}:", StringComparison.Ordinal)),
                $"scripts/security-scan.sh: no docker run of a {scanner} image found");

        var unpinned = images.Where(r => !IsTagAndDigestPinned(r)).ToList();
        Assert.True(unpinned.Count == 0, "unpinned scanner images:\n" + string.Join("\n", unpinned));
    }

    private const string Pinned = "@sha256:c00b6bd0aeb3071cbcb79009cb16a60dd9e0a7c60e2be9ab65d25e6bc8abbb7f";

    [Theory]
    [InlineData("docker run --rm alpine sh -c true\n")]
    [InlineData("docker run --rm -v \"$PWD:/repo:ro\" busybox:1 true\n")]
    [InlineData("docker run --rm zricethezav/gitleaks:v8.30.1 detect\n")]
    [InlineData("# docker run --rm zricethezav/gitleaks:v8.30.1" + Pinned + " detect\ndocker run --rm zricethezav/gitleaks:v8.30.1 detect\n")]
    [InlineData("docker run --rm zricethezav/gitleaks:v8.30.1" + Pinned + " detect  # pinned\ndocker container run --rm \\\n  -w /src semgrep/semgrep scan\n")]
    [InlineData("run() {\n  docker run --rm -v \"$PWD:/src:ro\" \"$IMAGE\" scan\n}\n")]
    [InlineData("docker run --rm --some-new-flag value zricethezav/gitleaks:v8.30.1" + Pinned + "\n")]
    [InlineData("docker run --rm -v \"$PWD:/src:ro\"\n")]
    [InlineData("docker --context remote run --rm alpine:3 true\n")]
    [InlineData("docker -H tcp://docker.example.invalid:2376 --tls run alpine:3\n")]
    [InlineData("docker --some-global-flag run alpine:3" + Pinned + "\n")]
    [InlineData("docker pull alpine:3\n")]
    [InlineData("docker image pull --platform linux/amd64 alpine:3\n")]
    [InlineData("docker pull --all-tags alpine\n")]
    [InlineData("docker create --name x alpine:3\n")]
    [InlineData("sudo docker container create alpine:3\n")]
    public void Scanner_image_checker_flags_unpinned_or_unknown_images(string script)
    {
        var images = DockerRunImages(script, out var problems);
        Assert.True(problems.Count > 0 || images.Any(i => !IsTagAndDigestPinned(i)),
            "expected an unpinned image or a problem; images: " + string.Join(", ", images));
    }

    [Fact]
    public void Scanner_image_checker_reads_only_live_docker_runs()
    {
        var script = string.Join('\n',
            "#!/usr/bin/env bash",
            "# docker run --rm alpine true",
            "echo \"docker run is how we scan\"",
            $"docker run --rm -v \"$PWD:/repo:ro\" --workdir=/repo zricethezav/gitleaks:v8.30.1{Pinned} detect --source=/repo",
            "local -a scan=(",
            $"  docker run --rm --env A=b -v \"$PWD:/src:ro\" -w /src semgrep/semgrep:1.190.0{Pinned}",
            "  semgrep scan --config p/default",
            ")",
            $"docker --context default pull aquasec/trivy:0.77.0{Pinned}",
            "docker version",
            "docker image ls");
        var images = DockerRunImages(script, out var problems);
        Assert.Empty(problems);
        Assert.Equal(new[]
        {
            $"zricethezav/gitleaks:v8.30.1{Pinned}", $"semgrep/semgrep:1.190.0{Pinned}", $"aquasec/trivy:0.77.0{Pinned}",
        }, images);
    }

    // ── Python requirements ────────────────────────────────────────────────────────────────────────

    // A requirement's first token: name==version with a concrete version (no wildcard, range, marker, extra, URL or
    // arbitrary equality).
    [GeneratedRegex(@"^(?<name>[A-Za-z0-9](?:[A-Za-z0-9._-]*[A-Za-z0-9])?)==(?<version>[0-9][0-9A-Za-z.+!_-]*)$")]
    private static partial Regex PinToken();

    // Every later token: one sha256 hash option.
    [GeneratedRegex(@"^--hash=sha256:(?<hex>[0-9a-f]{64})$")]
    private static partial Regex HashToken();

    private static string NormalizeName(string name) => Regex.Replace(name.ToLowerInvariant(), @"[-_.]+", "-");

    internal static List<string> RequirementLines(string text) => RequirementLines(text, out _);

    /// <summary>
    /// The logical requirement lines of a requirements file, read the way pip reads them: a line ending in a backslash
    /// is joined with the next, but a comment line never is, and a comment line ends a continuation; then a comment
    /// (a # at the start or after whitespace) is cut off. A comment line that ends in a backslash is reported, since a
    /// reader would take the next line for part of the comment while pip reads it.
    /// </summary>
    internal static List<string> RequirementLines(string text, out List<string> problems)
    {
        var logical = new List<string>();
        problems = new List<string>();
        var joined = new StringBuilder();
        var joining = false;
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var isComment = Regex.IsMatch(raw, @"^\s*#");
            if (isComment && raw.TrimEnd().EndsWith('\\'))
                problems.Add($"comment line ends in a backslash, but pip does not continue a comment: {raw.Trim()}");
            if (!raw.EndsWith('\\') || isComment)
            {
                if (!isComment) joined.Append(raw);
                if (joining || !isComment) logical.Add(joined.ToString());
                joined.Clear();
                joining = false;
            }
            else
            {
                joined.Append(raw.Trim('\\'));
                joining = true;
            }
        }
        if (joining) logical.Add(joined.ToString());
        return logical
            .Select(l => Regex.Replace(l, @"(^|\s+)#.*$", "").Trim())
            .Where(l => l.Length > 0)
            .ToList();
    }

    /// <summary>
    /// What is wrong with each requirement: its first token must be an exact name==version pin, and every later token a
    /// <c>--hash=sha256:&lt;64 hex&gt;</c> option, with at least one hash, no hash twice, and no package twice. Any other
    /// token (a per-requirement pip option such as --no-binary, an environment marker, a space-separated hash) is a
    /// violation, as is a comment line that ends in a backslash.
    /// </summary>
    internal static List<string> RequirementsViolations(string text, out int requirementCount)
    {
        var lines = RequirementLines(text, out var violations);
        requirementCount = lines.Count;
        var packages = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            var tokens = Tokens(line);
            var spec = tokens[0];
            var pin = PinToken().Match(spec);
            if (!pin.Success) violations.Add($"{spec}: not an exact name==version pin");
            else if (!packages.Add(NormalizeName(pin.Groups["name"].Value))) violations.Add($"{spec}: package pinned more than once");
            if (tokens.Length == 1) violations.Add($"{spec}: no --hash=sha256: entry");
            var hashes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var token in tokens.Skip(1))
            {
                if (!HashToken().IsMatch(token)) violations.Add($"{spec}: {token} is not a --hash=sha256:<64 hex> option");
                else if (!hashes.Add(token)) violations.Add($"{spec}: {token} is listed twice");
            }
        }
        return violations;
    }

    [Theory]
    [InlineData("deploy/python/requirements.txt")]
    [InlineData("deploy/python/requirements-ssh-legacy.txt")]
    public void Python_requirements_are_pinned_and_hashed(string file)
    {
        var violations = RequirementsViolations(ReadRepoFile(file), out var count);
        Assert.True(count > 0, $"{file} lists no requirements");
        Assert.True(violations.Count == 0, "requirements without a pin or hash:\n" + string.Join("\n", violations));
    }

    // The pre-built ssh-legacy environment exists for paramiko < 5 (paramiko 5 removed ssh-rsa). A bump to 5 would
    // silently remove the fallback, and a seeded row naming other versions than the image installs would never be
    // adopted (PythonEnvironmentSeeder.AdoptPrebuiltAsync).
    [Fact]
    public void Ssh_legacy_requirements_keep_paramiko_below_5_and_match_the_seeded_environment()
    {
        var pins = RequirementLines(ReadRepoFile("deploy/python/requirements-ssh-legacy.txt"))
            .Select(l => PinToken().Match(Tokens(l)[0]))
            .Where(m => m.Success)
            .ToDictionary(m => NormalizeName(m.Groups["name"].Value), m => m.Groups["version"].Value, StringComparer.Ordinal);
        Assert.True(pins.TryGetValue("paramiko", out var paramiko), "ssh-legacy does not pin paramiko");
        Assert.True(int.Parse(paramiko!.Split('.')[0]) < 5, $"ssh-legacy pins paramiko {paramiko}; it must stay below 5");

        var seeded = nashira_backend.Services.Ai.Seed.PythonEnvironmentSeeder.SshLegacyRequirements.Split('\n');
        Assert.NotEmpty(seeded);
        foreach (var line in seeded)
        {
            var pin = PinToken().Match(line);
            Assert.True(pin.Success, $"seeded ssh-legacy line is not an exact pin: {line}");
            var name = NormalizeName(pin.Groups["name"].Value);
            Assert.True(pins.TryGetValue(name, out var version) && version == pin.Groups["version"].Value,
                $"seeded {line} is not what requirements-ssh-legacy.txt pins ({version ?? "nothing"})");
        }
    }

    private const string NetmikoHash = "--hash=sha256:b4875b36604bcc7a72339f3b4d3091ce545ce0b4629f77f7844413b1c380d0e6";
    private const string OtherHash = "--hash=sha256:6264cf8afcbd9c10efb832bacabb9a89370452d522f6c20532d2ad0fefcbdd69";

    [Theory]
    [InlineData("netmiko==4.8.0\n")]
    [InlineData("netmiko>=4.8 \\\n    " + NetmikoHash + "\n")]
    [InlineData("netmiko==4.* " + NetmikoHash + "\n")]
    [InlineData("netmiko==4.8.* " + NetmikoHash + "\n")]
    [InlineData("netmiko===4.8.0 " + NetmikoHash + "\n")]
    [InlineData("netmiko==4.8.0,<5 " + NetmikoHash + "\n")]
    [InlineData("netmiko==4.8.0 \\\n    " + NetmikoHash + "\nscp==0.16.2\n")]
    [InlineData("netmiko==4.8.0 --hash=md5:0123456789abcdef0123456789abcdef\n")]
    [InlineData("netmiko==4.8.0 --hash=sha256:b4875b36\n")]
    [InlineData("--index-url https://example.invalid/simple\n")]
    // per-requirement pip options after the hashes
    [InlineData("netmiko==4.8.0 \\\n    " + NetmikoHash + " \\\n    " + OtherHash + " \\\n    --no-binary=netmiko\n")]
    [InlineData("netmiko==4.8.0 " + NetmikoHash + " --no-binary netmiko\n")]
    [InlineData("netmiko==4.8.0 " + NetmikoHash + " --only-binary=:none:\n")]
    [InlineData("netmiko==4.8.0 " + NetmikoHash + " --config-settings=x=y\n")]
    [InlineData("netmiko==4.8.0 " + NetmikoHash + " --global-option=build_ext\n")]
    [InlineData("netmiko==4.8.0 " + NetmikoHash + " -i https://example.invalid/simple\n")]
    [InlineData("netmiko==4.8.0 " + NetmikoHash + "\n--find-links https://example.invalid/wheels\n")]
    [InlineData("netmiko==4.8.0 " + NetmikoHash + "\n--extra-index-url https://example.invalid/simple\n")]
    [InlineData("netmiko==4.8.0 " + NetmikoHash + "\n-r other.txt\n")]
    // environment markers, extras, URLs
    [InlineData("netmiko==4.8.0 ; python_version < \"3.0\" " + NetmikoHash + "\n")]
    [InlineData("netmiko==4.8.0;python_version<\"3.0\" " + NetmikoHash + "\n")]
    [InlineData("netmiko[extra]==4.8.0 " + NetmikoHash + "\n")]
    [InlineData("netmiko @ https://example.invalid/netmiko-4.8.0-py3-none-any.whl " + NetmikoHash + "\n")]
    // malformed hash options
    [InlineData("netmiko==4.8.0 --hash sha256:b4875b36604bcc7a72339f3b4d3091ce545ce0b4629f77f7844413b1c380d0e6\n")]
    [InlineData("netmiko==4.8.0 " + NetmikoHash + " " + NetmikoHash + "\n")]
    [InlineData("netmiko==4.8.0 " + NetmikoHash + " trailing\n")]
    // a package twice
    [InlineData("netmiko==4.8.0 " + NetmikoHash + "\nnetmiko==4.8.0 " + OtherHash + "\n")]
    // a comment that ends in a backslash: pip reads the next line as its own requirement line
    [InlineData("# pinned set \\\n--extra-index-url https://example.invalid/simple\nnetmiko==4.8.0 " + NetmikoHash + "\n")]
    [InlineData("netmiko==4.8.0 \\\n# the sdist \\\n    " + NetmikoHash + "\n")]
    public void Requirements_checker_flags_unpinned_or_unhashed_lines(string text)
    {
        Assert.NotEmpty(RequirementsViolations(text, out _));
    }

    [Fact]
    public void Requirements_checker_accepts_hashed_pins_and_comments()
    {
        const string text = "# header\n\nnetmiko==4.8.0 \\\n"
            + "    " + NetmikoHash + " \\\n"
            + "    " + OtherHash + "\n"
            + "    # via scp\n"
            + "scp==0.16.2 " + OtherHash + "  # inline\n"
            + "pynacl==1.6.2 " + OtherHash + "\n";
        Assert.Empty(RequirementsViolations(text, out var count));
        Assert.Equal(3, count);
    }

    // ── wheel coverage (requirements.txt against pylock.toml) ──────────────────────────────────────

    // The runtime image (deploy/Dockerfile, aspnet:10.0 on Ubuntu 24.04): CPython 3.12 on glibc 2.39. Update these with
    // the base image when it moves to another Python or glibc.
    private const int RuntimePythonMinor = 12;
    private const int RuntimeGlibcMinor = 39;
    private static readonly string[] RuntimeArchitectures = ["x86_64", "aarch64"];

    /// <summary>
    /// Packages in a uv-generated PEP 751 lock (<c>pylock.toml</c>), keyed by normalized name: version and the
    /// (file name, sha256) of every sdist and wheel listed. A package listed twice is reported.
    /// </summary>
    internal static Dictionary<string, (string Version, List<(string File, string Sha256)> Files)> ParsePylock(string text, out List<string> problems)
    {
        var packages = new Dictionary<string, (string Version, List<(string File, string Sha256)> Files)>(StringComparer.Ordinal);
        problems = new List<string>();
        string? name = null;
        string? key = null;
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (line.StartsWith("[[packages]]", StringComparison.Ordinal))
            {
                name = key = null;
                continue;
            }
            var field = Regex.Match(line, @"^(?<k>name|version) = ""(?<v>[^""]+)""");
            if (field.Success)
            {
                if (field.Groups["k"].Value == "name") name = field.Groups["v"].Value;
                else if (name is not null)
                {
                    key = NormalizeName(name);
                    if (packages.ContainsKey(key)) problems.Add($"{key}: listed more than once in pylock.toml");
                    packages[key] = (field.Groups["v"].Value, new List<(string, string)>());
                }
                continue;
            }
            var file = Regex.Match(line, @"url = ""[^""]*/(?<f>[^""/]+)"".*?\bsha256 = ""(?<h>[0-9a-f]{64})""");
            if (file.Success && key is not null) packages[key].Files.Add((file.Groups["f"].Value, file.Groups["h"].Value));
        }
        return packages;
    }

    /// <summary>The distribution name and version a wheel (PEP 427) or sdist (PEP 625) file name carries, or null.</summary>
    internal static (string Name, string Version)? ArtifactNameAndVersion(string fileName)
    {
        if (fileName.EndsWith(".whl", StringComparison.Ordinal))
        {
            var parts = fileName[..^4].Split('-');
            return parts.Length is 5 or 6 ? (parts[0], parts[1]) : null;
        }
        foreach (var extension in new[] { ".tar.gz", ".zip" })
        {
            if (!fileName.EndsWith(extension, StringComparison.Ordinal)) continue;
            var stem = fileName[..^extension.Length];
            var dash = stem.LastIndexOf('-');
            return dash > 0 ? (stem[..dash], stem[(dash + 1)..]) : null;
        }
        return null;
    }

    private static bool ManylinuxTagFor(string platform, string arch)
    {
        if (!platform.EndsWith("_" + arch, StringComparison.Ordinal)) return false;
        var pep600 = Regex.Match(platform, @"^manylinux_(?<major>\d+)_(?<minor>\d+)_");
        if (pep600.Success)
            return int.Parse(pep600.Groups["major"].Value) == 2 && int.Parse(pep600.Groups["minor"].Value) <= RuntimeGlibcMinor;
        return platform.StartsWith("manylinux1_", StringComparison.Ordinal)
               || platform.StartsWith("manylinux2010_", StringComparison.Ordinal)
               || platform.StartsWith("manylinux2014_", StringComparison.Ordinal);
    }

    private static bool InterpreterTagsFit(string python, string abi)
    {
        var cp = Regex.Match(python, @"^cp3(?<minor>\d+)$");
        var py = Regex.Match(python, @"^py3(?<minor>\d*)$");
        var cpMinor = cp.Success ? int.Parse(cp.Groups["minor"].Value) : -1;
        return abi switch
        {
            "none" => cpMinor == RuntimePythonMinor
                      || (py.Success && (py.Groups["minor"].Value.Length == 0 || int.Parse(py.Groups["minor"].Value) <= RuntimePythonMinor)),
            "abi3" => cp.Success && cpMinor <= RuntimePythonMinor,
            _ => abi == $"cp3{RuntimePythonMinor}" && cpMinor == RuntimePythonMinor,
        };
    }

    /// <summary>True when pip on the runtime Python (glibc Linux, <paramref name="arch"/>) can install this wheel.</summary>
    internal static bool WheelFitsRuntime(string fileName, string arch)
    {
        if (!fileName.EndsWith(".whl", StringComparison.Ordinal)) return false;
        var parts = fileName[..^4].Split('-');
        if (parts.Length is not (5 or 6)) return false;
        var pythons = parts[^3].Split('.');
        var abis = parts[^2].Split('.');
        var platforms = parts[^1].Split('.');
        return platforms.Any(p => p == "any" || ManylinuxTagFor(p, arch))
               && pythons.Any(p => abis.Any(a => InterpreterTagsFit(p, a)));
    }

    /// <summary>
    /// Checks requirements.txt against pylock.toml (both generated from the same pins): every pin is in the lock at the
    /// same version, every file the lock lists for it is named for that package and version and is hashed, and among
    /// those files is a wheel the runtime Python can install on each runtime architecture. requirements.txt may also
    /// hash files the lock leaves out (wheels for older Pythons); with --only-binary :all: pip only ever picks a hashed
    /// wheel that fits.
    /// </summary>
    internal static List<string> WheelCoverageViolations(string requirements, string pylock)
    {
        var lockPackages = ParsePylock(pylock, out var violations);
        var pinned = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in RequirementLines(requirements))
        {
            var tokens = Tokens(line);
            var pin = PinToken().Match(tokens[0]);
            if (!pin.Success)
            {
                violations.Add($"{tokens[0]}: not an exact pin");
                continue;
            }
            var key = NormalizeName(pin.Groups["name"].Value);
            var version = pin.Groups["version"].Value;
            pinned.Add(key);
            var hashes = tokens.Select(t => HashToken().Match(t)).Where(m => m.Success)
                .Select(m => m.Groups["hex"].Value).ToHashSet(StringComparer.Ordinal);

            if (!lockPackages.TryGetValue(key, out var locked) || locked.Version != version)
            {
                violations.Add($"{key}=={version}: pylock.toml lists {(locked.Files is null ? "nothing" : locked.Version)} for it; regenerate both files");
                continue;
            }
            foreach (var (file, sha) in locked.Files)
            {
                var named = ArtifactNameAndVersion(file);
                if (named is null)
                    violations.Add($"{key}=={version}: {file} in pylock.toml is not a wheel or sdist file name");
                else if (NormalizeName(named.Value.Name) != key
                         || !named.Value.Version.Equals(version, StringComparison.OrdinalIgnoreCase))
                    violations.Add($"{key}=={version}: {file} in pylock.toml is for {named.Value.Name} {named.Value.Version}; regenerate both files");
                if (!hashes.Contains(sha)) violations.Add($"{key}=={version}: {file} is in pylock.toml but its hash is not in requirements.txt");
            }
            foreach (var arch in RuntimeArchitectures)
                if (!locked.Files.Any(f => WheelFitsRuntime(f.File, arch) && hashes.Contains(f.Sha256)))
                    violations.Add($"{key}=={version}: no hashed wheel for CPython 3.{RuntimePythonMinor} on manylinux {arch}");
        }
        foreach (var key in lockPackages.Keys.Where(k => !pinned.Contains(k)))
            violations.Add($"{key}: in pylock.toml but not pinned in requirements.txt; regenerate both files");
        return violations;
    }

    [Theory]
    [InlineData("deploy/python/requirements.txt", "deploy/python/pylock.toml")]
    [InlineData("deploy/python/requirements-ssh-legacy.txt", "deploy/python/pylock.ssh-legacy.toml")]
    public void Python_requirements_hash_every_locked_file_and_cover_both_runtime_architectures(string requirements, string pylock)
    {
        var violations = WheelCoverageViolations(ReadRepoFile(requirements), ReadRepoFile(pylock));
        Assert.True(violations.Count == 0, "wheel coverage:\n" + string.Join("\n", violations));
    }

    private const string H1 = "1111111111111111111111111111111111111111111111111111111111111111";
    private const string H2 = "2222222222222222222222222222222222222222222222222222222222222222";
    private const string H3 = "3333333333333333333333333333333333333333333333333333333333333333";
    private const string H4 = "4444444444444444444444444444444444444444444444444444444444444444";

    // One [[packages]] entry in the shape uv writes: the sdist as an inline table, the wheels as an array of them.
    private static string Lock(string name, string version, params (string File, string Sha)[] files)
    {
        static string Entry((string File, string Sha) f) =>
            $"{{ url = \"https://files.example/p/{f.File}\", hashes = {{ sha256 = \"{f.Sha}\" }} }}";
        var sdists = files.Where(f => !f.File.EndsWith(".whl", StringComparison.Ordinal)).ToList();
        var wheels = files.Where(f => f.File.EndsWith(".whl", StringComparison.Ordinal)).ToList();
        return "[[packages]]\n" + $"name = \"{name}\"\nversion = \"{version}\"\n"
               + string.Concat(sdists.Select(f => $"sdist = {Entry(f)}\n"))
               + (wheels.Count == 0 ? "" : "wheels = [\n" + string.Concat(wheels.Select(f => $"    {Entry(f)},\n")) + "]\n");
    }

    private static string Req(string pin, params string[] hashes) =>
        pin + string.Concat(hashes.Select(h => $" \\\n    --hash=sha256:{h}")) + "\n";

    public static TheoryData<string, string> BadCoverage => new()
    {
        // a platform package whose aarch64 wheel was dropped from both files
        { Req("bcrypt==5.1.0", H1, H3), Lock("bcrypt", "5.1.0", ("bcrypt-5.1.0-cp39-abi3-manylinux2014_x86_64.whl", H1), ("bcrypt-5.1.0.tar.gz", H3)) },
        // only the sdist hashed: the lock's wheels are missing from requirements.txt
        { Req("bcrypt==5.1.0", H3), Lock("bcrypt", "5.1.0", ("bcrypt-5.1.0-cp39-abi3-manylinux2014_x86_64.whl", H1), ("bcrypt-5.1.0-cp39-abi3-manylinux2014_aarch64.whl", H2), ("bcrypt-5.1.0.tar.gz", H3)) },
        // only the sdist in either file
        { Req("scp==0.16.2", H3), Lock("scp", "0.16.2", ("scp-0.16.2.tar.gz", H3)) },
        // aarch64 wheels exist but none fits the runtime: musl, a newer glibc, a newer CPython's stable ABI, another CPython
        { Req("bcrypt==5.1.0", H1, H2), Lock("bcrypt", "5.1.0", ("bcrypt-5.1.0-cp39-abi3-manylinux2014_x86_64.whl", H1), ("bcrypt-5.1.0-cp39-abi3-musllinux_1_2_aarch64.whl", H2)) },
        { Req("bcrypt==5.1.0", H1, H2), Lock("bcrypt", "5.1.0", ("bcrypt-5.1.0-cp39-abi3-manylinux2014_x86_64.whl", H1), ("bcrypt-5.1.0-cp39-abi3-manylinux_2_40_aarch64.whl", H2)) },
        { Req("bcrypt==5.1.0", H1, H2), Lock("bcrypt", "5.1.0", ("bcrypt-5.1.0-cp39-abi3-manylinux2014_x86_64.whl", H1), ("bcrypt-5.1.0-cp315-abi3.abi3t-manylinux_2_28_aarch64.whl", H2)) },
        { Req("cffi==2.1.1", H1, H2), Lock("cffi", "2.1.1", ("cffi-2.1.1-cp312-cp312-manylinux2014_x86_64.whl", H1), ("cffi-2.1.1-cp313-cp313-manylinux2014_aarch64.whl", H2)) },
        // the lock is stale (Dependabot bumped requirements.txt only)
        { Req("scp==0.16.3", H1), Lock("scp", "0.16.2", ("scp-0.16.2-py3-none-any.whl", H1)) },
        // both version fields bumped, but the lock still lists the old version's files
        { Req("scp==0.16.3", H1, H2), Lock("scp", "0.16.3", ("scp-0.16.2-py3-none-any.whl", H1), ("scp-0.16.2.tar.gz", H2)) },
        // a file of another package listed under this one
        { Req("scp==0.16.2", H1), Lock("scp", "0.16.2", ("paramiko-0.16.2-py3-none-any.whl", H1)) },
        // a file that is neither a wheel nor an sdist
        { Req("scp==0.16.2", H1, H2), Lock("scp", "0.16.2", ("scp-0.16.2-py3-none-any.whl", H1), ("scp-0.16.2.exe", H2)) },
        // a package missing from the lock, a locked package missing from requirements.txt, a package locked twice
        { Req("scp==0.16.2", H1), "" },
        { Req("scp==0.16.2", H1), Lock("scp", "0.16.2", ("scp-0.16.2-py3-none-any.whl", H1)) + Lock("rich", "15.0.0", ("rich-15.0.0-py3-none-any.whl", H2)) },
        { Req("scp==0.16.2", H1), Lock("scp", "0.16.1", ("scp-0.16.1-py3-none-any.whl", H2)) + Lock("scp", "0.16.2", ("scp-0.16.2-py3-none-any.whl", H1)) },
        // a wildcard pin
        { Req("scp==0.16.*", H1), Lock("scp", "0.16.2", ("scp-0.16.2-py3-none-any.whl", H1)) },
    };

    [Theory]
    [MemberData(nameof(BadCoverage))]
    public void Wheel_coverage_checker_flags_missing_platform_wheels_and_stale_locks(string requirements, string pylock)
    {
        Assert.NotEmpty(WheelCoverageViolations(requirements, pylock));
    }

    [Fact]
    public void Wheel_coverage_checker_accepts_both_architectures_and_extra_hashes()
    {
        var requirements = Req("bcrypt==5.1.0", H1, H2, H3, H4) + Req("Pyserial==3.5", H1, H2) + Req("PyYAML==6.0.3", H3);
        var pylock = Lock("bcrypt", "5.1.0",
                         ("bcrypt-5.1.0-cp39-abi3-manylinux2014_x86_64.manylinux_2_17_x86_64.whl", H1),
                         ("bcrypt-5.1.0-cp39-abi3-manylinux_2_34_aarch64.whl", H2),
                         ("bcrypt-5.1.0.tar.gz", H3))
                     + Lock("pyserial", "3.5", ("pyserial-3.5-py2.py3-none-any.whl", H1), ("pyserial-3.5.tar.gz", H2))
                     + Lock("pyyaml", "6.0.3", ("pyyaml-6.0.3-py3-none-any.whl", H3));
        // H4 stands for a wheel for an older CPython that the lock (requires-python >= 3.12) leaves out.
        Assert.Empty(WheelCoverageViolations(requirements, pylock));
    }

    [Theory]
    [InlineData("cffi-2.1.1-cp312-cp312-manylinux2014_aarch64.manylinux_2_17_aarch64.whl", "aarch64", true)]
    [InlineData("cryptography-51.0.1-cp311-abi3-manylinux_2_34_x86_64.whl", "x86_64", true)]
    [InlineData("netmiko-4.8.0-py3-none-any.whl", "aarch64", true)]
    [InlineData("pyserial-3.5-py2.py3-none-any.whl", "x86_64", true)]
    [InlineData("pyyaml-6.0.5-cp312-cp312-manylinux2014_x86_64.manylinux_2_17_x86_64.manylinux_2_28_x86_64.whl", "aarch64", false)]
    [InlineData("cffi-2.1.1-cp312-cp312-musllinux_1_2_x86_64.whl", "x86_64", false)]
    [InlineData("cffi-2.1.1-cp313-cp313-manylinux2014_x86_64.whl", "x86_64", false)]
    [InlineData("cffi-2.1.1-cp312-cp312t-manylinux2014_x86_64.whl", "x86_64", false)]
    [InlineData("bcrypt-5.1.0-cp315-abi3.abi3t-manylinux_2_28_x86_64.whl", "x86_64", false)]
    [InlineData("bcrypt-5.1.0-cp39-abi3-manylinux_2_40_x86_64.whl", "x86_64", false)]
    [InlineData("bcrypt-5.1.0-cp39-abi3-win_amd64.whl", "x86_64", false)]
    [InlineData("bcrypt-5.1.0.tar.gz", "x86_64", false)]
    public void Wheel_tags_are_matched_against_the_runtime(string file, string arch, bool fits)
    {
        Assert.Equal(fits, WheelFitsRuntime(file, arch));
    }

    [Theory]
    [InlineData("netmiko-4.8.0-py3-none-any.whl", "netmiko", "4.8.0")]
    [InlineData("ntc_templates-8.1.0-py3-none-any.whl", "ntc_templates", "8.1.0")]
    [InlineData("bcrypt-5.1.0-1-cp39-abi3-manylinux2014_x86_64.whl", "bcrypt", "5.1.0")]
    [InlineData("ntc_templates-8.1.0.tar.gz", "ntc_templates", "8.1.0")]
    [InlineData("pyserial-3.5.zip", "pyserial", "3.5")]
    public void Artifact_names_carry_their_distribution_and_version(string file, string name, string version)
    {
        Assert.Equal((name, version), ArtifactNameAndVersion(file));
    }

    // ── pip installs in Dockerfiles ────────────────────────────────────────────────────────────────

    [GeneratedRegex(@"^pip(3(\.\d+)?)?$")]
    private static partial Regex PipProgram();

    [GeneratedRegex(@"^python(3(\.\d+)?)?$")]
    private static partial Regex PythonProgram();

    // pip 24's general options (accepted before and after the subcommand) and install options, every spelling optparse
    // accepts, with aliases mapped to one name. pip also accepts any unambiguous prefix of a long option.
    private static readonly string[] PipGeneralOptions =
    [
        "--help", "--debug", "--isolated", "--require-virtualenv", "--require-venv", "--python", "--verbose", "--version",
        "--quiet", "--log", "--log-file", "--local-log", "--no-input", "--keyring-provider", "--proxy", "--retries",
        "--timeout", "--default-timeout", "--exists-action", "--trusted-host", "--cert", "--client-cert", "--cache-dir",
        "--no-cache-dir", "--disable-pip-version-check", "--no-color", "--no-python-version-warning", "--use-feature",
        "--use-deprecated",
    ];

    private static readonly string[] PipInstallOptions =
    [
        .. PipGeneralOptions,
        "--requirement", "--constraint", "--no-deps", "--no-dependencies", "--pre", "--editable", "--dry-run", "--target",
        "--platform", "--python-version", "--implementation", "--abi", "--user", "--no-user", "--root", "--prefix", "--src",
        "--source", "--source-dir", "--source-directory", "--upgrade", "--upgrade-strategy", "--force-reinstall",
        "--ignore-installed", "--ignore-requires-python", "--no-build-isolation", "--use-pep517", "--no-use-pep517",
        "--check-build-dependencies", "--break-system-packages", "--config-settings", "--global-option", "--compile",
        "--no-compile", "--no-warn-script-location", "--no-warn-conflicts", "--no-binary", "--only-binary",
        "--prefer-binary", "--require-hashes", "--progress-bar", "--root-user-action", "--report", "--no-clean",
        "--index-url", "--pypi-url", "--extra-index-url", "--no-index", "--find-links",
    ];

    private static readonly Dictionary<string, string> PipAliases = new(StringComparer.Ordinal)
    {
        ["--require-venv"] = "--require-virtualenv", ["--log-file"] = "--log", ["--local-log"] = "--log",
        ["--default-timeout"] = "--timeout", ["--no-dependencies"] = "--no-deps", ["--source"] = "--src",
        ["--source-dir"] = "--src", ["--source-directory"] = "--src", ["--pypi-url"] = "--index-url",
    };

    private static readonly HashSet<string> PipOptionsWithValue = new(StringComparer.Ordinal)
    {
        "--python", "--log", "--keyring-provider", "--proxy", "--retries", "--timeout", "--exists-action",
        "--trusted-host", "--cert", "--client-cert", "--cache-dir", "--use-feature", "--use-deprecated",
        "--requirement", "--constraint", "--editable", "--target", "--platform", "--python-version", "--implementation",
        "--abi", "--root", "--prefix", "--src", "--upgrade-strategy", "--config-settings", "--global-option",
        "--no-binary", "--only-binary", "--progress-bar", "--root-user-action", "--report", "--index-url",
        "--extra-index-url", "--find-links",
    };

    private static readonly Dictionary<char, string> PipShortOptions = new()
    {
        ['h'] = "--help", ['v'] = "--verbose", ['V'] = "--version", ['q'] = "--quiet", ['r'] = "--requirement",
        ['c'] = "--constraint", ['e'] = "--editable", ['t'] = "--target", ['U'] = "--upgrade", ['I'] = "--ignore-installed",
        ['C'] = "--config-settings", ['i'] = "--index-url", ['f'] = "--find-links",
    };

    private static readonly HashSet<char> PipGeneralShortFlags = ['h', 'v', 'V', 'q'];

    // Options refused outright: they install from somewhere other than the hashed requirements file, trust another
    // host, or allow or configure building from source.
    private static readonly HashSet<string> PipRefusedOptions = new(StringComparer.Ordinal)
    {
        "--editable", "--index-url", "--extra-index-url", "--find-links", "--trusted-host", "--no-binary",
        "--prefer-binary", "--use-pep517", "--no-build-isolation", "--config-settings", "--global-option",
    };

    // The option a long option spelling selects, as optparse resolves it: an exact spelling, else the only spelling it
    // is a prefix of.
    private static string? ResolvePipOption(string spelled, IReadOnlyCollection<string> spellings, out string problem)
    {
        problem = "";
        string Canonical(string s) => PipAliases.TryGetValue(s, out var name) ? name : s;
        if (spellings.Contains(spelled)) return Canonical(spelled);
        var matches = spellings.Where(s => s.StartsWith(spelled, StringComparison.Ordinal)).ToList();
        if (matches.Count == 1) return Canonical(matches[0]);
        problem = matches.Count == 0 ? $"unrecognized pip option {spelled}" : $"ambiguous pip option {spelled} ({string.Join(", ", matches)})";
        return null;
    }

    /// <summary>A pip command: its subcommand, pip's options before it followed by every word after it, and what is wrong.</summary>
    internal sealed record PipCommand(string Subcommand, List<string> Args, List<string> Problems);

    // The module `python -m module` runs and the index of the word after it, or the code of `python -c code`.
    private static (string? Module, int Next, string? Code) PythonModule(List<string> words)
    {
        for (var j = 1; j < words.Count; j++)
        {
            var word = words[j];
            if (word == "--check-hash-based-pycs")
            {
                j++;
                continue;
            }
            if (word.StartsWith("--", StringComparison.Ordinal)) continue;
            if (!word.StartsWith('-') || word.Length == 1) return (null, j, null); // a script, or - for stdin
            for (var k = 1; k < word.Length; k++)
            {
                var c = word[k];
                if (c is 'm' or 'c')
                {
                    var value = k + 1 < word.Length ? word[(k + 1)..] : j + 1 < words.Count ? words[++j] : "";
                    return c == 'm' ? (value, j + 1, null) : (null, j + 1, value);
                }
                if (c is 'X' or 'W')
                {
                    if (k + 1 == word.Length) j++;
                    break;
                }
            }
        }
        return (null, words.Count, null);
    }

    /// <summary>
    /// The pip command a simple command runs (pip, pip3, pip3.12, python3 -m pip with any python options, uv pip, by any
    /// path), or null. pip's general options before the subcommand are kept, since they apply to it too; an unknown one
    /// is a problem, as is a uv option before pip and pip code run through python -c.
    /// </summary>
    internal static PipCommand? ParsePip(List<string> words)
    {
        if (words.Count == 0) return null;
        var program = Path.GetFileName(words[0]);
        var problems = new List<string>();
        int at;
        if (PipProgram().IsMatch(program)) at = 1;
        else if (PythonProgram().IsMatch(program))
        {
            var (module, next, code) = PythonModule(words);
            if (code is not null)
                return code.Contains("pip", StringComparison.Ordinal)
                    ? new PipCommand("", [], [$"runs pip through {program} -c, which this check cannot read: {code}"])
                    : null;
            if (module != "pip") return null;
            at = next;
        }
        else if (program == "uv")
        {
            var p = words.IndexOf("pip");
            if (p < 0 || words.Skip(1).Take(p - 1).Any(w => !w.StartsWith('-'))) return null;
            problems.AddRange(words.Skip(1).Take(p - 1).Select(w => $"uv option {w} before pip is not checked"));
            at = p + 1;
        }
        else return null;

        var options = new List<string>();
        while (at < words.Count && words[at].StartsWith('-') && words[at].Length > 1)
        {
            var word = words[at++];
            options.Add(word);
            if (word.StartsWith("--", StringComparison.Ordinal))
            {
                var eq = word.IndexOf('=');
                var name = ResolvePipOption(eq < 0 ? word : word[..eq], PipGeneralOptions, out var problem);
                if (name is null) problems.Add($"{problem} before the pip command");
                else if (PipOptionsWithValue.Contains(name) && eq < 0 && at < words.Count) options.Add(words[at++]);
            }
            else if (word.Skip(1).Any(c => !PipGeneralShortFlags.Contains(c)))
            {
                problems.Add($"unrecognized pip option {word} before the pip command");
            }
        }
        var subcommand = at < words.Count ? words[at] : "";
        return new PipCommand(subcommand, options.Concat(words.Skip(at + 1)).ToList(), problems);
    }

    internal static List<string> PipInstallViolations(List<string> args) => PipInstallViolations(args, out _);

    /// <summary>
    /// What is wrong with one pip install's arguments, read as pip 24's option parser reads them (attached short
    /// values such as -i&lt;url&gt;, grouped short flags, --opt=value, unambiguous long prefixes). It must verify hashes
    /// (--require-hashes), take wheels only (the effective, i.e. last, --only-binary is :all:), skip dependency
    /// resolution (--no-deps), ignore what is already installed (--ignore-installed, else an installed copy satisfies a
    /// pin without any hash check) and install only from requirement files (-r); nothing may be named on the command
    /// line, come from another index or source, or use an option pip does not have.
    /// </summary>
    internal static List<string> PipInstallViolations(List<string> args, out List<string> requirementFiles)
    {
        var violations = new List<string>();
        bool requireHashes = false, noDeps = false, ignoreInstalled = false;
        string? onlyBinary = null;
        var files = new List<string>();

        void Apply(string name, string? value)
        {
            if (PipRefusedOptions.Contains(name)) violations.Add($"refused option {name}");
            else if (name == "--require-hashes") requireHashes = true;
            else if (name == "--no-deps") noDeps = true;
            else if (name == "--ignore-installed") ignoreInstalled = true;
            else if (name == "--only-binary") onlyBinary = value;
            else if (name == "--requirement" && value is not null) files.Add(value);
        }

        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg == "--")
            {
                violations.AddRange(args.Skip(i + 1).Select(a => $"installs {a} from the command line, outside the hashed requirements"));
                break;
            }
            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                var eq = arg.IndexOf('=');
                var spelled = eq < 0 ? arg : arg[..eq];
                var name = ResolvePipOption(spelled, PipInstallOptions, out var problem);
                if (name is null)
                {
                    violations.Add(problem);
                    continue;
                }
                string? value = null;
                if (PipOptionsWithValue.Contains(name)) value = eq >= 0 ? arg[(eq + 1)..] : i + 1 < args.Count ? args[++i] : null;
                else if (eq >= 0) violations.Add($"{spelled} takes no value: {arg}");
                Apply(name, value);
            }
            else if (arg.StartsWith('-') && arg.Length > 1)
            {
                for (var k = 1; k < arg.Length; k++)
                {
                    if (!PipShortOptions.TryGetValue(arg[k], out var name))
                    {
                        violations.Add($"unrecognized pip option -{arg[k]} in {arg}");
                        break;
                    }
                    if (!PipOptionsWithValue.Contains(name))
                    {
                        Apply(name, null);
                        continue;
                    }
                    Apply(name, k + 1 < arg.Length ? arg[(k + 1)..] : i + 1 < args.Count ? args[++i] : null);
                    break;
                }
            }
            else violations.Add($"installs {arg} from the command line, outside the hashed requirements");
        }
        if (!requireHashes) violations.Add("no --require-hashes");
        if (onlyBinary != ":all:") violations.Add($"effective --only-binary is {onlyBinary ?? "unset"}, not :all:");
        if (!noDeps) violations.Add("no --no-deps");
        if (!ignoreInstalled) violations.Add("no --ignore-installed");
        if (files.Count == 0) violations.Add("no -r requirements file");
        requirementFiles = files;
        return violations;
    }

    // The checked requirements files, and the directory holding them. An install may read one of them only.
    private static readonly string[] RequirementsSources =
        ["deploy/python/requirements.txt", "deploy/python/requirements-ssh-legacy.txt"];
    private const string RequirementsSource = "deploy/python/requirements.txt or deploy/python/requirements-ssh-legacy.txt";
    private const string RequirementsDirectory = "deploy/python";

    // An absolute container path: relative paths taken from the working directory, . and .. resolved, no trailing slash.
    private static string ContainerPath(string workdir, string path)
    {
        var full = path.StartsWith('/') ? path : workdir.TrimEnd('/') + "/" + path;
        var parts = new List<string>();
        foreach (var part in full.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == "..")
            {
                if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
            }
            else if (part != ".") parts.Add(part);
        }
        return "/" + string.Join('/', parts);
    }

    // A COPY or ADD in the current stage: its destination, whether that names a directory, its sources, whether it reads
    // another stage or image, how many RUN commands came before it, and its text.
    private sealed record CopyStep(string Dest, bool IntoDirectory, List<string> Sources, bool FromElsewhere, int CommandsBefore, string Text)
    {
        public bool Covers(string path) => path == Dest || path.StartsWith(Dest.TrimEnd('/') + "/", StringComparison.Ordinal);

        // True when this step puts a checked requirements file, unchanged, at path.
        public bool CopiesRequirementsTo(string path) => CheckedFileAt(path) is not null;

        // The checked requirements file this step puts, unchanged, at path, or null.
        public string? CheckedFileAt(string path)
        {
            if (FromElsewhere || Sources.Count != 1) return null;
            var source = Sources[0].StartsWith("./", StringComparison.Ordinal) ? Sources[0][2..] : Sources[0];
            source = source.TrimEnd('/');
            foreach (var checkedFile in RequirementsSources)
            {
                var fileInDest = ContainerPath(Dest, Path.GetFileName(checkedFile));
                if (source == checkedFile ? path == (IntoDirectory ? fileInDest : Dest)
                    : source == RequirementsDirectory && path == fileInDest)
                    return checkedFile;
            }
            return null;
        }
    }

    // True when a failure of commands[i] fails its RUN: from it to the end of the RUN every command is joined by &&, or
    // by ; or a line break after `set -e`. ||, |, & or a line break without set -e let a later command decide the RUN's
    // exit status instead. Commands read from a command substitution do not count.
    private static bool FailureFailsRun(List<ShellCommand> commands, int i)
    {
        var run = commands[i].Run;
        var errexit = commands.Take(i).Any(c => c.Run == run && !c.Substituted && c.Words.Count > 1 && c.Words[0] == "set"
            && (c.Words.Skip(1).Any(w => w.StartsWith('-') && !w.StartsWith("--", StringComparison.Ordinal) && w.Contains('e'))
                || string.Join(' ', c.Words).Contains("-o errexit", StringComparison.Ordinal)));
        var last = i;
        for (var k = i; k < commands.Count && commands[k].Run == run; k++)
            if (!commands[k].Substituted) last = k;
        for (var k = i; k <= last; k++)
        {
            if (commands[k].Substituted) continue;
            var separator = commands[k].Separator;
            var ok = k == last ? separator == "" : separator == "&&" || (errexit && separator is ";" or "\n");
            if (!ok) return false;
        }
        return true;
    }

    /// <summary>
    /// What is wrong with the Python installs in a Dockerfile. Every pip command is found (see <see cref="ParsePip"/>,
    /// <see cref="InstructionCommands"/>). Each install (pip install, uv pip install or sync) must pass
    /// <see cref="PipInstallViolations"/>, read exactly one requirements file, and that file must be, at that point, a
    /// copy of a checked requirements file (<see cref="RequirementsSources"/>) made in the same stage (by the last COPY or ADD that writes that path,
    /// with no RUN command naming the path in between). A failed install must fail the build, and a pip check (pip,
    /// pip3 or python3 -m pip) whose failure fails the build must run after it in the same stage.
    /// </summary>
    internal static List<string> PythonInstallViolations(string dockerfile, out int installCount) =>
        PythonInstallViolations(dockerfile, out installCount, out _);

    /// <summary>One install: the checked requirements file it reads (null when it reads none, or another file) and
    /// the interpreter it installs into (its --python value, null for the pip program's own).</summary>
    internal sealed record PythonInstall(string? Requirements, string? Python);

    // The interpreter a pip command acts on: the value of its last --python option (pip's general option, before or
    // after the subcommand), or null for the interpreter pip itself runs under.
    internal static string? PipPython(List<string> args)
    {
        string? python = null;
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == "--") break;
            if (args[i] == "--python" && i + 1 < args.Count) python = args[++i];
            else if (args[i].StartsWith("--python=", StringComparison.Ordinal)) python = args[i]["--python=".Length..];
        }
        return python;
    }

    // Whether args are options only (a `pip check` takes no positional argument). The value of a space-separated
    // `--python <path>` is the option's, not a positional argument.
    internal static bool OnlyOptions(List<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == "--python" && i + 1 < args.Count) { i++; continue; }
            if (!args[i].StartsWith('-')) return false;
        }
        return true;
    }

    internal static List<string> PythonInstallViolations(string dockerfile, out int installCount, out List<PythonInstall> found)
    {
        var violations = new List<string>();
        var commands = new List<ShellCommand>();
        var stageOfRun = new Dictionary<int, int>();
        var installs = new List<int>();
        var installTargets = new Dictionary<int, string?>();
        var checks = new List<int>();
        var checkTargets = new Dictionary<int, string?>();
        found = new List<PythonInstall>();
        var copies = new List<CopyStep>();
        var workdir = "/";
        int stage = 0, run = 0;
        installCount = 0;

        foreach (var instruction in DockerInstructions(dockerfile))
        {
            var firstLine = FirstLine(instruction);
            var tokens = Tokens(firstLine);
            switch (tokens[0].ToUpperInvariant())
            {
                case "FROM":
                    stage++;
                    copies.Clear();
                    workdir = "/";
                    break;
                case "WORKDIR" when tokens.Length > 1:
                    workdir = ContainerPath(workdir, tokens[1]);
                    break;
                case "COPY" or "ADD":
                {
                    var flags = tokens.Skip(1).TakeWhile(t => t.StartsWith("--", StringComparison.Ordinal)).ToList();
                    var paths = InstructionPaths(firstLine);
                    if (paths.Count < 2) break;
                    copies.Add(new CopyStep(
                        ContainerPath(workdir, paths[^1]), paths[^1].EndsWith('/') || paths.Count > 2, paths.SkipLast(1).ToList(),
                        flags.Any(f => f.StartsWith("--from=", StringComparison.OrdinalIgnoreCase)), commands.Count, firstLine));
                    break;
                }
                case "RUN":
                    stageOfRun[++run] = stage;
                    foreach (var command in InstructionCommands(instruction, run))
                    {
                        var index = commands.Count;
                        commands.Add(command);
                        if (ParsePip(command.Words) is not { } pip) continue;
                        violations.AddRange(pip.Problems.Select(p => $"{command}: {p}"));
                        if (pip.Subcommand is "install" or "sync")
                        {
                            installCount++;
                            installs.Add(index);
                            installTargets[index] = PipPython(pip.Args);
                            string? checkedFile = null;
                            violations.AddRange(PipInstallViolations(pip.Args, out var files).Select(v => $"{command}: {v}"));
                            if (files.Count > 1)
                                violations.Add($"{command}: reads {files.Count} requirement files; it may read only the copy of {RequirementsSource}");
                            foreach (var file in files.Select(f => ContainerPath(workdir, f)))
                            {
                                var copy = copies.LastOrDefault(c => c.Covers(file));
                                if (copy is null || !copy.CopiesRequirementsTo(file))
                                {
                                    violations.Add($"{command}: {file} is not the copy of {RequirementsSource} (last written by {copy?.Text ?? "nothing in this stage"})");
                                    continue;
                                }
                                checkedFile = copy.CheckedFileAt(file);
                                foreach (var earlier in commands.Skip(copy.CommandsBefore).Take(index - copy.CommandsBefore))
                                    if (earlier.Assignments.Concat(earlier.Words).Any(w => w.Contains(file, StringComparison.Ordinal)))
                                        violations.Add($"{command}: {file} may be changed by `{earlier}` before the install");
                            }
                            found.Add(new PythonInstall(files.Count == 1 ? checkedFile : null, installTargets[index]));
                        }
                        else if (pip.Subcommand == "check" && OnlyOptions(pip.Args))
                        {
                            checks.Add(index);
                            checkTargets[index] = PipPython(pip.Args);
                        }
                    }
                    break;
            }
        }

        foreach (var i in installs)
        {
            if (!FailureFailsRun(commands, i))
                violations.Add($"{commands[i]}: a failed install would not fail the build (a later command decides the RUN's exit status)");
            var installStage = stageOfRun[commands[i].Run];
            // The check must look at the interpreter the install wrote to: a check of another one proves nothing.
            if (!checks.Any(c => c > i && stageOfRun[commands[c].Run] == installStage && FailureFailsRun(commands, c)
                                 && checkTargets[c] == installTargets[i]))
                violations.Add($"{commands[i]}: no pip check of the same interpreter ({installTargets[i] ?? "pip's own"}) runs after it in the same stage with its failure failing the build");
        }
        return violations;
    }

    // PIP_* and UV_* variables that only change output, caching, timeouts or where uv keeps its own files. Any other
    // one (an index, find-links, a config file, no-binary, only-binary, require-hashes, trusted hosts...) can change
    // what an install fetches, builds or verifies, so it is refused wherever a Dockerfile sets it.
    private static readonly HashSet<string> HarmlessInstallVariables = new(StringComparer.Ordinal)
    {
        "PIP_NO_CACHE_DIR", "PIP_DISABLE_PIP_VERSION_CHECK", "PIP_ROOT_USER_ACTION", "PIP_NO_INPUT", "PIP_PROGRESS_BAR",
        "PIP_NO_COLOR", "PIP_QUIET", "PIP_VERBOSE", "PIP_TIMEOUT", "PIP_DEFAULT_TIMEOUT", "PIP_RETRIES",
        "UV_CACHE_DIR", "UV_NO_CACHE", "UV_NO_PROGRESS", "UV_PYTHON_INSTALL_DIR", "UV_HTTP_TIMEOUT",
        "UV_CONCURRENT_DOWNLOADS", "UV_NO_CONFIG",
    };

    /// <summary>
    /// What in a Dockerfile could change how pip or uv installs without showing on the install's command line: a
    /// PIP_* or UV_* variable outside <see cref="HarmlessInstallVariables"/> set by ENV, ARG, SHELL, a command's leading
    /// assignments, env, export or declare; a pip or uv config file (pip.conf, pip.ini, uv.toml) written or copied; or
    /// <c>pip config set|edit|unset</c>.
    /// </summary>
    internal static List<string> PipEnvironmentViolations(string dockerfile)
    {
        var violations = new List<string>();
        void Check(string where, string name)
        {
            if ((name.StartsWith("PIP_", StringComparison.Ordinal) || name.StartsWith("UV_", StringComparison.Ordinal))
                && !HarmlessInstallVariables.Contains(name))
                violations.Add($"{where} sets {name}, which can change what pip or uv installs");
        }

        foreach (var instruction in DockerInstructions(dockerfile))
        {
            var tokens = Tokens(FirstLine(instruction));
            var keyword = tokens[0].ToUpperInvariant();
            if (keyword == "ENV" && tokens.Length > 1 && !tokens[1].Contains('=')) Check("ENV", tokens[1]); // ENV NAME value
            else if (keyword is "ENV" or "ARG") foreach (var token in tokens.Skip(1)) Check(keyword, token.Split('=', 2)[0]);
            else if (keyword == "SHELL") foreach (Match m in Regex.Matches(instruction, @"\b((?:PIP|UV)_[A-Za-z0-9_]*)=")) Check("SHELL", m.Groups[1].Value);
            if (Regex.IsMatch(instruction, @"\b(pip\.conf|pip\.ini|uv\.toml)\b"))
                violations.Add($"writes a pip or uv config file: {FirstLine(instruction)}");
        }
        foreach (var command in RunCommands(dockerfile))
        {
            foreach (var assignment in command.Assignments) Check($"RUN {command}", assignment.Split('=', 2)[0]);
            var program = command.Words.Count > 0 ? Path.GetFileName(command.Words[0]) : "";
            if (program is "export" or "declare" or "typeset" or "readonly" or "local")
                foreach (var word in command.Words.Skip(1).Where(w => !w.StartsWith('-'))) Check($"RUN {command}", word.Split('=', 2)[0]);
            if (ParsePip(command.Words) is { Subcommand: "config" } pip && pip.Args.Any(a => a is "set" or "edit" or "unset"))
                violations.Add($"RUN {command}: changes pip's configuration");
        }
        return violations;
    }

    [Fact]
    public void Python_installs_are_hashed_wheel_only_from_the_checked_requirements_and_checked_after()
    {
        var dockerfiles = FindRepoFiles(IsDockerfileName);
        Assert.Contains("deploy/Dockerfile", dockerfiles);
        var violations = new List<string>();
        List<PythonInstall> backendInstalls = [];
        foreach (var file in dockerfiles)
        {
            var text = ReadRepoFile(file);
            violations.AddRange(PythonInstallViolations(text, out _, out var found).Concat(PipEnvironmentViolations(text)).Select(v => $"{file}: {v}"));
            if (file == "deploy/Dockerfile") backendInstalls = found;
        }
        Assert.True(violations.Count == 0, string.Join("\n", violations));
        // Exactly the two installs, each from its own checked file into its own interpreter (and, from the
        // checker, each followed by a pip check of that interpreter): the system set into the image's Python, and
        // the ssh-legacy set into the pre-built environment. Neither file may stand in for the other, and neither
        // install may be missing.
        Assert.Equal(
            [
                new PythonInstall("deploy/python/requirements.txt", null),
                new PythonInstall("deploy/python/requirements-ssh-legacy.txt", "/opt/nashira/python-envs/ssh-legacy/bin/python"),
            ],
            backendInstalls);
    }

    private const string GoodPip =
        "pip3 install --no-cache-dir --break-system-packages --ignore-installed --require-hashes --only-binary :all: --no-deps -r /r.txt";

    private const string CopyRequirements = "FROM x\nCOPY deploy/python/requirements.txt /r.txt\n";
    private const string GoodRun = "RUN " + GoodPip + " && pip3 check\n";

    private static List<string> AllPythonViolations(string dockerfile, out int installs) =>
        PythonInstallViolations(dockerfile, out installs).Concat(PipEnvironmentViolations(dockerfile)).ToList();

    // A second install, in another form, next to the good one: each must be found and flagged.
    [Theory]
    [InlineData("RUN pip3 install requests")]
    [InlineData("RUN pip install requests")]
    [InlineData("RUN pip3.12 install requests")]
    [InlineData("RUN /usr/bin/pip3 install requests")]
    [InlineData("RUN python3 -m pip install requests")]
    [InlineData("RUN python3 -I -m pip install requests")]
    [InlineData("RUN python3 -Im pip install requests")]
    [InlineData("RUN python3 -X utf8 -mpip install requests")]
    [InlineData("RUN /usr/local/bin/python3.12 -m pip install requests")]
    [InlineData("RUN [\"pip3\", \"install\", \"requests\"]")]
    [InlineData("RUN [\"/bin/sh\", \"-c\", \"pip3 install requests\"]")]
    [InlineData("RUN --network=default [\"python3\", \"-m\", \"pip\", \"install\", \"requests\"]")]
    [InlineData("RUN <<EOF\npip3 install requests\nEOF")]
    [InlineData("RUN <<-EOT\n\tset -e\n\tpip3 install requests\n\tEOT")]
    [InlineData("RUN bash <<'EOF'\npython3 -m pip install requests\nEOF")]
    [InlineData("RUN env pip3 install requests")]
    [InlineData("RUN env -i PATH=/usr/bin pip3 install requests")]
    [InlineData("RUN env -S 'pip3 install requests'")]
    [InlineData("RUN sudo -H -u root pip3 install requests")]
    [InlineData("RUN nohup nice -n 5 pip3 install requests")]
    [InlineData("RUN timeout 60 pip3 install requests")]
    [InlineData("RUN echo requests | xargs -n 1 pip3 install")]
    [InlineData("RUN sh -ec 'pip3 install requests'")]
    [InlineData("RUN bash -o pipefail -c \"cd /tmp && pip3 install requests\"")]
    [InlineData("RUN eval \"pip3 install requests\"")]
    [InlineData("RUN echo \"$(pip3 install requests)\"")]
    [InlineData("RUN echo `pip3 install requests`")]
    [InlineData("RUN pip3 --timeout 30 install requests")]
    [InlineData("RUN pip3 --log /tmp/pip.log install requests")]
    [InlineData("RUN uv pip install requests")]
    [InlineData("RUN uv pip sync /r.txt")]
    [InlineData("RUN uvx pip install requests")]
    [InlineData("RUN uv run --no-project pip install requests")]
    public void Pip_installs_are_found_in_every_form(string run)
    {
        var violations = AllPythonViolations(CopyRequirements + GoodRun + run, out var installs);
        Assert.Equal(2, installs);
        Assert.NotEmpty(violations);
    }

    [Theory]
    // flags on the install itself
    [InlineData(GoodRun + "RUN " + GoodPip + " --only-binary :none: && pip3 check")]
    [InlineData(GoodRun + "RUN " + GoodPip + " --no-binary netmiko && pip3 check")]
    [InlineData(GoodRun + "RUN " + GoodPip + " --no-binary=netmiko && pip3 check")]
    [InlineData(GoodRun + "RUN " + GoodPip + " --no-binar=:all: && pip3 check")]
    [InlineData(GoodRun + "RUN " + GoodPip + " --prefer-binary && pip3 check")]
    [InlineData(GoodRun + "RUN " + GoodPip + " --extra-index-url https://example.invalid/simple && pip3 check")]
    [InlineData(GoodRun + "RUN " + GoodPip + " --extra-index=https://example.invalid/simple && pip3 check")]
    [InlineData(GoodRun + "RUN " + GoodPip + " -i https://example.invalid/simple && pip3 check")]
    [InlineData(GoodRun + "RUN " + GoodPip + " -ihttps://example.invalid/simple && pip3 check")]
    [InlineData(GoodRun + "RUN " + GoodPip + " -fhttps://example.invalid/wheels && pip3 check")]
    [InlineData(GoodRun + "RUN " + GoodPip + " -Uehttps://example.invalid/src && pip3 check")]
    [InlineData(GoodRun + "RUN " + GoodPip + " --trusted-host example.invalid && pip3 check")]
    [InlineData(GoodRun + "RUN " + GoodPip + " --config-settings x=y && pip3 check")]
    [InlineData(GoodRun + "RUN " + GoodPip + " --frobnicate && pip3 check")]
    [InlineData(GoodRun + "RUN " + GoodPip + " -Z && pip3 check")]
    [InlineData(GoodRun + "RUN " + GoodPip + " netmiko==4.8.0 && pip3 check")]
    [InlineData(GoodRun + "RUN " + GoodPip + " -- netmiko && pip3 check")]
    [InlineData("RUN pip3 install --ignore-installed --require-hashes --only-binary :all: -r /r.txt && pip3 check")]
    [InlineData("RUN pip3 install --ignore-installed --only-binary=:all: --no-deps -r /r.txt && pip3 check")]
    [InlineData("RUN pip3 install --ignore-installed --require-hashes --no-deps -r /r.txt && pip3 check")]
    [InlineData("RUN pip3 install --require-hashes --only-binary :all: --no-deps -r /r.txt && pip3 check")]
    [InlineData("RUN pip3 install --ignore-installed --require-hashes --only-binary :all: --no-deps netmiko && pip3 check")]
    // pip's own options before the subcommand
    [InlineData("RUN pip3 --trusted-host example.invalid install --ignore-installed --require-hashes --only-binary :all: --no-deps -r /r.txt && pip3 check")]
    [InlineData("RUN pip3 --unknown-global install --ignore-installed --require-hashes --only-binary :all: --no-deps -r /r.txt && pip3 check")]
    [InlineData("RUN uv --no-config pip install --ignore-installed --require-hashes --only-binary :all: --no-deps -r /r.txt && pip3 check")]
    [InlineData("RUN python3 -c \"import pip; pip.main(['install', 'requests'])\"\n" + GoodRun)]
    // the requirements file it reads
    [InlineData("RUN " + GoodPip + " -r /other.txt && pip3 check")]
    [InlineData("RUN pip3 install --ignore-installed --require-hashes --only-binary :all: --no-deps -r /other.txt && pip3 check")]
    [InlineData("COPY deploy/python/other.txt /r.txt\n" + GoodRun)]
    // the check looks at another interpreter than the install wrote to
    [InlineData("COPY deploy/python/requirements-ssh-legacy.txt /o/requirements-ssh-legacy.txt\n"
        + "RUN pip3 --python /v/bin/python install --ignore-installed --require-hashes --only-binary :all: --no-deps "
        + "-r /o/requirements-ssh-legacy.txt && pip3 check")]
    [InlineData("COPY deploy/python/requirements-ssh-legacy.txt /o/requirements-ssh-legacy.txt\n"
        + "RUN pip3 --python /v/bin/python install --ignore-installed --require-hashes --only-binary :all: --no-deps "
        + "-r /o/requirements-ssh-legacy.txt && pip3 --python=/w/bin/python check")]
    [InlineData("RUN " + GoodPip + " && pip3 --python=/v/bin/python check")]
    // a file named like the ssh-legacy requirements, copied from somewhere else
    [InlineData("COPY deploy/python/other.txt /o/requirements-ssh-legacy.txt\n"
        + "RUN pip3 --python /v/bin/python install --ignore-installed --require-hashes --only-binary :all: --no-deps "
        + "-r /o/requirements-ssh-legacy.txt && pip3 --python=/v/bin/python check")]
    [InlineData("COPY extra/ /\n" + GoodRun)]
    [InlineData("RUN echo 'netmiko' >> /r.txt\n" + GoodRun)]
    [InlineData("RUN sed -i 1d /r.txt && " + GoodPip + " && pip3 check")]
    [InlineData("FROM y\n" + GoodRun)]
    // a failed install or check that would not fail the build, and a missing or misplaced check
    [InlineData("RUN " + GoodPip)]
    [InlineData("RUN " + GoodPip + " || true\nRUN pip3 check")]
    [InlineData("RUN " + GoodPip + " | tee /tmp/pip.log && pip3 check")]
    [InlineData("RUN " + GoodPip + " ; pip3 check")]
    [InlineData("RUN " + GoodPip + " && pip3 check || true")]
    [InlineData("RUN " + GoodPip + " && pip3 check; true")]
    [InlineData("RUN pip3 check\nRUN " + GoodPip)]
    [InlineData("RUN " + GoodPip + "\nFROM y\nRUN pip3 check")]
    [InlineData("RUN <<EOF\n" + GoodPip + "\npip3 check\nEOF")]
    // variables and config that change the install off its command line
    [InlineData("RUN PIP_NO_BINARY=netmiko " + GoodPip + " && pip3 check")]
    [InlineData("RUN PIP_ONLY_BINARY=:none: " + GoodPip + " && pip3 check")]
    [InlineData("RUN PIP_REQUIRE_HASHES=0 " + GoodPip + " && pip3 check")]
    [InlineData("RUN PIP_INDEX_URL=https://example.invalid/simple " + GoodPip + " && pip3 check")]
    [InlineData("RUN PIP_EXTRA_INDEX_URL=https://example.invalid/simple " + GoodPip + " && pip3 check")]
    [InlineData("RUN PIP_FIND_LINKS=/wheels " + GoodPip + " && pip3 check")]
    [InlineData("RUN UV_INDEX_URL=https://example.invalid/simple " + GoodPip + " && pip3 check")]
    [InlineData("RUN env PIP_CONFIG_FILE=/tmp/pip.conf " + GoodPip + " && pip3 check")]
    [InlineData("RUN export PIP_EXTRA_INDEX_URL=https://example.invalid/simple && " + GoodPip + " && pip3 check")]
    [InlineData("ENV PIP_FIND_LINKS=/wheels\n" + GoodRun)]
    [InlineData("ENV PIP_NO_BINARY netmiko\n" + GoodRun)]
    [InlineData("ARG PIP_INDEX_URL\n" + GoodRun)]
    [InlineData("RUN pip3 config set global.no-binary netmiko\n" + GoodRun)]
    [InlineData("COPY deploy/pip.conf /etc/pip.conf\n" + GoodRun)]
    public void Pip_checker_flags_unrestricted_or_unchecked_installs(string tail)
    {
        Assert.NotEmpty(AllPythonViolations(CopyRequirements + tail, out _));
    }

    [Fact]
    public void Pip_checker_accepts_hashed_wheel_only_installs()
    {
        var dockerfiles = new[]
        {
            CopyRequirements + GoodRun,
            // the real layout: continuation lines, an apt install before it, ENV that only moves uv's files
            "FROM x\nCOPY deploy/python/requirements.txt /usr/local/lib/nashira_python/requirements.txt\n"
            + "RUN apt-get install -y python3-pip \\\n && " + GoodPip.Replace("-r /r.txt", "\\\n  -r /usr/local/lib/nashira_python/requirements.txt")
            + " \\\n && pip3 check\nCOPY deploy/python/ /usr/local/lib/nashira_python/\nENV UV_CACHE_DIR=/c UV_PYTHON_INSTALL_DIR=/p PIP_NO_CACHE_DIR=1",
            // python -m pip, --opt=value spellings, a relative path from WORKDIR, a directory copy, a check in a later RUN
            "FROM x\nWORKDIR /opt/py\nCOPY deploy/python/ ./\n"
            + "RUN python3 -m pip install --ignore-installed --require-hashes --only-binary=:all: --no-deps --requirement=requirements.txt\n"
            + "RUN python3 -m pip check",
            // grouped short flags, an attached -r value, set -e in a here-document, exec form check
            CopyRequirements + "RUN <<EOF\nset -eu\npip3 -q install -qI --require-hashes --only-binary :all: --no-deps -r/r.txt\nEOF\nRUN [\"pip3\", \"check\"]",
            // the pre-built ssh-legacy environment: the second checked file, into a venv made by uv, checked after
            "FROM x\nCOPY deploy/python/requirements-ssh-legacy.txt /o/requirements-ssh-legacy.txt\n"
            + "RUN uv venv /v --python /usr/bin/python3 --no-config --no-python-downloads \\\n"
            + " && pip3 --python /v/bin/python install --no-cache-dir --ignore-installed --require-hashes --only-binary :all: --no-deps \\\n"
            + "      -r /o/requirements-ssh-legacy.txt \\\n && pip3 --python=/v/bin/python check \\\n && cp /o/requirements-ssh-legacy.txt /v/m.txt",
            // the same, checked with a space-separated --python after and before the subcommand
            "FROM x\nCOPY deploy/python/requirements-ssh-legacy.txt /o/requirements-ssh-legacy.txt\n"
            + "RUN pip3 --python /v/bin/python install --ignore-installed --require-hashes --only-binary :all: --no-deps "
            + "-r /o/requirements-ssh-legacy.txt && pip3 check --python /v/bin/python",
            "FROM x\nCOPY deploy/python/requirements-ssh-legacy.txt /o/requirements-ssh-legacy.txt\n"
            + "RUN pip3 --python /v/bin/python install --ignore-installed --require-hashes --only-binary :all: --no-deps "
            + "-r /o/requirements-ssh-legacy.txt && pip3 --python /v/bin/python check",
        };
        foreach (var dockerfile in dockerfiles)
        {
            Assert.Empty(AllPythonViolations(dockerfile, out var installs));
            Assert.Equal(1, installs);
        }
    }

    // What the checker reports for each install: the checked file it read and the interpreter it wrote to.
    [Fact]
    public void Pip_checker_reports_each_installs_file_and_interpreter()
    {
        const string twoInstalls =
            "FROM x\nCOPY deploy/python/requirements.txt /r/requirements.txt\n"
            + "RUN pip3 install --ignore-installed --require-hashes --only-binary :all: --no-deps -r /r/requirements.txt && pip3 check\n"
            + "COPY deploy/python/requirements-ssh-legacy.txt /r/requirements-ssh-legacy.txt\n"
            + "RUN pip3 --python /v/bin/python install --ignore-installed --require-hashes --only-binary :all: --no-deps "
            + "-r /r/requirements-ssh-legacy.txt && pip3 --python=/v/bin/python check\n";
        Assert.Empty(PythonInstallViolations(twoInstalls, out var count, out var found));
        Assert.Equal(2, count);
        Assert.Equal(
            [new PythonInstall("deploy/python/requirements.txt", null), new PythonInstall("deploy/python/requirements-ssh-legacy.txt", "/v/bin/python")],
            found);

        // The same file read by both installs is reported as such, so the repository test can tell it apart.
        var sameFileTwice = twoInstalls.Replace("COPY deploy/python/requirements-ssh-legacy.txt", "COPY deploy/python/requirements.txt");
        PythonInstallViolations(sameFileTwice, out _, out var twice);
        Assert.Equal(
            [new PythonInstall("deploy/python/requirements.txt", null), new PythonInstall("deploy/python/requirements.txt", "/v/bin/python")],
            twice);
    }

    // ── GitHub workflows ───────────────────────────────────────────────────────────────────────────

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_./-]+@[0-9a-f]{40}$")]
    private static partial Regex ShaPinnedAction();

    private static IEnumerable<YamlMappingNode> Jobs(YamlMappingNode? workflow) =>
        Child(workflow, "jobs") is YamlMappingNode jobs ? jobs.Children.Values.OfType<YamlMappingNode>() : [];

    private static IEnumerable<YamlMappingNode> Steps(YamlMappingNode? owner) =>
        Child(owner, "steps") is YamlSequenceNode steps ? steps.Children.OfType<YamlMappingNode>() : [];

    // Workflow files and composite or container action metadata in the repository.
    private static List<string> WorkflowFiles() =>
        FindRepoFiles(n => n.EndsWith(".yml", StringComparison.Ordinal) || n.EndsWith(".yaml", StringComparison.Ordinal))
            .Where(f => f.StartsWith(".github/workflows/", StringComparison.Ordinal)
                        || (f.StartsWith(".github/actions/", StringComparison.Ordinal) && Path.GetFileNameWithoutExtension(f) == "action"))
            .ToList();

    /// <summary>Every <c>uses:</c> (job level and step level) in a workflow, or in a composite action's steps.</summary>
    internal static List<string> UsesReferences(string yaml)
    {
        var root = LoadMapping(yaml);
        var owners = Jobs(root).ToList();
        if (Child(root, "runs") is YamlMappingNode runs) owners.Add(runs);
        var uses = new List<string>();
        foreach (var owner in owners)
        {
            if (Scalar(owner, "uses") is { } jobUses) uses.Add(jobUses);
            uses.AddRange(Steps(owner).Select(s => Scalar(s, "uses")).OfType<string>());
        }
        return uses;
    }

    internal static bool IsPinnedUses(string uses) =>
        uses.StartsWith("./", StringComparison.Ordinal)
        || (uses.StartsWith("docker://", StringComparison.Ordinal) && IsTagAndDigestPinned(uses["docker://".Length..]))
        || ShaPinnedAction().IsMatch(uses);

    [Fact]
    public void Workflow_actions_are_pinned_to_full_commit_shas()
    {
        var files = WorkflowFiles();
        Assert.Contains(".github/workflows/security.yml", files);

        var all = files.SelectMany(f => UsesReferences(ReadRepoFile(f)).Select(u => (File: f, Uses: u))).ToList();
        Assert.NotEmpty(all);
        var unpinned = all.Where(x => !IsPinnedUses(x.Uses)).Select(x => $"{x.File}: {x.Uses}").ToList();
        Assert.True(unpinned.Count == 0, "actions not pinned to a commit SHA:\n" + string.Join("\n", unpinned));
    }

    [Theory]
    [InlineData("actions/checkout@v7")]
    [InlineData("actions/checkout@3d3c42e")]
    [InlineData("actions/checkout@main")]
    [InlineData("actions/checkout@3D3C42E5AAC5BA805825DA76410C181273BA90B1")]
    [InlineData("docker://alpine:3")]
    [InlineData("org/repo/.github/workflows/build.yml@v1")]
    public void Uses_checker_flags_unpinned_references(string uses)
    {
        Assert.False(IsPinnedUses(uses));
    }

    [Fact]
    public void Uses_checker_reads_job_and_step_level_references()
    {
        const string yaml = """
            jobs:
              a:
                uses: org/repo/.github/workflows/build.yml@3d3c42e5aac5ba805825da76410c181273ba90b1
              b:
                steps:
                  - uses: actions/checkout@v7
                  - run: echo hi
                  - uses: ./local-action
            """;
        Assert.Equal(
            new[] { "org/repo/.github/workflows/build.yml@3d3c42e5aac5ba805825da76410c181273ba90b1", "actions/checkout@v7", "./local-action" },
            UsesReferences(yaml));
    }

    /// <summary>
    /// Every container image a workflow or action runs that is not pinned to a tag and digest: a job's
    /// <c>container:</c> (a string or its <c>image:</c>), each <c>services:</c> image, a container action's
    /// <c>runs.image</c> when it is a <c>docker://</c> reference, and the images of <c>docker run|create|pull</c> in
    /// <c>run:</c> steps. An expression cannot be checked, so it is a violation too.
    /// </summary>
    internal static List<string> WorkflowImageViolations(string yaml)
    {
        var violations = new List<string>();
        void CheckImage(string where, string? image)
        {
            if (image is null) return;
            if (image.Contains("${{", StringComparison.Ordinal)) violations.Add($"{where}: image is an expression ({image})");
            else if (!IsTagAndDigestPinned(image)) violations.Add($"{where}: {image}");
        }
        void CheckSteps(string where, YamlMappingNode? owner)
        {
            foreach (var script in Steps(owner).Select(s => Scalar(s, "run")).OfType<string>())
            {
                var images = DockerRunImages(script, out var problems);
                violations.AddRange(problems.Select(p => $"{where} run step: {p}"));
                foreach (var image in images) CheckImage($"{where} run step", image);
            }
        }
        static string? ImageOf(YamlNode? node) => node is YamlScalarNode s ? s.Value : Scalar(node as YamlMappingNode, "image");

        var root = LoadMapping(yaml);
        if (Child(root, "jobs") is YamlMappingNode jobs)
        {
            foreach (var (key, value) in jobs.Children)
            {
                var name = $"job {(key as YamlScalarNode)?.Value}";
                var job = value as YamlMappingNode;
                CheckImage($"{name} container", ImageOf(Child(job, "container")));
                if (Child(job, "services") is YamlMappingNode services)
                    foreach (var (service, definition) in services.Children)
                        CheckImage($"{name} service {(service as YamlScalarNode)?.Value}", ImageOf(definition));
                CheckSteps(name, job);
            }
        }
        if (Child(root, "runs") is YamlMappingNode runs)
        {
            if (Scalar(runs, "image") is { } image && image.StartsWith("docker://", StringComparison.Ordinal))
                CheckImage("runs.image", image["docker://".Length..]);
            CheckSteps("runs", runs);
        }
        return violations;
    }

    [Fact]
    public void Workflow_container_images_are_pinned_to_tag_and_digest()
    {
        var violations = WorkflowFiles()
            .SelectMany(f => WorkflowImageViolations(ReadRepoFile(f)).Select(v => $"{f}: {v}"))
            .ToList();
        Assert.True(violations.Count == 0, "unpinned workflow images:\n" + string.Join("\n", violations));
    }

    [Theory]
    [InlineData("jobs:\n  a:\n    container: node:22\n    steps:\n      - run: true\n")]
    [InlineData("jobs:\n  a:\n    container:\n      image: node:22\n      options: --cpus 1\n")]
    [InlineData("jobs:\n  a:\n    container:\n      image: ${{ matrix.image }}\n")]
    [InlineData("jobs:\n  a:\n    services:\n      db:\n        image: postgres:17-alpine\n")]
    [InlineData("jobs:\n  a:\n    services:\n      db: postgres@sha256:84962f84a57fd2e6333de040999ad81cb6497e10bbf428579955fec06c5db325\n")]
    [InlineData("jobs:\n  a:\n    steps:\n      - run: docker run --rm alpine:3 true\n")]
    [InlineData("jobs:\n  a:\n    steps:\n      - run: |\n          docker --context ci run --rm alpine:3 true\n")]
    [InlineData("jobs:\n  a:\n    steps:\n      - run: docker pull alpine:3\n")]
    [InlineData("runs:\n  using: docker\n  image: docker://alpine:3\n")]
    public void Workflow_image_checker_flags_unpinned_images(string yaml)
    {
        Assert.NotEmpty(WorkflowImageViolations(yaml));
    }

    [Fact]
    public void Workflow_image_checker_accepts_pinned_images()
    {
        const string pinned = "postgres:17-alpine@sha256:84962f84a57fd2e6333de040999ad81cb6497e10bbf428579955fec06c5db325";
        var yaml = "jobs:\n  a:\n    container: " + pinned + "\n    services:\n      db:\n        image: " + pinned
                   + "\n      cache: " + pinned + "\n    steps:\n      - run: docker pull " + pinned + "\n      - run: echo docker\n";
        Assert.Empty(WorkflowImageViolations(yaml));
        Assert.Empty(WorkflowImageViolations("runs:\n  using: docker\n  image: Dockerfile\n"));
    }

    // ── CI Trivy ───────────────────────────────────────────────────────────────────────────────────

    // A step or job setting that would let a failed scan pass: anything but an explicit false.
    private static bool MayContinueOnError(YamlMappingNode? node) =>
        Child(node, "continue-on-error") is { } value && (value as YamlScalarNode)?.Value != "false";

    // The trivy-action inputs the scan may set. Any other input (ignore-unfixed, trivyignores, skip-dirs, skip-files,
    // trivy-config, vuln-type, pkg-types...) can narrow or skip the scan.
    private static readonly HashSet<string> TrivyAllowedInputs = new(StringComparer.Ordinal)
    {
        "version", "scan-type", "scan-ref", "scanners", "format", "output", "severity", "limit-severities-for-sarif",
        "exit-code",
    };

    private static readonly string[] TrivyScanners = ["misconfig", "secret", "vuln"];
    private static readonly HashSet<string> TrivySeverities = new(StringComparer.Ordinal) { "UNKNOWN", "LOW", "MEDIUM", "HIGH", "CRITICAL" };

    // Files Trivy reads from the directory it runs in, which would narrow the scan without touching the workflow.
    private static readonly string[] TrivyIgnoreFiles = [".trivyignore", ".trivyignore.yaml", "trivy.yaml"];

    /// <summary>
    /// What would let the CI Trivy scan pass with HIGH or CRITICAL findings, narrow it, or hide its results: a job or
    /// step that may continue on error or be skipped; a scan that is not <c>fs</c> on <c>.</c> with exactly the vuln,
    /// secret and misconfig scanners; an input outside <see cref="TrivyAllowedInputs"/>; a TRIVY_* variable in the
    /// workflow, job or step env; an exit code other than 1; a severity filter without HIGH and CRITICAL; a report that
    /// is not SARIF; or no SARIF upload of that same file whose condition is exactly one that still runs after the scan
    /// fails.
    /// </summary>
    internal static List<string> TrivyCiViolations(string workflowYaml)
    {
        var violations = new List<string>();
        var root = LoadMapping(workflowYaml);
        var scans = 0;

        void CheckEnv(string where, YamlMappingNode? owner)
        {
            if (Child(owner, "env") is not YamlMappingNode env) return;
            foreach (var key in env.Children.Keys.OfType<YamlScalarNode>().Select(k => k.Value ?? ""))
                if (key.StartsWith("TRIVY_", StringComparison.Ordinal)) violations.Add($"{where} env sets {key}, which configures the Trivy scan");
        }

        foreach (var job in Jobs(root))
        {
            var steps = Steps(job).ToList();
            for (var i = 0; i < steps.Count; i++)
            {
                var step = steps[i];
                if (Scalar(step, "uses")?.StartsWith("aquasecurity/trivy-action@", StringComparison.Ordinal) != true) continue;
                scans++;
                if (MayContinueOnError(job)) violations.Add("the Trivy job may continue on error");
                if (Child(job, "if") is not null) violations.Add("the Trivy job is conditional");
                if (MayContinueOnError(step)) violations.Add("the Trivy step may continue on error");
                if (Child(step, "if") is not null) violations.Add("the Trivy step is conditional");
                CheckEnv("the workflow", root);
                CheckEnv("the Trivy job", job);
                CheckEnv("the Trivy step", step);

                var with = Child(step, "with") as YamlMappingNode;
                foreach (var input in with?.Children.Keys.OfType<YamlScalarNode>().Select(k => k.Value ?? "") ?? Enumerable.Empty<string>())
                    if (!TrivyAllowedInputs.Contains(input)) violations.Add($"input {input} is not allowed: it may narrow or skip the scan");
                if (Scalar(with, "scan-type") != "fs") violations.Add($"scan-type is {Scalar(with, "scan-type") ?? "unset"}, not fs");
                if (Scalar(with, "scan-ref") != ".") violations.Add($"scan-ref is {Scalar(with, "scan-ref") ?? "unset"}, not .");
                var scanners = (Scalar(with, "scanners") ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (!scanners.Distinct().Order(StringComparer.Ordinal).SequenceEqual(TrivyScanners))
                    violations.Add($"scanners are {Scalar(with, "scanners") ?? "unset"}, not vuln,secret,misconfig");
                if (Scalar(with, "exit-code") != "1") violations.Add($"exit-code is {Scalar(with, "exit-code") ?? "unset"}, not 1");
                var severity = Scalar(with, "severity") ?? "";
                var severities = severity.Split(',', StringSplitOptions.TrimEntries);
                if (!severities.Contains("HIGH") || !severities.Contains("CRITICAL") || !severities.All(TrivySeverities.Contains))
                    violations.Add($"severity {severity} is not a list of severities that includes HIGH and CRITICAL");
                if (Scalar(with, "format") != "sarif") violations.Add($"format is {Scalar(with, "format") ?? "unset"}, not sarif");
                var output = Scalar(with, "output");
                if (string.IsNullOrEmpty(output)) violations.Add("no SARIF output path");

                var upload = steps.Skip(i + 1).FirstOrDefault(s =>
                    Scalar(s, "uses")?.StartsWith("github/codeql-action/upload-sarif@", StringComparison.Ordinal) == true);
                if (upload is null)
                {
                    violations.Add("the Trivy step is not followed by a SARIF upload");
                    continue;
                }
                var condition = Regex.Replace((Scalar(upload, "if") ?? "").Trim(), @"\s+", " ");
                var accepted = new[] { $"${{{{ !cancelled() && hashFiles('{output}') != '' }}}}", "${{ !cancelled() }}" };
                if (!accepted.Contains(condition))
                    violations.Add($"the SARIF upload condition is `{condition}`, not one of: {string.Join(" | ", accepted)}");
                var sarifFile = Scalar(Child(upload, "with") as YamlMappingNode, "sarif_file");
                if (sarifFile != output) violations.Add($"the upload reads {sarifFile ?? "nothing"}, Trivy writes {output}");
            }
        }
        if (scans == 0) violations.Add("no aquasecurity/trivy-action step");
        return violations;
    }

    [Fact]
    public void Ci_trivy_scan_blocks_on_findings_and_still_uploads_sarif()
    {
        var violations = TrivyCiViolations(ReadRepoFile(".github/workflows/security.yml"));
        Assert.True(violations.Count == 0, ".github/workflows/security.yml:\n" + string.Join("\n", violations));
        foreach (var name in TrivyIgnoreFiles)
            Assert.False(File.Exists(Path.Combine(RepoRoot(), name)), $"{name} at the repository root would narrow the CI Trivy scan");
    }

    private const string TrivyAction = "aquasecurity/trivy-action@ed142fd0673e97e23eac54620cfb913e5ce36c25";
    private const string UploadAction = "github/codeql-action/upload-sarif@536ab0cf61cdc964bbc218ac93b5274e7c297b2c";
    private const string UploadIf = "${{ !cancelled() && hashFiles('trivy-results.sarif') != '' }}";

    private static string TrivyWorkflow(
        string workflowExtra = "", string jobExtra = "", string scanExtra = "", string withExtra = "",
        string scanType = "fs", string? scanRef = ".", string? scanners = "vuln,secret,misconfig", string exitCode = "\"1\"",
        string severity = "CRITICAL,HIGH", string format = "sarif", string output = "trivy-results.sarif",
        string? uploadIf = UploadIf, string sarifFile = "trivy-results.sarif", bool upload = true) =>
        workflowExtra + "jobs:\n  trivy:\n    runs-on: ubuntu-latest\n" + jobExtra
        + "    steps:\n"
        + $"      - uses: {TrivyAction}\n" + scanExtra
        + "        with:\n          version: v0.77.0\n"
        + $"          scan-type: {scanType}\n"
        + (scanRef is null ? "" : $"          scan-ref: {scanRef}\n")
        + (scanners is null ? "" : $"          scanners: {scanners}\n")
        + $"          format: {format}\n          output: {output}\n"
        + $"          severity: {severity}\n          limit-severities-for-sarif: true\n          exit-code: {exitCode}\n"
        + withExtra
        + (upload
            ? $"      - uses: {UploadAction}\n" + (uploadIf is null ? "" : $"        if: {uploadIf}\n")
              + $"        with:\n          sarif_file: {sarifFile}\n"
            : "");

    public static TheoryData<string> BadTrivyWorkflows => new()
    {
        TrivyWorkflow(jobExtra: "    continue-on-error: true\n"),
        TrivyWorkflow(jobExtra: "    continue-on-error: ${{ github.event_name == 'schedule' }}\n"),
        TrivyWorkflow(jobExtra: "    if: github.event_name == 'push'\n"),
        TrivyWorkflow(scanExtra: "        continue-on-error: true\n"),
        TrivyWorkflow(scanExtra: "        if: false\n"),
        TrivyWorkflow(exitCode: "\"0\""),
        TrivyWorkflow(format: "table"),
        TrivyWorkflow(severity: "CRITICAL"),
        TrivyWorkflow(severity: "HIGHISH,CRITICAL"),
        // what is scanned
        TrivyWorkflow(scanType: "image"),
        TrivyWorkflow(scanRef: "docs"),
        TrivyWorkflow(scanRef: null),
        TrivyWorkflow(scanners: "secret"),
        TrivyWorkflow(scanners: "vuln,secret"),
        TrivyWorkflow(scanners: "vuln,secret,misconfig,license"),
        TrivyWorkflow(scanners: null),
        // inputs and variables that narrow or skip the scan
        TrivyWorkflow(withExtra: "          ignore-unfixed: true\n"),
        TrivyWorkflow(withExtra: "          trivyignores: .trivyignore\n"),
        TrivyWorkflow(withExtra: "          skip-dirs: nashira_backend\n"),
        TrivyWorkflow(withExtra: "          skip-files: deploy/Dockerfile\n"),
        TrivyWorkflow(withExtra: "          trivy-config: trivy.yaml\n"),
        TrivyWorkflow(withExtra: "          vuln-type: os\n"),
        TrivyWorkflow(scanExtra: "        env:\n          TRIVY_SKIP_DIRS: nashira_backend\n"),
        TrivyWorkflow(jobExtra: "    env:\n      TRIVY_IGNOREFILE: .trivyignore\n"),
        TrivyWorkflow(workflowExtra: "env:\n  TRIVY_SCANNERS: secret\n"),
        // the upload
        TrivyWorkflow(uploadIf: null),
        TrivyWorkflow(uploadIf: "${{ always() && success() }}"),
        TrivyWorkflow(uploadIf: "${{ always() && failure() }}"),
        TrivyWorkflow(uploadIf: "success()"),
        TrivyWorkflow(uploadIf: "${{ always() && false }}"),
        TrivyWorkflow(uploadIf: "${{ always() }}"),
        TrivyWorkflow(uploadIf: "${{ always() && hashFiles('trivy-results.sarif') != '' }}"),
        TrivyWorkflow(uploadIf: "${{ !cancelled() && github.event_name == 'push' }}"),
        TrivyWorkflow(uploadIf: "${{ !cancelled() && hashFiles('other.sarif') != '' }}"),
        TrivyWorkflow(sarifFile: "other.sarif"),
        TrivyWorkflow(upload: false),
        "jobs:\n  lint:\n    runs-on: ubuntu-latest\n    steps:\n      - run: true\n",
    };

    [Theory]
    [MemberData(nameof(BadTrivyWorkflows))]
    public void Trivy_checker_flags_non_blocking_or_hidden_scans(string workflow)
    {
        Assert.NotEmpty(TrivyCiViolations(workflow));
    }

    [Fact]
    public void Trivy_checker_accepts_blocking_scan_with_unconditional_upload()
    {
        Assert.Empty(TrivyCiViolations(TrivyWorkflow()));
        Assert.Empty(TrivyCiViolations(TrivyWorkflow(jobExtra: "    continue-on-error: false\n", scanners: "secret, misconfig, vuln")));
        Assert.Empty(TrivyCiViolations(TrivyWorkflow(uploadIf: "${{ !cancelled() }}")));
        Assert.Empty(TrivyCiViolations(TrivyWorkflow(uploadIf: "${{  !cancelled()   && hashFiles('trivy-results.sarif') != ''  }}")));
    }

    // ── frontend image ─────────────────────────────────────────────────────────────────────────────

    // npm subcommands (with their aliases) that run dependency lifecycle scripts, change the installed tree, or fetch
    // and run a package.
    private static readonly HashSet<string> NpmRefusedSubcommands = new(StringComparer.Ordinal)
    {
        "install", "i", "in", "ins", "inst", "insta", "instal", "isnt", "isnta", "isntal", "isntall", "add",
        "install-test", "it", "install-ci-test", "cit", "rebuild", "rb", "update", "up", "upgrade", "udpate",
        "exec", "x", "init", "create", "innit",
    };

    // `npm ci` and its aliases.
    private static readonly HashSet<string> NpmCiCommands = new(StringComparer.Ordinal)
    {
        "ci", "clean-install", "ic", "install-clean", "isntall-clean",
    };

    /// <summary>
    /// What is wrong with the node dependency installs in a Dockerfile (in any RUN form, see
    /// <see cref="InstructionCommands"/>): each <c>npm ci</c> (or an alias) must end up with ignore-scripts on (the last
    /// <c>--ignore-scripts</c>, <c>--ignore-scripts=true|false</c> or <c>--no-ignore-scripts</c> wins), and no other
    /// installing npm subcommand, npm exec, yarn, pnpm, npx, corepack, bun or deno may run.
    /// </summary>
    internal static List<string> NodeInstallViolations(string dockerfile, out int npmCiCount)
    {
        var violations = new List<string>();
        npmCiCount = 0;
        foreach (var command in RunCommands(dockerfile).Select(c => c.Words).Where(w => w.Count > 0))
        {
            var program = Path.GetFileName(command[0]);
            if (program is "yarn" or "pnpm" or "npx" or "corepack" or "bun" or "bunx" or "deno")
            {
                violations.Add($"{program} is not allowed: {string.Join(' ', command)}");
                continue;
            }
            if (program != "npm") continue;
            // Any non-option word, not just the first: an option value (`npm --loglevel warn install`) comes first.
            var words = command.Skip(1).Where(w => !w.StartsWith('-')).ToList();
            if (words.FirstOrDefault(NpmRefusedSubcommands.Contains) is { } refused)
            {
                violations.Add($"npm {refused} is not allowed: {string.Join(' ', command)}");
                continue;
            }
            if (!words.Any(NpmCiCommands.Contains)) continue;
            npmCiCount++;
            bool? ignoreScripts = null;
            foreach (var word in command.Skip(1))
            {
                if (word == "--ignore-scripts") ignoreScripts = true;
                else if (word == "--no-ignore-scripts") ignoreScripts = false;
                else if (word.StartsWith("--ignore-scripts=", StringComparison.Ordinal))
                    ignoreScripts = word["--ignore-scripts=".Length..] == "true";
            }
            if (ignoreScripts != true) violations.Add($"npm ci without effective --ignore-scripts: {string.Join(' ', command)}");
        }
        return violations;
    }

    [Fact]
    public void Frontend_image_installs_node_dependencies_without_lifecycle_scripts()
    {
        var violations = new List<string>();
        var frontendCi = 0;
        foreach (var file in FindRepoFiles(IsDockerfileName))
        {
            violations.AddRange(NodeInstallViolations(ReadRepoFile(file), out var npmCi).Select(v => $"{file}: {v}"));
            if (file == "deploy/Dockerfile.frontend") frontendCi = npmCi;
        }
        Assert.True(frontendCi > 0, "deploy/Dockerfile.frontend runs no npm ci");
        Assert.True(violations.Count == 0, string.Join("\n", violations));
    }

    [Theory]
    [InlineData("RUN npm ci")]
    [InlineData("RUN npm ci --ignore-scripts=false")]
    [InlineData("RUN npm ci --ignore-scripts --no-ignore-scripts")]
    [InlineData("RUN npm ci --ignore-scripts && npm install left-pad")]
    [InlineData("RUN npm ci --ignore-scripts; npm i left-pad")]
    [InlineData("RUN npm ci --ignore-scripts || npm ci")]
    [InlineData("RUN npm ci --ignore-scripts \\\n && npm rebuild")]
    [InlineData("RUN npm ci --ignore-scripts && yarn add left-pad")]
    [InlineData("RUN npm --loglevel warn install")]
    // npm ci aliases without --ignore-scripts
    [InlineData("RUN npm ci --ignore-scripts && npm clean-install")]
    [InlineData("RUN npm ic")]
    [InlineData("RUN npm install-clean")]
    [InlineData("RUN npm isntall-clean")]
    // fetching and running a package
    [InlineData("RUN npm ci --ignore-scripts && npm exec left-pad")]
    [InlineData("RUN npm ci --ignore-scripts && npm x left-pad")]
    [InlineData("RUN npm ci --ignore-scripts && npm init vite")]
    [InlineData("RUN npm ci --ignore-scripts && npm create vite")]
    [InlineData("RUN npm ci --ignore-scripts && bun install")]
    // other RUN forms
    [InlineData("RUN [\"npm\", \"install\"]")]
    [InlineData("RUN env NODE_ENV=production npm install")]
    [InlineData("RUN sh -c \"npm install\"")]
    [InlineData("RUN <<EOF\nnpm ci\nEOF")]
    public void Node_install_checker_flags_script_running_installs(string run)
    {
        Assert.NotEmpty(NodeInstallViolations("FROM x\n" + run, out _));
    }

    [Fact]
    public void Node_install_checker_accepts_ci_with_scripts_ignored()
    {
        const string dockerfile = "FROM x\nRUN npm ci --ignore-scripts\nRUN npm ci --ignore-scripts=true && npm run build \\\n && npm prune --omit=dev\n"
                                  + "RUN npm clean-install --ignore-scripts\nRUN [\"npm\", \"ic\", \"--ignore-scripts\"]";
        Assert.Empty(NodeInstallViolations(dockerfile, out var count));
        Assert.Equal(4, count);
    }
}
