using System.Reflection;
using System.Reflection.Emit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using nashira_backend.Configuration;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Integration;

namespace nashira_backend.Tests.Security.Integrations;

// The production wiring of the Hybrid P0 pieces. Before, the ownership
// interceptor was only ever registered by the tests themselves, and the boot report was inline in
// Program.cs where no test reached it; losing either would not have failed the suite.
//
// The wiring now lives in HybridIntegrationsSetup, which Program.cs calls. These tests run that same
// production code, and check, in Program's compiled IL (not its source text, so a commented-out call
// cannot pass), that Program calls it.
public class HybridIntegrationsSetupTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] values) => new ConfigurationBuilder()
        .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)))
        .Build();

    // ── registration ───────────────────────────────────────────────────────

    [Fact]
    public void The_production_registration_puts_the_ownership_interceptor_on_the_app_dbcontext()
    {
        var services = new ServiceCollection();
        services.AddHybridIntegrations(Config());
        services.AddAppDbContextWithOwnership("Host=unused.invalid;Database=unused");
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var interceptors = db.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()!.Interceptors ?? [];

        Assert.Contains(interceptors, i => i is ConnectionOwnershipInterceptor);
        Assert.Same(provider.GetRequiredService<ConnectionOwnershipInterceptor>(), interceptors.OfType<ConnectionOwnershipInterceptor>().Single());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IPrivateNetworkMigrationReport>());
    }

    // The registered interceptor carries the configured flag: with Integrations:Hub on it applies the
    // owner_only default, with it off it does not.
    [Theory]
    [InlineData("true", ConnectionVisibility.OwnerOnly)]
    [InlineData("false", ConnectionVisibility.Shared)]
    [InlineData(null, ConnectionVisibility.Shared)]
    public async Task The_registered_interceptor_follows_the_configured_hub_flag(string? hub, string expected)
    {
        var services = new ServiceCollection();
        services.AddHybridIntegrations(Config(("Integrations:Hub", hub)));
        using var provider = services.BuildServiceProvider();
        var interceptor = provider.GetRequiredService<ConnectionOwnershipInterceptor>();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"setup-{Guid.NewGuid()}").AddInterceptors(interceptor).Options);

        db.McpServers.Add(new McpServer
        {
            McpServerId = Guid.NewGuid(), Name = "m", Url = "https://m.test", CreatedBy = Guid.NewGuid(), IsActive = true,
            Origin = ConnectionOrigin.Hub,
        });
        await db.SaveChangesAsync();

        Assert.Equal(expected, (await db.McpServers.AsNoTracking().SingleAsync()).Visibility);
    }

    [Fact]
    public void The_production_registration_refuses_a_bad_migration_mode()
        => Assert.Throws<InvalidOperationException>(
            () => new ServiceCollection().AddHybridIntegrations(Config(("Integrations:PrivateNetworkMigration", "enforce"))));

    // ── the post-migration boot report ─────────────────────────────────────

    private sealed class CountingReport(Func<IReadOnlyList<PrivateNetworkReportRow>> build) : IPrivateNetworkMigrationReport
    {
        public int Builds;
        public Task<IReadOnlyList<PrivateNetworkReportRow>> BuildAsync(CancellationToken ct)
        {
            Builds++;
            return Task.FromResult(build());
        }
    }

    private sealed class ListLogger : ILogger
    {
        public List<(LogLevel Level, string Text)> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add((logLevel, formatter(state, exception)));
    }

    private static (ServiceProvider Provider, CountingReport Report) WithReport(Func<IReadOnlyList<PrivateNetworkReportRow>> build)
    {
        var report = new CountingReport(build);
        var services = new ServiceCollection();
        services.AddScoped<IPrivateNetworkMigrationReport>(_ => report);
        return (services.BuildServiceProvider(), report);
    }

    [Fact]
    public async Task Report_mode_builds_and_logs_the_report()
    {
        var (provider, report) = WithReport(() => [new PrivateNetworkReportRow("ai_api_spec", Guid.NewGuid(), "legacy", PrivateNetworkMigrationReport.OriginLegacyDefault)]);
        using var _ = provider;
        var log = new ListLogger();

        await HybridIntegrationsSetup.RunPrivateNetworkReportAsync(provider, new IntegrationsOptions { PrivateNetworkMigration = "report" }, log);

        Assert.Equal(1, report.Builds);
        Assert.Contains(log.Lines, l => l.Text.Contains("mode=report") && l.Text.Contains("legacy_default=1"));
        Assert.Contains(log.Lines, l => l.Text.Contains("integrations.private_network_report.row") && l.Text.Contains("legacy"));
    }

    [Fact]
    public async Task Off_mode_does_not_build_the_report()
    {
        var (provider, report) = WithReport(() => throw new InvalidOperationException("must not run"));
        using var _ = provider;
        var log = new ListLogger();

        await HybridIntegrationsSetup.RunPrivateNetworkReportAsync(provider, new IntegrationsOptions { PrivateNetworkMigration = "off" }, log);

        Assert.Equal(0, report.Builds);
        Assert.Empty(log.Lines);
    }

    [Fact]
    public async Task A_failing_report_warns_with_the_type_only_and_startup_continues()
    {
        var (provider, report) = WithReport(() => throw new InvalidOperationException("secret detail https://db.internal"));
        using var _ = provider;
        var log = new ListLogger();

        var error = await Record.ExceptionAsync(() =>
            HybridIntegrationsSetup.RunPrivateNetworkReportAsync(provider, new IntegrationsOptions { PrivateNetworkMigration = "report" }, log));

        Assert.Null(error);
        Assert.Equal(1, report.Builds);
        var warning = Assert.Single(log.Lines);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("integrations.private_network_report.failed", warning.Text);
        Assert.Contains(nameof(InvalidOperationException), warning.Text);
        Assert.DoesNotContain("secret detail", warning.Text);
    }

    // ── Program calls it ───────────────────────────────────────────────────

    // Program's compiled code (the top-level statements and their async state machine) contains a call
    // to each production method. Read from the IL, so a call that was commented out, or that exists
    // only in a string, does not count.
    [Theory]
    [InlineData(nameof(HybridIntegrationsSetup.AddHybridIntegrations))]
    [InlineData(nameof(HybridIntegrationsSetup.AddAppDbContextWithOwnership))]
    [InlineData(nameof(HybridIntegrationsSetup.RunPrivateNetworkReportAsync))]
    public void Program_calls_the_production_wiring(string method)
    {
        var target = typeof(HybridIntegrationsSetup).GetMethod(method)!;
        Assert.Contains(target, MethodsCalledByProgram());
    }

    // Same proof, for a method Program is known to call, so the scanner itself is checked.
    [Fact]
    public void The_il_scanner_finds_a_known_call_and_not_an_uncalled_method()
    {
        var called = MethodsCalledByProgram();
        Assert.Contains(typeof(Services.Net.EgressStartupCheck).GetMethod(nameof(Services.Net.EgressStartupCheck.ValidateForBoot))!, called);
        Assert.DoesNotContain(typeof(Services.Net.EgressStartupCheck).GetMethod(nameof(Services.Net.EgressStartupCheck.SelfEndpoint))!, called);
    }

    private static HashSet<MethodBase> MethodsCalledByProgram()
    {
        var program = typeof(AppDbContext).Assembly.EntryPoint!.DeclaringType!;
        var types = new[] { program }.Concat(program.GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public));
        var found = new HashSet<MethodBase>();
        const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        foreach (var type in types)
            foreach (var m in type.GetMethods(all).Cast<MethodBase>().Concat(type.GetConstructors(all)))
                foreach (var callee in Calls(m))
                    found.Add(callee);
        return found;
    }

    // Walks the IL with the opcode table and resolves the operand of every call/callvirt/newobj/ldftn.
    private static IEnumerable<MethodBase> Calls(MethodBase method)
    {
        var il = method.GetMethodBody()?.GetILAsByteArray();
        if (il is null) yield break;
        var oneByte = new Dictionary<short, OpCode>();
        var twoByte = new Dictionary<short, OpCode>();
        foreach (var f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            var op = (OpCode)f.GetValue(null)!;
            if (op.Size == 1) oneByte[op.Value] = op; else twoByte[(short)(op.Value & 0xff)] = op;
        }
        var i = 0;
        while (i < il.Length)
        {
            OpCode op;
            if (il[i] == 0xFE) { op = twoByte[il[i + 1]]; i += 2; } else { op = oneByte[il[i]]; i += 1; }
            switch (op.OperandType)
            {
                case OperandType.InlineMethod:
                    var token = BitConverter.ToInt32(il, i);
                    MethodBase? callee = null;
                    try { callee = method.Module.ResolveMethod(token, method.DeclaringType?.GetGenericArguments(), method.IsGenericMethod ? method.GetGenericArguments() : null); }
                    catch (ArgumentException) { }
                    if (callee is not null) yield return callee is MethodInfo { IsGenericMethod: true } g ? g.GetGenericMethodDefinition() : callee;
                    i += 4;
                    break;
                case OperandType.InlineNone: break;
                case OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar: i += 1; break;
                case OperandType.InlineVar: i += 2; break;
                case OperandType.InlineI8 or OperandType.InlineR: i += 8; break;
                case OperandType.InlineSwitch: i += 4 + 4 * BitConverter.ToInt32(il, i); break;
                default: i += 4; break;
            }
        }
    }
}
