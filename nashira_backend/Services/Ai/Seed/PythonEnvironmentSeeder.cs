using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using nashira_backend.BackgroundServices;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Worker.Python;

namespace nashira_backend.Services.Ai.Seed;

// Seeds `ssh-legacy`, so a device whose SSH server only offers `ssh-rsa` works out of
// the box instead of after someone works out why.
//
// paramiko 5 removed the `ssh-rsa` host key algorithm entirely, and the image's system
// Python has paramiko 5. A switch such as Extreme EXOS on OpenSSH 8.1 offers nothing
// else, so every connection to it failed with
//   IncompatiblePeer: Incompatible ssh peer (no acceptable host key)
// paramiko 4.0 still negotiates it. This environment pins paramiko 4.0.0 and is the SSH
// fallback: the runner retries a connection that fails that way once with it.
//
// The row is seeded only when the table is EMPTY, soft-deleted rows included. An admin
// who deleted or renamed the seeded environment decided something, and a restart must
// not undo it.
//
// The image pre-builds this environment (deploy/Dockerfile, from the hashed
// deploy/python/requirements-ssh-legacy.txt) outside the persistent volume. On every
// start AdoptPrebuiltAsync points <envs>/ssh-legacy at that build and marks the row ready
// when the row still has the seeded definition and is not already usable, so the SSH
// fallback works with runtime provisioning off. An adoption that could not finish at
// startup (the row under a live claim, or contended) is retried by the environment
// builder's loop until it settles, whatever the provisioning policy.
public static partial class PythonEnvironmentSeeder
{
    public const string SshLegacyName = "ssh-legacy";

    // Exact pins; the same versions deploy/python/requirements-ssh-legacy.txt installs into
    // the pre-built environment (SupplyChainPinningTests holds the two together).
    public const string SshLegacyRequirements =
        "netmiko==4.8.0\n"
        + "paramiko==4.0.0\n"
        + "textfsm==2.1.2\n"
        + "ntc-templates==9.4.1";

    // What earlier releases seeded. Ranges, so a rebuild of a row that still has them is
    // refused; recognised here only to replace them on a row that is not usable anyway.
    public const string LegacySshRequirements =
        "netmiko>=4,<5\n"
        + "paramiko>=3.5,<5\n"
        + "textfsm>=1.1\n"
        + "ntc-templates>=4";

    public const string SshLegacyDescription =
        "paramiko < 5 for SSH servers that only offer the ssh-rsa host key algorithm (for example "
        + "Extreme EXOS on OpenSSH 8.1). paramiko 5 removed ssh-rsa, so those connections fail with "
        + "\"Incompatible ssh peer (no acceptable host key)\". This is the SSH fallback: a connection "
        + "failing that way is retried once with it.";

