using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using nashira_backend.Data.Db;

namespace nashira_backend.Tests.Security.Integrations;

/// <summary>
/// A context that counts each opening of a set and, on the Nth opening of one entity type, runs a callback
/// first, before that query is built or run: a fixed point between two reads of the same table, with no
/// timing involved. The callback changes the store through another context on the same in-memory store,
/// so this context never reads the row itself.
/// </summary>
internal sealed class SetWatchDb(DbContextOptions<AppDbContext> options) : AppDbContext(options)
{
    private readonly Dictionary<Type, int> _opened = [];

    public Type? Watch { get; set; }
    public int At { get; set; }
    public Action? Then { get; set; }
    public bool Fired { get; private set; }

    public int Opened<T>() => _opened.GetValueOrDefault(typeof(T));

    public override DbSet<TEntity> Set<TEntity>()
    {
        var n = _opened[typeof(TEntity)] = _opened.GetValueOrDefault(typeof(TEntity)) + 1;
        if (typeof(TEntity) == Watch && n == At && !Fired)
        {
            Fired = true;
            Then?.Invoke();
        }
        return base.Set<TEntity>();
    }

    /// <summary>The watched context, and a way to open another one on the same store.</summary>
    public static (SetWatchDb Db, Func<AppDbContext> Other) Create()
    {
        // One named in-memory store, shared by both contexts: both carry the same (single) interceptor
        // instance, so EF gives them the same internal provider, and with it the same store.
        var name = $"watch-{Guid.NewGuid()}";
        DbContextOptions<AppDbContext> Options() =>
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(name).AddInterceptors(MaterializedIds.Shared).Options;
        return (new SetWatchDb(Options()), () => new AppDbContext(Options()));
    }
}

/// <summary>
/// The ids of the integrations, MCP servers and integration actions a watched context turned into entities,
/// recorded for the test that asked (one instance for every test: a materialization interceptor is part of
/// EF's internal provider, so an instance per test would build a provider per test).
/// </summary>
internal sealed class MaterializedIds : IMaterializationInterceptor
{
    public static readonly MaterializedIds Shared = new();
    private static readonly AsyncLocal<List<Guid>?> Current = new();

    private MaterializedIds() { }

    /// <summary>Starts recording for the calling test; the list fills as watched contexts read rows.</summary>
    public static List<Guid> Record()
    {
        var ids = new List<Guid>();
        Current.Value = ids;
        return ids;
    }

    public object InitializedInstance(MaterializationInterceptionData materializationData, object entity)
    {
        // Only the watched context's reads: the side context that changes rows reads them too.
        if (materializationData.Context is SetWatchDb && Current.Value is { } ids)
            switch (entity)
            {
                case nashira_backend.Data.Models.Integration i: ids.Add(i.IntegrationId); break;
                case nashira_backend.Data.Models.McpServer m: ids.Add(m.McpServerId); break;
                case nashira_backend.Data.Models.IntegrationAction a: ids.Add(a.IntegrationActionId); break;
            }
        return entity;
    }
}
