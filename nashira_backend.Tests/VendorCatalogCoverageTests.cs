using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Seed;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace nashira_backend.Tests;

// Check the raw catalogs before the seeder normalizes keys and skips duplicates.
public class VendorCatalogCoverageTests
{
    private sealed class Catalog
    {
        public string Platform { get; set; } = string.Empty;
        public string? Description { get; set; }
        public List<Command> Commands { get; set; } = [];
    }

    private sealed class Command
    {
        public string Intent { get; set; } = string.Empty;
        [YamlMember(Alias = "command")]
        public string CommandText { get; set; } = string.Empty;
        public string? Description { get; set; }
        public bool? ReadOnly { get; set; }
        public string? ParserTemplate { get; set; }
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "nashira.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static string VendorDir() => Path.Combine(RepoRoot(), "nashira_backend", "Skills", "vendors");

    private static readonly Lazy<Dictionary<string, Catalog>> Catalogs = new(ParseCatalogs);

    private static IReadOnlyDictionary<string, Catalog> LoadAll() => Catalogs.Value;

    private static Dictionary<string, Catalog> ParseCatalogs()
    {
        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .WithDuplicateKeyChecking()
            .Build();
        var result = new Dictionary<string, Catalog>(StringComparer.Ordinal);
        foreach (var file in Directory.GetFiles(VendorDir(), "*.yaml"))
        {
            var catalog = deserializer.Deserialize<Catalog>(File.ReadAllText(file));
            Assert.NotNull(catalog);
            result[Path.GetFileNameWithoutExtension(file)] = catalog!;
        }
        return result;
    }

    [Fact]
    public void Every_catalog_parses_has_a_platform_and_no_duplicate_intents()
    {
        var catalogs = LoadAll();
        Assert.NotEmpty(catalogs);

        foreach (var (file, catalog) in catalogs)
        {
            Assert.False(string.IsNullOrWhiteSpace(catalog.Platform), $"{file}: missing platform");
            Assert.Equal(file, catalog.Platform);
            Assert.False(string.IsNullOrWhiteSpace(catalog.Description), $"{file}: missing description");
            Assert.NotEmpty(catalog.Commands);

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in catalog.Commands)
            {
                Assert.False(string.IsNullOrWhiteSpace(c.Intent), $"{file}: empty intent");
                Assert.False(string.IsNullOrWhiteSpace(c.CommandText), $"{file}: {c.Intent} has no command");
                Assert.False(string.IsNullOrWhiteSpace(c.Description), $"{file}: {c.Intent} has no description");
                Assert.True(seen.Add(c.Intent.Trim()), $"{file}: duplicate intent {c.Intent}");
                Assert.Equal(c.Intent.Trim().ToLowerInvariant(), c.Intent);
            }
        }
    }

    [Fact]
    public void Capability_matrix_lists_each_catalog_and_its_config_intents()
    {
        var rows = File.ReadLines(Path.Combine(VendorDir(), "README.md"))
            .Where(line => line.StartsWith("| `", StringComparison.Ordinal))
            .Select(line => line.Trim('|').Split('|', StringSplitOptions.TrimEntries))
            .Where(cells => cells.Length == 6)
            .ToDictionary(cells => cells[0].Trim('`'));
        var catalogs = LoadAll();
        Assert.Equal(catalogs.Keys.Order(), rows.Keys.Order());

        string[] reads = ["show_running_config", "show_candidate_config", "show_config_diff", "show_commit_history"];
        foreach (var (platform, catalog) in catalogs)
        {
            var row = rows[platform];
            for (var i = 0; i < reads.Length; i++)
                Assert.Equal(catalog.Commands.Any(c => c.Intent == reads[i]) ? "✓" : "—", row[i + 1]);

            var writes = catalog.Commands.Where(c => c.ReadOnly == false).Select(c => c.Intent);
            var documented = Regex.Matches(row[5], @"`(\w+)`").Select(m => m.Groups[1].Value);
            Assert.Equal(writes.Order(), documented.Order());
        }
    }

    // Runner device_types that are aliases of a canonical catalog.
    private static readonly Dictionary<string, string> PlatformAliases = new(StringComparer.Ordinal)
    {
        ["juniper"] = "juniper_junos",
        ["aruba_os"] = "aruba_osswitch",
        ["hp_procurve"] = "aruba_osswitch",
        ["huawei_vrp"] = "huawei",
        ["huawei_vrpv8"] = "huawei",
    };

