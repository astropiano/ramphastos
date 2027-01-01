using Microsoft.EntityFrameworkCore;

namespace Ramphastos.Sync.Client;

/// <summary>
/// The client's local storage boundary — EF Core over SQLite/SQLCipher on
/// sidecar and embedded hosts; browser hosts may implement it over
/// IndexedDB/OPFS in a WASM build. All methods are self-committing.
/// </summary>
public interface ISyncStore
{
    // Replicas — server-known base documents.
    Task<ClientReplica?> GetReplicaAsync(string aggregate, CancellationToken ct = default);
    Task<List<ClientReplica>> GetReplicasAsync(CancellationToken ct = default);
    Task PutReplicaAsync(ClientReplica replica, CancellationToken ct = default);
    Task DeleteReplicaAsync(string aggregate, CancellationToken ct = default);

    // Outbox — FIFO diff stacks, exactly-once per op_id.
    Task<ClientOutboxOp> EnqueueAsync(ClientOutboxOp op, CancellationToken ct = default);
    Task<List<ClientOutboxOp>> OutboxAsync(CancellationToken ct = default);
    Task RemoveFromOutboxAsync(string opId, CancellationToken ct = default);

    // Sync state — journal cursor + profile.
    Task<long> GetCursorAsync(CancellationToken ct = default);
    Task SetCursorAsync(long seq, int profileVersion, CancellationToken ct = default);
    /// <summary>Rewind the pull cursor below its high-watermark — a (re)gained
    /// scope re-delivers history the filtered cursor already passed. The one
    /// call allowed to regress the cursor. Clears the uncovered flag for
    /// <paramref name="resynced"/> scopes in the same commit — once the cursor
    /// sits at the floor, normal page delivery guarantees their coverage.</summary>
    Task ResyncFromAsync(long seq, IEnumerable<string>? resynced = null,
        CancellationToken ct = default);
    Task<(int Version, HashSet<string> Scopes)> GetProfileAsync(CancellationToken ct = default);
    Task SetProfileAsync(int version, IEnumerable<string> scopes, CancellationToken ct = default);
    /// <summary>Scopes owed a resync: marked when coverage is purged or a
    /// resync is decided, cleared when its rewind commits. "floor &lt; cursor"
    /// alone can't tell held-and-covered from held-but-purged — this flag can.</summary>
    Task<HashSet<string>> GetUncoveredScopesAsync(CancellationToken ct = default);
    /// <summary>Durably mark scopes uncovered. Must run BEFORE the profile
    /// write that holds them — a kill between the two still re-fires the
    /// resync on redelivery (the reverse order would reopen that hole).</summary>
    Task MarkUncoveredAsync(IEnumerable<string> scopes, CancellationToken ct = default);

    /// <summary>The replica's contract epoch — the manifest aggregate's
    /// journal seq this client understands. Null = unmanaged (stamps pass
    /// unchecked). <see cref="SyncClient"/> maintains it when a
    /// ContractManifest aggregate is configured.</summary>
    Task<long?> GetContractSeqAsync(CancellationToken ct = default);
    /// <summary>Advance the contract epoch — only forward moves apply.</summary>
    Task SetContractSeqAsync(long seq, CancellationToken ct = default);

    // Conflict queue.
    /// <summary>One row per op — queueing dedupes on <see cref="ClientConflict.OpId"/>:
    /// a requeue bumps <see cref="ClientConflict.Attempts"/> and refreshes the
    /// row instead of appending a duplicate. Returns the stored entry.</summary>
    Task<ClientConflict> AddConflictAsync(ClientConflict conflict, CancellationToken ct = default);
    Task<List<ClientConflict>> GetConflictsAsync(CancellationToken ct = default);
    /// <summary>Transition a queued conflict to resolved{outcome, reason} —
    /// true when a matching entry existed.</summary>
    Task<bool> ResolveConflictAsync(string opId, string outcome, string? reason,
        string? serverId, CancellationToken ct = default);
}

/// <summary>EF Core implementation over any relational provider (SQLite first).</summary>
public sealed class EfSyncStore(DbContext db) : ISyncStore
{
    private DbSet<ClientReplica> Replicas => db.Set<ClientReplica>();
    private DbSet<ClientOutboxOp> Outbox => db.Set<ClientOutboxOp>();
    private DbSet<ClientSyncState> State => db.Set<ClientSyncState>();
    private DbSet<ClientConflict> Conflicts => db.Set<ClientConflict>();

    public Task<ClientReplica?> GetReplicaAsync(string aggregate, CancellationToken ct = default) =>
        Replicas.FindAsync([aggregate], ct).AsTask();

    public Task<List<ClientReplica>> GetReplicasAsync(CancellationToken ct = default) =>
        Replicas.OrderBy(r => r.Aggregate).ToListAsync(ct);

    public async Task PutReplicaAsync(ClientReplica replica, CancellationToken ct = default)
    {
        replica.Updated = DateTimeOffset.UtcNow;
        var tracked = Replicas.Local.FirstOrDefault(r => r.Aggregate == replica.Aggregate);
        if (tracked is null)
        {
            var existing = await Replicas.FindAsync([replica.Aggregate], ct);
            if (existing is null) { Replicas.Add(replica); }
            else db.Entry(existing).CurrentValues.SetValues(replica);
        }
        else db.Entry(tracked).CurrentValues.SetValues(replica);
        await db.SaveChangesAsync(ct);
    }

    public async Task DeleteReplicaAsync(string aggregate, CancellationToken ct = default)
    {
        if (await Replicas.FindAsync([aggregate], ct) is { } r)
        {
            Replicas.Remove(r);
            await db.SaveChangesAsync(ct);
        }
    }

