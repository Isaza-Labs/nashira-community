using System.Diagnostics;
using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Services.Net;

namespace nashira_backend.Tests.Security.Integrations;

// SR-03 (Hybrid P0): Security:AllowInternalUrls switches every SSRF check off. In Production the
// backend refuses to start with it set, with an error that names the setting.
//
// Fix round 1 (Gemini SF-2, brief item 5): the key test exercises UrlGuard and the pinned transport
// themselves, and the boot test starts the real backend (the built nashira_backend.dll, through its
// own Program entry point) as a child process and checks its exit and output. Nothing is matched
// against source text. Ai:SelfBaseUrl validation (brief item 9) is checked the same way.
public class SR03_AllowInternalUrlsProductionTests
{
    private static IConfiguration Config(string? value, string? selfBaseUrl = null) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            [EgressStartupCheck.AllowInternalUrlsKey] = value,
            [EgressStartupCheck.SelfBaseUrlKey] = selfBaseUrl,
        })
        .Build();

    [Theory]
    [InlineData("Production", "true")]
    [InlineData("production", "True")]
    [InlineData("PRODUCTION", "true")]
    public void SR03_production_with_allow_internal_urls_refuses_to_boot(string environment, string value)
    {
        var error = Assert.Throws<InvalidOperationException>(
            () => EgressStartupCheck.ValidateForBoot(Config(value), environment));

        Assert.Contains("Security:AllowInternalUrls", error.Message);
        Assert.Contains("Refusing to start", error.Message);
    }

    [Theory]
    [InlineData("Production", null)]
    [InlineData("Production", "false")]
    [InlineData("Development", "true")]
    [InlineData("Staging", "true")] // unchanged from P0; listed as a decision for Hector
    public void SR03_other_combinations_boot(string environment, string? value)
        => EgressStartupCheck.ValidateForBoot(Config(value), environment);

    // The same key switches UrlGuard and the pinned transports, observed by what each one does.
    [Fact]
    public async Task SR03_urlguard_and_the_pinned_transport_read_the_same_key()
    {
        var on = new UrlGuard(Config("true"), NullLogger<UrlGuard>.Instance);
        var off = new UrlGuard(Config("false"), NullLogger<UrlGuard>.Instance);
        on.EnsureSafe("http://127.0.0.1:9/");
        Assert.Throws<InvalidOperationException>(() => off.EnsureSafe("http://127.0.0.1:9/"));

        await using var server = new LoopbackHttpServer();
        foreach (var (value, reaches) in new[] { ("true", true), ("false", false) })
        {
            var connector = new ForwardingConnector(server.Port, IPAddress.Loopback);
            using var provider = EgressTestKit.Provider(
                new ScriptedResolver([IPAddress.Loopback]), connector,
                config: new Dictionary<string, string?> { [EgressStartupCheck.AllowInternalUrlsKey] = value });
            using var http = provider.GetRequiredService<IHttpClientFactory>().CreateClient("rest_call");
            var attempt = await Record.ExceptionAsync(() => http.GetAsync($"http://127.0.0.1:{server.Port}/"));
            if (reaches) Assert.Null(attempt);
            else Assert.Equal("loopback", EgressTestKit.FindRefusal(attempt)?.Reason);
        }
    }

    // ── Ai:SelfBaseUrl (fix round 1, item 9) ──────────────────────────────

    [Theory]
    [InlineData(null, "http", "localhost", 8080)]                       // the documented default
    [InlineData("http://backend:8080/api", "http", "backend", 8080)]
    [InlineData("https://nashira.example.test", "https", "nashira.example.test", 443)]
    public void A_valid_self_base_url_gives_its_endpoint(string? value, string scheme, string host, int port)
        => Assert.Equal((scheme, host, port), EgressStartupCheck.SelfEndpoint(Config(null, value)));

    [Theory]
    [InlineData("ftp://backend:8080")]
    [InlineData("file:///etc/passwd")]
    [InlineData("backend:8080")]
    [InlineData("not a url")]
    [InlineData("http://user:secret@backend:8080")]
    [InlineData("http://backend:8080/?x=1")]
    [InlineData("http://backend:8080/#frag")]
    [InlineData("/api")]   // fix round 2 (Gemini NEW-4): used to fall back silently to the default
    [InlineData("/")]
    [InlineData("/api/")]
    public void A_bad_self_base_url_refuses_to_boot_in_every_environment(string value)
    {
        foreach (var environment in new[] { "Development", "Staging", "Production" })
        {
            var error = Assert.Throws<InvalidOperationException>(
                () => EgressStartupCheck.ValidateForBoot(Config(null, value), environment));
            Assert.Contains("Ai:SelfBaseUrl", error.Message);
            Assert.DoesNotContain("secret", error.Message);
        }
    }

    // The self transport is bound to the configured scheme: an https self endpoint is never dialled
    // for an http request (and the reverse), even on the right host and port.
    [Fact]
    public async Task The_self_transport_refuses_a_request_with_another_scheme()
    {
        await using var server = new LoopbackHttpServer();
        var connector = new ForwardingConnector(server.Port, IPAddress.Loopback);
        using var provider = EgressTestKit.Provider(
            new ScriptedResolver([IPAddress.Loopback]), connector,
            config: new Dictionary<string, string?> { [EgressStartupCheck.SelfBaseUrlKey] = $"https://localhost:{server.Port}" });
        using var http = provider.GetRequiredService<IHttpClientFactory>().CreateClient(EgressClients.RestSelf);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync($"http://localhost:{server.Port}/api/x"));

        Assert.Equal("not_self_endpoint", EgressTestKit.FindRefusal(error)?.Reason);
        Assert.Empty(connector.Requested);
    }

    // ── the real backend, booted as a child process ──────────────────────

    private const string RefusalText = "Security:AllowInternalUrls is true in the Production environment";
    private static readonly string JwtKey = Convert.ToBase64String(Guid.NewGuid().ToByteArray()) + Convert.ToBase64String(Guid.NewGuid().ToByteArray());

    [Fact]
    public async Task SR03_the_backend_process_refuses_to_start_in_production_with_allow_internal_urls()
    {
        var run = await BootAsync("Production", ["--Security:AllowInternalUrls=true"]);

        Assert.True(run.Exited, $"the backend did not stop; output:\n{run.Output}");
        Assert.Equal(1, run.ExitCode);
        Assert.Contains(RefusalText, run.Output);
    }

    [Fact]
    public async Task SR03_the_backend_process_gets_past_the_check_without_the_setting()
    {
        var run = await BootAsync("Production", ["--Security:AllowInternalUrls=false"], until: "db.migrate");

        // It goes on to build the app and look for its database (which this test does not provide):
        // "db.migrate" is logged only after the boot checks have passed.
        Assert.Contains("db.migrate", run.Output);
        Assert.DoesNotContain(RefusalText, run.Output);
        Assert.DoesNotContain("Ai:SelfBaseUrl must be", run.Output);
    }

    [Fact]
    public async Task SR03_the_backend_process_refuses_a_bad_self_base_url()
    {
        var run = await BootAsync("Development", ["--Ai:SelfBaseUrl=ftp://backend:8080"]);

        Assert.True(run.Exited, $"the backend did not stop; output:\n{run.Output}");
        Assert.Equal(1, run.ExitCode);
        Assert.Contains("Ai:SelfBaseUrl must be an absolute http or https URL", run.Output);
    }

    private sealed record BootRun(bool Exited, int ExitCode, string Output);

    // Starts `dotnet nashira_backend.dll` from the backend's own build output with a valid JWT key,
    // waits up to 45 s for it to exit (a refusal exits within seconds) or, with `until`, for that
    // text to appear in its output, then kills it if it is still running. Fails, never skips, when
    // the build output cannot be found.
    private static async Task<BootRun> BootAsync(
        string environment, string[] args, string? until = null, IReadOnlyDictionary<string, string>? inherited = null)
    {
        var dll = FindBackendDll();
        // Fix round 2 (Gemini NEW-3): the key ring goes to a per-run temp directory, not ./keyring under
        // the build output, and is removed afterwards.
        var keyRing = Path.Combine(Path.GetTempPath(), $"sr03-keyring-{Guid.NewGuid():N}");
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = Path.GetDirectoryName(dll)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(dll);
        start.ArgumentList.Add($"--environment={environment}");
        start.ArgumentList.Add($"--Jwt:Key={JwtKey}");
        start.ArgumentList.Add("--ConnectionStrings:DefaultConnection=Host=127.0.0.1;Port=9;Database=none;Timeout=1");
        start.ArgumentList.Add($"--DataProtection:KeyRingPath={keyRing}");
        foreach (var a in args) start.ArgumentList.Add(a);
        // A test can add variables to what the child inherits, as if they were in the runner's
        // environment, without touching this process's environment.
        foreach (var (key, value) in inherited ?? new Dictionary<string, string>()) start.Environment[key] = value;

        // Fix round 2 (Gemini NEW-3): nothing from the runner's own environment that the backend reads
        // as configuration reaches the child; only what this test sets.
        foreach (var key in start.Environment.Keys.ToList())
        {
            if (ScrubbedPrefixes.Any(p => key.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                start.Environment.Remove(key);
        }
        start.Environment["ASPNETCORE_ENVIRONMENT"] = environment;
        start.Environment["DOTNET_ENVIRONMENT"] = environment;
        start.Environment["LOG_FORMAT"] = "pretty";

        try
        {
            using var process = Process.Start(start)!;
            var output = new StringBuilder();
            var stdout = PumpAsync(process.StandardOutput, output);
            var stderr = PumpAsync(process.StandardError, output);

            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var exited = true;
            try
            {
                var exit = process.WaitForExitAsync(wait.Token);
                if (until is not null)
                {
                    while (!exit.IsCompleted)
                    {
                        lock (output) if (output.ToString().Contains(until, StringComparison.Ordinal)) break;
                        await Task.WhenAny(exit, Task.Delay(200));
                    }
                    if (!exit.IsCompleted) throw new OperationCanceledException(); // seen it: stop the process
                }
                await exit;
            }
            catch (OperationCanceledException)
            {
                exited = false;
                // It may exit on its own between the check and the kill (Gemini NEW-7).
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                await process.WaitForExitAsync();
            }
            await Task.WhenAll(stdout, stderr);
            lock (output) return new BootRun(exited, process.ExitCode, output.ToString());
        }
        finally
        {
            try { if (Directory.Exists(keyRing)) Directory.Delete(keyRing, recursive: true); } catch (IOException) { }
        }
    }

    // Environment variables the backend reads as configuration (double-underscore sections), host
    // settings, and the module selection.
    private static readonly string[] ScrubbedPrefixes =
    [
        "Ai__", "Integrations__", "Security__", "DataProtection__", "ConnectionStrings__", "Jwt__", "Auth__",
        "ASPNETCORE_", "DOTNET_ENVIRONMENT", "NASHIRA_", "LOG_",
    ];

    private static async Task PumpAsync(StreamReader reader, StringBuilder into)
    {
        while (await reader.ReadLineAsync() is { } line)
            lock (into) into.AppendLine(line);
    }

    // Fix round 2 (Gemini NEW-3): the backend build that matches this test assembly's configuration
    // and target framework (…/nashira_backend.Tests/bin/<Config>/<tfm>/ -> …/nashira_backend/bin/<Config>/<tfm>/),
    // or the test output itself when the backend's runtimeconfig was copied there. Never "the newest
    // build of any configuration". Fails, never skips, when it is not there.
    internal static string FindBackendDll()
    {
        var baseDir = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        if (File.Exists(Path.Combine(baseDir.FullName, "nashira_backend.dll"))
            && File.Exists(Path.Combine(baseDir.FullName, "nashira_backend.runtimeconfig.json")))
            return Path.Combine(baseDir.FullName, "nashira_backend.dll");

        var tfm = baseDir.Name;
        var configuration = baseDir.Parent?.Name;
        var testProject = baseDir.Parent?.Parent?.Parent; // …/nashira_backend.Tests
        if (configuration is null || testProject?.Parent is null)
            throw new FileNotFoundException($"cannot place the test output {baseDir.FullName} in a <project>/bin/<Config>/<tfm> layout");
        var dll = Path.Combine(testProject.Parent.FullName, "nashira_backend", "bin", configuration, tfm, "nashira_backend.dll");
        if (!File.Exists(dll) || !File.Exists(Path.ChangeExtension(dll, ".runtimeconfig.json")))
            throw new FileNotFoundException($"the backend build for {configuration}/{tfm} was not found at {dll}");
        return dll;
    }

    [Fact]
    public void The_backend_build_used_matches_this_test_configuration()
    {
        var dll = FindBackendDll();
        var baseDir = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        Assert.EndsWith(Path.Combine(baseDir.Parent!.Name, baseDir.Name, "nashira_backend.dll"), dll);
    }

    // The child must not see the runner's own configuration: a bad ambient Ai__SelfBaseUrl would
    // otherwise refuse the boot for the wrong reason.
    [Fact]
    public async Task SR03_the_child_ignores_ambient_configuration_from_the_environment()
    {
        var run = await BootAsync("Production", ["--Security:AllowInternalUrls=true"], inherited: new Dictionary<string, string>
        {
            ["Ai__SelfBaseUrl"] = "ftp://ambient.invalid",
            ["Integrations__PrivateNetworkMigration"] = "enforce",
            ["Security__AllowInternalUrls"] = "false",
        });

        Assert.Contains(RefusalText, run.Output);
        Assert.DoesNotContain("Ai:SelfBaseUrl must be", run.Output);
        Assert.DoesNotContain("PrivateNetworkMigration must be", run.Output);
    }
}
