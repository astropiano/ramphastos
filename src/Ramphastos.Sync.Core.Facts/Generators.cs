using System.Text.Json.Nodes;
using FsCheck;
using FsCheck.Fluent;
using Ramphastos.Patch;
using Ramphastos.Sync.Core;

namespace Ramphastos.Sync.Core.Facts;

public sealed record DocChain(JsonObject Base, DiffStack Stack);
public sealed record PairCase(JsonObject Before, JsonObject After);
public sealed record OpPair(PatchOp[] A, PatchOp[] B);
public sealed record DisjointCase(JsonObject Base, PatchOp[] Ours, PatchOp[] Theirs);
public sealed record OverlapCase(JsonObject Base, PatchOp[] Ours, PatchOp[] Theirs);
public sealed record GroupCase(JsonObject Base, DiffStack[] Stacks, PatchOp[] Theirs);
public sealed record TombstoneCase(JsonObject Base, PathKey Tombstone, IReadOnlyList<PathKey> Descendants);

/// <summary>
/// Random JsonNode graphs and mutation-driven diff stacks. Diffs always come
/// from real before/after document pairs (respecting the keyed-collection
/// convention: members named by stable ids), so generated stacks apply
/// cleanly by construction.
/// </summary>
internal static class SyncGen
{
    internal static readonly string[] Keys = ["a", "b", "c", "title", "lines", "meta", "n", "s", "i1", "i2"];
    private static readonly string[] OursKeys = ["a", "title", "lines", "i1"];
    private static readonly string[] TheirsKeys = ["b", "c", "meta", "n", "s"];

    public static Gen<JsonObject> Doc(int depth = 3) =>
        from n in Gen.Choose(1, 6)
        from ks in List(n, Gen.Elements(Keys)).Select(l => l.Distinct().ToArray())
        from vs in Seq(ks.Select(_ => Value(depth - 1)))
        select new JsonObject(ks.Zip(vs).Select(z => KeyValuePair.Create(z.First, z.Second)));

    private static Gen<JsonNode?> Value(int depth) => depth <= 0
        ? Leaf()
        : Freq((3, Leaf()), (3, Obj(depth)), (1, Arr(depth)));

    private static Gen<JsonNode?> Leaf() => Gen.OneOf(
        Gen.Elements(Keys).Select(k => (JsonNode?)JsonValue.Create(k)),
        Gen.Choose(0, 20).Select(i => (JsonNode?)JsonValue.Create(i)),
        Gen.Elements(true, false).Select(b => (JsonNode?)JsonValue.Create(b)),
        Gen.Constant((JsonNode?)null));

    private static Gen<JsonNode?> Obj(int depth) => Doc(depth).Select(o => (JsonNode?)o);

    private static Gen<JsonNode?> Arr(int depth) =>
        from n in Gen.Choose(0, 3)
        from vs in Seq(Enumerable.Repeat(Value(depth - 1), n))
        select (JsonNode?)new JsonArray(vs);

    /// <summary>Mutate a clone of <paramref name="doc"/> with 1-5 random edits
    /// confined to top-level segments accepted by <paramref name="allowTop"/>.</summary>
    internal static Gen<JsonObject> Mutate(JsonObject doc, Func<string, bool> allowTop)
    {
        var members = MemberPaths(doc).Where(p => allowTop(TopSeg(p))).ToArray();
        var gens = new List<Gen<PatchOp>>
        {
            from c in Gen.Elements(ObjectPaths(doc).ToArray())
            from k in Gen.Elements(Keys)
            let p = JsonPointer.Join(c, k)
            where allowTop(TopSeg(p))
            from v in Value(1)
            select new PatchOp { Op = PatchOp.Add, Path = p, Value = v },
        };
        if (members.Length > 0)
        {
            gens.Add(Gen.Elements(members).Select(p => new PatchOp { Op = PatchOp.Remove, Path = p }));
            gens.Add(from p in Gen.Elements(members)
                     from v in Value(1)
                     select new PatchOp { Op = PatchOp.Replace, Path = p, Value = v });
        }
        return from n in Gen.Choose(1, 5)
               from es in List(n, Gen.OneOf(gens.ToArray()))
               select ApplyAll(doc, es);
    }

    internal static List<string> MemberPaths(JsonNode? node)
    {
        var paths = new List<string>();
        Walk(node, "", p => paths.Add(p));
        return paths;
    }

    private static List<string> ObjectPaths(JsonNode? node)
    {
        var paths = new List<string> { "" };
        Walk(node, "", p =>
        {
            if (JsonPatchApplier.ReadAt(node!, p) is JsonObject) paths.Add(p);
        });
        return paths;
    }

    private static void Walk(JsonNode? n, string p, Action<string> onMember)
    {
        switch (n)
        {
            case JsonObject o:
                foreach (var kv in o)
                {
                    var c = JsonPointer.Join(p, kv.Key);
                    onMember(c);
                    Walk(kv.Value, c, onMember);
                }
                break;
            case JsonArray a:
                for (var i = 0; i < a.Count; i++)
                {
                    var c = JsonPointer.Join(p, i.ToString());
                    onMember(c);
                    Walk(a[i], c, onMember);
                }
                break;
        }
    }

    private static string TopSeg(string path) =>
        path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(JsonPointer.Unescape).FirstOrDefault() ?? "";

    internal static JsonObject ApplyAll(JsonObject doc, IEnumerable<PatchOp> ops)
    {
        var clone = (JsonObject)doc.DeepClone();
        foreach (var op in ops)
            try { JsonPatchApplier.Apply(clone, op); }
            catch (Exception) { /* path shifted away by an earlier edit */ }
        return clone;
    }

