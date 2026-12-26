using System.Collections;
using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using nashira_backend.BackgroundServices;
using nashira_backend.Services.Ssh;
using nashira_backend.Services.Worker;
using nashira_backend.Services.Worker.Handlers;
using nashira_backend.Services.Worker.Python;
using static nashira_backend.Tests.NocaPhase0;

namespace nashira_backend.Tests.Security;

// Every child process the backend starts gets an environment built by ChildProcessEnvironment from its site's policy.
// These tests pin each site's complete environment against a synthetic host environment (exact equality), prove the
// backend's own secrets never reach a child, and cover the operator-listed proxy and CA pass-through.
public class ChildProcessEnvironmentPolicyTests
{
    // Synthetic and low-entropy, so secret scanners do not mistake it for a real key; unique in any environment.
    internal const string SecretValue = "envsentinelenvsentinel";

    internal static readonly string[] SecretNames =
    [
        "Jwt__Key", "ConnectionStrings__DefaultConnection", "SMTP__Password", "NASHIRA_TEST_SECRET",
        "ASPNETCORE_TEST_SECRET", "SSH_AUTH_SOCK", "AWS_SECRET_ACCESS_KEY", "AZURE_CLIENT_SECRET",
        "GOOGLE_APPLICATION_CREDENTIALS", "PIP_INDEX_URL", "PIP_EXTRA_INDEX_URL", "UV_INDEX_URL", "UV_INDEX",
        "OPENAI_API_KEY", "DataProtection__KeyRingPath",
    ];

    internal static readonly string[] ProxyAndCaNames =
    [
        "HTTP_PROXY", "HTTPS_PROXY", "NO_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "no_proxy", "all_proxy",
        "SSL_CERT_FILE", "SSL_CERT_DIR", "REQUESTS_CA_BUNDLE", "CURL_CA_BUNDLE", "PIP_CERT",
    ];

    // A host environment carrying every allowlisted name, every proxy/CA name and every secret.
    private static Hashtable SyntheticHost()
    {
        var host = new Hashtable
        {
            ["PATH"] = "/host/bin:/usr/bin",
            ["LANG"] = "en_US.UTF-8",
            ["LC_ALL"] = "en_US.UTF-8",
            ["LC_CTYPE"] = "en_US.UTF-8",
            ["TZ"] = "UTC",
            ["TMPDIR"] = "/host/tmp",
            ["TEMP"] = "/host/temp",
            ["TMP"] = "/host/tmp2",
            ["SystemRoot"] = "C:\\Windows",
            ["COMSPEC"] = "C:\\Windows\\cmd.exe",
            ["HOME"] = "/home/backend",
            ["PYTHONPATH"] = "/inherited/one:/inherited/two",
            ["UV_CACHE_DIR"] = "/host/uv-cache",
            ["UV_PYTHON_INSTALL_DIR"] = "/host/uv-python",
            ["VIRTUAL_ENV"] = "/host/venv",
            ["ANSIBLE_CONFIG"] = "/host/ansible.cfg",
        };
        foreach (var name in SecretNames) host[name] = SecretValue;
        foreach (var name in ProxyAndCaNames) host[name] = "http://proxy.invalid:3128/" + name;
        return host;
    }

    private static void AssertNoSecret(IEnumerable<KeyValuePair<string, string?>> env, string site)
    {
        foreach (var (name, value) in env)
        {
            Assert.False(SecretNames.Contains(name), $"{site}: secret variable {name} reached the child");
            Assert.False((value ?? string.Empty).Contains(SecretValue, StringComparison.Ordinal),
                $"{site}: variable {name} carries a secret value");
        }
    }

