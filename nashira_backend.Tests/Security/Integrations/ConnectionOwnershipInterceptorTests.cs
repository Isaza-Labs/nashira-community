using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Configuration;
using nashira_backend.Configuration.Modules;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Seed;
using nashira_backend.Services.Ai.Specs;
using nashira_backend.Services.Integration;

namespace nashira_backend.Tests.Security.Integrations;

// Hybrid P0: the ownership interceptor applies the owner_only default
// only to new rows that have an owner and no explicit visibility, never to ownerless (seeded)
// rows, never over an explicit "shared", never to existing rows, and nothing at all with the
// Integrations:Hub flag off.
public class ConnectionOwnershipInterceptorTests
{
    private static readonly Guid Creator = Guid.NewGuid();

    private static AppDbContext NewDb(bool hub, string? name = null)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(name ?? $"ownership-{Guid.NewGuid()}")
            .AddInterceptors(new ConnectionOwnershipInterceptor(new IntegrationsOptions { Hub = hub }));
        return new AppDbContext(options.Options);
    }

    private static McpServer Server(Guid? createdBy) => new()
    {
        McpServerId = Guid.NewGuid(), Name = $"m-{Guid.NewGuid():N}", Url = "https://m.test", CreatedBy = createdBy, IsActive = true,
        Origin = ConnectionOrigin.Hub,
    };

    private static Integration Integ(Guid? createdBy) => new()
    {
        IntegrationId = Guid.NewGuid(), Name = $"i-{Guid.NewGuid():N}", Slug = $"i-{Guid.NewGuid():N}", Type = "rest", CreatedBy = createdBy, IsActive = true,
        Origin = ConnectionOrigin.Hub,
    };

    private static AiApiSpec Spec(Guid? createdBy) => new()
    {
        AiApiSpecId = Guid.NewGuid(), Api = $"s-{Guid.NewGuid():N}", Content = "x", CreatedBy = createdBy, IsActive = true,
    };

    private static async Task<IOwnedConnection> SaveAndReload(bool hub, IOwnedConnection row)
    {
        var name = $"ownership-{Guid.NewGuid()}";
        await using (var db = NewDb(hub, name))
        {
            db.Add(row);
            await db.SaveChangesAsync();
        }
        await using var read = NewDb(hub, name);
        return row switch
        {
            McpServer m => await read.McpServers.AsNoTracking().SingleAsync(x => x.McpServerId == m.McpServerId),
            Integration i => await read.Integrations.AsNoTracking().SingleAsync(x => x.IntegrationId == i.IntegrationId),
            AiApiSpec s => await read.AiApiSpecs.AsNoTracking().SingleAsync(x => x.AiApiSpecId == s.AiApiSpecId),
            _ => throw new InvalidOperationException(),
        };
    }

    public static TheoryData<string> Kinds => new() { "mcp_server", "integration", "ai_api_spec" };

    private static IOwnedConnection Make(string kind, Guid? createdBy) => kind switch
    {
        "mcp_server" => Server(createdBy),
        "integration" => Integ(createdBy),
        _ => Spec(createdBy),
    };

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Hub_on_a_default_row_with_an_owner_becomes_owner_only(string kind)
    {
        var saved = await SaveAndReload(hub: true, Make(kind, Creator));
        // A hub connection gets the owner-only default; a spec does not (nothing reads a spec's visibility).
        var expected = kind == "ai_api_spec" ? ConnectionVisibility.Shared : ConnectionVisibility.OwnerOnly;
        Assert.Equal((Creator, expected), (saved.OwnerUserId!.Value, saved.Visibility));
    }

    [Theory]
    [InlineData("mcp_server")]
    [InlineData("integration")]
    public async Task Hub_on_a_default_legacy_row_stays_shared(string kind)
    {
        // Visibility is enforced for hub rows only: an owner_only label on a legacy row would claim "only me" while everyone
        // sees it, and hide it from everyone at once if its origin ever became hub.
        IOwnedConnection row = kind == "mcp_server"
            ? new McpServer { McpServerId = Guid.NewGuid(), Name = $"m-{Guid.NewGuid():N}", Url = "https://m.test", CreatedBy = Creator, IsActive = true }
            : new Integration { IntegrationId = Guid.NewGuid(), Name = $"i-{Guid.NewGuid():N}", Slug = $"i-{Guid.NewGuid():N}", Type = "rest", CreatedBy = Creator, IsActive = true };
        var saved = await SaveAndReload(hub: true, row);
        Assert.Equal((Creator, ConnectionVisibility.Shared), (saved.OwnerUserId!.Value, saved.Visibility));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Hub_on_a_row_with_no_owner_stays_shared(string kind)
    {
        var saved = await SaveAndReload(hub: true, Make(kind, createdBy: null));
        Assert.Null(saved.OwnerUserId);
        Assert.Equal(ConnectionVisibility.Shared, saved.Visibility);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Hub_on_an_explicit_shared_choice_is_kept(string kind)
    {
        var row = Make(kind, Creator);
        row.Visibility = ConnectionVisibility.Shared;
        var saved = await SaveAndReload(hub: true, row);
        Assert.Equal((Creator, ConnectionVisibility.Shared), (saved.OwnerUserId!.Value, saved.Visibility));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_explicit_owner_only_choice_with_an_owner_is_kept(bool hub)
    {
        var row = Server(Creator);
        row.Visibility = ConnectionVisibility.OwnerOnly;
        var saved = await SaveAndReload(hub, row);
        Assert.Equal(ConnectionVisibility.OwnerOnly, saved.Visibility);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_owner_only_row_with_no_owner_is_refused_and_nothing_is_written(bool hub)
    {
        var name = $"ownership-{Guid.NewGuid()}";
        var row = Spec(createdBy: null);
        row.Visibility = ConnectionVisibility.OwnerOnly;
        await using (var db = NewDb(hub, name))
        {
            db.AiApiSpecs.Add(row);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
            Assert.Contains("no owner", error.Message);
        }
        await using var read = NewDb(hub, name);
        Assert.Equal(0, await read.AiApiSpecs.CountAsync());
    }

    [Theory]
    [InlineData("public")]
    [InlineData("")]
    [InlineData("OWNER_ONLY")]
    public async Task An_unknown_visibility_is_refused(string visibility)
    {
        await using var db = NewDb(hub: false);
        var row = Server(Creator);
        row.Visibility = visibility;
        db.McpServers.Add(row);
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Hub_off_a_new_row_is_shared_with_its_owner_recorded(string kind)
    {
        var saved = await SaveAndReload(hub: false, Make(kind, Creator));
        Assert.Equal((Creator, ConnectionVisibility.Shared, ConnectionTrustState.Custom),
            (saved.OwnerUserId!.Value, saved.Visibility, ((dynamic)saved).TrustState));
    }

    [Fact]
    public async Task Existing_rows_are_never_changed_even_with_the_hub_on()
    {
        var name = $"ownership-{Guid.NewGuid()}";
        var id = Guid.NewGuid();
        await using (var plain = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(name).Options))
        {
            // Written without the interceptor, as a row from before P0 would be.
            plain.McpServers.Add(new McpServer { McpServerId = id, Name = "old", Url = "https://m.test", CreatedBy = Creator, IsActive = true });
            await plain.SaveChangesAsync();
        }
        await using (var db = NewDb(hub: true, name))
        {
            var row = await db.McpServers.SingleAsync();
            Assert.False(row.VisibilityIsExplicit); // loaded through the backing field
            row.Name = "renamed";
            await db.SaveChangesAsync();
        }
        await using var read = NewDb(hub: true, name);
        var after = await read.McpServers.AsNoTracking().SingleAsync();
        Assert.Equal(("renamed", ConnectionVisibility.Shared), (after.Name, after.Visibility));
    }

    // The real seeder, with the hub on: built-in specs (no creator) stay shared.
    [Fact]
    public async Task Seeded_built_in_specs_stay_shared_with_the_hub_on()
    {
        var root = Path.Combine(Path.GetTempPath(), $"p0-seed-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "Specs"));
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "Specs", "na_things.yaml"), """
                openapi: 3.1.0
                info:
                  title: test
                  version: "1.0"
                paths:
                  /api/thing:
                    get:
                      operationId: list_things
                      responses:
                        "200": { description: ok }
                """);
            await using var db = NewDb(hub: true);
            var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();

            await BuiltinSpecSeeder.SeedAsync(
                services.GetRequiredService<IServiceScopeFactory>(), new Env(root), new NoIndex(),
                ModuleSelection.Parse(null), NullLogger.Instance);

            var spec = await db.AiApiSpecs.AsNoTracking().SingleAsync(s => s.Api == "na_things");
            Assert.Null(spec.OwnerUserId);
            Assert.Equal(ConnectionVisibility.Shared, spec.Visibility);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    private sealed class Env(string root) : IWebHostEnvironment
    {
        public string ContentRootPath { get; set; } = root;
        public string WebRootPath { get; set; } = root;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ApplicationName { get; set; } = "tests";
        public string EnvironmentName { get; set; } = "Testing";
    }

    private sealed class NoIndex : IApiSpecIndex
    {
        public Task EnsureLoadedAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task ReloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public IReadOnlyList<ApiOperation> All() => [];
        public IReadOnlyList<ApiOperation> Search(string keyword, string? api = null, string? method = null) => [];
        public ApiOperation? GetByOperationId(string operationId) => null;
    }
}
