using System.Text.Json;
using System.Text.Json.Nodes;
using Ramphastos.Patch;
using Ramphastos.Sync.Core;
using Ramphastos.Sync.Protocol;

namespace Ramphastos.Sync.Client;

/// <summary>
/// Merged read model: the aggregate's server-known base plus every local
/// pending diff applied on top — with the paths still awaiting ack so the UI
/// can render provenance.
/// </summary>
public sealed record MergedView(
    JsonObject Doc, long BaseSeq, bool Pending,
    IReadOnlySet<PathKey> PendingPaths, string? Scope);

/// <summary>
/// The durable-sync client engine: local mutations record FIFO outbox diffs
/// and apply optimistically; pull applies capability ops before data ops and
/// advances the cursor; push drains the outbox exactly-once per op_id.
/// Path collisions between inbound ops and pending diffs — and server-side
/// conflicts — land in the conflict queue; nothing is silently dropped.
/// </summary>
public sealed class SyncClient(ISyncStore store, ISyncTransport transport)
{
    /// <summary>Device identity sent on every pull/push.</summary>
    public required string Device { get; init; }

    /// <summary>Aggregate whose journal seq is the contract epoch — e.g.
    /// "contracts-manifest/default". When set, applied pages advance the
    /// store's contract seq to this replica's BaseSeq: pulls then advertise
    /// the epoch (stale clients get snapshots, not newer diffs) and pushes
    /// carry it (stale-epoch writes are refused at intake). Null = the
    /// client doesn't participate in contract epochs.</summary>
    public string? ContractManifest { get; init; }

    /// <summary>Scopes owed a repair replay — set on apply failure, sent as
    /// resync requests on the next pull. In-memory intent; the durable part
    /// is the store's uncovered flag.</summary>
    private readonly HashSet<string> _repairScopes = [];
    /// <summary>An unscoped op failed — only a full rewind can rebuild.</summary>
    private bool _repairAll;

    /// <summary>Consecutive drain pages without cursor progress before the
    /// pull fails — bounds any resync ping-pong or stuck-page loop.</summary>
    private const int MaxPullStalls = 4;
    /// <summary>Repair attempts per op before it is terminal — past the bound
    /// the op is skipped on replay; the replica stays flagged for review.</summary>
    private const int MaxRepairAttempts = 3;

    /// <summary>Base + pending view of one aggregate.</summary>
    public async Task<MergedView> GetAsync(AggregateKey aggregate, CancellationToken ct = default)
    {
        var replica = await store.GetReplicaAsync(aggregate.Value, ct);
        var pending = await PendingForAsync(aggregate.Value, ct);
        var doc = ReplicaDoc(replica);
        var touched = new HashSet<PathKey>();
        foreach (var op in pending)
        {
            var ops = Deserialize(op.Diff);
            foreach (var o in ops) JsonPatchApplier.Apply(doc, o);
            touched.UnionWith(DiffIntersection.Touched(ops));
        }
        return new(doc, replica?.BaseSeq ?? 0, pending.Count > 0, touched, replica?.Scope);
    }

    /// <summary>Merged views of every replica on this store.</summary>
    public async Task<List<MergedView>> GetAllAsync(CancellationToken ct = default)
    {
        // Replicas plus outbox-only aggregates — a locally created doc
        // exists as pending ops before its first replica base exists.
        var aggregates = (await store.GetReplicasAsync(ct))
            .Select(r => r.Aggregate)
            .Union((await store.OutboxAsync(ct)).Select(o => o.Aggregate));
        var views = new List<MergedView>();
        foreach (var agg in aggregates)
            views.Add(await GetAsync(new AggregateKey(agg), ct));
        return views;
    }

