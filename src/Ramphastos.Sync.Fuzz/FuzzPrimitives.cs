using Ramphastos.Sync.Client;
using Ramphastos.Sync.Protocol;

namespace Ramphastos.Sync.Fuzz;

/// <summary>A simulated link death — the step's outcome is unknown to the caller.</summary>
public sealed class FuzzKillException() : Exception("fuzz kill");

/// <summary>
/// Kill injection at the storage boundary: every store call may die — mid-page
/// apply, mid-cursor-advance, mid-outbox-drain. Deterministic per seed.
/// </summary>
public sealed class FuzzStore(ISyncStore inner, Random rng, double killRate) : ISyncStore
{
    private void Guard()
    {
        if (rng.NextDouble() < killRate) throw new FuzzKillException();
    }

    public Task<ClientReplica?> GetReplicaAsync(string aggregate, CancellationToken ct = default)
    { Guard(); return inner.GetReplicaAsync(aggregate, ct); }
    public Task<List<ClientReplica>> GetReplicasAsync(CancellationToken ct = default)
    { Guard(); return inner.GetReplicasAsync(ct); }
    public Task PutReplicaAsync(ClientReplica replica, CancellationToken ct = default)
    { Guard(); return inner.PutReplicaAsync(replica, ct); }
    public Task DeleteReplicaAsync(string aggregate, CancellationToken ct = default)
    { Guard(); return inner.DeleteReplicaAsync(aggregate, ct); }
    public Task<ClientOutboxOp> EnqueueAsync(ClientOutboxOp op, CancellationToken ct = default)
    { Guard(); return inner.EnqueueAsync(op, ct); }
    public Task<List<ClientOutboxOp>> OutboxAsync(CancellationToken ct = default)
    { Guard(); return inner.OutboxAsync(ct); }
    public Task RemoveFromOutboxAsync(string opId, CancellationToken ct = default)
    { Guard(); return inner.RemoveFromOutboxAsync(opId, ct); }
    public Task<long> GetCursorAsync(CancellationToken ct = default)
    { Guard(); return inner.GetCursorAsync(ct); }
    public Task SetCursorAsync(long seq, int profileVersion, CancellationToken ct = default)
    { Guard(); return inner.SetCursorAsync(seq, profileVersion, ct); }
    public Task ResyncFromAsync(long seq, IEnumerable<string>? resynced = null,
        CancellationToken ct = default)
    { Guard(); return inner.ResyncFromAsync(seq, resynced, ct); }
    public Task<HashSet<string>> GetUncoveredScopesAsync(CancellationToken ct = default)
    { Guard(); return inner.GetUncoveredScopesAsync(ct); }
    public Task MarkUncoveredAsync(IEnumerable<string> scopes, CancellationToken ct = default)
    { Guard(); return inner.MarkUncoveredAsync(scopes, ct); }
    public Task<(int Version, HashSet<string> Scopes)> GetProfileAsync(CancellationToken ct = default)
    { Guard(); return inner.GetProfileAsync(ct); }
    public Task SetProfileAsync(int version, IEnumerable<string> scopes, CancellationToken ct = default)
    { Guard(); return inner.SetProfileAsync(version, scopes, ct); }
    public Task<long?> GetContractSeqAsync(CancellationToken ct = default)
    { Guard(); return inner.GetContractSeqAsync(ct); }
    public Task SetContractSeqAsync(long seq, CancellationToken ct = default)
    { Guard(); return inner.SetContractSeqAsync(seq, ct); }
    public Task<ClientConflict> AddConflictAsync(ClientConflict conflict, CancellationToken ct = default)
    { Guard(); return inner.AddConflictAsync(conflict, ct); }
    public Task<List<ClientConflict>> GetConflictsAsync(CancellationToken ct = default)
    { Guard(); return inner.GetConflictsAsync(ct); }
    public Task<bool> ResolveConflictAsync(string opId, string outcome, string? reason,
        string? serverId, CancellationToken ct = default)
    { Guard(); return inner.ResolveConflictAsync(opId, outcome, reason, serverId, ct); }
}

/// <summary>
/// Kill injection at the transport boundary: the call may die before reaching
/// the server, or after the server committed but before the client learned the
/// result — the "response lost" case that forces idempotent retries.
/// </summary>
public sealed class FuzzTransport(ISyncTransport inner, Random rng, double killRate)
    : ISyncTransport
{
    private void Guard()
    {
        if (rng.NextDouble() < killRate) throw new FuzzKillException();
    }

    public async Task<SyncPageMessage> PullAsync(SyncPullMessage pull,
        CancellationToken ct = default)
    {
        Guard();
        var page = await inner.PullAsync(pull, ct);
        Guard(); // server advanced its cursor — the page itself is lost
        return page;
    }

    public async Task<SyncResultMessage> PushAsync(SyncPushMessage push,
        CancellationToken ct = default)
    {
        Guard();
        var result = await inner.PushAsync(push, ct);
        Guard(); // ops journaled, acks lost → client must retry idempotently
        return result;
    }
}
