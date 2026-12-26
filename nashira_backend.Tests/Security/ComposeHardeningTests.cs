using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace nashira_backend.Tests.Security;

// The shipped deployment's container controls, one regression test each, read from the files as they
// are in the repository (deploy/docker-compose.yml parsed as YAML, deploy/Dockerfile through the same
// instruction parser SupplyChainPinningTests uses):
//   - the backend API is published on loopback only;
//   - db, backend and frontend drop every capability, set no-new-privileges and run with a read-only
//     root filesystem, writable only through named volumes and bounded tmpfs mounts;
//   - Postgres has no default password: compose refuses to start without POSTGRES_PASSWORD;
//   - the backend image runs as `app`, owns only its volume mount points, and ships ping without a
//     file capability (it could not run with every capability dropped).
public partial class ComposeHardeningTests
{
    private static readonly string[] Services = ["db", "backend", "frontend"];

    // ── files ──────────────────────────────────────────────────────────────

    private static string RepoFile(string relative, [CallerFilePath] string thisFile = "")
    {
        foreach (var start in new[] { Path.GetDirectoryName(thisFile), AppContext.BaseDirectory })
        {
            for (var dir = string.IsNullOrEmpty(start) ? null : new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, relative.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(Path.Combine(dir.FullName, "nashira_backend", "nashira_backend.csproj")) && File.Exists(candidate))
                    return File.ReadAllText(candidate);
            }
        }
        throw new InvalidOperationException($"could not locate {relative} in the repository");
    }

    private static string ComposeText => RepoFile("deploy/docker-compose.yml");

    private static YamlMappingNode Compose()
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(ComposeText));
        return Assert.IsType<YamlMappingNode>(stream.Documents[0].RootNode);
    }

    private static YamlMappingNode Service(string name) =>
        Assert.IsType<YamlMappingNode>(Assert.IsType<YamlMappingNode>(Child(Compose(), "services")).Children[new YamlScalarNode(name)]);

    private static YamlNode? Child(YamlMappingNode map, string key) =>
        map.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;

    private static string? Scalar(YamlMappingNode map, string key) => (Child(map, key) as YamlScalarNode)?.Value;

    private static List<string> Sequence(YamlMappingNode map, string key) =>
        Child(map, key) is YamlSequenceNode seq
            ? [.. seq.Children.Select(n => Assert.IsType<YamlScalarNode>(n).Value ?? "")]
            : [];

    // tmpfs entries as path -> options ("size=16m,mode=1777,...").
    private static Dictionary<string, string> Tmpfs(string service) =>
        Sequence(Service(service), "tmpfs").ToDictionary(
            e => e.Split(':', 2)[0],
            e => e.Contains(':') ? e.Split(':', 2)[1] : "",
            StringComparer.Ordinal);

    private static HashSet<string> Options(string options) => [.. options.Split(',', StringSplitOptions.TrimEntries)];

    // ── ports ──────────────────────────────────────────────────────────────

    [Fact]
    public void The_backend_port_is_published_on_loopback_only()
    {
        var ports = Sequence(Service("backend"), "ports");
        Assert.Equal(["127.0.0.1:${BACKEND_PORT:-8080}:8080"], ports);
    }

    [Fact]
    public void The_frontend_mapping_is_unchanged_and_postgres_is_not_published()
    {
        Assert.Equal(["${FRONTEND_PORT:-3006}:3000"], Sequence(Service("frontend"), "ports"));
        Assert.Null(Child(Service("db"), "ports"));
    }

    // ── least privilege ────────────────────────────────────────────────────

    [Theory]
    [InlineData("db")]
    [InlineData("backend")]
    [InlineData("frontend")]
    public void Each_service_drops_every_capability_and_cannot_gain_privileges(string service)
    {
        var map = Service(service);
        Assert.Equal(["ALL"], Sequence(map, "cap_drop"));
        Assert.Null(Child(map, "cap_add"));
        Assert.Contains("no-new-privileges:true", Sequence(map, "security_opt"));
        Assert.Null(Child(map, "privileged"));
        Assert.Null(Child(map, "devices"));
        Assert.NotEqual("host", Scalar(map, "network_mode"));
        Assert.NotEqual("host", Scalar(map, "pid"));
    }

    [Theory]
    [InlineData("db")]
    [InlineData("backend")]
    [InlineData("frontend")]
    public void Each_service_has_a_read_only_root_filesystem_with_only_bounded_tmpfs_mounts(string service)
    {
        Assert.Equal("true", Scalar(Service(service), "read_only"));
        var tmpfs = Tmpfs(service);
        Assert.NotEmpty(tmpfs);
        foreach (var (path, options) in tmpfs)
        {
            var set = Options(options);
            Assert.True(set.Any(o => o.StartsWith("size=", StringComparison.Ordinal)), $"{service} tmpfs {path} has no size bound");
            Assert.Contains("noexec", set);
            Assert.Contains("nosuid", set);
            Assert.Contains("nodev", set);
        }
    }

    // What the backend needs writable beyond its volumes: /tmp (Ansible run directories, python
    // snippet work directories, pip/uv temp files, the .NET diagnostics socket) and the app user's
    // HOME. Nothing under /app is a tmpfs: what persists there is a named volume.
    [Fact]
    public void The_backend_tmpfs_mounts_are_tmp_and_the_app_users_home()
    {
        var tmpfs = Tmpfs("backend");
        Assert.Equal(["/home/app", "/tmp"], tmpfs.Keys.Order(StringComparer.Ordinal));
        Assert.Contains("mode=1777", Options(tmpfs["/tmp"]));
        Assert.Contains("size=${BACKEND_TMP_SIZE:-256m}", Options(tmpfs["/tmp"]));
        var home = Options(tmpfs["/home/app"]);
        Assert.Contains("uid=1654", home);
        Assert.Contains("gid=1654", home);
        Assert.Contains("mode=0700", home);

        var volumes = Sequence(Service("backend"), "volumes").Select(v => v.Split(':')[1]).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["/app/data/git", "/app/keyring", "/app/pyenv"], volumes);
    }

    // Postgres starts as its own user, so the entrypoint never needs root's capabilities, and its
    // socket directory is a tmpfs.
    [Fact]
    public void Postgres_runs_as_postgres_with_its_socket_directory_on_tmpfs()
    {
        var db = Service("db");
        Assert.Equal("postgres", Scalar(db, "user"));
        Assert.Contains("/var/run/postgresql", Tmpfs("db").Keys);
        Assert.Equal(["db_data:/var/lib/postgresql/data"], Sequence(db, "volumes"));
    }

    // ── no default database password ───────────────────────────────────────

    [GeneratedRegex(@"\$\{POSTGRES_PASSWORD(?<op>[^}]*)\}")]
    private static partial Regex PasswordReference();

    [Fact]
    public void Postgres_has_no_default_password_and_compose_requires_one()
    {
        Assert.DoesNotContain("POSTGRES_PASSWORD:-", ComposeText);
        Assert.DoesNotContain("POSTGRES_PASSWORD-", ComposeText);

        // Every reference is the required form: `:?` fails on unset AND on empty.
        var references = PasswordReference().Matches(ComposeText).ToList();
        Assert.Equal(2, references.Count);
        Assert.All(references, m => Assert.StartsWith(":?", m.Groups["op"].Value));

        var dbEnv = Assert.IsType<YamlMappingNode>(Child(Service("db"), "environment"));
        Assert.Matches(@"^\$\{POSTGRES_PASSWORD:\?[^}]+\}$", Scalar(dbEnv, "POSTGRES_PASSWORD"));
        var backendEnv = Assert.IsType<YamlMappingNode>(Child(Service("backend"), "environment"));
        Assert.Matches(@";Password=\$\{POSTGRES_PASSWORD:\?[^}]+\}$", Scalar(backendEnv, "ConnectionStrings__DefaultConnection"));
    }

    [Fact]
    public void The_env_example_ships_no_postgres_password()
    {
        var lines = RepoFile("deploy/.env.example").Replace("\r\n", "\n").Split('\n');
        Assert.Equal(["POSTGRES_PASSWORD="], lines.Where(l => l.StartsWith("POSTGRES_PASSWORD", StringComparison.Ordinal)));
        Assert.DoesNotContain(lines, l => l.TrimStart('#', ' ').StartsWith("POSTGRES_PASSWORD=nashira", StringComparison.Ordinal));
    }

    // ── backend image ──────────────────────────────────────────────────────

    private static List<string> DockerInstructions() => SupplyChainPinningTests.DockerInstructions(RepoFile("deploy/Dockerfile"));

    [Fact]
    public void The_backend_image_still_ends_as_the_app_user()
    {
        var instructions = DockerInstructions();
        var lastUser = instructions.Last(i => i.StartsWith("USER ", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("USER app", lastUser);
        var lastFrom = instructions.FindLastIndex(i => i.StartsWith("FROM ", StringComparison.OrdinalIgnoreCase));
        Assert.True(instructions.IndexOf(lastUser) > lastFrom);
        // Nothing after it switches back or runs as another user.
        Assert.DoesNotContain(instructions.Skip(instructions.IndexOf(lastUser) + 1),
            i => i.StartsWith("USER ", StringComparison.OrdinalIgnoreCase) || i.StartsWith("RUN ", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("USER node", RepoFile("deploy/Dockerfile.frontend").Replace("\r\n", "\n").Split('\n')
            .Last(l => l.StartsWith("USER ", StringComparison.Ordinal)));
    }

    // The application (binaries, Skills/, Specs/) is root-owned: even on a writable root filesystem
    // the process could not rewrite its own code or prompts. Only the volume mount points are `app`'s.
    [Fact]
    public void The_app_user_owns_only_its_volume_mount_points()
    {
        var instructions = DockerInstructions();
        var publish = Assert.Single(instructions, i => i.StartsWith("COPY --from=build", StringComparison.Ordinal));
        Assert.DoesNotContain("--chown", publish);

        var chown = Assert.Single(instructions, i => i.StartsWith("RUN ", StringComparison.Ordinal) && i.Contains("chown"));
        var match = Regex.Match(chown, @"chown -R app:app (?<paths>[^&]+)");
        Assert.True(match.Success, chown);
        var paths = match.Groups["paths"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["/app/data/git", "/app/keyring", "/app/pyenv", "/home/app"], paths);

        // Every backend volume target exists in the image and is in that list (Docker seeds a fresh
        // volume's ownership from the mount point).
        foreach (var target in Sequence(Service("backend"), "volumes").Select(v => v.Split(':')[1]))
            Assert.Contains(paths, p => target == p || target.StartsWith(p + "/", StringComparison.Ordinal));
    }

    // With every capability dropped the kernel refuses to exec a file whose effective capability
    // bit names one it cannot grant, so the image ships ping without its cap_net_raw file
    // capability (it then uses an unprivileged ICMP socket) and fails the build if it is still set.
    [Fact]
    public void The_image_strips_pings_file_capability_and_checks_it()
    {
        var run = Assert.Single(DockerInstructions(), i => i.StartsWith("RUN ", StringComparison.Ordinal) && i.Contains("iputils-ping"));
        Assert.Contains("cp /usr/bin/ping /usr/bin/ping.nocap", run);
        Assert.Contains("mv -f /usr/bin/ping.nocap /usr/bin/ping", run);
        Assert.Contains("'security.capability' in os.listxattr('/usr/bin/ping')", run);
        Assert.DoesNotContain("setcap cap_net_raw", run);
    }
}
