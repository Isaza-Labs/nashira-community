using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.BackgroundServices;
using nashira_backend.Configuration.Modules;
using nashira_backend.Controllers;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Exceptions;
using nashira_backend.Services.Ai.Seed;
using nashira_backend.Services.Settings;
using nashira_backend.Services.Trace;
using nashira_backend.Services.Worker.Python;

namespace nashira_backend.Tests;

// Runtime Python provisioning policy: off unless the deployment opts in, the deployment value
// as the ceiling over the Admin setting, exact pins only, an index allowlist, no interpreter
// downloads, and the pre-built ssh-legacy environment that keeps the SSH fallback working
// while provisioning is off.
public class PythonProvisioningPolicyTests
{
    private const string Key = PythonProvisioningPolicy.Key;

    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)))
            .Build();

    private static string RepoFile(string relative, [CallerFilePath] string thisFile = "")
    {
        for (var dir = new DirectoryInfo(Path.GetDirectoryName(thisFile)!); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate) && Directory.Exists(Path.Combine(dir.FullName, "deploy"))) return File.ReadAllText(candidate);
        }
        throw new InvalidOperationException($"{relative} not found above {thisFile}");
    }

    // A settings provider over an in-memory database, with one stored value (or none) for the key.
    private static async Task<(AppSettingsProvider Settings, ServiceProvider Services)> Settings(
        IConfiguration config, string? stored)
    {
        var database = $"provisioning-{Guid.NewGuid()}";
        var services = new ServiceCollection()
            .AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(database))
            .BuildServiceProvider();
        var settings = new AppSettingsProvider(
            services.GetRequiredService<IServiceScopeFactory>(), config, NullLogger<AppSettingsProvider>.Instance);
        await settings.SeedAsync();
        if (stored is not null)
        {
            using var scope = services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.SystemSettings.FirstAsync(s => s.SettingKey == Key)).SettingValue = stored;
            await db.SaveChangesAsync();
            await settings.RefreshAsync();
        }
        return (settings, services);
    }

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

    private static (bool Provisioner, bool Builder) BothServices(
        IConfiguration config, AppSettingsProvider settings, IServiceProvider services)
    {
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var provisioner = new PythonPackageProvisionerHostedService(scopes, config,
            NullLogger<PythonPackageProvisionerHostedService>.Instance, new NoTrace(), settings);
        var builder = new PythonEnvironmentBuilderHostedService(scopes, config,
            NullLogger<PythonEnvironmentBuilderHostedService>.Instance, new NoTrace(), settings);
        return (provisioner.Policy.Enabled, builder.Policy.Enabled);
    }

    // ── defaults ────────────────────────────────────────────────────────────

    [Fact]
    public void Nothing_configured_means_provisioning_is_off()
    {
        Assert.False(PythonProvisioningPolicy.DeploymentAllows(Config()));
        Assert.Equal(new PythonProvisioningDecision(false, PythonProvisioningDecision.ReasonDeploymentOff),
            PythonProvisioningPolicy.Decide(PythonProvisioningPolicy.DeploymentAllows(Config()), storedAdminValue: null));
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("True", true)]
    [InlineData(" true ", true)]
    [InlineData("false", false)]
    [InlineData("", false)]
    [InlineData("yes", false)]
    [InlineData("1", false)]
    [InlineData("TRUE\t", true)]
    // bool.TryParse would accept these; a malformed deployment value must not
    [InlineData("true\0", false)]
    [InlineData("\0true", false)]
    [InlineData("true\0\0 ", false)]
    public void Only_an_explicit_true_deployment_value_allows_provisioning(string value, bool allowed)
    {
        Assert.Equal(allowed, PythonProvisioningPolicy.DeploymentAllows(Config((Key, value))));
    }

    // Until the stored Admin values have been read once, an Admin "off" cannot be seen, so provisioning is off.
    [Fact]
    public void Provisioning_waits_for_the_first_settings_load()
    {
        var config = Config((Key, "true"));
        var services = new ServiceCollection()
            .AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase($"unloaded-{Guid.NewGuid()}"))
            .BuildServiceProvider();
        var settings = new AppSettingsProvider(
            services.GetRequiredService<IServiceScopeFactory>(), config, NullLogger<AppSettingsProvider>.Instance);

        Assert.False(settings.Loaded);
        Assert.Equal(new PythonProvisioningDecision(false, PythonProvisioningDecision.ReasonSettingsNotLoaded),
            PythonProvisioningPolicy.Decide(config, settings));
        Assert.Equal((false, false), BothServices(config, settings, services));
        // With the deployment off the deployment is still the reason.
        Assert.Equal(PythonProvisioningDecision.ReasonDeploymentOff,
            PythonProvisioningPolicy.Decide(Config((Key, "false")), settings).Reason);
    }

    // The workers drain their queue through this helper: the policy is asked before every claim.
    [Fact]
    public async Task Draining_stops_at_the_next_item_once_provisioning_is_turned_off()
    {
        var enabled = true;
        var processed = new List<int>();
        var queue = new Queue<int>([1, 2, 3, 4]);

        var count = await PythonProvisioningPolicy.DrainAsync(() => enabled, _ =>
        {
            if (queue.Count == 0) return Task.FromResult(false);
            processed.Add(queue.Dequeue());
            if (processed.Count == 2) enabled = false; // a configuration reload between two queued jobs
            return Task.FromResult(true);
        }, default);

        Assert.Equal(2, count);
        Assert.Equal([1, 2], processed);
        Assert.Equal([3, 4], queue);

        enabled = false;
        Assert.Equal(0, await PythonProvisioningPolicy.DrainAsync(() => enabled, _ => throw new InvalidOperationException("claimed while off"), default));
    }

    [Fact]
    public void The_pip_provisioner_skips_every_pip_configuration_file()
    {
        var host = new System.Collections.Hashtable
        {
            ["PATH"] = "/usr/bin", ["PIP_CONFIG_FILE"] = "/etc/attacker/pip.conf", ["PIP_INDEX_URL"] = "https://pypi.attacker.example/simple",
        };
        var devnull = OperatingSystem.IsWindows() ? "nul" : "/dev/null";

        // The install, the import probes, and an operator who lists the variable for pass-through: always the null device.
        Assert.Equal(devnull, PythonPackageProvisionerHostedService.ChildEnvironment(host, null, null)["PIP_CONFIG_FILE"]);
        Assert.Equal(devnull, PythonPackageProvisionerHostedService.ChildEnvironment(host, "/pkgs/site", null)["PIP_CONFIG_FILE"]);
        var passed = PythonPackageProvisionerHostedService.ChildEnvironment(host, null, ["PIP_CONFIG_FILE", "PIP_INDEX_URL", "HTTPS_PROXY"]);
        Assert.Equal(devnull, passed["PIP_CONFIG_FILE"]);
        Assert.False(passed.ContainsKey("PIP_INDEX_URL"));
    }

    [Fact]
    public void Shipped_defaults_are_off()
    {
        Assert.Contains("\"PackageProvisioningEnabled\": false", RepoFile("nashira_backend/appsettings.json"));
        Assert.Contains("\"PackageProvisioningEnabled\": false", RepoFile("nashira_backend/appsettings.Development.json"));
        Assert.Contains("Python__PackageProvisioningEnabled: ${PYTHON_PACKAGE_PROVISIONING:-false}",
            RepoFile("deploy/docker-compose.yml"));
        Assert.Contains("PYTHON_PACKAGE_PROVISIONING=false", RepoFile("deploy/.env.example"));
        Assert.Equal("false", AppSettingDefinition.Find(Key)!.Default);
    }

    [Fact]
    public void Production_image_is_production_and_compose_adds_no_index_host()
    {
        Assert.Contains("ASPNETCORE_ENVIRONMENT=Production", RepoFile("deploy/Dockerfile"));
        Assert.Contains("Python__AllowedIndexHosts: ${PYTHON_ALLOWED_INDEX_HOSTS:-}", RepoFile("deploy/docker-compose.yml"));
    }

    // ── the deployment value is the ceiling ─────────────────────────────────

    [Theory]
    // deployment, stored Admin value, enabled
    [InlineData(null, "true", false)]
    [InlineData("false", "true", false)]
    [InlineData("false", null, false)]
    [InlineData("true", "false", false)]
    [InlineData("true", null, true)]
    [InlineData("true", "true", true)]
    // a stored value that does not parse fails closed: it counts as an Admin "off"
    [InlineData("true", "maybe", false)]
    [InlineData("true", "1", false)]
    [InlineData("true", "true\0", false)]
    [InlineData("false", "maybe", false)]
    // a blank stored value is a hand-edited row, not a cleared one (that is NULL): off too
    [InlineData("true", "", false)]
    [InlineData("true", "   ", false)]
    [InlineData("true", "\t\n", false)]
    [InlineData("false", "", false)]
    [InlineData("false", "   ", false)]
    public async Task Provisioner_and_builder_apply_the_deployment_ceiling(string? deployment, string? stored, bool enabled)
    {
        var config = Config((Key, deployment));
        var (settings, services) = await Settings(config, stored);
        await using var _ = services;

        Assert.Equal((enabled, enabled), BothServices(config, settings, services));
    }

    [Fact]
    public async Task The_reason_says_which_side_turned_it_off()
    {
        var off = Config((Key, "false"));
        var (s1, p1) = await Settings(off, "true");
        await using var _1 = p1;
        Assert.Equal(PythonProvisioningDecision.ReasonDeploymentOff, PythonProvisioningPolicy.Decide(off, s1).Reason);

        var on = Config((Key, "true"));
        var (s2, p2) = await Settings(on, "false");
        await using var _2 = p2;
        Assert.Equal(PythonProvisioningDecision.ReasonAdminOff, PythonProvisioningPolicy.Decide(on, s2).Reason);

        var (s3, p3) = await Settings(on, null);
        await using var _3 = p3;
        Assert.Equal(PythonProvisioningDecision.ReasonEnabled, PythonProvisioningPolicy.Decide(on, s3).Reason);

        var (s4, p4) = await Settings(on, "enabled");
        await using var _4 = p4;
        Assert.Equal(PythonProvisioningDecision.ReasonAdminOff, PythonProvisioningPolicy.Decide(on, s4).Reason);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("true", true)]
    [InlineData(" TRUE ", true)]
    [InlineData("false", false)]
    [InlineData("maybe", false)]
    [InlineData("true\0", false)]
    [InlineData("\0true", false)]
    [InlineData("yes", false)]
    [InlineData("1", false)]
    [InlineData("on", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("\t", false)]
    public async Task A_stored_switch_reads_absent_as_null_and_malformed_as_off(string? stored, bool? expected)
    {
        foreach (var deployment in new[] { "true", "false" })
        {
            var (settings, services) = await Settings(Config((Key, deployment)), stored);
            await using var _ = services;
            Assert.Equal(expected, settings.GetStoredBool(Key));
        }
    }

    // No row at all (never seeded) is absent, like a cleared one: the deployment value decides.
    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public async Task A_missing_settings_row_is_no_stored_decision(string deployment, bool enabled)
    {
        var config = Config((Key, deployment));
        var database = $"no-row-{Guid.NewGuid()}";
        await using var services = new ServiceCollection()
            .AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(database))
            .BuildServiceProvider();
        var settings = new AppSettingsProvider(
            services.GetRequiredService<IServiceScopeFactory>(), config, NullLogger<AppSettingsProvider>.Instance);
        await settings.RefreshAsync();

        Assert.True(settings.Loaded);
        Assert.Null(settings.GetStoredBool(Key));
        Assert.Equal(enabled, PythonProvisioningPolicy.Decide(config, settings).Enabled);
    }

    // Blank is only treated as a decision for the stored switch; the other getters still read a blank row as unset.
    [Fact]
    public async Task A_blank_stored_number_still_falls_back_to_configuration()
    {
        const string intKey = "Python:PipInstallTimeoutSeconds";
        var config = Config((intKey, "120"));
        var database = $"blank-int-{Guid.NewGuid()}";
        await using var services = new ServiceCollection()
            .AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(database))
            .BuildServiceProvider();
        using (var scope = services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.SystemSettings.Add(new SystemSetting
            {
                SystemSettingId = Guid.NewGuid(), Provider = AppSettingDefinition.Provider, SettingKey = intKey,
                SettingValue = "  ", IsActive = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        var settings = new AppSettingsProvider(
            services.GetRequiredService<IServiceScopeFactory>(), config, NullLogger<AppSettingsProvider>.Instance);
        await settings.RefreshAsync();

        Assert.Equal(120, settings.GetInt(intKey, 300));
    }

    [Fact]
    public async Task The_settings_screen_names_the_default_until_the_settings_are_loaded()
    {
        var config = Config((Key, "true"));
        var database = $"unloaded-screen-{Guid.NewGuid()}";
        await using var services = new ServiceCollection()
            .AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(database))
            .BuildServiceProvider();
        // Never refreshed (SeedAsync would refresh): the stored "true" has not been read yet.
        var settings = new AppSettingsProvider(
            services.GetRequiredService<IServiceScopeFactory>(), config, NullLogger<AppSettingsProvider>.Instance);
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.SystemSettings.Add(new SystemSetting
        {
            SystemSettingId = Guid.NewGuid(), Provider = AppSettingDefinition.Provider, SettingKey = Key,
            SettingValue = "true", IsActive = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        var controller = new AdminSettingsController(db, settings, config, ModuleSelection.Parse(null));

        var item = (await controller.Get()).Value!.Items.Single(i => i.Key == Key);

        Assert.False(settings.Loaded);
        Assert.Equal("false", item.Effective);
        Assert.Equal("default", item.Source);
    }

    // The settings screen must not show "on" when the deployment forbids it.
    [Theory]
    // deployment, stored, effective, source
    [InlineData("false", "true", "false", "configuration")]
    [InlineData(null, "true", "false", "default")]
    [InlineData("true", "false", "false", "stored")]
    [InlineData("true", null, "true", "configuration")]
    [InlineData("true", "true", "true", "stored")]
    // a stored value that does not parse fails closed: off, and the stored row is named as the reason
    [InlineData("true", "maybe", "false", "stored")]
    [InlineData("false", "maybe", "false", "configuration")]
    [InlineData("true", "", "false", "stored")]
    [InlineData("true", "   ", "false", "stored")]
    [InlineData("false", "", "false", "configuration")]
    [InlineData(null, "   ", "false", "default")]
    public async Task Settings_screen_shows_the_effective_value_under_the_ceiling(
        string? deployment, string? stored, string effective, string source)
    {
        var config = Config((Key, deployment));
        var (settings, services) = await Settings(config, stored);
        await using var _ = services;
        using var scope = services.CreateScope();
        var controller = new AdminSettingsController(
            scope.ServiceProvider.GetRequiredService<AppDbContext>(), settings, config, ModuleSelection.Parse(null));

        var item = (await controller.Get()).Value!.Items.Single(i => i.Key == Key);

        Assert.Equal(effective, item.Effective);
        Assert.Equal(source, item.Source);
        Assert.Equal("false", item.DefaultValue);
    }

    // ── exact pins ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData("netmiko==4.8.0")]
    [InlineData("Netmiko==4.8.0")]
    [InlineData("python-dateutil==2.9.0.post0")]
    [InlineData("ruamel.yaml==0.18.6")]
    [InlineData("requests[socks]==2.32.3")]
    [InlineData("requests[socks,security]==2.32.3")]
    [InlineData("pkg==1.0rc1")]
    [InlineData("pkg==1.0.dev3")]
    [InlineData("pkg==1!2.0")]
    [InlineData("pkg==1.0+local.7")]
    public void Exact_pins_are_accepted(string spec)
    {
        Assert.Null(PythonEnvironmentRules.ExactPinProblem(spec));
        Assert.Equal(spec, AllowedPythonModuleController.ValidatePipSpecForTests(spec, "module"));
    }

    [Theory]
    [InlineData("netmiko")]
    [InlineData("netmiko>=4")]
    [InlineData("netmiko<=4.8.0")]
    [InlineData("netmiko~=4.8")]
    [InlineData("netmiko!=4.8.0")]
    [InlineData("netmiko>=4,<5")]
    [InlineData("netmiko==4.*")]
    [InlineData("netmiko==4.8.*")]
    [InlineData("netmiko===4.8.0")]
    [InlineData("netmiko==4.8.0,<5")]
    [InlineData("netmiko==")]
    [InlineData("==4.8.0")]
    [InlineData("netmiko==latest")]
    [InlineData("netmiko@https://example.invalid/netmiko.whl")]
    [InlineData("https://example.invalid/netmiko-4.8.0-py3-none-any.whl")]
    [InlineData("git+https://example.invalid/netmiko.git")]
    [InlineData("./netmiko")]
    public void Anything_but_one_exact_pin_is_refused_as_a_pip_spec(string spec)
    {
        Assert.NotNull(PythonEnvironmentRules.ExactPinProblem(spec));
        var ex = Assert.Throws<ValidationException>(() => AllowedPythonModuleController.ValidatePipSpecForTests(spec, "netmiko"));
        Assert.Equal("pip_spec_not_pinned", ex.Code);
    }

    // An omitted pip_spec used to mean "the module name, unpinned".
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void A_missing_pip_spec_is_refused_rather_than_installed_unpinned(string? spec)
    {
        var ex = Assert.Throws<ValidationException>(() => AllowedPythonModuleController.ValidatePipSpecForTests(spec, "netmiko"));
        Assert.Equal("pip_spec_not_pinned", ex.Code);
    }

    private const string Hash1 = "--hash=sha256:b4875b36604bcc7a72339f3b4d3091ce545ce0b4629f77f7844413b1c380d0e6";
    private const string Hash2 = "--hash=sha256:6264cf8afcbd9c10efb832bacabb9a89370452d522f6c20532d2ad0fefcbdd69";
    private static readonly string[] Allowed = ["pypi.internal.example"];

    [Theory]
    [InlineData("netmiko==4.8.0")]
    [InlineData("netmiko==4.8.0\nparamiko==4.0.0")]
    [InlineData("# pinned\n\nnetmiko==4.8.0  # the runner\n")]
    [InlineData("netmiko==4.8.0 " + Hash1)]
    [InlineData("netmiko==4.8.0 " + Hash1 + " " + Hash2)]
    [InlineData("netmiko==4.8.0 \\\n    " + Hash1 + " \\\n    " + Hash2 + "\nscp==0.16.2")]
    [InlineData("requests[socks]==2.32.3")]
    [InlineData("--index-url https://pypi.internal.example/simple\nnetmiko==4.8.0")]
    [InlineData("--index-url=https://pypi.internal.example/simple\nnetmiko==4.8.0")]
    [InlineData("-i https://pypi.internal.example/simple\nnetmiko==4.8.0")]
    [InlineData("--extra-index-url https://user:token@PyPI.Internal.Example:8443/simple\nnetmiko==4.8.0")]
    [InlineData("--index-url https://***@pypi.internal.example/simple/\nnetmiko==4.8.0")]
    [InlineData("--index-url https://pypi.internal.example\nnetmiko==4.8.0")]
    [InlineData("netmiko==4.8.0 \\\n    " + Hash1 + "  # a comment on the last physical line is fine")]
    public void Allowed_requirement_forms_are_accepted(string requirements)
    {
        Assert.Null(PythonEnvironmentRules.RequirementsProblem(requirements, Allowed));
        Assert.Equal(requirements.Trim(), PythonEnvironmentRules.NormalizeRequirements(requirements, Allowed));
    }

    [Theory]
    // unpinned, ranges, wildcards, markers
    [InlineData("netmiko")]
    [InlineData("netmiko>=4,<5")]
    [InlineData("paramiko>=3.5,<5")]
    [InlineData("netmiko==4.*")]
    [InlineData("netmiko == 4.8.0")]
    [InlineData("netmiko==4.8.0 ; python_version >= \"3.8\"")]
    [InlineData("netmiko==4.8.0;python_version>=\"3.8\"")]
    // anything after a pin but sha256 hashes
    [InlineData("netmiko==4.8.0 --hash=md5:0123456789abcdef0123456789abcdef")]
    [InlineData("netmiko==4.8.0 --hash=sha256:b4875b36")]
    [InlineData("netmiko==4.8.0 --hash sha256:b4875b36604bcc7a72339f3b4d3091ce545ce0b4629f77f7844413b1c380d0e6")]
    [InlineData("netmiko==4.8.0 --no-binary=netmiko")]
    [InlineData("netmiko==4.8.0 " + Hash1 + " -i https://pypi.internal.example/simple")]
    // direct URLs, VCS, local paths, file URLs
    [InlineData("netmiko @ https://example.invalid/netmiko-4.8.0-py3-none-any.whl")]
    [InlineData("netmiko@https://example.invalid/netmiko-4.8.0-py3-none-any.whl")]
    [InlineData("git+https://example.invalid/netmiko.git@v4.8.0#egg=netmiko")]
    [InlineData("hg+https://example.invalid/netmiko")]
    [InlineData("https://example.invalid/netmiko-4.8.0-py3-none-any.whl")]
    [InlineData("file:///srv/wheels/netmiko-4.8.0-py3-none-any.whl")]
    [InlineData("./wheels/netmiko-4.8.0-py3-none-any.whl")]
    [InlineData("/srv/wheels/netmiko-4.8.0-py3-none-any.whl")]
    [InlineData("~/netmiko")]
    // other pip options
    [InlineData("--find-links https://pypi.internal.example/wheels\nnetmiko==4.8.0")]
    [InlineData("-f https://pypi.internal.example/wheels\nnetmiko==4.8.0")]
    [InlineData("--trusted-host pypi.internal.example\nnetmiko==4.8.0")]
    [InlineData("--no-index\nnetmiko==4.8.0")]
    [InlineData("--pre\nnetmiko==4.8.0")]
    [InlineData("--extra-index https://pypi.internal.example/simple\nnetmiko==4.8.0")]
    [InlineData("-r other.txt")]
    [InlineData("-e ./local")]
    // index URLs: http, another host, malformed
    [InlineData("--index-url http://pypi.internal.example/simple\nnetmiko==4.8.0")]
    [InlineData("--extra-index-url https://pypi.attacker.example/simple\nnetmiko==4.8.0")]
    [InlineData("--extra-index-url https://pypi.internal.example.attacker.example/simple\nnetmiko==4.8.0")]
    [InlineData("--index-url file:///srv/simple\nnetmiko==4.8.0")]
    [InlineData("--index-url\nnetmiko==4.8.0")]
    [InlineData("--index-url https://pypi.internal.example/simple extra\nnetmiko==4.8.0")]
    [InlineData("-ihttps://pypi.internal.example/simple\nnetmiko==4.8.0")]
    // backslash continuations
    [InlineData("netmiko==4.8.0\\\n" + Hash1)]
    [InlineData("netmiko==4.8.0 \\ \n    " + Hash1)]
    [InlineData("netmiko==4.8.0 \\")]
    [InlineData("netmiko==4.8.0 \\\n# the hash\n    " + Hash1)]
    [InlineData("# pinned set \\\n--extra-index-url https://pypi.attacker.example/simple\nnetmiko==4.8.0")]
    [InlineData("# pinned set \\\nnetmiko==4.8.0")]
    [InlineData("netmiko==4.8.0 \\\n    --find-links https://pypi.internal.example/wheels")]
    [InlineData("netmiko\\\n>=4")]
    // an inline comment ending in a backslash: pip drops the next line into the comment, uv reads it on its own
    [InlineData("netmiko==4.8.0 # a comment \\\n./hidden-line-dir")]
    [InlineData("netmiko==4.8.0 # a comment \\\n--index-url https://pypi.attacker.example/simple")]
    [InlineData("netmiko==4.8.0 # a comment \\\nparamiko>=3")]
    [InlineData("netmiko==4.8.0 \\\n    " + Hash1 + " # a comment \\\n    " + Hash2)]
    // environment variables: uv and pip expand ${VAR} before parsing
    [InlineData("--index-url https://u${EVIL}@pypi.internal.example/simple\nnetmiko==4.8.0")]
    [InlineData("--index-url https://${HOST}/simple\nnetmiko==4.8.0")]
    [InlineData("--index-url https://$EVIL@pypi.internal.example/simple\nnetmiko==4.8.0")]
    [InlineData("netmiko==${VERSION}")]
    [InlineData("netmiko==4.8.0 --hash=sha256:${HASH}")]
    // ambiguous index URLs
    [InlineData("-i https://user@evil.example@pypi.internal.example/simple\nnetmiko==4.8.0")]
    [InlineData("--index-url https://u%40evil.example@pypi.internal.example/simple\nnetmiko==4.8.0")]
    [InlineData("--index-url https://pypi%2Einternal.example/simple\nnetmiko==4.8.0")]
    [InlineData("--index-url https://evil.example\\@pypi.internal.example/simple\nnetmiko==4.8.0")]
    [InlineData("--index-url https://pypi.internal.example\\simple\nnetmiko==4.8.0")]
    [InlineData("--index-url https://pypi.internal.example/simple?x=1\nnetmiko==4.8.0")]
    [InlineData("--index-url https://pypi.internal.example/simple#frag\nnetmiko==4.8.0")]
    [InlineData("--index-url https://pypi.internal.example:99999/simple\nnetmiko==4.8.0")]
    [InlineData("--index-url HTTPS://pypi.internal.example/simple\nnetmiko==4.8.0")]
    [InlineData("--index-url https://[::1]/simple\nnetmiko==4.8.0")]
    // characters outside printable ASCII, which the two parsers may split or trim differently
    [InlineData("netmiko==4.8.0\u00a0# comment \\\n--index-url https://pypi.attacker.example/simple")]
    [InlineData("netmiko==4.8.0\v# comment \\\n--index-url https://pypi.attacker.example/simple")]
    [InlineData("netmiko==4.8.0\fparamiko==4.0.0")]
    [InlineData("netmiko==4.8.0\u2028--index-url https://pypi.attacker.example/simple")]
    public void Requirement_lines_outside_the_allowlist_are_refused(string requirements)
    {
        Assert.NotNull(PythonEnvironmentRules.RequirementsProblem(requirements, Allowed));
        var ex = Assert.Throws<ValidationException>(() => PythonEnvironmentRules.NormalizeRequirements(requirements, Allowed));
        Assert.Equal("python_env_requirements_invalid", ex.Code);
    }

    [Fact]
    public void Without_an_allowlist_no_index_option_is_accepted()
    {
        const string text = "--index-url https://pypi.org/simple\nnetmiko==4.8.0";
        Assert.NotNull(PythonEnvironmentRules.RequirementsProblem(text, []));
        Assert.Throws<ValidationException>(() => PythonEnvironmentRules.NormalizeRequirements(text));
        Assert.Null(PythonEnvironmentRules.RequirementsProblem("netmiko==4.8.0", []));
    }

    [Theory]
    [InlineData(null, new string[0])]
    [InlineData("", new string[0])]
    [InlineData("pypi.internal.example", new[] { "pypi.internal.example" })]
    [InlineData(" PyPI.Internal.Example , mirror.example ,,", new[] { "mirror.example", "pypi.internal.example" })]
    [InlineData("https://pypi.internal.example,host:8443,a/b,ok.example", new[] { "ok.example" })]
    public void The_index_allowlist_is_read_from_deployment_configuration(string? value, string[] expected)
    {
        var hosts = PythonEnvironmentRules.AllowedIndexHosts(Config((PythonEnvironmentRules.AllowedIndexHostsKey, value)));
        Assert.Equal(expected, hosts.OrderBy(h => h, StringComparer.Ordinal));
    }

    [Fact]
    public void Refusals_name_the_line_and_mask_index_credentials()
    {
        var problem = PythonEnvironmentRules.RequirementsProblem(
            "netmiko==4.8.0\n--find-links=https://user:s3cret@pypi.internal.example/wheels", Allowed)!;
        Assert.StartsWith("line 2:", problem);
        Assert.DoesNotContain("s3cret", problem);

        problem = PythonEnvironmentRules.RequirementsProblem(
            "netmiko @ https://user:s3cret@files.example/n.whl", Allowed)!;
        Assert.DoesNotContain("s3cret", problem);
        Assert.Contains("direct URL", problem);

        problem = PythonEnvironmentRules.RequirementsProblem(
            "--index-url https://user:s3cret@pypi.attacker.example/simple", Allowed)!;
        Assert.DoesNotContain("s3cret", problem);
        Assert.Contains("pypi.attacker.example", problem);
    }

    // What the builder checks before uv runs is the EFFECTIVE requirements: the row's own lines
    // and every spec the allowlist contributes.
    [Fact]
    public void Effective_requirements_are_checked_including_contributed_specs()
    {
        Assert.Null(PythonEnvironmentRules.RequirementsProblem(
            PythonEnvironmentRules.EffectiveRequirements("netmiko==4.8.0", ["jinja2==3.1.4"]), []));

        var contributedRange = PythonEnvironmentRules.EffectiveRequirements("netmiko==4.8.0", ["jinja2>=3"]);
        Assert.Contains("jinja2>=3", PythonEnvironmentRules.RequirementsProblem(contributedRange, [])!);

        var contributedUnpinned = PythonEnvironmentRules.EffectiveRequirements("netmiko==4.8.0", ["jinja2"]);
        Assert.NotNull(PythonEnvironmentRules.RequirementsProblem(contributedUnpinned, []));

        // A row saved before the rule, with the ranges earlier releases seeded.
        var legacy = PythonEnvironmentRules.EffectiveRequirements(PythonEnvironmentSeeder.LegacySshRequirements, []);
        Assert.StartsWith("line 1:", PythonEnvironmentRules.RequirementsProblem(legacy, []));
    }

    [Fact]
    public void Environment_service_refuses_ranges_on_create_and_update()
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"env-service-{Guid.NewGuid()}").Options);
        var service = new PythonEnvironmentService(db, new HardeningTestUser(),
            Config((PythonEnvironmentRules.AllowedIndexHostsKey, "pypi.internal.example")));

        Assert.Throws<ValidationException>(() =>
            service.CreateAsync(new PythonEnvironmentDraft(Name: "ranges", Requirements: "paramiko>=3.5,<5"), default)
                .GetAwaiter().GetResult());

        var row = service.CreateAsync(new PythonEnvironmentDraft(Name: "pinned",
            Requirements: "--index-url https://pypi.internal.example/simple\nparamiko==4.0.0"), default).GetAwaiter().GetResult();
        Assert.Throws<ValidationException>(() =>
            service.UpdateAsync(row.PythonEnvironmentId, new PythonEnvironmentDraft(Requirements: "paramiko"), default)
                .GetAwaiter().GetResult());
        Assert.Throws<ValidationException>(() =>
            service.UpdateAsync(row.PythonEnvironmentId,
                new PythonEnvironmentDraft(Requirements: "--extra-index-url https://other.example/simple\nparamiko==4.0.0"), default)
                .GetAwaiter().GetResult());
    }

    // ── argument lists ──────────────────────────────────────────────────────

    [Fact]
    public void Every_uv_command_refuses_interpreter_downloads()
    {
        var venv = PythonEnvironmentBuilderHostedService.VenvArguments("/envs/x.1.tmp", "3.12");
        var install = PythonEnvironmentBuilderHostedService.InstallArguments("/envs/x.1.tmp/bin/python", "/envs/.r.txt", onlyBinary: true);
        var freeze = PythonEnvironmentBuilderHostedService.FreezeArguments("/envs/x.1.tmp/bin/python");

        foreach (var args in new[] { venv, install, freeze })
        {
            Assert.Contains("--no-python-downloads", args);
            Assert.Contains("--no-config", args);
        }
        Assert.Equal(["venv", "/envs/x.1.tmp", "--python", "3.12", "--relocatable"], venv.Take(5));
        Assert.Equal(["--only-binary", ":all:"], install.TakeLast(2));
        Assert.DoesNotContain("--only-binary", PythonEnvironmentBuilderHostedService.InstallArguments("/p", "/r", onlyBinary: false));
    }

    [Fact]
    public void A_missing_interpreter_fails_the_build_with_the_reason()
    {
        var error = PythonEnvironmentBuilderHostedService.BuildFailure("uv venv", 2, "",
            "error: No interpreter found for Python 3.11 in managed installations or search path");
        Assert.StartsWith("uv venv failed (exit 2): Python interpreter not found", error);
        Assert.Contains("downloads are disabled", error);
    }

    [Fact]
    public void Pip_installs_are_isolated_from_pip_configuration()
    {
        var args = PythonPackageProvisionerHostedService.InstallArguments("/pkgs/site", "netmiko==4.8.0", onlyBinary: true);
        Assert.Contains("--isolated", args);
        Assert.Contains("--no-input", args);
        Assert.Equal(["install"], args.Take(1));
        Assert.Equal("netmiko==4.8.0", args[^1]);
        Assert.Equal(["--only-binary", ":all:"], args.Skip(args.Count - 3).Take(2));
        foreach (var kept in new[] { "--target", "--upgrade", "--break-system-packages", "--no-cache-dir", "--disable-pip-version-check" })
            Assert.Contains(kept, args);
    }

    // ── continuation lines: what is validated is what uv reads ──────────────

    private static readonly string[] TwoHosts = ["allowed.invalid", "idx.example"];

    private const string HashA = "--hash=sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string HashB = "--hash=sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    // uv does not join a continuation that starts on an option line, so it would read each later line as an option
    // or a requirement of its own: another index, find-links, a direct URL, an unpinned name.
    public static TheoryData<string> ContinuedOptionLines => new()
    {
        "--index-url https://allowed.invalid/\\\n--extra-index-url=https://attacker.invalid/simple\\\n"
            + "--find-links=https://attacker.invalid/wheels\\\nhttps://attacker.invalid/pwn-1.0.tar.gz",
        "--index-url https://allowed.invalid/simple\\\nnetmiko",
        "--index-url https://allowed.invalid/simple\\\n--find-links=https://attacker.invalid/wheels",
        "--index-url https://allowed.invalid/simple\\\n--extra-index-url=https://attacker.invalid/simple",
        "--extra-index-url https://allowed.invalid/simple \\\n--find-links https://attacker.invalid/wheels",
        "-i https://allowed.invalid/simple \\\n" + HashA,
        "--index-url https://reader:sample\\\n@idx.example/simple\nfoo==1.0",
        // a continued pin may only carry its hashes onto the next line
        "foo==1.0 \\\n--index-url https://attacker.invalid/simple",
        "foo==1.0 \\\nbar==2.0",
        "foo==1.0 \\\n" + HashA + " \\\n\nbar==2.0",
        "   \\\nfoo==1.0",
        // a backslash anywhere but at the very end of a line
        "foo==1.0 \\\\\n" + HashA,
        "\\foo==1.0",
        "foo==1.0 \\ " + HashA,
    };

    [Theory]
    [MemberData(nameof(ContinuedOptionLines))]
    public void A_continued_option_line_is_refused_on_save_and_before_a_build(string requirements)
    {
        Assert.NotNull(PythonEnvironmentRules.RequirementsProblem(requirements, TwoHosts));
        Assert.Throws<ValidationException>(() => PythonEnvironmentRules.NormalizeRequirements(requirements, TwoHosts));
        // The builder validates the effective requirements (own plus allowlist) and gets no file to hand uv.
        var effective = PythonEnvironmentRules.EffectiveRequirements(requirements, ["jinja2==3.1.4"]);
        Assert.Null(PythonEnvironmentRules.CanonicalRequirements(effective, TwoHosts, out var problem));
        Assert.NotNull(problem);
    }

    [Fact]
    public void A_pin_continued_onto_its_hashes_is_still_allowed()
    {
        var text = $"foo==1.0 \\\n    {HashA} \\\n    {HashB}\n    # via bar\nbar==2.0";
        Assert.Null(PythonEnvironmentRules.RequirementsProblem(text, []));
        Assert.Equal(text, PythonEnvironmentRules.NormalizeRequirements(text, []));
    }

    [Fact]
    public void The_file_handed_to_uv_holds_the_validated_logical_lines_only()
    {
        var text = "# private index\n--index-url https://reader:sample@idx.example/simple\n"
                   + $"foo==1.0 \\\n    {HashA} \\\n\t{HashB}\n    # via bar\n\nBar[x,y]==2.0   # note\n--extra-index-url=https://idx.example/x";
        Assert.Null(PythonEnvironmentRules.RequirementsProblem(text, TwoHosts));

        var canonical = PythonEnvironmentRules.CanonicalRequirements(text, TwoHosts, out var problem);

        Assert.Null(problem);
        Assert.Equal(
            "--index-url https://reader:sample@idx.example/simple\n"
            + $"foo==1.0 {HashA} {HashB}\n"
            + "Bar[x,y]==2.0\n"
            + "--extra-index-url=https://idx.example/x",
            canonical);
        Assert.DoesNotContain("\\", canonical);
        Assert.DoesNotContain("#", canonical);
        Assert.DoesNotContain("\t", canonical);
        // The canonical form is itself valid, and canonical again.
        Assert.Equal(canonical, PythonEnvironmentRules.CanonicalRequirements(canonical, TwoHosts, out _));
    }

    [Fact]
    public void The_builder_hands_uv_the_canonical_file()
    {
        var builder = RepoFile("nashira_backend/BackgroundServices/PythonEnvironmentBuilderHostedService.cs");
        Assert.Contains("PythonEnvironmentRules.CanonicalRequirements(requirements, AllowedIndexHosts, out var refused)", builder);
        Assert.Contains("File.WriteAllTextAsync(requirementsFile, canonical + \"\\n\", ct)", builder);
        Assert.DoesNotContain("File.WriteAllTextAsync(requirementsFile, requirements", builder);
    }

    [Theory]
    [InlineData("--index-url https://reader:sample\\\n@idx.example/simple\nfoo==1.0")]
    [InlineData("--index-url https://reader:sam\\\nple@idx.example/simple\nfoo==1.0")]
    [InlineData("--index-url https://rea\\\n    der:sample@idx.example/simple\nfoo==1.0")]
    [InlineData("--index-url https://reader:sample\\\r\n@idx.example/simple\r\nfoo==1.0")]
    public void A_stored_credential_split_across_a_continuation_is_masked(string stored)
    {
        var masked = PythonEnvironmentRules.MaskCredentials(stored)!;
        Assert.DoesNotContain("sample", masked);
        Assert.DoesNotContain("sam", masked);
        Assert.Contains($"https://{PythonEnvironmentRules.MaskedUserInfo}@idx.example/simple", masked);
        Assert.Contains("foo==1.0", masked);
        // And it cannot be saved that way in the first place.
        Assert.Throws<ValidationException>(() => PythonEnvironmentRules.NormalizeRequirements(stored, TwoHosts));
    }

    [Fact]
    public void A_refused_option_is_named_without_its_credentials()
    {
        var ex = Assert.Throws<ValidationException>(() =>
            PythonEnvironmentRules.NormalizeRequirements("-rhttps://reader:secret@idx.example/x\nfoo==1.0", TwoHosts));
        Assert.DoesNotContain("secret", ex.Message);
        Assert.DoesNotContain("reader", ex.Message);
        Assert.StartsWith("`-r` is not allowed", ex.Message);
    }

    // A password may contain `=` (base64 padding). A stored one restored into a submission that puts the URL in an
    // option position must not come back in the refusal: cutting the option at its `=` before masking would end the
    // echoed text inside the password, before the `@` masking looks for.
    [Fact]
    public void A_restored_password_with_an_equals_sign_is_never_echoed()
    {
        string[] hosts = ["pypi.internal.example"];
        const string stored = "--index-url https://ci:dG9rZW4=@pypi.internal.example/simple\nfoo==1.0";
        Assert.Null(PythonEnvironmentRules.RequirementsProblem(stored, hosts));
        Assert.Equal("--index-url https://***@pypi.internal.example/simple\nfoo==1.0", PythonEnvironmentRules.MaskCredentials(stored));

        var restored = PythonEnvironmentRules.RestoreMaskedCredentials(
            "--https://***@pypi.internal.example/simple\nfoo==1.0", stored);
        Assert.Contains("ci:dG9rZW4=@", restored);

        var ex = Assert.Throws<ValidationException>(() => PythonEnvironmentRules.NormalizeRequirements(restored, hosts));
        Assert.StartsWith("line 1:", ex.Message);
        Assert.DoesNotContain("dG9rZW4", ex.Message);
        Assert.DoesNotContain("ci:", ex.Message);
    }

    // A row saved before the rules existed, refused before a build: the refusal is stored in LastError, where
    // response masking cannot help once the `@` has been cut off.
    [Fact]
    public void A_legacy_colon_form_index_option_is_refused_without_its_password()
    {
        const string legacy = "--index-url:https://reader:sample==@idx.example/simple\nfoo==1.0";

        Assert.Null(PythonEnvironmentRules.CanonicalRequirements(legacy, TwoHosts, out var refused));
        Assert.StartsWith("line 1:", refused);
        Assert.DoesNotContain("reader", refused);
        Assert.DoesNotContain("sample", refused);

        var ex = Assert.Throws<ValidationException>(() => PythonEnvironmentRules.NormalizeRequirements(legacy, TwoHosts));
        Assert.DoesNotContain("reader", ex.Message);
        Assert.DoesNotContain("sample", ex.Message);
    }

    // Every spelling that puts a URL with credentials where an option goes, with and without `=` inside the
    // password: nothing of the userinfo reaches the message, on save or before a build.
    [Theory]
    [InlineData("--index-url:https://reader:se=cret@idx.example/simple")]
    [InlineData("--index-url:https://reader:secret@idx.example/simple")]
    [InlineData("-i:https://reader:se=cret@idx.example/simple")]
    [InlineData("-ihttps://reader:se=cret@idx.example/simple")]
    [InlineData("--https://reader:se=cret@idx.example/simple")]
    [InlineData("--find-links=https://reader:se=cret@idx.example/wheels")]
    [InlineData("--find-links https://reader:se=cret@idx.example/wheels")]
    [InlineData("--trusted-host=reader:se=cret@idx.example")]
    [InlineData("-rhttps://reader:se=cret@idx.example/x")]
    [InlineData("-r=https://reader:se=cret@idx.example/x")]
    [InlineData("--requirement=https://reader:se=cret@idx.example/x")]
    [InlineData("-ehttps://reader:se=cret@idx.example/x")]
    [InlineData("-chttps://reader:se=cret@idx.example/x")]
    [InlineData("--index-url=https://reader:se=cret@other.example/simple")]
    [InlineData("--index-url https://reader:se=cret@idx.example/simple?x=1")]
    [InlineData("foo==1.0 --hash=https://reader:se=cret@idx.example")]
    [InlineData("foo @ https://reader:se=cret@idx.example/foo.whl")]
    public void No_refusal_echoes_index_credentials(string line)
    {
        var text = $"bar==2.0\n{line}";
        var ex = Assert.Throws<ValidationException>(() => PythonEnvironmentRules.NormalizeRequirements(text, TwoHosts));
        Assert.DoesNotContain("se=cret", ex.Message);
        Assert.DoesNotContain("reader", ex.Message);
        Assert.DoesNotContain("cret", ex.Message);

        Assert.Null(PythonEnvironmentRules.CanonicalRequirements(text, TwoHosts, out var refused));
        Assert.DoesNotContain("reader", refused);
        Assert.DoesNotContain("cret", refused);
    }

    // Ordinary mistakes still name what was refused.
    [Theory]
    [InlineData("--find-links=https://idx.example/wheels", "`--find-links`")]
    [InlineData("--find-links=https://reader:se=cret@idx.example/wheels", "`--find-links`")]
    [InlineData("--trusted-host idx.example", "`--trusted-host`")]
    [InlineData("--no-index", "`--no-index`")]
    [InlineData("-f https://idx.example/wheels", "`-f`")]
    [InlineData("--index-url:https://idx.example/simple", "the option at the start of the line")]
    public void A_refused_option_is_named_when_it_is_a_plain_option_name(string line, string named)
    {
        var problem = PythonEnvironmentRules.RequirementsProblem($"bar==2.0\n{line}", TwoHosts)!;
        Assert.StartsWith($"line 2: {named} is not allowed", problem);
    }

    [Theory]
    [InlineData("foo==1.0\n")]
    [InlineData("foo==1.0\r")]
    public void A_trailing_newline_is_not_part_of_an_exact_pin(string spec)
    {
        Assert.False(PythonEnvironmentRules.IsExactPin(spec));
        Assert.False(PythonEnvironmentRules.IsValidName("ssh-legacy\n"));
        Assert.Equal("only printable ASCII characters, spaces and tabs are allowed",
            PythonEnvironmentRules.RequirementsProblem("--index-url https://idx.example/simple\r", TwoHosts)?.Split(": ", 2)[1]);
    }

    // ── pip and a custom CA bundle ──────────────────────────────────────────

    [Fact]
    public void A_listed_pip_cert_is_passed_to_pip_as_an_argument()
    {
        var host = new System.Collections.Hashtable { ["PIP_CERT"] = "/etc/ssl/private-ca.pem", ["PIP_INDEX_URL"] = "https://x.invalid/" };

        var cert = PythonPackageProvisionerHostedService.PipCert(["PIP_CERT", "HTTPS_PROXY"], host);
        Assert.Equal("/etc/ssl/private-ca.pem", cert);
        var args = PythonPackageProvisionerHostedService.InstallArguments("/pkgs/site", "netmiko==4.8.0", onlyBinary: true, cert);
        var at = args.IndexOf("--cert");
        Assert.True(at > 0);
        Assert.Equal("/etc/ssl/private-ca.pem", args[at + 1]);
        Assert.Contains("--isolated", args);
        Assert.Equal("netmiko==4.8.0", args[^1]);
        // Still the only PIP_* setting that reaches pip: the child environment skips every pip.conf.
        Assert.DoesNotContain(args, a => a.Contains("x.invalid", StringComparison.Ordinal));
        Assert.Equal(OperatingSystem.IsWindows() ? "nul" : "/dev/null",
            PythonPackageProvisionerHostedService.ChildEnvironment(host, null, ["PIP_CERT"])["PIP_CONFIG_FILE"]);
    }

    [Fact]
    public void Without_a_listed_and_set_pip_cert_no_cert_argument_is_added()
    {
        var set = new System.Collections.Hashtable { ["PIP_CERT"] = "/etc/ssl/private-ca.pem" };
        var empty = new System.Collections.Hashtable { ["PIP_CERT"] = "  " };
        Assert.Null(PythonPackageProvisionerHostedService.PipCert(["HTTPS_PROXY"], set));
        Assert.Null(PythonPackageProvisionerHostedService.PipCert([], set));
        Assert.Null(PythonPackageProvisionerHostedService.PipCert(["PIP_CERT"], empty));
        Assert.Null(PythonPackageProvisionerHostedService.PipCert(["PIP_CERT"], new System.Collections.Hashtable()));
        Assert.DoesNotContain("--cert",
            PythonPackageProvisionerHostedService.InstallArguments("/pkgs/site", "netmiko==4.8.0", onlyBinary: true, cert: null));
    }

    // ── pre-built ssh-legacy ────────────────────────────────────────────────

    [Fact]
    public async Task Seeded_ssh_legacy_uses_exact_pins()
    {
        using var db = NewDb();
        await PythonEnvironmentSeeder.SeedAsync(db);
        var row = await db.PythonEnvironments.SingleAsync();

        Assert.Equal(PythonEnvironmentSeeder.SshLegacyRequirements, row.Requirements);
        Assert.Contains("paramiko==4.0.0", row.Requirements);
        Assert.Null(PythonEnvironmentRules.RequirementsProblem(row.Requirements, []));
        Assert.All(row.Requirements.Split('\n'), line => Assert.True(PythonEnvironmentRules.IsExactPin(line), line));
    }

    private static AppDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"prebuilt-{Guid.NewGuid()}").Options);

    internal static async Task<PythonEnvironment> SeedRow(AppDbContext db, Action<PythonEnvironment>? change = null)
    {
        await PythonEnvironmentSeeder.SeedAsync(db);
        var row = await db.PythonEnvironments.SingleAsync();
        change?.Invoke(row);
        await db.SaveChangesAsync();
        return row;
    }

    // Which rows are eligible is decided by reading only (PlanAdoptionAsync), and is checked here on the in-memory
    // provider. Publication claims the row with conditional UPDATEs the in-memory provider does not run; it is
    // checked against a real Postgres in PythonProvisioningPostgresTests.

    private static Task<PythonEnvironmentSeeder.PrebuiltOutcome> Plan(PrebuiltWorld world, AppDbContext db, DateTime? now = null) =>
        world.PlanAsync(db, now).ContinueWith(t => t.Result.Outcome);

    [NocaLinuxFact]
    public async Task A_fresh_seed_is_eligible_for_the_prebuilt_environment()
    {
        using var world = new PrebuiltWorld();
        using var db = NewDb();
        var row = await SeedRow(db);

        var plan = await world.PlanAsync(db);

        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.Eligible, plan.Outcome);
        Assert.Equal(row.PythonEnvironmentId, plan.Row!.PythonEnvironmentId);
        Assert.Contains("paramiko==4.0.0", plan.PrebuiltRequirements);
        // Planning reads only: nothing on disk or in the row changed.
        Assert.False(File.Exists(world.Link) || Directory.Exists(world.Link));
        Assert.Equal(PythonEnvironment.StatusPending, (await db.PythonEnvironments.AsNoTracking().SingleAsync()).Status);
    }

    [NocaLinuxFact]
    public async Task A_usable_existing_build_is_never_replaced()
    {
        using var world = new PrebuiltWorld();
        using var db = NewDb();
        var existing = Path.Combine(world.Envs, "ssh-legacy.0123abcd");
        Directory.CreateDirectory(PythonPackagesLayout.BinDir(existing));
        File.WriteAllText(PythonPackagesLayout.Interpreter(existing), "");
        PythonEnvironmentBuilderHostedService.PointLinkAt(world.Envs, "ssh-legacy", "ssh-legacy.0123abcd");
        await SeedRow(db, r =>
        {
            r.Requirements = PythonEnvironmentSeeder.LegacySshRequirements;
            r.Status = PythonEnvironment.StatusReady;
            r.RequirementsHash = "built-from-ranges";
        });

        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.AlreadyUsable, await Plan(world, db));
        // Adoption stops at the plan, so nothing is claimed or relinked.
        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.AlreadyUsable, await world.AdoptAsync(db));
        Assert.Equal("ssh-legacy.0123abcd", new DirectoryInfo(world.Link).LinkTarget);
    }

    [NocaLinuxTheory]
    [InlineData(PythonEnvironment.StatusPending)]
    [InlineData(PythonEnvironment.StatusFailed)]
    [InlineData(PythonEnvironment.StatusReady)] // marked ready, build missing from disk
    public async Task An_unusable_row_with_the_old_seeded_ranges_is_eligible(string status)
    {
        using var world = new PrebuiltWorld();
        using var db = NewDb();
        await SeedRow(db, r => { r.Requirements = PythonEnvironmentSeeder.LegacySshRequirements; r.Status = status; });

        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.Eligible, await Plan(world, db));
    }

    [NocaLinuxFact]
    public async Task An_edited_row_is_not_adopted()
    {
        using var world = new PrebuiltWorld();
        using var db = NewDb();
        await SeedRow(db, r => r.Requirements = "netmiko==4.8.0\nparamiko==3.5.1");

        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.DefinitionDiffers, await world.AdoptAsync(db));
        Assert.False(new DirectoryInfo(world.Link).Exists);
    }

    [NocaLinuxFact]
    public async Task A_row_with_another_python_is_not_adopted()
    {
        using var world = new PrebuiltWorld();
        using var db = NewDb();
        await SeedRow(db, r => r.PythonVersion = "3.11");
        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.DefinitionDiffers, await Plan(world, db));
    }

    internal static async Task TargetFromAllowlist(AppDbContext db, Guid envId)
    {
        var module = new AllowedPythonModule
        {
            AllowedPythonModuleId = Guid.NewGuid(), Module = "jinja2", Source = AllowedPythonModule.SourcePip,
            PipSpec = "jinja2==3.1.4", Status = AllowedPythonModule.StatusReady, IsActive = true,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        db.AllowedPythonModules.Add(module);
        db.PythonModuleEnvironments.Add(new PythonModuleEnvironment
        {
            AllowedPythonModuleId = module.AllowedPythonModuleId, PythonEnvironmentId = envId, CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    [NocaLinuxFact]
    public async Task A_row_the_allowlist_adds_packages_to_is_not_adopted()
    {
        using var world = new PrebuiltWorld();
        using var db = NewDb();
        var row = await SeedRow(db);
        await TargetFromAllowlist(db, row.PythonEnvironmentId);

        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.DefinitionDiffers, await Plan(world, db));
    }

    [NocaLinuxFact]
    public async Task An_image_pinning_other_versions_is_not_adopted()
    {
        using var world = new PrebuiltWorld(marker: PrebuiltWorld.Marker.Replace("paramiko==4.0.0", "paramiko==3.5.1"));
        using var db = NewDb();
        await SeedRow(db);
        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.DefinitionDiffers, await Plan(world, db));
    }

    [NocaLinuxTheory]
    [InlineData(false, true)]  // no interpreter
    [InlineData(true, false)]  // no marker: the image build did not complete
    public async Task An_incomplete_prebuilt_environment_is_ignored(bool interpreter, bool marker)
    {
        using var world = new PrebuiltWorld(interpreter, marker ? PrebuiltWorld.Marker : null);
        using var db = NewDb();
        var row = await SeedRow(db);

        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.NoPrebuilt, await world.AdoptAsync(db));
        Assert.Equal(PythonEnvironment.StatusPending, row.Status);
    }

    [NocaLinuxFact]
    public async Task A_live_build_claim_is_left_alone_but_an_abandoned_one_is_recovered()
    {
        using var world = new PrebuiltWorld();
        using var db = NewDb();
        var now = new DateTime(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);
        var row = await SeedRow(db, r => { r.Status = PythonEnvironment.StatusBuilding; r.ClaimedBy = "other:1"; });

        // A claim inside the builder's stale-claim window: its builder may still be running.
        row.ClaimedAt = now - PythonEnvironmentBuilderHostedService.StaleClaim + TimeSpan.FromMinutes(1);
        await db.SaveChangesAsync();
        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.Building, await Plan(world, db, now));

        // Older than the window, or no claim time at all: the process that held it died.
        row.ClaimedAt = now - PythonEnvironmentBuilderHostedService.StaleClaim - TimeSpan.FromMinutes(1);
        await db.SaveChangesAsync();
        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.Eligible, await Plan(world, db, now));
        row.ClaimedAt = null;
        await db.SaveChangesAsync();
        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.Eligible, await Plan(world, db, now));
    }

    [NocaLinuxTheory]
    [InlineData(true)]   // a real directory
    [InlineData(false)]  // a regular file, which rename(2) would silently replace
    public async Task An_occupied_path_is_never_replaced(bool directory)
    {
        using var world = new PrebuiltWorld();
        using var db = NewDb();
        Directory.CreateDirectory(world.Envs);
        if (directory)
        {
            Directory.CreateDirectory(world.Link);
            File.WriteAllText(Path.Combine(world.Link, "keep.txt"), "an operator's directory");
        }
        else
        {
            File.WriteAllText(world.Link, "an operator's file");
        }
        await SeedRow(db);

        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.PathOccupied, await world.AdoptAsync(db));
        Assert.True(directory ? File.Exists(Path.Combine(world.Link, "keep.txt")) : File.ReadAllText(world.Link) == "an operator's file");
        Assert.True(PythonEnvironmentSeeder.IsOccupied(world.Link));
    }

    [NocaLinuxFact]
    public async Task A_dangling_link_does_not_block_adoption()
    {
        using var world = new PrebuiltWorld();
        using var db = NewDb();
        Directory.CreateDirectory(world.Envs);
        PythonEnvironmentBuilderHostedService.PointLinkAt(world.Envs, "ssh-legacy", "ssh-legacy.gone0000");
        await SeedRow(db, r => r.Status = PythonEnvironment.StatusReady);

        Assert.False(PythonEnvironmentSeeder.IsOccupied(world.Link));
        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.Eligible, await Plan(world, db));
    }

    [Fact]
    public async Task Without_a_prebuilt_environment_nothing_changes()
    {
        using var db = NewDb();
        var row = await SeedRow(db);
        var missing = Path.Combine(Path.GetTempPath(), $"no-prebuilt-{Guid.NewGuid()}");

        Assert.Equal(PythonEnvironmentSeeder.PrebuiltOutcome.NoPrebuilt,
            await PythonEnvironmentSeeder.AdoptPrebuiltAsync(db, Path.Combine(missing, "envs"), missing));
        Assert.Equal(PythonEnvironment.StatusPending, row.Status);
    }

    [Fact]
    public void The_dockerfile_prebuilds_ssh_legacy_where_the_seeder_looks()
    {
        var dockerfile = RepoFile("deploy/Dockerfile");
        var dir = $"{PythonPackagesLayout.DefaultPrebuiltEnvsDir}/{PythonEnvironmentSeeder.SshLegacyName}";
        var python = $"{dir}/bin/python";
        // The image is Linux; on a Windows development host the layout names Scripts\python.exe instead.
        if (!OperatingSystem.IsWindows()) Assert.Equal(python, PythonPackagesLayout.Interpreter(dir));
        Assert.Contains($"uv venv {dir} --python /usr/bin/python3", dockerfile);
        // Installed into, and checked against, the interpreter the seeder and the resolver use, from the ssh-legacy
        // file (SupplyChainPinningTests checks the install's flags and its pairing with the check).
        Assert.Contains($"pip3 --python {python} install", dockerfile);
        Assert.Contains("-r /usr/local/lib/nashira_python/requirements-ssh-legacy.txt", dockerfile);
        Assert.Contains($"pip3 --python={python} check", dockerfile);
        Assert.Contains($"{dir}/{PythonPackagesLayout.PrebuiltMarkerFile}", dockerfile);
        Assert.Contains("--no-python-downloads", dockerfile);
        // Outside the backend_pyenv volume, which an existing deployment's copy would never reach.
        Assert.False(dir.StartsWith(PythonPackagesLayout.DefaultPackagesDir, StringComparison.Ordinal));
    }
}

