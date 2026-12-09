using System.Text.Json.Nodes;
using Ramphastos.Patch;
using Ramphastos.Sync.EfCore;
using Ramphastos.Sync.Protocol;

namespace Ramphastos.Sync.Server;

/// <summary>
/// Per-aggregate compaction: replay the journal to a snapshot document, delete
/// the aggregate's rows, and append one <c>add ""</c> row carrying the full
/// snapshot at the aggregate's latest seq. Cursors at or above the floor are
/// unaffected; cursors below it receive the snapshot on their next pull — a
/// full re-sync, never a silent gap.
/// </summary>
public sealed class SyncCompactor(SyncJournalStore store)
{
    /// <returns>The snapshot row's global seq, or null when the aggregate
    /// has no journal rows.</returns>
    public async Task<long?> CompactAsync(string tenant, string aggregate, CancellationToken ct = default)
    {
        var rows = await store.DataRowsAsync(tenant, aggregate, ct);
        if (rows.Count == 0) return null;
        var doc = await store.ReplayAsync(tenant, aggregate, ct: ct);
        var maxAggSeq = rows[^1].AggregateSeq;

        foreach (var row in rows) store.Journal.Remove(row);
        var snapshot = new SyncJournalEntry
        {
            Tenant = tenant,
            Aggregate = aggregate,
            AggregateSeq = maxAggSeq,
            Kind = SyncJournalKind.Data,
            Diff = SyncJournalStore.SerializeDiff(
                [new PatchOp { Op = PatchOp.Add, Path = "", Value = doc }]),
            OpMeta = new JsonObject { ["compact"] = true, ["from"] = maxAggSeq }.ToJsonString(),
            Created = DateTimeOffset.UtcNow,
        };
        store.Journal.Add(snapshot);
        await store.Db.SaveChangesAsync(ct);
        return snapshot.Seq;
    }
}
