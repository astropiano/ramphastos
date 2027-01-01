using System.Text.Json.Nodes;

namespace Ramphastos.Patch;

/// <summary>
/// Structural diff between two JsonNode graphs, producing a patch that
/// transforms <paramref name="before"/> into <paramref name="after"/> when
/// applied through <see cref="JsonPatchApplier"/>. Object members are
/// addressed by key — under the sync convention child collections are
/// id-keyed objects, so emitted paths are stable-id addressed. Array
/// children produce positional ops (legal, but always-conflicting on
/// divergence). Emits only add/remove/replace.
/// </summary>
public static class JsonDiffer
{
    public static PatchOp[] Diff(JsonNode? before, JsonNode? after)
    {
        var ops = new List<PatchOp>();
        DiffInto("", before, after, ops);
        return ops.ToArray();
    }

    private static void DiffInto(string path, JsonNode? before, JsonNode? after, List<PatchOp> ops)
    {
        if (JsonNode.DeepEquals(before, after)) return;

        if (before is JsonObject ob && after is JsonObject oa)
        {
            foreach (var key in RemovedKeys(ob, oa))
                ops.Add(new PatchOp { Op = PatchOp.Remove, Path = JsonPointer.Join(path, key) });
            foreach (var kv in oa)
            {
                var child = JsonPointer.Join(path, kv.Key);
                if (!ob.ContainsKey(kv.Key))
                    ops.Add(new PatchOp { Op = PatchOp.Add, Path = child, Value = kv.Value?.DeepClone() });
                else
                    DiffInto(child, ob[kv.Key], kv.Value, ops);
            }
            return;
        }

        if (before is JsonArray ab && after is JsonArray aa)
        {
            var common = Math.Min(ab.Count, aa.Count);
            for (var i = 0; i < common; i++)
                DiffInto(JsonPointer.Join(path, i.ToString()), ab[i], aa[i], ops);
            for (var i = ab.Count - 1; i >= aa.Count; i--)
                ops.Add(new PatchOp { Op = PatchOp.Remove, Path = JsonPointer.Join(path, i.ToString()) });
            for (var i = common; i < aa.Count; i++)
                ops.Add(new PatchOp { Op = PatchOp.Add, Path = JsonPointer.Join(path, "-"), Value = aa[i]?.DeepClone() });
            return;
        }

        ops.Add(new PatchOp { Op = PatchOp.Replace, Path = path, Value = after?.DeepClone() });
    }

    private static IEnumerable<string> RemovedKeys(JsonObject before, JsonObject after)
    {
        foreach (var kv in before)
            if (!after.ContainsKey(kv.Key)) yield return kv.Key;
    }
}
