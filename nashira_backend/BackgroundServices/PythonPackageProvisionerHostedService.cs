using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Worker;
using nashira_backend.Services.Worker.Python;
using nashira_backend.Services.Trace;
using nashira_backend.Services.Settings;

namespace nashira_backend.BackgroundServices;

// Installs the pip packages an admin approved on the python_snippet allowlist, for the
// system interpreter. A row whose install targets leave the system Python out
// (InstallInSystem = false) is not installed here — see PlanSystemInstall; the uv
// environments it targets install it from their effective requirements instead.
//
// Without this, a `pip` row was a promise nobody kept: the allowlist said `netmiko`
// was permitted, the interpreter had never heard of it, and the snippet failed with an
// ImportError that pointed at the script rather than at the missing install. The row
// carried Status/PipSpec columns for exactly this and nothing ever moved them.
//
//     pip3 install --isolated --no-input --target <PackagesDir>/site [--only-binary :all:] <name==version>
//
// Only while runtime provisioning is enabled (PythonProvisioningPolicy: off unless the
// deployment opts in), and only for an exact name==version pin.
//
// Runs OUTSIDE the snippet sandbox — this process has network, the sandbox is the
// thing that does not. Rows are claimed with a conditional UPDATE, so several replicas
// can run this and no package is installed twice.
//
// Security: pip executes packaging code from sdists, so wheels-only is the default
// (Python:PipOnlyBinary). An operator who needs a source distribution turns it off
// knowingly. Approving a pip package is already the highest-privilege action on this
// screen — it ends with third-party code running wherever snippets run.
public sealed partial class PythonPackageProvisionerHostedService : BackgroundService
{
    // A claim older than this belonged to a process that died mid-install. Long enough
    // that a genuinely slow install is never stolen from underneath itself.
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(10);

    private readonly IServiceScopeFactory _scopes;
    private readonly ITraceLogger _trace;
    private readonly AppSettingsProvider _settings;
    private readonly IConfiguration _config;
    private readonly ILogger<PythonPackageProvisionerHostedService> _logger;

    public PythonPackageProvisionerHostedService(
        IServiceScopeFactory scopes,
        IConfiguration config,
        ILogger<PythonPackageProvisionerHostedService> logger,
        ITraceLogger trace,
        AppSettingsProvider settings)
    {
        _settings = settings;
        _scopes = scopes;
        _config = config;
        _logger = logger;
        _trace = trace;
    }

    private bool OnlyBinary => _config.GetValue("Python:PipOnlyBinary", true);
    private string PipExecutable => _config["Python:PipExecutable"] ?? "pip3";
    private string PythonExecutable => _config["Python:Executable"] ?? "python3";
    private int IntervalSeconds => Math.Max(5, _config.GetValue("Python:ProvisionIntervalSeconds", 15));
    private int InstallTimeoutSeconds =>
        Math.Max(30, _settings.GetInt("Python:PipInstallTimeoutSeconds", 300));

    // Checked every cycle rather than once at startup. Read once, turning provisioning
    // off would have taken effect only on restart, and turning it back on would have
    // needed another one, while the queued packages sat there looking broken.
    // The deployment value is the ceiling; the Admin setting can only turn it off (see
    // PythonProvisioningPolicy, shared with the environment builder).
    internal PythonProvisioningDecision Policy => PythonProvisioningPolicy.Decide(_config, _settings);

    private bool ProvisioningEnabled => Policy.Enabled;

    // The last decision logged, so the policy is logged at startup and whenever it changes.
    private string? _loggedReason;

