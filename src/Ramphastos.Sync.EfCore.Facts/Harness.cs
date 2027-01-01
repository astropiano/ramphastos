using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ramphastos.Patch;
using Ramphastos.Sync.Core;
using Ramphastos.Sync.Protocol;

namespace Ramphastos.Sync.EfCore.Facts;

public sealed class WorkOrder
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = "";
    public int Qty { get; set; }
    public string? Note { get; set; }
    /// <summary>Scope source — journal rows carry "dept/{Dept}".</summary>
    public string? Dept { get; set; }
    /// <summary>Owned type — a separate tracked EF entry: OriginalValues
    /// on the owner can't see it (the phantom-diff case).</summary>
    public WorkOrderStatus Status { get; set; } = new();
    /// <summary>Not part of the synced DTO — changes must not emit journal rows.</summary>
    public string? InternalNote { get; set; }
}

public sealed class WorkOrderStatus
{
    public string Code { get; set; } = "open";
}

public sealed class AppDb(DbContextOptions<AppDb> options) : DbContext(options)
{
    public DbSet<WorkOrder> Orders => Set<WorkOrder>();
    public DbSet<SyncJournalEntry> Journal => Set<SyncJournalEntry>();

    protected override void OnModelCreating(ModelBuilder mb)
    {
        mb.Entity<WorkOrder>(e =>
        {
            e.HasKey(x => x.Id);
            e.OwnsOne(x => x.Status);
        });
        mb.AddSyncJournal();
    }
}

/// <summary>A scoped host: one DI scope holding the context, tenant, and op capture.</summary>
public sealed class SyncHost : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly IServiceScope _scope;

    private SyncHost(ServiceProvider provider, IServiceScope scope)
    {
        _provider = provider;
        _scope = scope;
        Db = scope.ServiceProvider.GetRequiredService<AppDb>();
        Capture = scope.ServiceProvider.GetRequiredService<ISyncOpCapture>();
    }

    public AppDb Db { get; }
    public ISyncOpCapture Capture { get; }
    public List<SyncJournalEntry> Journal => Db.Journal.OrderBy(j => j.Seq).ToList();

    public static readonly ISyncProjection Projection = new SyncProjection<WorkOrder>(
        wo => $"wo/{wo.Id}",
        wo => new JsonObject
        {
            ["id"] = wo.Id.ToString(),
            ["title"] = wo.Title,
            ["qty"] = wo.Qty,
            ["note"] = wo.Note,
            ["status"] = new JsonObject { ["code"] = wo.Status.Code },
        },
        scope: wo => wo.Dept is null ? null : $"dept/{wo.Dept}");

    public static SyncHost Create(Action<DbContextOptionsBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ISyncTenant>(new SyncTenant("t1"));
        services.AddScoped<SyncOpCapture>();
        services.AddScoped<ISyncOpCapture>(s => s.GetRequiredService<SyncOpCapture>());
        services.AddSingleton(Projection);
        services.AddDbContext<AppDb>((sp, o) =>
        {
            configure(o);
            o.AddInterceptors(new SyncJournalInterceptor(sp.GetServices<ISyncProjection>(), sp));
        });
        var provider = services.BuildServiceProvider();
        var host = new SyncHost(provider, provider.CreateScope());
        host.Db.Database.EnsureCreated();
        return host;
    }

    public static PatchOp[] Ops(SyncJournalEntry row) =>
        JsonSerializer.Deserialize<PatchOp[]>(row.Diff, SyncMessageSerializer.Options)!;

    /// <summary>Replay the journal for one aggregate onto an empty document —
    /// mirrors SyncJournalStore.ReplayAsync: resume after the last tombstone.</summary>
    public static JsonObject Replay(string aggregate, IEnumerable<SyncJournalEntry> journal)
    {
        var rows = journal.Where(j => j.Aggregate == aggregate)
            .OrderBy(j => j.AggregateSeq).ToList();
        var doc = new JsonObject();
        foreach (var row in rows.Skip(rows.FindLastIndex(r => r.Tombstone) + 1))
            foreach (var op in Ops(row)) JsonPatchApplier.Apply(doc, op);
        return doc;
    }

    public async ValueTask DisposeAsync()
    {
        await Db.DisposeAsync();
        _scope.Dispose();
        await _provider.DisposeAsync();
    }
}
