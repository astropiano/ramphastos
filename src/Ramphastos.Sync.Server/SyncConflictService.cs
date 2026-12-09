using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Ramphastos.Patch;
using Ramphastos.Sync.Core;
using Ramphastos.Sync.EfCore;
using Ramphastos.Sync.Protocol;

namespace Ramphastos.Sync.Server;

/// <summary>Host hook: may this identity resolve conflicts on this record's scope?</summary>
public interface ISyncResolvePolicy
{
    Task<bool> CanResolveAsync(ISyncIdentity identity, SyncConflictEntry conflict,
        CancellationToken ct);
}

/// <summary>Default: anyone with the profile may resolve — hosts override for real rights.</summary>
public sealed class AllowSyncResolutions : ISyncResolvePolicy
{
    public Task<bool> CanResolveAsync(ISyncIdentity identity, SyncConflictEntry conflict,
        CancellationToken ct) => Task.FromResult(true);
}

/// <summary>Lifecycle violation on a conflict record — endpoints map to HTTP.</summary>
public sealed class SyncConflictException(string code, string message) : Exception(message)
{
    /// <summary>not-found | bad-request | forbidden | conflict-state</summary>
    public string Code { get; } = code;
}

/// <summary>The three-pane view behind <c>GET /sync/conflicts/{id}</c>.</summary>
public sealed record SyncConflictView(SyncConflictEntry Record,
    JsonObject Base, JsonObject Ours, JsonObject Theirs);

