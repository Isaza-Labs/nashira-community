using System.Collections;
using System.Diagnostics;

namespace nashira_backend.Services.Worker;

/// <summary>The places the backend starts a child process. Each has its own environment policy.</summary>
internal enum ChildProcessSite
{
    SshRunner,
    PackageProvisioner,
    EnvironmentBuilder,
    PythonSandbox,
    AnsiblePlaybook,
    HostKeyScanner,
}

/// <summary>
/// What a child process started from one <see cref="ChildProcessSite"/> may see of the environment.
/// </summary>
/// <param name="Inherited">Host variables copied as they are when set and non-empty (or, with
/// <paramref name="KeepEmptyInherited"/>, when set at all).</param>
/// <param name="Defaults">Values used for an inherited name the host does not set.</param>
/// <param name="Fixed">Values always set, whatever the host says.</param>
/// <param name="SiteSet">Names the calling site may set itself (computed per run).</param>
/// <param name="AllowsNetworkPassThrough">Whether operator-listed proxy and CA variables may reach the child.</param>
/// <param name="KeepEmptyInherited">Whether an inherited name the host sets to the empty string is passed as empty
/// (rather than replaced by its default or left out).</param>
internal sealed record ChildEnvironmentPolicy(
    IReadOnlyList<string> Inherited,
    IReadOnlyDictionary<string, string> Defaults,
    IReadOnlyDictionary<string, string> Fixed,
    IReadOnlyList<string> SiteSet,
    bool AllowsNetworkPassThrough,
    bool KeepEmptyInherited = false)
{
    /// <summary>Every name a child of this policy can carry: nothing outside this set is ever set.</summary>
    public IReadOnlySet<string> Declared(IEnumerable<string>? passThrough = null)
    {
        var names = new HashSet<string>(Inherited, ChildProcessEnvironment.NameComparer);
        names.UnionWith(Defaults.Keys);
        names.UnionWith(Fixed.Keys);
        names.UnionWith(SiteSet);
        if (AllowsNetworkPassThrough)
            names.UnionWith(ChildProcessEnvironment.FilterPassThrough(passThrough));
        return names;
    }
}

/// <summary>
/// The one place a child process is started from. Every child gets an environment built from scratch: the start info's
/// copy of the backend's environment is always cleared, and only the variables the site's policy declares are added.
/// A variable no policy names (connection strings, signing keys, SMTP and provider credentials, ASP.NET Core and
/// deployment settings, agent sockets, cloud credentials, package index settings) never reaches a child.
/// </summary>
internal static class ChildProcessEnvironment
{
    /// <summary>The config key listing proxy and CA variables pip and uv may receive. Config only, default empty.</summary>
    public const string PassThroughConfigKey = "ChildProcess:PassThrough";

