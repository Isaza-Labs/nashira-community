using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using nashira_backend.Services.Worker.Python;

namespace nashira_backend.Services.Ssh;

// Spawns `python3 nashira_ssh_runner.py`, writes the request JSON to stdin, reads
// stdout/stderr, and parses the result. Enforces a (timeout + grace) process
// deadline and kills the tree on timeout/cancellation. Stateless singleton.
//
// Which python3: the image's (Python:Executable) unless the request names a Python
// environment (Device.PythonEnvironmentId), in which case that environment's
// interpreter — its own netmiko/paramiko, built with uv. And when an attempt fails
// because paramiko refuses the device's host key algorithm (paramiko 5 dropped
// `ssh-rsa`), it is retried once under the environment flagged as the SSH fallback;
// see SshEnvironmentFallback. Every outcome says which environment produced it.
public sealed class SshCommandRunner : ISshCommandRunner
{
    private const string DefaultExecutable = "python3";
    private const string DefaultRunnerPath = "/usr/local/lib/nashira_python/nashira_ssh_runner.py";
    private const int GraceSeconds = 30; // netmiko import + first handshake headroom

    private static readonly JsonSerializerOptions SerializeOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly JsonSerializerOptions DeserializeOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
    };

    private readonly string _executable;
    private readonly string _runnerPath;
    private readonly ILogger<SshCommandRunner> _logger;
    private readonly IPythonEnvironmentResolver? _environments;

    public SshCommandRunner(
        IConfiguration config, ILogger<SshCommandRunner> logger, IPythonEnvironmentResolver? environments = null)
    {
        _executable = config["Python:Executable"] ?? DefaultExecutable;
        _runnerPath = config["Python:SshRunnerPath"] ?? DefaultRunnerPath;
        _logger = logger;
        _environments = environments;
    }

    public async Task<SshRunOutcome> RunAsync(SshRunRequest request, CancellationToken ct)
    {
        var executable = _executable;
        var environment = Data.Models.PythonEnvironment.SystemName;

        if (request.PythonEnvironmentId is { } environmentId)
        {
            if (_environments is null)
                return SshRunOutcome.Fail(PythonEnvironmentUnavailableException.Code,
                    "Python environments are not available in this process");
            try
            {
                var env = await _environments.ResolveAsync(environmentId, ct);
                executable = env.Interpreter;
                environment = env.Name;
            }
            catch (PythonEnvironmentUnavailableException ex)
            {
                // Refused rather than quietly run under the system Python: the device was
                // pointed at this environment because the system one does not work for it.
                _logger.LogWarning("ssh.runner.python_env_unavailable host={Host} reason={Reason}",
                    request.Host, ex.Message);
                return SshRunOutcome.Fail(PythonEnvironmentUnavailableException.Code, ex.Message);
            }
        }

        var (first, diagnostic) = await RunOnceAsync(request, executable, ct);
        var outcome = first.WithEnvironment(environment);

        if (_environments is null) return outcome;
        // The decision reads the runner's stderr (a fatal connect error carries paramiko's message there), but that
        // text stays here: the outcome only ever carries the fixed failure message.
        var incompatible = SshEnvironmentFallback.IsIncompatibleHostKeyMessage(diagnostic)
            || SshEnvironmentFallback.IsIncompatibleHostKey(outcome);
        if (!incompatible) return outcome;

        var fallback = await _environments.FindSshFallbackAsync(ct);
        if (fallback is null || fallback.Id == request.PythonEnvironmentId)
            return outcome; // retrying with the environment that just failed would fail identically

        // What the outcome and this log line say about the first attempt is fixed text the backend wrote: the runner's
        // exit message, or, when the runner itself succeeded and a command reported the incompatibility, a fixed
        // reason. Device and runner text (which can echo the session's login) is never carried on (NOCA Phase 0).
        var originalError = outcome.Error ?? IncompatibleCommandReason;
        _logger.LogWarning(
            "ssh.runner.env_fallback host={Host} from={From} to={To} error={Error}",
            request.Host, environment, fallback.Name, originalError);

        var (retried, _) = await RunOnceAsync(request, fallback.Interpreter, ct);
        return retried.WithEnvironment(fallback.Name, fallbackFrom: originalError);
    }

    // Bounds on what is read from the runner. Its stdout is one JSON document that can carry long command output;
    // its stderr is only ever classified (ClassifyStderr) and checked for the fallback marker.
    internal const int MaxStdoutChars = 16 * 1024 * 1024;
    internal const int MaxStderrChars = 64 * 1024;

    // The session's credentials: what the stderr classification must never echo.
    private static string[] Material(SshRunRequest request) =>
    [
        .. new[] { request.Password, request.PrivateKey, request.KeyPassphrase, request.EnableSecret }
            .Where(m => !string.IsNullOrEmpty(m)).Select(m => m!),
        .. request.UsernameIsMaterial && request.Username is { Length: >= 4 } ? new[] { request.Username } : [],
    ];

    /// <summary>The fallback reason recorded when the runner succeeded but a command reported the incompatibility.</summary>
    internal const string IncompatibleCommandReason = "a command reported incompatible SSH host key algorithms";

    /// <summary>
    /// A stable class for the runner's stderr: the only thing logged about it (its text never is). One of a fixed set:
    /// <c>empty</c>, <c>incompatible_host_key</c>, a runner fatal prefix (<c>authentication_failed</c>,
    /// <c>connect_failed</c>, …), <c>traceback:&lt;type&gt;</c> for an exception type on a fixed allowlist,
    /// <c>traceback:other</c>, or <c>other</c>. Nothing taken from the text reaches the class except through those
    /// fixed names, and an allowlisted type that equals a session credential, or any type while a credential is too
    /// short to mask, is reported as <c>traceback:other</c>.
    /// </summary>
    internal static string ClassifyStderr(string? stderr, IReadOnlyCollection<string>? material = null)
    {
        if (string.IsNullOrWhiteSpace(stderr)) return "empty";
        if (SshEnvironmentFallback.IsIncompatibleHostKeyMessage(stderr)) return "incompatible_host_key";
        var text = Worker.ChildProcessOutput.StripControl(stderr);
        // The runner prints its fatal message (or the traceback's exception line) last.
        var last = Worker.ChildProcessOutput.StripTracebacks(text).Split('\n')
            .Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? string.Empty;
        if (text.Contains("Traceback (most recent call last):", StringComparison.Ordinal))
        {
            var colon = last.IndexOf(':');
            var type = (colon < 0 ? last : last[..colon]).Trim();
            var withheld = material is not null && material.Any(m =>
                m.Length < Ai.Secrets.SecretRedactor.MinSubstringLength || string.Equals(m, type, StringComparison.Ordinal));
            return !withheld && KnownExceptionTypes.Contains(type) ? "traceback:" + type : "traceback:other";
        }
        foreach (var prefix in KnownStderrPrefixes)
            if (last.StartsWith(prefix, StringComparison.Ordinal))
                return prefix.Replace(' ', '_');
        return "other";
    }

    private static readonly string[] KnownStderrPrefixes =
    [
        "authentication failed", "connection timeout", "connect failed", "input parse error", "empty stdin",
        "session preparation failed", "host key",
    ];

    // Exception types the runner's stack can raise, named in the log class as they are; any other is "other".
    private static readonly HashSet<string> KnownExceptionTypes = new(StringComparer.Ordinal)
    {
        "Exception", "RuntimeError", "ValueError", "TypeError", "KeyError", "IndexError", "AttributeError",
        "NameError", "ImportError", "ModuleNotFoundError", "OSError", "IOError", "EOFError", "TimeoutError",
        "ConnectionError", "ConnectionResetError", "ConnectionRefusedError", "BrokenPipeError", "PermissionError",
        "FileNotFoundError", "MemoryError", "RecursionError", "UnicodeDecodeError", "UnicodeEncodeError",
        "NotImplementedError", "AssertionError", "SystemExit", "KeyboardInterrupt",
        "json.decoder.JSONDecodeError", "socket.timeout", "socket.gaierror",
        "paramiko.ssh_exception.SSHException", "paramiko.ssh_exception.AuthenticationException",
        "paramiko.ssh_exception.NoValidConnectionsError", "paramiko.ssh_exception.BadHostKeyException",
        "paramiko.ssh_exception.IncompatiblePeer", "paramiko.ssh_exception.ChannelException",
        "netmiko.exceptions.NetmikoTimeoutException", "netmiko.exceptions.NetmikoAuthenticationException",
        "netmiko.exceptions.ReadTimeout", "netmiko.exceptions.ReadException", "netmiko.exceptions.ConfigInvalidException",
        "textfsm.parser.TextFSMError", "textfsm.parser.TextFSMTemplateError",
    };

    /// <summary>What an outcome says about a runner that exited non-zero: its classification and exit code only.</summary>
    internal static string ExitMessage(string kind, int exitCode) => $"SSH runner failed ({kind}, exit {exitCode})";

    /// <summary>
    /// The runner's complete environment: the base allowlist from <paramref name="hostEnvironment"/> and PYTHONPATH set
    /// to the runner's own directory (and nothing inherited), where it finds its sibling modules.
    /// </summary>
    internal static Dictionary<string, string> ChildEnvironment(System.Collections.IDictionary hostEnvironment, string runnerPath)
    {
        var runnerDir = Path.GetDirectoryName(runnerPath);
        return Worker.ChildProcessEnvironment.Build(Worker.ChildProcessSite.SshRunner, hostEnvironment,
            string.IsNullOrEmpty(runnerDir) ? null : new Dictionary<string, string> { ["PYTHONPATH"] = runnerDir });
    }

    /// <summary>The runner process to start.</summary>
    internal static Worker.ChildProcessStart BuildStartInfo(
        string executable, string runnerPath, System.Collections.IDictionary hostEnvironment) =>
        Worker.ChildProcessEnvironment.CreateStartInfo(Worker.ChildProcessSite.SshRunner, executable, [runnerPath],
            ChildEnvironment(hostEnvironment, runnerPath), redirectStandardInput: true);

    // One runner process: the outcome, and the runner's (bounded) stderr when it exited non-zero, for this class's
    // own use only (the fallback decision). The server log gets its fixed classification, never the text.
    private async Task<(SshRunOutcome Outcome, string? Diagnostic)> RunOnceAsync(
        SshRunRequest request, string executable, CancellationToken ct)
    {
        var payload = SerializeRequest(request);
        var launch = BuildStartInfo(executable, _runnerPath, Worker.ChildProcessEnvironment.Host());

        Process started;
        try
        {
            started = launch.Start();
        }
        catch (Exception ex)
        {
            _logger.LogError("ssh.runner.unavailable exe={Exe} runner={Runner} error={Error} code={Code}",
                executable, _runnerPath, ex.GetType().Name, (ex as System.ComponentModel.Win32Exception)?.NativeErrorCode);
            return (SshRunOutcome.Fail("runner_unavailable", "SSH runtime not available"), null);
        }
        using var proc = started;

        var deadline = TimeSpan.FromSeconds(Math.Clamp(request.TimeoutSeconds, 5, 300) + GraceSeconds);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(deadline);

        try
        {
            // Both readers start before the request is written: a runner that writes a lot before it has read all of
            // a large request would otherwise fill a pipe nobody drains while this side is still writing.
            var stdoutTask = Worker.ChildProcessOutput.ReadBoundedAsync(
                proc.StandardOutput, MaxStdoutChars, keepTail: false, cts.Token);
            var stderrTask = Worker.ChildProcessOutput.ReadBoundedAsync(
                proc.StandardError, MaxStderrChars, keepTail: true, cts.Token);
            await proc.StandardInput.WriteAsync(payload.AsMemory(), cts.Token);
            proc.StandardInput.Close();
            await proc.WaitForExitAsync(cts.Token);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;

            if (proc.ExitCode != 0)
            {
                var kind = ClassifyExit(proc.ExitCode);
                // Only a fixed classification of the runner's stderr (tracebacks, device text) is logged; the text
                // itself is never logged nor returned.
                _logger.LogWarning("ssh.runner.exit code={Code} kind={Kind} host={Host} stderr_class={StderrClass} stderr_chars={StderrChars}",
                    proc.ExitCode, kind, request.Host, ClassifyStderr(stderr.Text, Material(request)), stderr.Text.Length);
                return (SshRunOutcome.Fail(kind, ExitMessage(kind, proc.ExitCode), proc.ExitCode), stderr.Text);
            }

            if (stdout.Truncated)
            {
                _logger.LogWarning("ssh.runner.output_too_large host={Host} limit={Limit}", request.Host, MaxStdoutChars);
                return (SshRunOutcome.Fail("bad_output", "runner output exceeded the size limit"), null);
            }

            var result = ParseResult(stdout.Text);
            return result is null
                ? (SshRunOutcome.Fail("bad_output", "runner produced no parseable output"), null)
                : (SshRunOutcome.Success(result), null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryKill(proc);
            _logger.LogWarning("ssh.runner.timeout host={Host} deadline={Deadline}s", request.Host, (int)deadline.TotalSeconds);
            return (SshRunOutcome.Fail("timeout", $"SSH runner timed out after {(int)deadline.TotalSeconds}s"), null);
        }
        catch (OperationCanceledException)
        {
            TryKill(proc);
            throw; // caller cancelled
        }
        catch (JsonException)
        {
            // The exception's message can quote the runner's output: only that it happened is logged.
            _logger.LogError("ssh.runner.bad_output host={Host}", request.Host);
            return (SshRunOutcome.Fail("bad_output", "runner output was not valid JSON"), null);
        }
        catch (Exception ex)
        {
            TryKill(proc);
            _logger.LogError("ssh.runner.error host={Host} error={Error}", request.Host, ex.GetType().Name);
            return (SshRunOutcome.Fail("runner_error", "SSH runner failed (runner_error)"), null);
        }
    }

    private static void TryKill(Process proc)
    {
        try
        {
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
        }
        catch
        {
            // best effort — process may have already exited
        }
    }

    // Contract seams — the exact serialization/parsing/classification RunAsync uses,
    // exposed to the test project (InternalsVisibleTo) so the runner JSON contract is
    // covered without spawning a real Python subprocess.
    internal static string SerializeRequest(SshRunRequest request) =>
        JsonSerializer.Serialize(request, SerializeOpts);

    internal static SshRunResult? ParseResult(string json) =>
        JsonSerializer.Deserialize<SshRunResult>(json, DeserializeOpts);

    internal static string ClassifyExit(int code) => code switch
    {
        1 => "input_error",
        2 => "auth_failed",
        3 => "connect_timeout",
        4 => "host_key_mismatch",
        5 => "connect_failed",
        99 => "runner_exception",
        _ => "unknown",
    };
}
