using System.Text.RegularExpressions;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace nashira_backend.Tests;

// Guards the vendor catalogs against the classes of mistakes external reviewers
// (Copilot) have caught: interactive prompts, refresh loops, pager pipes, and
// read-only intents that actually change the device.
public class VendorCommandHygieneTests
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

    private static string VendorDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "nashira.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "nashira_backend", "Skills", "vendors");
    }

    private static IEnumerable<(string File, Catalog Catalog)> LoadAll()
    {
        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .WithDuplicateKeyChecking()
            .Build();
        foreach (var file in Directory.GetFiles(VendorDir(), "*.yaml").OrderBy(f => f))
        {
            var catalog = deserializer.Deserialize<Catalog>(File.ReadAllText(file));
            Assert.NotNull(catalog);
            yield return (Path.GetFileNameWithoutExtension(file), catalog!);
        }
    }

    // Commands that block waiting for a keypress or loop forever on a terminal.
    private static readonly Regex Interactive = new(
        @"((?<!no-)\brefresh\b|\bsave\s+configuration\b|press\s+any\s+key|--more--|\[yes/no\]|\by/n\b|\bconfirm\b\s*$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Pager pipes, shell redirects and help queries are not usable by the runner.
    // Junos-style output filters (| compare, | match, ...) are allowed.
    private static readonly Regex Shellism = new(
        @"(\|(?!\s*(?:compare|match|except|display|count|last|no-more|find)\b)|>|<|\?\s*$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // First tokens that are safe for a read-only intent.
    private static readonly HashSet<string> ReadPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "show", "display", "get", "info", "diagnose", "dir", "file", "ls", "df", "free",
        "top", "uptime", "uname", "whoami", "date", "timedatectl", "journalctl", "lscpu",
        "sensors", "compare", "checkpoint", "admin", "execute", "request", "ip",
        "/export", "/file", "/interface", "/ip", "/log", "/queue", "/routing", "/snmp",
        "/system", "/user",
    };

    [Fact]
    public void Commands_do_not_require_interactive_input()
    {
        var offenders = new List<string>();
        foreach (var (file, catalog) in LoadAll())
            foreach (var c in catalog.Commands)
                if (Interactive.IsMatch(c.CommandText))
                    offenders.Add($"{file}:{c.Intent}: {c.CommandText}");
        Assert.True(offenders.Count == 0, "Interactive commands:\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void Commands_do_not_use_pagers_redirects_or_help_queries()
    {
        var offenders = new List<string>();
        foreach (var (file, catalog) in LoadAll())
            foreach (var c in catalog.Commands)
                if (Shellism.IsMatch(c.CommandText))
                    offenders.Add($"{file}:{c.Intent}: {c.CommandText}");
        Assert.True(offenders.Count == 0, "Shellisms:\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void Read_only_commands_use_read_prefixes()
    {
        var offenders = new List<string>();
        foreach (var (file, catalog) in LoadAll())
            foreach (var c in catalog.Commands)
            {
                if (c.ReadOnly == false) continue;
                var first = c.CommandText.Trim().Split(' ', 2)[0];
                if (!ReadPrefixes.Contains(first))
                    offenders.Add($"{file}:{c.Intent}: {c.CommandText}");
            }
        Assert.True(offenders.Count == 0, "Read-only intents with write verbs:\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void Write_intents_are_explicitly_marked_read_only_false()
    {
        var writeVerbs = new Regex(
            @"^(save|write|commit|rollback|configure|copy|archive|checkpoint\s+(?!diff)|admin\s+save|execute\s+cfg\s+save|tools\s+system\s+configuration\s+generate-checkpoint|/system\s+backup\s+save)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        var offenders = new List<string>();
        foreach (var (file, catalog) in LoadAll())
            foreach (var c in catalog.Commands)
                if (c.ReadOnly != false && writeVerbs.IsMatch(c.CommandText.Trim()))
                    offenders.Add($"{file}:{c.Intent}: {c.CommandText}");
        Assert.True(offenders.Count == 0, "Write commands not marked read_only: false:\n" + string.Join("\n", offenders));
    }
}
