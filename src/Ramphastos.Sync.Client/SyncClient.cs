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
        var views = new List<MergedView>();
        foreach (var r in await store.GetReplicasAsync(ct))
            views.Add(await GetAsync(new AggregateKey(r.Aggregate), ct));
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
    /// profile-bump — revoke purges), then data ops onto replica bases.
    /// Inbound diffs colliding with pending local ops move those ops to the
    /// conflict queue. Loop until <c>Last</c> to drain the journal.
    /// </summary>
    public async Task<SyncPageMessage> PullAsync(CancellationToken ct = default)
    {
        var (version, _) = await store.GetProfileAsync(ct);
        var page = await transport.PullAsync(new SyncPullMessage
        {
            Device = Device,
            Profile = version,
            Cursor = await store.GetCursorAsync(ct),
        }, ct);
        await ApplyPageAsync(page, ct);
        return page;
    }

    /// <summary>Pull until the journal is drained — a resyncing scope rewinds
    /// the cursor below the page just delivered, so "last page" alone is not
    /// the convergence test.</summary>
    public async Task PullAllAsync(CancellationToken ct = default)
    {
        SyncPageMessage page;
        do
        {
            page = await PullAsync(ct);
        }
        while (!page.Last || await store.GetCursorAsync(ct) < page.To);
    }

    /// <summary>
    /// Drain the outbox in FIFO order — exactly-once per op_id. Acks dequeue;
    /// conflicts move to the queue with both diffs verbatim.
    /// </summary>
    public async Task<SyncResultMessage> PushAsync(CancellationToken ct = default)
    {
        var outbox = await store.OutboxAsync(ct);
        if (outbox.Count == 0) return new SyncResultMessage();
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
        foreach (var op in page.Ops)
        {
            if (op.Scope is { } scope && (dropped.Contains(scope) || rewinding.Contains(scope)))
                continue;
            await ApplyDataOpAsync(op, ct);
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
        var doc = (JsonObject)JsonNode.Parse(replica.Doc)!;
        foreach (var o in op.Diff) JsonPatchApplier.Apply(doc, o);
        replica.Doc = doc.ToJsonString();
        replica.BaseSeq = op.Seq;
        replica.Scope = op.Scope;
        await store.PutReplicaAsync(replica, ct);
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