    [Fact]
    public void Every_runner_platform_except_generic_has_a_catalog()
    {
        var catalogs = LoadAll();
        // The runner's string-to-string dictionary is also a YAML flow mapping.
        // Read only VENDOR_FAMILY, without importing Python or its dependencies.
        var runner = File.ReadAllText(Path.Combine(RepoRoot(), "deploy", "python", "nashira_ssh_parsers.py"));
        var mapping = Regex.Match(runner, @"(?ms)^VENDOR_FAMILY\b[^=]*=\s*(\{.*?^\})");
        Assert.True(mapping.Success, "Missing VENDOR_FAMILY dictionary in the SSH runner");
        var families = new DeserializerBuilder().Build()
            .Deserialize<Dictionary<string, string>>(mapping.Groups[1].Value);
        Assert.Contains("generic", families.Keys);
        var missing = families.Keys
            .Where(p => p != "generic")
            .Where(p => !catalogs.ContainsKey(p))
            .Where(p => !(PlatformAliases.TryGetValue(p, out var canonical) && catalogs.ContainsKey(canonical)))
            .ToList();
        Assert.True(missing.Count == 0, "Missing catalogs: " + string.Join(", ", missing));
    }

    [Fact]
    public void Every_catalog_covers_the_core_intents()
    {
        var catalogs = LoadAll();
        string[] core =
        [
            "show_version", "show_interfaces", "show_route_table",
            "show_interface_errors", "show_interface_counters", "show_logging",
        ];
        foreach (var (file, catalog) in catalogs)
        {
            var intents = catalog.Commands.Where(c => c.ReadOnly ?? true)
                .Select(c => c.Intent).ToHashSet(StringComparer.Ordinal);
            foreach (var intent in core)
                Assert.True(intents.Contains(intent), $"{file}: missing core intent {intent}");
            if (file != "linux")
                Assert.Contains("show_running_config", intents);
        }
    }

    [Fact]
    public void Mutating_intents_are_marked_read_only_false()
    {
        var catalogs = LoadAll();
        string[] mutating = ["save_config", "rollback_config", "configure_replace", "commit_confirmed", "archive_config"];
        foreach (var intent in mutating)
            Assert.Contains(catalogs.Values, catalog => catalog.Commands.Any(c => c.Intent == intent));
        foreach (var (file, catalog) in catalogs)
        {
            foreach (var c in catalog.Commands.Where(c => mutating.Contains(c.Intent)))
            {
                Assert.False(c.ReadOnly ?? true, $"{file}: {c.Intent} must set read_only: false");
                if (c.Intent == "commit_confirmed")
                    Assert.Matches(@"^commit (confirmed|trial|timer)\b", c.CommandText.Trim());
            }
            foreach (var c in catalog.Commands.Where(c => c.Intent.StartsWith("show_", StringComparison.Ordinal)))
                Assert.True(c.ReadOnly ?? true, $"{file}: {c.Intent} must be read-only");
        }
    }

