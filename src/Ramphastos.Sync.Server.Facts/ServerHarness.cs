using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ramphastos.Patch;
using Ramphastos.Sync.Core;
using Ramphastos.Sync.EfCore;

namespace Ramphastos.Sync.Server.Facts;

public sealed class WorkOrder
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = "";
    public int Qty { get; set; }
    public string? Note { get; set; }
    /// <summary>Scope source — journal rows carry "dept/{Dept}".</summary>
    public string? Dept { get; set; }
}

public sealed class SyncDb(DbContextOptions<SyncDb> options) : DbContext(options)
{
    public DbSet<WorkOrder> Orders => Set<WorkOrder>();
    public DbSet<SyncJournalEntry> Journal => Set<SyncJournalEntry>();
    public DbSet<SyncCursor> Cursors => Set<SyncCursor>();
    public DbSet<SyncConflictEntry> Conflicts => Set<SyncConflictEntry>();
    public DbSet<SyncBlobEntry> Blobs => Set<SyncBlobEntry>();

    protected override void OnModelCreating(ModelBuilder mb)
    {
        mb.Entity<WorkOrder>(e => e.HasKey(x => x.Id));
        mb.AddSyncServer();
    }
}

public sealed class MutableIdentity(string tenant = "t1", string user = "u1") : ISyncIdentity
{
    public string Tenant { get; set; } = tenant;
    public string User { get; set; } = user;
}

public sealed class StaticProfiles(SyncProfile profile) : ISyncProfileProvider
{
    public SyncProfile Profile { get; set; } = profile;
    public Task<SyncProfile> ResolveAsync(ISyncIdentity identity, int clientVersion,
        CancellationToken ct) => Task.FromResult(Profile);
}

/// <summary>
/// Test intake: applies the effective diff to the WorkOrder aggregate's domain
/// entity (through the projection + reverse field map); <see cref="On"/>
/// intercepts for verdict overrides.
/// </summary>
public sealed class TestIntake : ISyncIntakeHandler
{
    public Func<SyncIntakeRequest, IntakeVerdict?>? On { get; set; }

    public Task<IntakeVerdict> HandleAsync(SyncIntakeRequest req, CancellationToken ct)
    {
        if (On?.Invoke(req) is { } verdict) return Task.FromResult(verdict);
        ApplyToDomain(req);
        return Task.FromResult<IntakeVerdict>(new IntakeVerdict.Accept());
    }

    private static void ApplyToDomain(SyncIntakeRequest req)
    {
        static string? Str(JsonObject d, string k) =>
            d[k] is JsonValue v && v.TryGetValue<string>(out var x) ? x : null;
        static int Num(JsonObject d, string k) =>
            d[k] is JsonValue v && v.TryGetValue<int>(out var x) ? x : 0;

        var id = Guid.Parse(req.Op.Agg.Split('/')[1]);
        if (req.EffectiveDiff is [{ Op: PatchOp.Remove, Path: "" or "/" }])
        {
            var doomed = req.Db.Set<WorkOrder>().Local.FirstOrDefault(w => w.Id == id)
                ?? req.Db.Set<WorkOrder>().Find(id);
            if (doomed is not null) req.Db.Set<WorkOrder>().Remove(doomed);
            return;
        }
        var doc = (JsonObject)(req.Current?.DeepClone() ?? new JsonObject());
        foreach (var op in req.EffectiveDiff) JsonPatchApplier.Apply(doc, op);

        var wo = new WorkOrder
        {
            Id = id,
            Title = Str(doc, "title") ?? "",
            Qty = Num(doc, "qty"),
            Note = Str(doc, "note"),
            Dept = Str(doc, "dept"),
        };
        var existing = req.Db.Set<WorkOrder>().Local.FirstOrDefault(w => w.Id == id)
            ?? req.Db.Set<WorkOrder>().Find(id);
        if (existing is null) req.Db.Set<WorkOrder>().Add(wo);
        else req.Db.Entry(existing).CurrentValues.SetValues(wo);
    }
}

/// <summary>Mutable resolver-rights hook for facts.</summary>
public sealed class TestResolvePolicy : ISyncResolvePolicy
{
    public bool Allow { get; set; } = true;
    public Task<bool> CanResolveAsync(ISyncIdentity identity, SyncConflictEntry conflict,
        CancellationToken ct) => Task.FromResult(Allow);
}

