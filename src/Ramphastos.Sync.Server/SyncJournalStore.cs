using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Ramphastos.Patch;
using Ramphastos.Sync.EfCore;
using Ramphastos.Sync.Protocol;

namespace Ramphastos.Sync.Server;

/// <summary>
/// Read/write access to the sync tables on the host's <see cref="DbContext"/>.
/// Pure queries — callers own SaveChanges so every unit of work stays atomic.
/// </summary>
public sealed class SyncJournalStore(DbContext db)
{
    public DbSet<SyncJournalEntry> Journal => db.Set<SyncJournalEntry>();
    public DbSet<SyncCursor> Cursors => db.Set<SyncCursor>();
    public DbSet<SyncConflictEntry> Conflicts => db.Set<SyncConflictEntry>();
    public DbSet<SyncBlobEntry> Blobs => db.Set<SyncBlobEntry>();
    public DbContext Db => db;

    /// <summary>Journal rows for the tenant after <paramref name="after"/> global seq.</summary>
    public Task<List<SyncJournalEntry>> PageAsync(string tenant, long after, int max, CancellationToken ct) =>
        Journal.Where(j => j.Tenant == tenant && j.Seq > after)
            .OrderBy(j => j.Seq).Take(max).ToListAsync(ct);

    /// <summary>Data rows for one aggregate with AggregateSeq &gt; <paramref name="aggSeq"/>.</summary>
    public Task<List<SyncJournalEntry>> DataRowsSinceAsync(string tenant, string aggregate,
        long aggSeq, CancellationToken ct) =>
        Journal.Where(j => j.Tenant == tenant && j.Aggregate == aggregate
                && j.Kind == SyncJournalKind.Data && j.AggregateSeq > aggSeq)
            .OrderBy(j => j.AggregateSeq).ToListAsync(ct);

    /// <summary>All data rows for one aggregate, ordered.</summary>
    public Task<List<SyncJournalEntry>> DataRowsAsync(string tenant, string aggregate, CancellationToken ct) =>
        DataRowsSinceAsync(tenant, aggregate, -1, ct);

    /// <summary>The aggregate's scope tag as of its latest data row —
    /// rows since a client's base can be empty for a caught-up replica.</summary>
    public Task<string?> LatestScopeAsync(string tenant, string aggregate, CancellationToken ct) =>
        Journal.Where(j => j.Tenant == tenant && j.Aggregate == aggregate
                && j.Kind == SyncJournalKind.Data)
            .OrderByDescending(j => j.AggregateSeq)
            .Select(j => (string?)j.Scope)
            .FirstOrDefaultAsync(ct);

    public async Task<long> MaxAggregateSeqAsync(string tenant, string aggregate, CancellationToken ct) =>
        await Journal.Where(j => j.Tenant == tenant && j.Aggregate == aggregate && j.Kind == SyncJournalKind.Data)
            .Select(j => (long?)j.AggregateSeq).MaxAsync(ct) ?? 0L;

    /// <summary>Replay the journal for one aggregate into a document.
    /// <paramref name="upTo"/> bounds replay at an aggregate seq (base reconstruction).
    /// A tombstone ends the aggregate's incarnation: replay resumes after the
    /// last one, so rows written under a reused id are never silently dropped
    /// and a deleted aggregate replays to an empty document.</summary>
    public async Task<JsonObject> ReplayAsync(string tenant, string aggregate,
        long? upTo = null, CancellationToken ct = default)
    {
        var rows = await Journal.Where(j => j.Tenant == tenant && j.Aggregate == aggregate
                && j.Kind == SyncJournalKind.Data && (upTo == null || j.AggregateSeq <= upTo))
            .OrderBy(j => j.AggregateSeq).ToListAsync(ct);
        var doc = new JsonObject();
        foreach (var row in rows.Skip(rows.FindLastIndex(r => r.Tombstone) + 1))
            foreach (var op in DeserializeDiff(row)) JsonPatchApplier.Apply(doc, op);
        return doc;
    }

    /// <summary>Idempotency ledger: has this client op id already journaled?</summary>
    public Task<bool> OpAppliedAsync(string tenant, string opId, CancellationToken ct) =>
        Journal.AnyAsync(j => j.Tenant == tenant && j.OpId == opId, ct);

    public Task<SyncConflictEntry?> FindConflictAsync(string tenant, string opId, CancellationToken ct) =>
        Conflicts.FirstOrDefaultAsync(c => c.Tenant == tenant && c.OpId == opId, ct);

    public void AddConflict(SyncConflictEntry entry) => Conflicts.Add(entry);

    public Task<SyncCursor?> GetCursorAsync(string tenant, string user, string device,
        int profile, CancellationToken ct) =>
        Cursors.FindAsync([tenant, user, device, profile], ct).AsTask();

    /// <summary>Upsert the cursor's high-watermark; never regresses.</summary>
    public async Task AdvanceCursorAsync(string tenant, string user, string device,
        int profile, long seq, CancellationToken ct)
    {
        var cursor = await GetCursorAsync(tenant, user, device, profile, ct);
        if (cursor is null)
            Cursors.Add(new SyncCursor
            {
                Tenant = tenant, User = user, Device = device,
                Profile = profile, LastSeq = seq, Updated = DateTimeOffset.UtcNow,
            });
        else if (seq > cursor.LastSeq)
        {
            cursor.LastSeq = seq;
            cursor.Updated = DateTimeOffset.UtcNow;
        }
    }

    public Task<SyncBlobEntry?> GetBlobAsync(string tenant, string id, CancellationToken ct) =>
        Blobs.FindAsync([tenant, id], ct).AsTask();

    /// <summary>Append a chunk at <paramref name="offset"/> — must equal the
    /// blob's current length (sequential, offset-addressed resume).</summary>
    public async Task<long> AppendBlobAsync(string tenant, string id, long offset,
        byte[] chunk, CancellationToken ct)
    {
        var blob = await GetBlobAsync(tenant, id, ct);
        if (blob is null)
        {
            if (offset != 0)
                throw new InvalidOperationException($"blob '{id}' does not exist; first chunk must start at offset 0");
            blob = new SyncBlobEntry { Tenant = tenant, Id = id, Created = DateTimeOffset.UtcNow };
            Blobs.Add(blob);
        }
        if (offset != blob.Data.LongLength)
            throw new InvalidOperationException(
                $"blob '{id}' is at length {blob.Data.LongLength}; chunk offset {offset} rejected");
        blob.Data = [.. blob.Data, .. chunk];
        return blob.Data.LongLength;
    }

    public static PatchOp[] DeserializeDiff(SyncJournalEntry row) =>
        JsonSerializer.Deserialize<PatchOp[]>(row.Diff, SyncMessageSerializer.Options)!;

    public static string SerializeDiff(IReadOnlyList<PatchOp> ops) =>
        JsonSerializer.Serialize(ops, SyncMessageSerializer.Options);
}
