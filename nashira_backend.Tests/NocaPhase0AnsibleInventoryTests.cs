using System.Diagnostics;
using System.Text;
using System.Text.Json;
using nashira_backend.Services.Worker.Handlers;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;
using static nashira_backend.Tests.NocaPhase0;
using Target = nashira_backend.Services.Worker.Handlers.AnsiblePlaybookSnippetHandler.Target;

namespace nashira_backend.Tests;

// The run's inventory hands each device's login to Ansible exactly as it is stored. Shell-style quoting in an INI
// inventory did not: Ansible's parser and templating turned `1_000` into 1000, `0x1234` into 4660, `None` into null,
// `'sample'` into sample and `a{{ 2 }}b` into a2b, and a line break broke the file. The inventory is now YAML, every
// value a double-quoted `!unsafe` scalar; what YAML cannot carry exactly is refused before anything starts.
public class NocaPhase0AnsibleInventoryTests
{
    // Strings YAML 1.1 or Jinja would otherwise reinterpret: numbers in every notation, nulls, booleans, sexagesimals,
    // dates, quotes, backslashes, flow and block indicators, comments, templates, INI `key=value`, and non-ASCII text.
    public static readonly string[] TrickyValues =
    [
        "1_000", "1e6", "0x1234", "0o17", "00123", "+1", "1:20", ".inf", ".nan", "2001-12-14",
        "None", "null", "~", "true", "yes", "off",
        "'sample'", "\"dq\"", "p'w d", "a\"b\\c", "back\\slash\\\\", "\\n", "\\u0041", "\\x41",
        "a{{ 2 }}b", "{% if x %}y{% endif %}", "{# c #}", "{{ lookup('env', 'HOME') }}",
        "#hash", "pw #not-a-comment", " lead and trail ", "key: value", "- dash", "[list]", "{map}", "&anchor",
        "*alias", "!tag", "%percent", "@at", "`tick`", "|", ">", "...", "---", "<<", "=",
        "ansible_host=203.0.113.9", "$HOME", "ünïcödé", U(0xA0) + "nbsp", "😀 emoji", "!unsafe \"x\"",
    ];

    // The fixture: one target per tricky value, alternating IPv4 and IPv6 documentation addresses. Each value is one
    // target's username and another's password (the list reversed), plus a target with no credential at all.
    private static (List<Target> Targets, Dictionary<string, (string? User, string? Password)> Expected) Fixture()
    {
        var targets = new List<Target>();
        var expected = new Dictionary<string, (string?, string?)>(StringComparer.Ordinal);
        for (var i = 0; i < TrickyValues.Length; i++)
        {
            var host = i % 2 == 0 ? $"198.51.100.{i + 1}" : $"2001:db8::{i + 1:x}";
            var user = TrickyValues[i];
            var password = TrickyValues[TrickyValues.Length - 1 - i];
            targets.Add(new Target(host, user, password));
            expected[host] = (user, password);
        }
        targets.Add(new Target("203.0.113.200", null, null));
        expected["203.0.113.200"] = (null, null);
        return (targets, expected);
    }

