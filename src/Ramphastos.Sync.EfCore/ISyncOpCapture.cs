using System.Text.Json.Nodes;
using Ramphastos.Patch;
using Ramphastos.Sync.Core;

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

    /// <summary>Post a semantic journal op: an explicit diff for
    /// <paramref name="aggregate"/> written as a journal row on SaveChanges.</summary>
    void Post(AggregateKey aggregate, IReadOnlyList<PatchOp> diff,
        JsonNode? meta = null, string? opId = null);
}

/// <summary>A posted semantic op awaiting SaveChanges.</summary>
public sealed record SyncPendingOp(AggregateKey Aggregate, IReadOnlyList<PatchOp> Diff,
    JsonNode? Meta, string? OpId);

/// <summary>Scoped ambient capture, drained by the SaveChanges interceptor.</summary>
public sealed class SyncOpCapture : ISyncOpCapture
{
    public string? GroupId { get; private set; }
    public JsonNode? GroupMeta { get; private set; }
    public List<SyncPendingOp> Pending { get; } = [];

    public void BeginGroup(string groupId, JsonNode? meta = null)
    {
        GroupId = groupId;
        GroupMeta = meta;
    }

    public void Post(AggregateKey aggregate, IReadOnlyList<PatchOp> diff,
        JsonNode? meta = null, string? opId = null) =>
        Pending.Add(new SyncPendingOp(aggregate, diff, meta, opId));

    internal void Drain()
    {
        Pending.Clear();
        GroupId = null;
        GroupMeta = null;
    }
}
