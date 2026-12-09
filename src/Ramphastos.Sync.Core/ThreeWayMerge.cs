using System.Text.Json.Nodes;
using Ramphastos.Patch;

namespace Ramphastos.Sync.Core;

/// <summary>
/// Three-way merge of client ops against the server diff since the client's
/// base. Disjoint, whitelisted ops auto-merge; any path collision, invariant
/// violation (client ops that don't apply cleanly), or non-whitelisted field
/// produces a conflict record holding both diffs verbatim — never LWW.
/// </summary>
public static class ThreeWayMerge
{
    public static MergeResult Merge(JsonNode @base, IReadOnlyList<PatchOp> ours,
        IReadOnlyList<PatchOp> theirs, FieldWhitelist whitelist) =>
        Merge(@base, new DiffStack(Guid.Empty, default, 0, ours, null), theirs, 0, whitelist);

    /// <summary>Merge with the client's stack identity for the conflict record.</summary>
    public static MergeResult Merge(JsonNode @base, DiffStack ours,
        IReadOnlyList<PatchOp> theirs, long currentSeq, FieldWhitelist whitelist)
    {
        var clean = Applies(@base, ours.Ops);
        if (!clean || DiffIntersection.Overlaps(ours.Ops, theirs)
            || !whitelist.Allows(DiffIntersection.Touched(ours.Ops)))
        {
            return new MergeResult(false, null, new ConflictRecord(
                Guid.NewGuid(), ours.Aggregate, ours.BaseSeq, currentSeq,
                ours, [.. theirs], ConflictState.Open));
        }
        return new MergeResult(true, DiffComposer.Compose([.. ours.Ops, .. theirs]), null);
    }

    /// <summary>
    /// Atomic group: stacks sharing a GroupId merge all-or-nothing — one
    /// collision, non-whitelisted field, or inapplicable op conflicts the
    /// whole group; the group's diffs are preserved verbatim on the record.
    /// </summary>
    public static MergeResult Merge(JsonNode @base, IReadOnlyList<DiffStack> group,
        IReadOnlyList<PatchOp> theirs, long currentSeq, FieldWhitelist whitelist)
    {
        if (group.Count == 0) throw new ArgumentException("Empty group", nameof(group));
        var ours = group.SelectMany(s => s.Ops).ToArray();
        var result = Merge(@base, ours, theirs, whitelist);
        if (result.Auto || result.Conflict is null) return result;
        var stack = new DiffStack(group[0].OpId, group[0].Aggregate, group.Min(s => s.BaseSeq),
            ours, group.Select(s => s.GroupId).FirstOrDefault(g => g is not null));
        return result with { Conflict = result.Conflict with { ClientDiff = stack } };
    }

    private static bool Applies(JsonNode @base, IReadOnlyList<PatchOp> ops)
    {
        var check = @base.DeepClone();
        try
        {
            foreach (var op in ops) JsonPatchApplier.Apply(check, op);
            return true;
        }
        catch (Exception) { return false; }
    }
}
