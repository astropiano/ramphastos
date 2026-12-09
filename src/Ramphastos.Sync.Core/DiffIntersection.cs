using Ramphastos.Patch;

namespace Ramphastos.Sync.Core;

/// <summary>
/// Path-set conflict detection. Every op touches its target path; ops that
/// create, overwrite, or delete a node cover its whole subtree (so a
/// tombstone covers everything it deleted). Positional array segments mark
/// the containing array as divergent — positional ops always conflict on
/// divergence. A move touches its source as a remove.
/// </summary>
public static class DiffIntersection
{
    /// <summary>The set of paths touched by <paramref name="ops"/>. Membership
    /// is subtree-aware: a covered path claims everything below it.</summary>
    public static ISet<PathKey> Touched(IReadOnlyList<PatchOp> ops)
    {
        var set = new TouchedSet();
        foreach (var op in ops) set.AddEntries(EntriesOf(op));
        return set;
    }

    /// <summary>True iff the two op lists touch a colliding path — equal, or
    /// one inside a subtree the other covers. No false negatives.</summary>
    public static bool Overlaps(IReadOnlyList<PatchOp> a, IReadOnlyList<PatchOp> b)
    {
        var eb = b.SelectMany(EntriesOf).ToList();
        return a.SelectMany(EntriesOf).Any(x => eb.Any(y => Collides(x, y)));
    }

    internal readonly record struct Touch(PathKey Path, bool CoversSubtree);

    internal static IEnumerable<Touch> EntriesOf(PatchOp op)
    {
        var key = new PathKey(op.Path);
        foreach (var t in PositionalParents(key)) yield return t;
        yield return new Touch(key, op.Op != PatchOp.TextPatch);
        if (op.Op is PatchOp.Move && op.From is { } from)
        {
            var fk = new PathKey(from);
            foreach (var t in PositionalParents(fk)) yield return t;
            yield return new Touch(fk, true);
        }
    }

    // Any positional segment marks its containing array as divergent.
    private static IEnumerable<Touch> PositionalParents(PathKey key)
    {
        for (var i = 0; i < key.Segments.Count; i++)
            if (KeyedPath.IsIndexSegment(key.Segments[i]))
                yield return new Touch(KeyedPath.Of([.. key.Segments.Take(i)]), true);
    }

    internal static bool Collides(Touch x, Touch y) =>
        x.Path == y.Path
        || (x.CoversSubtree && x.Path.IsAncestorOf(y.Path))
        || (y.CoversSubtree && y.Path.IsAncestorOf(x.Path));

    /// <summary>
    /// ISet over covered paths. <see cref="Contains"/> honors subtree
    /// coverage; enumeration yields the recorded entry paths (the covered
    /// descendant set is unbounded and cannot be enumerated).
    /// </summary>
    private sealed class TouchedSet : ISet<PathKey>
    {
        private readonly List<Touch> _entries = [];

        public void AddEntries(IEnumerable<Touch> entries) => _entries.AddRange(entries);

        public bool Add(PathKey item)
        {
            if (Contains(item)) return false;
            _entries.Add(new Touch(item, false));
            return true;
        }

        void ICollection<PathKey>.Add(PathKey item) => Add(item);

        public bool Contains(PathKey item) => _entries.Any(e =>
            e.Path == item || (e.CoversSubtree && e.Path.IsAncestorOf(item)));

        public bool Remove(PathKey item) => _entries.RemoveAll(e => e.Path == item) > 0;
        public void Clear() => _entries.Clear();
        public int Count => _entries.Count;
        public bool IsReadOnly => false;
        public void CopyTo(PathKey[] array, int arrayIndex)
        {
            foreach (var e in _entries) array[arrayIndex++] = e.Path;
        }

        public IEnumerator<PathKey> GetEnumerator() =>
            _entries.Select(e => e.Path).Distinct().GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        public bool Overlaps(IEnumerable<PathKey> other) => other.Any(Contains);
        public bool IsSubsetOf(IEnumerable<PathKey> other) => this.All(other.Contains);
        public bool IsSupersetOf(IEnumerable<PathKey> other) => other.All(Contains);
        public bool IsProperSubsetOf(IEnumerable<PathKey> other) => IsSubsetOf(other) && !SetEquals(other);
        public bool IsProperSupersetOf(IEnumerable<PathKey> other) => IsSupersetOf(other) && !SetEquals(other);
        public bool SetEquals(IEnumerable<PathKey> other) => IsSubsetOf(other) && IsSupersetOf(other);

        public void UnionWith(IEnumerable<PathKey> other)
        {
            foreach (var p in other) Add(p);
        }

        public void IntersectWith(IEnumerable<PathKey> other)
        {
            var keep = other.ToHashSet();
            _entries.RemoveAll(e => !keep.Contains(e.Path));
        }

        public void ExceptWith(IEnumerable<PathKey> other)
        {
            var drop = other.ToHashSet();
            _entries.RemoveAll(e => drop.Contains(e.Path));
        }

        public void SymmetricExceptWith(IEnumerable<PathKey> other)
        {
            foreach (var p in other)
                if (!Remove(p)) Add(p);
        }
    }
}
