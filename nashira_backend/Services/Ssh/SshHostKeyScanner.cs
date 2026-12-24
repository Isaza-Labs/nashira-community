using System.Diagnostics;
using System.Security.Cryptography;
using nashira_backend.Services.Worker.Python;

namespace nashira_backend.Services.Ssh;

/// <summary>One host key a server presented: its algorithm name and its public key blob (base64), as known_hosts holds them.</summary>
public sealed record SshHostKey(string KeyType, string KeyBase64)
{
    /// <summary>"SHA256:&lt;base64 without padding&gt;", the format device pins are stored in (and ssh-keygen -l prints).</summary>
    public string? Fingerprint
    {
        get
        {
            try
            {
                var digest = SHA256.HashData(Convert.FromBase64String(KeyBase64));
                return "SHA256:" + Convert.ToBase64String(digest).TrimEnd('=');
            }
            catch (FormatException)
            {
                return null;
            }
        }
    }
}

/// <summary>
/// Fetches the host key(s) an SSH server presents, without authenticating. Used to turn a device's pinned
/// fingerprint (which is all inventory stores) into a known_hosts entry for tools that verify against
/// known_hosts — the key is only ever written after it has been matched against the pin.
/// </summary>
public interface ISshHostKeyScanner
{
    /// <summary>
    /// The keys presented, or an empty list when none could be read (the caller then fails closed).
    /// <paramref name="pythonEnvironmentId"/> is the device's own Python environment (Device.PythonEnvironmentId):
    /// the scan speaks SSH with the same stack the SSH runner would use for that device. A cancelled
    /// <paramref name="ct"/> stops the scan (its child included) and throws <see cref="OperationCanceledException"/>.
    /// </summary>
    Task<IReadOnlyList<SshHostKey>> ScanAsync(string host, int port, Guid? pythonEnvironmentId, CancellationToken ct);
}

public static class SshHostKeyPins
{
    /// <summary>A pin compared the way the SSH runner compares it: "SHA256:" optional, base64 padding ignored.</summary>
    public static bool Matches(string? pinned, string? fingerprint)
    {
        var a = Normalize(pinned);
        var b = Normalize(fingerprint);
        return a.Length > 0 && string.Equals(a, b, StringComparison.Ordinal);
    }

    private static string Normalize(string? fp)
    {
        var s = (fp ?? string.Empty).Trim();
        if (s.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase)) s = s[7..];
        return s.TrimEnd('=');
    }
}

/// <summary>
/// Reads the presented host key with paramiko (the SSH stack the image already ships for the SSH runner): a key
/// exchange only, no authentication, nothing sent but the handshake. The child gets a minimal environment, the
/// host and port as arguments (never interpolated into code), and a hard timeout.
/// </summary>
/// <remarks>
/// The interpreter is chosen exactly as <see cref="SshCommandRunner"/> chooses it, so a device that connects (and was
/// pinned) under one Python can be verified under the same one: the configured <c>Python:Executable</c> by default;
/// the device's own Python environment when it names one (refused, never quietly swapped for the system one, when
/// that environment is unavailable); and, when paramiko refuses the device's host key algorithm (paramiko 5 dropped
/// <c>ssh-rsa</c>), one retry under the environment flagged as the SSH fallback (<see cref="SshEnvironmentFallback"/>).
/// <para>
/// On a timeout or a cancellation the child's whole process tree is killed and its exit awaited before this returns;
/// a cancellation by the caller is rethrown, a timeout is an empty result.
/// </para>
/// </remarks>
public sealed class ParamikoHostKeyScanner : ISshHostKeyScanner
{
    private const string DefaultExecutable = "python3";

    private const string Script = """
        import sys
        import paramiko
        host, port = sys.argv[1], int(sys.argv[2])
        t = paramiko.Transport((host, port))
        try:
            t.start_client(timeout=10)
            k = t.get_remote_server_key()
            print(k.get_name() + " " + k.get_base64())
        finally:
            t.close()
        """;

    /// <summary>One scan's deadline (each attempt's, the fallback retry included). Settable for tests.</summary>
    internal TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(20);

    private readonly string _executable;
    private readonly ILogger<ParamikoHostKeyScanner>? _logger;
    private readonly IPythonEnvironmentResolver? _environments;

    public ParamikoHostKeyScanner(
        IConfiguration? config = null, ILogger<ParamikoHostKeyScanner>? logger = null,
        IPythonEnvironmentResolver? environments = null)
    {
        _executable = config?["Python:Executable"] is { Length: > 0 } configured ? configured : DefaultExecutable;
        _logger = logger;
        _environments = environments;
    }

