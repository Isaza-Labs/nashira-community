using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Controllers;
using nashira_backend.Data.DTos.Integration;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.RestExecutor;
using nashira_backend.Services.Ai.Secrets;
using nashira_backend.Services.Integration;
using nashira_backend.Services.Ssh;
using nashira_backend.Services.Worker.Handlers;
using static nashira_backend.Tests.NocaPhase0;
using IntegrationEntity = nashira_backend.Data.Models.Integration;
using Kit = nashira_backend.Tests.Security.Integrations.EnforcementTestKit;
using Nothing = nashira_backend.Tests.Security.Integrations.HiddenConnectionReadsTests.Nothing;

namespace nashira_backend.Tests;

// NOCA Phase 0, PR review round 6: the cut-back has no regex left to time out (SF1); the SSH policy reads redirections
// with "&", quoted and ANSI-C quoted words, continuations with any trailing whitespace and env -S payloads (SF2); a
// complete integration_action text just past the text cap is marked as cut, never silently shortened (SF3); an
// integration's base URL keeps a "/" that ends its query (SF4).
public partial class NocaPhase0PrReviewFixTests
{
    // ═══ R6-SF1. the cut-back's open-value and open-escape checks are linear scans ═══

    // The patterns the scans replaced, with a generous timeout: what they found is what the scans must find.
    private static readonly Regex OldOpenValue = new(@"""(?<key>[^""\\]{1,64})""\s*:\s*(?<value>""(?:[^""\\]|\\.)*\\?)\z",
        RegexOptions.None, TimeSpan.FromSeconds(60));
    private static readonly Regex OldOpenEscapedValue = new(@"\\""(?<key>[^""\\]{1,64})\\""\s*:\s*(?<value>\\""(?:(?!\\"").)*)\z",
        RegexOptions.Singleline, TimeSpan.FromSeconds(60));
    private static readonly Regex OldOpenEscape = new(@"(?<!\\)(?:\\\\)*(?<open>\\u[dD][89abAB][0-9a-fA-F]{2}|\\u[0-9a-fA-F]{0,3}|\\)\z",
        RegexOptions.None, TimeSpan.FromSeconds(60));

    private static (string Key, int Value)? Old(Regex r, string s) =>
        r.Match(s) is { Success: true } m ? (m.Groups["key"].Value, m.Groups["value"].Index) : null;

    private static int OldEscape(string s) => OldOpenEscape.Match(s) is { Success: true } m ? m.Groups["open"].Index : -1;

    private static readonly string[] OpenValueCases =
    [
        "", "\"", "\"k\":\"", "\"k\": \"v", "\"k\" : \"v\\", "\"k\":\"v\\\\", "\"k\":\"v\\\"", "\"k\":\"v\\\"w", "\"k\":\"v\"",
        "{\"a\":\"1\",\"k\":\"v", "{\"a\":\"1\",\"k\":\"v\\\n", "\"k\":\"v\\\nw", "\"k\":\"v\nw", "\"\":\"v", "\"k\\\":\"v",
        "x\"k\"\t:\n\"v", "\"k\":\u00a0\"v", "\"k\"::\"v", "\"a\"\"k\":\"v", "\\\"k\":\"v",
        "\"" + new string('k', 63) + "\":\"v", "\"" + new string('k', 64) + "\":\"v", "\"" + new string('k', 65) + "\":\"v",
        "\"" + new string('k', 64) + "\"x\":\"v",
    ];

    private static readonly string[] OpenEscapedValueCases =
    [
        "", "\\\"", "\\\"k\\\":\\\"", "\\\"k\\\": \\\"v", "\\\"k\\\":\\\"v\\\"", "\\\"k\\\":\\\"v\\\\\"w", "{\\\"a\\\":\\\"1\\\",\\\"k\\\":\\\"v",
        "\\\"k\\\":\\\"v\"w", "\"k\\\":\\\"v", "\\\"\\\":\\\"v", "\\\"k\"\\\":\\\"v", "\\\"k\\\" \n: \\\"v\nw",
        "\\\"" + new string('k', 64) + "\\\":\\\"v", "\\\"" + new string('k', 65) + "\\\":\\\"v",
    ];

    private static readonly string[] OpenEscapeCases =
    [
        "", "\\", "\\\\", "\\\\\\", "a\\", "\\u", "\\u1", "\\u12", "\\u123", "\\u1234", "\\uD8", "\\uD83D", "\\ud83d", "\\uDC00",
        "\\uDBFF", "\\uD8g", "\\\\u12", "\\\\\\u12", "x\\uAB", "\\u\\u", "\\u1\\", "\\uD83D\\uDE0", "u12", "\\U12", "\\uABCDE",
    ];

    [Fact]
    public void Open_value_and_escape_scans_find_what_the_patterns_found()
    {
        foreach (var c in OpenValueCases) Assert.True(Old(OldOpenValue, c) == TruncatedText.OpenValueMatch(c), $"open value: '{c}'");
        foreach (var c in OpenEscapedValueCases)
            Assert.True(Old(OldOpenEscapedValue, c) == TruncatedText.OpenEscapedValueMatch(c), $"open escaped value: '{c}'");
        foreach (var c in OpenEscapeCases) Assert.True(OldEscape(c) == TruncatedText.OpenEscapeStart(c), $"open escape: '{c}'");

        var random = new Random(20261222);
        string Random(string alphabet, int max) =>
            new(Enumerable.Range(0, random.Next(0, max)).Select(_ => alphabet[random.Next(alphabet.Length)]).ToArray());
        for (var n = 0; n < 20_000; n++)
        {
            var value = Random("\"\\:k \n\t\u00a0v,{", 20);
            Assert.True(Old(OldOpenValue, value) == TruncatedText.OpenValueMatch(value), $"open value: '{value}'");
            var escaped = Random("\"\\:k \nv", 24);
            Assert.True(Old(OldOpenEscapedValue, escaped) == TruncatedText.OpenEscapedValueMatch(escaped), $"open escaped value: '{escaped}'");
            var escape = Random("\\udD89aAbBfF0g", 10);
            Assert.True(OldEscape(escape) == TruncatedText.OpenEscapeStart(escape), $"open escape: '{escape}'");
        }
        // Keys at the 64-character bound, between other fields.
        for (var length = 60; length <= 68; length++)
        {
            var key = new string('k', length);
            foreach (var c in new[] { "{\"a\":\"1\",\"" + key + "\": \"v", "{\\\"a\\\":1,\\\"" + key + "\\\": \\\"v" })
            {
                Assert.True(Old(OldOpenValue, c) == TruncatedText.OpenValueMatch(c), $"open value: '{c}'");
                Assert.True(Old(OldOpenEscapedValue, c) == TruncatedText.OpenEscapedValueMatch(c), $"open escaped value: '{c}'");
            }
        }
    }

    // The independent run's failure: a 64 KB JSON body (a "note" of prose, then fields, and a string holding escaped
    // JSON) cut at the read cap. Cut back the same way idle and again and again while every core is busy (the threads
    // started and still running): never withheld, always the same text, the open secret-named value dropped.
    [Fact]
    public void A_64_kb_json_body_is_cut_back_the_same_under_load()
    {
        const int cap = 64 * 1024;
        var prose = string.Concat(Enumerable.Repeat("lorem ipsum dolor sit amet ", 3_000));
        var escapedJson = string.Concat(Enumerable.Repeat("\\\"k\\\": \\\"v \\\\ w\\\", ", 400));
        var fields = string.Concat(Enumerable.Range(0, 600).Select(k => $"\"field{k}\": \"value {k}\", "));
        var body = "{\"status\":\"all good\",\"note\":\"" + prose[..20_000] + "\", " + fields + "\"nested\": \"" + escapedJson + "\", \"tail\": \""
                   + prose[..20_000] + "\", \"credentials\": {\"user\": \"svc\", \"password\": \"" + Spiky64 + "\"}}";
        var cutAt = body.IndexOf(Spiky64, StringComparison.Ordinal) + 8;
        Assert.True(cutAt > cap / 2);
        var text = body[..cutAt];

        var idle = TruncatedText.SafePrefix(text);
        Assert.NotNull(idle);
        // Kept up to the open object that holds the open password value (as the cut-back keeps a cut credentials object).
        Assert.EndsWith("\"credentials\": ", idle);
        Assert.StartsWith("{\"status\":\"all good\",\"note\":\"lorem ipsum ", idle);
        Assert.DoesNotContain(Spiky64[..4], idle[^40..]);

        RunUnderLoad(() =>
        {
            for (var round = 0; round < 10; round++)
                Assert.Equal(idle, TruncatedText.SafePrefix(text));
        });
    }

    private const string Spiky64 = "Tq2!Lz6#Yp9X-c3Vb7?Hm5Jd1Gs0Fa*R";

    // Runs `work` while dedicated threads keep every core busy: each signals once it runs, the work starts only when all
    // have, and their shared count shows they ran through it; each stops on the signal or after a fixed deadline.
    private static void RunUnderLoad(Action work)
    {
        var workers = Math.Clamp(Environment.ProcessorCount * 2, 2, 32);
        using var started = new CountdownEvent(workers);
        using var stop = new ManualResetEventSlim();
        long spins = 0;
        var deadline = Stopwatch.StartNew();
        var threads = Enumerable.Range(0, workers).Select(_ => new Thread(() =>
        {
            started.Signal();
            while (!stop.IsSet && deadline.Elapsed < TimeSpan.FromSeconds(60))
                for (var k = 0; k < 10_000; k++) Interlocked.Increment(ref spins);
        }) { IsBackground = true }).ToList();
        threads.ForEach(t => t.Start());
        try
        {
            Assert.True(started.Wait(TimeSpan.FromSeconds(10)), "the load threads did not start");
            var before = Interlocked.Read(ref spins);
            work();
            // The threads ran during the work (given a moment for one more timeslice on a busy runner).
            SpinWait.SpinUntil(() => Interlocked.Read(ref spins) > before, TimeSpan.FromSeconds(5));
            Assert.True(Interlocked.Read(ref spins) > before, "the load threads were not running");
        }
        finally
        {
            stop.Set();
            threads.ForEach(t => t.Join(TimeSpan.FromSeconds(65)));
        }
    }

    // ═══ R6-SF2. redirections with "&", quoted words, continuations, env -S ═══

    private static IEnumerable<(string How, string Command)> R6Bypasses()
    {
        yield return ("2>&1 before the command", "2>&1 format /dev/sda");
        yield return ("<&0 before the command", "<&0 format /dev/sda");
        yield return (">&- before the command", ">&- format /dev/sda");
        yield return ("&> before the command", "&>/dev/null delete flash:vlan.dat");
        yield return ("a quoted prompt and a quoted command", "sudo -p \"a b\" f'o'rmat /dev/sda");
        yield return ("a quoted assignment and a quoted sudo", "FOO=\"a b\" 'sudo' format /dev/sda");
        yield return ("an ANSI-C prompt", "sudo -p $'a\\' b' format /dev/sda");
        yield return ("an ANSI-C command", "$'\\x66ormat' /dev/sda");
        yield return ("an ANSI-C octal command", "$'\\146ormat' /dev/sda");
        yield return ("a quoted option", "sudo '-u' root format /dev/sda");
        yield return ("a double-quoted command", "\"delete\" flash:vlan.dat");
        yield return ("a backslash in the command", "sudo de\\lete flash:vlan.dat");
        yield return ("env -S attached", "env -S'format /dev/sda'");
        yield return ("env -S attached, unquoted", "env -Sformat /dev/sda");
        yield return ("env -S separate", "env -S \"format /dev/sda\"");
        yield return ("env --split-string=", "env --split-string=\"format /dev/sda\"");
        yield return ("env --split-string separate", "env --split-string 'format /dev/sda'");
        yield return ("env -iS", "env -iS'delete flash:vlan.dat'");
        yield return ("nested env -S", "env -S \"env -S 'sudo format /dev/sda'\"");
        yield return ("a pipe of both streams", "show version |& format /dev/sda");
    }

    private static IEnumerable<(string How, string[] Commands)> R6ContinuationsAcrossCommands()
    {
        yield return ("a trailing line feed", ["re\\\n", "boot"]);
        yield return ("a trailing CR LF", ["rel\\\r\n", "oad"]);
        yield return ("trailing mixed whitespace", ["show clock", "del\\ \t\r\n", "ete flash:vlan.dat"]);
        yield return ("a trailing no-break space", ["er\\\u00a0", "ase startup-config"]);
    }

    private static readonly string[] R6ReadControls =
    [
        "show version",
        "show logging 2>&1",
        "show interfaces | include up",
        "show run | include \"a b\"",
        "dir flash:/",
        "sudo cat /etc/hosts",
        "show ip route 198.51.100.0",
    ];

    [Fact]
    public void Ssh_policy_reads_round_six_spellings_as_destructive_and_keeps_reads()
    {
        var policy = RealSshPolicy();
        foreach (var (how, command) in R6Bypasses())
        {
            Assert.True(policy.Classify(command) == SshCommandPolicy.Destructive, how);
            Assert.False(policy.Evaluate([command]).Allowed, how);
        }
        foreach (var (how, commands) in R6ContinuationsAcrossCommands())
        {
            var decision = policy.Evaluate(commands);
            Assert.False(decision.Allowed, how);
            Assert.Contains(commands[^1], decision.Blocked);
        }
        foreach (var command in R6ReadControls)
            Assert.True(policy.Classify(command) == SshCommandPolicy.Read, command);
        Assert.True(policy.Evaluate(R6ReadControls).Allowed);
        // Allowed, not destructive: an ordinary command with a redirection, an env -S running a read, a background job.
        string[] allowed = ["2>&1 cat /etc/hosts", "env -S'cat /etc/hosts'", "sleep 1 & show clock", "command -v format"];
        foreach (var command in allowed) Assert.NotEqual(SshCommandPolicy.Destructive, policy.Classify(command));
        Assert.True(policy.Evaluate(allowed).Allowed);
        // Nested past the bound: not read to its end, so refused.
        var nested = string.Concat(Enumerable.Repeat("env -S ", 20)) + "cat";
        Assert.Equal(SshCommandPolicy.Destructive, policy.Classify(nested));

        // Linear: long quoted, ANSI-C and redirection runs are read in time.
        var sw = Stopwatch.StartNew();
        Assert.Equal(SshCommandPolicy.Destructive, policy.Classify(
            string.Concat(Enumerable.Repeat("2>&1 FOO=$'a\\' b' 'sudo' -p \"x y\" ", 5_000)) + "f'o'rmat /dev/sda"));
        Assert.NotEqual(SshCommandPolicy.Destructive, policy.Classify("echo $'" + new string('\\', 100_001)));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"took {sw.Elapsed}");
    }

    [Fact]
    public async Task Ssh_step_and_device_connect_refuse_round_six_spellings()
    {
        var cases = R6Bypasses().Select(b => (b.How, Commands: new[] { b.Command }))
            .Concat(R6ContinuationsAcrossCommands().Select(c => (c.How, c.Commands)));
        foreach (var (how, commands) in cases)
        {
            using var rig = new DeviceRig();
            var (handler, sshRunner) = rig.Ssh();
            var step = await handler.ExecuteAsync(Step("ssh", JsonSerializer.Serialize(new { device = "edge-1", commands })), default);
            Assert.False(step.Success, how);
            Assert.Equal(SshSnippetHandler.PolicyBlockedCode, step.ErrorCode);
            Assert.Equal(0, sshRunner.Calls);

            var (tool, connectRunner) = rig.DeviceConnect();
            var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { device = "edge-1", commands }), default);
            Assert.Equal(SshSnippetHandler.PolicyBlockedCode, result.GetProperty("error_code").GetString());
            Assert.Equal(0, connectRunner.Calls);
            Assert.Equal(0, rig.Protector.Decrypts);
        }

        // A continuation with a trailing CR LF from setup_commands into commands.
        using (var rig = new DeviceRig())
        {
            var (handler, sshRunner) = rig.Ssh();
            var step = await handler.ExecuteAsync(Step("ssh", JsonSerializer.Serialize(new
            {
                device = "edge-1", setup_commands = new[] { "rel\\\r\n" }, commands = new[] { "oad" },
            })), default);
            Assert.Equal(SshSnippetHandler.PolicyBlockedCode, step.ErrorCode);
            Assert.Equal(0, sshRunner.Calls);
        }

        using (var rig = new DeviceRig())
        {
            var (handler, sshRunner) = rig.Ssh();
            var step = await handler.ExecuteAsync(Step("ssh", JsonSerializer.Serialize(new { device = "edge-1", commands = R6ReadControls })), default);
            Assert.True(step.Success, step.Error);
            Assert.Equal(1, sshRunner.Calls);
            var (tool, connectRunner) = rig.DeviceConnect();
            var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { device = "edge-1", commands = R6ReadControls }), default);
            Assert.False(result.TryGetProperty("error_code", out _), result.GetRawText());
            Assert.Equal(1, connectRunner.Calls);
        }
    }

    [Theory]
    [InlineData("f'o'rmat", "format")]
    [InlineData("\"a b\"", "a b")]
    [InlineData("$'a\\' b'", "a' b")]
    [InlineData("$'\\x66\\157rmat'", "format")]
    [InlineData("$'\\u0066ormat'", "format")]
    [InlineData("de\\lete", "delete")]
    [InlineData("\"de\\\"l\"ete", "de\"lete")]
    [InlineData("$\"x\"y", "xy")]
    [InlineData("'open", "open")]
    public void Shell_words_are_unquoted_as_a_shell_passes_them(string word, string expected) =>
        Assert.Equal(expected, SshCommandPolicy.Unquote(word));

    // An ANSI-C \u or \U escape that names no Unicode scalar value (past U+10FFFF, a surrogate, or eight digits that
    // overflow a 32-bit integer) is never decoded into something else and never throws: the word cannot be read, so a
    // command in which it stands in command position, as an option or as an env -S payload is refused as destructive.
    // Valid escapes still decode, and an escape in an ordinary argument changes nothing.
    [Theory]
    [InlineData(@"$'\UFFFFFFFF'")]
    [InlineData(@"$'\U80000000'")]
    [InlineData(@"$'\U7FFFFFFF'")]
    [InlineData(@"$'\U00110000'")]
    [InlineData(@"$'\uD800'")]
    [InlineData(@"$'\uDFFF'")]
    [InlineData(@"$'\U0000DC00'")]
    [InlineData(@"f$'\UFFFFFFFF'ormat")]
    public void An_undecodable_unicode_escape_fails_closed_and_never_throws(string escape)
    {
        Assert.Null(SshCommandPolicy.Unquote(escape));
        var policy = RealSshPolicy();
        foreach (var command in new[]
                 {
                     escape + " /dev/sda",
                     "sudo " + escape + " /dev/sda",
                     "sudo -p " + escape + " format /dev/sda",
                     "env -S " + escape,
                     "env --split-string=" + escape,
                     "command " + escape + " format",
                     "show version; " + escape,
                 })
        {
            var classified = Record.Exception(() => policy.Classify(command));
            Assert.Null(classified);
            Assert.True(policy.Classify(command) == SshCommandPolicy.Destructive, command);
            var decision = policy.Evaluate([command, "show clock"]);
            Assert.False(decision.Allowed, command);
            Assert.Equal([command], decision.Blocked);
        }
        // In an ordinary argument, or as an option's argument (sudo's prompt), it is not read at all: it cannot change
        // which command runs, so the command stays what it is.
        Assert.Equal(SshCommandPolicy.Read, policy.Classify("show logging | include " + escape));
        Assert.NotEqual(SshCommandPolicy.Destructive, policy.Classify("sudo -p " + escape + " cat /etc/hosts"));
    }

    [Theory]
    [InlineData(@"$'\U0001F600'", "\U0001F600")]
    [InlineData(@"$'\U0010FFFF'", "\U0010FFFF")]
    [InlineData(@"$'�'", "�")]
    [InlineData(@"$'퟿'", "퟿")]
    [InlineData(@"$'\U66'ormat", "format")]
    [InlineData(@"$'\x66\U0000006Frmat'", "format")]
    public void A_valid_unicode_escape_still_decodes(string word, string expected) =>
        Assert.Equal(expected, SshCommandPolicy.Unquote(word));

    [Fact]
    public async Task Ssh_step_and_device_connect_refuse_an_undecodable_escape_without_throwing()
    {
        string[] commands = [@"$'\UFFFFFFFF' /dev/sda"];
        using var rig = new DeviceRig();
        var (handler, sshRunner) = rig.Ssh();
        var step = await handler.ExecuteAsync(Step("ssh", JsonSerializer.Serialize(new { device = "edge-1", commands })), default);
        Assert.Equal(SshSnippetHandler.PolicyBlockedCode, step.ErrorCode);
        Assert.Equal(0, sshRunner.Calls);
        var (tool, connectRunner) = rig.DeviceConnect();
        var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { device = "edge-1", commands }), default);
        Assert.Equal(SshSnippetHandler.PolicyBlockedCode, result.GetProperty("error_code").GetString());
        Assert.Equal(0, connectRunner.Calls);
    }

    // A quoted lookup option is the option it spells: "command '-v' format" looks format up and runs nothing, as the
    // unquoted form does; the forms that run their argument stay destructive whatever their quoting.
    [Fact]
    public void A_quoted_lookup_option_is_a_lookup()
    {
        var policy = RealSshPolicy();
        string[] lookups =
        [
            "command '-v' format", "command '-V' format", "command \"-v\" delete", "command \"-V\" erase", "command '-'v format",
            "command '-p'v format", "command $'-v' format", "sudo command '-v' format",
        ];
        foreach (var command in lookups)
        {
            Assert.NotEqual(SshCommandPolicy.Destructive, policy.Classify(command));
            Assert.True(policy.Evaluate([command]).Allowed, command);
        }
        foreach (var command in new[] { "command '-p' format /dev/sda", "command \"--\" format /dev/sda", "command '-x' delete flash:vlan.dat", "command 'format' /dev/sda" })
            Assert.True(policy.Classify(command) == SshCommandPolicy.Destructive, command);
    }

    // ═══ R6-SF3. a complete text just past the cap is marked as cut, never silently shortened ═══

    // A complete plain-text body longer than the text cap whose last character starts the request's material ("B" of
    // "Bearer …", or more of it): only complete occurrences are masked before the cap, so the cap cuts it and marks it;
    // nothing is trimmed off a body that was not cut. A body at or within the cap is shown whole, its ending included.
    [Theory]
    [InlineData(8_001, "B")]
    [InlineData(8_001, "Bear")]
    [InlineData(8_002, "Bearer NOC")]
    [InlineData(8_000, "B")]
    [InlineData(7_999, "Bearer")]
    public async Task Integration_action_marks_a_complete_text_past_the_cap_as_cut(int length, string ending)
    {
        string Body(string? _) => "status: " + string.Concat(Enumerable.Repeat("ordinary words ", length / 15 + 1))[..(length - 8 - ending.Length)] + ending;

        var run = await RunIntegrationActionAsync(Body, "text/plain");

        var body = Body(null);
        Assert.Equal(length, body.Length);
        var text = run.Result.Output.GetProperty("body").GetProperty("text").GetString()!;
        if (length <= IntegrationActionSnippetHandler.MaxTextChars)
        {
            Assert.Equal(body, text);
            return;
        }
        Assert.EndsWith(RestOperationExecutor.TruncatedMarker, text);
        var kept = text[..^RestOperationExecutor.TruncatedMarker.Length];
        Assert.True(body.StartsWith(kept, StringComparison.Ordinal), "the kept text is not a prefix of the body");
        Assert.InRange(kept.Length, IntegrationActionSnippetHandler.MaxTextChars - 20, IntegrationActionSnippetHandler.MaxTextChars);
    }

    // A body the cap genuinely cuts through an echo of the request's material (the upstream echoed part of it, so no
    // complete occurrence was there to mask): what the cut left of it is dropped, and the text is marked as cut.
    [Theory]
    [InlineData(10)]
    [InlineData(3)]
    [InlineData(1)]
    public async Task Integration_action_drops_a_partial_echo_the_cap_cuts_through(int insideCap)
    {
        var partial = "Bearer " + Canary[..12];
        string Body(string? _) =>
            new string('x', 10) + " " + string.Concat(Enumerable.Repeat("ordinary words ", 600))[..(IntegrationActionSnippetHandler.MaxTextChars - 11 - insideCap)]
            + partial + " and more ordinary words after it";
        Assert.Equal(IntegrationActionSnippetHandler.MaxTextChars - insideCap, Body(null).IndexOf(partial, StringComparison.Ordinal));

        var run = await RunIntegrationActionAsync(Body, "text/plain");

        var text = run.Result.Output.GetProperty("body").GetProperty("text").GetString()!;
        Assert.EndsWith(RestOperationExecutor.TruncatedMarker, text);
        var kept = text[..^RestOperationExecutor.TruncatedMarker.Length];
        Assert.False(kept.EndsWith(partial[..insideCap], StringComparison.Ordinal), $"the cut left '{partial[..insideCap]}'");
        AssertNoCanaryStart(text, "the cut text");
        Assert.InRange(kept.Length, IntegrationActionSnippetHandler.MaxTextChars - 40, IntegrationActionSnippetHandler.MaxTextChars - insideCap);
    }

    // ═══ R6-SF4. a base URL saved through the API keeps a "/" that ends its query ═══

    [Theory]
    [InlineData("https://203.0.113.62/v1/?next=/", "https://203.0.113.62/v1?next=/")]
    [InlineData("  https://203.0.113.62/v1//  ", "https://203.0.113.62/v1")]
    [InlineData("https://203.0.113.62/?a=/b/", "https://203.0.113.62?a=/b/")]
    [InlineData("https://203.0.113.62/v1#/frag/", "https://203.0.113.62/v1#/frag/")]
    [InlineData("https://203.0.113.62", "https://203.0.113.62")]
    public void An_integration_base_url_is_trimmed_in_its_path_only(string input, string expected) =>
        Assert.Equal(expected, IntegrationController.NormalizeBaseUrl(input));

    private static T Proxy<T>() where T : class => DispatchProxy.Create<T, Nothing>();

    // Created, then updated, through the controller; each time the stored base URL keeps its query's "/", and an
    // integration_action step on it sends the action's path after the base path with the query intact.
    [Fact]
    public async Task An_integration_saved_through_the_api_keeps_its_query_slash_to_execution()
    {
        await using var db = Kit.NewDb();
        var admin = new Kit.User(Guid.NewGuid(), "admin");
        IntegrationController Controller() => new(db, admin, Proxy<IIntegrationHealthChecker>(), null!, Proxy<IIntegrationCatalog>(),
            Kit.Audit(db, admin), Proxy<IIntegrationOAuthTokenService>());

        var made = await Controller().Post(new CreateIntegration
        {
            Name = "noca-query", Type = "generic", BaseUrl = "https://203.0.113.64/v1/?next=/", AuthConfig = "{\"method\":\"none\"}",
        }, default);
        var id = ((IntegrationResponse)((ObjectResult)made.Result!).Value!).IntegrationId;
        Assert.Equal("https://203.0.113.64/v1?next=/", (await db.Integrations.AsNoTracking().SingleAsync(i => i.IntegrationId == id)).BaseUrl);
        db.IntegrationActions.Add(new IntegrationAction
        {
            IntegrationActionId = Guid.NewGuid(), IntegrationId = id, OperationId = "get_status", Name = "get-status", Method = "GET",
            Path = "/status", ReadOnly = true,
        });
        await db.SaveChangesAsync();

        async Task<Uri> RunAsync()
        {
            var http = new EchoHttp();
            var user = new HardeningTestUser("admin");
            var protector = new Protector();
            var secrets = Resolver(db, protector, user, new CapturingTrace());
            var handler = new IntegrationActionSnippetHandler(db,
                new IntegrationAuthApplier(secrets, new RestRig.FixedOAuth(), db, protector, user, NullLogger<IntegrationAuthApplier>.Instance),
                secrets, new RedirectRefusalMappingTests.AllowAllGuard(), http, NullLogger<IntegrationActionSnippetHandler>.Instance);
            var result = await handler.ExecuteAsync(RedirectRefusalMappingTests.Request(Snippet.TypeIntegrationAction,
                new { integration = "noca-query", action = "get-status", query = new { limit = 5 } }), default);
            Assert.True(result.Success, result.Error);
            return http.LastRequestUri!;
        }

        var sent = await RunAsync();
        Assert.Equal("/v1/status", sent.AbsolutePath);
        Assert.Equal("next=/|limit=5", string.Join("|", QueryPairs(sent).Select(kv => $"{kv.Key}={kv.Value}")));

        db.ChangeTracker.Clear();
        await Controller().Update(id, new UpdateIntegration { BaseUrl = "https://203.0.113.65/v2//?back=/" }, default);
        db.ChangeTracker.Clear();
        Assert.Equal("https://203.0.113.65/v2?back=/", (await db.Integrations.AsNoTracking().SingleAsync(i => i.IntegrationId == id)).BaseUrl);
        sent = await RunAsync();
        Assert.Equal("/v2/status", sent.AbsolutePath);
        Assert.Equal("back=/|limit=5", string.Join("|", QueryPairs(sent).Select(kv => $"{kv.Key}={kv.Value}")));
    }
}