/// <summary>
/// HITL conflict lifecycle: open → claimed → resolved (+release back to open).
/// Resolution rides the journal — the applied effect (ours/merge) is a normal
/// data row re-validated through <see cref="ISyncIntakeHandler"/>, and a
/// resolution marker row tells the losing replica its pending op's outcome.
/// Everything the resolve does lands in one SaveChanges.
/// </summary>
public sealed class SyncConflictService(
    SyncJournalStore store, ISyncIdentity identity, ISyncProfileProvider profiles,
    ISyncResolvePolicy policy, ISyncIntakeHandler handler, SyncOpCapture capture)
{
    private DbContext Db => store.Db;

    public async Task<List<SyncConflictEntry>> ListAsync(string? state = null,
        string? aggregate = null, string? assignee = null, CancellationToken ct = default) =>
        [.. (await store.Conflicts
            .Where(c => c.Tenant == identity.Tenant)
            .Where(c => state == null || c.State == state)
            .Where(c => aggregate == null || c.Aggregate == aggregate)
            .Where(c => assignee == null || c.ClaimedBy == assignee)
            .ToListAsync(ct)).OrderByDescending(c => c.Created)];

    /// <summary>Record plus the three-pane docs: base | ours (client) | theirs (server).</summary>
    public async Task<SyncConflictView> GetAsync(Guid id, CancellationToken ct = default)
    {
        var c = await LoadAsync(id, ct);
        var @base = await store.ReplayAsync(identity.Tenant, c.Aggregate, c.BaseSeq, ct);
        var theirs = await store.ReplayAsync(identity.Tenant, c.Aggregate, c.CurrentSeq, ct);
        var ours = (JsonObject)@base.DeepClone();
        foreach (var op in Deserialize(c.ClientDiff)) JsonPatchApplier.Apply(ours, op);
        return new(c, @base, ours, theirs);
    }

    /// <summary>open → claimed by the current user.</summary>
    public async Task<SyncConflictEntry> ClaimAsync(Guid id, CancellationToken ct = default)
    {
        var c = await LoadAsync(id, ct);
        if (c.State == SyncConflictStates.Claimed && c.ClaimedBy == identity.User) return c;
        if (c.State != SyncConflictStates.Open)
            throw new SyncConflictException("conflict-state",
                $"conflict is '{c.State}'{(c.ClaimedBy is null ? "" : $" by {c.ClaimedBy}")}");
        c.State = SyncConflictStates.Claimed;
        c.ClaimedBy = identity.User;
        Append(c, SyncConflictStates.Claimed);
        await Db.SaveChangesAsync(ct);
        return c;
    }

    /// <summary>claimed → open; only the claimant (or a forced release) may drop it.</summary>
    public async Task<SyncConflictEntry> ReleaseAsync(Guid id, CancellationToken ct = default)
    {
        var c = await LoadAsync(id, ct);
        if (c.State != SyncConflictStates.Claimed)
            throw new SyncConflictException("conflict-state", $"conflict is '{c.State}'");
        if (c.ClaimedBy != identity.User)
            throw new SyncConflictException("forbidden",
                $"claimed by {c.ClaimedBy}");
        c.State = SyncConflictStates.Open;
        c.ClaimedBy = null;
        Append(c, SyncConflictStates.Open, "released");
        await Db.SaveChangesAsync(ct);
        return c;
    }

    /// <summary>
    /// open|claimed → resolved. The reason is mandatory. The applied effect is
    /// re-validated through intake and journaled as a data row; the resolution
    /// marker row rides the same save so the losing client's pull transitions
    /// its queued op to resolved{outcome, reason}.
    /// </summary>
    public async Task<SyncConflictEntry> ResolveAsync(Guid id, string mode,
        IReadOnlyList<PatchOp>? mergedDiff, string? reason, CancellationToken ct = default)
    {
        var c = await LoadAsync(id, ct);
        if (string.IsNullOrWhiteSpace(reason))
            throw new SyncConflictException("bad-request", "resolution reason is mandatory");
        if (c.State == SyncConflictStates.Resolved)
            return c; // idempotent — resolving twice returns the record
        if (c.State != SyncConflictStates.Open &&
            !(c.State == SyncConflictStates.Claimed && c.ClaimedBy == identity.User))
            throw new SyncConflictException("conflict-state", $"conflict is '{c.State}'");
        if (!await policy.CanResolveAsync(identity, c, ct))
            throw new SyncConflictException("forbidden", "conflict-resolve right required");

        var effect = mode switch
        {
            SyncResolutionMode.Theirs => [],
            SyncResolutionMode.Ours => Deserialize(c.ClientDiff),
            SyncResolutionMode.Merge => mergedDiff?.ToArray()
                ?? throw new SyncConflictException("bad-request",
                    "mode 'merge' requires mergedDiff"),
            _ => throw new SyncConflictException("bad-request", $"unknown mode '{mode}'"),
        };

        capture.SuppressEntityRows = true;
        try
        {
            if (effect.Length > 0)
            {
                // The resolved diff rides the normal intake path: re-validated,
                // its domain effect staged, never bypassed.
                var op = new PushOp
                {
                    Id = $"resolve:{c.Id:N}", Agg = c.Aggregate,
                    Base = await store.MaxAggregateSeqAsync(identity.Tenant, c.Aggregate, ct),
                    Diff = [.. effect],
                };
                var verdict = await handler.HandleAsync(new SyncIntakeRequest(
                    identity.Tenant, identity.User, "resolve", op, effect,
                    await store.ReplayAsync(identity.Tenant, c.Aggregate, c.BaseSeq, ct),
                    await store.ReplayAsync(identity.Tenant, c.Aggregate, ct: ct),
                    Db, capture), ct);
                if (verdict is IntakeVerdict.Reject r)
                    throw new SyncConflictException("bad-request",
                        $"resolution rejected by intake: {r.Reason}");
                capture.Post(new AggregateKey(c.Aggregate),
                    (verdict as IntakeVerdict.Accept)?.EffectiveDiff ?? effect,
                    opId: op.Id);
            }
            capture.PostResolution(new AggregateKey(c.Aggregate), new JsonObject
            {
                ["conflict"] = c.Id.ToString("N"), ["op"] = c.OpId,
                ["mode"] = mode, ["reason"] = reason,
                ["by"] = identity.User,
            }, c.Scope);
        }
        finally { capture.SuppressEntityRows = false; }

        c.State = SyncConflictStates.Resolved;
        c.ResolutionMode = mode;
        c.ResolutionDiff = mode == SyncResolutionMode.Merge
            ? SyncJournalStore.SerializeDiff(effect) : null;
        c.Reason = reason;
        c.ResolvedBy = identity.User;
        c.ResolvedAt = DateTimeOffset.UtcNow;
        Append(c, SyncConflictStates.Resolved, $"{mode}: {reason}");
        await Db.SaveChangesAsync(ct);
        return c;
    }

    private async Task<SyncConflictEntry> LoadAsync(Guid id, CancellationToken ct) =>
        await store.Conflicts.FirstOrDefaultAsync(
            c => c.Tenant == identity.Tenant && c.Id == id, ct)
        ?? throw new SyncConflictException("not-found", $"conflict {id:N} not found");

    private void Append(SyncConflictEntry c, string state, string? note = null)
    {
        var history = JsonSerializer.Deserialize<List<SyncConflictEvent>>(
            c.History, SyncMessageSerializer.Options) ?? [];
        history.Add(new(state, identity.User, DateTimeOffset.UtcNow, note));
        c.History = JsonSerializer.Serialize(history, SyncMessageSerializer.Options);
    }

    private static PatchOp[] Deserialize(string diff) =>
        JsonSerializer.Deserialize<PatchOp[]>(diff, SyncMessageSerializer.Options)!;
}
