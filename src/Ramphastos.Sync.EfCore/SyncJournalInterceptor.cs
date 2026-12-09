using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Ramphastos.Patch;
using Ramphastos.Sync.Protocol;

namespace Ramphastos.Sync.EfCore;

/// <summary>
/// Drains the ChangeTracker inside SaveChanges: each covered entity is mapped
/// through its <see cref="ISyncProjection"/> and written as a sync_journal row
/// in the same transaction — rollback leaves no journal. Modified entities
/// diff original-values projection vs. current projection; deletes write
/// tombstones; ambient <see cref="ISyncOpCapture"/> ops and group markers are
/// drained into the same save.
/// </summary>
public sealed class SyncJournalInterceptor : SaveChangesInterceptor
{
    private readonly IReadOnlyDictionary<Type, ISyncProjection> _projections;
    private readonly IServiceProvider? _services;

    /// <param name="projections">Registered entity→DTO projections.</param>
    /// <param name="services">The scope owning the DbContext — used to resolve
    /// <see cref="ISyncTenant"/> (required when rows are produced) and
    /// <see cref="SyncOpCapture"/> (optional) from the same scope as app code.</param>
    public SyncJournalInterceptor(IEnumerable<ISyncProjection> projections,
        IServiceProvider? services = null)
    {
        _projections = projections.ToDictionary(p => p.EntityType);
        _services = services;
    }

    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData, InterceptionResult<int> result)
    {
        WriteJournal(eventData.Context!, asyncQuery: false, CancellationToken.None)
            .GetAwaiter().GetResult();
        return base.SavingChanges(eventData, result);
    }

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        await WriteJournal(eventData.Context!, asyncQuery: true, cancellationToken)
            .ConfigureAwait(false);
        return await base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        // Drain on commit, not on staging: a failed save keeps pending ops and
        // ambient markers so a retried unit of work re-journals them whole.
        _services?.GetService<SyncOpCapture>()?.Drain();
        return base.SavedChanges(eventData, result);
    }

    public override async ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData, int result,
        CancellationToken cancellationToken = default)
    {
        _services?.GetService<SyncOpCapture>()?.Drain();
        return await base.SavedChangesAsync(eventData, result, cancellationToken);
    }

    private async Task WriteJournal(DbContext ctx, bool asyncQuery, CancellationToken ct)
    {
        var capture = _services?.GetService<SyncOpCapture>();

        // A retried SaveChanges re-enters with the failed attempt's rows still
        // tracked — drop them so seqs re-seed against the committed maxima.
        foreach (var stale in ctx.ChangeTracker.Entries<SyncJournalEntry>()
                 .Where(e => e.State == EntityState.Added && e.Entity.InterceptorStaged)
                 .ToList())
            stale.State = EntityState.Detached;

        var jobs = capture?.SuppressEntityRows == true
            ? []
            : ctx.ChangeTracker.Entries()
                .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                .Select(e => (Entry: e, Projection: _projections.GetValueOrDefault(e.Entity.GetType())))
                .Where(x => x.Projection is not null)
                .ToList();
        var pending = capture is null ? [] : capture.Pending.ToList();
        if (jobs.Count == 0 && pending.Count == 0) return;

        var tenant = _services?.GetService<ISyncTenant>()?.Tenant
            ?? throw new InvalidOperationException(
                "Sync journal capture requires a registered ISyncTenant.");
        var journal = ctx.Set<SyncJournalEntry>();

        // Seed per-aggregate seq from the journal's current maxima.
        var aggregates = jobs.Select(j => j.Projection!.AggregateOf(j.Entry.Entity).Value)
            .Concat(pending.Select(o => o.Aggregate.Value)).Distinct().ToList();
        var seqQuery = journal.Where(j => j.Tenant == tenant && aggregates.Contains(j.Aggregate))
            .GroupBy(j => j.Aggregate)
            .Select(g => new { g.Key, Max = g.Max(x => (long?)x.AggregateSeq) });
        var next = (asyncQuery ? await seqQuery.ToListAsync(ct) : seqQuery.ToList())
            .ToDictionary(m => m.Key, m => (m.Max ?? 0L) + 1);

        foreach (var (entry, projection) in jobs)
        {
            var aggregate = projection!.AggregateOf(entry.Entity);
            var tombstone = false;
            PatchOp[] diff;
            if (entry.State == EntityState.Deleted)
            {
                tombstone = true;
                diff = [new PatchOp { Op = PatchOp.Remove, Path = "" }];
            }
            else
            {
                var after = projection.Project(entry.Entity);
                diff = entry.State == EntityState.Added
                    ? [new PatchOp { Op = PatchOp.Add, Path = "", Value = after }]
                    : TryProjectOriginal(projection, entry) is { } before
                        ? JsonDiffer.Diff(before, after)
                        : [new PatchOp { Op = PatchOp.Replace, Path = "", Value = after }];
                if (diff.Length == 0) continue;
            }
            journal.Add(Row(aggregate, diff, tombstone, null, null,
                SyncJournalKind.Data, projection!.ScopeOf(entry.Entity)));
        }
        foreach (var op in pending)
            journal.Add(Row(op.Aggregate, op.Diff,
                tombstone: op.Diff is [{ Op: PatchOp.Remove, Path: "" or "/" }],
                op.OpId, op.Meta, op.Kind, op.Scope));

        SyncJournalEntry Row(Ramphastos.Sync.Core.AggregateKey aggregate,
            IReadOnlyList<PatchOp> ops, bool tombstone, string? opId, JsonNode? meta,
            string kind, string? scope)
        {
            var key = aggregate.Value;
            var seq = next.TryGetValue(key, out var n) ? n : 1L;
            next[key] = seq + 1;
            return new SyncJournalEntry
            {
                Tenant = tenant,
                Aggregate = key,
                AggregateSeq = seq,
                Kind = kind,
                InterceptorStaged = true,
                Scope = scope,
                OpId = opId ?? capture?.OpId,
                GroupId = capture?.GroupId,
                OpMeta = (meta ?? capture?.GroupMeta)?.ToJsonString(),
                Diff = JsonSerializer.Serialize(ops, SyncMessageSerializer.Options),
                Tombstone = tombstone,
                Created = DateTimeOffset.UtcNow,
            };
        }
    }

    private static JsonNode? TryProjectOriginal(ISyncProjection projection, EntityEntry entry)
    {
        try { return projection.Project(entry.OriginalValues.ToObject()); }
        catch (Exception) { return null; }
    }
}