    // These commands must work as issued, without a required subcommand or peer name.
    [Theory]
    [InlineData("arista_eos", "show_ha_status", "show redundancy status")]
    [InlineData("arista_eos", "show_qos", "show qos interfaces")]
    [InlineData("arista_eos", "show_aaa", "show aaa methods")]
    [InlineData("cisco_xr", "show_aaa", "show aaa userdb")]
    [InlineData("cisco_xr", "show_interface_counters", "show interfaces")]
    [InlineData("huawei", "show_temperature", "display temperature all")]
    [InlineData("huawei", "show_transceiver", "display transceiver")]
    [InlineData("nokia_sros", "show_aaa", "show system security authentication")]
    [InlineData("aruba_aoscx", "show_archive", "show checkpoint")]
    [InlineData("aruba_aoscx", "show_rollback", "show checkpoint")]
    [InlineData("aruba_aoscx", "show_users", "show user-list")]
    [InlineData("aruba_osswitch", "show_memory", "show system")]
    [InlineData("cisco_asa", "show_filesystem", "show file system")]
    [InlineData("cisco_asa", "show_power", "show environment power-supply")]
    [InlineData("cisco_asa", "show_snmp", "show snmp-server statistics")]
    [InlineData("cisco_xr", "show_filesystem", "show media")]
    [InlineData("cisco_xr", "show_policy_map", "show policy-map interface all")]
    [InlineData("cisco_xr", "show_tech", "show tech-support terminal")]
    [InlineData("cisco_xr", "show_config_diff", "show commit changes diff")]
    [InlineData("cisco_xr", "show_rollback", "show configuration rollback changes last 1 diff")]
    [InlineData("cisco_xr", "rollback_config", "rollback configuration last 1")]
    [InlineData("extreme_exos", "show_interfaces", "show ports no-refresh")]
    [InlineData("extreme_exos", "show_interfaces_brief", "show ports no-refresh")]
    [InlineData("extreme_exos", "show_interface_errors", "show ports rxerrors no-refresh")]
    [InlineData("extreme_exos", "show_interface_counters", "show ports statistics no-refresh")]
    [InlineData("extreme_exos", "show_filesystem", "ls")]
    [InlineData("extreme_exos", "show_vrf", "show virtual-router")]
    [InlineData("fortinet", "show_qos", "diagnose firewall shaper traffic-shaper list")]
    [InlineData("fortinet", "show_ntp", "diagnose sys ntp status")]
    [InlineData("fortinet", "show_transceiver", "get system interface transceiver")]
    [InlineData("mikrotik_routeros", "show_transceiver", "/interface ethernet monitor [find] once")]
    [InlineData("mikrotik_routeros", "show_interface_errors", "/interface ethernet print stats")]
    [InlineData("mikrotik_routeros", "show_users", "/user active print")]
    [InlineData("nokia_srl", "show_etherchannel", "show lag detail")]
    [InlineData("nokia_srl", "show_vrf", "show network-instance summary")]
    [InlineData("nokia_srl", "show_bgp_neighbors", "show network-instance default protocols bgp neighbor * detail")]
    [InlineData("nokia_srl", "show_spanning_tree", "info from state /system network-instance protocols mgmt-stp *")]
    [InlineData("nokia_srl", "show_qos", "info from running /qos")]
    [InlineData("nokia_srl", "show_policy_map", "info from running /qos interfaces")]
    [InlineData("nokia_srl", "save_config", "save startup")]
    [InlineData("nokia_sros", "show_bgp_neighbors", "show router bgp neighbor")]
    [InlineData("nokia_sros", "show_transceiver", "show port detail")]
    [InlineData("nokia_sros", "show_ha_status", "show redundancy synchronization")]
    [InlineData("nokia_sros", "show_qos", "show qos sap-ingress")]
    [InlineData("nokia_sros", "show_policy_map", "show service sap-using")]
    [InlineData("juniper_junos", "show_vrf", "show route instance")]
    [InlineData("juniper_junos", "show_snmp", "show snmp statistics")]
    [InlineData("juniper_junos", "show_ha_status", "show chassis routing-engine")]
    [InlineData("hp_comware", "show_bgp_summary", "display bgp peer ipv4")]
    [InlineData("hp_comware", "show_bgp_neighbors", "display bgp peer ipv4 verbose")]
    [InlineData("hp_comware", "show_ha_status", "display irf")]
    [InlineData("hp_comware", "show_temperature", "display environment")]
    [InlineData("hp_comware", "show_filesystem", "dir")]
    [InlineData("hp_comware", "show_aaa", "display domain")]
    [InlineData("hp_comware", "show_qos", "display qos policy interface")]
    [InlineData("hp_comware", "show_policy_map", "display qos policy user-defined")]
    [InlineData("hp_comware", "show_commit_history", "display configuration commit list")]
    [InlineData("huawei", "show_filesystem", "dir")]
    [InlineData("cisco_nxos", "show_filesystem", "dir")]
    [InlineData("cisco_nxos", "show_qos", "show policy-map system")]
    [InlineData("cisco_nxos", "show_policy_map", "show policy-map")]
    [InlineData("nokia_srl", "show_route_table", "show network-instance default route-table ipv4-unicast summary")]
    [InlineData("nokia_srl", "show_license", "info from state /system license * valid")]
    [InlineData("nokia_srl", "show_commit_history", "info from state /system configuration commit *")]
    [InlineData("mikrotik_routeros", "show_rollback", "/system history print")]
    [InlineData("huawei", "show_aaa", "display aaa configuration")]
    [InlineData("huawei", "show_qos", "display traffic-policy applied-record")]
    [InlineData("huawei", "show_policy_map", "display traffic policy user-defined")]
    [InlineData("risecom_ros", "show_interfaces", "show interface port")]
    [InlineData("risecom_ros", "show_interface_errors", "show interface port statistic")]
    [InlineData("risecom_ros", "show_interface_counters", "show interface port statistic")]
    [InlineData("risecom_ros", "show_logging", "show logging file")]
    [InlineData("risecom_ros", "show_mac_table", "show mac-address-table l2-address")]
    [InlineData("risecom_ros", "show_etherchannel", "show trunk")]
    [InlineData("risecom_ros", "show_users", "show user")]
    [InlineData("risecom_ros", "save_config", "write")]
    public void Operational_intents_use_documented_syntax(string platform, string intent, string expected)
    {
        var entry = Assert.Single(LoadAll()[platform].Commands, c => c.Intent == intent);
        Assert.Equal(expected, entry.CommandText);
    }

