using System.Globalization;
using AliasedSystem = System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;

namespace nashira_backend.Tests.Security;

// Architecture inventory: every child process in nashira_backend is started from a ChildProcessStart built by
// ChildProcessEnvironment, the one place that clears the inherited environment and applies a site's allowlist. Outside
// that file no source may name ProcessStartInfo, touch a process's StartInfo, call Process.Start, construct a Process,
// set UseShellExecute or alias the System.Diagnostics process types. The scan reads each whole file with comments and
// non-interpolated string literals blanked out, so neither a comment nor a line break hides a use, and a mention in a
// string or comment is not one.
public partial class ChildProcessInventoryTests
{
    // Repo-relative paths (forward slashes) allowed to use the forbidden forms. Only the helper itself.
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        "nashira_backend/Services/Worker/ChildProcessEnvironment.cs",
    };

    // Files that start a ChildProcessStart (the only `.Start()` calls the backend may make): the launch sites that
    // start one themselves, and ChildProcessExit, which starts pip's and uv's.
    private static readonly HashSet<string> StartAllowed = new(StringComparer.Ordinal)
    {
        "nashira_backend/Services/Ssh/SshCommandRunner.cs",
        "nashira_backend/Services/Ssh/SshHostKeyScanner.cs",
        "nashira_backend/Services/Worker/Python/PythonSandbox.cs",
        "nashira_backend/Services/Worker/Handlers/AnsiblePlaybookSnippetHandler.cs",
        "nashira_backend/Services/Worker/ChildProcessExit.cs",
    };

    private static readonly Regex InstanceStart = new(@"\.\s*Start\s*\(\s*\)", RegexOptions.Compiled);

    private static readonly Regex VerbatimIdentifier = new(@"@(?=[A-Za-z_])", RegexOptions.Compiled);

    // C# Unicode escapes, which may spell any identifier character: `Process.St\u0061rt` is `Process.Start`.
    private static readonly Regex UnicodeEscape = new(@"\\u(?<h>[0-9A-Fa-f]{4})|\\U(?<h>[0-9A-Fa-f]{8})", RegexOptions.Compiled);

    /// <summary>
    /// <paramref name="code"/> with every <c>\uXXXX</c> / <c>\UXXXXXXXX</c> escape replaced by the character it names. A
    /// decoded line break or other control character becomes a space, so line numbers still match the source.
    /// </summary>
    internal static string DecodeUnicodeEscapes(string code) =>
        UnicodeEscape.Replace(code, m =>
        {
            var value = int.Parse(m.Groups["h"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            if (value is < 0 or > 0x10FFFF || value is >= 0xD800 and <= 0xDFFF) return " ";
            var text = char.ConvertFromUtf32(value);
            return text.Any(char.IsControl) ? " " : text;
        });

    // Each forbidden form, named for the failure message. \s spans line breaks: the scan is over the whole text.
    private static readonly (string Name, Regex Pattern)[] Forbidden =
    [
        ("ProcessStartInfo", new Regex(@"\bProcessStartInfo\b", RegexOptions.Compiled)),
        ("StartInfo member", new Regex(@"\.\s*StartInfo\b|\bStartInfo\s*=", RegexOptions.Compiled)),
        ("Process.Start", new Regex(@"\bProcess\s*\.\s*Start\b", RegexOptions.Compiled)),
        ("Process construction", new Regex(
            @"\bnew\s+(?:global\s*::\s*)?(?:System\s*\.\s*Diagnostics\s*\.\s*)?Process\s*[({]|\bProcess\??\s+\w+\s*=\s*new\s*\(",
            RegexOptions.Compiled)),
        ("shell/environment option", new Regex(@"\bUseShellExecute\b|\bEnvironmentVariables\b", RegexOptions.Compiled)),
        ("process type alias", new Regex(
            @"\busing\s+(?:static\s+)?(?:\w+\s*=\s*)?(?:global\s*::\s*)?System\s*\.\s*Diagnostics\s*\.\s*Process(?:StartInfo)?\s*;",
            RegexOptions.Compiled)),
        ("System.Diagnostics alias", new Regex(
            @"\busing\s+\w+\s*=\s*(?:global\s*::\s*)?System\s*\.\s*Diagnostics\s*;", RegexOptions.Compiled)),
        // The wrapper is built only by ChildProcessEnvironment.CreateStartInfo: never constructed (with or without a
        // target type) nor created through its factory anywhere else.
        // A class derived from Process inherits its static Start: `ToolProcess.Start("tool")` would launch with the
        // backend's environment. Process must be a class's first base type, so the first one after the colon is checked.
        ("class derived from Process", new Regex(
            @"\bclass\s+\w+[^{;]*?:\s*(?:global\s*::\s*)?(?:System\s*\.\s*Diagnostics\s*\.\s*)?Process\b(?![\w.])",
            RegexOptions.Compiled)),
        ("ChildProcessStart construction", new Regex(
            @"\bnew\s+(?:global\s*::\s*)?(?:[\w.]+\s*\.\s*)?ChildProcessStart\s*\(|\bChildProcessStart\??\s+\w+\s*=\s*new\s*\(|\bChildProcessStart\s*\.\s*Create\b|\bChildProcessStart\s*\(",
            RegexOptions.Compiled)),
    ];

    /// <summary>The forbidden uses in <paramref name="source"/>, as "line: form". An instance <c>.Start()</c> call is
    /// one unless <paramref name="startAllowed"/> (a known launch-site file).</summary>
    internal static List<string> Scan(string source, bool startAllowed = false)
    {
        // `@Start` is `Start`: a verbatim identifier names the same member, so the prefix is dropped before matching.
        // (Verbatim strings are already blanked; only identifiers and interpolated text keep an `@` here.)
        // Escapes are decoded only after strings are blanked (an escape inside a string can neither end it nor start
        // code), and before the `@` prefix is dropped (`@\u0053tart` is `Start` too).
        var code = VerbatimIdentifier.Replace(DecodeUnicodeEscapes(BlankCommentsAndStrings(source)), string.Empty);
        var hits = new List<string>();
        foreach (var (name, pattern) in Forbidden)
            foreach (Match m in pattern.Matches(code))
                hits.Add($"{LineOf(code, m.Index)}: {name}");
        if (!startAllowed)
            foreach (Match m in InstanceStart.Matches(code))
                hits.Add($"{LineOf(code, m.Index)}: .Start() outside a launch site");
        return hits;
    }

    private static int LineOf(string text, int index) => text.AsSpan(0, index).Count('\n') + 1;

    /// <summary>
    /// <paramref name="source"/> with every comment and every non-interpolated string or char literal replaced by spaces
    /// (line breaks kept, so line numbers hold). Interpolated strings are kept whole: their holes are code, and a
    /// forbidden word in their text only makes the scan stricter. A hole is read as code to its closing brace, so a
    /// quote inside it (a string, a char literal, a nested interpolated string) neither ends the literal nor starts one.
    /// </summary>
    internal static string BlankCommentsAndStrings(string s)
    {
        var o = new StringBuilder(s.Length);
        var i = 0;
        void Blank(int end)
        {
            for (; i < end && i < s.Length; i++) o.Append(s[i] == '\n' ? '\n' : ' ');
        }
        while (i < s.Length)
        {
            var c = s[i];
            var next = i + 1 < s.Length ? s[i + 1] : '\0';
            if (c == '/' && next == '/')
            {
                var end = s.IndexOf('\n', i);
                Blank(end < 0 ? s.Length : end);
            }
            else if (c == '/' && next == '*')
            {
                var end = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                Blank(end < 0 ? s.Length : end + 2);
            }
            else if (c == '$' || (c == '@' && next == '$'))
            {
                // Interpolated string ($"…", $@"…", @$"…", $$"""…"""): kept as code up to its end.
                var j = i;
                while (j < s.Length && (s[j] == '$' || s[j] == '@')) j++;
                if (j < s.Length && s[j] == '"')
                {
                    var end = InterpolatedEnd(s, i, j);
                    o.Append(s, i, end - i);
                    i = end;
                }
                else
                {
                    o.Append(c);
                    i++;
                }
            }
            else if (c == '"' || (c == '@' && next == '"'))
            {
                var start = c == '@' ? i + 1 : i;
                Blank(StringEnd(s, start, verbatim: c == '@'));
            }
            else if (c == '\'')
            {
                Blank(CharEnd(s, i));
            }
            else
            {
                o.Append(c);
                i++;
            }
        }
        return o.ToString();
    }

    // The index just past the char literal whose opening quote is at `quote`: 'x', '\n', '\'', '"'.
    private static int CharEnd(string s, int quote)
    {
        var j = quote + 1;
        if (j < s.Length && s[j] == '\\') j += 2; else j++;
        while (j < s.Length && s[j] != '\'' && s[j] != '\n') j++;
        return Math.Min(j + 1, s.Length);
    }

    // The index just past the string literal whose opening quote is at `quote`: raw ("""…"""), verbatim (@"…") or
    // regular ("…"). A verbatim string is never raw: @"""" is a verbatim string holding one escaped quote.
    private static int StringEnd(string s, int quote, bool verbatim)
    {
        var run = 0;
        while (quote + run < s.Length && s[quote + run] == '"') run++;
        if (!verbatim && run >= 3)
        {
            var close = new string('"', run);
            var end = s.IndexOf(close, quote + run, StringComparison.Ordinal);
            return end < 0 ? s.Length : end + run;
        }
        var i = quote + 1;
        while (i < s.Length)
        {
            if (verbatim)
            {
                if (s[i] == '"')
                {
                    if (i + 1 < s.Length && s[i + 1] == '"') { i += 2; continue; }
                    return i + 1;
                }
            }
            else
            {
                if (s[i] == '\\') { i += 2; continue; }
                if (s[i] == '"' || s[i] == '\n') return i + 1;
            }
            i++;
        }
        return s.Length;
    }

    // The index just past the interpolated string whose prefix ($, $$, $@ or @$) starts at `start` and whose opening
    // quote is at `quote`. Its text ends the way StringEnd reads it; each hole is skipped as code (HoleEnd).
    private static int InterpolatedEnd(string s, int start, int quote)
    {
        var prefix = s.AsSpan(start, quote - start);
        var verbatim = prefix.Contains('@');
        var dollars = Math.Max(1, prefix.Count('$'));
        var run = 0;
        while (quote + run < s.Length && s[quote + run] == '"') run++;
        var raw = !verbatim && run >= 3;
        var i = raw ? quote + run : quote + 1;
        while (i < s.Length)
        {
            var c = s[i];
            if (raw)
            {
                if (string.CompareOrdinal(s, i, new string('"', run), 0, run) == 0) return i + run;
            }
            else if (verbatim)
            {
                if (c == '"')
                {
                    if (i + 1 < s.Length && s[i + 1] == '"') { i += 2; continue; }
                    return i + 1;
                }
            }
            else
            {
                if (c == '\\') { i += 2; continue; }
                if (c == '"' || c == '\n') return i + 1;
            }
            if (c == '{')
            {
                var braces = 0;
                while (i + braces < s.Length && s[i + braces] == '{') braces++;
                // Raw ($$"""…"""): a run of at least `dollars` braces opens a hole (any extra ones are text). Otherwise
                // `{{` is a literal brace and a single one opens a hole.
                var opens = raw ? braces >= dollars : braces % 2 == 1;
                i = opens ? HoleEnd(s, i + braces, raw ? dollars : 1) : i + braces;
                continue;
            }
            i++;
        }
        return s.Length;
    }

    // The index just past the hole whose code starts at `i` and which closes with `closeBraces` braces. Strings, char
    // literals, comments and nested interpolated strings are skipped whole; brackets nest; a `:` outside any bracket
    // starts the format clause, which is text up to the closing brace.
    private static int HoleEnd(string s, int i, int closeBraces)
    {
        int Close(int at)
        {
            var end = at;
            while (end < s.Length && end - at < closeBraces && s[end] == '}') end++;
            return end;
        }
        var depth = 0;
        while (i < s.Length)
        {
            var c = s[i];
            var next = i + 1 < s.Length ? s[i + 1] : '\0';
            if (c == '"' || (c == '@' && next == '"'))
            {
                i = StringEnd(s, c == '@' ? i + 1 : i, verbatim: c == '@');
            }
            else if (c == '$' || (c == '@' && next == '$'))
            {
                var j = i;
                while (j < s.Length && (s[j] == '$' || s[j] == '@')) j++;
                i = j < s.Length && s[j] == '"' ? InterpolatedEnd(s, i, j) : j;
            }
            else if (c == '\'')
            {
                i = CharEnd(s, i);
            }
            else if (c == '/' && next == '/')
            {
                var end = s.IndexOf('\n', i);
                i = end < 0 ? s.Length : end;
            }
            else if (c == '/' && next == '*')
            {
                var end = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? s.Length : end + 2;
            }
            else if (c is '(' or '[' or '{')
            {
                depth++;
                i++;
            }
            else if (c is ')' or ']')
            {
                depth = Math.Max(0, depth - 1);
                i++;
            }
            else if (c == '}')
            {
                if (depth == 0) return Close(i);
                depth--;
                i++;
            }
            else if (c == ':' && depth == 0 && next != ':' && (i == 0 || s[i - 1] != ':'))
            {
                var end = s.IndexOf('}', i + 1);
                return end < 0 ? s.Length : Close(end);
            }
            else
            {
                i++;
            }
        }
        return s.Length;
    }

    // The repository root: walked up from this file's compile-time path, else from the test assembly's directory.
    private static string RepoRoot([CallerFilePath] string thisFile = "")
    {
        foreach (var start in new[] { Path.GetDirectoryName(thisFile), AppContext.BaseDirectory })
        {
            for (var dir = string.IsNullOrEmpty(start) ? null : new DirectoryInfo(start); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "nashira_backend", "nashira_backend.csproj")))
                    return dir.FullName;
        }
        throw new InvalidOperationException("could not locate the nashira_backend source tree");
    }

    private static List<string> SourceFiles(string root)
    {
        var backend = Path.Combine(root, "nashira_backend");
        var sep = Path.DirectorySeparatorChar;
        return Directory.EnumerateFiles(backend, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{sep}bin{sep}", StringComparison.Ordinal)
                        && !f.Contains($"{sep}obj{sep}", StringComparison.Ordinal))
            .ToList();
    }

    [Fact]
    public void Child_processes_are_only_started_from_the_shared_helper()
    {
        var root = RepoRoot();
        var files = SourceFiles(root);
        Assert.True(files.Count > 100, $"found only {files.Count} source files under {root}/nashira_backend");

        var violations = new List<string>();
        foreach (var file in files)
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (Allowed.Contains(relative)) continue;
            violations.AddRange(Scan(File.ReadAllText(file), StartAllowed.Contains(relative))
                .Select(hit => $"{relative}:{hit}"));
        }

        Assert.True(violations.Count == 0,
            "Start child processes through ChildProcessEnvironment.CreateStartInfo and ChildProcessStart.Start:\n"
            + string.Join('\n', violations));
    }

    [Fact]
    public void The_helper_is_where_start_infos_are_built_and_every_known_site_uses_it()
    {
        var root = RepoRoot();
        var helper = File.ReadAllText(Path.Combine(root, "nashira_backend", "Services", "Worker", "ChildProcessEnvironment.cs"));
        Assert.NotEmpty(Scan(helper)); // positive control: the helper does what everything else may not
        Assert.Contains("psi.Environment.Clear();", helper);

        foreach (var (file, site) in new[]
                 {
                     ("Services/Ssh/SshCommandRunner.cs", "SshRunner"),
                     ("Services/Ssh/SshHostKeyScanner.cs", "HostKeyScanner"),
                     ("Services/Worker/Python/PythonSandbox.cs", "PythonSandbox"),
                     ("Services/Worker/Handlers/AnsiblePlaybookSnippetHandler.cs", "AnsiblePlaybook"),
                     ("BackgroundServices/PythonPackageProvisionerHostedService.cs", "PackageProvisioner"),
                     ("BackgroundServices/PythonEnvironmentBuilderHostedService.cs", "EnvironmentBuilder"),
                 })
        {
            var text = File.ReadAllText(Path.Combine(root, "nashira_backend", file));
            Assert.Contains("ChildProcessEnvironment.CreateStartInfo(", text);
            Assert.Contains("ChildProcessSite." + site, text);
        }
    }

    // Every bypass form is reported.
    [Theory]
    [InlineData("var psi = new ProcessStartInfo { FileName = \"sh\" };")]
    [InlineData("var psi = new System.Diagnostics.ProcessStartInfo(\"sh\");")]
    [InlineData("ProcessStartInfo psi = new() { FileName = \"sh\" };")]
    [InlineData("static ProcessStartInfo Make() => new() { FileName = \"sh\" };")]
    [InlineData("void Run(ProcessStartInfo info) { }")]
    [InlineData("using var p = Process.Start(\"sh\");")]
    [InlineData("using var p = Process\n    .Start(\n        \"sh\");")]
    [InlineData("using var p = System.Diagnostics.Process.Start(\"sh\");")]
    [InlineData("var p = new Process { StartInfo = info };")]
    [InlineData("var p = new Process();\np.StartInfo.FileName = \"sh\";")]
    [InlineData("Process p = new();")]
    [InlineData("var p = new System.Diagnostics.Process();")]
    [InlineData("proc.StartInfo\n    .Environment[\"X\"] = \"y\";")]
    [InlineData("proc\n  .StartInfo = info;")]
    [InlineData("var x = new { UseShellExecute = true };")]
    [InlineData("info.EnvironmentVariables[\"X\"] = \"y\";")]
    [InlineData("using P = System.Diagnostics.Process;")]
    [InlineData("using Psi = global::System.Diagnostics.ProcessStartInfo;")]
    [InlineData("using static System.Diagnostics.Process;")]
    [InlineData("using D = System.Diagnostics;")]
    [InlineData("var s = $\"{Process.Start(\"sh\")}\";")]
    [InlineData("/* comment */ Process . Start ( \"sh\" ) ;")]
    [InlineData("new ChildProcessStart(new(\"tool\")).Start();")]
    [InlineData("using var p = Process.@Start(\"tool\");")]
    [InlineData("using var p = System.Diagnostics.@Process.@Start(\"tool\");")]
    [InlineData("var psi = new @ProcessStartInfo(\"tool\");")]
    [InlineData("launch.@Start();")]
    [InlineData("class ToolProcess : System.Diagnostics.Process { }\nToolProcess.Start(\"tool\");")]
    [InlineData("sealed class ToolProcess\n    : Process\n{\n}")]
    [InlineData("internal sealed class ToolProcess<T>(int x) : global::System.Diagnostics.Process, IDisposable { }")]
    [InlineData("class @ToolProcess : @Process { }")]
    [InlineData("using var p = Process.St\\u0061rt(file);")]
    [InlineData("using var p = Process.\\u0053tart(file);")]
    [InlineData("using var p = \\U00000050rocess.Start(file);")]
    [InlineData("var psi = new \\u0050rocessStartInfo(file);")]
    [InlineData("launch.@\\u0053tart();")]
    [InlineData("class ToolProcess : System.Diagnostics.Pr\\u006Fcess { }")]
    [InlineData("var launch = new nashira_backend.Services.Worker.ChildProcessStart(info);")]
    [InlineData("ChildProcessStart launch = new(info);")]
    [InlineData("var launch = ChildProcessStart.Create(ChildProcessSite.SshRunner, \"sh\", [], env, null, false, null);")]
    [InlineData("var launch = ChildProcessStart\n    .Create(site, \"sh\", [], env, null, false, null);")]
    [InlineData("launch.Start();")]
    [InlineData("using var p = someLaunch\n    .Start(\n);")]
    // A verbatim string of one escaped quote is not a raw-string opener: the code after it is still scanned.
    [InlineData("var q = @\"\"\"\"; Process.Start(x);")]
    [InlineData("var q = $@\"\"\"\"; Process.Start(x);")]
    // Quotes inside an interpolation hole neither end the literal nor hide the code after it.
    [InlineData("var s = $\"{(ok ? \"a\\\"\" : \"\")}\"; Process.Start(x);")]
    [InlineData("var s = $\"{(c == '\"' ? 1 : 2)}\"; Process.Start(x);")]
    [InlineData("var s = $\"{$\"{(ok ? \"\\\"\" : \"\")}\"}\"; Process.Start(x);")]
    [InlineData("var s = $$\"\"\"{{(ok ? \"\\\"\" : \"\")}} {x}\"\"\"; Process.Start(x);")]
    [InlineData("var s = $@\"{x:N2} \"\"{{\"\" {(ok ? \"a\" : \"b\")}\"; Process.Start(x);")]
    public void The_inventory_scan_reports_each_bypass_form(string source)
    {
        Assert.NotEmpty(Scan(source));
    }

    // Mentions in comments and plain strings, and the sanctioned call shapes, are not uses.
    [Theory]
    [InlineData("// ProcessStartInfo starts from a copy; Process.Start(psi) is not used here")]
    [InlineData("/* new ProcessStartInfo { UseShellExecute = true } */")]
    [InlineData("/// <summary>Like Process.Start, but through the helper.</summary>")]
    [InlineData("var message = \"Process.Start( and ProcessStartInfo are banned\";")]
    [InlineData("var message = @\"StartInfo = \"\"x\"\"\";")]
    [InlineData("var message = \"\"\"\n  new Process { StartInfo = psi }\n  \"\"\";")]
    [InlineData("var c = '\"'; var d = \"x\";")]
    [InlineData("internal static ChildProcessStart BuildStartInfo(string file) => throw null!;")]
    [InlineData("ChildProcessStart launch = ChildProcessEnvironment.CreateStartInfo(site, \"sh\", [], env);")]
    [InlineData("using var holder = Process.GetProcessById(pid);")]
    [InlineData("var id = Environment.ProcessId;")]
    [InlineData("internal sealed class Runner : IProcessRunner { }")]
    [InlineData("sealed class Base : ProcessBase { }")]
    [InlineData("class Holder : IDisposable { public System.Diagnostics.Process? Child; }")]
    [InlineData("var verbatim = @\"Process.Start(x)\";")]
    [InlineData("var escaped = \"\\u0050rocess.Start(x)\";")]
    [InlineData("var quote = \"\\u0022; Process.Start(x); \\u0022\";")]
    [InlineData("var q = @\"\"\"\"; var m = \"Process.Start(x)\";")]
    [InlineData("var s = $\"{(ok ? \"a\\\"\" : \"\")}\"; var m = \"Process.Start(x)\";")]
    [InlineData("var s = $\"{(c == '\"' ? 1 : 2)}\"; var m = \"Process.Start(x)\";")]
    public void The_inventory_scan_ignores_comments_strings_and_the_helper_call_shapes(string source)
    {
        Assert.Empty(Scan(source));
    }

    // The launch sites may start what the helper built, and only that.
    [Fact]
    public void A_launch_site_may_start_the_helpers_wrapper()
    {
        Assert.Empty(Scan("using var proc = launch.Start();", startAllowed: true));
        Assert.NotEmpty(Scan("using var proc = launch.Start();"));
        Assert.NotEmpty(Scan("new ChildProcessStart(new(\"tool\")).Start();", startAllowed: true));
    }

    [Fact]
    public void Decoding_escapes_keeps_line_numbers()
    {
        Assert.Equal("Process.Start(x)", DecodeUnicodeEscapes("Process.St\\u0061rt(x)"));
        Assert.Equal("P", DecodeUnicodeEscapes("\\U00000050"));
        Assert.Equal(" ", DecodeUnicodeEscapes("\\u000A"));
        Assert.Equal(new[] { "3: Process.Start" },
            Scan("var a = 1;\\u000A\nvar b = 2;\nProcess.St\\u0061rt(x);", startAllowed: true));
    }

    // ─── semantic: the compiled backend has no class derived from Process, however its base was spelled ───

    /// <summary>The types in <paramref name="assembly"/> that derive from <see cref="System.Diagnostics.Process"/>.</summary>
    internal static List<Type> DerivedProcessTypes(Assembly assembly)
    {
        Type?[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types;
        }
        return types.Where(t => t is not null && t != typeof(System.Diagnostics.Process)
                                && typeof(System.Diagnostics.Process).IsAssignableFrom(t))
            .Select(t => t!).ToList();
    }

    [Fact]
    public void The_compiled_backend_has_no_class_derived_from_process()
    {
        // The backend assembly itself, as built: an alias (`using Sys = System; … : Sys.Diagnostics.Process`) or any
        // other spelling the text scan cannot follow resolves to the same base type here.
        var backend = typeof(nashira_backend.Services.Worker.ChildProcessEnvironment).Assembly;
        Assert.Equal("nashira_backend", backend.GetName().Name);
        var count = backend.GetTypes().Length;
        Assert.True(count > 100, $"the backend assembly has only {count} types");

        // Nothing is exempt: the helper itself starts a plain Process and derives nothing from it.
        var derived = DerivedProcessTypes(backend);
        Assert.True(derived.Count == 0,
            "Classes derived from System.Diagnostics.Process inherit Process.Start: " + string.Join(", ", derived));
    }

    [Fact]
    public void The_semantic_check_finds_a_class_derived_from_process_through_an_alias()
    {
        // This test assembly declares one (below), its base written through a namespace alias.
        var found = DerivedProcessTypes(typeof(ChildProcessInventoryTests).Assembly);
        Assert.Contains(typeof(AliasDerivedProcessFixture), found);
        Assert.Contains(typeof(AliasDerivedProcessFixture.Nested), found);
    }

    [Fact]
    public void Blanking_keeps_line_numbers()
    {
        var source = "var a = @\"x\ny\";\n// c\nProcess.Start(\"sh\");";
        Assert.Equal(new[] { "4: Process.Start" }, Scan(source, startAllowed: true));
    }
}

// A fixture for the semantic inventory check: a Process subclass whose base is spelled through a namespace alias (the
// form the text scan cannot resolve). It lives in the test assembly, which the inventory does not cover, and is never
// started.
internal class AliasDerivedProcessFixture : AliasedSystem.Diagnostics.Process
{
    internal sealed class Nested : AliasDerivedProcessFixture;
}
