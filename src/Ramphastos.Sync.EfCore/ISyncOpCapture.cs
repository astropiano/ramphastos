using System.Text.Json.Nodes;
using Ramphastos.Patch;
using Ramphastos.Sync.Core;
using Ramphastos.Sync.Protocol;

namespace Ramphastos.Sync.EfCore;

/// <summary>Tenant scope for the journal — the authority is per-tenant.</summary>
public interface ISyncTenant
{
    string Tenant { get; }
}

/// <summary>Simple ambient tenant for tests and single-tenant hosts.</summary>
public sealed record SyncTenant(string Tenant) : ISyncTenant;

/// <summary>
/// Semantic-op capture for writes the entity projections can't infer — a
/// two-sided transfer, an approval. Domain code posts annotated ops; the
/// unit-of-work boundary (SaveChanges) marks the produced entries atomic via
/// <see cref="BeginGroup"/>.
/// </summary>
public interface ISyncOpCapture
{
    /// <summary>Mark every journal row produced by the next SaveChanges in
    /// this scope with <paramref name="groupId"/> — the atomic group.</summary>
    void BeginGroup(string groupId, JsonNode? meta = null);

    /// <summary>Mark every journal row produced by the next SaveChanges with
    /// the client op's id — push idempotency rides on it.</summary>
    void BeginOp(string opId);

    /// <summary>Post a semantic journal op: an explicit diff for
    /// <paramref name="aggregate"/> written as a journal row on SaveChanges.
    /// <paramref name="scope"/> overrides the row's scope tag — leave null for
    /// the aggregate's established scope / broadcast. WARNING: for an
    /// aggregate the journal has never seen, null IS broadcast — every
    /// replica in the tenant receives the row. Hosts must derive and pass
    /// the scope on creates.</summary>
    void Post(AggregateKey aggregate, IReadOnlyList<PatchOp> diff,
        JsonNode? meta = null, string? opId = null, string? scope = null);

    /// <summary>Post a capability op (grant/revoke/profile-bump) — journaled
    /// as a capability row, always delivered ahead of data rows.</summary>
    void PostCapability(CapabilityOp op);

    /// <summary>Post a conflict-resolution marker — journaled as a resolution
    /// row on <paramref name="aggregate"/> so the losing replica's pull turns
    /// its pending op into a resolved outcome.</summary>
    void PostResolution(AggregateKey aggregate, JsonNode meta, string? scope = null);
}

/// <summary>A posted semantic op awaiting SaveChanges.</summary>
public sealed record SyncPendingOp(AggregateKey Aggregate, IReadOnlyList<PatchOp> Diff,
    JsonNode? Meta, string? OpId, string? Scope, string Kind);

/// <summary>Scoped ambient capture, drained by the SaveChanges interceptor.</summary>
public sealed class SyncOpCapture : ISyncOpCapture
{
    public string? GroupId { get; private set; }
    public string? OpId { get; private set; }
    public JsonNode? GroupMeta { get; private set; }
    /// <summary>When set, the interceptor skips ChangeTracker-derived rows —
    /// push intake journals posted op diffs only, never domain echoes.
    /// A mode flag, not per-save state — cleared by the caller, not Drain.</summary>
    public bool SuppressEntityRows { get; set; }
    public List<SyncPendingOp> Pending { get; } = [];

    public void BeginGroup(string groupId, JsonNode? meta = null)
    {
        GroupId = groupId;
        GroupMeta = meta;
    }

    public void BeginOp(string opId) => OpId = opId;

    public void Post(AggregateKey aggregate, IReadOnlyList<PatchOp> diff,
        JsonNode? meta = null, string? opId = null, string? scope = null) =>
        Pending.Add(new SyncPendingOp(aggregate, diff, meta, opId, scope, SyncJournalKind.Data));

    public void PostCapability(CapabilityOp op) =>
        Pending.Add(new SyncPendingOp(new AggregateKey($"cap/{Guid.NewGuid():N}"), [],
            System.Text.Json.JsonSerializer.SerializeToNode(op, SyncMessageSerializer.Options),
            null, op.Scope, SyncJournalKind.Capability));

    public void PostResolution(AggregateKey aggregate, JsonNode meta, string? scope = null) =>
        Pending.Add(new SyncPendingOp(aggregate, [], meta, null, scope, SyncJournalKind.Resolution));

    internal void Drain()
    {
        Pending.Clear();
        GroupId = null;
        GroupMeta = null;
        OpId = null;
    }
}