    [Theory]
    [InlineData("arista_eos", "configure checkpoint save", "configure checkpoint restore")]
    [InlineData("aruba_aoscx", "copy running-config checkpoint", "checkpoint rollback")]
    [InlineData("cisco_nxos", "checkpoint", "rollback running-config checkpoint")]
    public void Named_checkpoint_rollback_uses_the_archive_created_for_the_change(
        string platform, string create, string restore)
    {
        var commands = LoadAll()[platform].Commands;
        var archive = Assert.Single(commands, c => c.Intent == "archive_config");
        var rollback = Assert.Single(commands, c => c.Intent == "rollback_config");
        Assert.Equal($"{create} nashira-pre-change", archive.CommandText);
        Assert.Equal($"{restore} nashira-pre-change", rollback.CommandText);
    }

    [Fact]
    public void Catalogs_omit_commands_that_need_interactive_answers_or_a_service_id()
    {
        var catalogs = LoadAll();
        // ExtremeXOS asks for confirmation before saving the running configuration.
        Assert.DoesNotContain(catalogs["extreme_exos"].Commands, c => c.Intent == "save_config");
        // The runner cannot answer Comware's save, archive or diagnostic output prompts.
        Assert.DoesNotContain(catalogs["hp_comware"].Commands, c =>
            c.Intent is "rollback_config" or "configure_replace" or "archive_config" or "show_tech");
        // SR OS spanning-tree state is scoped to a specific service.
        Assert.DoesNotContain(catalogs["nokia_sros"].Commands, c => c.Intent == "show_spanning_tree");
        // XR QoS and optics commands require an interface/port argument.
        Assert.DoesNotContain(catalogs["cisco_xr"].Commands, c => c.Intent is "show_qos" or "show_transceiver");
        // Huawei trial commits and rollbacks can prompt Continue? [Y/N].
        Assert.DoesNotContain(catalogs["huawei"].Commands, c =>
            c.Intent is "commit_confirmed" or "rollback_config");
    }

    [Fact]
    public void Every_archive_can_be_listed_before_and_after_creation()
    {
        foreach (var (file, catalog) in LoadAll())
        {
            if (!catalog.Commands.Any(c => c.Intent == "archive_config")) continue;
            Assert.True(catalog.Commands.Any(c => c.Intent == "show_archive" && (c.ReadOnly ?? true)),
                $"{file}: missing read-only show_archive for archive_config");
        }
    }

    [Fact]
    public void Sr_linux_default_direct_exec_omits_intents_that_need_a_candidate_session()
    {
        // Each command gets a separate SSH channel and setup_commands are ignored.
        Assert.DoesNotContain(LoadAll()["nokia_srl"].Commands, c =>
            c.Intent is "show_candidate_config" or "show_config_diff" or "commit_confirmed" or "rollback_config");
    }

    [Fact]
    public void Interface_error_output_keeps_the_interface_headers()
    {
        var catalogs = LoadAll();
        Assert.Equal("show interfaces", Assert.Single(catalogs["cisco_xr"].Commands,
            c => c.Intent == "show_interface_errors").CommandText);
        Assert.Equal("show interfaces extensive", Assert.Single(catalogs["juniper_junos"].Commands,
            c => c.Intent == "show_interface_errors").CommandText);
    }

    [Theory]
    [InlineData("cisco_ios", "show environment power", "show power inline")]
    [InlineData("cisco_xe", "show environment power", "show power inline")]
    [InlineData("aruba_osswitch", "show system power-supply", "show power-over-ethernet brief")]
    public void Chassis_power_and_port_power_resolve_separately(string platform, string supply, string poe)
    {
        var commands = LoadAll()[platform].Commands;
        Assert.Equal(supply, Assert.Single(commands, c => c.Intent == "show_power").CommandText);
        Assert.Equal(poe, Assert.Single(commands, c => c.Intent == "show_poe").CommandText);
    }

    [Theory]
    [InlineData("cisco_ios")]
    [InlineData("cisco_xe")]
    public void Forced_startup_replacement_warns_about_confirmation_and_snapshot(string platform)
    {
        var commands = LoadAll()[platform].Commands;
        foreach (var intent in new[] { "configure_replace", "rollback_config" })
        {
            var entry = Assert.Single(commands, c => c.Intent == intent);
            if (!entry.CommandText.EndsWith(" force", StringComparison.Ordinal)) continue;
            Assert.Contains("without confirmation", entry.Description);
            Assert.Contains("pre-change snapshot", entry.Description);
        }
    }