/// <summary>Mutable contract clock for epoch facts.</summary>
public sealed class TestContractClock : ISyncContractClock
{
    public long? Seq { get; set; }
    public Task<long?> CurrentSeqAsync(string tenant, CancellationToken ct = default) =>
        Task.FromResult(Seq);
}

/// <summary>Records restamp migrations for epoch facts.</summary>
public sealed class TestContractMigrator : IContractMigrator
{
    public List<(string Aggregate, long DocSeq)> Calls { get; } = [];
    public Func<string, JsonObject, long, JsonObject>? On { get; set; }
    public JsonObject Migrate(string aggregate, JsonObject doc, long docSeq)
    {
        Calls.Add((aggregate, docSeq));
        return On?.Invoke(aggregate, doc, docSeq) ?? doc;
    }
}

/// <summary>Scoped host wiring: one DI scope per identity.</summary>
public sealed class ServerHost : IAsyncDisposable
{
    private readonly ServiceProvider _provider;

    public static readonly ISyncProjection Projection = new SyncProjection<WorkOrder>(
        wo => $"wo/{wo.Id}",
        wo => new JsonObject
        {
            ["id"] = wo.Id.ToString(),
            ["title"] = wo.Title,
            ["qty"] = wo.Qty,
            ["note"] = wo.Note,
            ["dept"] = wo.Dept,
        },
        scope: wo => wo.Dept is null ? null : $"dept/{wo.Dept}");

    private ServerHost(ServiceProvider provider) => _provider = provider;

    public static ServerHost Create(Action<DbContextOptionsBuilder> configure,
        Action<IServiceCollection>? extraServices = null)
    {
        var services = new ServiceCollection();
        services.AddRamphastosSyncServer<SyncDb>();
        services.AddSingleton(Projection);
        services.AddScoped<MutableIdentity>();
        services.AddScoped<ISyncIdentity>(s => s.GetRequiredService<MutableIdentity>());
        services.AddSingleton(new StaticProfiles(SyncProfile.Open));
        services.AddSingleton<ISyncProfileProvider>(s => s.GetRequiredService<StaticProfiles>());
        services.AddScoped<TestIntake>();
        services.AddScoped<ISyncIntakeHandler>(s => s.GetRequiredService<TestIntake>());
        services.AddSingleton(new TestResolvePolicy());
        services.AddScoped<ISyncResolvePolicy>(s => s.GetRequiredService<TestResolvePolicy>());
        services.AddDbContext<SyncDb>((sp, o) =>
        {
            configure(o);
            o.AddInterceptors(new SyncJournalInterceptor(sp.GetServices<ISyncProjection>(), sp));
        });
        extraServices?.Invoke(services);
        var provider = services.BuildServiceProvider();
        using (var s = provider.CreateScope())
            s.ServiceProvider.GetRequiredService<SyncDb>().Database.EnsureCreated();
        return new ServerHost(provider);
    }

    public ServerScope Scope(string tenant = "t1", string user = "u1")
    {
        var scope = _provider.CreateAsyncScope();
        var id = scope.ServiceProvider.GetRequiredService<MutableIdentity>();
        id.Tenant = tenant;
        id.User = user;
        return new ServerScope(scope);
    }

    public async ValueTask DisposeAsync() => await _provider.DisposeAsync();
}

public sealed class ServerScope(AsyncServiceScope scope) : IAsyncDisposable
{
    private readonly AsyncServiceScope _scope = scope;
    private IServiceProvider P => _scope.ServiceProvider;

    public SyncDb Db => P.GetRequiredService<SyncDb>();
    public SyncJournalStore Store => P.GetRequiredService<SyncJournalStore>();
    public SyncPullEngine Pull => P.GetRequiredService<SyncPullEngine>();
    public SyncIntakePipeline Intake => P.GetRequiredService<SyncIntakePipeline>();
    public SyncCompactor Compactor => P.GetRequiredService<SyncCompactor>();
    public SyncConflictService Conflicts => P.GetRequiredService<SyncConflictService>();
    public TestResolvePolicy Policy => P.GetRequiredService<TestResolvePolicy>();
    public SyncOpCapture Capture => P.GetRequiredService<SyncOpCapture>();
    public MutableIdentity Id => P.GetRequiredService<MutableIdentity>();
    public StaticProfiles Profiles => P.GetRequiredService<StaticProfiles>();
    public TestIntake Handler => P.GetRequiredService<TestIntake>();

    public async ValueTask DisposeAsync()
    {
        await Db.DisposeAsync();
        await _scope.DisposeAsync();
    }
}
