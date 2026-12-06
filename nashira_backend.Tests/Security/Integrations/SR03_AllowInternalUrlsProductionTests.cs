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
    private static async Task<BootRun> BootAsync(string environment, string[] args, string? until = null)
    {
        var dll = FindBackendDll();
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
        foreach (var a in args) start.ArgumentList.Add(a);
        start.Environment["ASPNETCORE_ENVIRONMENT"] = environment;
        start.Environment["DOTNET_ENVIRONMENT"] = environment;
        start.Environment["LOG_FORMAT"] = "pretty";
        start.Environment.Remove("NASHIRA_MODULES");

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
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
        await Task.WhenAll(stdout, stderr);
        lock (output) return new BootRun(exited, process.ExitCode, output.ToString());
    }

    private static async Task PumpAsync(StreamReader reader, StringBuilder into)
    {
        while (await reader.ReadLineAsync() is { } line)
            lock (into) into.AppendLine(line);
    }

    private static string FindBackendDll()
    {
        // The test build output itself when the backend's runtimeconfig was copied next to it,
        // otherwise the backend project's own build output.
        var here = Path.Combine(AppContext.BaseDirectory, "nashira_backend.dll");
        if (File.Exists(here) && File.Exists(Path.Combine(AppContext.BaseDirectory, "nashira_backend.runtimeconfig.json")))
            return here;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var bin = Path.Combine(dir.FullName, "nashira_backend", "bin");
            if (!Directory.Exists(bin)) continue;
            var found = Directory.GetFiles(bin, "nashira_backend.dll", SearchOption.AllDirectories)
                .Where(f => File.Exists(Path.ChangeExtension(f, ".runtimeconfig.json")))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (found is not null) return found;
        }
        throw new FileNotFoundException("the backend build output (nashira_backend.dll with its runtimeconfig) was not found");
    }
}
