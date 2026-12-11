using System.Text.Json.Nodes;
using Ramphastos.Patch;

namespace Ramphastos.Sync.Core;

/// <summary>
/// Folds a diff stack into its net effect: Apply(Compose(s)) produces the same
/// document as applying each op in order. Composition merges later ops into
/// the stored value of an earlier op that covers their path, collapses
/// overwrite/remove pairs at the same member, and drops ops swallowed by a
/// later subtree overwrite. Ops that can't be reduced safely (positional
/// array ops, move targets, unresolvable textpatches) pass through verbatim.
/// </summary>
public static class DiffComposer
{
    public static PatchOp[] Compose(DiffStack stack) => Compose(stack.Ops);

    public static PatchOp[] Compose(IReadOnlyList<PatchOp> ops)
    {
        var result = new List<Entry>();
        foreach (var op in ops) Fold(result, op);
        return result.Select(e => e.Op).ToArray();
    }

    private sealed class Entry(PatchOp op, string[] segs)
    {
        public PatchOp Op = op;
        public readonly string[] Segs = segs;
        /// <summary>Stored value can no longer be trusted to mirror the doc
        /// subtree (a move source could not be folded into it).</summary>
        public bool Tainted;
    }

    private static void Fold(List<Entry> result, PatchOp op)
    {
        var segs = Segments(op.Path);

        // Whole-document ops subsume everything before them.
        if (segs.Length == 0)
        {
            if (op.Op is PatchOp.Add or PatchOp.Replace or PatchOp.Copy) result.Clear();
            result.Add(new(op, segs));
            return;
        }

        // A move's source is a document-level remove: fold it into the entry
        // carrying that subtree so stored values stay accurate. The move op
        // itself stays verbatim and still performs the remove on apply.
        if (op.Op is PatchOp.Move && op.From is { } from)
        {
            var fromSegs = Segments(from);
            var src = DeepestCover(result, fromSegs);
            if (src?.Op.Value is not null && !src.Segs.Any(KeyedPath.IsIndexSegment)
                && src.Op.Op is PatchOp.Add or PatchOp.Replace or PatchOp.Copy
                && !ApplyInto(src, new PatchOp { Op = PatchOp.Remove, Path = RelPath(src, fromSegs) }))
                src.Tainted = true;
        }

        var cover = DeepestCover(result, segs);
        if (cover is not null)
        {
            if (cover.Op.Value is not null && !cover.Tainted
                && !cover.Segs.Any(KeyedPath.IsIndexSegment)
                && op.Op is not PatchOp.Move
                && cover.Op.Op is PatchOp.Add or PatchOp.Replace or PatchOp.Copy)
            {
                var rel = op with { Path = RelPath(cover, segs) };
                if (ApplyInto(cover, rel)) return;
            }
            result.Add(new(op, segs));
            return;
        }

        // Any positional segment makes the path opaque: index shifts change
        // which node it addresses, so such ops are never merged and never
        // drop earlier ops (they may still compose into a covering value op).
        if (segs.Any(KeyedPath.IsIndexSegment))
        {
            result.Add(new(op, segs));
            return;
        }

        // Whole-subtree overwrite at an id-keyed member: swallow earlier ops
        // strictly below this path.
        if (op.Op is PatchOp.Add or PatchOp.Remove or PatchOp.Replace or PatchOp.Copy or PatchOp.Move)
            result.RemoveAll(e => IsStrictPrefix(segs, e.Segs));

        if (op.Op is not PatchOp.Move)
        {
            var eq = result.FindLastIndex(e => e.Segs.SequenceEqual(segs));
            if (eq >= 0 && result[eq].Op.Op is not PatchOp.Move)
            {
                var prev = result[eq].Op;
                var merged = op.Op switch
                {
                    // <any>, remove -> remove; <any>, overwrite -> overwrite.
                    PatchOp.Remove or PatchOp.Add or PatchOp.Replace or PatchOp.Copy => op,
                    // Fold a textpatch into the carried string when it applies
                    // cleanly; PatchOp.Value carries the full-string fallback.
                    PatchOp.TextPatch when prev.Value is JsonValue v
                        && v.TryGetValue<string>(out var s) && op.Patch is not null
                        && TextDiffer.ApplyPatch(s, op.Patch) is { } patched =>
                        prev with { Value = JsonValue.Create(patched) },
                    PatchOp.TextPatch when op.Value is not null => prev with { Value = op.Value },
                    _ => null,
                };
                if (merged is not null)
                {
                    // Replace prev with merged *at the end*: ops between them
                    // may already depend on the earlier op's removal.
                    result.RemoveAt(eq);
                    result.Add(new(merged, segs));
                    return;
                }
            }
        }
        result.Add(new(op, segs));
    }

    private static Entry? DeepestCover(List<Entry> result, string[] segs)
    {
        for (var i = result.Count - 1; i >= 0; i--)
            if (IsStrictPrefix(result[i].Segs, segs)) return result[i];
        return null;
    }

    private static bool ApplyInto(Entry cover, PatchOp rel)
    {
        try
        {
            var value = cover.Op.Value!.DeepClone();
            JsonPatchApplier.Apply(value, rel);
            cover.Op = cover.Op with { Value = value };
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string RelPath(Entry cover, string[] segs) =>
        string.Concat(segs.Skip(cover.Segs.Length).Select(s => "/" + JsonPointer.Escape(s)));

    private static bool IsStrictPrefix(string[] prefix, string[] segs) =>
        prefix.Length < segs.Length && prefix.AsSpan().SequenceEqual(segs.AsSpan(0, prefix.Length));

    private static string[] Segments(string path) => new PathKey(path).Segments.ToArray();
}
