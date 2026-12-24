using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Configuration.Modules;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Settings;
using nashira_backend.Services.Trace;
using nashira_backend.Services.Worker;
using nashira_backend.Services.Worker.Python;

namespace nashira_backend.BackgroundServices;

// Builds the Python environments admins define, with uv, at runtime.
//
// Modelled on PythonPackageProvisionerHostedService and deliberately the same shape:
// the same claim (a conditional UPDATE, so several replicas never build one environment
// twice), the same on/off setting (Python:PackageProvisioningEnabled — it is the same
// decision, "may an admin screen make this server install packages"), the same
// wheels-only default (Python:PipOnlyBinary), the same trace and timeout handling.
//
//     uv venv <envs>/<name>.<id>.tmp --python <version|python3> --relocatable
//     uv pip install --python <tmp>/bin/python -r <effective requirements> [--only-binary :all:]
//     uv pip freeze --python <tmp>/bin/python
//
// then the finished build is renamed to <envs>/<name>.<id> and the symlink
// <envs>/<name> is swapped onto it with one rename(2). An execution resolves the link
// to a concrete build before it starts (PythonEnvironmentResolver), so it never sees a
// half-built environment, and a rebuild never pulls files out from under it: the
// previous build is kept until the one after.
//
// The effective requirements are the row's own Requirements plus the pip specs of
// the active allowlist rows that target the environment (python_module_environments),
// deduplicated — see PythonEnvironmentRules.EffectiveRequirements. They are what is
// installed and what RequirementsHash is computed over.
//
// A failed build marks the row `failed` and leaves the previous good build where it
// was. The row itself is not usable while failed (only `ready` is), but rebuilding
// after fixing the requirements does not start from nothing.
//
// Runs OUTSIDE the snippet sandbox: this process has network, and uv needs it.
//
// Owned by core (HostedServiceCatalog) because its consumers span two capabilities —
// the SSH runner (fleet) and python_snippet (automation) — and the catalog cannot say
// "either". It checks that one of them is enabled, the way RetentionHostedService
// checks the capabilities whose rows it prunes, and otherwise builds nothing.
public sealed class PythonEnvironmentBuilderHostedService : BackgroundService
{
    // A claim older than this belonged to a process that died mid-build. Longer than
    // the provisioner's: an environment is several packages, not one.
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(30);

    private readonly IServiceScopeFactory _scopes;
    private readonly ITraceLogger _trace;
    private readonly AppSettingsProvider _settings;
    private readonly IConfiguration _config;
    private readonly ILogger<PythonEnvironmentBuilderHostedService> _logger;
    private readonly ModuleSelection? _modules;
    private readonly string _claimant = $"{Environment.MachineName}:{Environment.ProcessId}";

    public PythonEnvironmentBuilderHostedService(
        IServiceScopeFactory scopes,
        IConfiguration config,
        ILogger<PythonEnvironmentBuilderHostedService> logger,
        ITraceLogger trace,
        AppSettingsProvider settings,
        ModuleSelection? modules = null)
    {
        _scopes = scopes;
        _config = config;
        _logger = logger;
        _trace = trace;
        _settings = settings;
        _modules = modules;
    }

    // Nothing in a deployment without devices or the workflow engine can run Python
    // through an environment, so nothing is installed for it.
    private bool HasConsumer =>
        _modules is null
        || _modules.IsEnabled(ModuleId.Fleet)
        || _modules.IsEnabled(ModuleId.Automation);

    private bool OnlyBinary => _config.GetValue("Python:PipOnlyBinary", true);
    private string UvExecutable => _config["Python:UvExecutable"] ?? "uv";
    private string PythonExecutable => _config["Python:Executable"] ?? "python3";
    private int IntervalSeconds => Math.Max(5, _config.GetValue("Python:ProvisionIntervalSeconds", 15));
    // Per uv step. Not a settings-screen row: that catalog only lists settings of
    // modules a deployment may switch off, and this belongs to core.
    private int BuildTimeoutSeconds => ClampBuildTimeoutSeconds(_config.GetValue("Python:EnvBuildTimeoutSeconds", 900));

    // A uv step gets at least a minute and at most a day: the value is read before any process starts, so an
    // out-of-range setting can never fail a build after uv was launched.
    internal const int MinBuildTimeoutSeconds = 60;
    internal const int MaxBuildTimeoutSeconds = 24 * 60 * 60;