    private static void AssertNoProxy(IReadOnlyDictionary<string, string> env, string site)
    {
        foreach (var name in ProxyAndCaNames) Assert.False(env.ContainsKey(name), $"{site}: {name} reached the child");
    }

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value))
            .Build();

    // ─── each site's complete environment ───

    [Fact]
    public void Ssh_runner_environment_is_exactly_its_allowlist()
    {
        var env = SshCommandRunner.ChildEnvironment(SyntheticHost(), "/opt/runner/nashira_ssh_runner.py");

        Assert.Equal(new Dictionary<string, string>
        {
            ["PATH"] = "/host/bin:/usr/bin",
            ["LANG"] = "en_US.UTF-8",
            ["LC_ALL"] = "en_US.UTF-8",
            ["LC_CTYPE"] = "en_US.UTF-8",
            ["TZ"] = "UTC",
            ["PYTHONPATH"] = "/opt/runner",
        }, env);
    }

    [Fact]
    public void Ssh_runner_pythonpath_is_the_runner_directory_and_never_an_inherited_value()
    {
        var host = SyntheticHost();
        var env = SshCommandRunner.ChildEnvironment(host, "/opt/runner/nashira_ssh_runner.py");
        Assert.Equal("/opt/runner", env["PYTHONPATH"]);
        Assert.DoesNotContain("/inherited", env["PYTHONPATH"]);

        // Even when the inherited value already contains the runner directory, nothing else comes along.
        host["PYTHONPATH"] = "/opt/runner:/inherited/one";
        Assert.Equal("/opt/runner",
            SshCommandRunner.ChildEnvironment(host, "/opt/runner/nashira_ssh_runner.py")["PYTHONPATH"]);

        var psi = SshCommandRunner.BuildStartInfo("python3", "/opt/runner/nashira_ssh_runner.py", host);
        Assert.Equal("/opt/runner", psi.Environment["PYTHONPATH"]);
        Assert.Equal(new[] { "/opt/runner/nashira_ssh_runner.py" }, psi.ArgumentList);
        Assert.True(psi.RedirectStandardInput);
        Assert.False(psi.UseShellExecute);
    }

    [Fact]
    public void Ssh_runner_without_a_host_path_gets_a_default_path()
    {
        var env = SshCommandRunner.ChildEnvironment(new Hashtable(), "/opt/runner/nashira_ssh_runner.py");
        Assert.Equal(new[] { "PATH", "PYTHONPATH" }, env.Keys.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("/usr/local/bin:/usr/bin:/bin", env["PATH"]);
    }

    [Fact]
    public void Package_provisioner_environment_is_exactly_its_allowlist()
    {
        var host = SyntheticHost();
        var basePart = new Dictionary<string, string>
        {
            ["PATH"] = "/host/bin:/usr/bin",
            ["LANG"] = "en_US.UTF-8",
            ["LC_ALL"] = "en_US.UTF-8",
            ["LC_CTYPE"] = "en_US.UTF-8",
            ["TZ"] = "UTC",
            ["TMPDIR"] = "/host/tmp",
            ["PIP_NO_INPUT"] = "1",
            // pip skips every configuration file, the global and site pip.conf included.
            ["PIP_CONFIG_FILE"] = OperatingSystem.IsWindows() ? "nul" : "/dev/null",
        };

        // pip install: no PYTHONPATH at all (the image's one does not leak in).
        Assert.Equal(basePart, PythonPackageProvisionerHostedService.ChildEnvironment(host, pythonPath: null, passThrough: null));

        // The import probes: PYTHONPATH is the target dir only.
        var probe = PythonPackageProvisionerHostedService.ChildEnvironment(host, "/pkgs/site", passThrough: null);
        Assert.Equal(new Dictionary<string, string>(basePart) { ["PYTHONPATH"] = "/pkgs/site" }, probe);
    }

    [Fact]
    public void Environment_builder_environment_is_exactly_its_allowlist()
    {
        var host = SyntheticHost();
        Assert.Equal(new Dictionary<string, string>
        {
            ["PATH"] = "/host/bin:/usr/bin",
            ["LANG"] = "en_US.UTF-8",
            ["LC_ALL"] = "en_US.UTF-8",
            ["LC_CTYPE"] = "en_US.UTF-8",
            ["TZ"] = "UTC",
            ["TMPDIR"] = "/host/tmp",
            ["NO_COLOR"] = "1",
            ["UV_NO_CONFIG"] = "1",
            ["UV_PYTHON_DOWNLOADS"] = "never",
            ["UV_CACHE_DIR"] = "/host/uv-cache",
            ["UV_PYTHON_INSTALL_DIR"] = "/host/uv-python",
        }, PythonEnvironmentBuilderHostedService.ChildEnvironment(host, "/pkgs", passThrough: null));

        // A host that does not set the uv directories gets them under the packages root, as before.
        host.Remove("UV_CACHE_DIR");
        host.Remove("UV_PYTHON_INSTALL_DIR");
        var env = PythonEnvironmentBuilderHostedService.ChildEnvironment(host, "/pkgs", passThrough: null);
        Assert.Equal(Path.Combine("/pkgs", PythonPackagesLayout.UvCacheDirName), env["UV_CACHE_DIR"]);
        Assert.Equal(Path.Combine("/pkgs", PythonPackagesLayout.UvPythonDirName), env["UV_PYTHON_INSTALL_DIR"]);
        Assert.False(env.ContainsKey("PYTHONPATH"));
    }

    [Fact]
    public void Python_sandbox_environment_is_unchanged_and_exactly_its_allowlist()
    {
        var host = SyntheticHost();
        var expected = new Dictionary<string, string>
        {
            ["PATH"] = "/host/bin:/usr/bin",
            ["SystemRoot"] = "C:\\Windows",
            ["COMSPEC"] = "C:\\Windows\\cmd.exe",
            ["TEMP"] = "/host/temp",
            ["TMP"] = "/host/tmp2",
            ["TMPDIR"] = "/host/tmp",
            ["LANG"] = "en_US.UTF-8",
            ["LC_ALL"] = "en_US.UTF-8",
            ["LC_CTYPE"] = "en_US.UTF-8",
        };
        Assert.Equal(expected, PythonSandbox.ChildEnvironment(host));

        var psi = PythonSandbox.BuildStartInfo(["/opt/wrap", "--profile"], "/usr/bin/python3", "/work", host);
        Assert.Equal("/opt/wrap", psi.FileName);
        Assert.Equal(new[] { "--profile", "/usr/bin/python3", "-I", "-B", "-u", "-" }, psi.ArgumentList);
        Assert.Equal("/work", psi.WorkingDirectory);
        Assert.True(psi.RedirectStandardInput);
        Assert.Equal(expected.OrderBy(kv => kv.Key, StringComparer.Ordinal),
            psi.Environment.Select(kv => new KeyValuePair<string, string>(kv.Key, kv.Value!))
                .OrderBy(kv => kv.Key, StringComparer.Ordinal));

        // Nothing set on the host: nothing given, not a default.
        Assert.Empty(PythonSandbox.ChildEnvironment(new Hashtable()));
    }

    [Fact]
    public async Task Ansible_environment_is_unchanged_and_exactly_its_allowlist()
    {
        var root = Path.Combine(Path.GetTempPath(), $"child-env-ansible-{Guid.NewGuid():N}");
        try
        {
            var layout = await AnsiblePlaybookSnippetHandler.PrepareRunDirectoryAsync(root, "", default);
            var env = AnsiblePlaybookSnippetHandler.ChildEnvironment(SyntheticHost(), layout, null, null);

            Assert.Equal(new Dictionary<string, string>
            {
                ["PATH"] = "/host/bin:/usr/bin",
                ["LANG"] = "en_US.UTF-8",
                ["LC_ALL"] = "en_US.UTF-8",
                ["LC_CTYPE"] = "en_US.UTF-8",
                ["TZ"] = "UTC",
                ["HOME"] = layout.Home,
                ["TMPDIR"] = layout.Temp,
                ["ANSIBLE_CONFIG"] = layout.ConfigFile,
                ["ANSIBLE_LOCAL_TEMP"] = Path.Combine(layout.Temp, "ansible-local"),
                ["ANSIBLE_REMOTE_TEMP"] = "~/.ansible/tmp",
                ["ANSIBLE_HOST_KEY_CHECKING"] = "True",
                ["ANSIBLE_PARAMIKO_HOST_KEY_AUTO_ADD"] = "False",
                ["ANSIBLE_PARAMIKO_RECORD_HOST_KEYS"] = "False",
                ["ANSIBLE_SSH_ARGS"] = AnsiblePlaybookSnippetHandler.SshArgs,
                ["ANSIBLE_SSH_COMMON_ARGS"] =
                    $"-o StrictHostKeyChecking=yes -o {AnsiblePlaybookSnippetHandler.KnownHostsOption(layout.KnownHostsFile)} -o GlobalKnownHostsFile=/dev/null",
                ["ANSIBLE_STDOUT_CALLBACK"] = "default",
            }, env);

            var psi = AnsiblePlaybookSnippetHandler.StartInfo("ansible-playbook", ["-i", "inv"], root, env);
            Assert.Equal(env.Count, psi.Environment.Count);
            foreach (var (k, v) in env) Assert.Equal(v, psi.Environment[k]);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Host_key_scanner_environment_is_unchanged_and_exactly_its_allowlist()
    {
        Assert.Equal(new Dictionary<string, string>
        {
            ["PATH"] = "/host/bin:/usr/bin",
            ["LANG"] = "C.UTF-8",
        }, ParamikoHostKeyScanner.ChildEnvironment(SyntheticHost()));
        Assert.Equal(new Dictionary<string, string>
        {
            ["PATH"] = "/usr/local/bin:/usr/bin:/bin",
            ["LANG"] = "C.UTF-8",
        }, ParamikoHostKeyScanner.ChildEnvironment(new Hashtable()));

        var psi = ParamikoHostKeyScanner.BuildStartInfo("python3", "192.0.2.10", 22, SyntheticHost());
        Assert.Equal(new[] { "-I", "-c" }, psi.ArgumentList.Take(2));
        Assert.Equal(new[] { "192.0.2.10", "22" }, psi.ArgumentList.Skip(3));
        Assert.Equal(2, psi.Environment.Count);
    }

    // As before the helper: only an unset PATH took the default; a PATH set to the empty string stayed empty.
    [Fact]
    public void Host_key_scanner_keeps_an_explicitly_empty_path()
    {
        Assert.Equal(new Dictionary<string, string>
        {
            ["PATH"] = string.Empty,
            ["LANG"] = "C.UTF-8",
        }, ParamikoHostKeyScanner.ChildEnvironment(new Hashtable { ["PATH"] = string.Empty }));

        // Every other site still treats an empty value as unset.
        var empty = new Hashtable { ["PATH"] = string.Empty, ["LANG"] = string.Empty };
        Assert.Equal("/usr/local/bin:/usr/bin:/bin",
            SshCommandRunner.ChildEnvironment(empty, "/opt/r/runner.py")["PATH"]);
        Assert.False(PythonSandbox.ChildEnvironment(empty).ContainsKey("PATH"));
    }

    [Fact]
    public void No_site_passes_a_secret_from_a_synthetic_host()
    {
        var host = SyntheticHost();
        var everything = ProxyAndCaNames.Concat(SecretNames).ToList();
        foreach (var site in Enum.GetValues<ChildProcessSite>())
        {
            var env = ChildProcessEnvironment.Build(site, host, passThrough: everything);
            AssertNoSecret(env.Select(kv => new KeyValuePair<string, string?>(kv.Key, kv.Value)), site.ToString());
        }
    }

    // ─── proxy and CA pass-through ───

    [Fact]
    public void Proxy_and_ca_variables_are_absent_by_default_even_when_the_host_sets_them()
    {
        var host = SyntheticHost();
        var none = ChildProcessEnvironment.ConfiguredPassThrough(Config());
        Assert.Empty(none);

        AssertNoProxy(PythonPackageProvisionerHostedService.ChildEnvironment(host, null, none), "pip");
        AssertNoProxy(PythonEnvironmentBuilderHostedService.ChildEnvironment(host, "/pkgs", none), "uv");
        AssertNoProxy(SshCommandRunner.ChildEnvironment(host, "/opt/r/runner.py"), "ssh");
        AssertNoProxy(PythonSandbox.ChildEnvironment(host), "sandbox");
        AssertNoProxy(ParamikoHostKeyScanner.ChildEnvironment(host), "scanner");
    }

    [Fact]
    public void Listed_proxy_and_ca_variables_reach_pip_and_uv_and_other_names_in_the_list_are_ignored()
    {
        var host = SyntheticHost();
        var config = Config((ChildProcessEnvironment.PassThroughConfigKey,
            "HTTPS_PROXY, https_proxy;NO_PROXY SSL_CERT_FILE,PIP_CERT,Jwt__Key,PIP_INDEX_URL,UV_INDEX_URL,PYTHONPATH,HOME"));
        var listed = ChildProcessEnvironment.ConfiguredPassThrough(config);
        Assert.Equal(new[] { "HTTPS_PROXY", "https_proxy", "NO_PROXY", "SSL_CERT_FILE", "PIP_CERT" }, listed);

        var pip = PythonPackageProvisionerHostedService.ChildEnvironment(host, null, listed);
        var uv = PythonEnvironmentBuilderHostedService.ChildEnvironment(host, "/pkgs", listed);
        foreach (var env in new[] { pip, uv })
        {
            // On Windows HTTPS_PROXY and https_proxy are one variable: the first listed spelling's value wins.
            foreach (var name in listed)
                Assert.Equal((string)host[listed.First(n => ChildProcessEnvironment.NameComparer.Equals(n, name))]!, env[name]);
            // Not listed: still absent.
            Assert.False(env.ContainsKey("HTTP_PROXY"));
            Assert.False(env.ContainsKey("SSL_CERT_DIR"));
            // Listed but not a proxy/CA name: ignored.
            foreach (var name in new[] { "Jwt__Key", "PIP_INDEX_URL", "UV_INDEX_URL", "HOME" })
                Assert.False(env.ContainsKey(name), name);
            Assert.False(env.ContainsKey("PYTHONPATH"));
        }

        // The start info carries them too (CreateStartInfo accepts them only because they were listed).
        var psi = PythonPackageProvisionerHostedService.BuildStartInfo("pip3", ["install"], host, null, listed);
        Assert.Equal((string)host["HTTPS_PROXY"]!, psi.Environment["HTTPS_PROXY"]);
    }

    [Fact]
    public void Pass_through_list_may_also_be_a_configuration_array()
    {
        var config = Config(
            ($"{ChildProcessEnvironment.PassThroughConfigKey}:0", "HTTP_PROXY"),
            ($"{ChildProcessEnvironment.PassThroughConfigKey}:1", "REQUESTS_CA_BUNDLE"),
            ($"{ChildProcessEnvironment.PassThroughConfigKey}:2", "ConnectionStrings__DefaultConnection"));
        Assert.Equal(new[] { "HTTP_PROXY", "REQUESTS_CA_BUNDLE" }, ChildProcessEnvironment.ConfiguredPassThrough(config));
    }

    [Fact]
    public async Task Listed_proxy_and_ca_variables_never_reach_ssh_sandbox_ansible_or_the_scanner()
    {
        var host = SyntheticHost();
        var all = ProxyAndCaNames.ToList();
        foreach (var site in new[]
                 {
                     ChildProcessSite.SshRunner, ChildProcessSite.PythonSandbox, ChildProcessSite.AnsiblePlaybook,
                     ChildProcessSite.HostKeyScanner,
                 })
        {
            AssertNoProxy(ChildProcessEnvironment.Build(site, host, passThrough: all), site.ToString());
            Assert.False(ChildProcessEnvironment.PolicyFor(site).AllowsNetworkPassThrough);
            // A start info asked to carry one is refused rather than started.
            Assert.Throws<InvalidOperationException>(() => ChildProcessEnvironment.CreateStartInfo(
                site, "x", [], new Dictionary<string, string> { ["HTTPS_PROXY"] = "http://p" }, passThrough: all));
        }

        var root = Path.Combine(Path.GetTempPath(), $"child-env-ansible-{Guid.NewGuid():N}");
        try
        {
            var layout = await AnsiblePlaybookSnippetHandler.PrepareRunDirectoryAsync(root, "", default);
            AssertNoProxy(AnsiblePlaybookSnippetHandler.ChildEnvironment(host, layout, "/venv/bin", "/venv"), "ansible");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    // ─── fail closed ───

    [Fact]
    public void An_unknown_site_has_no_policy()
    {
        Assert.Throws<InvalidOperationException>(() => ChildProcessEnvironment.PolicyFor((ChildProcessSite)999));
        Assert.Throws<InvalidOperationException>(() =>
            ChildProcessEnvironment.Build((ChildProcessSite)999, new Hashtable()));
        Assert.Throws<InvalidOperationException>(() =>
            ChildProcessEnvironment.CreateStartInfo((ChildProcessSite)999, "x", [], new Dictionary<string, string>()));
    }

    [Fact]
    public void A_site_value_or_start_info_variable_the_policy_does_not_declare_is_refused()
    {
        Assert.Throws<InvalidOperationException>(() => ChildProcessEnvironment.Build(
            ChildProcessSite.SshRunner, new Hashtable(), new Dictionary<string, string> { ["HOME"] = "/h" }));
        Assert.Throws<InvalidOperationException>(() => ChildProcessEnvironment.Build(
            ChildProcessSite.PythonSandbox, new Hashtable(), new Dictionary<string, string> { ["PYTHONPATH"] = "/x" }));
        Assert.Throws<InvalidOperationException>(() => ChildProcessEnvironment.CreateStartInfo(
            ChildProcessSite.AnsiblePlaybook, "ansible-playbook", [],
            new Dictionary<string, string> { ["ConnectionStrings__DefaultConnection"] = SecretValue }));
        Assert.Throws<InvalidOperationException>(() => ChildProcessEnvironment.CreateStartInfo(
            ChildProcessSite.EnvironmentBuilder, "uv", [],
            new Dictionary<string, string> { ["HTTPS_PROXY"] = "http://p" }, passThrough: null));
    }
}

// Tests that set synthetic secrets in this process's own environment. They run in the collection with parallelization
// disabled, and restore every variable to the value it had before.
[Collection(ProcessEnvironmentCollection.Name)]
public class ChildProcessEnvironmentProcessTests
{
    private static readonly string[] ParentSecrets =
    [
        "Jwt__Key", "ConnectionStrings__DefaultConnection", "SMTP__Password", "NASHIRA_TEST_SECRET",
        "ASPNETCORE_TEST_SECRET", "PIP_INDEX_URL", "UV_INDEX_URL", "HTTPS_PROXY", "https_proxy", "SSL_CERT_FILE",
    ];

    private static async Task WithParentSecretsAsync(Func<Task> body)
    {
        var names = ParentSecrets.Append("PYTHONPATH").ToArray();
        var saved = names.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var n in ParentSecrets) Environment.SetEnvironmentVariable(n, ChildProcessEnvironmentPolicyTests.SecretValue);
            Environment.SetEnvironmentVariable("PYTHONPATH", "/inherited/pythonpath");
            // Positive control: the backend's environment does carry them.
            Assert.Equal(ChildProcessEnvironmentPolicyTests.SecretValue, Environment.GetEnvironmentVariable("Jwt__Key"));
            await body();
        }
        finally
        {
            foreach (var (n, value) in saved) Environment.SetEnvironmentVariable(n, value);
        }
        foreach (var (n, value) in saved) Assert.Equal(value, Environment.GetEnvironmentVariable(n));
    }

    private static void AssertClean(ChildProcessStart psi, string site)
    {
        foreach (var n in ParentSecrets) Assert.False(psi.Environment.ContainsKey(n), $"{site}: {n} reached the child");
        foreach (var (name, value) in psi.Environment)
            Assert.False((value ?? string.Empty).Contains(ChildProcessEnvironmentPolicyTests.SecretValue, StringComparison.Ordinal),
                $"{site}: {name} carries a secret");
        Assert.False(psi.Environment.TryGetValue("PYTHONPATH", out var pp) && pp == "/inherited/pythonpath",
            $"{site}: the inherited PYTHONPATH reached the child");
        Assert.False(psi.UseShellExecute);
    }

    [Fact]
    public Task Every_site_start_info_built_from_the_real_process_environment_carries_no_parent_secret() =>
        WithParentSecretsAsync(async () =>
        {
            var host = ChildProcessEnvironment.Host();
            // Even with the proxy names listed, they go only to pip/uv, never the secrets.
            var listed = ChildProcessEnvironment.FilterPassThrough(["HTTPS_PROXY"]);

            AssertClean(SshCommandRunner.BuildStartInfo("python3", "/opt/r/nashira_ssh_runner.py", host), "ssh");
            AssertClean(PythonPackageProvisionerHostedService.BuildStartInfo("pip3", ["install"], host, null, null), "pip");
            AssertClean(PythonPackageProvisionerHostedService.BuildStartInfo("python3", ["-c", "x"], host, "/site", null), "pip-probe");
            AssertClean(PythonEnvironmentBuilderHostedService.BuildStartInfo("uv", ["venv"], host, "/pkgs", null), "uv");
            AssertClean(PythonSandbox.BuildStartInfo([], "python3", Path.GetTempPath(), host), "sandbox");
            AssertClean(ParamikoHostKeyScanner.BuildStartInfo("python3", "192.0.2.10", 22, host), "scanner");

            var root = Path.Combine(Path.GetTempPath(), $"child-env-ansible-{Guid.NewGuid():N}");
            try
            {
                var layout = await AnsiblePlaybookSnippetHandler.PrepareRunDirectoryAsync(root, "", default);
                AssertClean(AnsiblePlaybookSnippetHandler.StartInfo("ansible-playbook", [], root,
                    AnsiblePlaybookSnippetHandler.ChildEnvironment(host, layout, null, null)), "ansible");
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }

            // pip with HTTPS_PROXY listed: that one name comes through with its value; nothing else does.
            var pip = PythonPackageProvisionerHostedService.BuildStartInfo("pip3", ["install"], host, null, listed);
            Assert.Equal(ChildProcessEnvironmentPolicyTests.SecretValue, pip.Environment["HTTPS_PROXY"]);
            foreach (var n in ParentSecrets.Where(n => !ChildProcessEnvironment.NameComparer.Equals(n, "HTTPS_PROXY")))
                Assert.False(pip.Environment.ContainsKey(n), n);
        });

    // The real SSH runner, with a stand-in runner script that records its own environment: the dump carries none of
    // the parent's secrets and PYTHONPATH is the runner's directory.
    [NocaLinuxFact]
    public Task Ssh_runner_child_process_environment_dump_carries_no_parent_secret() =>
        WithParentSecretsAsync(async () =>
        {
            using var stubs = new StubDir();
            var dump = stubs.PathOf("env.txt");
            var runner = stubs.Script("runner.sh", $"""
                cat > /dev/null
                /usr/bin/env > "{dump}"
                exit 1
                """);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Python:Executable"] = "/bin/sh",
                ["Python:SshRunnerPath"] = runner,
            }).Build();
            var logs = new CapturingLoggerProvider();

            var outcome = await new SshCommandRunner(config, logs.For<SshCommandRunner>()).RunAsync(
                new SshRunRequest { Host = "192.0.2.10", Username = "u", Commands = ["show version"], TimeoutSeconds = 5 },
                default);

            Assert.False(outcome.Ok);
            var lines = await File.ReadAllLinesAsync(dump);
            Assert.Contains($"PYTHONPATH={stubs.Root}", lines);
            Assert.Contains(lines, l => l.StartsWith("PATH=", StringComparison.Ordinal));
            foreach (var n in ParentSecrets) Assert.DoesNotContain(lines, l => l.StartsWith(n + "=", StringComparison.Ordinal));
            Assert.DoesNotContain(lines, l => l.Contains(ChildProcessEnvironmentPolicyTests.SecretValue, StringComparison.Ordinal));
            // Only names the policy declares (the shell itself may add PWD, SHLVL and _).
            var declared = ChildProcessEnvironment.PolicyFor(ChildProcessSite.SshRunner).Declared();
            foreach (var name in lines.Select(l => l.Split('=', 2)[0]).Where(n => n is not ("PWD" or "SHLVL" or "_" or "OLDPWD")))
                Assert.Contains(name, declared);
        });

    // pip, uv and their probes the same way: the start info each builds, started for real against /usr/bin/env.
    [NocaLinuxFact]
    public Task Pip_and_uv_child_process_environment_dumps_carry_no_parent_secret() =>
        WithParentSecretsAsync(async () =>
        {
            var host = ChildProcessEnvironment.Host();
            foreach (var (site, psi) in new[]
                     {
                         ("pip", PythonPackageProvisionerHostedService.BuildStartInfo("/usr/bin/env", [], host, null, null)),
                         ("probe", PythonPackageProvisionerHostedService.BuildStartInfo("/usr/bin/env", [], host, "/site", null)),
                         ("uv", PythonEnvironmentBuilderHostedService.BuildStartInfo("/usr/bin/env", [], host, "/pkgs", null)),
                     })
            {
                using var proc = psi.Start();
                var output = await proc.StandardOutput.ReadToEndAsync();
                await proc.WaitForExitAsync();
                Assert.Equal(0, proc.ExitCode);
                Assert.DoesNotContain(ChildProcessEnvironmentPolicyTests.SecretValue, output);
                Assert.DoesNotContain("/inherited/pythonpath", output);
                foreach (var n in ParentSecrets) Assert.DoesNotContain("\n" + n + "=", "\n" + output);
                Assert.Contains("PATH=", output);
                if (site == "probe") Assert.Contains("PYTHONPATH=/site", output);
            }
        });
}