    public async Task<IReadOnlyList<SshHostKey>> ScanAsync(
        string host, int port, Guid? pythonEnvironmentId, CancellationToken ct)
    {
        var executable = _executable;
        var environment = Data.Models.PythonEnvironment.SystemName;
        if (pythonEnvironmentId is { } environmentId)
        {
            if (_environments is null)
            {
                _logger?.LogWarning("ssh.hostkey.python_env_unavailable host={Host} reason=no_resolver", host);
                return [];
            }
            try
            {
                var resolved = await _environments.ResolveAsync(environmentId, ct);
                executable = resolved.Interpreter;
                environment = resolved.Name;
            }
            catch (PythonEnvironmentUnavailableException ex)
            {
                // The device was pointed at this environment because the system one does not work for it: no key is
                // read rather than one read by a stack the device was never verified with.
                _logger?.LogWarning("ssh.hostkey.python_env_unavailable host={Host} reason={Reason}", host, ex.Message);
                return [];
            }
        }

        var (keys, error) = await ScanOnceAsync(executable, host, port, ct);
        if (keys.Count > 0 || _environments is null || !SshEnvironmentFallback.IsIncompatibleHostKeyMessage(error))
            return keys;

        var fallback = await _environments.FindSshFallbackAsync(ct);
        // Retrying with the environment that just failed would fail identically.
        if (fallback is null || fallback.Id == pythonEnvironmentId) return keys;
        _logger?.LogWarning("ssh.hostkey.env_fallback host={Host} from={From} to={To}", host, environment, fallback.Name);
        return (await ScanOnceAsync(fallback.Interpreter, host, port, ct)).Keys;
    }

    // One scan with one interpreter: the keys read, and the child's stderr when it failed (to decide on the fallback).
    private async Task<(IReadOnlyList<SshHostKey> Keys, string? Error)> ScanOnceAsync(
        string executable, string host, int port, CancellationToken ct)
    {
        var launch = BuildStartInfo(executable, host, port, Worker.ChildProcessEnvironment.Host());

        Process started;
        try
        {
            started = launch.Start();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            _logger?.LogWarning("ssh.hostkey.scan_unavailable error={Error}", ex.GetType().Name);
            return ([], null);
        }
        using var proc = started;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Timeout);
        // The child's exit and the end of its output share the deadline; on the timeout and the caller's cancellation
        // alike, the child and anything it left holding its output are stopped before the scan returns.
        var run = await Worker.ChildProcessExit.RunAsync(proc, deadline.Token, limit: OutputLimit);
        if (!run.Gone) _logger?.LogWarning("ssh.hostkey.scan_kill_incomplete host={Host}", host);
        if (!run.Finished)
        {
            ct.ThrowIfCancellationRequested();
            _logger?.LogWarning("ssh.hostkey.scan_timeout host={Host} deadline={Deadline}s", host, (int)Timeout.TotalSeconds);
            return ([], null);
        }

        // Output past the bound is not a scan this script produces: nothing is read from it.
        if (run.StdoutTruncated)
        {
            _logger?.LogWarning("ssh.hostkey.scan_output_too_large host={Host}", host);
            return ([], null);
        }
        return proc.ExitCode != 0 ? ([], run.Stderr) : (Parse(run.Stdout), null);
    }

    /// <summary>
    /// The scanner's complete environment: nothing of the backend's own, only what python needs to start (PATH, or a
    /// default, and LANG=C.UTF-8).
    /// </summary>
    internal static Dictionary<string, string> ChildEnvironment(System.Collections.IDictionary hostEnvironment) =>
        Worker.ChildProcessEnvironment.Build(Worker.ChildProcessSite.HostKeyScanner, hostEnvironment);

    /// <summary>The process of one scan: <c>python -I -c Script host port</c>.</summary>
    internal static Worker.ChildProcessStart BuildStartInfo(
        string executable, string host, int port, System.Collections.IDictionary hostEnvironment) =>
        Worker.ChildProcessEnvironment.CreateStartInfo(Worker.ChildProcessSite.HostKeyScanner, executable,
            ["-I", "-c", Script, host, port.ToString(System.Globalization.CultureInfo.InvariantCulture)],
            ChildEnvironment(hostEnvironment));

    // The scan prints a few key lines; stderr is read only for the fallback marker, which ends it.
    internal static readonly Worker.ChildProcessExit.OutputLimit OutputLimit = new(1024 * 1024, KeepTail: true);

    /// <summary>"&lt;type&gt; &lt;base64&gt;" lines; anything else is ignored.</summary>
    internal static IReadOnlyList<SshHostKey> Parse(string text)
    {
        var keys = new List<SshHostKey>();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2) continue;
            var key = new SshHostKey(parts[0], parts[1]);
            if (key.Fingerprint is not null) keys.Add(key);
        }
        return keys;
    }
}
