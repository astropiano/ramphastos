namespace Ramphastos.Patch;

/// <summary>
/// A normalized, key-addressed JSON Pointer path. Segments are stored
/// unescaped; <see cref="Value"/> is the canonical escaped pointer form
/// ("" for the root, "/a/b" otherwise). Sync DTOs serialize child
/// collections as id-keyed objects, so path segments are stable ids —
/// positional array segments stay legal but conflict conservatively.
/// </summary>
public readonly record struct PathKey
{
    public PathKey(string value)
    {
        Segments = KeyedPath.Split(value);
        Value = KeyedPath.Join(Segments);
    }

    /// <summary>Canonical escaped pointer ("" = root).</summary>
    public string Value { get; }
    /// <summary>Unescaped path segments; empty for the root.</summary>
    public IReadOnlyList<string> Segments { get; }

    /// <summary>The root path.</summary>
    public static PathKey Root => new("");

    public bool IsRoot => Segments.Count == 0;

    /// <summary>This path is a strict ancestor of <paramref name="other"/>.</summary>
    public bool IsAncestorOf(PathKey other)
    {
        if (Segments.Count >= other.Segments.Count) return false;
        for (var i = 0; i < Segments.Count; i++)
            if (Segments[i] != other.Segments[i]) return false;
        return true;
    }

    /// <summary>This path equals or is a strict ancestor of <paramref name="other"/>.</summary>
    public bool IsPrefixOf(PathKey other) => this == other || IsAncestorOf(other);

    public PathKey? Parent =>
        IsRoot ? null : new PathKey(KeyedPath.Join(Segments.Take(Segments.Count - 1)));

    public PathKey Child(string segment) => new(Value + "/" + JsonPointer.Escape(segment));

    public bool Equals(PathKey other) => Value == other.Value;
    public override int GetHashCode() => Value.GetHashCode();
    public override string ToString() => Value is "" ? "/" : Value;
}

/// <summary>Helpers for building and parsing id-keyed path segments.</summary>
public static class KeyedPath
{
    /// <summary>Parse a pointer into a normalized <see cref="PathKey"/>.</summary>
    public static PathKey Parse(string pointer) => new(pointer);

    /// <summary>Build the PathKey for child <paramref name="id"/> under <paramref name="base"/>.</summary>
    public static PathKey Key(PathKey @base, string id) => @base.Child(id);

    /// <summary>Build a PathKey from unescaped segments.</summary>
    public static PathKey Of(params string[] segments) => new(Join(segments));

    /// <summary>Unescaped segments of a pointer ("" and "/" both mean root).</summary>
    public static IReadOnlyList<string> Segments(PathKey key) => key.Segments;

    /// <summary>Join a base pointer and an id segment into a canonical pointer.</summary>
    public static string Join(string basePath, string segment) => JsonPointer.Join(basePath, segment);

    /// <summary>True when <paramref name="ancestor"/> is a prefix of <paramref name="descendant"/>.</summary>
    public static bool IsPrefixOf(PathKey ancestor, PathKey descendant) => ancestor.IsPrefixOf(descendant);

    /// <summary>
    /// A segment that addresses an array position (decimal index or the "-"
    /// append marker) rather than an id-keyed object member. Positional ops
    /// are legal but are treated as always-conflicting on divergence.
    /// </summary>
    public static bool IsIndexSegment(string segment) =>
        segment == "-" || (segment.Length > 0 && int.TryParse(segment, out _));

    internal static string[] Split(string pointer)
    {
        if (pointer is "" or "/") return [];
        return pointer.StartsWith('/')
            ? pointer.Split('/').Skip(1).Select(JsonPointer.Unescape).ToArray()
            : throw new ArgumentException($"Invalid JSON Pointer '{pointer}'", nameof(pointer));
    }

    internal static string Join(IEnumerable<string> segments) =>
        string.Concat(segments.Select(s => "/" + JsonPointer.Escape(s)));
}