    private bool CheckPolicy()
    {
        var policy = Policy;
        if (policy.Reason != _loggedReason)
        {
            _loggedReason = policy.Reason;
            _logger.LogInformation("python.pkg.provisioner.policy enabled={Enabled} reason={Reason}",
                policy.Enabled, policy.Reason);
        }
        return policy.Enabled;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Off unless the deployment opts in (PYTHON_PACKAGE_PROVISIONING=true): pip
        // reachable from an Admin screen is a deployment decision, not a default.
        CheckPolicy();

        var siteDir = PythonPackagesLayout.ResolveSiteDir(_config);
        _logger.LogInformation(
            "python.pkg.provisioner.started dir={Dir} only_binary={OnlyBinary} interval={Interval}s",
            siteDir, OnlyBinary, IntervalSeconds);

        var interval = TimeSpan.FromSeconds(IntervalSeconds);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Re-checked each cycle, so switching it off stops the next install
                // rather than the next restart. The loop keeps turning either way:
                // pending rows stay pending and install when it is switched back on.
                if (!CheckPolicy())
                {
                    try { await Task.Delay(TimeSpan.FromSeconds(IntervalSeconds), stoppingToken); }
                    catch (OperationCanceledException) { return; }
                    continue;
                }

                // Drain everything claimable before sleeping: approving five packages
                // at once should not take five sweeps. The policy is checked again before
                // every claim, so turning it off stops the next install.
                await DrainAsync(siteDir, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "python.pkg.provisioner.cycle_failed");
            }

            try { await Task.Delay(interval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }

        _logger.LogInformation("python.pkg.provisioner.stopped");
    }

    /// <summary>Processes claimable rows until none is left or provisioning is turned off.</summary>
    internal Task<int> DrainAsync(string siteDir, CancellationToken ct) =>
        PythonProvisioningPolicy.DrainAsync(CheckPolicy, c => ProvisionOneAsync(siteDir, c), ct);