// A pre-built environment on disk (interpreter + marker) and an envs dir, in a temp directory.
internal sealed class PrebuiltWorld : IDisposable
{
    public readonly string Root = Directory.CreateTempSubdirectory("prebuilt-").FullName;
    public string Envs => Path.Combine(Root, "pyenv", "envs");
    public string Prebuilt => Path.Combine(Root, "image");
    public string PrebuiltDir => Path.Combine(Prebuilt, PythonEnvironmentSeeder.SshLegacyName);
    public string Link => Path.Combine(Envs, PythonEnvironmentSeeder.SshLegacyName);

    public const string Marker =
        "# header\nbcrypt==5.1.0 \\\n    --hash=sha256:aa\nnetmiko==4.8.0 \\\n    --hash=sha256:bb\n"
        + "ntc-templates==9.4.1 \\\n    --hash=sha256:cc\nparamiko==4.0.0 \\\n    --hash=sha256:dd\n"
        + "textfsm==2.1.2 \\\n    --hash=sha256:ee\n";

    public PrebuiltWorld(bool interpreter = true, string? marker = Marker)
    {
        Directory.CreateDirectory(PythonPackagesLayout.BinDir(PrebuiltDir));
        if (interpreter) File.WriteAllText(PythonPackagesLayout.Interpreter(PrebuiltDir), "");
        if (marker is not null) File.WriteAllText(Path.Combine(PrebuiltDir, PythonPackagesLayout.PrebuiltMarkerFile), marker);
    }

    public Task<PythonEnvironmentSeeder.AdoptionPlan> PlanAsync(AppDbContext db, DateTime? now = null) =>
        PythonEnvironmentSeeder.PlanAdoptionAsync(db, Envs, Prebuilt, now ?? DateTime.UtcNow);

    public Task<PythonEnvironmentSeeder.PrebuiltOutcome> AdoptAsync(AppDbContext db) =>
        PythonEnvironmentSeeder.AdoptPrebuiltAsync(db, Envs, Prebuilt);

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); } catch { /* best effort */ }
    }
}