    /// <summary>
    /// Local write: <paramref name="mutate"/> receives the merged document and
    /// returns the desired state (or null for no-op). The net diff is queued —
    /// the merged view shows it immediately with pending markers.
    /// </summary>
    public async Task<ClientOutboxOp?> MutateAsync(AggregateKey aggregate,
        Func<JsonObject, JsonNode?> mutate, string? groupId = null,
        CancellationToken ct = default)
    {
        var view = await GetAsync(aggregate, ct);
        var after = mutate((JsonObject)view.Doc.DeepClone());
        if (after is null) return null;
        var diff = JsonDiffer.Diff(view.Doc, after);
        if (diff.Length == 0) return null;
        var op = new ClientOutboxOp
        {
            OpId = $"c-{Guid.NewGuid():N}",
            Aggregate = aggregate.Value,
            BaseSeq = view.BaseSeq,
            GroupId = groupId,
            Diff = Serialize(diff),
        };
        return await store.EnqueueAsync(op, ct);
    }

    /// <summary>
    /// Pull one page and apply it: capability ops first (grant/revoke/
    /// profile-bump/resync — revoke purges, resync repairs), then data ops
    /// onto replica bases. Inbound diffs colliding with pending local ops
    /// move those ops to the conflict queue. <paramref name="resync"/> asks
    /// the server for those scopes' replay floors (repair requests).
    /// </summary>
    public async Task<SyncPageMessage> PullAsync(
        IEnumerable<string>? resync = null, CancellationToken ct = default)
    {
        var (version, _) = await store.GetProfileAsync(ct);
        var page = await transport.PullAsync(new SyncPullMessage
        {
            Device = Device,
            Profile = version,
            Cursor = await store.GetCursorAsync(ct),
            Resync = resync?.ToList(),
            ContractSeq = await store.GetContractSeqAsync(ct),
        }, ct);
        await ApplyPageAsync(page, ct);
        return page;
    }

    /// <summary>Pull until the journal is drained — a resyncing scope rewinds
    /// the cursor below the page just delivered, so "last page" alone is not
    /// the convergence test. Then run bounded repair rounds: held scopes
    /// still flagged uncovered owe a replay (apply-failure repair).</summary>
    public async Task PullAllAsync(CancellationToken ct = default)
    {
        await PullUntilDrained(null, ct);
        const int maxRepairRounds = 3;
        for (var round = 0; round < maxRepairRounds; round++)
        {
            var (_, scopes) = await store.GetProfileAsync(ct);
            var owed = scopes.Intersect(await store.GetUncoveredScopesAsync(ct))
                .Union(_repairScopes).ToList();
            if (owed.Count == 0 && !_repairAll) return;
            _repairScopes.Clear();
            if (_repairAll)
            {
                _repairAll = false;
                // Unscoped failure — replay everything; every flag is
                // covered by the from-zero replay.
                await store.ResyncFromAsync(0,
                    await store.GetUncoveredScopesAsync(ct), ct);
            }
            await PullUntilDrained(owed, ct);
        }
    }

    /// <summary>Explicit repair of one scope — mark it uncovered and request
    /// its replay floor; the whole scope history replays below the cursor,
    /// rebuilding corrupt replicas. The legacy client's resync-request analog.</summary>
    public async Task ResyncScopeAsync(string scope, CancellationToken ct = default)
    {
        // Replicas in the scope replay from their root adds — their
        // BaseSeqs vouch only for ops applied to healthy docs.
        foreach (var r in (await store.GetReplicasAsync(ct))
            .Where(r => r.Scope == scope && r.BaseSeq != 0))
        {
            r.BaseSeq = 0;
            await store.PutReplicaAsync(r, ct);
        }
        await store.MarkUncoveredAsync([scope], ct);
        await PullUntilDrained([scope], ct);
    }

