using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.BackgroundServices;
using nashira_backend.Controllers;
using nashira_backend.Data.DTos.Python;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Exceptions;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Ai.Seed;
using nashira_backend.Services.Settings;
using nashira_backend.Services.Trace;
using nashira_backend.Services.Worker.Python;
using nashira_backend.Tests.Security.Integrations;

namespace nashira_backend.Tests;

// The parts of runtime provisioning that rest on conditional UPDATEs, which only a real database runs: the
// pre-built ssh-legacy adoption publishing under the builder's claim (and losing to any change made while it
// runs), and the pip provisioner and uv builder checking the policy before every claim and again right after
// one. Skipped unless NASHIRA_TEST_PG names a Postgres.
public sealed class PythonProvisioningPostgresTests(PostgresDatabase pg) : IClassFixture<PostgresDatabase>
{
    private const string Key = PythonProvisioningPolicy.Key;

    private async Task<AppDbContext> CleanContextAsync()
    {
        var db = pg.NewContext();
        await db.PythonModuleEnvironments.ExecuteDeleteAsync();
        await db.AllowedPythonModules.ExecuteDeleteAsync();
        await db.PythonEnvironments.ExecuteDeleteAsync();
        return db;
    }

    private static Task<PythonEnvironment> Row(AppDbContext db) =>
        db.PythonEnvironments.AsNoTracking().SingleAsync(e => e.Name == PythonEnvironmentSeeder.SshLegacyName);

    // ── adoption ───────────────────────────────────────────────────────────

    [PostgresFact]
    public async Task A_fresh_seed_is_adopted_and_served_without_a_build()
    {
        using var world = new PrebuiltWorld();
        await using var db = await CleanContextAsync();
        await PythonEnvironmentSeeder.SeedAsync(db);

        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.Adopted, await world.AdoptAsync(db));

        var row = await Row(db);
        Assert.Equal(PythonEnvironment.StatusReady, row.Status);
        Assert.Equal(PythonEnvironmentSeeder.SshLegacyRequirements, row.Requirements);
        Assert.Equal(PythonEnvironmentRules.EffectiveHash(null, PythonEnvironmentSeeder.SshLegacyRequirements, []), row.RequirementsHash);
        Assert.Equal(await PythonEnvironmentService.EffectiveHashAsync(db, row, default), row.RequirementsHash);
        Assert.Contains("paramiko==4.0.0", row.ResolvedPackages);
        Assert.NotNull(row.BuiltAt);
        Assert.Null(row.ClaimedBy);
        Assert.Null(row.ClaimedAt);
        Assert.Equal(world.PrebuiltDir, new DirectoryInfo(world.Link).LinkTarget);