    /// <summary>
    /// The only names <see cref="PassThroughConfigKey"/> may list: proxy settings and custom CA bundles. Anything else
    /// in the list is ignored. Matched exactly, so the lowercase proxy forms are listed separately.
    /// </summary>
    public static readonly IReadOnlySet<string> NetworkPassThroughNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "HTTP_PROXY", "HTTPS_PROXY", "NO_PROXY", "ALL_PROXY",
        "http_proxy", "https_proxy", "no_proxy", "all_proxy",
        "SSL_CERT_FILE", "SSL_CERT_DIR", "REQUESTS_CA_BUNDLE", "CURL_CA_BUNDLE", "PIP_CERT",
    };

    private const string UnixDefaultPath = "/usr/local/bin:/usr/bin:/bin";
    private const string AnsibleDefaultPath = "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";

    private static readonly IReadOnlyDictionary<string, string> None = new Dictionary<string, string>();

    // What a process needs to find binaries and decode text.
    private static readonly string[] Base = ["PATH", "LANG", "LC_ALL", "LC_CTYPE", "TZ"];

    private static readonly ChildEnvironmentPolicy SshRunnerPolicy = new(
        Inherited: Base,
        Defaults: new Dictionary<string, string> { ["PATH"] = UnixDefaultPath },
        Fixed: None,
        // The runner's own directory only: it imports its sibling modules from there.
        SiteSet: ["PYTHONPATH"],
        AllowsNetworkPassThrough: false);

    private static readonly ChildEnvironmentPolicy PackageProvisionerPolicy = new(
        Inherited: [.. Base, "TMPDIR"],
        Defaults: new Dictionary<string, string> { ["PATH"] = UnixDefaultPath },
        // pip never waits on a prompt nobody can answer. PIP_CONFIG_FILE set to the null device makes pip skip every
        // configuration file, the global and site pip.conf included, which --isolated alone still reads (pip reads
        // this variable even in isolated mode). So no pip.conf on the host can add an index, find-links or a
        // trusted host to an install.
        Fixed: new Dictionary<string, string>
        {
            ["PIP_NO_INPUT"] = "1",
            ["PIP_CONFIG_FILE"] = OperatingSystem.IsWindows() ? "nul" : "/dev/null",
        },
        // The import probes' target directory.
        SiteSet: ["PYTHONPATH"],
        AllowsNetworkPassThrough: true);

    private static readonly ChildEnvironmentPolicy EnvironmentBuilderPolicy = new(
        Inherited: [.. Base, "TMPDIR"],
        Defaults: new Dictionary<string, string> { ["PATH"] = UnixDefaultPath },
        // Every uv command also passes --no-config and --no-python-downloads; NO_COLOR keeps stored errors free of
        // escape codes.
        Fixed: new Dictionary<string, string>
        {
            ["NO_COLOR"] = "1", ["UV_NO_CONFIG"] = "1", ["UV_PYTHON_DOWNLOADS"] = "never",
        },
        SiteSet: ["UV_CACHE_DIR", "UV_PYTHON_INSTALL_DIR"],
        AllowsNetworkPassThrough: true);

    private static readonly ChildEnvironmentPolicy PythonSandboxPolicy = new(
        // PATH finds the interpreter; the rest keep encoding and temp-file handling sane on each platform.
        Inherited: ["PATH", "SystemRoot", "COMSPEC", "TEMP", "TMP", "TMPDIR", "LANG", "LC_ALL", "LC_CTYPE"],
        Defaults: None,
        Fixed: None,
        SiteSet: [],
        AllowsNetworkPassThrough: false);

    private static readonly ChildEnvironmentPolicy AnsiblePlaybookPolicy = new(
        Inherited: Base,
        // ansible-core refuses to start under a non-UTF-8 locale.
        Defaults: new Dictionary<string, string> { ["PATH"] = AnsibleDefaultPath, ["LANG"] = "C.UTF-8" },
        Fixed: None,
        SiteSet:
        [
            "PATH", "VIRTUAL_ENV", "HOME", "TMPDIR",
            "ANSIBLE_CONFIG", "ANSIBLE_LOCAL_TEMP", "ANSIBLE_REMOTE_TEMP",
            "ANSIBLE_HOST_KEY_CHECKING", "ANSIBLE_PARAMIKO_HOST_KEY_AUTO_ADD", "ANSIBLE_PARAMIKO_RECORD_HOST_KEYS",
            "ANSIBLE_SSH_ARGS", "ANSIBLE_SSH_COMMON_ARGS", "ANSIBLE_STDOUT_CALLBACK",
        ],
        AllowsNetworkPassThrough: false);

    private static readonly ChildEnvironmentPolicy HostKeyScannerPolicy = new(
        Inherited: ["PATH"],
        Defaults: new Dictionary<string, string> { ["PATH"] = UnixDefaultPath },
        Fixed: new Dictionary<string, string> { ["LANG"] = "C.UTF-8" },
        SiteSet: [],
        AllowsNetworkPassThrough: false,
        // As it always was: only an unset PATH takes the default; a PATH set to empty stays empty.
        KeepEmptyInherited: true);

    /// <summary>The policy of <paramref name="site"/>. A site without one is refused rather than given a default.</summary>
    public static ChildEnvironmentPolicy PolicyFor(ChildProcessSite site) => site switch
    {
        ChildProcessSite.SshRunner => SshRunnerPolicy,
        ChildProcessSite.PackageProvisioner => PackageProvisionerPolicy,
        ChildProcessSite.EnvironmentBuilder => EnvironmentBuilderPolicy,
        ChildProcessSite.PythonSandbox => PythonSandboxPolicy,
        ChildProcessSite.AnsiblePlaybook => AnsiblePlaybookPolicy,
        ChildProcessSite.HostKeyScanner => HostKeyScannerPolicy,
        _ => throw new InvalidOperationException($"no child process environment policy for site {(int)site}"),
    };

    /// <summary>
    /// The proxy and CA names the deployment listed under <see cref="PassThroughConfigKey"/>, limited to
    /// <see cref="NetworkPassThroughNames"/>. Read from configuration only (an array, or one comma, semicolon or
    /// space separated value); empty when unset.
    /// </summary>
    public static IReadOnlyList<string> ConfiguredPassThrough(IConfiguration config)
    {
        var section = config.GetSection(PassThroughConfigKey);
        var listed = section.GetChildren().Select(c => c.Value).Where(v => v is not null).Select(v => v!).ToList();
        if (listed.Count == 0 && section.Value is { } single) listed.Add(single);
        return FilterPassThrough(listed
            .SelectMany(v => v.Split([',', ';', ' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries)));
    }

    /// <summary>Only the names in <see cref="NetworkPassThroughNames"/>, each once.</summary>
    public static IReadOnlyList<string> FilterPassThrough(IEnumerable<string>? names) =>
        names is null
            ? []
            : names.Select(n => n.Trim()).Where(NetworkPassThroughNames.Contains).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>
    /// The complete environment of a child started from <paramref name="site"/>: the policy's inherited names taken
    /// from <paramref name="hostEnvironment"/>, its defaults and fixed values, the listed proxy and CA variables when
    /// the policy allows network pass-through, then the site's own values. A site value under a name the policy does
    /// not declare throws.
    /// </summary>
    public static Dictionary<string, string> Build(
        ChildProcessSite site,
        IDictionary hostEnvironment,
        IReadOnlyDictionary<string, string>? siteValues = null,
        IEnumerable<string>? passThrough = null)
    {
        var policy = PolicyFor(site);
        var env = new Dictionary<string, string>(NameComparer);
        foreach (var name in policy.Inherited)
            if (Lookup(hostEnvironment, name) is { } value && (value.Length > 0 || policy.KeepEmptyInherited))
                env[name] = value;
        foreach (var (name, value) in policy.Defaults) env.TryAdd(name, value);
        foreach (var (name, value) in policy.Fixed) env[name] = value;

        if (policy.AllowsNetworkPassThrough)
            foreach (var name in FilterPassThrough(passThrough))
                // TryAdd: on Windows HTTPS_PROXY and https_proxy are one variable, and the first listed spelling wins.
                if (Lookup(hostEnvironment, name) is { Length: > 0 } value)
                    env.TryAdd(name, value);

        if (siteValues is not null)
            foreach (var (name, value) in siteValues)
            {
                if (!policy.SiteSet.Contains(name, StringComparer.Ordinal))
                    throw new InvalidOperationException($"{site} may not set the child variable '{name}'");
                env[name] = value;
            }
        return env;
    }

    /// <summary>How variable names compare: case-sensitive, except on Windows.</summary>
    public static StringComparer NameComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>The host's value of <paramref name="name"/>, matched case-insensitively on Windows only (where the
    /// host spells it ComSpec, for one).</summary>
    public static string? Lookup(IDictionary host, string name)
    {
        if (host[name] is string value) return value;
        if (!OperatingSystem.IsWindows()) return null;
        foreach (DictionaryEntry entry in host)
            if (entry.Key is string key && string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                return entry.Value as string;
        return null;
    }

    /// <summary>The backend's own environment, as <see cref="Build"/> reads it.</summary>
    public static IDictionary Host() => Environment.GetEnvironmentVariables();

    /// <summary>
    /// The child process to start from <paramref name="site"/>: no shell, no window, output redirected, and an
    /// environment that is exactly <paramref name="environment"/>. The inherited copy is cleared first; a name the
    /// site's policy does not declare throws instead of being started with.
    /// </summary>
    public static ChildProcessStart CreateStartInfo(
        ChildProcessSite site,
        string fileName,
        IEnumerable<string> arguments,
        IReadOnlyDictionary<string, string> environment,
        string? workingDirectory = null,
        bool redirectStandardInput = false,
        IEnumerable<string>? passThrough = null) =>
        ChildProcessStart.Create(site, fileName, arguments, environment, workingDirectory, redirectStandardInput, passThrough);
}

/// <summary>
/// A child process ready to start, as <see cref="ChildProcessEnvironment.CreateStartInfo"/> built it. Read-only: the
/// environment, arguments and options cannot be changed after the helper chose them, and the process is started
/// only through <see cref="Start"/>. It cannot be constructed from outside: the only way to get one is
/// <see cref="Create"/> (through <see cref="ChildProcessEnvironment.CreateStartInfo"/>), which validates the
/// environment against the site's policy and clears the inherited copy.
/// </summary>
internal sealed class ChildProcessStart
{
    private readonly ProcessStartInfo _psi;

    private ChildProcessStart(ProcessStartInfo psi)
    {
        _psi = psi;
        // Snapshots: nothing a caller holds can reach the start info that is started.
        ArgumentList = Array.AsReadOnly(psi.ArgumentList.ToArray());
        Environment = new System.Collections.ObjectModel.ReadOnlyDictionary<string, string?>(
            new Dictionary<string, string?>(psi.Environment, ChildProcessEnvironment.NameComparer));
    }

    /// <summary>The validated construction. A name the site's policy does not declare throws.</summary>
    internal static ChildProcessStart Create(
        ChildProcessSite site,
        string fileName,
        IEnumerable<string> arguments,
        IReadOnlyDictionary<string, string> environment,
        string? workingDirectory,
        bool redirectStandardInput,
        IEnumerable<string>? passThrough)
    {
        var declared = ChildProcessEnvironment.PolicyFor(site).Declared(passThrough);
        foreach (var name in environment.Keys)
            if (!declared.Contains(name))
                throw new InvalidOperationException($"{site} may not pass the child variable '{name}'");

        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardInput = redirectStandardInput,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (workingDirectory is not null) psi.WorkingDirectory = workingDirectory;
        foreach (var a in arguments) psi.ArgumentList.Add(a);

        // ProcessStartInfo starts from a copy of this process's environment: always cleared, then only what was chosen.
        psi.Environment.Clear();
        foreach (var (name, value) in environment) psi.Environment[name] = value;
        return new ChildProcessStart(psi);
    }

    public string FileName => _psi.FileName;
    public IReadOnlyList<string> ArgumentList { get; }
    public IReadOnlyDictionary<string, string?> Environment { get; }
    public string WorkingDirectory => _psi.WorkingDirectory;
    public bool RedirectStandardInput => _psi.RedirectStandardInput;
    public bool UseShellExecute => _psi.UseShellExecute;

    /// <summary>Starts the process; the caller owns (and disposes) it. Throws as <see cref="Process.Start()"/> does
    /// when it cannot be started.</summary>
    public Process Start()
    {
        var process = new Process { StartInfo = _psi };
        try
        {
            process.Start();
            return process;
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }
}