    private async Task PullUntilDrained(IEnumerable<string>? resync,
        CancellationToken ct)
    {
        // Repair resyncs ride the FIRST pull only — the server re-emits the
        // floor on every request carrying pull.Resync, so re-sending rewinds
        // the cursor into a ping-pong. Crash-in-between stays covered: the
        // uncovered flag re-fires the repair on the next PullAllAsync round.
        var first = true;
        // Progress = the cursor's high-water mark. A resync rewind can drop
        // the cursor below the delivered page, so neither page.Last nor
        // cursor<page.To bounds the loop — a run of non-advancing pages is
        // the real stall signal; bound it instead of spinning to timeout.
        var highWater = -1L;
        var stalls = 0;
        SyncPageMessage page;
        long cursor;
        do
        {
            page = await PullAsync(first ? resync : null, ct);
            first = false;
            cursor = await store.GetCursorAsync(ct);
            if (cursor > highWater) { highWater = cursor; stalls = 0; }
            else if (++stalls >= MaxPullStalls)
                throw new SyncPullStuckException(
                    $"pull made no progress for {stalls} pages — cursor {cursor}, last page to {page.To}");
        }
        while (!page.Last || cursor < page.To);
    }

    /// <summary>
    /// Drain the outbox in FIFO order — exactly-once per op_id. Acks dequeue;
    /// conflicts move to the queue with both diffs verbatim.
    /// </summary>
    public async Task<SyncResultMessage> PushAsync(CancellationToken ct = default)
    {
        var outbox = await store.OutboxAsync(ct);
        if (outbox.Count == 0) return new SyncResultMessage();
        var contractSeq = await store.GetContractSeqAsync(ct);
        var result = await transport.PushAsync(new SyncPushMessage
        {
            Device = Device,
            Ops = outbox.Select(o => new PushOp
            {
                Id = o.OpId,
                Agg = o.Aggregate,
                Base = o.BaseSeq,
                Group = o.GroupId,
                Diff = [.. Deserialize(o.Diff)],
                ContractSeq = contractSeq,
            }).ToList(),
        }, ct);

        foreach (var ack in result.Acks)
            await store.RemoveFromOutboxAsync(ack, ct);
        foreach (var c in result.Conflicts)
        {
            if (c.State == ClientConflictStates.Resolved)
            {
                // Re-push of an already-resolved op returns the resolution
                // pointer — fold it into the queued entry, never re-queue.
                await store.ResolveConflictAsync(c.Op, c.Mode ?? "?", c.Reason, c.Id, ct);
            }
            else
            {
                await store.AddConflictAsync(new ClientConflict
                {
                    OpId = c.Op,
                    Aggregate = c.Agg,
                    ClientDiff = Serialize(c.OurDiff ?? []),
                    ServerDiff = Serialize(c.TheirDiff ?? []),
                    State = ClientConflictStates.Conflicted,
                    ServerId = c.Id,
                    // Open records carry the creation cause on the wire —
                    // "no write right for scope X" vs. real divergence.
                    Reason = c.Reason ?? c.Cause,
                }, ct);
            }
            await store.RemoveFromOutboxAsync(c.Op, ct);
        }
        return result;
    }

    /// <summary>Push pending work, then pull to converge.</summary>
    public async Task SyncAsync(CancellationToken ct = default)
    {
        await PushAsync(ct);
        await PullAllAsync(ct);
    }

    /// <summary>The client-visible conflict queue.</summary>
    public Task<List<ClientConflict>> ConflictsAsync(CancellationToken ct = default) =>
        store.GetConflictsAsync(ct);

