using System.Text.Json.Nodes;
using FluentAssertions;
using FsCheck;
using FsCheck.Fluent;
using FsCheck.Xunit;
using Ramphastos.Patch;
using Ramphastos.Sync.Core;

namespace Ramphastos.Sync.Core.Facts;

/// <summary>The load-bearing property suite for the merge engine (impl spec §2.1).</summary>
public class MergeLaws
{
    private static JsonObject Clone(JsonObject d) => (JsonObject)d.DeepClone();

    private static void ApplyAll(JsonNode root, IEnumerable<PatchOp> ops)
    {
        foreach (var op in ops) JsonPatchApplier.Apply(root, op);
    }

    /// <summary>Apply(Compose(stack)) ≡ Apply(each op in order).</summary>
    [Property(Arbitrary = [typeof(SyncArbs)], MaxTest = 300)]
    public void Compose_soundness(DocChain c)
    {
        var sequential = Clone(c.Base);
        ApplyAll(sequential, c.Stack.Ops);
        var composed = Clone(c.Base);
        ApplyAll(composed, DiffComposer.Compose(c.Stack));
        JsonNode.DeepEquals(sequential, composed).Should().BeTrue(
            "composed diff must produce the same document as the op sequence");
    }

    /// <summary>Disjoint diffs commute: a∘b ≡ b∘a.</summary>
    [Property(Arbitrary = [typeof(SyncArbs)], MaxTest = 300)]
    public void Disjoint_commute(DisjointCase c)
    {
        DiffIntersection.Overlaps(c.Ours, c.Theirs).Should().BeFalse("generator builds disjoint diffs");
        var ab = Clone(c.Base);
        ApplyAll(ab, c.Ours);
        ApplyAll(ab, c.Theirs);
        var ba = Clone(c.Base);
        ApplyAll(ba, c.Theirs);
        ApplyAll(ba, c.Ours);
        JsonNode.DeepEquals(ab, ba).Should().BeTrue("disjoint diffs must commute");
    }

    /// <summary>Overlaps ⇔ real path collision — no false negatives, no false positives.</summary>
    [Property(Arbitrary = [typeof(SyncArbs)], MaxTest = 300)]
    public void Intersection_soundness(OpPair p)
    {
        var expected = NaiveOverlaps(p.A, p.B);
        DiffIntersection.Overlaps(p.A, p.B).Should().Be(expected);
    }

    /// <summary>Apply(a, Diff(a,b)) == b.</summary>
    [Property(Arbitrary = [typeof(SyncArbs)], MaxTest = 300)]
    public void Diff_roundtrip(PairCase p)
    {
        var got = Clone(p.Before);
        ApplyAll(got, JsonDiffer.Diff(p.Before, p.After));
        JsonNode.DeepEquals(got, p.After).Should().BeTrue("diff must reproduce the target document");
    }

    /// <summary>Disjoint + whitelisted → Merged applies both diffs, Auto=true.</summary>
    [Property(Arbitrary = [typeof(SyncArbs)], MaxTest = 300)]
    public void Merge_disjoint(DisjointCase c)
    {
        var result = ThreeWayMerge.Merge(c.Base, c.Ours, c.Theirs, FieldWhitelist.All);
        result.Auto.Should().BeTrue("disjoint whitelisted diffs auto-merge");
        result.Merged.Should().NotBeNull();
        var expect = Clone(c.Base);
        ApplyAll(expect, c.Ours);
        ApplyAll(expect, c.Theirs);
        var got = Clone(c.Base);
        ApplyAll(got, result.Merged!);
        JsonNode.DeepEquals(expect, got).Should().BeTrue("merged diff applies both sides");
    }

    /// <summary>Intersection non-empty → Conflict preserves both diffs verbatim.</summary>
    [Property(Arbitrary = [typeof(SyncArbs)], MaxTest = 300)]
    public void Merge_overlap(OverlapCase c)
    {
        var result = ThreeWayMerge.Merge(c.Base, c.Ours, c.Theirs, FieldWhitelist.All);
        result.Auto.Should().BeFalse("colliding diffs must conflict");
        result.Merged.Should().BeNull();
        result.Conflict.Should().NotBeNull();
        result.Conflict!.ClientDiff.Ops.Should().Equal(c.Ours, "client diff preserved verbatim");
        result.Conflict.ServerDiff.Should().Equal(c.Theirs, "server diff preserved verbatim");
        result.Conflict.State.Should().Be(ConflictState.Open);
    }

