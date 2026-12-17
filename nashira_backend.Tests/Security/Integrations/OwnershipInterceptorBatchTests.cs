using Microsoft.EntityFrameworkCore;
using nashira_backend.Configuration;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Integration;

namespace nashira_backend.Tests.Security.Integrations;

// The ownership interceptor on batches, on rows that already exist, and on an owner
// that was set to someone other than CreatedBy. Hub on and hub off.
public class OwnershipInterceptorBatchTests
{
    private static readonly Guid Creator = Guid.NewGuid();
    private static readonly Guid Other = Guid.NewGuid();

    private static AppDbContext NewDb(bool hub, string? name = null)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(name ?? $"ownership-batch-{Guid.NewGuid()}")
            .AddInterceptors(new ConnectionOwnershipInterceptor(new IntegrationsOptions { Hub = hub }));
        return new AppDbContext(options.Options);
    }

    private static AppDbContext Plain(string name) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(name).Options);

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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task one_ownerless_owner_only_row_refuses_the_whole_batch(bool badFirst)
    {
        var name = $"ownership-batch-{Guid.NewGuid()}";
        var good = Server(Creator);
        var bad = Spec(createdBy: null);
        bad.Visibility = ConnectionVisibility.OwnerOnly;
        await using (var db = NewDb(hub: true, name))
        {
            if (badFirst) { db.Add(bad); db.Add(good); }
            else { db.Add(good); db.Add(bad); }
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
            Assert.Contains("no owner", error.Message);
        }
        await using var read = NewDb(hub: true, name);
        Assert.Equal(0, await read.McpServers.CountAsync());
        Assert.Equal(0, await read.AiApiSpecs.CountAsync());
    }

    [Fact]
    public async Task an_unknown_visibility_in_a_batch_writes_nothing()
    {
        var name = $"ownership-batch-{Guid.NewGuid()}";
        var good = Integ(Creator);
        var bad = Server(Creator);
        bad.Visibility = " owner_only ";
        await using (var db = NewDb(hub: false, name))
        {
            db.Add(good);
            db.Add(bad);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
            Assert.Contains("unknown visibility", error.Message);
        }
        await using var read = NewDb(hub: false, name);
        Assert.Equal(0, await read.Integrations.CountAsync());
        Assert.Equal(0, await read.McpServers.CountAsync());
    }

    [Fact]
    public async Task a_mixed_good_batch_keeps_each_rows_own_rule()
    {
        var name = $"ownership-batch-{Guid.NewGuid()}";
        var mcp = Server(Creator);
        var integration = Integ(Creator);
        integration.Visibility = ConnectionVisibility.Shared;
        var spec = Spec(createdBy: null);
        await using (var db = NewDb(hub: true, name))
        {
            db.Add(mcp);
            db.Add(integration);
            db.Add(spec);
            await db.SaveChangesAsync();
        }
        await using var read = NewDb(hub: true, name);
        var savedMcp = await read.McpServers.AsNoTracking().SingleAsync();
        var savedIntegration = await read.Integrations.AsNoTracking().SingleAsync();
        var savedSpec = await read.AiApiSpecs.AsNoTracking().SingleAsync();
        Assert.Equal(((Guid?)Creator, ConnectionVisibility.OwnerOnly), (savedMcp.OwnerUserId, savedMcp.Visibility));
        Assert.Equal(((Guid?)Creator, ConnectionVisibility.Shared), (savedIntegration.OwnerUserId, savedIntegration.Visibility));
        Assert.Equal(((Guid?)null, ConnectionVisibility.Shared), (savedSpec.OwnerUserId, savedSpec.Visibility));
    }

    [Fact]
    public async Task modified_and_deleted_rows_in_the_same_save_are_not_rewritten()
    {
        var name = $"ownership-batch-{Guid.NewGuid()}";
        var keepId = Guid.NewGuid();
        var dropId = Guid.NewGuid();
        await using (var plain = Plain(name))
        {
            plain.McpServers.Add(new McpServer
            {
                McpServerId = keepId, Name = "keep", Url = "https://m.test", CreatedBy = Creator, IsActive = true,
            });
            plain.Integrations.Add(new Integration
            {
                IntegrationId = dropId, Name = "drop", Slug = "drop", Type = "rest", CreatedBy = Creator, IsActive = true,
            });
            await plain.SaveChangesAsync();
        }

        Integration? dropped;
        await using (var db = NewDb(hub: true, name))
        {
            var keep = await db.McpServers.SingleAsync();
            dropped = await db.Integrations.SingleAsync();
            Assert.False(keep.VisibilityIsExplicit);
            Assert.False(dropped.VisibilityIsExplicit);
            keep.Name = "renamed";
            db.Remove(dropped);
            var added = Spec(Creator);
            db.Add(added);
            await db.SaveChangesAsync();
            Assert.Null(keep.OwnerUserId);
            Assert.Equal(ConnectionVisibility.Shared, keep.Visibility);
            Assert.Null(dropped.OwnerUserId);
            Assert.Equal(ConnectionVisibility.Shared, dropped.Visibility);
        }

        await using var read = NewDb(hub: true, name);
        var after = await read.McpServers.AsNoTracking().SingleAsync();
        Assert.Equal(("renamed", ConnectionVisibility.Shared, (Guid?)null), (after.Name, after.Visibility, after.OwnerUserId));
        Assert.Equal(0, await read.Integrations.CountAsync());
        var spec = await read.AiApiSpecs.AsNoTracking().SingleAsync();
        // A spec keeps the shared default: the owner-only default is for hub connections only.
        Assert.Equal(((Guid?)Creator, ConnectionVisibility.Shared), (spec.OwnerUserId, spec.Visibility));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task an_explicit_owner_is_not_replaced_by_created_by(bool hub)
    {
        var name = $"ownership-batch-{Guid.NewGuid()}";
        var row = Server(Creator);
        row.OwnerUserId = Other;
        await using (var db = NewDb(hub, name))
        {
            db.Add(row);
            await db.SaveChangesAsync();
        }
        await using var read = NewDb(hub, name);
        var saved = await read.McpServers.AsNoTracking().SingleAsync();
        Assert.Equal(Other, saved.OwnerUserId);
        Assert.Equal(hub ? ConnectionVisibility.OwnerOnly : ConnectionVisibility.Shared, saved.Visibility);
    }

    [Theory]
    [InlineData(true, ConnectionVisibility.OwnerOnly)]
    [InlineData(false, ConnectionVisibility.Shared)]
    public async Task an_explicit_owner_with_no_creator_is_kept(bool hub, string visibility)
    {
        var name = $"ownership-batch-{Guid.NewGuid()}";
        var row = Integ(createdBy: null);
        row.OwnerUserId = Other;
        await using (var db = NewDb(hub, name))
        {
            db.Add(row);
            await db.SaveChangesAsync();
        }
        await using var read = NewDb(hub, name);
        var saved = await read.Integrations.AsNoTracking().SingleAsync();
        Assert.Equal(((Guid?)Other, visibility), (saved.OwnerUserId, saved.Visibility));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task explicit_owner_only_on_an_integration_and_a_spec_is_kept(bool hub)
    {
        var name = $"ownership-batch-{Guid.NewGuid()}";
        var integration = Integ(Creator);
        integration.Visibility = ConnectionVisibility.OwnerOnly;
        var spec = Spec(Creator);
        spec.Visibility = ConnectionVisibility.OwnerOnly;
        await using (var db = NewDb(hub, name))
        {
            db.Add(integration);
            db.Add(spec);
            await db.SaveChangesAsync();
        }
        await using var read = NewDb(hub, name);
        Assert.Equal(ConnectionVisibility.OwnerOnly, (await read.Integrations.AsNoTracking().SingleAsync()).Visibility);
        Assert.Equal(ConnectionVisibility.OwnerOnly, (await read.AiApiSpecs.AsNoTracking().SingleAsync()).Visibility);
    }

    [Theory]
    [InlineData("Owner_Only")]
    [InlineData("owner_only ")]
    [InlineData(" owner_only")]
    [InlineData("shared\n")]
    public async Task whitespace_and_mixed_case_visibility_is_refused_and_not_written(string visibility)
    {
        var name = $"ownership-batch-{Guid.NewGuid()}";
        await using (var db = NewDb(hub: true, name))
        {
            var row = Server(Creator);
            row.Visibility = visibility;
            db.Add(row);
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        }
        await using var read = NewDb(hub: true, name);
        Assert.Equal(0, await read.McpServers.CountAsync());
    }

    [Fact]
    public async Task deleting_a_pre_existing_row_does_not_fill_in_an_owner()
    {
        var name = $"ownership-batch-{Guid.NewGuid()}";
        await using (var plain = Plain(name))
        {
            plain.McpServers.Add(new McpServer
            {
                McpServerId = Guid.NewGuid(), Name = "old", Url = "https://m.test", CreatedBy = Creator, IsActive = true,
            });
            await plain.SaveChangesAsync();
        }
        await using var db = NewDb(hub: true, name);
        var row = await db.McpServers.SingleAsync();
        db.Remove(row);
        await db.SaveChangesAsync();
        Assert.Null(row.OwnerUserId);
        Assert.Equal(ConnectionVisibility.Shared, row.Visibility);
        Assert.Equal(0, await db.McpServers.CountAsync());
    }
}
