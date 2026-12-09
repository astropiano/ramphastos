using Ramphastos.Patch;

namespace Ramphastos.Sync.Core;

/// <summary>Type-scoped aggregate identity, e.g. "wo/9f3e".</summary>
public readonly record struct AggregateKey(string Value)
{
    public override string ToString() => Value;
}

/// <summary>A client's pending diff: ops recorded against a known base sequence.</summary>
public sealed record DiffStack(Guid OpId, AggregateKey Aggregate, long BaseSeq,
                               IReadOnlyList<PatchOp> Ops, string? GroupId);

public enum ConflictState { Open, Claimed, Resolved, Abandoned }

/// <summary>
/// First-class conflict: both versions verbatim, auditable. Resolution rides
/// the journal so every replica converges — never LWW.
/// </summary>
public sealed record ConflictRecord(Guid Id, AggregateKey Aggregate, long BaseSeq, long CurrentSeq,
                                    DiffStack ClientDiff, PatchOp[] ServerDiff, ConflictState State);

/// <summary>
/// Rights-aware set of paths the pushing client may auto-merge. A whitelisted
/// path covers itself and its whole subtree (the root PathKey whitelists all
/// fields); anything else conflicts conservatively.
/// </summary>
public sealed record FieldWhitelist(IReadOnlySet<PathKey> MergeablePaths)
{
    public static FieldWhitelist All { get; } = new(new HashSet<PathKey> { PathKey.Root });

    public bool Covers(PathKey path) => MergeablePaths.Any(w => w.IsPrefixOf(path));

    public bool Allows(IEnumerable<PathKey> paths) => paths.All(Covers);
}

/// <summary>Outcome of a merge attempt: auto-applied diff or a conflict record.</summary>
public sealed record MergeResult(bool Auto, PatchOp[]? Merged, ConflictRecord? Conflict);