    [Fact]
    public void Network_intent_families_are_present_across_the_estate()
    {
        var catalogs = LoadAll();
        string[] families =
        [
            "show_spanning_tree", "show_etherchannel", "show_qos", "show_vrf", "show_bgp_neighbors",
            "show_ospf_interface", "show_ntp", "show_aaa", "show_snmp", "show_ha_status",
            "show_license", "show_boot", "show_filesystem", "show_transceiver",
            "show_power", "show_fan", "show_temperature", "show_tech", "show_policy_map",
        ];
        // Linux is a host, not a switch: it legitimately lacks switch-only families.
        var networkCatalogs = catalogs.Where(kv => kv.Key != "linux").ToList();
        foreach (var intent in families)
        {
            var covered = networkCatalogs.Count(kv => kv.Value.Commands.Any(c => c.Intent == intent));
            Assert.True(covered >= 12, $"{intent} covered by only {covered} catalogs");
        }

        // Some features only apply to certain platforms, such as candidate commits.
        string[] specialized =
        [
            "show_port_security", "show_storm_control", "show_bgp_evpn", "show_archive",
            "show_candidate_config", "show_commit_history", "show_rollback", "show_config_diff",
        ];
        foreach (var intent in specialized)
            Assert.Contains(networkCatalogs, kv => kv.Value.Commands.Any(c => c.Intent == intent));
    }

    private sealed class SkillEnvironment(string root) : IWebHostEnvironment
    {
        public string ContentRootPath { get; set; } = root;
        public string WebRootPath { get; set; } = root;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ApplicationName { get; set; } = "tests";
        public string EnvironmentName { get; set; } = "Testing";
    }

    private static async Task<List<KnowledgeArticle>> SeedTwiceAsync(string root)
    {
        var env = new SkillEnvironment(root);
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        await KnowledgeSeedService.SeedAsync(scopes, env, NullLogger.Instance);
        await KnowledgeSeedService.SeedAsync(scopes, env, NullLogger.Instance);

        return await db.KnowledgeArticles.AsNoTracking().ToListAsync();
    }

    [Fact]
    public async Task Runbooks_seed_once_with_path_slugs_and_search_tags()
    {
        (string Stem, string Tag)[] runbooks =
        [
            ("bgp-flap", "bgp"), ("interface-errors", "interfaces"), ("config-rollback", "rollback"),
            ("vlan-change", "vlan"), ("acl-change", "acl"), ("firewall-policy-change", "firewall"),
            ("device-unreachable", "reachability"), ("high-cpu", "cpu"), ("routing-loop", "routing"),
            ("ha-failover", "failover"),
        ];
        var articles = await SeedTwiceAsync(AppContext.BaseDirectory);
        Assert.Contains("nokia", Assert.Single(articles, a => a.Slug == "nokia-srlinux-guide").Tags);
        foreach (var (stem, tag) in runbooks)
        {
            var article = Assert.Single(articles, a => a.Slug == $"runbooks-{stem}");
            Assert.True(article.IsActive);
            Assert.Contains("runbook", article.Tags);
            Assert.Contains(tag, article.Tags);
            Assert.StartsWith("# ", article.Content);
        }
    }

    [Fact]
    public async Task Nested_guides_keep_separate_tags_and_cannot_seed_duplicate_slugs()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var seed = root.CreateSubdirectory("KnowledgeSeed");
            var runbooks = seed.CreateSubdirectory("runbooks");
            var guides = seed.CreateSubdirectory("guides").CreateSubdirectory("routing");
            File.WriteAllText(Path.Combine(runbooks.FullName, "bgp-flap.md"), "# Runbook");
            File.WriteAllText(Path.Combine(guides.FullName, "bgp-flap.md"), "# Routing guide");
            File.WriteAllText(Path.Combine(seed.FullName, "guides-summary.md"), "# Summary");
            File.WriteAllText(Path.Combine(seed.FullName, "guides", "summary.md"), "# Other summary");

            var articles = await SeedTwiceAsync(root.FullName);
            Assert.Contains("runbook", Assert.Single(articles, a => a.Slug == "runbooks-bgp-flap").Tags);
            Assert.Empty(Assert.Single(articles, a => a.Slug == "guides-routing-bgp-flap").Tags);
            Assert.Single(articles, a => a.Slug == "guides-summary");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