    // Returns true when a row was processed, so the caller keeps draining.
    internal async Task<bool> ProvisionOneAsync(string siteDir, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var claim = await ClaimNextAsync(db, ct);
        if (claim is null) return false;
        var (module, claimedAt) = claim.Value;

        // Every update below is conditional on this claim (status `installing` and the UpdatedAt the
        // claim wrote): an edit that changes the install, a retry, a revoke or another worker taking
        // over a stale claim changes UpdatedAt, and this worker's outcome must then not overwrite
        // theirs. An update that matches no row means the claim was lost: that is logged, and the
        // outcome is not reported as recorded.
        void ClaimLost(string outcome) =>
            _logger.LogWarning("python.pkg.install.claim_lost id={Id} module={Module} outcome={Outcome} "
                + "reason=row_changed_while_claimed", module.AllowedPythonModuleId, module.Module, outcome);

        async Task<bool> MarkFailedAsync(string error)
        {
            if (await MarkFailedClaimedAsync(db, module.AllowedPythonModuleId, claimedAt, error, ct) == 1) return true;
            ClaimLost("failed");
            return false;
        }

        async Task<bool> MarkReadyClaimedAsync(string? version)
        {
            if (await MarkReadyAsync(db, module.AllowedPythonModuleId, claimedAt, version, ct) == 1) return true;
            ClaimLost("ready");
            return false;
        }

        // Checked again now that the row is claimed and before anything runs: provisioning
        // may have been turned off since the caller looked. The row goes back to pending.
        if (!ProvisioningEnabled)
        {
            if (await ReleaseClaimAsync(db, module.AllowedPythonModuleId, claimedAt, ct) == 1)
                _logger.LogInformation("python.pkg.install.released id={Id} module={Module} reason=provisioning_off",
                    module.AllowedPythonModuleId, module.Module);
            else
                ClaimLost("released");
            return false;
        }

        var spec = string.IsNullOrWhiteSpace(module.PipSpec) ? module.Module : module.PipSpec.Trim();

        // Only an exact name==version pin is installed or marked ready. The API refuses anything
        // else on save; a row saved before that rule (an unpinned name, a range) fails here with
        // the reason rather than installing whatever version the index offers today. Checked for
        // rows that skip the system install too: the environments they target refuse such a spec
        // in their effective requirements anyway, and a ready row should mean a valid pin.
        if (PythonEnvironmentRules.ExactPinProblem(spec) is { } pinProblem)
        {
            await MarkFailedAsync(pinProblem);
            _logger.LogWarning("python.pkg.install.refused id={Id} module={Module} reason=not_exact_pin",
                module.AllowedPythonModuleId, module.Module);
            return true;
        }

        // A row whose install targets do not include the system Python has nothing to
        // install here: the uv environments it targets get it through their effective
        // requirements (PythonEnvironmentBuilderHostedService). It still passes through
        // this queue so it reaches `ready` — the import allowlist is the gate for every
        // interpreter, and it honours `ready` only.
        var plan = PlanSystemInstall(module);
        if (plan.Kind != SystemInstallKind.Install)
        {
            var recorded = plan.Kind == SystemInstallKind.SkipReady
                ? await MarkReadyClaimedAsync(version: null)
                : await MarkFailedAsync(plan.Error!);
            if (recorded)
                _logger.LogInformation(
                    "python.pkg.install.skipped id={Id} module={Module} reason=not_a_system_target outcome={Outcome}",
                    module.AllowedPythonModuleId, module.Module, plan.Kind);
            return true;
        }

        _logger.LogInformation(
            "python.pkg.install.begin id={Id} module={Module} spec={Spec} target={Target}",
            module.AllowedPythonModuleId, module.Module, spec, siteDir);

        // A pip install reaches the network and can hang for its whole timeout. Until
        // now the only sign was the row sitting at `installing` with no way to tell a
        // slow download from a dead process.
        using var trace = _trace.Begin(TraceEvent.CategorySystem, "system.python.install",
            new { module = module.Module, spec, target = siteDir });

        try
        {
            Directory.CreateDirectory(siteDir);

            var install = await InstallAsync(siteDir, spec, ct);
            if (install.Exit != 0)
            {
                await MarkFailedAsync(InstallFailure(install.Exit, install.Stdout, install.Stderr));
                _logger.LogWarning(
                    "python.pkg.install.failed id={Id} module={Module} exit={Exit}",
                    module.AllowedPythonModuleId, module.Module, install.Exit);
                trace.Fail($"pip exited {install.Exit}", new { module = module.Module, spec });
                return true;
            }

            // pip succeeding does not mean the module imports: `pip install pyyaml`
            // gives you `yaml`, and a `ready` row whose name does not import would
            // fail at snippet time — far from where the mistake was made.
            //
            // So ask the installed distribution what it actually provides, rather
            // than making an admin know. python-dateutil imports as dateutil,
            // beautifulsoup4 as bs4, Pillow as PIL: none of those are derivable from
            // the package name, and a lookup table would be wrong for the next one.
            // The distribution knows, and now that it is installed we can ask it.
            var discovered = await DiscoverImportNameAsync(siteDir, spec, ct);
            if (discovered is { Length: > 0 }
                && !string.Equals(discovered, module.Module, StringComparison.OrdinalIgnoreCase))
            {
                var renamed = await RenameModuleAsync(db, module, discovered, claimedAt, ct);
                if (renamed == RenameOutcome.ClaimLost)
                {
                    _logger.LogInformation("python.pkg.install.superseded id={Id} module={Module}",
                        module.AllowedPythonModuleId, module.Module);
                    trace.Fail("superseded", new { module = module.Module, spec });
                    return true;
                }
                if (renamed == RenameOutcome.Taken)
                {
                    await MarkFailedAsync(
                        $"'{spec}' imports as '{discovered}', which is already on the allowlist — "
                        + "remove one of the two rows");
                    trace.Fail($"'{discovered}' already allowed", new { module = module.Module, spec });
                    return true;
                }
                _logger.LogInformation(
                    "python.pkg.import_name id={Id} spec={Spec} module={Module}",
                    module.AllowedPythonModuleId, spec, discovered);
            }

            // Only a bare identifier is ever interpolated into generated Python. A pip
            // row may carry a distribution name, which is not one — `python-dateutil`
            // compiles to a syntax error, `ruamel.yaml` imports something else — so a
            // name discovery could not resolve fails here rather than reaching the
            // interpolation. (Flow Weaver's suite caught this; the charsets make it
            // harmless today, and relying on that reading is how it stops being.)
            if (!ImportNameRegex().IsMatch(module.Module))
            {
                await MarkFailedAsync(
                    $"'{spec}' installed, but the module it provides could not be determined — "
                    + "set the module name by hand (the name a script writes after `import`)");
                _logger.LogWarning(
                    "python.pkg.import_name.unresolved id={Id} spec={Spec}",
                    module.AllowedPythonModuleId, spec);
                trace.Fail("import name unresolved", new { module = module.Module, spec });
                return true;
            }

            var verify = await VerifyImportAsync(siteDir, module.Module, ct);
            if (verify.Exit != 0)
            {
                await MarkFailedAsync(
                    $"installed, but '{module.Module}' did not import — check the module name against the "
                    + $"pip package (pip install pyyaml imports as yaml); {ChildProcessOutput.ClassifyImport(verify.Stderr)}");
                _logger.LogWarning(
                    "python.pkg.verify.failed id={Id} module={Module}",
                    module.AllowedPythonModuleId, module.Module);
                trace.Fail($"installed, but '{module.Module}' did not import",
                    new { module = module.Module, spec });
                return true;
            }

            // Only a bounded, single-line version string is kept: whatever else the import printed is not stored.
            var version = InstalledVersion(verify.Stdout, verify.StdoutTruncated);
            if (!await MarkReadyClaimedAsync(version))
            {
                // Installed, but the row changed while it was claimed: the result is not recorded and
                // not reported as a success. The row's new state (re-queued, revoked, taken over) decides.
                trace.Fail("claim lost before the result was recorded", new { module = module.Module, spec });
                return true;
            }
            _logger.LogInformation(
                "python.pkg.install.ok id={Id} module={Module} version={Version}",
                module.AllowedPythonModuleId, module.Module, version);
            trace.Complete(new { module = module.Module, spec, version });
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutting down mid-install. Leave the row `installing` — the stale-claim
            // window hands it back to the next process rather than recording a
            // failure that never happened.
            throw;
        }
        catch (Exception ex)
        {
            // The stored row and the trace carry a stable classification; the exception itself goes to the server
            // log only (it comes from the backend, the database or the file system, never from pip's output).
            var failure = UnexpectedFailure(ex);
            await MarkFailedAsync(failure);
            _logger.LogError(ex, "python.pkg.install.error id={Id} module={Module}",
                module.AllowedPythonModuleId, module.Module);
            trace.Fail(failure, new { module = module.Module, spec });
            return true;
        }
    }