    internal static int ClampBuildTimeoutSeconds(int configured) =>
        Math.Clamp(configured, MinBuildTimeoutSeconds, MaxBuildTimeoutSeconds);

    private bool ProvisioningEnabled => _settings.GetBool("Python:PackageProvisioningEnabled", true);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!HasConsumer)
        {
            _logger.LogInformation("python.env.builder.disabled reason=no_fleet_or_automation");
            return;
        }
        if (!ProvisioningEnabled)
            _logger.LogInformation("python.env.builder.disabled reason=setting");

        var envsDir = PythonPackagesLayout.ResolveEnvsDir(_config);
        _logger.LogInformation(
            "python.env.builder.started dir={Dir} only_binary={OnlyBinary} interval={Interval}s",
            envsDir, OnlyBinary, IntervalSeconds);

        var interval = TimeSpan.FromSeconds(IntervalSeconds);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Re-checked every cycle, like the provisioner: switching it off stops the
                // next build, and pending rows build when it is switched back on.
                if (ProvisioningEnabled)
                {
                    while (!stoppingToken.IsCancellationRequested && await BuildOneAsync(envsDir, stoppingToken))
                    {
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "python.env.builder.cycle_failed");
            }

            try { await Task.Delay(interval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }

        _logger.LogInformation("python.env.builder.stopped");
    }

    // Returns true when a row was processed, so the caller keeps draining.
    private async Task<bool> BuildOneAsync(string envsDir, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var claim = await ClaimNextAsync(db, ct);
        if (claim is null) return false;
        var (env, claimedAt) = claim.Value;

        if (!PythonEnvironmentRules.IsValidName(env.Name))
        {
            // The API never writes such a name; a hand-edited row must not reach a path.
            await MarkFailedAsync(db, env.PythonEnvironmentId, claimedAt, $"invalid environment name '{env.Name}'", ct);
            return true;
        }

        // The EFFECTIVE requirements: the environment's own list plus the pip specs of
        // the allowlist rows that target it. One file, one install, one hash — so the
        // build is reproducible from the definition and ResolvedPackages lists what the
        // allowlist added, instead of packages pip-installed into the venv on the side.
        var included = await PythonEnvironmentService.IncludedSpecsAsync(db, env.PythonEnvironmentId, ct);
        var requirements = PythonEnvironmentRules.EffectiveRequirements(env.Requirements, included);
        var hash = PythonEnvironmentRules.Hash(env.PythonVersion, requirements);
        var buildId = Guid.NewGuid().ToString("N")[..8];
        var finalDir = Path.Combine(envsDir, $"{env.Name}.{buildId}");
        var tmpDir = finalDir + ".tmp";
        var requirementsFile = Path.Combine(envsDir, $".{env.Name}.{buildId}.requirements.txt");

        _logger.LogInformation(
            "python.env.build.begin id={Id} name={Name} python={Python} hash={Hash} included={Included}",
            env.PythonEnvironmentId, env.Name, env.PythonVersion ?? "system", hash[..12], included.Count);

        using var trace = _trace.Begin(TraceEvent.CategorySystem, "system.python.env_build",
            new { name = env.Name, python = env.PythonVersion ?? "system", hash });

        // Whether every uv process this build started is confirmed stopped. Carried across every way out (a failed
        // step, a superseded build, the caller's cancellation, an exception): the build directory is removed only
        // while it is true, never from under a process that may still be using it.
        var cleanup = new ChildProcessExit.CleanupState();

        try
        {
            Directory.CreateDirectory(envsDir);
            await File.WriteAllTextAsync(requirementsFile, requirements + "\n", ct);

            // --relocatable: entry-point scripts (ansible-playbook, netmiko's CLI tools)
            // get a shebang relative to themselves instead of the absolute .tmp path,
            // which would no longer exist once the build is renamed into place.
            var venv = await RunAsync(UvExecutable,
                ["venv", tmpDir, "--python", env.PythonVersion ?? PythonExecutable, "--relocatable", "--no-config"],
                cleanup, ct);
            if (venv.Exit != 0)
                return await FailBuildAsync(db, env, claimedAt, "uv venv", venv, tmpDir, cleanup, trace, ct);

            var tmpPython = PythonPackagesLayout.Interpreter(tmpDir);
            var installArgs = new List<string>
            {
                "pip", "install", "--python", tmpPython, "-r", requirementsFile, "--no-config",
            };
            // Wheels only: never builds, and so never executes, an sdist's packaging code.
            if (OnlyBinary) { installArgs.Add("--only-binary"); installArgs.Add(":all:"); }
            var install = await RunAsync(UvExecutable, installArgs, cleanup, ct);
            if (install.Exit != 0)
                return await FailBuildAsync(db, env, claimedAt, "uv pip install", install, tmpDir, cleanup, trace, ct);

            var freeze = await RunAsync(UvExecutable, ["pip", "freeze", "--python", tmpPython, "--no-config"], cleanup, ct);
            if (freeze.Exit != 0)
                return await FailBuildAsync(db, env, claimedAt, "uv pip freeze", freeze, tmpDir, cleanup, trace, ct);
            // The package list is stored as the build's record: a cut one would be wrong, not just short.
            var resolved = ResolvedPackages(freeze.Stdout, freeze.StdoutTruncated);
            if (resolved is null)
                return await FailBuildAsync(db, env, claimedAt, "uv pip freeze",
                    new ProcessResult(-1, string.Empty, ChildProcessOutput.OutputLimitMarker + " the output limit"), tmpDir, cleanup, trace, ct);

            // Still ours, and still what the row describes? An edit or a rebuild while uv
            // ran released the claim; an allowlist change altered the effective
            // requirements. Either way that definition is built on the next sweep, and this
            // build is thrown away rather than swapped in under a row it no longer matches.
            var state = await PythonEnvironmentService.CheckBuildClaimAsync(
                db, env.PythonEnvironmentId, _claimant, claimedAt, hash, ct);
            if (state != BuildClaimState.Current)
            {
                DeleteBuildDirectory(tmpDir, cleanup, env, "superseded");
                if (state == BuildClaimState.DefinitionChanged)
                    await RequeueAsync(db, env.PythonEnvironmentId, claimedAt, ct);
                trace.Fail("superseded", new { name = env.Name });
                _logger.LogInformation("python.env.build.superseded id={Id} name={Name} reason={Reason}",
                    env.PythonEnvironmentId, env.Name, state);
                return true;
            }

            Directory.Move(tmpDir, finalDir);
            var previous = SwapInto(envsDir, env.Name, finalDir);
            PruneOldBuilds(envsDir, env.Name, keep: [finalDir, previous], _logger);

            var marked = await db.PythonEnvironments
                .Where(e => e.PythonEnvironmentId == env.PythonEnvironmentId
                    && e.Status == PythonEnvironment.StatusBuilding
                    && e.ClaimedBy == _claimant && e.ClaimedAt == claimedAt)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(e => e.Status, PythonEnvironment.StatusReady)
                    .SetProperty(e => e.ResolvedPackages, resolved)
                    .SetProperty(e => e.RequirementsHash, hash)
                    .SetProperty(e => e.BuiltAt, DateTime.UtcNow)
                    .SetProperty(e => e.LastError, (string?)null)
                    .SetProperty(e => e.ClaimedBy, (string?)null)
                    .SetProperty(e => e.ClaimedAt, (DateTime?)null)
                    .SetProperty(e => e.UpdatedAt, DateTime.UtcNow), ct);

            _logger.LogInformation(
                "python.env.build.ok id={Id} name={Name} packages={Count} marked={Marked}",
                env.PythonEnvironmentId, env.Name, resolved.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length,
                marked);
            trace.Complete(new { name = env.Name, hash });
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutting down mid-build. Leave the row `building`; the stale-claim window
            // hands it to the next process instead of recording a failure that was not one. The build directory goes
            // only if every uv process was confirmed stopped (ChildProcessExit records that before it rethrows).
            DeleteBuildDirectory(tmpDir, cleanup, env, "cancelled");
            throw;
        }
        catch (Exception ex)
        {
            // Also reached when recording a failure itself failed (a database error): the same rule holds.
            DeleteBuildDirectory(tmpDir, cleanup, env, "error");
            // The stored row and the trace carry a stable classification; the exception itself goes to the server
            // log only (it comes from the backend, the database or the file system, never from uv's output).
            var failure = UnexpectedFailure(ex);
            await MarkFailedAsync(db, env.PythonEnvironmentId, claimedAt, failure, ct);
            _logger.LogError(ex, "python.env.build.error id={Id} name={Name}", env.PythonEnvironmentId, env.Name);
            trace.Fail(failure, new { name = env.Name });
            return true;
        }
        finally
        {
            try { File.Delete(requirementsFile); } catch { /* best effort */ }
        }
    }

    private async Task<bool> FailBuildAsync(
        AppDbContext db, PythonEnvironment env, DateTime claimedAt, string step, ProcessResult result,
        string tmpDir, ChildProcessExit.CleanupState cleanup, ITraceScope trace, CancellationToken ct)
    {
        // Never published either way (only a successful build is swapped in). Removed unless a process uv started
        // could not be confirmed stopped: then it stays for an operator (or a later prune) rather than being pulled
        // out from under a survivor.
        if (KeepsBuildDirectory(result)) cleanup.Unconfirmed();
        DeleteBuildDirectory(tmpDir, cleanup, env, step);
        var error = BuildFailure(step, result.Exit, result.Stdout, result.Stderr);
        await MarkFailedAsync(db, env.PythonEnvironmentId, claimedAt, error, ct);
        _logger.LogWarning("python.env.build.failed id={Id} name={Name} step={Step} exit={Exit}",
            env.PythonEnvironmentId, env.Name, step, result.Exit);
        trace.Fail($"{step} exited {result.Exit}", new { name = env.Name });
        return true;
    }

    // Conditional UPDATE: only the process that flips a claimable row to `building`
    // wins, so replicas sharing the volume never build the same environment at once.
    private async Task<(PythonEnvironment Env, DateTime ClaimedAt)?> ClaimNextAsync(AppDbContext db, CancellationToken ct)
    {
        var staleBefore = DateTime.UtcNow - StaleClaim;

        var candidates = await db.PythonEnvironments.AsNoTracking()
            .Where(e => e.IsActive
                && (e.Status == PythonEnvironment.StatusPending
                    || (e.Status == PythonEnvironment.StatusBuilding
                        && (e.ClaimedAt == null || e.ClaimedAt < staleBefore))))
            .OrderBy(e => e.UpdatedAt)
            .Select(e => e.PythonEnvironmentId)
            .Take(20)
            .ToListAsync(ct);

        foreach (var id in candidates)
        {
            // Truncated to whole microseconds, which is what Postgres stores, so the
            // equality check on the way out compares like with like.
            var now = DateTime.UtcNow;
            now = new DateTime(now.Ticks - now.Ticks % 10, DateTimeKind.Utc);
            var claimed = await db.PythonEnvironments
                .Where(e => e.PythonEnvironmentId == id && e.IsActive
                    && (e.Status == PythonEnvironment.StatusPending
                        || (e.Status == PythonEnvironment.StatusBuilding
                            && (e.ClaimedAt == null || e.ClaimedAt < staleBefore))))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(e => e.Status, PythonEnvironment.StatusBuilding)
                    .SetProperty(e => e.ClaimedBy, _claimant)
                    .SetProperty(e => e.ClaimedAt, now)
                    .SetProperty(e => e.UpdatedAt, now), ct);

            if (claimed == 1)
            {
                var row = await db.PythonEnvironments.AsNoTracking()
                    .FirstOrDefaultAsync(e => e.PythonEnvironmentId == id, ct);
                if (row is not null) return (row, now);
            }
        }

        return null;
    }

    // The claim is still ours but the definition moved on underneath the build: hand
    // the row back to the queue so the current definition is built next.
    private Task RequeueAsync(AppDbContext db, Guid id, DateTime claimedAt, CancellationToken ct) =>
        db.PythonEnvironments
            .Where(e => e.PythonEnvironmentId == id
                && e.Status == PythonEnvironment.StatusBuilding
                && e.ClaimedBy == _claimant && e.ClaimedAt == claimedAt)
            .ExecuteUpdateAsync(s => s
                .SetProperty(e => e.Status, PythonEnvironment.StatusPending)
                .SetProperty(e => e.ClaimedBy, (string?)null)
                .SetProperty(e => e.ClaimedAt, (DateTime?)null)
                .SetProperty(e => e.UpdatedAt, DateTime.UtcNow), ct);

    // Only while the claim is still ours: an edit that re-queued the row must not be
    // overwritten with the failure of the definition it replaced.
    private Task MarkFailedAsync(AppDbContext db, Guid id, DateTime claimedAt, string error, CancellationToken ct) =>
        db.PythonEnvironments
            .Where(e => e.PythonEnvironmentId == id
                && e.Status == PythonEnvironment.StatusBuilding
                && e.ClaimedBy == _claimant && e.ClaimedAt == claimedAt)
            .ExecuteUpdateAsync(s => s
                .SetProperty(e => e.Status, PythonEnvironment.StatusFailed)
                .SetProperty(e => e.LastError, error)
                .SetProperty(e => e.ClaimedBy, (string?)null)
                .SetProperty(e => e.ClaimedAt, (DateTime?)null)
                .SetProperty(e => e.UpdatedAt, DateTime.UtcNow), ct);

    // Points <envs>/<name> at the new build and returns the build it pointed at before
    // (null when there was none).
    //
    // On Linux the link is replaced by rename(2) of a freshly made link onto it, which is
    // atomic: a reader resolving the path gets the old build or the new one, never
    // nothing. Elsewhere (a developer's Windows machine, where symlinks need privileges)
    // the build directory is moved into place, which is not atomic and does not need to be.
    private static string? SwapInto(string envsDir, string name, string buildDir)
    {
        var link = Path.Combine(envsDir, name);
        var previous = PythonEnvironmentResolver.ResolveBuildDir(link);
        previous = string.Equals(previous, link, StringComparison.Ordinal) ? null : previous;

        if (OperatingSystem.IsWindows())
        {
            if (Directory.Exists(link)) Directory.Delete(link, recursive: true);
            Directory.Move(buildDir, link);
            return null;
        }

        // A plain directory at the link's path (left by a hand-made environment) cannot
        // be renamed over; move it aside so the swap below can happen.
        var existing = new DirectoryInfo(link);
        if (existing.Exists && existing.LinkTarget is null)
        {
            var aside = $"{link}.legacy-{Guid.NewGuid().ToString("N")[..8]}";
            Directory.Move(link, aside);
            previous = aside;
        }

        var tmpLink = Path.Combine(envsDir, $".{name}.{Guid.NewGuid().ToString("N")[..8]}.link");
        // Relative target, so the volume can be mounted elsewhere and still resolve.
        Directory.CreateSymbolicLink(tmpLink, Path.GetFileName(buildDir));
        if (Rename(tmpLink, link) != 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            try { File.Delete(tmpLink); } catch { /* best effort */ }
            throw new IOException($"could not swap {link} onto {buildDir} (errno {errno})");
        }
        return previous;
    }

    [DllImport("libc", EntryPoint = "rename", SetLastError = true)]
    private static extern int Rename(string oldPath, string newPath);

    // Keeps the current build and the one before it — a job that resolved the previous
    // build just before the swap is still running on it — and removes older ones and
    // any abandoned .tmp of this environment. A directory retained because a process an
    // earlier build started could not be confirmed stopped is never removed here (see
    // IsRetained): that survivor may still be using it, across restarts too.
    internal static void PruneOldBuilds(string envsDir, string name, IEnumerable<string?> keep, ILogger logger)
    {
        var kept = new HashSet<string>(keep.Where(k => k is not null).Select(k => Path.GetFullPath(k!)),
            StringComparer.Ordinal);
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(envsDir, name + ".*"))
            {
                var info = new DirectoryInfo(dir);
                if (info.LinkTarget is not null) continue;
                if (kept.Contains(Path.GetFullPath(dir))) continue;
                // Names have no dots, so `<name>.` cannot be the start of another
                // environment's directory; still, only what this service creates —
                // `<name>.<8 hex>[.tmp]` and `<name>.legacy-…` — is ever removed.
                var suffix = info.Name[(name.Length + 1)..];
                var isBuild = suffix.Length >= 8 && suffix[..8].All(Uri.IsHexDigit);
                if (!isBuild && !suffix.StartsWith("legacy-", StringComparison.Ordinal)) continue;
                if (IsRetained(dir))
                {
                    logger.LogWarning("python.env.prune_skipped_retained name={Name} dir={Dir} marker={Marker}",
                        name, info.Name, HasRetainedMarker(dir));
                    continue;
                }
                TryDeleteDirectory(dir);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "python.env.prune_failed name={Name}", name);
        }
    }

    /// <summary>
    /// The file written into a build directory kept because a process the build started could not be confirmed
    /// stopped. On disk, so it outlives this process: pruning skips the directory until an operator removes it.
    /// </summary>
    internal const string RetainedMarkerFile = ".nashira-cleanup-unconfirmed";

    // Every build directory this process retained (normalized full paths). It protects a directory whose marker could
    // not be written (a full disk or a permission error) for as long as this process runs; the marker covers restarts.
    private static readonly ConcurrentDictionary<string, byte> RetainedInProcess = new(StringComparer.Ordinal);

    /// <summary>Whether <paramref name="dir"/> was retained: by this process (whether or not its marker could be
    /// written), or by any process that wrote <see cref="RetainedMarkerFile"/> into it.</summary>
    internal static bool IsRetained(string dir) =>
        RetainedInProcess.ContainsKey(NormalizedPath(dir)) || HasRetainedMarker(dir);

    private static string NormalizedPath(string dir) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));

    private static bool HasRetainedMarker(string dir) => File.Exists(Path.Combine(dir, RetainedMarkerFile));

    /// <summary>
    /// Marks <paramref name="dir"/> retained. It is recorded in memory first, so pruning in this process skips it even
    /// when the marker cannot be written. The directory is created when the build had not made it yet, so a survivor
    /// that creates it later still finds it marked. False when the marker could not be written.
    /// </summary>
    internal static bool RetainBuildDirectory(string dir)
    {
        RetainedInProcess.TryAdd(NormalizedPath(dir), 0);
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, RetainedMarkerFile),
                "A process this build started could not be confirmed stopped. Remove this directory by hand once it has.\n");
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Whether a build directory may be removed: only when every process the build started is confirmed
    /// stopped.</summary>
    internal static bool MayDeleteBuildDirectory(ChildProcessExit.CleanupState cleanup) => cleanup.Confirmed;

    private void DeleteBuildDirectory(string dir, ChildProcessExit.CleanupState cleanup, PythonEnvironment env, string reason)
    {
        if (MayDeleteBuildDirectory(cleanup))
        {
            TryDeleteDirectory(dir);
            return;
        }
        var marked = RetainBuildDirectory(dir);
        _logger.LogError("python.env.build.dir_kept id={Id} name={Name} reason={Reason} marked={Marked}",
            env.PythonEnvironmentId, env.Name, reason, marked);
        if (!marked)
            _logger.LogError(
                "python.env.build.retain_marker_failed id={Id} name={Name} protected=in_process_until_restart",
                env.PythonEnvironmentId, env.Name);
    }

    private static void TryDeleteDirectory(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch { /* best effort; the next prune retries */ }
    }

    /// <param name="Lingering">The process (or something it started) could not be confirmed stopped.</param>
    internal sealed record ProcessResult(
        int Exit, string Stdout, string Stderr, bool StdoutTruncated = false, bool Lingering = false);

    /// <summary>The note stored when a run's processes could not be confirmed stopped.</summary>
    internal const string LingeringNote = ChildProcessOutput.CleanupUnconfirmedMarker + "that the process and everything it started stopped";

    /// <summary>
    /// A finished uv run as the builder reads it. A run whose processes could not be confirmed stopped is a failure,
    /// whatever its exit code, and its build directory is kept (see <see cref="KeepsBuildDirectory"/>): a survivor may
    /// still be using it.
    /// </summary>
    internal static ProcessResult ToResult(ChildProcessExit.Run run, string file, int timeoutSeconds)
    {
        if (!run.Started) return new ProcessResult(-1, string.Empty, ChildProcessOutput.CouldNotStartMarker + Path.GetFileName(file));
        if (!run.Gone) return new ProcessResult(-1, string.Empty, LingeringNote, Lingering: true);
        if (run.TimedOut) return new ProcessResult(-1, string.Empty, $"{ChildProcessOutput.TimedOutMarker}{timeoutSeconds}s");
        return new ProcessResult(run.ExitCode, run.Stdout, run.Stderr, run.StdoutTruncated);
    }

    /// <summary>Whether a failed build's directory is left where it is: only when a process may still be using it.</summary>
    internal static bool KeepsBuildDirectory(ProcessResult result) => result.Lingering;

    /// <summary>
    /// The row's error for a failed uv step: the step (the backend's own name for it), the exit code and a fixed
    /// classification of why (see ChildProcessOutput.Classify). Nothing uv printed is stored.
    /// </summary>
    internal static string BuildFailure(string step, int exit, string stdout, string stderr) =>
        $"{step} failed (exit {exit}): {ChildProcessOutput.Describe(PythonPackageProvisionerHostedService.Classify(stdout, stderr))}";

    /// <summary>The stored text for an exception during a build: its class only, never its message.</summary>
    internal static string UnexpectedFailure(Exception ex) => $"build failed ({ex.GetType().Name})";

    /// <summary>The package list from a successful <c>uv pip freeze</c>, or null when its output was cut (a cut list
    /// would be a wrong record of the build, not just a short one).</summary>
    internal static string? ResolvedPackages(string stdout, bool truncated) => truncated ? null : stdout.Trim();

    // At most this much of each stream is kept (the end of it: uv explains a failure last). The freeze output, the
    // only stdout that is used on success, is one line per package.
    internal const int MaxCapturedChars = 1024 * 1024;

    /// <summary>
    /// The complete environment of a uv process: the base allowlist (PATH, locale, TZ, TMPDIR), NO_COLOR and
    /// UV_NO_CONFIG, the cache and interpreter directories (the host's values when set, else under the packages
    /// root), and the proxy and CA variables listed under ChildProcess:PassThrough. Not the image's PYTHONPATH: it
    /// points at the SSH runner's modules and would leak onto sys.path of every probe uv runs.
    /// </summary>
    internal static Dictionary<string, string> ChildEnvironment(
        System.Collections.IDictionary hostEnvironment, string packagesRoot, IEnumerable<string>? passThrough)
    {
        // The image sets both under the persistent volume; a deployment that does not
        // still gets them there instead of in a home directory the app user may not have.
        string Dir(string name, string fallback) =>
            ChildProcessEnvironment.Lookup(hostEnvironment, name) is { Length: > 0 } value
                ? value
                : Path.Combine(packagesRoot, fallback);
        return ChildProcessEnvironment.Build(ChildProcessSite.EnvironmentBuilder, hostEnvironment,
            new Dictionary<string, string>
            {
                ["UV_CACHE_DIR"] = Dir("UV_CACHE_DIR", PythonPackagesLayout.UvCacheDirName),
                ["UV_PYTHON_INSTALL_DIR"] = Dir("UV_PYTHON_INSTALL_DIR", PythonPackagesLayout.UvPythonDirName),
            },
            passThrough);
    }

    internal static ChildProcessStart BuildStartInfo(
        string file, IReadOnlyList<string> args, System.Collections.IDictionary hostEnvironment, string packagesRoot,
        IEnumerable<string>? passThrough) =>
        ChildProcessEnvironment.CreateStartInfo(ChildProcessSite.EnvironmentBuilder, file, args,
            ChildEnvironment(hostEnvironment, packagesRoot, passThrough), passThrough: passThrough);

    // One deadline covers uv's exit and the end of its output; on the timeout or a shutdown the whole tree is stopped
    // (ChildProcessExit), so neither uv nor anything it left holding a pipe outlives the step.
    private async Task<ProcessResult> RunAsync(
        string file, IReadOnlyList<string> args, ChildProcessExit.CleanupState cleanup, CancellationToken ct)
    {
        var launch = BuildStartInfo(file, args, ChildProcessEnvironment.Host(), PythonPackagesLayout.ResolveRoot(_config),
            ChildProcessEnvironment.ConfiguredPassThrough(_config));

        var run = await ChildProcessExit.RunAsync(launch, TimeSpan.FromSeconds(BuildTimeoutSeconds),
            new ChildProcessExit.OutputLimit(MaxCapturedChars, KeepTail: true), ct, cleanup: cleanup);
        if (!run.Gone) _logger.LogError("python.env.kill_incomplete file={File}", Path.GetFileName(file));
        return ToResult(run, file, BuildTimeoutSeconds);
    }
}