    private async Task ApplyPageAsync(SyncPageMessage page, CancellationToken ct)
    {
        var dropped = new HashSet<string>();
        var resync = new Dictionary<string, long>();
        // The durable position this pull ran from — resync floors compare
        // against it (coverage check, not scope-set transition).
        var cursor = await store.GetCursorAsync(ct);
        // Scopes owed a resync — floor < cursor alone can't distinguish
        // held-and-covered from held-but-purged; the durable flag can.
        var uncovered = await store.GetUncoveredScopesAsync(ct);
        foreach (var cap in page.Capability)
            await ApplyCapabilityAsync(cap, dropped, resync, uncovered, cursor, ct);

        // A scope rewinding below this page's window re-delivers its rows from
        // the root add — mid-history diffs in the page would apply onto a
        // purged (or never-seen) base and corrupt it.
        var rewinding = resync.Where(kv => kv.Value < page.From)
            .Select(kv => kv.Key).ToHashSet();
        // Ops past the repair bound are terminal — skip them so the pull
        // completes; the divergent replica stays flagged by its
        // repair-failed row instead of re-triggering repair forever.
        var poisoned = (await store.GetConflictsAsync(ct))
            .Where(c => c.State == ClientConflictStates.RepairFailed
                && c.OpSeq is not null && c.Attempts > MaxRepairAttempts)
            .Select(c => (c.Aggregate, c.OpSeq!.Value)).ToHashSet();
        // Contract epoch gate: a diff stamped newer than the manifest we
        // understand is not safely applicable — refuse loudly instead of
        // mis-applying paths against a shape we don't know. A conforming
        // server never sends one (it restamps as a snapshot); a non-
        // conforming one fails the pull with an upgrade-visible error.
        var contractSeq = await store.GetContractSeqAsync(ct);
        // Apply failure (corrupt replica base): queue a repair — the scope is
        // marked uncovered durably and its remaining ops this page are
        // skipped; the repair pass replays it from the scope floor.
        var failedScopes = new HashSet<string>();
        var failedAggs = new HashSet<string>();
        foreach (var op in page.Ops)
        {
            if (op.Scope is { } scope && (dropped.Contains(scope)
                    || rewinding.Contains(scope) || failedScopes.Contains(scope)))
                continue;
            if (op.Scope is null && failedAggs.Contains(op.Agg)) continue;
            if (poisoned.Contains((op.Agg, op.Seq))) continue;
            if (contractSeq is { } mine && op.ContractSeq is { } stamped
                && stamped > mine && op.Agg != ContractManifest)
                throw new ContractEpochException(op.Agg, stamped, mine);
            try
            {
                await ApplyDataOpAsync(op, ct);
                // A manifest row is exempt from the gate — it IS the epoch
                // definition, and rows written after its bump arrive stamped
                // at the new epoch in this very page. Advancing mid-page is
                // also crash-safe: an abort re-delivers the manifest (deduped
                // by BaseSeq) and the persisted epoch is already correct.
                if (op.Agg == ContractManifest && op.Seq > (contractSeq ?? 0))
                {
                    contractSeq = op.Seq;
                    await store.SetContractSeqAsync(op.Seq, ct);
                }
            }
            catch (ReplicaApplyException e)
            {
                if (await RequestRepairAsync(e.Op, e, ct) is { Repair: true } verdict
                    && verdict.Scope is { } failed)
                {
                    failedScopes.Add(failed);
                    uncovered.Add(failed);
                }
                else failedAggs.Add(e.Op.Agg);
            }
        }
        // Cursor commit: regress to the resync floor FIRST, then advance —
        // a kill between the two store writes must leave the cursor at (or
        // below) the floor so redelivery replays the skipped rows. Committing
        // page.To first would strand the skipped mid-history rows above the
        // cursor for good. SetCursorAsync only advances, so the floor sticks.
        var floor = rewinding.Count > 0 ? rewinding.Min(s => resync[s]) : page.To;
        // Clear the resynced scopes' uncovered flags in the rewind commit —
        // coverage is then guaranteed by the cursor position alone.
        await store.ResyncFromAsync(floor, resync.Keys, ct);
        await store.SetCursorAsync(floor, page.Profile, ct);
    }