    public static async Task SeedAsync(
        IServiceScopeFactory scopes, IConfiguration config, ILogger logger, CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (await SeedAsync(db, ct))
            logger.LogInformation("python.env.seeded name={Name}", SshLegacyName);

        // Best effort: a file system problem here leaves the row as it was (pending, or
        // built at runtime once provisioning is enabled) and must not stop the server.
        try
        {
            var outcome = await AdoptPrebuiltAsync(db,
                PythonPackagesLayout.ResolveEnvsDir(config), PythonPackagesLayout.ResolvePrebuiltEnvsDir(config), ct);
            logger.LogInformation("python.env.prebuilt name={Name} outcome={Outcome}", SshLegacyName, outcome);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "python.env.prebuilt_failed name={Name}", SshLegacyName);
        }
    }

    // Returns whether a row was written. Split out so a test can drive it with a context.
    public static async Task<bool> SeedAsync(AppDbContext db, CancellationToken ct = default)
    {
        if (await db.PythonEnvironments.AnyAsync(ct)) return false;

        var now = DateTime.UtcNow;
        db.PythonEnvironments.Add(new PythonEnvironment
        {
            PythonEnvironmentId = Guid.NewGuid(),
            Name = SshLegacyName,
            Description = SshLegacyDescription,
            PythonVersion = null,
            Requirements = SshLegacyRequirements,
            IsSshFallback = true,
            Status = PythonEnvironment.StatusPending,
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now,
        });
        await db.SaveChangesAsync(ct);
        return true;
    }

    public enum PrebuiltOutcome
    {
        // No complete pre-built environment in the image (no interpreter or no marker).
        NoPrebuilt,
        // No active row named ssh-legacy.
        NoRow,
        // The row is being built under a live claim; the builder owns it.
        Building,
        // The row is ready and its build is on disk: left exactly as it is.
        AlreadyUsable,
        // The row's definition is not the one the image built (edited, other Python, packages
        // added through the allowlist), or the image's pins do not match it.
        DefinitionDiffers,
        // <envs>/ssh-legacy is a real file or directory; it is never replaced from here.
        PathOccupied,
        // The link could not be made (a file system error, a platform without symlinks).
        LinkFailed,
        // The row may be adopted (PlanAdoptionAsync only).
        Eligible,
        // The row changed after it was read (another replica, an Admin edit, a builder claim), so it was
        // not adopted; whoever changed it decides what happens next.
        Contended,
        // The row now points at the pre-built environment and is ready.
        Adopted,
    }

    /// <summary>What <see cref="PlanAdoptionAsync"/> found: the outcome, and for an eligible row the row as read
    /// (untracked) and the pre-built environment's requirements.</summary>
    public sealed record AdoptionPlan(PrebuiltOutcome Outcome, PythonEnvironment? Row = null, string? PrebuiltRequirements = null);

    /// <summary>
    /// Points <c>&lt;envs&gt;/ssh-legacy</c> at the environment pre-built into the image and marks the row ready, when
    /// that is safe: the row is not usable now (not ready, or ready with its build missing from disk) and not under
    /// a live build claim, it runs the image's python3, nothing from the allowlist targets it, and its requirements
    /// are the seeded pins, which the pre-built environment's hashed requirements pin at the same versions.
    /// </summary>
    /// <remarks>
    /// A row whose requirements are still the range list earlier releases seeded is moved to the exact pins, but
    /// only while it is not usable: nothing runs on it, and the text is what the seeder wrote, not an admin's. A
    /// usable row is never changed, so an existing build keeps working as it is.
    /// RequirementsHash is set to the hash a runtime build of the same definition records, so enabling provisioning
    /// later does not make the builder treat the row as changed.
    /// Publication uses the builder's claim (see <see cref="PublishAsync"/>), so it is safe against other replicas,
    /// a builder and Admin edits running at the same time.
    /// </remarks>
    public static async Task<PrebuiltOutcome> AdoptPrebuiltAsync(
        AppDbContext db, string envsDir, string prebuiltRoot, CancellationToken ct = default)
    {
        var plan = await PlanAdoptionAsync(db, envsDir, prebuiltRoot, DateTime.UtcNow, ct);
        return plan.Outcome == PrebuiltOutcome.Eligible
            ? await PublishAsync(db, plan, envsDir, prebuiltRoot, ct: ct)
            : plan.Outcome;
    }

    /// <summary>
    /// Decides, reading only, whether the ssh-legacy row may be adopted. A row in <c>building</c> whose claim is
    /// older than the builder's stale-claim window (or has none) belonged to a process that died, and counts as not
    /// usable, so an abandoned claim cannot block adoption forever while provisioning is off.
    /// </summary>
    public static async Task<AdoptionPlan> PlanAdoptionAsync(
        AppDbContext db, string envsDir, string prebuiltRoot, DateTime now, CancellationToken ct = default)
    {
        var prebuiltDir = Path.Combine(prebuiltRoot, SshLegacyName);
        var marker = Path.Combine(prebuiltDir, PythonPackagesLayout.PrebuiltMarkerFile);
        if (!File.Exists(marker) || !File.Exists(PythonPackagesLayout.Interpreter(prebuiltDir)))
            return new(PrebuiltOutcome.NoPrebuilt);

        var row = await db.PythonEnvironments.AsNoTracking()
            .Where(e => e.IsActive && e.Name == SshLegacyName)
            .OrderBy(e => e.CreatedAt)
            .FirstOrDefaultAsync(ct);
        if (row is null) return new(PrebuiltOutcome.NoRow);
        if (row.Status == PythonEnvironment.StatusBuilding && !IsStaleClaim(row, now))
            return new(PrebuiltOutcome.Building);

        var link = Path.Combine(envsDir, SshLegacyName);
        if (row.Status == PythonEnvironment.StatusReady && IsUsableBuild(link)) return new(PrebuiltOutcome.AlreadyUsable);

        var prebuiltRequirements = await File.ReadAllTextAsync(marker, ct);
        if (row.PythonVersion is not null
            || !(SameLines(row.Requirements, SshLegacyRequirements) || SameLines(row.Requirements, LegacySshRequirements))
            || (await PythonEnvironmentService.IncludedSpecsAsync(db, row.PythonEnvironmentId, ct)).Count > 0
            || !PrebuiltSatisfies(prebuiltRequirements, SshLegacyRequirements))
            return new(PrebuiltOutcome.DefinitionDiffers);

        if (IsOccupied(link)) return new(PrebuiltOutcome.PathOccupied);
        return new(PrebuiltOutcome.Eligible, row, prebuiltRequirements);
    }

    internal static bool IsStaleClaim(PythonEnvironment row, DateTime now) =>
        row.ClaimedAt is null || row.ClaimedAt < now - PythonEnvironmentBuilderHostedService.StaleClaim;

    // A real file or directory at the link's path. A symbolic link (dangling or not) is not: it is the builder's
    // own layout, replaced with one rename(2). rename(2) would also replace a regular file, so that is refused here.
    internal static bool IsOccupied(string link)
    {
        var info = new FileInfo(link);
        return info.LinkTarget is null && (File.Exists(link) || Directory.Exists(link));
    }

    /// <summary>
    /// Publishes an eligible plan under the builder's claim:
    /// <list type="number">
    /// <item>claims the row with one conditional UPDATE, only if it is still exactly as planned (same status,
    /// UpdatedAt and requirements; for a stale <c>building</c> row, still stale), the way the builder claims;</item>
    /// <item>re-checks under the claim that the effective requirements (the row's own plus the allowlist's) still
    /// hash to the planned definition (PythonEnvironmentService.CheckBuildClaimAsync, the builder's own check);</item>
    /// <item>in one transaction: takes the row lock with a conditional UPDATE that succeeds only while the claim is
    /// still ours and the row is unchanged since the claim (UpdatedAt and requirements), points the link at the
    /// pre-built environment, refusing an occupied path, and marks the row ready under the same conditions.</item>
    /// </list>
    /// An Admin edit, an allowlist change or a rebuild releases the claim and writes a new UpdatedAt
    /// (MarkPending), so a row changed at any point before the lock is never marked ready and its link is never
    /// touched; one made while the lock is held waits for the commit and then applies on top of the ready row.
    /// When a step fails after the claim, the claim is released, the row keeps its status, and a link already
    /// swapped is pointed back where it was.
    /// </summary>
    internal static async Task<PrebuiltOutcome> PublishAsync(
        AppDbContext db, AdoptionPlan plan, string envsDir, string prebuiltRoot,
        Func<Task>? beforePublish = null, CancellationToken ct = default)
    {
        var row = plan.Row ?? throw new ArgumentException("only an eligible plan can be published", nameof(plan));
        var claimant = $"prebuilt:{Environment.MachineName}:{Environment.ProcessId}";
        // Whole microseconds, what Postgres stores, so the equality checks below compare like with like.
        var now = DateTime.UtcNow;
        now = new DateTime(now.Ticks - now.Ticks % 10, DateTimeKind.Utc);
        var staleBefore = now - PythonEnvironmentBuilderHostedService.StaleClaim;
        var id = row.PythonEnvironmentId;
        var plannedRequirements = row.Requirements;

        var claimed = await db.PythonEnvironments
            .Where(e => e.PythonEnvironmentId == id && e.IsActive
                && e.Status == row.Status && e.UpdatedAt == row.UpdatedAt
                && e.Requirements == plannedRequirements && e.PythonVersion == null
                && (e.Status != PythonEnvironment.StatusBuilding || e.ClaimedAt == null || e.ClaimedAt < staleBefore))
            .ExecuteUpdateAsync(u => u
                .SetProperty(e => e.Status, PythonEnvironment.StatusBuilding)
                .SetProperty(e => e.ClaimedBy, claimant)
                .SetProperty(e => e.ClaimedAt, now)
                .SetProperty(e => e.UpdatedAt, now), ct);
        if (claimed != 1) return PrebuiltOutcome.Contended;

        // Only while the claim is ours: a change made meanwhile already released it and decides what happens next.
        Task Release() => db.PythonEnvironments
            .Where(e => e.PythonEnvironmentId == id && e.Status == PythonEnvironment.StatusBuilding
                && e.ClaimedBy == claimant && e.ClaimedAt == now)
            .ExecuteUpdateAsync(u => u
                .SetProperty(e => e.Status, row.Status)
                .SetProperty(e => e.ClaimedBy, (string?)null)
                .SetProperty(e => e.ClaimedAt, (DateTime?)null)
                .SetProperty(e => e.UpdatedAt, DateTime.UtcNow), ct);

        var planned = PythonEnvironmentRules.EffectiveHash(null, plannedRequirements, []);
        var state = await PythonEnvironmentService.CheckBuildClaimAsync(db, id, claimant, now, planned, ct);
        if (state != BuildClaimState.Current)
        {
            if (state == BuildClaimState.DefinitionChanged)
            {
                // Something targets it now (the allowlist): leave it for the builder, as an edit would.
                await db.PythonEnvironments
                    .Where(e => e.PythonEnvironmentId == id && e.Status == PythonEnvironment.StatusBuilding
                        && e.ClaimedBy == claimant && e.ClaimedAt == now)
                    .ExecuteUpdateAsync(u => u
                        .SetProperty(e => e.Status, PythonEnvironment.StatusPending)
                        .SetProperty(e => e.ClaimedBy, (string?)null)
                        .SetProperty(e => e.ClaimedAt, (DateTime?)null)
                        .SetProperty(e => e.UpdatedAt, DateTime.UtcNow), ct);
                return PrebuiltOutcome.DefinitionDiffers;
            }
            return PrebuiltOutcome.Contended;
        }

        var link = Path.Combine(envsDir, SshLegacyName);
        if (IsOccupied(link))
        {
            await Release();
            return PrebuiltOutcome.PathOccupied;
        }

        if (beforePublish is not null) await beforePublish();

        var resolved = string.Join('\n', PrebuiltPins(plan.PrebuiltRequirements ?? string.Empty).Select(p => $"{p.Name}=={p.Version}"));
        var hash = PythonEnvironmentRules.EffectiveHash(null, SshLegacyRequirements, []);

        var outcome = await PublishLockedAsync(db, id, claimant, now, plannedRequirements, link, envsDir,
            Path.Combine(prebuiltRoot, SshLegacyName), resolved, hash, ct);
        if (outcome != PrebuiltOutcome.Adopted) await Release();
        return outcome;
    }

    // The link swap and the ready mark, under the row lock the first conditional UPDATE takes. A concurrent edit,
    // claim or rebuild of the row waits for this transaction, so ownership checked here still holds when the link is
    // swapped, and a failed publish never leaves the link pointing at a build the row does not describe.
    private static async Task<PrebuiltOutcome> PublishLockedAsync(
        AppDbContext db, Guid id, string claimant, DateTime claimedAt, string plannedRequirements, string link,
        string envsDir, string prebuiltDir, string resolved, string hash, CancellationToken ct)
    {
        string? previousTarget = null;
        var swapped = false;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            var held = await db.PythonEnvironments
                .Where(e => e.PythonEnvironmentId == id && e.IsActive && e.Status == PythonEnvironment.StatusBuilding
                    && e.ClaimedBy == claimant && e.ClaimedAt == claimedAt && e.UpdatedAt == claimedAt
                    && e.Requirements == plannedRequirements && e.PythonVersion == null)
                .ExecuteUpdateAsync(u => u.SetProperty(e => e.UpdatedAt, claimedAt), ct);
            if (held != 1)
            {
                await tx.RollbackAsync(ct);
                return PrebuiltOutcome.Contended;
            }

            if (IsOccupied(link))
            {
                await tx.RollbackAsync(ct);
                return PrebuiltOutcome.PathOccupied;
            }
            try
            {
                previousTarget = new FileInfo(link).LinkTarget;
                Directory.CreateDirectory(envsDir);
                PythonEnvironmentBuilderHostedService.PointLinkAt(envsDir, SshLegacyName, prebuiltDir);
                swapped = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException
                                           or EntryPointNotFoundException or DllNotFoundException)
            {
                await tx.RollbackAsync(ct);
                return PrebuiltOutcome.LinkFailed;
            }

            var builtAt = DateTime.UtcNow;
            var marked = await db.PythonEnvironments
                .Where(e => e.PythonEnvironmentId == id && e.IsActive && e.Status == PythonEnvironment.StatusBuilding
                    && e.ClaimedBy == claimant && e.ClaimedAt == claimedAt && e.UpdatedAt == claimedAt
                    && e.Requirements == plannedRequirements && e.PythonVersion == null)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(e => e.Requirements, SshLegacyRequirements)
                    .SetProperty(e => e.Status, PythonEnvironment.StatusReady)
                    .SetProperty(e => e.RequirementsHash, hash)
                    .SetProperty(e => e.ResolvedPackages, resolved)
                    .SetProperty(e => e.BuiltAt, builtAt)
                    .SetProperty(e => e.LastError, (string?)null)
                    .SetProperty(e => e.ClaimedBy, (string?)null)
                    .SetProperty(e => e.ClaimedAt, (DateTime?)null)
                    .SetProperty(e => e.UpdatedAt, builtAt), ct);
            if (marked != 1)
            {
                RestoreLink(envsDir, link, previousTarget);
                await tx.RollbackAsync(ct);
                return PrebuiltOutcome.Contended;
            }
            await tx.CommitAsync(ct);
            return PrebuiltOutcome.Adopted;
        }
        catch
        {
            if (swapped) RestoreLink(envsDir, link, previousTarget);
            throw;
        }
    }

    // Best effort: points the link back at what it pointed at before, or removes it when there was none.
    private static void RestoreLink(string envsDir, string link, string? previousTarget)
    {
        try
        {
            if (previousTarget is not null)
                PythonEnvironmentBuilderHostedService.PointLinkAt(envsDir, SshLegacyName, previousTarget);
            else if (new FileInfo(link).LinkTarget is not null)
                File.Delete(link);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Harmless if it stays: only a ready row is ever resolved, and the next build swaps the link.
        }
    }

    // The resolver's own test: the link (or plain directory) resolves to a directory with an interpreter.
    private static bool IsUsableBuild(string link)
    {
        var buildDir = PythonEnvironmentResolver.ResolveBuildDir(link);
        return Directory.Exists(buildDir) && File.Exists(PythonPackagesLayout.Interpreter(buildDir));
    }

    // Equal as requirement lists: line endings, surrounding whitespace and blank lines aside.
    internal static bool SameLines(string? a, string? b) => Lines(a).SequenceEqual(Lines(b), StringComparer.Ordinal);

    private static IEnumerable<string> Lines(string? text) =>
        (text ?? string.Empty).Replace("\r\n", "\n").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0);

    [GeneratedRegex(@"^(?<name>[A-Za-z0-9](?:[A-Za-z0-9._-]*[A-Za-z0-9])?)==(?<version>[^\s\\;]+)", RegexOptions.Multiline)]
    private static partial Regex PinLine();

    internal static string NormalizeName(string name) => Regex.Replace(name.ToLowerInvariant(), "[-_.]+", "-");

    /// <summary>The name==version pins of a (hashed) requirements file, in file order, names as written.</summary>
    internal static List<(string Name, string Version)> PrebuiltPins(string requirementsText) =>
        PinLine().Matches(requirementsText.Replace("\r\n", "\n"))
            .Select(m => (m.Groups["name"].Value, m.Groups["version"].Value))
            .ToList();

    /// <summary>Whether every pin of <paramref name="requirements"/> is pinned at the same version in the pre-built
    /// environment's requirements.</summary>
    internal static bool PrebuiltSatisfies(string prebuiltRequirements, string requirements)
    {
        var installed = PrebuiltPins(prebuiltRequirements)
            .GroupBy(p => NormalizeName(p.Name))
            .ToDictionary(g => g.Key, g => g.Last().Version, StringComparer.Ordinal);
        var wanted = Lines(requirements).ToList();
        return wanted.Count > 0 && wanted.All(line =>
        {
            var parts = line.Split("==", 2);
            return parts.Length == 2 && PythonEnvironmentRules.IsExactPin(line) && !parts[0].Contains('[')
                   && installed.TryGetValue(NormalizeName(parts[0]), out var version)
                   && string.Equals(version, parts[1], StringComparison.OrdinalIgnoreCase);
        });
    }
}
