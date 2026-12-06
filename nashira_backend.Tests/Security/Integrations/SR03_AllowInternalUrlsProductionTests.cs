using Microsoft.Extensions.Configuration;
using nashira_backend.Services.Net;

namespace nashira_backend.Tests.Security.Integrations;

// SR-03 (Hybrid P0): Security:AllowInternalUrls switches every SSRF check off. In Production the
// backend refuses to start with it set, with an error that names the setting.
public class SR03_AllowInternalUrlsProductionTests
{
    private static IConfiguration Config(string? value) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { [EgressStartupCheck.AllowInternalUrlsKey] = value })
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
    [InlineData("Staging", "true")]
    public void SR03_other_combinations_boot(string environment, string? value)
        => EgressStartupCheck.ValidateForBoot(Config(value), environment);

    [Fact]
    public void SR03_urlguard_reads_the_same_key()
        => Assert.Equal("Security:AllowInternalUrls", EgressStartupCheck.AllowInternalUrlsKey);

    // The boot call is wired into Program.cs next to the JWT check. A source-level check keeps it
    // from being dropped silently (the test suite has no host-level boot harness; see P0-NOTES).
    [Fact]
    public void SR03_program_runs_the_check_at_boot()
    {
        var program = File.ReadAllText(FindProgramCs());
        Assert.Contains(
            "EgressStartupCheck.ValidateForBoot(builder.Configuration, builder.Environment.EnvironmentName);",
            program);
    }

    internal static string FindProgramCs()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "nashira_backend", "Program.cs");
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("nashira_backend/Program.cs not found above the test output directory");
    }
}
