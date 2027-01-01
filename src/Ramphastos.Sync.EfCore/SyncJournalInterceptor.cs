using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Ramphastos.Patch;
using Ramphastos.Sync.Core;
using Ramphastos.Sync.Protocol;

namespace Ramphastos.Sync.EfCore;

/// <summary>
/// Drains the ChangeTracker inside SaveChanges: each covered entity is mapped
/// through its <see cref="ISyncProjection"/> and written as a sync_journal row
/// in the same transaction — rollback leaves no journal. Modified entities
/// diff the aggregate's last projected journal doc vs. current projection
/// (EF original values can't be trusted: owned-type members live in
/// separate tracked entries); deletes write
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
        var clock = _services?.GetService<ISyncContractClock>();

        // A retried SaveChanges re-enters with the failed attempt's rows still
        // tracked — drop them so seqs re-seed against the committed maxima.
        foreach (var stale in ctx.ChangeTracker.Entries<SyncJournalEntry>()
                 .Where(e => e.State == EntityState.Added && e.Entity.InterceptorStaged)
                 .ToList())
            stale.State = EntityState.Detached;

        // Owned members are separate tracked entries — an owner whose only
        // change sits in an owned subtree reports Unchanged. Map each dirty
        // owned entry back to its owner (the ownership FK shares the owner's
        // key) so its update still journals.
        var dirtyOwners = new HashSet<object>();
        foreach (var owned in ctx.ChangeTracker.Entries()
                     .Where(e => e.Metadata.IsOwned()
                         && e.State is EntityState.Added or EntityState.Modified))
        {
            var fk = owned.Metadata.FindOwnership();
            var owner = fk is null ? null : ctx.ChangeTracker.Entries()
                .FirstOrDefault(o => o.Metadata == fk.PrincipalEntityType
                    && KeyEquals(o, owned, fk));
            if (owner is not null) dirtyOwners.Add(owner.Entity);
        }

        var jobs = capture?.SuppressEntityRows == true
            ? []
            : ctx.ChangeTracker.Entries()
                .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted
                    || dirtyOwners.Contains(e.Entity))
                .Select(e => (Entry: e, Projection: _projections.GetValueOrDefault(e.Entity.GetType())))
                .Where(x => x.Projection is not null)
                // The tracker enumerates Added entries before Deleted — a
                // delete+recreate in one save (restore upsert) would journal
                // add-then-tombstone and the replica ends deleted. Order the
                // true operation sequence: removal first, rebirth second.
                .OrderBy(x => x.Entry.State == EntityState.Deleted ? 0 : 1)
                .ToList();
        var pending = capture is null ? [] : capture.Pending.ToList();
        if (jobs.Count == 0 && pending.Count == 0) return;

        var tenant = _services?.GetService<ISyncTenant>()?.Tenant
            ?? throw new InvalidOperationException(
                "Sync journal capture requires a registered ISyncTenant.");
        var journal = ctx.Set<SyncJournalEntry>();
        // The write-time contract stamp — null when the host has no contract
        // epochs; one lookup covers every row this save produces.
        var contractSeq = clock is null ? (long?)null
            : await clock.CurrentSeqAsync(tenant, ct);

        // Seed per-aggregate seq from the journal's current maxima.
        var aggregates = jobs.Select(j => j.Projection!.AggregateOf(j.Entry.Entity).Value)
            .Concat(pending.Select(o => o.Aggregate.Value)).Distinct().ToList();
        var seqQuery = journal.Where(j => j.Tenant == tenant && aggregates.Contains(j.Aggregate))
            .GroupBy(j => j.Aggregate)
            .Select(g => new { g.Key, Max = g.Max(x => (long?)x.AggregateSeq) });
        var next = (asyncQuery ? await seqQuery.ToListAsync(ct) : seqQuery.ToList())
            .ToDictionary(m => m.Key, m => (m.Max ?? 0L) + 1);

        // Modified jobs diff against the aggregate's last projected doc —
        // replayed from the journal, not projected from OriginalValues:
        // owned-type members are separate tracked entries, so ToObject()
        // leaves them empty and every update would phantom-add the owned
        // subtrees.
        var modifiedAggs = jobs.Where(j => j.Entry.State
                is not (EntityState.Added or EntityState.Deleted))
            .Select(j => j.Projection!.AggregateOf(j.Entry.Entity).Value).ToHashSet();
        var beforeDocs = new Dictionary<string, JsonObject>();
        var lastScopes = new Dictionary<string, string?>();
        if (modifiedAggs.Count > 0)
        {
            var rowsQuery = journal.Where(j => j.Tenant == tenant
                && j.Kind == SyncJournalKind.Data && modifiedAggs.Contains(j.Aggregate))
                .OrderBy(j => j.AggregateSeq);
            var rows = asyncQuery ? await rowsQuery.ToListAsync(ct) : rowsQuery.ToList();
            foreach (var g in rows.GroupBy(r => r.Aggregate))
            {
                var ordered = g.ToList();
                beforeDocs[g.Key] = ReplayRows(ordered);
                lastScopes[g.Key] = ordered[^1].Scope;
            }
        }

        foreach (var (entry, projection) in jobs)
        {
            var aggregate = projection!.AggregateOf(entry.Entity);
            var scope = projection.ScopeOf(entry.Entity);
            var tombstone = false;
            PatchOp[] diff;
            if (entry.State == EntityState.Deleted)
            {
                tombstone = true;
                diff = [new PatchOp { Op = PatchOp.Remove, Path = "" }];
            }
            else if (entry.State != EntityState.Added
                && lastScopes.TryGetValue(aggregate.Value, out var lastScope)
                && lastScope != scope)
            {
                // Scope migration: a device holding only the NEW scope never
                // received the aggregate's history — a mid-history diff would
                // apply onto nothing and die. Journal a self-contained
                // snapshot under the new scope, plus a tombstone under the
                // old one so old-scope devices drop the stale replica.
                journal.Add(Row(aggregate,
                    [new PatchOp { Op = PatchOp.Remove, Path = "" }],
                    tombstone: true, null, null, SyncJournalKind.Data, lastScope, contractSeq));
                diff = [new PatchOp { Op = PatchOp.Add, Path = "",
                    Value = projection.Project(entry.Entity) }];
            }
            else
            {
                var after = projection.Project(entry.Entity);
                diff = entry.State == EntityState.Added
                    ? [new PatchOp { Op = PatchOp.Add, Path = "", Value = after }]
                    : beforeDocs.TryGetValue(aggregate.Value, out var before)
                        ? JsonDiffer.Diff(before, after)
                        : [new PatchOp { Op = PatchOp.Replace, Path = "", Value = after }];
                if (diff.Length == 0) continue;
            }
            journal.Add(Row(aggregate, diff, tombstone, null, null,
                SyncJournalKind.Data, scope, contractSeq));
        }
        foreach (var op in pending)
            journal.Add(Row(op.Aggregate, op.Diff,
                tombstone: op.Diff is [{ Op: PatchOp.Remove, Path: "" or "/" }],
                op.OpId, op.Meta, op.Kind, op.Scope, contractSeq));

        SyncJournalEntry Row(Ramphastos.Sync.Core.AggregateKey aggregate,
            IReadOnlyList<PatchOp> ops, bool tombstone, string? opId, JsonNode? meta,
            string kind, string? scope, long? contractSeq)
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
                ContractSeq = contractSeq,
                Created = DateTimeOffset.UtcNow,
            };
        }
    }

    /// <summary>Does the owned entry carry the owner's key? (The ownership FK
    /// equals the principal key value-for-value.)</summary>
    private static bool KeyEquals(EntityEntry owner, EntityEntry owned,
        Microsoft.EntityFrameworkCore.Metadata.IForeignKey fk)
    {
        for (var i = 0; i < fk.Properties.Count; i++)
            if (!Equals(owned.Property(fk.Properties[i].Name).CurrentValue,
                    owner.Property(fk.PrincipalKey.Properties[i].Name).CurrentValue))
                return false;
        return true;
    }

    /// <summary>Replay committed journal rows into the last projected document
    /// — mirrors SyncJournalStore.ReplayAsync: resume after the last tombstone.</summary>
    private static JsonObject ReplayRows(List<SyncJournalEntry> rows)
    {
        var doc = new JsonObject();
        foreach (var row in rows.Skip(rows.FindLastIndex(r => r.Tombstone) + 1))
            foreach (var op in JsonSerializer.Deserialize<PatchOp[]>(
                         row.Diff, SyncMessageSerializer.Options) ?? [])
                JsonPatchApplier.Apply(doc, op);
        return doc;
    }
}