        await using var services = new ServiceCollection()
            .AddDbContext<AppDbContext>(o => o.UseNpgsql(pg.ConnectionString))
            .BuildServiceProvider();
        var resolver = new PythonEnvironmentResolver(services.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                [PythonPackagesLayout.ConfigKey] = Path.Combine(world.Root, "pyenv"),
            }).Build(),
            NullLogger<PythonEnvironmentResolver>.Instance);
        var fallback = await resolver.FindSshFallbackAsync(default);
        Assert.NotNull(fallback);
        Assert.Equal(world.PrebuiltDir, fallback!.Directory);

        // Every later start finds it usable and leaves it alone.
        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.AlreadyUsable, await world.AdoptAsync(db));
    }

    [PostgresFact]
    public async Task An_unusable_row_with_the_old_seeded_ranges_moves_to_the_pins_and_is_adopted()
    {
        using var world = new PrebuiltWorld();
        await using var db = await CleanContextAsync();
        await PythonProvisioningPolicyTests.SeedRow(db, r =>
        {
            r.Requirements = PythonEnvironmentSeeder.LegacySshRequirements;
            r.Status = PythonEnvironment.StatusFailed;
            r.LastError = "uv pip install failed (exit 1)";
        });

        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.Adopted, await world.AdoptAsync(db));

        var row = await Row(db);
        Assert.Equal(PythonEnvironmentSeeder.SshLegacyRequirements, row.Requirements);
        Assert.Equal(PythonEnvironment.StatusReady, row.Status);
        Assert.Null(row.LastError);
    }

    [PostgresFact]
    public async Task An_abandoned_build_claim_is_recovered_and_a_live_one_is_not()
    {
        using var world = new PrebuiltWorld();
        await using var db = await CleanContextAsync();
        await PythonProvisioningPolicyTests.SeedRow(db, r =>
        {
            r.Status = PythonEnvironment.StatusBuilding;
            r.ClaimedBy = "builder:1";
            r.ClaimedAt = DateTime.UtcNow;
        });
        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.Building, await world.AdoptAsync(db));
        Assert.Equal(PythonEnvironment.StatusBuilding, (await Row(db)).Status);

        await db.PythonEnvironments.ExecuteUpdateAsync(u => u
            .SetProperty(e => e.ClaimedAt, DateTime.UtcNow - PythonEnvironmentBuilderHostedService.StaleClaim - TimeSpan.FromMinutes(5)));
        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.Adopted, await world.AdoptAsync(db));
        Assert.Equal(PythonEnvironment.StatusReady, (await Row(db)).Status);
    }

    // The row changes after it was planned and before it is claimed: the claim's conditions no longer hold.
    [PostgresFact]
    public async Task An_admin_edit_after_planning_wins_over_adoption()
    {
        using var world = new PrebuiltWorld();
        await using var db = await CleanContextAsync();
        await PythonEnvironmentSeeder.SeedAsync(db);
        var plan = await world.PlanAsync(db);
        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.Eligible, plan.Outcome);

        await using (var admin = pg.NewContext())
        {
            var service = new PythonEnvironmentService(admin, new HardeningTestUser());
            await service.UpdateAsync(plan.Row!.PythonEnvironmentId,
                new PythonEnvironmentDraft(Requirements: "netmiko==4.8.0\nparamiko==3.5.1"), default);
        }

        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.Contended,
            await PythonEnvironmentSeeder.PublishAsync(db, plan, world.Envs, world.Prebuilt));
        var row = await Row(db);
        Assert.Equal(PythonEnvironment.StatusPending, row.Status);
        Assert.Equal("netmiko==4.8.0\nparamiko==3.5.1", row.Requirements);
        Assert.Null(row.ClaimedBy);
    }

    // The row is unchanged but the allowlist now targets it: caught under the claim, before any link is made.
    [PostgresFact]
    public async Task An_allowlist_target_added_after_planning_is_caught_under_the_claim()
    {
        using var world = new PrebuiltWorld();
        await using var db = await CleanContextAsync();
        await PythonEnvironmentSeeder.SeedAsync(db);
        var plan = await world.PlanAsync(db);
        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.Eligible, plan.Outcome);

        await using (var other = pg.NewContext())
            await PythonProvisioningPolicyTests.TargetFromAllowlist(other, plan.Row!.PythonEnvironmentId);

        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.DefinitionDiffers,
            await PythonEnvironmentSeeder.PublishAsync(db, plan, world.Envs, world.Prebuilt));
        var row = await Row(db);
        Assert.Equal(PythonEnvironment.StatusPending, row.Status);
        Assert.Null(row.ClaimedBy);
        Assert.False(File.Exists(world.Link) || Directory.Exists(world.Link) || new FileInfo(world.Link).LinkTarget is not null);
    }

    // Changed while the claim is held (an allowlist edit or a rebuild releases it): the final conditional update
    // finds the claim gone and the row is not marked ready.
    [PostgresFact]
    public async Task A_change_while_the_claim_is_held_is_never_overwritten()
    {
        using var world = new PrebuiltWorld();
        await using var db = await CleanContextAsync();
        await PythonEnvironmentSeeder.SeedAsync(db);
        var plan = await world.PlanAsync(db);

        var outcome = await PythonEnvironmentSeeder.PublishAsync(db, plan, world.Envs, world.Prebuilt, beforePublish: async () =>
        {
            Assert.Equal(PythonEnvironment.StatusBuilding, (await Row(db)).Status);
            await using var admin = pg.NewContext();
            await new PythonEnvironmentService(admin, new HardeningTestUser()).RebuildAsync(plan.Row!.PythonEnvironmentId, default);
        });

        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.Contended, outcome);
        var row = await Row(db);
        Assert.Equal(PythonEnvironment.StatusPending, row.Status);
        Assert.Null(row.RequirementsHash);
    }

    [PostgresFact]
    public async Task Another_replica_adopting_first_leaves_nothing_to_do()
    {
        using var world = new PrebuiltWorld();
        await using var db = await CleanContextAsync();
        await PythonEnvironmentSeeder.SeedAsync(db);
        var plan = await world.PlanAsync(db);

        await using (var replica = pg.NewContext())
            Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.Adopted, await world.AdoptAsync(replica));

        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.Contended,
            await PythonEnvironmentSeeder.PublishAsync(db, plan, world.Envs, world.Prebuilt));
        Assert.Equal(PythonEnvironment.StatusReady, (await Row(db)).Status);
    }

    // ── workers check the policy before every claim and after one ─────────

    private sealed class NoTrace : ITraceLogger
    {
        public void Event(string category, string action, object? metadata = null, string? error = null, int? durationMs = null) { }
        public ITraceScope Begin(string category, string action, object? metadata = null) => new Scope();
        private sealed class Scope : ITraceScope
        {
            public void Complete(object? metadata = null) { }
            public void Fail(string error, object? metadata = null) { }
            public void Dispose() { }
        }
    }

    private async Task<(ServiceProvider Services, IConfigurationRoot Config, AppSettingsProvider Settings)> WorkerHostAsync()
    {
        var services = new ServiceCollection()
            .AddDbContext<AppDbContext>(o => o.UseNpgsql(pg.ConnectionString))
            .BuildServiceProvider();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [Key] = "true" })
            .Build();
        var settings = new AppSettingsProvider(
            services.GetRequiredService<IServiceScopeFactory>(), config, NullLogger<AppSettingsProvider>.Instance);
        await settings.RefreshAsync();
        Assert.True(settings.Loaded);
        return (services, config, settings);
    }

    private static AllowedPythonModule SkipInstallModule(string module, int order) => new()
    {
        // Not installed in the system Python: the provisioner marks it ready without starting pip.
        AllowedPythonModuleId = Guid.NewGuid(), Module = module, Source = AllowedPythonModule.SourcePip,
        PipSpec = $"{module}==1.0.0", InstallInSystem = false, Status = AllowedPythonModule.StatusPending, IsActive = true,
        CreatedAt = DateTime.UtcNow.AddMinutes(order), UpdatedAt = DateTime.UtcNow,
    };

    [PostgresFact]
    public async Task The_provisioner_stops_claiming_once_a_configuration_reload_turns_provisioning_off()
    {
        await using var db = await CleanContextAsync();
        db.AllowedPythonModules.AddRange(SkipInstallModule("alpha", 1), SkipInstallModule("bravo", 2), SkipInstallModule("charlie", 3));
        await db.SaveChangesAsync();
        var (services, config, settings) = await WorkerHostAsync();
        await using var _ = services;
        var provisioner = new PythonPackageProvisionerHostedService(services.GetRequiredService<IServiceScopeFactory>(),
            config, NullLogger<PythonPackageProvisionerHostedService>.Instance, new NoTrace(), settings);

        var processed = await PythonProvisioningPolicy.DrainAsync(() => provisioner.Policy.Enabled, async ct =>
        {
            var done = await provisioner.ProvisionOneAsync("/nonexistent/site", ct);
            config[Key] = "false"; // the deployment value reloads to off between two queued jobs
            return done;
        }, default);

        Assert.Equal(1, processed);
        var statuses = await db.AllowedPythonModules.AsNoTracking().OrderBy(m => m.CreatedAt).Select(m => m.Status).ToListAsync();
        Assert.Equal([AllowedPythonModule.StatusReady, AllowedPythonModule.StatusPending, AllowedPythonModule.StatusPending], statuses);

        // The service's own drain claims nothing while off.
        Assert.Equal(0, await provisioner.DrainAsync("/nonexistent/site", default));
    }

    [PostgresFact]
    public async Task The_provisioner_hands_a_claimed_row_back_when_provisioning_was_turned_off_meanwhile()
    {
        await using var db = await CleanContextAsync();
        db.AllowedPythonModules.Add(SkipInstallModule("alpha", 1));
        await db.SaveChangesAsync();
        var (services, config, settings) = await WorkerHostAsync();
        await using var _ = services;
        config[Key] = "false";
        var provisioner = new PythonPackageProvisionerHostedService(services.GetRequiredService<IServiceScopeFactory>(),
            config, NullLogger<PythonPackageProvisionerHostedService>.Instance, new NoTrace(), settings);

        // Called directly, past the drain's check: it claims, re-checks, and releases.
        Assert.False(await provisioner.ProvisionOneAsync("/nonexistent/site", default));
        Assert.Equal(AllowedPythonModule.StatusPending, (await db.AllowedPythonModules.AsNoTracking().SingleAsync()).Status);
    }

    private static PythonEnvironment PendingEnvironment(string name, int order) => new()
    {
        // Ranges: the builder refuses them before uv starts, so no process runs in this test.
        PythonEnvironmentId = Guid.NewGuid(), Name = name, Requirements = "paramiko>=3.5,<5",
        Status = PythonEnvironment.StatusPending, IsActive = true,
        CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow.AddMinutes(order),
    };

    [PostgresFact]
    public async Task The_builder_stops_claiming_once_a_configuration_reload_turns_provisioning_off()
    {
        await using var db = await CleanContextAsync();
        db.PythonEnvironments.AddRange(PendingEnvironment("env-a", 1), PendingEnvironment("env-b", 2));
        await db.SaveChangesAsync();
        var (services, config, settings) = await WorkerHostAsync();
        await using var _ = services;
        var builder = new PythonEnvironmentBuilderHostedService(services.GetRequiredService<IServiceScopeFactory>(),
            config, NullLogger<PythonEnvironmentBuilderHostedService>.Instance, new NoTrace(), settings);
        var envs = Path.Combine(Path.GetTempPath(), $"envs-{Guid.NewGuid()}");

        var processed = await PythonProvisioningPolicy.DrainAsync(() => builder.Policy.Enabled, async ct =>
        {
            var done = await builder.BuildOneAsync(envs, ct);
            config[Key] = "false";
            return done;
        }, default);

        Assert.Equal(1, processed);
        var rows = await db.PythonEnvironments.AsNoTracking().OrderBy(e => e.UpdatedAt).ToListAsync();
        Assert.Equal(PythonEnvironment.StatusFailed, rows.Single(r => r.Name == "env-a").Status);
        Assert.StartsWith("requirements refused: line 1:", rows.Single(r => r.Name == "env-a").LastError);
        Assert.Equal(PythonEnvironment.StatusPending, rows.Single(r => r.Name == "env-b").Status);
        Assert.Equal(0, await builder.DrainAsync(envs, default));
    }

    [PostgresFact]
    public async Task The_builder_hands_a_claimed_row_back_when_provisioning_was_turned_off_meanwhile()
    {
        await using var db = await CleanContextAsync();
        db.PythonEnvironments.Add(PendingEnvironment("env-a", 1));
        await db.SaveChangesAsync();
        var (services, config, settings) = await WorkerHostAsync();
        await using var _ = services;
        config[Key] = "false";
        var builder = new PythonEnvironmentBuilderHostedService(services.GetRequiredService<IServiceScopeFactory>(),
            config, NullLogger<PythonEnvironmentBuilderHostedService>.Instance, new NoTrace(), settings);

        Assert.False(await builder.BuildOneAsync(Path.Combine(Path.GetTempPath(), $"envs-{Guid.NewGuid()}"), default));
        var row = await db.PythonEnvironments.AsNoTracking().SingleAsync();
        Assert.Equal(PythonEnvironment.StatusPending, row.Status);
        Assert.Null(row.ClaimedBy);
        Assert.Null(row.LastError);
    }

    // ── claims are checked by their owner ──────────────────────────────────

    private static DateTime Micros(DateTime t) => new(t.Ticks - t.Ticks % 10, DateTimeKind.Utc);

    // Worker A's claim went stale and worker B took the row over: nothing A does afterwards touches B's claim.
    [PostgresFact]
    public async Task A_worker_cannot_release_or_finish_a_claim_another_worker_holds()
    {
        await using var db = await CleanContextAsync();
        var claimA = Micros(DateTime.UtcNow - TimeSpan.FromMinutes(11));
        var module = SkipInstallModule("alpha", 1);
        module.Status = AllowedPythonModule.StatusInstalling;
        module.UpdatedAt = claimA;
        db.AllowedPythonModules.Add(module);
        await db.SaveChangesAsync();
        var id = module.AllowedPythonModuleId;

        var claimB = Micros(DateTime.UtcNow);
        await using (var workerB = pg.NewContext())
            Assert.Equal(1, await workerB.AllowedPythonModules
                .Where(m => m.AllowedPythonModuleId == id && m.Status == AllowedPythonModule.StatusInstalling && m.UpdatedAt == claimA)
                .ExecuteUpdateAsync(u => u.SetProperty(m => m.UpdatedAt, claimB)));

        await using (var workerA = pg.NewContext())
        {
            Assert.Equal(0, await PythonPackageProvisionerHostedService.ReleaseClaimAsync(workerA, id, claimA, default));
            Assert.Equal(0, await PythonPackageProvisionerHostedService.MarkReadyAsync(workerA, id, claimA, "1.0.0", default));
            Assert.Equal(0, await PythonPackageProvisionerHostedService.MarkFailedClaimedAsync(workerA, id, claimA, "late failure", default));
        }
        var row = await db.AllowedPythonModules.AsNoTracking().SingleAsync();
        Assert.Equal(AllowedPythonModule.StatusInstalling, row.Status);
        Assert.Equal(claimB, row.UpdatedAt);
        Assert.Null(row.Error);

        // B, the owner, can.
        await using (var workerB = pg.NewContext())
            Assert.Equal(1, await PythonPackageProvisionerHostedService.ReleaseClaimAsync(workerB, id, claimB, default));
        Assert.Equal(AllowedPythonModule.StatusPending, (await db.AllowedPythonModules.AsNoTracking().SingleAsync()).Status);
    }

    // ── adoption against concurrent changes ────────────────────────────────

    // The Admin loaded the row while it was pending and unclaimed and saves while adoption holds its claim: the save
    // still clears the claim, so adoption loses and the edit stands.
    [PostgresFact]
    public async Task An_admin_edit_saved_during_adoption_is_not_overwritten()
    {
        using var world = new PrebuiltWorld();
        await using var db = await CleanContextAsync();
        await PythonEnvironmentSeeder.SeedAsync(db);
        var plan = await world.PlanAsync(db);
        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.Eligible, plan.Outcome);
        var id = plan.Row!.PythonEnvironmentId;

        await using var admin = pg.NewContext();
        var service = new PythonEnvironmentService(admin, new HardeningTestUser());
        Assert.Equal(PythonEnvironment.StatusPending, (await service.GetAsync(id, default)).Status);

        var outcome = await PythonEnvironmentSeeder.PublishAsync(db, plan, world.Envs, world.Prebuilt, beforePublish: async () =>
        {
            Assert.Equal(PythonEnvironment.StatusBuilding, (await Row(db)).Status);
            await service.UpdateAsync(id, new PythonEnvironmentDraft(Requirements: "netmiko==4.8.0\nparamiko==3.5.1"), default);
        });

        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.Contended, outcome);
        var row = await Row(db);
        Assert.Equal(PythonEnvironment.StatusPending, row.Status);
        Assert.Equal("netmiko==4.8.0\nparamiko==3.5.1", row.Requirements);
        Assert.Null(row.ClaimedBy);
        Assert.Null(row.ClaimedAt);
        Assert.Null(row.RequirementsHash);
        Assert.Null(new FileInfo(world.Link).LinkTarget);
    }

    // The row was loaded while pending and unclaimed, so its claim columns look unchanged to EF; a builder claimed it
    // before the save. The edit must still clear that claim, or the builder could publish the old definition.
    [PostgresFact]
    public async Task An_admin_edit_clears_a_claim_taken_after_the_row_was_loaded()
    {
        await using var db = await CleanContextAsync();
        var env = PendingEnvironment("env-a", 1);
        env.Requirements = "netmiko==4.8.0";
        db.PythonEnvironments.Add(env);
        await db.SaveChangesAsync();

        await using var admin = pg.NewContext();
        var service = new PythonEnvironmentService(admin, new HardeningTestUser());
        Assert.Equal(PythonEnvironment.StatusPending, (await service.GetAsync(env.PythonEnvironmentId, default)).Status);

        await db.PythonEnvironments.ExecuteUpdateAsync(u => u
            .SetProperty(e => e.Status, PythonEnvironment.StatusBuilding)
            .SetProperty(e => e.ClaimedBy, "builder:1")
            .SetProperty(e => e.ClaimedAt, DateTime.UtcNow));
        await service.UpdateAsync(env.PythonEnvironmentId,
            new PythonEnvironmentDraft(Requirements: "netmiko==4.8.0\nparamiko==4.0.0"), default);

        var row = await db.PythonEnvironments.AsNoTracking().SingleAsync();
        Assert.Equal(PythonEnvironment.StatusPending, row.Status);
        Assert.Null(row.ClaimedBy);
        Assert.Null(row.ClaimedAt);
        Assert.Equal("netmiko==4.8.0\nparamiko==4.0.0", row.Requirements);
    }

    // The claim is lost before the link swap and a builder publishes its own build: the link keeps pointing at it.
    [PostgresFact]
    public async Task A_lost_claim_never_repoints_the_link()
    {
        using var world = new PrebuiltWorld();
        await using var db = await CleanContextAsync();
        await PythonEnvironmentSeeder.SeedAsync(db);
        var plan = await world.PlanAsync(db);
        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.Eligible, plan.Outcome);

        var outcome = await PythonEnvironmentSeeder.PublishAsync(db, plan, world.Envs, world.Prebuilt, beforePublish: async () =>
        {
            Directory.CreateDirectory(Path.Combine(world.Envs, "ssh-legacy.b0b0b0b0", "bin"));
            PythonEnvironmentBuilderHostedService.PointLinkAt(world.Envs, "ssh-legacy", "ssh-legacy.b0b0b0b0");
            await using var builder = pg.NewContext();
            await builder.PythonEnvironments.ExecuteUpdateAsync(u => u
                .SetProperty(e => e.Status, PythonEnvironment.StatusReady)
                .SetProperty(e => e.RequirementsHash, "runtime-build")
                .SetProperty(e => e.ClaimedBy, (string?)null)
                .SetProperty(e => e.ClaimedAt, (DateTime?)null)
                .SetProperty(e => e.UpdatedAt, DateTime.UtcNow));
        });

        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.Contended, outcome);
        Assert.Equal("ssh-legacy.b0b0b0b0", new FileInfo(world.Link).LinkTarget);
        var row = await Row(db);
        Assert.Equal(PythonEnvironment.StatusReady, row.Status);
        Assert.Equal("runtime-build", row.RequirementsHash);
    }

    // The process stopped after claiming the row for adoption and restarted within the stale window, with provisioning
    // off: the builder's loop keeps trying, and adopts once the old claim is stale.
    [PostgresFact]
    public async Task An_interrupted_adoption_is_retried_until_it_adopts()
    {
        using var world = new PrebuiltWorld();
        await using var db = await CleanContextAsync();
        await PythonProvisioningPolicyTests.SeedRow(db, r =>
        {
            r.Status = PythonEnvironment.StatusBuilding;
            r.ClaimedBy = "prebuilt:previous-process:1";
            r.ClaimedAt = DateTime.UtcNow - TimeSpan.FromMinutes(1);
        });
        var (services, config, settings) = await WorkerHostAsync();
        await using var _ = services;
        config[Key] = "false";
        config[PythonPackagesLayout.ConfigKey] = Path.Combine(world.Root, "pyenv");
        config[PythonPackagesLayout.PrebuiltEnvsConfigKey] = world.Prebuilt;
        var builder = new PythonEnvironmentBuilderHostedService(services.GetRequiredService<IServiceScopeFactory>(),
            config, NullLogger<PythonEnvironmentBuilderHostedService>.Instance, new NoTrace(), settings);
        Assert.False(builder.Policy.Enabled);

        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.Building, await builder.RetryAdoptionAsync(default));
        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.Building, await builder.RetryAdoptionAsync(default));

        await db.PythonEnvironments.ExecuteUpdateAsync(u => u
            .SetProperty(e => e.ClaimedAt, DateTime.UtcNow - PythonEnvironmentBuilderHostedService.StaleClaim - TimeSpan.FromMinutes(1)));
        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.Adopted, await builder.RetryAdoptionAsync(default));
        Assert.Equal(PythonEnvironment.StatusReady, (await Row(db)).Status);
        Assert.Equal(world.PrebuiltDir, new FileInfo(world.Link).LinkTarget);

        // Settled: nothing more to try.
        Assert.Null(await builder.RetryAdoptionAsync(default));
    }

    // ── what the builder hands uv ──────────────────────────────────────────

    private const string Hash64 = "--hash=sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [PostgresFact]
    public async Task The_builder_refuses_a_continued_index_option_before_uv_starts()
    {
        await using var db = await CleanContextAsync();
        var env = PendingEnvironment("env-a", 1);
        env.Requirements = "--index-url https://allowed.invalid/\\\n--extra-index-url=https://attacker.invalid/simple\\\n"
                           + "--find-links=https://attacker.invalid/wheels\\\nhttps://attacker.invalid/pwn-1.0.tar.gz";
        db.PythonEnvironments.Add(env);
        await db.SaveChangesAsync();
        var (services, config, settings) = await WorkerHostAsync();
        await using var _ = services;
        config[PythonEnvironmentRules.AllowedIndexHostsKey] = "allowed.invalid,idx.example";
        config["Python:UvExecutable"] = "/nonexistent/uv";
        var builder = new PythonEnvironmentBuilderHostedService(services.GetRequiredService<IServiceScopeFactory>(),
            config, NullLogger<PythonEnvironmentBuilderHostedService>.Instance, new NoTrace(), settings);

        Assert.True(await builder.BuildOneAsync(Path.Combine(Path.GetTempPath(), $"envs-{Guid.NewGuid()}"), default));

        var row = await db.PythonEnvironments.AsNoTracking().SingleAsync();
        Assert.Equal(PythonEnvironment.StatusFailed, row.Status);
        Assert.StartsWith("requirements refused: line 1: only a pin line", row.LastError);
    }

    [PostgresFact]
    public async Task The_builder_hands_uv_the_canonical_requirements_file()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("fake-uv-").FullName;
        try
        {
            var captured = Path.Combine(root, "captured.txt");
            var uv = Path.Combine(root, "uv");
            await File.WriteAllTextAsync(uv,
                "#!/bin/sh\n"
                + "if [ \"$1\" = venv ]; then mkdir -p \"$2/bin\" && : > \"$2/bin/python\"; exit 0; fi\n"
                + "if [ \"$1\" = pip ] && [ \"$2\" = install ]; then\n"
                + "  while [ $# -gt 0 ]; do if [ \"$1\" = -r ]; then cp \"$2\" '" + captured + "'; fi; shift; done\n"
                + "  exit 1\n"
                + "fi\n"
                + "exit 1\n");
            File.SetUnixFileMode(uv, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            await using var db = await CleanContextAsync();
            var env = PendingEnvironment("env-a", 1);
            env.Requirements = "# private index\n--index-url https://idx.example/simple\n"
                               + $"foo==1.0 \\\n    {Hash64}\n    # via bar\n\nbar==2.0   # note";
            db.PythonEnvironments.Add(env);
            await db.SaveChangesAsync();
            var (services, config, settings) = await WorkerHostAsync();
            await using var _ = services;
            config[PythonEnvironmentRules.AllowedIndexHostsKey] = "idx.example";
            config["Python:UvExecutable"] = uv;
            var builder = new PythonEnvironmentBuilderHostedService(services.GetRequiredService<IServiceScopeFactory>(),
                config, NullLogger<PythonEnvironmentBuilderHostedService>.Instance, new NoTrace(), settings);

            Assert.True(await builder.BuildOneAsync(Path.Combine(root, "envs"), default));

            var row = await db.PythonEnvironments.AsNoTracking().SingleAsync();
            Assert.Equal(PythonEnvironment.StatusFailed, row.Status);
            Assert.StartsWith("uv pip install failed", row.LastError);
            Assert.Equal($"--index-url https://idx.example/simple\nfoo==1.0 {Hash64}\nbar==2.0\n", await File.ReadAllTextAsync(captured));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }

    // ── an Admin edit while the pip provisioner holds a claim ──────────────

    private sealed class NoAudit : IAuditLogger
    {
        public Task LogAsync(string entityType, Guid? entityId, string action,
            object? before = null, object? after = null, CancellationToken ct = default) => Task.CompletedTask;
    }

    // Runs an action once, right before the first save of the context it is attached to: a worker claiming the row
    // after the controller loaded it and before the controller saved.
    private sealed class BeforeFirstSave(Func<Task> action) : SaveChangesInterceptor
    {
        private bool _done;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_done)
            {
                _done = true;
                await action();
            }
            return result;
        }
    }

    private static AllowedPythonModuleController ModuleController(AppDbContext db) =>
        new(db, new HardeningTestUser(), new NoAudit());

    private async Task<(Guid Id, DateTime ClaimedAt)> ClaimedModuleAsync(AppDbContext db, bool installInSystem = true)
    {
        var module = SkipInstallModule("alpha", 1);
        module.InstallInSystem = installInSystem;
        db.AllowedPythonModules.Add(module);
        await db.SaveChangesAsync();
        await using var worker = pg.NewContext();
        var claim = await PythonPackageProvisionerHostedService.ClaimNextAsync(worker, default);
        Assert.NotNull(claim);
        Assert.Equal(module.AllowedPythonModuleId, claim.Value.Module.AllowedPythonModuleId);
        return (module.AllowedPythonModuleId, claim.Value.ClaimedAt);
    }

    // Editing only the description or the network flag does not change what is installed: the claim survives, and
    // the worker's result (ready or failed) is recorded instead of being dropped until the stale window.
    [PostgresFact]
    public async Task A_description_or_network_edit_while_installing_keeps_the_claim_and_its_result()
    {
        foreach (var (edit, succeeds) in new (WriteAllowedModule Edit, bool Succeeds)[]
                 {
                     (new WriteAllowedModule { Description = "edited while installing" }, true),
                     (new WriteAllowedModule { RequiresNetwork = true }, false),
                 })
        {
            await using var db = await CleanContextAsync();
            var (id, claimedAt) = await ClaimedModuleAsync(db);

            await using (var admin = pg.NewContext())
                await ModuleController(admin).Update(id, edit, default);

            var during = await db.AllowedPythonModules.AsNoTracking().SingleAsync();
            Assert.Equal(AllowedPythonModule.StatusInstalling, during.Status);
            Assert.Equal(claimedAt, during.UpdatedAt);

            await using (var worker = pg.NewContext())
                Assert.Equal(1, succeeds
                    ? await PythonPackageProvisionerHostedService.MarkReadyAsync(worker, id, claimedAt, "1.0.0", default)
                    : await PythonPackageProvisionerHostedService.MarkFailedClaimedAsync(worker, id, claimedAt, "pip install failed", default));

            var row = await db.AllowedPythonModules.AsNoTracking().SingleAsync();
            if (succeeds)
            {
                Assert.Equal(AllowedPythonModule.StatusReady, row.Status);
                Assert.Equal("1.0.0", row.InstalledVersion);
                Assert.Equal("edited while installing", row.Description);
            }
            else
            {
                Assert.Equal(AllowedPythonModule.StatusFailed, row.Status);
                Assert.Equal("pip install failed", row.Error);
                Assert.True(row.RequiresNetwork);
            }
        }
    }

    // The same edit saved after a worker claimed a row the controller loaded while it was pending.
    [PostgresFact]
    public async Task A_description_edit_saved_after_a_claim_was_taken_keeps_that_claim()
    {
        await using var db = await CleanContextAsync();
        var module = SkipInstallModule("alpha", 1);
        module.InstallInSystem = true;
        db.AllowedPythonModules.Add(module);
        await db.SaveChangesAsync();
        var id = module.AllowedPythonModuleId;

        DateTime? claimedAt = null;
        var claimFirst = new BeforeFirstSave(async () =>
        {
            await using var worker = pg.NewContext();
            claimedAt = (await PythonPackageProvisionerHostedService.ClaimNextAsync(worker, default))!.Value.ClaimedAt;
        });
        await using (var admin = pg.NewContext(claimFirst))
            await ModuleController(admin).Update(id, new WriteAllowedModule { Description = "late edit" }, default);

        Assert.NotNull(claimedAt);
        await using (var worker = pg.NewContext())
            Assert.Equal(1, await PythonPackageProvisionerHostedService.MarkReadyAsync(worker, id, claimedAt.Value, "1.0.0", default));
        var row = await db.AllowedPythonModules.AsNoTracking().SingleAsync();
        Assert.Equal(AllowedPythonModule.StatusReady, row.Status);
        Assert.Equal("late edit", row.Description);
    }

    // The audit filter saves on the request's context after the action returns. A metadata edit leaves nothing for
    // that save to write back, so a claim taken between the edit and the audit row keeps its timestamp and the
    // worker's result (ready, failed or released) is recorded.
    [PostgresFact]
    public async Task The_audit_save_after_a_metadata_edit_keeps_a_claim_taken_in_between()
    {
        foreach (var editTargets in new[] { false, true })
        foreach (var settle in new[] { "ready", "failed", "released" })
        {
            await using var db = await CleanContextAsync();
            var module = SkipInstallModule("alpha", 1);
            db.AllowedPythonModules.Add(module);
            var env = PendingEnvironment("env-a", 1);
            env.Status = PythonEnvironment.StatusReady;
            db.PythonEnvironments.Add(env);
            await db.SaveChangesAsync();
            var id = module.AllowedPythonModuleId;
            var edit = editTargets
                ? new WriteAllowedModule { EnvironmentIds = [env.PythonEnvironmentId] }
                : new WriteAllowedModule { Description = "edited before the claim" };

            var user = new HardeningTestUser();
            await using var request = pg.NewContext();
            await ModuleController(request).Update(id, edit, default);
            // Nothing tracked (the module, its links, the re-queued environments) is left for a later save to write.
            Assert.False(request.ChangeTracker.HasChanges());

            DateTime claimedAt;
            await using (var worker = pg.NewContext())
            {
                var claim = await PythonPackageProvisionerHostedService.ClaimNextAsync(worker, default);
                Assert.NotNull(claim);
                claimedAt = claim.Value.ClaimedAt;
            }

            var audits = await db.AuditEvents.CountAsync(a => a.EntityId == id);
            var audit = new AuditLogger(request, user, new HttpContextAccessor(), NullLogger<AuditLogger>.Instance);
            await audit.LogAsync("allowed_python_module", id, "update", after: new { Id = id }, ct: default);
            // The audit row was written, so the save that could have carried a stale UpdatedAt did run.
            Assert.Equal(audits + 1, await db.AuditEvents.CountAsync(a => a.EntityId == id));

            var during = await db.AllowedPythonModules.AsNoTracking().SingleAsync();
            Assert.Equal(AllowedPythonModule.StatusInstalling, during.Status);
            Assert.Equal(claimedAt, during.UpdatedAt);

            await using (var worker = pg.NewContext())
                Assert.Equal(1, settle switch
                {
                    "ready" => await PythonPackageProvisionerHostedService.MarkReadyAsync(worker, id, claimedAt, "1.0.0", default),
                    "failed" => await PythonPackageProvisionerHostedService.MarkFailedClaimedAsync(worker, id, claimedAt, "pip install failed", default),
                    _ => await PythonPackageProvisionerHostedService.ReleaseClaimAsync(worker, id, claimedAt, default),
                });

            var row = await db.AllowedPythonModules.AsNoTracking().SingleAsync();
            Assert.Equal(settle switch
            {
                "ready" => AllowedPythonModule.StatusReady,
                "failed" => AllowedPythonModule.StatusFailed,
                _ => AllowedPythonModule.StatusPending,
            }, row.Status);
            if (editTargets)
                Assert.True(await db.PythonModuleEnvironments.AnyAsync(l =>
                    l.AllowedPythonModuleId == id && l.PythonEnvironmentId == env.PythonEnvironmentId));
            else
                Assert.Equal("edited before the claim", row.Description);
        }
    }

    // An edit that changes the install (the pin, the system target) still takes the row back from the worker: its
    // result for the old definition is not recorded, and the row is queued again with the new one.
    [PostgresFact]
    public async Task An_install_changing_edit_while_installing_still_invalidates_the_claim()
    {
        foreach (var edit in new[]
                 {
                     new WriteAllowedModule { PipSpec = "alpha==2.0.0" },
                     new WriteAllowedModule { InstallInSystem = false },
                 })
        {
            await using var db = await CleanContextAsync();
            var (id, claimedAt) = await ClaimedModuleAsync(db);

            await using (var admin = pg.NewContext())
                await ModuleController(admin).Update(id, edit, default);

            await using (var worker = pg.NewContext())
            {
                Assert.Equal(0, await PythonPackageProvisionerHostedService.MarkReadyAsync(worker, id, claimedAt, "1.0.0", default));
                Assert.Equal(0, await PythonPackageProvisionerHostedService.MarkFailedClaimedAsync(worker, id, claimedAt, "late", default));
                Assert.Equal(0, await PythonPackageProvisionerHostedService.ReleaseClaimAsync(worker, id, claimedAt, default));
            }
            var row = await db.AllowedPythonModules.AsNoTracking().SingleAsync();
            Assert.Equal(AllowedPythonModule.StatusPending, row.Status);
            Assert.Null(row.InstalledVersion);
            Assert.Null(row.Error);
            Assert.NotEqual(claimedAt, row.UpdatedAt);
        }
    }

    // A pin change or a retry saved after a worker claimed a row the controller loaded while it was pending: the row
    // goes back to pending (Status is written although it looked unchanged), not left `installing` under a claim
    // nobody can finish.
    [PostgresFact]
    public async Task A_requeue_saved_after_a_claim_was_taken_puts_the_row_back_in_the_queue()
    {
        foreach (var retry in new[] { false, true })
        {
            await using var db = await CleanContextAsync();
            var module = SkipInstallModule("alpha", 1);
            module.InstallInSystem = true;
            db.AllowedPythonModules.Add(module);
            await db.SaveChangesAsync();
            var id = module.AllowedPythonModuleId;

            DateTime? claimedAt = null;
            var claimFirst = new BeforeFirstSave(async () =>
            {
                await using var worker = pg.NewContext();
                claimedAt = (await PythonPackageProvisionerHostedService.ClaimNextAsync(worker, default))!.Value.ClaimedAt;
            });
            await using (var admin = pg.NewContext(claimFirst))
            {
                if (retry) await ModuleController(admin).Retry(id, default);
                else await ModuleController(admin).Update(id, new WriteAllowedModule { PipSpec = "alpha==2.0.0" }, default);
            }

            Assert.NotNull(claimedAt);
            await using (var worker = pg.NewContext())
                Assert.Equal(0, await PythonPackageProvisionerHostedService.MarkReadyAsync(worker, id, claimedAt.Value, "1.0.0", default));
            var row = await db.AllowedPythonModules.AsNoTracking().SingleAsync();
            Assert.Equal(AllowedPythonModule.StatusPending, row.Status);
            Assert.Equal(retry ? "alpha==1.0.0" : "alpha==2.0.0", row.PipSpec);
        }
    }

    // ── index credentials never reach an error message ─────────────────────

    // A stored password with `=` in it, restored into a submission that moves the URL into an option position.
    [PostgresFact]
    public async Task A_restored_password_with_an_equals_sign_is_not_in_the_update_error()
    {
        await using var db = await CleanContextAsync();
        var env = PendingEnvironment("env-a", 1);
        env.Requirements = "--index-url https://ci:dG9rZW4=@pypi.internal.example/simple\nfoo==1.0";
        db.PythonEnvironments.Add(env);
        await db.SaveChangesAsync();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [PythonEnvironmentRules.AllowedIndexHostsKey] = "pypi.internal.example",
            })
            .Build();

        await using var admin = pg.NewContext();
        var controller = new PythonEnvironmentController(
            new PythonEnvironmentService(admin, new HardeningTestUser(), config), new NoAudit());
        var ex = await Assert.ThrowsAsync<ValidationException>(() => controller.Update(env.PythonEnvironmentId,
            new WritePythonEnvironment { Requirements = "--https://***@pypi.internal.example/simple\nfoo==1.0" }, default));

        Assert.StartsWith("line 1:", ex.Message);
        Assert.DoesNotContain("dG9rZW4", ex.Message);
        Assert.DoesNotContain("ci:", ex.Message);
        var row = await db.PythonEnvironments.AsNoTracking().SingleAsync();
        Assert.Equal(env.Requirements, row.Requirements);
    }

    // A legacy row with the colon form, stored before the rules: the builder refuses it, and neither the stored
    // LastError nor the API response holds the password.
    [PostgresFact]
    public async Task A_legacy_colon_form_row_is_refused_without_its_password_in_last_error()
    {
        await using var db = await CleanContextAsync();
        var env = PendingEnvironment("env-a", 1);
        env.Requirements = "--index-url:https://reader:sample==@idx.example/simple\nfoo==1.0";
        db.PythonEnvironments.Add(env);
        await db.SaveChangesAsync();
        var (services, config, settings) = await WorkerHostAsync();
        await using var _ = services;
        config[PythonEnvironmentRules.AllowedIndexHostsKey] = "idx.example";
        config["Python:UvExecutable"] = "/nonexistent/uv";
        var builder = new PythonEnvironmentBuilderHostedService(services.GetRequiredService<IServiceScopeFactory>(),
            config, NullLogger<PythonEnvironmentBuilderHostedService>.Instance, new NoTrace(), settings);

        Assert.True(await builder.BuildOneAsync(Path.Combine(Path.GetTempPath(), $"envs-{Guid.NewGuid()}"), default));

        var row = await db.PythonEnvironments.AsNoTracking().SingleAsync();
        Assert.Equal(PythonEnvironment.StatusFailed, row.Status);
        Assert.StartsWith("requirements refused: line 1:", row.LastError);
        Assert.DoesNotContain("reader", row.LastError);
        Assert.DoesNotContain("sample", row.LastError);

        await using var reader = pg.NewContext();
        var controller = new PythonEnvironmentController(
            new PythonEnvironmentService(reader, new HardeningTestUser(), config), new NoAudit());
        var response = (await controller.GetById(env.PythonEnvironmentId, default)).Value!;
        Assert.DoesNotContain("reader", response.LastError);
        Assert.DoesNotContain("sample", response.LastError);
        Assert.DoesNotContain("sample", response.Requirements);
    }
}
