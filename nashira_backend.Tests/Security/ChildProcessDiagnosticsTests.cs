using Microsoft.Extensions.Configuration;
using nashira_backend.BackgroundServices;
using nashira_backend.Services.Ai.Secrets;
using nashira_backend.Services.Ssh;
using nashira_backend.Services.Worker;
using nashira_backend.Services.Worker.Python;
using static nashira_backend.Tests.NocaPhase0;

namespace nashira_backend.Tests.Security;

// What reaches users, stored rows and logs from a child process that failed: never raw runner stderr, tracebacks,
// environment dumps or credentials, and never more than a bounded amount of text.
public class ChildProcessDiagnosticsTests
{
    private const string Sentinel = "child-diag-sentinel-41b7";
    // Synthetic, low-entropy values (secret scanners must not mistake them for real keys), unique within this test.
    private const string Password = "diagpassdiagpass";
    private const string Secret = "diagsecretdiagsecret";

    private static async Task<(SshRunOutcome Outcome, string Logs)> RunStubRunnerAsync(
        string body, SshRunRequest? request = null, FakeEnvironments? environments = null)
    {
        using var stubs = new StubDir();
        var runner = stubs.Script("runner.sh", body);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Python:Executable"] = "/bin/sh",
            ["Python:SshRunnerPath"] = runner,
        }).Build();
        var logs = new CapturingLoggerProvider();
        if (environments is not null)
            environments.Fallback = new ResolvedPythonEnvironment(Guid.NewGuid(), "diag-fallback", stubs.Root, "/bin/sh", stubs.Root);
        var outcome = await new SshCommandRunner(config, logs.For<SshCommandRunner>(), environments).RunAsync(
            request ?? new SshRunRequest
            {
                Host = "192.0.2.10", Username = "u", Password = Password, Commands = ["show version"], TimeoutSeconds = 5,
            }, default);
        return (outcome, logs.All());
    }

    // ─── SSH runner ───

    [NocaLinuxFact]
    public async Task Ssh_runner_failure_never_returns_its_stderr_or_traceback()
    {
        var (outcome, logs) = await RunStubRunnerAsync($"""
            cat > /dev/null
            echo "Traceback (most recent call last):" >&2
            echo '  File "/usr/local/lib/nashira_python/nashira_ssh_runner.py", line 1, in <module>' >&2
            echo "RuntimeError: {Sentinel} while logging in with {Password}" >&2
            exit 99
            """);

        Assert.False(outcome.Ok);
        Assert.Equal("runner_exception", outcome.ErrorKind);
        Assert.Equal(99, outcome.ExitCode);
        Assert.Equal("SSH runner failed (runner_exception, exit 99)", outcome.Error);
        Assert.Null(outcome.SshEnvFallbackError);

        // Logged server side: a fixed class only, never any of the text.
        Assert.Contains("stderr_class=traceback:RuntimeError", logs);
        Assert.DoesNotContain(Sentinel, logs);
        Assert.DoesNotContain(Password, logs);
        Assert.DoesNotContain("Traceback (most recent call last)", logs);
        Assert.DoesNotContain("nashira_ssh_runner.py\", line", logs);
    }

    [NocaLinuxFact]
    public async Task Ssh_runner_logs_only_a_stderr_class_and_never_an_environment_dump()
    {
        var (outcome, logs) = await RunStubRunnerAsync($$"""
            cat > /dev/null
            echo "Jwt__Key={{Secret}}" >&2
            echo "ConnectionStrings__DefaultConnection=Host=db;Password={{Secret}}" >&2
            echo '{"password": "{{Secret}}"}' >&2
            echo "connect failed: environ({'Jwt__Key': '{{Secret}}', 'HOME': '/home/app'})" >&2
            exit 5
            """);

        Assert.Equal(SshCommandRunner.ExitMessage("connect_failed", 5), outcome.Error);
        Assert.Contains("stderr_class=connect_failed", logs);
        Assert.DoesNotContain(Secret, logs);
        Assert.DoesNotContain("Jwt__Key", logs);
        Assert.DoesNotContain("environ(", logs);
    }

    [NocaLinuxFact]
    public async Task Ssh_runner_stderr_split_by_escape_codes_is_classified_and_never_logged()
    {
        // The password arrives with an escape sequence in the middle: the stderr is classified (escape codes stripped
        // first) and never logged, so no piece of it reaches the log either way.
        var (_, logs) = await RunStubRunnerAsync("""
            cat > /dev/null
            printf 'authentication failed: tried diagpass\033[0mdiagpass and \033[31mdiag\033[0mpassdiagpass\n' >&2
            exit 2
            """);

        Assert.Contains("stderr_class=authentication_failed", logs);
        Assert.DoesNotContain("diagpass", logs);
        Assert.DoesNotContain("passdiag", logs);
    }

    [NocaLinuxFact]
    public async Task Ssh_runner_stderr_is_withheld_from_the_log_when_a_credential_is_too_short_to_mask()
    {
        var (outcome, logs) = await RunStubRunnerAsync($"""
            cat > /dev/null
            echo "authentication failed: password xy rejected {Sentinel}" >&2
            exit 2
            """, new SshRunRequest
        {
            Host = "192.0.2.10", Username = "u", Password = "xy", Commands = ["show version"], TimeoutSeconds = 5,
        });

        Assert.Equal("auth_failed", outcome.ErrorKind);
        Assert.Contains("stderr_class=authentication_failed", logs);
        Assert.DoesNotContain(Sentinel, logs);
        Assert.DoesNotContain("password xy", logs);
    }

    [NocaLinuxFact]
    public async Task Ssh_runner_fallback_reason_from_a_command_error_is_fixed()
    {
        // The runner itself succeeds; one command reports the incompatibility with device text attached.
        var body = $$"""
            cat > /dev/null
            printf '%s\n' '{"results":[{"command":"show version","ok":false,"error":"Incompatible ssh peer (no acceptable host key) {{Sentinel}} {{Password}}"}]}'
            exit 0
            """;
        var (outcome, logs) = await RunStubRunnerAsync(body, environments: new FakeEnvironments());

        Assert.True(outcome.SshEnvFallback);
        Assert.Equal(SshCommandRunner.IncompatibleCommandReason, outcome.SshEnvFallbackError);
        Assert.Contains("ssh.runner.env_fallback", logs);
        Assert.DoesNotContain(Sentinel, logs);
        Assert.DoesNotContain(Password, logs);
    }

    [NocaLinuxFact]
    public async Task Ssh_runner_logs_no_stderr_text_however_long()
    {
        var (outcome, logs) = await RunStubRunnerAsync("""
            cat > /dev/null
            i=0
            while [ $i -lt 3000 ]; do echo "connect failed: padding line padding line padding line $i" >&2; i=$((i+1)); done
            exit 5
            """);

        Assert.Equal("connect_failed", outcome.ErrorKind);
        Assert.Contains("stderr_class=connect_failed", logs);
        Assert.DoesNotContain("padding line", logs);
        Assert.True(logs.Length < 1024, $"log was {logs.Length} chars");
    }

    [NocaLinuxFact]
    public async Task Ssh_runner_never_logs_a_sensitive_final_assignment()
    {
        var (outcome, logs) = await RunStubRunnerAsync($"""
            cat > /dev/null
            echo "connect failed: see below" >&2
            echo "NASHIRA_TEST_SECRET={Sentinel}" >&2
            exit 5
            """);

        Assert.Equal("connect_failed", outcome.ErrorKind);
        Assert.Contains("stderr_class=other", logs);
        Assert.DoesNotContain(Sentinel, logs);
        Assert.DoesNotContain("NASHIRA_TEST_SECRET", logs);
    }

    [NocaLinuxFact]
    public async Task Ssh_runner_class_never_carries_a_credential_from_the_exception_type_position()
    {
        // A traceback whose "exception type" is the session's password: not on the allowlist, so "other".
        var (_, logs) = await RunStubRunnerAsync($"""
            cat > /dev/null
            echo "Traceback (most recent call last):" >&2
            echo '  File "x.py", line 1' >&2
            echo "{Password}: boom" >&2
            exit 99
            """);
        Assert.Contains("stderr_class=traceback:other", logs);
        Assert.DoesNotContain(Password, logs);

        // An allowlisted type that equals a credential is withheld too.
        var (_, typed) = await RunStubRunnerAsync("""
            cat > /dev/null
            echo "Traceback (most recent call last):" >&2
            echo "ValueError: boom" >&2
            exit 99
            """, new SshRunRequest
        {
            Host = "192.0.2.10", Username = "u", Password = "ValueError", Commands = ["show version"], TimeoutSeconds = 5,
        });
        Assert.Contains("stderr_class=traceback:other", typed);
        Assert.DoesNotContain("ValueError", typed);

        // While a credential is too short to mask, no type is named at all.
        var (_, shortCredential) = await RunStubRunnerAsync("""
            cat > /dev/null
            echo "Traceback (most recent call last):" >&2
            echo "xy: RuntimeError" >&2
            echo "RuntimeError: xy" >&2
            exit 99
            """, new SshRunRequest
        {
            Host = "192.0.2.10", Username = "u", Password = "xy", Commands = ["show version"], TimeoutSeconds = 5,
        });
        Assert.Contains("stderr_class=traceback:other", shortCredential);
        Assert.DoesNotContain("RuntimeError", shortCredential);
    }

    [Fact]
    public void Stderr_classes_come_from_a_fixed_set()
    {
        Assert.Equal("empty", SshCommandRunner.ClassifyStderr(""));
        Assert.Equal("incompatible_host_key", SshCommandRunner.ClassifyStderr("connect failed: Incompatible ssh peer"));
        Assert.Equal("traceback:paramiko.ssh_exception.SSHException", SshCommandRunner.ClassifyStderr(
            "Traceback (most recent call last):\n  File \"x\"\nparamiko.ssh_exception.SSHException: " + Sentinel));
        Assert.Equal("traceback:other", SshCommandRunner.ClassifyStderr(
            "Traceback (most recent call last):\n  File \"x\"\n" + Sentinel + ": boom"));
        Assert.Equal("other", SshCommandRunner.ClassifyStderr(Sentinel));
        Assert.Equal("empty_stdin", SshCommandRunner.ClassifyStderr("empty stdin"));
    }

    [NocaLinuxFact]
    public async Task Ssh_runner_oversized_stdout_is_refused_as_bad_output()
    {
        var (outcome, _) = await RunStubRunnerAsync($$"""
            cat > /dev/null
            head -c {{SshCommandRunner.MaxStdoutChars + 4096}} /dev/zero | tr '\0' 'a'
            exit 0
            """);

        Assert.False(outcome.Ok);
        Assert.Equal("bad_output", outcome.ErrorKind);
        Assert.DoesNotContain("aaaa", outcome.Error);
    }

    [NocaLinuxFact]
    public async Task Ssh_runner_oversized_valid_json_is_refused_and_output_at_the_limit_is_parsed()
    {
        // Valid JSON one character over the bound: refused as too large, not parsed.
        var prefix = """{"results":[{"command":"x","ok":true,"output":" """.TrimEnd();
        const string suffix = "\"}]}";
        var fill = SshCommandRunner.MaxStdoutChars - prefix.Length - suffix.Length;
        string Script(int n) => $$"""
            cat > /dev/null
            printf '%s' '{{prefix}}'
            head -c {{n}} /dev/zero | tr '\0' 'a'
            printf '%s' '{{suffix}}'
            exit 0
            """;

        var (over, _) = await RunStubRunnerAsync(Script(fill + 1));
        Assert.Equal("bad_output", over.ErrorKind);
        Assert.Equal("runner output exceeded the size limit", over.Error);

        // Exactly at the bound: kept whole and parsed.
        var (exact, _) = await RunStubRunnerAsync(Script(fill));
        Assert.True(exact.Ok, exact.Error);
        Assert.Equal(fill, exact.Result!.Results[0].Output!.Length);
    }

    [NocaLinuxFact]
    public async Task Ssh_runner_drains_both_streams_while_it_writes_a_large_request()
    {
        // The runner fills stderr (past any pipe buffer) and stdout before it reads its (large) request: with the
        // readers started only after the request was written, both sides would block until the deadline.
        var (outcome, _) = await RunStubRunnerAsync("""
            head -c 300000 /dev/zero | tr '\0' 'e' >&2
            head -c 300000 /dev/zero | tr '\0' ' '
            cat > /dev/null
            printf '%s\n' '{"results":[{"command":"show version","ok":true,"output":"ok"}]}'
            exit 0
            """, new SshRunRequest
        {
            Host = "192.0.2.10", Username = "u", Password = Password, TimeoutSeconds = 5,
            Commands = Enumerable.Repeat(new string('c', 1000), 2000).ToList(),
        });

        Assert.True(outcome.Ok, outcome.Error);
        Assert.Equal("ok", outcome.Result!.Results[0].Output);
    }

    // ─── pip and uv stored errors ───

    [Theory]
    [InlineData("ERROR: Could not find a version that satisfies the requirement foo==9.9\nERROR: No matching distribution found for foo==9.9", "no matching distribution")]
    [InlineData("  × No solution found when resolving dependencies:\n  ╰─▶ Because foo==1.0 depends on bar>2 ...", "dependency resolution failed")]
    [InlineData("ERROR: Cannot install foo and bar because these package versions have conflicting dependencies.", "dependency resolution failed")]
    [InlineData("error: Failed to fetch: `https://idx.invalid/simple/foo/`\n  Caused by: dns error", "network or package index unreachable")]
    [InlineData("WARNING: Retrying ... NewConnectionError ... Max retries exceeded with url: /simple/foo/", "network or package index unreachable")]
    [InlineData("ERROR: Could not install: SSLError(SSLCertVerificationError(1, '[SSL: CERTIFICATE_VERIFY_FAILED]'))", "TLS certificate verification failed")]
    // pip follows a failed index fetch with its resolution summary: the cause is reported, not the summary.
    [InlineData("WARNING: Retrying ... SSLError(SSLCertVerificationError(1, '[SSL: CERTIFICATE_VERIFY_FAILED] certificate verify failed'))\nERROR: Could not find a version that satisfies the requirement foo==9.9 (from versions: none)\nERROR: No matching distribution found for foo==9.9", "TLS certificate verification failed")]
    [InlineData("WARNING: Retrying ... NewConnectionError('Failed to establish a new connection: [Errno 111] Connection refused')\nERROR: Could not find a version that satisfies the requirement foo==9.9 (from versions: none)\nERROR: No matching distribution found for foo==9.9", "network or package index unreachable")]
    [InlineData("ERROR: THESE PACKAGES DO NOT MATCH THE HASHES FROM THE REQUIREMENTS FILE.", "hash mismatch")]
    [InlineData("error: subprocess-exited-with-error\n  Failed building wheel for foo", "package build failed")]
    [InlineData("error: No interpreter found for Python 3.99 in managed installations", "Python interpreter not found")]
    [InlineData("ERROR: Could not install packages due to an OSError: [Errno 13] Permission denied: '/app/pyenv/site/foo'", "permission denied")]
    [InlineData("OSError: [Errno 28] No space left on device", "no space left on device")]
    [InlineData("timed out after 300s", "timed out")]
    [InlineData("could not start pip3", "could not start")]
    [InlineData("something nobody anticipated", "unrecognized failure")]
    [InlineData("", "unrecognized failure")]
    public void Pip_and_uv_failures_are_stored_as_fixed_classifications(string stderr, string expected)
    {
        Assert.Equal($"pip install failed (exit 1): {expected}", PythonPackageProvisionerHostedService.InstallFailure(1, "", stderr));
        Assert.Equal($"uv pip install failed (exit 2): {expected}",
            PythonEnvironmentBuilderHostedService.BuildFailure("uv pip install", 2, "", stderr));
        // stdout is classified when stderr says nothing.
        Assert.Equal($"pip install failed (exit 3): {expected}", PythonPackageProvisionerHostedService.InstallFailure(3, stderr, ""));
    }

    // Nothing pip or uv printed reaches the stored error: not after a recognized prefix, not in a URL's query string,
    // not in an assignment, not in an exception message, not in an environment dump.
    [Theory]
    [InlineData("ERROR: " + Sentinel)]
    [InlineData("error: https_proxy=" + Sentinel)]
    [InlineData("ERROR: Failed to fetch https://idx.invalid/pkg?sig=" + Sentinel)]
    [InlineData("ERROR: NASHIRA_CONFIG=" + Sentinel)]
    [InlineData("hint: set DATABASE_URL=" + Sentinel)]
    [InlineData("RuntimeError: " + Sentinel)]
    [InlineData("ModuleNotFoundError: No module named '" + Sentinel + "'")]
    [InlineData("ERROR: Could not fetch https://deploy-user:" + Sentinel + "@pypi.internal.invalid/simple/foo/")]
    [InlineData("Jwt__Key=" + Secret + "\nConnectionStrings__DefaultConnection=Host=db;Password=" + Secret + "\nERROR: No matching distribution found for foo")]
    [InlineData("KeyError: environ({'Jwt__Key': '" + Secret + "'})\nERROR: {\"password\": \"" + Secret + "\"}")]
    [InlineData("Traceback (most recent call last):\n  File \"/usr/lib/python3/pip/x.py\", line 1\npip._vendor.requests.exceptions.HTTPError: 401 for url token=" + Secret)]
    public void Nothing_the_child_printed_reaches_a_stored_error(string output)
    {
        foreach (var error in new[]
                 {
                     PythonPackageProvisionerHostedService.InstallFailure(1, "", output),
                     PythonPackageProvisionerHostedService.InstallFailure(1, output, ""),
                     PythonEnvironmentBuilderHostedService.BuildFailure("uv venv", 1, "", output),
                     ChildProcessOutput.ClassifyImport(output),
                 })
        {
            Assert.DoesNotContain(Sentinel, error);
            Assert.DoesNotContain(Secret, error);
            Assert.DoesNotContain("Jwt__Key", error);
            Assert.DoesNotContain("https://", error);
            Assert.DoesNotContain("sig=", error);
            Assert.DoesNotContain("https_proxy", error);
            Assert.DoesNotContain("NASHIRA_", error);
        }
    }

    [Fact]
    public void Unrecognized_and_network_failures_are_classified_without_their_text()
    {
        Assert.Equal("pip install failed (exit 1): unrecognized failure",
            PythonPackageProvisionerHostedService.InstallFailure(1, "", "ERROR: " + Sentinel));
        Assert.Equal("pip install failed (exit 1): unrecognized failure",
            PythonPackageProvisionerHostedService.InstallFailure(1, "", "error: https_proxy=" + Sentinel));
        Assert.Equal("uv pip install failed (exit 1): network or package index unreachable",
            PythonEnvironmentBuilderHostedService.BuildFailure("uv pip install", 1, "",
                "ERROR: Failed to fetch https://idx.invalid/pkg?sig=" + Sentinel));
    }

    [Theory]
    [InlineData("Traceback (most recent call last):\n  File \"<string>\", line 1\nModuleNotFoundError: No module named 'yaml'", "import failed (ModuleNotFoundError)")]
    [InlineData("ImportError: cannot import name 'x' from 'y' (/opt/app/y.py)", "import failed (ImportError)")]
    [InlineData("RuntimeError: something else", "import failed")]
    [InlineData("", "import failed")]
    public void Import_failures_are_classified_by_a_known_exception_type_only(string stderr, string expected)
    {
        Assert.Equal(expected, ChildProcessOutput.ClassifyImport(stderr));
    }

    [Fact]
    public void Exception_messages_are_stored_as_their_class_only()
    {
        var ex = new InvalidOperationException($"connection to db failed: Password={Secret}");
        Assert.Equal("provisioning failed (InvalidOperationException)", PythonPackageProvisionerHostedService.UnexpectedFailure(ex));
        Assert.Equal("build failed (InvalidOperationException)", PythonEnvironmentBuilderHostedService.UnexpectedFailure(ex));
    }

    private static string Framed(string before, string version, string after = "") =>
        before + "\n" + PythonPackageProvisionerHostedService.VersionMarker + "\n" + version + "\n" + after;

    [Fact]
    public void Installed_version_is_read_only_from_the_framed_line_after_the_last_marker()
    {
        string? V(string stdout, bool truncated = false) =>
            PythonPackageProvisionerHostedService.InstalledVersion(stdout, truncated);

        Assert.Equal("2.31.0", V(Framed("", "2.31.0")));
        Assert.Equal("1.0rc1", V(Framed("", "1.0rc1")));
        Assert.Equal("2024.1.post2.dev3+local.7", V(Framed("", "2024.1.post2.dev3+local.7")));
        Assert.Equal("1!2.0", V(Framed("", "1!2.0")));
        // Import-time prints before the frame are ignored, even version-shaped ones.
        Assert.Equal("6.0.1", V(Framed($"loading with token={Secret}\n9.9.9", "6.0.1")));

        // A module without __version__: the framed line is empty, and an earlier print is NEVER taken in its place.
        Assert.Null(V(Framed("1.2.3", "")));
        Assert.Null(V(Framed(Sentinel, "")));
        Assert.Null(V("1.2.3\n\n" + PythonPackageProvisionerHostedService.VersionMarker + "\n\n"));

        // Only the LAST marker counts, and the version line must end the output.
        Assert.Null(V(Framed("", "1.0", after: "printed at exit\n")));
        Assert.Equal("2.0", V(PythonPackageProvisionerHostedService.VersionMarker + "\n1.0\n" + Framed("", "2.0")));
        // No marker, not a version, too long, or cut: nothing is stored.
        Assert.Null(V("2.31.0\n"));
        Assert.Null(V(Framed("", Sentinel)));
        Assert.Null(V(Framed("", "1.0 extra")));
        Assert.Null(V(Framed("", "1." + new string('1', 63))));
        Assert.Null(V(Framed("", "2.31.0"), truncated: true));
        Assert.Null(V(""));
    }

    [Fact]
    public void Verify_probe_prints_the_frame_after_the_import()
    {
        var script = PythonPackageProvisionerHostedService.VerifyScript("yaml");
        Assert.StartsWith("import yaml as _m\n", script);
        Assert.Contains($"print('{PythonPackageProvisionerHostedService.VersionMarker}')", script);
        Assert.True(script.IndexOf("print()", StringComparison.Ordinal)
            < script.IndexOf(PythonPackageProvisionerHostedService.VersionMarker, StringComparison.Ordinal));
    }

    [Fact]
    public void A_truncated_freeze_is_rejected()
    {
        Assert.Null(PythonEnvironmentBuilderHostedService.ResolvedPackages("netmiko==4.4.0\nparamiko==3.5.0", truncated: true));
        Assert.Equal("netmiko==4.4.0", PythonEnvironmentBuilderHostedService.ResolvedPackages("netmiko==4.4.0\n", truncated: false));
    }

    // ─── building blocks ───

    [Fact]
    public void Traceback_is_reduced_to_its_final_line()
    {
        var text = "before\nTraceback (most recent call last):\n  File \"a.py\", line 3, in f\n    g()\n\nKeyError: 'x'\nafter";
        Assert.Equal("before\nKeyError: 'x'\nafter", ChildProcessOutput.StripTracebacks(text));
        Assert.Equal("no traceback", ChildProcessOutput.StripTracebacks("no traceback"));
    }

    [Fact]
    public async Task Bounded_read_keeps_the_head_or_the_tail_and_reports_truncation_at_the_exact_limit()
    {
        var text = string.Concat(Enumerable.Range(0, 5000).Select(i => (char)('a' + i % 26)));

        var head = await ChildProcessOutput.ReadBoundedAsync(new StringReader(text), 100, keepTail: false, default);
        Assert.Equal(text[..100], head.Text);
        Assert.True(head.Truncated);

        var tail = await ChildProcessOutput.ReadBoundedAsync(new StringReader(text), 100, keepTail: true, default);
        Assert.Equal(text[^100..], tail.Text);
        Assert.True(tail.Truncated);

        foreach (var keepTail in new[] { false, true })
        {
            // Exactly at the limit: whole, not truncated; one over: truncated to the limit.
            var exact = await ChildProcessOutput.ReadBoundedAsync(new StringReader(text[..100]), 100, keepTail, default);
            Assert.Equal(text[..100], exact.Text);
            Assert.False(exact.Truncated);
            var over = await ChildProcessOutput.ReadBoundedAsync(new StringReader(text[..101]), 100, keepTail, default);
            Assert.Equal(100, over.Text.Length);
            Assert.True(over.Truncated);
            // Across internal buffers.
            var big = new string('z', 20_000) + "END";
            var r = await ChildProcessOutput.ReadBoundedAsync(new StringReader(big), 10_000, keepTail, default);
            Assert.Equal(10_000, r.Text.Length);
            Assert.True(r.Truncated);
            if (keepTail) Assert.EndsWith("END", r.Text);
        }
    }

    // ─── pip/uv runs: one deadline over exit and output, the tree stopped on timeout and cancellation ───

    private static ChildProcessStart Shell(string script) =>
        PythonPackageProvisionerHostedService.BuildStartInfo(
            "/bin/sh", ["-c", script], ChildProcessEnvironment.Host(), pythonPath: null, passThrough: null);

    private static readonly ChildProcessExit.OutputLimit SmallLimit = new(64 * 1024, KeepTail: true);

    // Gone: no such process, or a zombie nobody reaps (an orphan in a container without an init).
    private static bool IsGone(int pid)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            return stat[(stat.LastIndexOf(')') + 2)..].StartsWith('Z');
        }
        catch (IOException)
        {
            return true;
        }
    }

    [NocaLinuxFact]
    public async Task Bounded_run_saturating_both_streams_completes_and_reports_truncation()
    {
        var run = await ChildProcessExit.RunAsync(Shell("""
            head -c 1000000 /dev/zero | tr '\0' 'o' &
            head -c 1000000 /dev/zero | tr '\0' 'e' >&2
            wait
            echo END
            echo ERR-END >&2
            """), TimeSpan.FromSeconds(30), SmallLimit, default);

        Assert.True(run.Started);
        Assert.False(run.TimedOut);
        Assert.Equal(0, run.ExitCode);
        Assert.True(run.StdoutTruncated);
        Assert.True(run.StderrTruncated);
        Assert.Equal(SmallLimit.MaxChars, run.Stdout.Length);
        Assert.EndsWith("END\n", run.Stdout);
        Assert.EndsWith("ERR-END\n", run.Stderr);
    }

    [NocaLinuxFact]
    public async Task Bounded_run_does_not_wait_for_a_descendant_holding_the_pipes()
    {
        using var stubs = new StubDir();
        var pidFile = stubs.PathOf("descendant");
        var started = DateTime.UtcNow;

        var run = await ChildProcessExit.RunAsync(Shell($"sleep 60 & echo $! > '{pidFile}'; echo done; exit 0"),
            TimeSpan.FromSeconds(30), SmallLimit, default);

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(20), "the run waited for the descendant");
        Assert.False(run.TimedOut);
        Assert.Equal("done\n", run.Stdout);
        Assert.True(run.Gone);
        Assert.True(IsGone(int.Parse(File.ReadAllText(pidFile).Trim())), "the descendant still runs");
    }

    [NocaLinuxFact]
    public async Task Bounded_run_timeout_stops_the_tree()
    {
        using var stubs = new StubDir();
        var pidFile = stubs.PathOf("child");

        var run = await ChildProcessExit.RunAsync(Shell($"echo $$ > '{pidFile}'; sleep 60"),
            TimeSpan.FromSeconds(2), SmallLimit, default);

        Assert.True(run.TimedOut);
        Assert.True(run.Gone);
        Assert.True(IsGone(int.Parse(File.ReadAllText(pidFile).Trim())), "the timed-out child still runs");
    }

    [NocaLinuxFact]
    public async Task Bounded_run_caller_cancellation_stops_the_tree_and_rethrows()
    {
        using var stubs = new StubDir();
        var pidFile = stubs.PathOf("child");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ChildProcessExit.RunAsync(
            Shell($"echo $$ > '{pidFile}'; sleep 60 & sleep 60"), TimeSpan.FromMinutes(5), SmallLimit, cts.Token));

        Assert.True(IsGone(int.Parse(File.ReadAllText(pidFile).Trim())), "the cancelled child still runs");
    }

    [Fact]
    public async Task Bounded_run_that_cannot_start_reports_it()
    {
        var launch = PythonPackageProvisionerHostedService.BuildStartInfo(
            "/nonexistent/child-diag-binary", [], ChildProcessEnvironment.Host(), null, null);
        var run = await ChildProcessExit.RunAsync(launch, TimeSpan.FromSeconds(5), SmallLimit, default);
        Assert.False(run.Started);
    }

    // ─── a run whose processes could not be confirmed stopped fails, and keeps its files ───

    private sealed class FailingPipeHolderKiller : ChildProcessExit.Killer
    {
        public override bool KillPipeHolders(string[] pipes)
        {
            base.KillPipeHolders(pipes); // the descendant is still stopped, so the test leaves nothing behind
            return false;                // but the kill is reported as not confirmed
        }
    }

    [NocaLinuxFact]
    public async Task A_finished_run_with_unconfirmed_cleanup_fails_pip_and_uv_and_keeps_the_build_directory()
    {
        // A child that exits 0 at once while a descendant holds its output, and a killer that cannot confirm it
        // stopped the descendant: finished, but not gone.
        var run = await ChildProcessExit.RunAsync(Shell("sleep 60 & echo done; exit 0"),
            TimeSpan.FromSeconds(30), SmallLimit, default, new FailingPipeHolderKiller());
        Assert.True(run.Started);
        Assert.False(run.TimedOut);
        Assert.Equal(0, run.ExitCode);
        Assert.False(run.Gone);

        var pip = PythonPackageProvisionerHostedService.ToResult(run, "/usr/bin/pip3", 30);
        Assert.NotEqual(0, pip.Exit);
        Assert.True(pip.Lingering);
        Assert.Contains("could not confirm", PythonPackageProvisionerHostedService.InstallFailure(pip.Exit, pip.Stdout, pip.Stderr));

        var uv = PythonEnvironmentBuilderHostedService.ToResult(run, "/usr/bin/uv", 30);
        Assert.NotEqual(0, uv.Exit);
        Assert.True(PythonEnvironmentBuilderHostedService.KeepsBuildDirectory(uv));
        Assert.Contains("could not confirm", PythonEnvironmentBuilderHostedService.BuildFailure("uv pip install", uv.Exit, uv.Stdout, uv.Stderr));

        // The ordinary cases: a confirmed run maps to its own exit code, and a failed one does not keep the directory.
        var ok = new ChildProcessExit.Run(true, false, 0, "out", "", false, false, true);
        Assert.Equal(0, PythonPackageProvisionerHostedService.ToResult(ok, "pip3", 30).Exit);
        var failed = PythonEnvironmentBuilderHostedService.ToResult(ok with { ExitCode = 2 }, "uv", 30);
        Assert.Equal(2, failed.Exit);
        Assert.False(PythonEnvironmentBuilderHostedService.KeepsBuildDirectory(failed));
        Assert.Equal("timed out after 30s",
            PythonPackageProvisionerHostedService.ToResult(ok with { TimedOut = true }, "pip3", 30).Stderr);
    }

    private sealed class FailingTreeKiller : ChildProcessExit.Killer
    {
        public override bool KillTree(System.Diagnostics.Process process)
        {
            base.KillTree(process); // the child is still stopped, so the test leaves nothing behind
            return false;           // but the kill is reported as not confirmed
        }
    }

    // The caller's cancellation is rethrown, and the cleanup state still says something may be running: a uv build
    // keeps its temporary directory on that path (and on any exception after it) instead of deleting it.
    [NocaLinuxFact]
    public async Task Caller_cancellation_with_unconfirmed_cleanup_is_recorded_before_it_is_rethrown()
    {
        var cleanup = new ChildProcessExit.CleanupState();
        Assert.True(PythonEnvironmentBuilderHostedService.MayDeleteBuildDirectory(cleanup));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ChildProcessExit.RunAsync(
            Shell("sleep 60"), TimeSpan.FromMinutes(5), SmallLimit, cts.Token, new FailingTreeKiller(), cleanup));

        Assert.False(cleanup.Confirmed);
        Assert.False(PythonEnvironmentBuilderHostedService.MayDeleteBuildDirectory(cleanup));

        // A later run that is confirmed never makes it confirmed again.
        var later = await ChildProcessExit.RunAsync(Shell("exit 0"), TimeSpan.FromSeconds(30), SmallLimit, default, cleanup: cleanup);
        Assert.True(later.Gone);
        Assert.False(PythonEnvironmentBuilderHostedService.MayDeleteBuildDirectory(cleanup));
    }

    [NocaLinuxFact]
    public async Task Confirmed_runs_keep_the_cleanup_state_confirmed()
    {
        var cleanup = new ChildProcessExit.CleanupState();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ChildProcessExit.RunAsync(
            Shell("sleep 60"), TimeSpan.FromMinutes(5), SmallLimit, cts.Token, cleanup: cleanup));
        // A cancellation whose tree was confirmed stopped still lets the directory go.
        Assert.True(PythonEnvironmentBuilderHostedService.MayDeleteBuildDirectory(cleanup));
    }

    // ─── an out-of-range timeout or an unexpected exception never leaves a run's cleanup confirmed ───

    [Fact]
    public void Build_and_run_timeouts_are_brought_into_range_before_anything_starts()
    {
        Assert.Equal(900, PythonEnvironmentBuilderHostedService.ClampBuildTimeoutSeconds(900));
        Assert.Equal(PythonEnvironmentBuilderHostedService.MinBuildTimeoutSeconds,
            PythonEnvironmentBuilderHostedService.ClampBuildTimeoutSeconds(-5));
        Assert.Equal(PythonEnvironmentBuilderHostedService.MaxBuildTimeoutSeconds,
            PythonEnvironmentBuilderHostedService.ClampBuildTimeoutSeconds(int.MaxValue));

        Assert.Equal(ChildProcessExit.MaxTimeout, ChildProcessExit.BoundedTimeout(TimeSpan.MaxValue));
        Assert.Equal(ChildProcessExit.MaxTimeout, ChildProcessExit.BoundedTimeout(TimeSpan.FromDays(100)));
        Assert.Equal(TimeSpan.Zero, ChildProcessExit.BoundedTimeout(TimeSpan.FromSeconds(-1)));
        Assert.Equal(TimeSpan.FromSeconds(30), ChildProcessExit.BoundedTimeout(TimeSpan.FromSeconds(30)));
        // The bound is one a deadline accepts.
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(ChildProcessExit.MaxTimeout);
    }

    [NocaLinuxFact]
    public async Task A_timeout_beyond_what_a_deadline_accepts_runs_normally()
    {
        var cleanup = new ChildProcessExit.CleanupState();
        var run = await ChildProcessExit.RunAsync(Shell("echo ok"), TimeSpan.FromDays(100), SmallLimit, default,
            cleanup: cleanup);
        Assert.True(run.Started);
        Assert.False(run.TimedOut);
        Assert.Equal(0, run.ExitCode);
        Assert.Equal("ok", run.Stdout.Trim());
        Assert.True(cleanup.Confirmed);
    }

    [NocaLinuxFact]
    public async Task An_exception_after_launch_marks_cleanup_unconfirmed_before_it_propagates()
    {
        var cleanup = new ChildProcessExit.CleanupState();
        // A limit the bounded reader refuses: its exception surfaces only after the child has started.
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ChildProcessExit.RunAsync(
            Shell("echo ok"), TimeSpan.FromSeconds(30), new ChildProcessExit.OutputLimit(0, KeepTail: true), default,
            cleanup: cleanup));
        Assert.False(cleanup.Confirmed);
        Assert.False(PythonEnvironmentBuilderHostedService.MayDeleteBuildDirectory(cleanup));
    }

    // ─── a retained build directory survives later builds' pruning ───

    [Fact]
    public void Pruning_across_successive_builds_never_removes_a_retained_build_directory()
    {
        var root = Path.Combine(Path.GetTempPath(), $"child-diag-envs-{Guid.NewGuid():N}");
        try
        {
            string Dir(string leaf)
            {
                var path = Path.Combine(root, leaf);
                Directory.CreateDirectory(path);
                return path;
            }

            // Build 1 failed with a uv process that could not be confirmed stopped: its .tmp was retained.
            var retained = Dir("env1.aaaaaaaa.tmp");
            File.WriteAllText(Path.Combine(retained, "in-use"), "x");
            Assert.True(PythonEnvironmentBuilderHostedService.RetainBuildDirectory(retained));
            Assert.True(File.Exists(Path.Combine(retained, PythonEnvironmentBuilderHostedService.RetainedMarkerFile)));
            Assert.True(PythonEnvironmentBuilderHostedService.IsRetained(retained));
            // An ordinary abandoned .tmp (confirmed stopped, left by a crash) and older builds.
            var abandoned = Dir("env1.bbbbbbbb.tmp");
            var oldest = Dir("env1.cccccccc");
            var previous = Dir("env1.dddddddd");
            var current = Dir("env1.eeeeeeee");
            var otherEnv = Dir("env10.ffffffff");

            // Build 2 succeeds and prunes.
            PythonEnvironmentBuilderHostedService.PruneOldBuilds(root, "env1", [current, previous],
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            Assert.True(Directory.Exists(retained), "the retained directory was pruned");
            Assert.True(File.Exists(Path.Combine(retained, "in-use")));
            Assert.False(Directory.Exists(abandoned));
            Assert.False(Directory.Exists(oldest));
            Assert.True(Directory.Exists(previous));
            Assert.True(Directory.Exists(current));
            Assert.True(Directory.Exists(otherEnv));

            // Build 3 succeeds and prunes again: the retained directory is still left alone.
            var next = Dir("env1.99999999");
            PythonEnvironmentBuilderHostedService.PruneOldBuilds(root, "env1", [next, current],
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            Assert.True(Directory.Exists(retained), "the retained directory was pruned by a later build");
            Assert.False(Directory.Exists(previous));
            Assert.True(Directory.Exists(next));

            // A build retained before uv created its directory: the directory is created and marked, so a survivor
            // that creates it later still finds it protected.
            var notYetCreated = Path.Combine(root, "env1.12345678.tmp");
            Assert.True(PythonEnvironmentBuilderHostedService.RetainBuildDirectory(notYetCreated));
            PythonEnvironmentBuilderHostedService.PruneOldBuilds(root, "env1", [next],
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            Assert.True(Directory.Exists(notYetCreated));
            Assert.True(Directory.Exists(retained));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void A_retained_build_directory_whose_marker_cannot_be_written_is_still_never_pruned()
    {
        var root = Path.Combine(Path.GetTempPath(), $"child-diag-envs-{Guid.NewGuid():N}");
        try
        {
            string Dir(string leaf)
            {
                var path = Path.Combine(root, leaf);
                Directory.CreateDirectory(path);
                return path;
            }

            // A directory where the marker file would go: writing the marker fails (as on a full disk or a
            // permission error), whoever the tests run as.
            var retained = Dir("env2.aaaaaaaa.tmp");
            Directory.CreateDirectory(Path.Combine(retained, PythonEnvironmentBuilderHostedService.RetainedMarkerFile));
            File.WriteAllText(Path.Combine(retained, "in-use"), "x");
            // Retained under another spelling of the same path: the in-process record is by normalized full path.
            var spelledDifferently = Path.Combine(root, "sub", "..", "env2.aaaaaaaa.tmp") + Path.DirectorySeparatorChar;
            Assert.False(PythonEnvironmentBuilderHostedService.RetainBuildDirectory(spelledDifferently));
            Assert.False(File.Exists(Path.Combine(retained, PythonEnvironmentBuilderHostedService.RetainedMarkerFile)));
            Assert.True(PythonEnvironmentBuilderHostedService.IsRetained(retained));

            // A directory an earlier process retained (only its marker remains) and an ordinary abandoned .tmp.
            var markedEarlier = Dir("env2.bbbbbbbb.tmp");
            File.WriteAllText(Path.Combine(markedEarlier, PythonEnvironmentBuilderHostedService.RetainedMarkerFile), "x");
            var abandoned = Dir("env2.cccccccc.tmp");
            var current = Dir("env2.dddddddd");

            var logs = new CapturingLoggerProvider();
            PythonEnvironmentBuilderHostedService.PruneOldBuilds(root, "env2", [current],
                logs.For<PythonEnvironmentBuilderHostedService>());

            Assert.True(Directory.Exists(retained), "a retained directory without its marker was pruned");
            Assert.True(File.Exists(Path.Combine(retained, "in-use")));
            Assert.True(Directory.Exists(markedEarlier));
            Assert.False(Directory.Exists(abandoned));
            Assert.True(Directory.Exists(current));
            var log = logs.All();
            Assert.Contains("python.env.prune_skipped_retained name=env2 dir=env2.aaaaaaaa.tmp marker=False", log);
            Assert.Contains("python.env.prune_skipped_retained name=env2 dir=env2.bbbbbbbb.tmp marker=True", log);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