    private async Task ApplyCapabilityAsync(CapabilityOp cap,
        HashSet<string> dropped, Dictionary<string, long> resync,
        HashSet<string> uncovered, long cursor, CancellationToken ct)
    {
        var (version, scopes) = await store.GetProfileAsync(ct);
        switch (cap.Op)
        {
            case CapabilityOpKind.ProfileBump:
                var bumped = cap.Meta?["scopes"]?.AsArray()
                    .Select(n => n!.GetValue<string>()).ToList() ?? [];
                // Resync on missing coverage only: the bump's resync map
                // carries floors for EVERY held scope with history — firing
                // on floor < cursor alone rewinds all of them on each profile
                // change (a bandwidth regression this layer exists to avoid).
                // Fire iff the scope is new OR durably uncovered — a kill
                // between the profile write and the rewind leaves exactly the
                // latter state, so redelivery still re-fires.
                var owed = bumped.Where(scope =>
                        ResyncPoint(cap.Meta, scope) is { } from && from < cursor
                        && (!scopes.Contains(scope) || uncovered.Contains(scope)))
                    .ToList();
                foreach (var scope in owed)
                    resync[scope] = ResyncPoint(cap.Meta, scope)!.Value;
                // Mark uncovered BEFORE the profile write — a kill between the
                // two leaves the flag set so redelivery re-fires the resync.
                if (owed.Count > 0)
                {
                    await store.MarkUncoveredAsync(owed, ct);
                    uncovered.UnionWith(owed);
                }
                var removed = scopes.Where(s => !bumped.Contains(s)).ToList();
                await store.SetProfileAsync(
                    cap.Meta?["version"]?.GetValue<int>() ?? version, bumped, ct);
                // A scope the bump drops is a revoke by another door — same purge.
                foreach (var scope in removed)
                {
                    dropped.Add(scope);
                    await PurgeScopeAsync(scope, uncovered, ct);
                }
                break;
            case CapabilityOpKind.Grant:
                // The scope-set update stays transition-scoped — a
                // re-delivered grant is a no-op. The resync triggers on
                // missing coverage: from_seq means "you must hold this
                // scope's history from here" — rewind iff the scope is new
                // (never held) or still flagged uncovered from a resync
                // decision whose rewind never committed.
                var isNew = scopes.Add(cap.Scope);
                if (cap.Meta?["from_seq"]?.GetValue<long>() is { } floor && floor < cursor
                    && (isNew || uncovered.Contains(cap.Scope)))
                {
                    resync[cap.Scope] = floor;
                    await store.MarkUncoveredAsync([cap.Scope], ct);
                    uncovered.Add(cap.Scope);
                }
                if (isNew)
                    await store.SetProfileAsync(version, scopes, ct);
                break;
            case CapabilityOpKind.Revoke:
                scopes.Remove(cap.Scope);
                await store.SetProfileAsync(version, scopes, ct);
                dropped.Add(cap.Scope);
                await PurgeScopeAsync(cap.Scope, uncovered, ct);
                break;
            case CapabilityOpKind.Resync:
                // Server answer to a repair request: from_seq is the scope's
                // replay floor. Below the cursor → rewind and replay; at or
                // above → coverage is already inbound — clear the flag.
                if (cap.Meta?["from_seq"]?.GetValue<long>() is { } repairFloor)
                {
                    if (repairFloor < cursor)
                    {
                        resync[cap.Scope] = repairFloor;
                    }
                    else if (uncovered.Remove(cap.Scope))
                    {
                        await store.ResyncFromAsync(cursor, [cap.Scope], ct);
                    }
                }
                break;
        }
    }

    private static long? ResyncPoint(JsonNode? meta, string scope) =>
        meta?["resync"] is JsonObject m && m.TryGetPropertyValue(scope, out var seq)
            ? seq!.GetValue<long>() : null;