    internal enum SystemInstallKind { Install, SkipReady, SkipFailed }

    internal sealed record SystemInstallPlan(SystemInstallKind Kind, string? Error = null);

    /// <summary>
    /// What the provisioner does with a claimed row: install it into the system site dir,
    /// or skip that because the row does not target the system Python.
    /// </summary>
    /// <remarks>
    /// Skipping means no pip run, and so no import-name discovery either — that asks the
    /// INSTALLED distribution. A skipped row must therefore already carry the name a
    /// script imports (the API insists on it), and one that somehow does not fails here
    /// rather than reaching the allowlist with a name nothing imports.
    ///
    /// Turning the system target off after an install leaves the package in the site
    /// dir: there is no uninstall. That is deliberate and documented on the admin
    /// screen; the import allowlist, not the files on disk, decides what may be imported.
    /// </remarks>
    internal static SystemInstallPlan PlanSystemInstall(AllowedPythonModule module)
    {
        if (module.InstallInSystem) return new(SystemInstallKind.Install);
        if (!ImportNameRegex().IsMatch(module.Module))
            return new(SystemInstallKind.SkipFailed,
                $"'{module.Module}' is not installed in the system Python, so the name it imports as cannot be "
                + "discovered — revoke it and add it again under the name a script writes after `import`");
        return new(SystemInstallKind.SkipReady);
    }

    // Conditional UPDATE: only the process that flips a claimable row to `installing`
    // wins, so replicas never install the same package concurrently into one volume.
    // Returns the claimed row and the UpdatedAt the claim wrote, which identifies the claim.
    internal static async Task<(AllowedPythonModule Module, DateTime ClaimedAt)?> ClaimNextAsync(AppDbContext db, CancellationToken ct)
    {
        var staleBefore = DateTime.UtcNow - StaleClaim;

        var candidates = await db.AllowedPythonModules.AsNoTracking()
            .Where(m => m.IsActive
                && m.Source == AllowedPythonModule.SourcePip
                && (m.Status == AllowedPythonModule.StatusPending
                    || (m.Status == AllowedPythonModule.StatusInstalling && m.UpdatedAt < staleBefore)))
            .OrderBy(m => m.CreatedAt)
            .Select(m => m.AllowedPythonModuleId)
            .Take(20)
            .ToListAsync(ct);

        foreach (var id in candidates)
        {
            // Truncated to whole microseconds, which is what Postgres stores, so the claim
            // checks on the way out compare like with like.
            var now = DateTime.UtcNow;
            now = new DateTime(now.Ticks - now.Ticks % 10, DateTimeKind.Utc);
            var claimed = await db.AllowedPythonModules
                .Where(m => m.AllowedPythonModuleId == id
                    && (m.Status == AllowedPythonModule.StatusPending
                        || (m.Status == AllowedPythonModule.StatusInstalling && m.UpdatedAt < staleBefore)))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.Status, AllowedPythonModule.StatusInstalling)
                    .SetProperty(m => m.UpdatedAt, now), ct);

