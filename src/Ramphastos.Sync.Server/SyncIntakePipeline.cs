using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Ramphastos.Patch;
using Ramphastos.Sync.Core;
using Ramphastos.Sync.EfCore;
using Ramphastos.Sync.Protocol;

namespace Ramphastos.Sync.Server;

/// <summary>
/// Push intake: order → idempotency → divergence → validation → ledger.
/// Ops sharing a group id are one atomic unit — all acked or all conflicted.
/// Journaled rows are the accepted diffs posted through <see cref="SyncOpCapture"/>;
/// entity-capture is suppressed so domain staging never double-journals.
/// </summary>
public sealed class SyncIntakePipeline(
    SyncJournalStore store, ISyncIntakeHandler handler,
    ISyncIdentity identity, ISyncProfileProvider profiles, SyncOpCapture capture,
    ISyncContractClock? contractClock = null)
{
    private DbContext Db => store.Db;

    private sealed record Eval(PushOp Op, PatchOp[] ServerDiff, JsonNode Base,
        JsonNode Current, long CurrentSeq, PatchOp[] Diff, string? Scope);

    public async Task<SyncResultMessage> PushAsync(SyncPushMessage push, CancellationToken ct = default)
    {
        var result = new SyncResultMessage();
        var profile = await profiles.ResolveAsync(identity, 0, ct);
        var serverContractSeq = contractClock is null ? (long?)null
            : await contractClock.CurrentSeqAsync(identity.Tenant, ct);
        // The op's posted diff is the canonical journal row — domain effects the
        // handler stages must not echo as second diffs.
        capture.SuppressEntityRows = true;
        var seen = new HashSet<string>();

        try
        {
        // Distinct op ids only — a duplicate inside one message hasn't hit
        // the ledger yet and would slip the idempotency check.
        foreach (var unit in Units(push.Ops.Where(o => seen.Add(o.Id))))
        {
            var pending = new List<PushOp>();
            foreach (var op in unit)
            {
                if (await store.FindConflictAsync(identity.Tenant, op.Id, ct) is { } prior)
                    result.Conflicts.Add(ToWire(prior));
                else if (await store.OpAppliedAsync(identity.Tenant, op.Id, ct))
                    result.Acks.Add(op.Id);
                else pending.Add(op);
            }
            if (pending.Count == 0) continue;

            var settled = new List<PushOp>();
            var evals = new List<Eval>();
            var conflicts = new List<SyncConflictEntry>();

            // Divergence check — pure reads, nothing staged.
            foreach (var op in pending)
            {
                // Contract epoch: a write authored against a manifest older
                // than the server's must not merge — under additive evolution
                // its paths would apply, but the op was shaped for a contract
                // it may silently violate. Refuse, never silently corrupt.
                if (serverContractSeq is { } ss && op.ContractSeq is { } os && os < ss)
                {
                    conflicts.Add(ConflictFor(op, [],
                        $"contract-upgrade-required (client seq {os} < server {ss})",
                        op.Base, push.Device, null));
                    continue;
                }
                var serverRows = await store.DataRowsSinceAsync(identity.Tenant, op.Agg, op.Base, ct);
                var serverDiff = serverRows.SelectMany(SyncJournalStore.DeserializeDiff).ToArray();
                var maxSeq = serverRows.Count > 0 ? serverRows[^1].AggregateSeq
                    : await store.MaxAggregateSeqAsync(identity.Tenant, op.Agg, ct);

                // Delete of an aggregate the journal never saw is a no-op.
                if (maxSeq == 0 && IsWholeRemove(op.Diff)) { settled.Add(op); continue; }

                // Write-scope gate: the device may push only into scopes its
                // profile allows — default: what it can see (SyncProfile.MayWrite).
                // The scope tag lives on the aggregate's latest row — a caught-up
                // replica produces no rows since base, but the scope still holds.
                var scope = serverRows.Count > 0 ? serverRows[^1].Scope
                    : await store.LatestScopeAsync(identity.Tenant, op.Agg, ct);
                if (!profile.MayWrite(scope))
                {
                    conflicts.Add(ConflictFor(op, serverDiff,
                        $"profile has no write right for scope '{scope}'",
                        maxSeq, push.Device, scope));
                    continue;
                }

                var baseDoc = await store.ReplayAsync(identity.Tenant, op.Agg, op.Base, ct);
                var current = await store.ReplayAsync(identity.Tenant, op.Agg, ct: ct);
                var merge = serverDiff.Length == 0
                    ? new MergeResult(true, null, null)
                    : ThreeWayMerge.Merge(baseDoc, op.Diff.ToArray(), serverDiff, profile.Whitelist);
                if (merge.Auto)
                    evals.Add(new(op, serverDiff, baseDoc, current, maxSeq,
                        op.Diff.ToArray(), scope));
                else
                    conflicts.Add(ConflictFor(op, serverDiff, reason: null, maxSeq,
                        push.Device, scope));
            }

            if (conflicts.Count == 0)
                await ValidateAsync(evals, conflicts, profile, push.Device, ct);

            if (conflicts.Count > 0)
            {
                Db.ChangeTracker.Clear();
                capture.Pending.Clear();
                var already = conflicts.Select(c => c.OpId).ToHashSet();
                conflicts.AddRange(evals.Where(e => !already.Contains(e.Op.Id))
                    .Select(e => ConflictFor(e.Op, e.ServerDiff,
                        "group aborted — a sibling op conflicted or was rejected",
                        e.CurrentSeq, push.Device, e.Scope)));
                foreach (var c in conflicts)
                {
                    store.AddConflict(c);
                    result.Conflicts.Add(ToWire(c));
                }
            }
            else
            {
                if (unit.Key is string gid) capture.BeginGroup(gid);
                // The accepted row keeps the aggregate's scope tag — a null
                // scope would broadcast the write to every profile.
                foreach (var e in evals)
                    capture.Post(new AggregateKey(e.Op.Agg), e.Diff,
                        opId: e.Op.Id, scope: e.Scope);
                result.Acks.AddRange(evals.Select(e => e.Op.Id));
            }
            result.Acks.AddRange(settled.Select(o => o.Id));
            await Db.SaveChangesAsync(ct);
        }
        }
        finally
        {
            capture.SuppressEntityRows = false;
        }
        return result;
    }

    /// <summary>App validation — handlers stage domain effects; a reject aborts
    /// the unit (staged state is discarded by the caller). An accept may declare
    /// the row's scope — the channel hosts tag creates through, since a new
    /// aggregate has no journal scope to inherit and an untagged row
    /// broadcasts tenant-wide.</summary>
    private async Task ValidateAsync(List<Eval> evals, List<SyncConflictEntry> conflicts,
        SyncProfile profile, string device, CancellationToken ct)
    {
        for (var i = 0; i < evals.Count; i++)
        {
            var e = evals[i];
            var verdict = await handler.HandleAsync(new SyncIntakeRequest(
                identity.Tenant, identity.User, device, e.Op, e.Diff,
                e.Base, e.Current, Db, capture), ct);
            if (verdict is IntakeVerdict.Reject r)
            {
                conflicts.Add(ConflictFor(e.Op, e.ServerDiff, r.Reason, e.CurrentSeq,
                    device, e.Scope));
                continue;
            }
            var accept = verdict as IntakeVerdict.Accept;
            var scope = accept?.Scope ?? e.Scope;
            evals[i] = e with
            {
                Diff = accept?.EffectiveDiff?.ToArray() ?? e.Diff,
                Scope = scope,
            };
            // A verdict-tagged scope re-checks the write gate — creating into
            // a scope the profile may not write conflicts like any other push.
            if (scope != e.Scope && !profile.MayWrite(scope))
                conflicts.Add(ConflictFor(e.Op, e.ServerDiff,
                    $"profile has no write right for scope '{scope}'",
                    e.CurrentSeq, device, scope));
        }
    }

    /// <summary>Push ops → atomic units: group ids cluster; ungrouped ops stand alone.</summary>
    private static IEnumerable<IGrouping<object, PushOp>> Units(IEnumerable<PushOp> ops) =>
        ops.Select(o => (Key: (object)(o.Group ?? (object)o), Op: o))
           .GroupBy(x => x.Key, x => x.Op);

    private SyncConflictEntry ConflictFor(PushOp op, IReadOnlyList<PatchOp> serverDiff,
        string? reason, long currentSeq, string device, string? scope) => new()
        {
            Tenant = identity.Tenant,
            OpId = op.Id,
            Aggregate = op.Agg,
            Scope = scope,
            BaseSeq = op.Base,
            CurrentSeq = currentSeq,
            ClientDiff = SyncJournalStore.SerializeDiff(op.Diff),
            ServerDiff = SyncJournalStore.SerializeDiff(serverDiff),
            Reason = reason,
            Cause = reason,
            CreatedBy = $"{identity.User}@{device}",
            Created = DateTimeOffset.UtcNow,
        };

    internal static SyncConflict ToWire(SyncConflictEntry c) => new()
    {
        Op = c.OpId,
        Agg = c.Aggregate,
        Base = c.BaseSeq,
        Current = c.CurrentSeq,
        TheirDiff = System.Text.Json.JsonSerializer.Deserialize<List<PatchOp>>(c.ServerDiff,
            SyncMessageSerializer.Options),
        OurDiff = System.Text.Json.JsonSerializer.Deserialize<List<PatchOp>>(c.ClientDiff,
            SyncMessageSerializer.Options),
        Id = c.Id.ToString("N"),
        State = c.State,
        Mode = c.ResolutionMode,
        Reason = c.State == SyncConflictStates.Resolved ? c.Reason : null,
        Cause = c.Cause,
    };

    internal static bool IsWholeRemove(IReadOnlyList<PatchOp> diff) =>
        diff.Count == 1 && diff[0].Op == PatchOp.Remove && diff[0].Path is "" or "/";
}