    /// <summary>Delete-of-subtree → touched covers the whole subtree; merge never resurrects.</summary>
    [Property(Arbitrary = [typeof(SyncArbs)], MaxTest = 300)]
    public void Tombstone_coverage(TombstoneCase t)
    {
        PatchOp[] ours = [new() { Op = PatchOp.Remove, Path = t.Tombstone.Value }];
        var touched = DiffIntersection.Touched(ours);
        touched.Contains(t.Tombstone).Should().BeTrue();
        touched.Contains(t.Tombstone.Child("anything").Child("deep")).Should().BeTrue(
            "a tombstone covers its whole subtree, not just its path");
        t.Descendants.All(touched.Contains).Should().BeTrue();

        // A concurrent write inside the deleted subtree can never auto-merge.
        PatchOp[] theirs = [new()
        {
            Op = PatchOp.Add, Path = t.Tombstone.Child("ghost").Value, Value = JsonValue.Create(1),
        }];
        var result = ThreeWayMerge.Merge(t.Base, ours, theirs, FieldWhitelist.All);
        result.Auto.Should().BeFalse("merge must never resurrect a deleted subtree");
        result.Conflict.Should().NotBeNull();
    }

    /// <summary>Same GroupId → all-apply or all-conflict, never mixed.</summary>
    [Property(Arbitrary = [typeof(SyncArbs)], MaxTest = 300)]
    public void Atomicity(GroupCase g)
    {
        var allOps = g.Stacks.SelectMany(s => s.Ops).ToArray();
        var result = ThreeWayMerge.Merge(g.Base, g.Stacks, g.Theirs, 42, FieldWhitelist.All);
        if (result.Auto)
        {
            result.Merged.Should().NotBeNull();
            var expect = Clone(g.Base);
            ApplyAll(expect, allOps);
            ApplyAll(expect, g.Theirs);
            var got = Clone(g.Base);
            ApplyAll(got, result.Merged!);
            JsonNode.DeepEquals(expect, got).Should().BeTrue("an acked group applies in full");
        }
        else
        {
            result.Conflict.Should().NotBeNull("a rejected group conflicts as one unit");
            result.Conflict!.ClientDiff.Ops.Should().Equal(allOps,
                "the conflict preserves the whole group's ops verbatim");
        }
    }

    // Independent re-derivation of the collision spec, on plain pointer strings.
    private static bool NaiveOverlaps(PatchOp[] a, PatchOp[] b) =>
        a.Any(x => b.Any(y => Flat(x).Any(ex => Flat(y).Any(ey => NaiveCollide(ex, ey)))));

    private static IEnumerable<(string P, bool Cover)> Flat(PatchOp op)
    {
        foreach (var e in FlatPath(op.Path, op.Op != PatchOp.TextPatch)) yield return e;
        if (op.Op is PatchOp.Move && op.From is { } from)
            foreach (var e in FlatPath(from, true)) yield return e;
    }

    private static IEnumerable<(string P, bool Cover)> FlatPath(string path, bool cover)
    {
        var segs = path.Split('/').Skip(1).Select(JsonPointer.Unescape).ToArray();
        for (var i = 0; i < segs.Length; i++)
            if (KeyedPath.IsIndexSegment(segs[i]))
                yield return (Canon(segs[..i]), true);
        yield return (Canon(segs), cover);
    }

    private static string Canon(string[] segs) =>
        string.Concat(segs.Select(s => "/" + JsonPointer.Escape(s)));

    private static bool NaiveCollide((string P, bool Cover) x, (string P, bool Cover) y) =>
        x.P == y.P
        || (x.Cover && y.P.StartsWith(x.P + "/", StringComparison.Ordinal))
        || (y.Cover && x.P.StartsWith(y.P + "/", StringComparison.Ordinal));
}