    private static Gen<List<JsonObject>> ChainDocs(JsonObject d, int n) => n == 0
        ? Gen.Constant(new List<JsonObject> { d })
        : from next in Mutate(d, _ => true)
          from rest in ChainDocs(next, n - 1)
          select rest.Prepend(d).ToList();

    private static IEnumerable<PatchOp> ChainOps(IReadOnlyList<JsonObject> docs) =>
        docs.Zip(docs.Skip(1)).SelectMany(z => JsonDiffer.Diff(z.First, z.Second));

    public static Gen<PairCase> Pairs() =>
        from d in Doc() from a in Mutate(d, _ => true) select new PairCase(d, a);

    public static Gen<DocChain> Chains() =>
        from d in Doc()
        from n in Gen.Choose(1, 3)
        from docs in ChainDocs(d, n)
        select new DocChain(d, new DiffStack(Guid.NewGuid(), new AggregateKey("agg/t"),
            0, ChainOps(docs).ToArray(), null));

    public static Gen<OpPair> OpPairs() =>
        from d in Doc()
        from a in Mutate(d, _ => true)
        from b in Mutate(d, _ => true)
        select new OpPair(JsonDiffer.Diff(d, a), JsonDiffer.Diff(d, b));

    public static Gen<DisjointCase> Disjoint() =>
        from d in Doc()
        from a in Mutate(d, k => OursKeys.Contains(k))
        from b in Mutate(d, k => TheirsKeys.Contains(k))
        select new DisjointCase(d, JsonDiffer.Diff(d, a), JsonDiffer.Diff(d, b));

    public static Gen<OverlapCase> Overlapping() =>
        from d in Doc()
        from c in CollideAt(d)
        select c;

    private static Gen<OverlapCase> CollideAt(JsonObject d)
    {
        var leaves = MemberPaths(d)
            .Where(p => JsonPatchApplier.ReadAt(d, p) is not (JsonObject or JsonArray))
            .ToArray();
        return from p in leaves.Length > 0 ? Gen.Elements(leaves) : Gen.Constant("/hit")
               from v1 in Leaf()
               from v2 in Leaf()
               where !JsonNode.DeepEquals(v1, v2)
               let isAdd = leaves.Length == 0
               let ours = JsonDiffer.Diff(d, ApplyAll(d, [Op(isAdd, p, v1)]))
               let theirs = JsonDiffer.Diff(d, ApplyAll(d, [Op(isAdd, p, v2)]))
               where ours.Length > 0 && theirs.Length > 0 && DiffIntersection.Overlaps(ours, theirs)
               select new OverlapCase(d, ours, theirs);

        static PatchOp Op(bool add, string p, JsonNode? v) =>
            new() { Op = add ? PatchOp.Add : PatchOp.Replace, Path = p, Value = v };
    }

    public static Gen<GroupCase> Groups() =>
        from d in Doc()
        from n in Gen.Choose(1, 4)
        from docs in ChainDocs(d, n)
        from t in Mutate(d, _ => true)
        select new GroupCase(d,
            docs.Zip(docs.Skip(1))
                .Select(z => new DiffStack(Guid.NewGuid(), new AggregateKey("agg/t"), 0,
                    JsonDiffer.Diff(z.First, z.Second), "g1"))
                .ToArray(),
            JsonDiffer.Diff(d, t));

    public static Gen<TombstoneCase> Tombstones() =>
        from d in Doc()
        from sub in Doc(2)
        let d2 = ApplyAll(d, [new PatchOp { Op = PatchOp.Add, Path = "/zz_t", Value = sub }])
        select new TombstoneCase(d2, new PathKey("/zz_t"),
            MemberPaths(d2["zz_t"]).Select(p => new PathKey("/zz_t" + p)).ToList());

    private static Gen<T> Freq<T>(params (int W, Gen<T> G)[] xs) =>
        from r in Gen.Choose(0, xs.Sum(x => x.W) - 1)
        from v in Pick(xs, r)
        select v;

    private static Gen<T> Pick<T>((int W, Gen<T> G)[] xs, int r)
    {
        foreach (var (w, g) in xs)
        {
            if (r < w) return g;
            r -= w;
        }
        return xs[^1].G;
    }

    private static Gen<List<T>> List<T>(int n, Gen<T> g) =>
        Enumerable.Repeat(g, n).Aggregate(Gen.Constant(new List<T>()),
            (acc, x) => from l in acc from v in x select l.Append(v).ToList());

    private static Gen<T[]> Seq<T>(IEnumerable<Gen<T>> gs) =>
        gs.Aggregate(Gen.Constant(Array.Empty<T>()),
            (acc, g) => from a in acc from v in g select a.Append(v).ToArray());
}

public static class SyncArbs
{
    public static Arbitrary<PairCase> PairCases() => Arb.From(SyncGen.Pairs());
    public static Arbitrary<DocChain> DocChains() => Arb.From(SyncGen.Chains());
    public static Arbitrary<OpPair> OpPairArb() => Arb.From(SyncGen.OpPairs());
    public static Arbitrary<DisjointCase> DisjointCases() => Arb.From(SyncGen.Disjoint());
    public static Arbitrary<OverlapCase> OverlapCases() => Arb.From(SyncGen.Overlapping());
    public static Arbitrary<GroupCase> GroupCases() => Arb.From(SyncGen.Groups());
    public static Arbitrary<TombstoneCase> TombstoneCases() => Arb.From(SyncGen.Tombstones());
}