    public async Task<ClientOutboxOp> EnqueueAsync(ClientOutboxOp op, CancellationToken ct = default)
    {
        op.Queued = DateTimeOffset.UtcNow;
        Outbox.Add(op);
        await db.SaveChangesAsync(ct);
        return op;
    }

    public Task<List<ClientOutboxOp>> OutboxAsync(CancellationToken ct = default) =>
        Outbox.OrderBy(o => o.Seq).ToListAsync(ct);

    public async Task RemoveFromOutboxAsync(string opId, CancellationToken ct = default)
    {
        var rows = await Outbox.Where(o => o.OpId == opId).ToListAsync(ct);
        if (rows.Count > 0)
        {
            Outbox.RemoveRange(rows);
            await db.SaveChangesAsync(ct);
        }
    }

    public async Task<long> GetCursorAsync(CancellationToken ct = default) =>
        (await GetStateAsync(ct)).CursorSeq;

    public async Task SetCursorAsync(long seq, int profileVersion, CancellationToken ct = default)
    {
        var state = await GetStateAsync(ct);
        if (seq > state.CursorSeq) state.CursorSeq = seq;
        state.ProfileVersion = profileVersion;
        await db.SaveChangesAsync(ct);
    }

    public async Task ResyncFromAsync(long seq, IEnumerable<string>? resynced = null,
        CancellationToken ct = default)
    {
        var state = await GetStateAsync(ct);
        if (seq < state.CursorSeq) state.CursorSeq = seq;
        if (resynced is not null)
        {
            var uncovered = Uncovered(state);
            uncovered.ExceptWith(resynced);
            state.UncoveredScopes = System.Text.Json.JsonSerializer
                .Serialize(uncovered.OrderBy(s => s));
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task<HashSet<string>> GetUncoveredScopesAsync(CancellationToken ct = default) =>
        Uncovered(await GetStateAsync(ct));

    public async Task MarkUncoveredAsync(IEnumerable<string> scopes, CancellationToken ct = default)
    {
        var state = await GetStateAsync(ct);
        var uncovered = Uncovered(state);
        uncovered.UnionWith(scopes);
        state.UncoveredScopes = System.Text.Json.JsonSerializer
            .Serialize(uncovered.OrderBy(s => s));
        await db.SaveChangesAsync(ct);
    }

    private static HashSet<string> Uncovered(ClientSyncState state) =>
        [.. System.Text.Json.JsonSerializer
            .Deserialize<string[]>(state.UncoveredScopes) ?? []];

    public async Task<(int Version, HashSet<string> Scopes)> GetProfileAsync(CancellationToken ct = default)
    {
        var state = await GetStateAsync(ct);
        var scopes = System.Text.Json.JsonSerializer
            .Deserialize<string[]>(state.Scopes) ?? [];
        return (state.ProfileVersion, [.. scopes]);
    }

    public async Task SetProfileAsync(int version, IEnumerable<string> scopes, CancellationToken ct = default)
    {
        var state = await GetStateAsync(ct);
        state.ProfileVersion = version;
        state.Scopes = System.Text.Json.JsonSerializer.Serialize(scopes.OrderBy(s => s));
        await db.SaveChangesAsync(ct);
    }

    public async Task<long?> GetContractSeqAsync(CancellationToken ct = default) =>
        (await GetStateAsync(ct)).ContractSeq;

    public async Task SetContractSeqAsync(long seq, CancellationToken ct = default)
    {
        var state = await GetStateAsync(ct);
        if (state.ContractSeq is { } cur && cur >= seq) return;
        state.ContractSeq = seq;
        await db.SaveChangesAsync(ct);
    }

    public async Task<ClientConflict> AddConflictAsync(ClientConflict conflict, CancellationToken ct = default)
    {
        // One row per op — a requeue (repair resyncs, re-push rejects) bumps
        // the attempt count instead of appending a duplicate.
        var existing = await Conflicts.Where(c => c.OpId == conflict.OpId)
            .OrderByDescending(c => c.Seq).FirstOrDefaultAsync(ct);
        if (existing is null)
        {
            conflict.Created = DateTimeOffset.UtcNow;
            if (conflict.Attempts == 0) conflict.Attempts = 1;
            Conflicts.Add(conflict);
            await db.SaveChangesAsync(ct);
            return conflict;
        }
        existing.Attempts++;
        existing.State = conflict.State;
        existing.OpSeq = conflict.OpSeq ?? existing.OpSeq;
        existing.ClientDiff = conflict.ClientDiff;
        existing.ServerDiff = conflict.ServerDiff ?? existing.ServerDiff;
        existing.Reason = conflict.Reason;
        existing.Outcome = conflict.Outcome;
        await db.SaveChangesAsync(ct);
        return existing;
    }

    public Task<List<ClientConflict>> GetConflictsAsync(CancellationToken ct = default) =>
        Conflicts.OrderByDescending(c => c.Seq).ToListAsync(ct);

    public async Task<bool> ResolveConflictAsync(string opId, string outcome,
        string? reason, string? serverId, CancellationToken ct = default)
    {
        var entry = await Conflicts.Where(c => c.OpId == opId)
            .OrderByDescending(c => c.Seq).FirstOrDefaultAsync(ct);
        if (entry is null) return false;
        entry.State = ClientConflictStates.Resolved;
        entry.Outcome = outcome;
        entry.Reason = reason;
        entry.ServerId = serverId ?? entry.ServerId;
        await db.SaveChangesAsync(ct);
        return true;
    }

    private async Task<ClientSyncState> GetStateAsync(CancellationToken ct)
    {
        var state = await State.FindAsync(["default"], ct);
        if (state is null)
        {
            state = new ClientSyncState();
            State.Add(state);
            await db.SaveChangesAsync(ct);
        }
        return state;
    }
}