    // Parser level, on every host: each login value is a double-quoted scalar (never resolved to another type), tagged
    // `!unsafe` (never templated by Ansible), and its parsed value is the stored string exactly.
    [Fact]
    public void Inventory_values_round_trip_through_a_yaml_parser_as_quoted_never_templated_strings()
    {
        var (targets, expected) = Fixture();
        var inventory = AnsiblePlaybookSnippetHandler.Inventory(targets);

        var stream = new YamlStream();
        stream.Load(new StringReader(inventory));
        var root = (YamlMappingNode)Assert.Single(stream.Documents).RootNode;
        var group = (YamlMappingNode)Assert.Single(root.Children, kv => ((YamlScalarNode)kv.Key).Value == "targets").Value;
        var hosts = (YamlMappingNode)Assert.Single(group.Children).Value;
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal),
            hosts.Children.Keys.Select(k => ((YamlScalarNode)k).Value!).Order(StringComparer.Ordinal));

        foreach (var (key, value) in hosts.Children)
        {
            var hostKey = (YamlScalarNode)key;
            Assert.Equal(ScalarStyle.DoubleQuoted, hostKey.Style);
            var (user, password) = expected[hostKey.Value!];
            var vars = (YamlMappingNode)value;
            var parsed = vars.Children.ToDictionary(kv => ((YamlScalarNode)kv.Key).Value!, kv => (YamlScalarNode)kv.Value);
            Assert.Equal(new[] { "ansible_user", "ansible_password" }.Where((_, i) => (i == 0 ? user : password) is not null),
                parsed.Keys);
            foreach (var (name, want) in new[] { ("ansible_user", user), ("ansible_password", password) })
            {
                if (want is null) continue;
                var scalar = parsed[name];
                Assert.Equal(ScalarStyle.DoubleQuoted, scalar.Style);
                Assert.Equal("!unsafe", scalar.Tag.Value);
                Assert.Equal(want, scalar.Value);
            }
        }

        // For checking the same bytes against an Ansible installation outside the test host (see the test below).
        if (Environment.GetEnvironmentVariable("NOCA_ANSIBLE_ROUNDTRIP_EXPORT") is { Length: > 0 } export)
            WriteRoundTrip(export, inventory, expected).GetAwaiter().GetResult();
    }

    // Against Ansible itself, where it is installed: the inventory is read with the run's own ansible.cfg, each host's
    // variables are templated and resolved into the ssh and paramiko connection plugins' options as a task would
    // (TaskExecutor._set_connection_options), and the effective remote_user and password must be the stored strings.
    // Skipped, with the reason shown, where no Python with ansible-core is installed (the offline SDK image has none).
    // The connection plugins' options only: some of these usernames are then refused before any run by the OpenSSH
    // transport contract (IsSshUsernameSupported; the ssh -G check below), which this does not exercise.
    [RequiresAnsibleFact]
    public async Task Inventory_values_reach_ansible_s_connection_plugins_unchanged()
    {
        var (targets, expected) = Fixture();
        var dir = Path.Combine(Path.GetTempPath(), $"noca-ansible-roundtrip-{Guid.NewGuid():N}");
        try
        {
            await WriteRoundTrip(dir, AnsiblePlaybookSnippetHandler.Inventory(targets), expected);
            var (exit, stdout, stderr) = await RunRoundTripAsync(dir);
            Assert.True(exit == 0, $"ansible round trip failed: {stdout}\n{stderr}");
            using var report = JsonDocument.Parse(stdout);
            Assert.Equal(expected.Count, report.RootElement.GetProperty("hosts").GetInt32());
            Assert.Equal(0, report.RootElement.GetProperty("failures").GetArrayLength());
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    // ─── what YAML cannot carry exactly is refused, with a fixed message ───

    public static TheoryData<string> Unrepresentable() => new(
        "line\nbreak", "carriage\rreturn", "tab\tbed", "nul\0byte", "bell\u0007", "esc\u001b[0m", "del\u007f",
        "c1\u0085nel", "c1\u009f", "ls" + U(0x2028) + "sep", "ps" + U(0x2029) + "sep", "bom" + U(0xFEFF),
        "non" + U(0xFFFE) + "char", "non" + U(0xFFFF) + "char");

    [Theory]
    [MemberData(nameof(Unrepresentable))]
    public void Inventory_a_value_yaml_cannot_carry_exactly_is_refused_without_repeating_it(string value) =>
        AssertRefused(value);

    // Unpaired surrogates, built here: theory data would be serialised, and serialising turns them into U+FFFD.
    [Fact]
    public void Inventory_an_unpaired_surrogate_is_refused_without_repeating_it()
    {
        foreach (var value in new[] { "lone" + U(0xD800) + "high", "lone" + U(0xDC00) + "low", U(0xD83D),
                     U(0xDE00) + U(0xD83D) })
            AssertRefused(value);
    }

    private static void AssertRefused(string value)
    {
        Assert.False(AnsiblePlaybookSnippetHandler.IsInventoryRepresentable(value));
        foreach (var target in new[]
                 {
                     new Target(InScopeIp, value, "pw-ordinary"),
                     new Target(InScopeIp, "ops", value),
                 })
        {
            var refusal = AnsiblePlaybookSnippetHandler.InventoryRefusal([new Target("198.51.100.11", "ops", "fine"), target]);
            Assert.NotNull(refusal);
            Assert.Equal(AnsiblePlaybookSnippetHandler.CredentialNotRepresentableCode, refusal!.ErrorCode);
            // Fixed text: the same for every value and every field.
            Assert.DoesNotContain(value, refusal.Error, StringComparison.Ordinal);
            Assert.Equal(AnsiblePlaybookSnippetHandler.InventoryRefusal([new Target(InScopeIp, "ops", "\n")])!.Error,
                refusal.Error);
            // The inventory writer itself never emits one either.
            Assert.Throws<ArgumentException>(() => AnsiblePlaybookSnippetHandler.Inventory([target]));
        }
    }

    // The boundary from the other side: every tricky value, a surrogate pair, a no-break space and the last BMP
    // character before the refused non-characters are carried; nothing in the fixture is refused.
    [Fact]
    public void Inventory_printable_text_including_astral_characters_is_carried()
    {
        foreach (var value in TrickyValues.Concat(["😀", U(0xA0), U(0xA1), U(0xFFFD), U(0x7E), " "]))
            Assert.True(AnsiblePlaybookSnippetHandler.IsInventoryRepresentable(value), value);
        // Every fixture value as a password; as a username, those OpenSSH can carry (the rest are refused by the
        // transport contract, below, not by the inventory).
        Assert.Null(AnsiblePlaybookSnippetHandler.InventoryRefusal(Fixture().Targets
            .Select(t => t with { Username = t.Username is { } u && AnsiblePlaybookSnippetHandler.IsSshUsernameSupported(u) ? u : "ops" })
            .ToList()));
    }

    // ─── the username must survive OpenSSH too: the ssh plugin hands it over as `-o User="<username>"` (round 5, S1) ───

    // What OpenSSH carries faithfully through `-o User="…"`: verified with `ssh -G` (below) on OpenSSH 8.9p1 and 9.6p1.
    public static readonly string[] SshCarriedUsernames =
    [
        "admin", "None", "1_000", "netops.ro", "a_b-c", "user@example.test", "a#b", "a=b", "a,b", "a:b", "a/b", "a+b",
        "a~b", "a!b", "a?b", "a*b", "[list]", "a^b", "ünïcödé", "用户", "a😀b", "x-", "a-b",
    ];

    // What OpenSSH refuses ("remote username contains invalid characters", "invalid quotes") or changes ("dq" loses its
    // quotes); with `%` (token expansion) and whitespace (a space before '-' is refused; none is portable), refused here.
    public static readonly string[] SshUnfaithfulUsernames =
    [
        "'sample'", "\"dq\"", "a\"b\\c", "a\\b", "DOMAIN\\user", "back\\", "-dash", "a -b", "a'b", "a`b", "a;b", "a&b",
        "a<b", "a>b", "a|b", "a(b", "a)b", "a{b", "a}b", "a$b", "$HOME", "`tick`",
    ];

    public static TheoryData<string> RefusedUsernames()
    {
        var data = new TheoryData<string>();
        foreach (var u in SshUnfaithfulUsernames.Concat(["a%b", "%u", "a b", " lead", "trail ", "a" + U(0xA0) + "b"])) data.Add(u);
        return data;
    }

    [Theory]
    [MemberData(nameof(RefusedUsernames))]
    public void A_username_openssh_cannot_carry_is_refused_with_a_fixed_message(string username)
    {
        Assert.True(AnsiblePlaybookSnippetHandler.IsInventoryRepresentable(username));
        Assert.False(AnsiblePlaybookSnippetHandler.IsSshUsernameSupported(username));

        var refusal = AnsiblePlaybookSnippetHandler.InventoryRefusal(
            [new Target("198.51.100.11", "ops", "fine"), new Target(InScopeIp, username, "pw-ordinary")]);

        Assert.NotNull(refusal);
        Assert.Equal(AnsiblePlaybookSnippetHandler.CredentialNotRepresentableCode, refusal!.ErrorCode);
        Assert.DoesNotContain("pw-ordinary", refusal.Error, StringComparison.Ordinal);
        // Fixed text, the same for every username.
        Assert.Equal(AnsiblePlaybookSnippetHandler.InventoryRefusal([new Target(InScopeIp, "-x", null)])!.Error, refusal.Error);
        // The same password is not refused: the contract is the username's.
        Assert.Null(AnsiblePlaybookSnippetHandler.InventoryRefusal([new Target(InScopeIp, "ops", username)]));
    }

    [Fact]
    public void A_username_openssh_carries_is_accepted()
    {
        foreach (var username in SshCarriedUsernames)
        {
            Assert.True(AnsiblePlaybookSnippetHandler.IsSshUsernameSupported(username), username);
            Assert.Null(AnsiblePlaybookSnippetHandler.InventoryRefusal([new Target(InScopeIp, username, "pw-ordinary")]));
        }
        // No username at all (or a blank one, which the inventory leaves out): nothing for OpenSSH to carry.
        Assert.Null(AnsiblePlaybookSnippetHandler.InventoryRefusal([new Target(InScopeIp, null, "pw"), new Target("198.51.100.11", " ", "pw")]));
    }

    // OpenSSH's own reading, offline: `ssh -F /dev/null -G -o User="<username>" <TEST-NET address>` prints the
    // configuration it would use without connecting. Each accepted username comes back exactly; each one the
    // contract refuses because OpenSSH cannot carry it is refused or changed by ssh as well (the negative control that
    // shows the probe can tell). Set NOCA_SSH_BINARY to use an ssh not on PATH.
    [RequiresSshFact]
    public async Task Ssh_reads_every_accepted_username_back_exactly_and_no_refused_one()
    {
        foreach (var username in SshCarriedUsernames)
        {
            var (exit, user, stderr) = await SshUserAsync(username);
            Assert.True(exit == 0 && user == username, $"ssh read [{username}] as [{user}] (exit {exit}): {stderr}");
        }
        foreach (var username in SshUnfaithfulUsernames)
        {
            var (exit, user, _) = await SshUserAsync(username);
            Assert.False(exit == 0 && user == username, $"ssh carried [{username}]; the contract need not refuse it");
            Assert.False(AnsiblePlaybookSnippetHandler.IsSshUsernameSupported(username), username);
        }
    }

    private static async Task<(int Exit, string? User, string Stderr)> SshUserAsync(string username)
    {
        var psi = new ProcessStartInfo(RequiresSshFactAttribute.Ssh!)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
        };
        // Exactly the argument Ansible's ssh connection plugin builds (b'User="%s"').
        foreach (var a in new[] { "-F", "/dev/null", "-G", "-o", $"User=\"{username}\"", "192.0.2.1" }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await p.WaitForExitAsync(timeout.Token);
        var user = (await stdout).Split('\n').FirstOrDefault(l => l.StartsWith("user ", StringComparison.Ordinal))?["user ".Length..];
        return (p.ExitCode, user, await stderr);
    }

    // End to end: a stored username OpenSSH cannot carry never reaches a host-key scan, a file or the play.
    [NocaLinuxTheory]
    [InlineData("'sample'")]
    [InlineData("DOMAIN\\ops")]
    [InlineData("-oProxyCommand=x")]
    public async Task Ansible_on_linux_a_username_openssh_cannot_carry_is_refused_before_anything_starts(string username)
    {
        var key = NewHostKey();
        using var rig = new DeviceRig(edgePin: key.Fingerprint, scopedUsername: username);
        using var play = new NocaPhase0RegressionTests.AnsibleStub();
        play.Playbook($"echo run >> \"{play.Stubs.PathOf("invocations")}\"");
        var scanner = new FixedScanner([key]);

        var step = await play.Handler(rig, scanner).ExecuteAsync(play.Step("""{"hosts":["edge-1"]}"""), default);

        Assert.False(step.Success);
        Assert.Equal(AnsiblePlaybookSnippetHandler.CredentialNotRepresentableCode, step.ErrorCode);
        Assert.Equal(0, scanner.Scans);
        Assert.Empty(play.Stubs.Lines("invocations"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(play.TempRoot));
        Assert.DoesNotContain(username, step.Error, StringComparison.Ordinal);
        AssertNoCanary(step.Error, "the step error");
        AssertNoCanary(rig.Logs.All(), "the logs");
        Assert.DoesNotContain(username, rig.Logs.All(), StringComparison.Ordinal);
        Assert.Contains("workflow.ansible." + AnsiblePlaybookSnippetHandler.CredentialNotRepresentableCode, rig.Logs.All());
    }

    // End to end: a device whose stored password or username has a line break never reaches a host-key scan, a file or
    // the play, and the step's error and the logs carry the fixed code only.
    [NocaLinuxTheory]
    [InlineData("noca-user", Canary + "\nansible_host: 203.0.113.9")]
    [InlineData("noca\ruser", Canary)]
    public async Task Ansible_on_linux_an_unrepresentable_login_is_refused_before_anything_starts(string username, string password)
    {
        var key = NewHostKey();
        using var rig = new DeviceRig(edgePin: key.Fingerprint, scopedPassword: password, scopedUsername: username);
        using var play = new NocaPhase0RegressionTests.AnsibleStub();
        play.Playbook($"echo run >> \"{play.Stubs.PathOf("invocations")}\"");
        var scanner = new FixedScanner([key]);

        var step = await play.Handler(rig, scanner).ExecuteAsync(play.Step("""{"hosts":["edge-1"]}"""), default);

        Assert.False(step.Success);
        Assert.Equal(AnsiblePlaybookSnippetHandler.CredentialNotRepresentableCode, step.ErrorCode);
        Assert.Equal(0, scanner.Scans);
        Assert.Empty(play.Stubs.Lines("invocations"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(play.TempRoot));
        AssertNoCanary(step.Error, "the step error");
        AssertNoCanary(rig.Logs.All(), "the logs");
        Assert.DoesNotContain("noca\ruser", step.Error, StringComparison.Ordinal);
        Assert.Contains("workflow.ansible." + AnsiblePlaybookSnippetHandler.CredentialNotRepresentableCode, rig.Logs.All());
    }

    // ─── a failed removal of the run's directory is reported, unlike a clean one and unlike a retention ───

    [NocaLinuxFact]
    public async Task Ansible_on_linux_a_temp_dir_that_cannot_be_removed_is_reported_without_its_contents()
    {
        var key = NewHostKey();
        using var rig = new DeviceRig(edgePin: key.Fingerprint);
        using var play = new NocaPhase0RegressionTests.AnsibleStub();
        play.Playbook($"""
            echo "PLAY RECAP ***"
            echo "{InScopeIp}              : ok=1    changed=0    unreachable=0    failed=0"
            """);
        var attempts = new List<string>();

        var step = await play.Handler(rig, new FixedScanner([key]),
                deleteDirectory: dir =>
                {
                    attempts.Add(dir);
                    throw new IOException($"simulated failure removing {dir}");
                })
            .ExecuteAsync(play.Step("""{"hosts":["edge-1"]}"""), default);

        // The play's result stands; the leftover directory is the diagnostic's subject.
        Assert.True(step.Success, step.Error);
        var dir = Assert.Single(attempts);
        var kept = Assert.Single(Directory.GetDirectories(play.TempRoot));
        Assert.Equal(dir, kept);
        var logs = rig.Logs.All();
        Assert.Contains($"workflow.ansible.temp_cleanup_failed temp_dir={dir} error=IOException", logs);
        Assert.DoesNotContain("simulated failure", logs);
        Assert.DoesNotContain("workflow.ansible.child_still_running", logs);
        Assert.DoesNotContain("workflow.ansible.kill_incomplete", logs);
        AssertNoCanary(logs, "the logs");
        // The inventory is still there (that is why it is reported); remove it for the test.
        Assert.True(File.Exists(Path.Combine(dir, "inventory.yml")));
        Directory.Delete(dir, recursive: true);
    }

    // One UTF-16 code unit, by number (kept out of string literals so no editor or tool normalises it).
    private static string U(int code) => ((char)code).ToString();

    // ─── the real-parser round trip ───

    private static async Task WriteRoundTrip(string dir, string inventory,
        Dictionary<string, (string? User, string? Password)> expected)
    {
        AnsiblePlaybookSnippetHandler.CreatePrivateDirectory(dir);
        // The run's own ansible.cfg: the yaml inventory plugin alone, an unparsed inventory a failure.
        var layout = await AnsiblePlaybookSnippetHandler.PrepareRunDirectoryAsync(dir, "", default);
        Assert.Equal(Path.Combine(dir, "ansible.cfg"), layout.ConfigFile);
        await AnsiblePlaybookSnippetHandler.WritePrivateFileAsync(Path.Combine(dir, "inventory.yml"), inventory, default);
        var json = JsonSerializer.Serialize(expected.ToDictionary(kv => kv.Key,
            kv => new Dictionary<string, string?> { ["user"] = kv.Value.User, ["password"] = kv.Value.Password }));
        await File.WriteAllTextAsync(Path.Combine(dir, "expected.json"), json, new UTF8Encoding(false));
        await File.WriteAllTextAsync(Path.Combine(dir, "roundtrip.py"), RoundTripScript, new UTF8Encoding(false));
    }

    private static async Task<(int Exit, string Stdout, string Stderr)> RunRoundTripAsync(string dir)
    {
        var psi = new ProcessStartInfo(RequiresAnsibleFactAttribute.Python!)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = dir,
        };
        foreach (var a in new[] { "-I", Path.Combine(dir, "roundtrip.py"), Path.Combine(dir, "inventory.yml"),
                     Path.Combine(dir, "expected.json") })
            psi.ArgumentList.Add(a);
        psi.Environment["ANSIBLE_CONFIG"] = Path.Combine(dir, "ansible.cfg");
        psi.Environment["HOME"] = Path.Combine(dir, "home");
        psi.Environment["ANSIBLE_LOCAL_TEMP"] = Path.Combine(dir, "tmp", "ansible-local");
        psi.Environment["LANG"] = "C.UTF-8";
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await p.WaitForExitAsync(timeout.Token);
        return (p.ExitCode, await stdout, await stderr);
    }

    // Reads the inventory with Ansible's own inventory manager and resolves each host's connection options the way a
    // task does; prints {"hosts": N, "failures": [...]} and exits non-zero on any difference.
    internal const string RoundTripScript = """
        import json, sys
        from ansible import context
        from ansible.module_utils.common.collections import ImmutableDict
        context.CLIARGS = ImmutableDict(connection='ssh', check=False, diff=False, verbosity=0)
        from ansible import constants as C
        from ansible.parsing.dataloader import DataLoader
        from ansible.inventory.manager import InventoryManager
        from ansible.vars.manager import VariableManager
        from ansible.template import Templar
        from ansible.plugins.loader import connection_loader
        from ansible.playbook.play_context import PlayContext

        inventory_path, expected_path = sys.argv[1], sys.argv[2]
        with open(expected_path, encoding='utf-8') as f:
            expected = json.load(f)
        loader = DataLoader()
        inventory = InventoryManager(loader=loader, sources=[inventory_path], parse=True)
        variables = VariableManager(loader=loader, inventory=inventory)
        failures = []
        hosts = {h.name: h for h in inventory.get_hosts('targets')}
        if sorted(hosts) != sorted(expected):
            failures.append('host set differs: %r vs %r' % (sorted(hosts), sorted(expected)))
        for name, want in expected.items():
            host = hosts.get(name)
            if host is None:
                continue
            hv = variables.get_vars(host=host)
            templar = Templar(loader=loader, variables=hv)
            for plugin in ('ssh', 'paramiko'):
                conn = connection_loader.get(plugin, PlayContext(), '/dev/null')
                option_vars = C.config.get_plugin_vars('connection', conn._load_name)
                if not option_vars:
                    failures.append('%s: no option variables' % plugin)
                    continue
                try:
                    options = {k: templar.template(hv[k]) for k in option_vars if k in hv}
                    conn.set_options(var_options=options)
                except Exception as e:
                    failures.append('%s %s: %s' % (name, plugin, type(e).__name__))
                    continue
                for opt, key in (('remote_user', 'user'), ('password', 'password')):
                    got = conn.get_option(opt)
                    w = want.get(key)
                    if w is None:
                        if key == 'password' and got is not None:
                            failures.append('%s %s %s: expected none, got %s' % (name, plugin, opt, type(got).__name__))
                        continue
                    if not isinstance(got, str):
                        failures.append('%s %s %s: type %s' % (name, plugin, opt, type(got).__name__))
                    elif str(got) != w:
                        failures.append('%s %s %s: %r != %r' % (name, plugin, opt, str(got), w))
        print(json.dumps({'hosts': len(hosts), 'failures': failures}))
        sys.exit(1 if failures else 0)
        """;
}

// A test that needs a Python interpreter with ansible-core importable. Without one it is reported as skipped, with
// the reason, instead of returning early and counting as a pass.
[AttributeUsage(AttributeTargets.Method)]
internal sealed class RequiresAnsibleFactAttribute : FactAttribute
{
    internal static readonly string? Python = FindAnsiblePython();

    public RequiresAnsibleFactAttribute()
    {
        if (Python is null)
            Skip = "No Python interpreter with ansible-core (import ansible) was found on this host.";
    }

    private static string? FindAnsiblePython()
    {
        foreach (var exe in new[] { "python3", "python" })
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo(exe)
                {
                    ArgumentList = { "-I", "-c", "import ansible.inventory.manager" },
                    RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
                });
                if (p is null) continue;
                if (!p.WaitForExit(30_000)) { try { p.Kill(); } catch (InvalidOperationException) { } continue; }
                if (p.ExitCode == 0) return exe;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // Not installed.
            }
        }
        return null;
    }
}

// A test that needs an OpenSSH client (`ssh`, or the one NOCA_SSH_BINARY names) to evaluate a configuration offline.
// Without one it is reported as skipped, with the reason.
[AttributeUsage(AttributeTargets.Method)]
internal sealed class RequiresSshFactAttribute : FactAttribute
{
    internal static readonly string? Ssh = FindSsh();

    public RequiresSshFactAttribute()
    {
        if (Ssh is null)
            Skip = "No OpenSSH client (ssh on PATH, or NOCA_SSH_BINARY) was found on this host.";
    }

    private static string? FindSsh()
    {
        foreach (var exe in new[] { Environment.GetEnvironmentVariable("NOCA_SSH_BINARY"), "ssh" })
        {
            if (string.IsNullOrWhiteSpace(exe)) continue;
            try
            {
                using var p = Process.Start(new ProcessStartInfo(exe)
                {
                    ArgumentList = { "-V" }, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
                });
                if (p is null) continue;
                if (!p.WaitForExit(30_000)) { try { p.Kill(); } catch (InvalidOperationException) { } continue; }
                if (p.ExitCode == 0) return exe;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // Not installed.
            }
        }
        return null;
    }
}