    /// <summary>Revoke → purge: drop every replica in the scope and move its
    /// pending ops to the conflict queue — never silently dropped. The scope
    /// is marked uncovered: a later re-grant owes it a resync.</summary>
    private async Task PurgeScopeAsync(string scope, HashSet<string> uncovered,
        CancellationToken ct)
    {
        await store.MarkUncoveredAsync([scope], ct);
        uncovered.Add(scope);
        var purged = (await store.GetReplicasAsync(ct))
            .Where(r => r.Scope == scope).Select(r => r.Aggregate).ToHashSet();
        foreach (var aggregate in purged)
            await store.DeleteReplicaAsync(aggregate, ct);
        foreach (var op in (await store.OutboxAsync(ct)).Where(o => purged.Contains(o.Aggregate)))
        {
            await store.AddConflictAsync(new ClientConflict
            {
                OpId = op.OpId,
                Aggregate = op.Aggregate,
                ClientDiff = op.Diff,
                State = ClientConflictStates.Revoked,
                Reason = $"scope '{scope}' revoked",
            }, ct);
            await store.RemoveFromOutboxAsync(op.OpId, ct);
        }
    }

    private async Task ApplyDataOpAsync(PageOp op, CancellationToken ct)
    {
        var replica = await store.GetReplicaAsync(op.Agg, ct);
        // Idempotent delivery: a kill mid-page leaves applied ops under an
        // unadvanced cursor — re-delivered ops must not re-apply (a second
        // remove of the same member would throw, a second add would corrupt)
        // nor doom pending ops via the collision check.
        if (replica is not null && op.Seq <= replica.BaseSeq) return;

        // Resolution marker: the losing op's queued conflict gets its outcome.
        if (op.Resolution is { } res)
        {
            await store.ResolveConflictAsync(res.Op, res.Mode, res.Reason, res.Conflict, ct);
            if (op.Diff.Count == 0) return;
        }

        // Pre-detect: pending local ops colliding with the inbound diff are
        // doomed — queue them now rather than spending a push round-trip.
        foreach (var pending in await PendingForAsync(op.Agg, ct))
        {
            if (!DiffIntersection.Overlaps(Deserialize(pending.Diff), op.Diff))
                continue;
            await store.AddConflictAsync(new ClientConflict
            {
                OpId = pending.OpId,
                Aggregate = pending.Aggregate,
                ClientDiff = pending.Diff,
                ServerDiff = Serialize(op.Diff),
                State = ClientConflictStates.InboundCollision,
            }, ct);
            await store.RemoveFromOutboxAsync(pending.OpId, ct);
        }

        if (op.Diff is [{ Op: PatchOp.Remove, Path: "" or "/" }])
        {
            await store.DeleteReplicaAsync(op.Agg, ct);
            return;
        }

        replica ??= new ClientReplica { Aggregate = op.Agg, Doc = "{}" };
        JsonObject? doc;
        try
        {
            doc = JsonNode.Parse(replica.Doc) as JsonObject;
            foreach (var o in op.Diff)
            {
                // A root add/replace discards the base outright — never
                // consults it, which is what lets a repair replay rebuild a
                // corrupt (or wrong-typed) replica. A member op with no
                // object base is the poison-delta case: repair replays the
                // scope from its floor.
                if (o.Op is PatchOp.Add or PatchOp.Replace && o.Path is "" or "/"
                    && o.Value is JsonObject root)
                    doc = (JsonObject)root.DeepClone();
                else
                    JsonPatchApplier.Apply(
                        doc ?? throw new JsonPatchApplier.JsonPatchException(o.Path), o);
            }
        }
        // Only the in-memory apply is inside the try — store faults (a dead
        // store, a fuzz kill) propagate instead of faking corruption.
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new ReplicaApplyException(op, e);
        }
        if (doc is not null) replica.Doc = doc.ToJsonString();
        replica.BaseSeq = op.Seq;
        replica.Scope = op.Scope;
        await store.PutReplicaAsync(replica, ct);
    }

    /// <summary>Distinguishes an in-memory patch-apply failure (poison op on
    /// a corrupt base) from store faults — only the former triggers repair.</summary>
    private sealed class ReplicaApplyException(PageOp op, Exception inner)
        : Exception($"apply failed for {op.Agg}@{op.Seq}: {inner.Message}", inner)
    {
        public PageOp Op { get; } = op;
    }

    /// <summary>Poison-op repair (the legacy client's resync-on-apply-failure):
    /// the aggregate's BaseSeq is reset so its replayed history re-applies
    /// from the root add, its scope is durably flagged uncovered + queued as
    /// a repair pull, and the failure lands in the conflict queue. Past
    /// <see cref="MaxRepairAttempts"/> the op is terminal: repair stops, the
    /// scope's uncovered flag clears (a permanently-broken op must not hold
    /// the scope hostage — the replica stays flagged for review), and the
    /// page loop skips the aggregate. Returns (repair, scope) — scope null
    /// means a full rewind is owed; Repair false means terminal.</summary>
    private async Task<(bool Repair, string? Scope)> RequestRepairAsync(
        PageOp op, Exception e, CancellationToken ct)
    {
        var conflict = await store.AddConflictAsync(new ClientConflict
        {
            OpId = $"repair-{op.Agg}-{op.Seq}",
            Aggregate = op.Agg,
            OpSeq = op.Seq,
            ClientDiff = Serialize(op.Diff),
            State = ClientConflictStates.RepairFailed,
            Reason = e.Message,
        }, ct);
        if (conflict.Attempts > MaxRepairAttempts)
        {
            var done = op.Scope ?? (await store.GetReplicaAsync(op.Agg, ct))?.Scope;
            if (done is not null)
                await store.ResyncFromAsync(
                    await store.GetCursorAsync(ct), [done], ct);
            return (false, null);
        }
        var replica = await store.GetReplicaAsync(op.Agg, ct);
        var repairScope = op.Scope ?? replica?.Scope;
        // The replica's BaseSeq vouches only for ops applied to a healthy
        // doc — reset it so the replay re-applies this aggregate's history.
        if (replica is not null && replica.BaseSeq != 0)
        {
            replica.BaseSeq = 0;
            await store.PutReplicaAsync(replica, ct);
        }
        if (repairScope is null) _repairAll = true;
        else
        {
            await store.MarkUncoveredAsync([repairScope], ct);
            _repairScopes.Add(repairScope);
        }
        return (true, repairScope);
    }

    private async Task<List<ClientOutboxOp>> PendingForAsync(string aggregate, CancellationToken ct) =>
        (await store.OutboxAsync(ct)).Where(o => o.Aggregate == aggregate).ToList();

    private static JsonObject ReplicaDoc(ClientReplica? replica) =>
        replica is null ? [] : (JsonObject)JsonNode.Parse(replica.Doc)!;

    private static PatchOp[] Deserialize(string diff) =>
        JsonSerializer.Deserialize<PatchOp[]>(diff, SyncMessageSerializer.Options)!;

    private static string Serialize(IReadOnlyList<PatchOp> ops) =>
        JsonSerializer.Serialize(ops, SyncMessageSerializer.Options);
}

/// <summary>Pull made no forward progress for several consecutive pages —
/// a resync ping-pong or stuck-page loop fails fast instead of spinning
/// until the transport times out.</summary>
public sealed class SyncPullStuckException(string message) : Exception(message);

/// <summary>An inbound diff is stamped at a contract epoch newer than the
/// manifest this client understands — the replica must upgrade (or resync
/// against a conforming server) instead of applying paths against an
/// unknown document shape.</summary>
public sealed class ContractEpochException(string aggregate, long stamped, long known)
    : Exception($"{aggregate}: diff stamped at contract seq {stamped} — "
        + $"this replica's manifest is at {known}; upgrade required")
{
    public string Aggregate { get; } = aggregate;
    public long Stamped { get; } = stamped;
    public long Known { get; } = known;
}