            if (claimed == 1)
            {
                var row = await db.AllowedPythonModules.AsNoTracking()
                    .FirstOrDefaultAsync(m => m.AllowedPythonModuleId == id, ct);
                if (row is not null) return (row, now);
            }
        }

        return null;
    }

    // Hands a claimed row back to the queue untouched, only while the claim is still this one.
    internal static Task<int> ReleaseClaimAsync(AppDbContext db, Guid id, DateTime claimedAt, CancellationToken ct) =>
        db.AllowedPythonModules
            .Where(m => m.AllowedPythonModuleId == id && m.Status == AllowedPythonModule.StatusInstalling
                && m.UpdatedAt == claimedAt)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, AllowedPythonModule.StatusPending)
                .SetProperty(m => m.UpdatedAt, DateTime.UtcNow), ct);

    internal static Task<int> MarkReadyAsync(AppDbContext db, Guid id, DateTime claimedAt, string? version, CancellationToken ct) =>
        db.AllowedPythonModules
            .Where(m => m.AllowedPythonModuleId == id && m.Status == AllowedPythonModule.StatusInstalling
                && m.UpdatedAt == claimedAt)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, AllowedPythonModule.StatusReady)
                .SetProperty(m => m.InstalledVersion, version)
                .SetProperty(m => m.Error, (string?)null)
                .SetProperty(m => m.UpdatedAt, DateTime.UtcNow), ct);

    internal static Task<int> MarkFailedClaimedAsync(AppDbContext db, Guid id, DateTime claimedAt, string error, CancellationToken ct) =>
        db.AllowedPythonModules
            .Where(m => m.AllowedPythonModuleId == id && m.Status == AllowedPythonModule.StatusInstalling
                && m.UpdatedAt == claimedAt)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, AllowedPythonModule.StatusFailed)
                .SetProperty(m => m.Error, error)
                .SetProperty(m => m.UpdatedAt, DateTime.UtcNow), ct);

    private Task<ProcessResult> InstallAsync(string targetDir, string spec, CancellationToken ct)
    {
        var cert = PipCert(ChildProcessEnvironment.ConfiguredPassThrough(_config), ChildProcessEnvironment.Host());
        var args = InstallArguments(targetDir, spec, OnlyBinary, cert);

        // The only run that reaches the network: the operator-listed proxy and CA variables go to it alone.
        return RunAsync(PipExecutable, args, pythonPath: null, network: true, InstallTimeoutSeconds, ct);
    }

    /// <summary>
    /// The CA bundle pip is to use: the value of <c>PIP_CERT</c> when the deployment lists it under
    /// ChildProcess:PassThrough and it is set, else null. --isolated makes pip ignore every PIP_* option variable,
    /// this one included, so a listed PIP_CERT is passed as <c>--cert</c> instead; no other PIP_* variable is.
    /// </summary>
    internal static string? PipCert(IReadOnlyList<string> passThrough, System.Collections.IDictionary hostEnvironment)
    {
        if (!passThrough.Contains("PIP_CERT", StringComparer.Ordinal)) return null;
        var value = (hostEnvironment["PIP_CERT"] as string)?.Trim();
        return string.IsNullOrEmpty(value) || value.Contains('\0') ? null : value;
    }

    // The result of pointing a claimed row at the name it actually imports as.
    private enum RenameOutcome { Renamed, Taken, ClaimLost }

    /// <summary>The arguments of one pip install of <paramref name="spec"/> into <paramref name="targetDir"/>.</summary>
    internal static List<string> InstallArguments(string targetDir, string spec, bool onlyBinary, string? cert = null)
    {
        var args = new List<string>
        {
            "install",
            // --isolated: pip ignores the user config file and every PIP_* option variable;
            // PIP_CONFIG_FILE=/dev/null in the child environment (ChildProcessEnvironment)
            // makes it skip the global and site pip.conf too. So nothing outside this
            // argument list (an index, find-links, trusted hosts) changes what is fetched.
            // --no-input replaces PIP_NO_INPUT, which --isolated ignores.
            "--isolated", "--no-input",
            "--target", targetDir,
            // --upgrade so re-approving a pinned version actually replaces what is
            // already in the target dir instead of pip deciding it is satisfied.
            "--upgrade",
            "--break-system-packages", "--no-cache-dir",
            "--no-warn-script-location", "--disable-pip-version-check",
        };
        // A custom CA bundle the deployment passed as PIP_CERT, which --isolated would ignore.
        if (cert is not null) { args.Add("--cert"); args.Add(cert); }
        // Wheels only: never builds or executes an sdist's packaging code.
        if (onlyBinary) { args.Add("--only-binary"); args.Add(":all:"); }
        // One token, an exact pin validated at the API layer and again before the install,
        // passed via ArgumentList so there is no shell to inject into either way.
        args.Add(spec);
        return args;
    }

    /// <summary>
    /// The top-level module an installed distribution provides, or null when it
    /// cannot be determined.
    /// </summary>
    /// <remarks>
    /// Asked of the installed distribution rather than guessed from the package
    /// name, because the two are unrelated often enough to matter and no rule maps
    /// one to the other: python-dateutil imports as dateutil, beautifulsoup4 as bs4,
    /// Pillow as PIL.
    ///
    /// `top_level.txt` first — the file that exists to answer this — then the record
    /// of installed files, taking the first entry that is a package directory or a
    /// top-level module. A distribution shipping several top-level names returns the
    /// one matching the distribution, else the first; approving one name and getting
    /// another is better than approving nothing, and the verify step below still has
    /// to pass.
    ///
    /// Returning null is not a failure: the caller keeps the name the admin gave and
    /// verifies that instead, which is the behaviour that existed before.
    /// </remarks>
    private async Task<string?> DiscoverImportNameAsync(
        string targetDir, string spec, CancellationToken ct)
    {
        // The distribution name is the spec without extras or a version pin.
        var dist = new string(spec.TakeWhile(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.').ToArray());
        if (dist.Length == 0) return null;

        const string Probe = """
            import sys
            from importlib import metadata
            dist = sys.argv[1]
            try:
                d = metadata.distribution(dist)
            except Exception:
                print(""); raise SystemExit(0)
            names = []
            top = d.read_text("top_level.txt")
            if top:
                names = [ln.strip() for ln in top.splitlines() if ln.strip()]
            if not names:
                seen = []
                for f in (d.files or []):
                    parts = str(f).split("/")
                    if parts[0].endswith(".dist-info") or parts[0].endswith(".data"):
                        continue
                    if len(parts) > 1 and parts[1] == "__init__.py":
                        seen.append(parts[0])
                    elif len(parts) == 1 and parts[0].endswith(".py"):
                        seen.append(parts[0][:-3])
                names = list(dict.fromkeys(seen))
            if not names:
                print(""); raise SystemExit(0)
            normalised = dist.replace("-", "_").lower()
            for n in names:
                if n.lower() == normalised:
                    print(n); raise SystemExit(0)
            print(names[0])
            """;

        var result = await RunAsync(
            PythonExecutable, ["-c", Probe, dist], pythonPath: targetDir, network: false, timeoutSeconds: 30, ct);
        // A probe that could not be confirmed stopped fails the provisioning, not just the discovery.
        if (result.Lingering) throw new LingeringProcessException();
        if (result.Exit != 0 || result.StdoutTruncated) return null;

        var name = result.Stdout.Trim();
        return ImportNameRegex().IsMatch(name) ? name : null;
    }

    /// <summary>
    /// Points the row at the name that actually imports. Returns false when another
    /// active row already owns it.
    /// </summary>
    /// <remarks>
    /// The row's identity is its id, not its name, so this is an ordinary update —
    /// and it happens while the row is still `pending`, so no snippet can have seen
    /// the interim name: the allowlist only offers `ready` rows.
    /// </remarks>
    private static async Task<RenameOutcome> RenameModuleAsync(
        AppDbContext db, AllowedPythonModule module, string importName, DateTime claimedAt, CancellationToken ct)
    {
        var taken = await db.AllowedPythonModules.AnyAsync(
            m => m.Module == importName && m.AllowedPythonModuleId != module.AllowedPythonModuleId, ct);
        if (taken) return RenameOutcome.Taken;

        // Only while the claim is still this one; UpdatedAt is left as the claim wrote it, so the
        // updates that follow can still recognise the claim.
        var renamed = await db.AllowedPythonModules
            .Where(m => m.AllowedPythonModuleId == module.AllowedPythonModuleId
                && m.Status == AllowedPythonModule.StatusInstalling && m.UpdatedAt == claimedAt)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Module, importName), ct);
        if (renamed != 1) return RenameOutcome.ClaimLost;
        module.Module = importName;
        return RenameOutcome.Renamed;
    }

    [GeneratedRegex("^[a-z_][a-z0-9_]*$", RegexOptions.IgnoreCase)]
    private static partial Regex ImportNameRegex();

    private Task<ProcessResult> VerifyImportAsync(string targetDir, string module, CancellationToken ct)
    {
        // PYTHONPATH rather than -I here: this probe wants to see the target dir, and
        // it runs our own one-line script, not the user's. The snippet sandbox is the
        // one that must stay isolated, and it adds the same dir explicitly instead.
        var script = VerifyScript(module);
        return RunAsync(PythonExecutable, ["-c", script], pythonPath: targetDir, network: false, timeoutSeconds: 30, ct);
    }

    /// <param name="Lingering">The process (or something it started) could not be confirmed stopped.</param>
    internal sealed record ProcessResult(
        int Exit, string Stdout, string Stderr, bool StdoutTruncated = false, bool Lingering = false);

    /// <summary>A run's processes could not be confirmed stopped; stored as its class name (UnexpectedFailure).</summary>
    internal sealed class LingeringProcessException() : Exception(LingeringNote);

    /// <summary>The note stored when a run's processes could not be confirmed stopped.</summary>
    internal const string LingeringNote = ChildProcessOutput.CleanupUnconfirmedMarker + "that the process and everything it started stopped";

    /// <summary>
    /// A finished run as the provisioner reads it. A run whose processes could not be confirmed stopped is a failure,
    /// whatever its exit code: a survivor may still be writing into the packages directory.
    /// </summary>
    internal static ProcessResult ToResult(ChildProcessExit.Run run, string file, int timeoutSeconds)
    {
        if (!run.Started) return new ProcessResult(-1, string.Empty, ChildProcessOutput.CouldNotStartMarker + Path.GetFileName(file));
        if (!run.Gone) return new ProcessResult(-1, string.Empty, LingeringNote, Lingering: true);
        if (run.TimedOut) return new ProcessResult(-1, string.Empty, $"{ChildProcessOutput.TimedOutMarker}{timeoutSeconds}s");
        return new ProcessResult(run.ExitCode, run.Stdout, run.Stderr, run.StdoutTruncated);
    }

    /// <summary>
    /// The row's error for a failed pip run: the exit code and a fixed classification of why (see
    /// ChildProcessOutput.Classify). Nothing pip printed is stored. Shown to Admins.
    /// </summary>
    internal static string InstallFailure(int exit, string stdout, string stderr) =>
        $"pip install failed (exit {exit}): {ChildProcessOutput.Describe(Classify(stdout, stderr))}";

    // stderr first (pip and uv report there, and the backend writes its own markers there), then stdout.
    internal static ChildProcessOutput.Failure Classify(string stdout, string stderr) =>
        ChildProcessOutput.Classify(stderr) is var f and not ChildProcessOutput.Failure.Unrecognized
            ? f
            : ChildProcessOutput.Classify(stdout);

    /// <summary>The stored text for an exception during provisioning: its class only, never its message.</summary>
    internal static string UnexpectedFailure(Exception ex) => $"provisioning failed ({ex.GetType().Name})";

    /// <summary>The longest version string kept from the verify probe.</summary>
    internal const int MaxVersionChars = 64;

    /// <summary>The line the verify probe prints right before the version, so the version is never confused with
    /// anything the module printed while importing.</summary>
    internal const string VersionMarker = "@@nashira-installed-version@@";

    /// <summary>
    /// The verify probe: imports <paramref name="module"/> (a validated identifier), then prints an empty line (ending
    /// any partial line the import left), the marker, and the version on the line after it, empty when the module
    /// has no string <c>__version__</c>.
    /// </summary>
    internal static string VerifyScript(string module) =>
        $"import {module} as _m\n"
        + "_v = getattr(_m, '__version__', '')\n"
        + "print()\n"
        + $"print('{VersionMarker}')\n"
        + "print(_v if isinstance(_v, str) else '')\n";

    /// <summary>
    /// The installed version from the verify probe's stdout: the line directly after the LAST marker, which must be the
    /// final line of the output (nothing printed after it), when it is a PEP 440-style version of at most
    /// <see cref="MaxVersionChars"/> characters. An explicitly empty version is no version: earlier lines are never
    /// read in its place. Output that was cut, has no marker, or has anything after the version line gives null.
    /// </summary>
    internal static string? InstalledVersion(string stdout, bool truncated)
    {
        if (truncated || string.IsNullOrEmpty(stdout)) return null;
        var lines = stdout.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
        // print() ends the output with a newline: one trailing empty element.
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        var marker = lines.FindLastIndex(l => l == VersionMarker);
        // The marker, then exactly one line (the version, possibly empty), then the end.
        if (marker < 0 || marker != lines.Count - 2) return null;
        var version = lines[^1].Trim();
        return version.Length is > 0 and <= MaxVersionChars && VersionRegex().IsMatch(version) ? version : null;
    }

    // PEP 440 public versions (optional epoch, release, pre, post, dev, local), case-insensitive, an optional leading v.
    [GeneratedRegex(
        @"^v?(?:[0-9]+!)?[0-9]+(?:\.[0-9]+)*(?:[-_.]?(?:a|b|c|rc|alpha|beta|pre|preview)[-_.]?[0-9]*)?(?:-[0-9]+|[-_.]?(?:post|rev|r)[-_.]?[0-9]*)?(?:[-_.]?dev[-_.]?[0-9]*)?(?:\+[a-z0-9]+(?:[-_.][a-z0-9]+)*)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VersionRegex();

    // At most this much of each stream is kept (the end of it: pip explains a failure last).
    internal const int MaxCapturedChars = 256 * 1024;

    /// <summary>
    /// The complete environment of a pip or probe process: the base allowlist (PATH, locale, TZ, TMPDIR),
    /// PIP_NO_INPUT=1, PYTHONPATH only for a probe (the target dir), and only for a run that reaches the network the
    /// proxy and CA variables listed under ChildProcess:PassThrough.
    /// </summary>
    internal static Dictionary<string, string> ChildEnvironment(
        System.Collections.IDictionary hostEnvironment, string? pythonPath, IEnumerable<string>? passThrough) =>
        ChildProcessEnvironment.Build(ChildProcessSite.PackageProvisioner, hostEnvironment,
            pythonPath is null ? null : new Dictionary<string, string> { ["PYTHONPATH"] = pythonPath },
            passThrough);

    internal static ChildProcessStart BuildStartInfo(
        string file, IReadOnlyList<string> args, System.Collections.IDictionary hostEnvironment, string? pythonPath,
        IEnumerable<string>? passThrough) =>
        ChildProcessEnvironment.CreateStartInfo(ChildProcessSite.PackageProvisioner, file, args,
            ChildEnvironment(hostEnvironment, pythonPath, passThrough), passThrough: passThrough);

    // One deadline covers the child's exit and the end of its output; on the timeout or a shutdown the whole tree is
    // stopped (ChildProcessExit), so neither pip nor anything it left holding a pipe outlives the run.
    private async Task<ProcessResult> RunAsync(
        string file, IReadOnlyList<string> args, string? pythonPath, bool network,
        int timeoutSeconds, CancellationToken ct)
    {
        var passThrough = network ? ChildProcessEnvironment.ConfiguredPassThrough(_config) : null;
        var launch = BuildStartInfo(file, args, ChildProcessEnvironment.Host(), pythonPath, passThrough);

        var run = await ChildProcessExit.RunAsync(launch, TimeSpan.FromSeconds(timeoutSeconds),
            new ChildProcessExit.OutputLimit(MaxCapturedChars, KeepTail: true), ct);
        if (!run.Gone) _logger.LogError("python.pkg.kill_incomplete file={File}", Path.GetFileName(file));
        return ToResult(run, file, timeoutSeconds);
    }
}
