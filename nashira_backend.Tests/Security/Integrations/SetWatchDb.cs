using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.InMemory.Query.Internal;
using Microsoft.EntityFrameworkCore.InMemory.Storage.Internal;
using Microsoft.EntityFrameworkCore.Query;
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

    /// <summary>
    /// Further callbacks on later openings of the watched type (opening number → callback), each run once,
    /// before that query is built: several fixed points in one call.
    /// </summary>
    public Dictionary<int, Action> AlsoAt { get; } = [];
    public int AlsoFired { get; private set; }

    /// <summary>
    /// The queries this context has started. Unlike a set's openings this also separates two runs of one
    /// query object (one opening, two executions): on the <see cref="AtQuery"/>th, <see cref="ThenQuery"/>
    /// runs first, before that query reads anything.
    /// </summary>
    public int Queries { get; private set; }
    public int AtQuery { get; set; }
    public Action? ThenQuery { get; set; }

    internal void QueryStarting()
    {
        if (++Queries == AtQuery && !Fired)
        {
            Fired = true;
            ThenQuery?.Invoke();
        }
    }

    public override DbSet<TEntity> Set<TEntity>()
    {
        var n = _opened[typeof(TEntity)] = _opened.GetValueOrDefault(typeof(TEntity)) + 1;
        if (typeof(TEntity) == Watch && n == At && !Fired)
        {
            Fired = true;
            Then?.Invoke();
        }
        if (typeof(TEntity) == Watch && AlsoAt.Remove(n, out var also))
        {
            AlsoFired++;
            also();
        }
        return base.Set<TEntity>();
    }

    /// <summary>The watched context, and a way to open another one on the same store.</summary>
    public static (SetWatchDb Db, Func<AppDbContext> Other) Create()
    {
        // One named in-memory store, shared by both contexts: both carry the same (single) interceptor
        // instance (and the same query-context factory type), so EF gives them the same internal provider, and
        // with it the same store.
        var name = $"watch-{Guid.NewGuid()}";
        DbContextOptions<AppDbContext> Options() =>
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(name).AddInterceptors(MaterializedIds.Shared)
                .ReplaceService<IQueryContextFactory, QueryStartWatch>()
                .ReplaceService<IModelCacheKeyFactory, OneModel>().Options;
        return (new SetWatchDb(Options()), () => new AppDbContext(Options()));
    }
}

/// <summary>
/// One EF model for the watched context and every plain context on its options (the side context, and any
/// context production code opens from the request's options, as the gate does to pin a manifest): EF keys its
/// model by context type, and two models over one in-memory store disagree on a dependent row's key.
/// </summary>
internal sealed class OneModel : IModelCacheKeyFactory
{
    public object Create(DbContext context, bool designTime) => (typeof(AppDbContext), designTime);
}

#pragma warning disable EF1001 // the in-memory provider's own factory, extended only to say when a query starts
/// <summary>
/// The in-memory query-context factory, which EF asks once at the start of every query execution, before the
/// query reads anything: it tells a watched context that one of its queries is starting.
/// </summary>
internal sealed class QueryStartWatch(QueryContextDependencies dependencies, IInMemoryStoreProvider storeProvider)
    : InMemoryQueryContextFactory(dependencies, storeProvider)
{
    private readonly QueryContextDependencies _dependencies = dependencies;

    public override QueryContext Create()
    {
        if (_dependencies.CurrentContext.Context is SetWatchDb watched) watched.QueryStarting();
        return base.Create();
    }
}
#pragma warning restore EF1001

/// <summary>
/// The ids of the integrations, MCP servers, integration actions, API specs and prompt skills a watched context turned into entities,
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
                case nashira_backend.Data.Models.AiApiSpec spec: ids.Add(spec.AiApiSpecId); break;
                case nashira_backend.Data.Models.AiPromptSkill skill: ids.Add(skill.AiPromptSkillId); break;
            }
        return entity;
    }
}
