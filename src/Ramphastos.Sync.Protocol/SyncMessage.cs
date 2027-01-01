using System.Text.Json.Nodes;
using Ramphastos.Patch;

namespace Ramphastos.Sync.Protocol;

public static class SyncProtocolConstants
{
    /// <summary>Protocol major version. Peers reject unknown majors.</summary>
    public const int Version = 1;
}

public static class SyncMessageType
{
    public const string Pull = "sync-pull";
    public const string Page = "sync-page";
    public const string Push = "sync-push";
    public const string Result = "sync-result";
}

public static class CapabilityOpKind
{
    public const string Grant = "grant";
    public const string Revoke = "revoke";
    public const string ProfileBump = "profile-bump";
    /// <summary>Server answer to a client repair request — carries
    /// meta.from_seq with the scope's resync floor; never journaled.</summary>
    public const string Resync = "resync";
}

/// <summary>
/// Base envelope for all durable-sync wire messages. Same versioning style as
/// the session protocol: every message carries a major version.
/// </summary>
public abstract record SyncMessage
{
    public int V { get; init; } = SyncProtocolConstants.Version;
    public abstract string Type { get; }
}

/// <summary>Page-size caps a client is willing to accept.</summary>
public sealed record SyncLimits(int Ops, int Bytes);

/// <summary>Client → server: resume pull from a cursor within a profile.</summary>
public sealed record SyncPullMessage : SyncMessage
{
    public override string Type => SyncMessageType.Pull;
    public required string Device { get; init; }
    public int Profile { get; init; }
    public long Cursor { get; init; }
    public SyncLimits? Limits { get; init; }
    /// <summary>Scopes the client is repairing — the page answers each with a
    /// <see cref="CapabilityOpKind.Resync"/> op carrying the scope's floor.</summary>
    public List<string>? Resync { get; init; }
    /// <summary>The client's contract epoch — journal rows stamped newer are
    /// delivered as restamped <c>add ""</c> snapshots, not diffs. Null = the
    /// client doesn't track epochs; every row delivers as journaled.</summary>
    public long? ContractSeq { get; init; }
}

/// <summary>
/// Rights op delivered ahead of data ops: grant, revoke, or profile-bump.
/// Scope addressing is app-defined (e.g. "obj/4412").
/// </summary>
public sealed record CapabilityOp
{
    public required string Op { get; init; }
    public required string Scope { get; init; }
    public JsonNode? Meta { get; init; }
}

/// <summary>Outcome marker for a resolved conflict, delivered on the aggregate.</summary>
public sealed record SyncResolution
{
    /// <summary>The losing client op id.</summary>
    public required string Op { get; init; }
    /// <summary>The server-side conflict record id.</summary>
    public required string Conflict { get; init; }
    /// <summary>theirs | ours | merge</summary>
    public required string Mode { get; init; }
    public string? Reason { get; init; }
    public string? By { get; init; }
}

/// <summary>One aggregate's diff inside a page; seq is the aggregate's own sequence.</summary>
public sealed record PageOp
{
    public required string Agg { get; init; }
    public long Seq { get; init; }
    public required List<PatchOp> Diff { get; init; }
    /// <summary>Scope tag of the journal row — clients need it for revoke→purge.</summary>
    public string? Scope { get; init; }
    /// <summary>Set on resolution-kind rows: the losing op's outcome.</summary>
    public SyncResolution? Resolution { get; init; }
    /// <summary>The journal row's contract stamp — the manifest seq the diff
    /// was written against. Clients at an older epoch must not apply it; the
    /// server restamps such rows as snapshots instead.</summary>
    public long? ContractSeq { get; init; }
}

/// <summary>
/// Server → client: a page of journal entries. <see cref="Capability"/> is
/// always serialized before <see cref="Ops"/>.
/// </summary>
public sealed record SyncPageMessage : SyncMessage
{
    public override string Type => SyncMessageType.Page;
    public int Profile { get; init; }
    public long From { get; init; }
    public long To { get; init; }
    public bool Last { get; init; }
    public List<CapabilityOp> Capability { get; init; } = [];
    public List<PageOp> Ops { get; init; } = [];
}

/// <summary>One client op: a diff stack against the aggregate's base_seq.</summary>
public sealed record PushOp
{
    public required string Id { get; init; }
    public required string Agg { get; init; }
    public long Base { get; init; }
    public string? Group { get; init; }
    public required List<PatchOp> Diff { get; init; }
    /// <summary>The client's contract epoch when the diff was authored —
    /// intake refuses ops stamped below the server's clock (a stale-schema
    /// writer must upgrade, never silently merge). Null = unmanaged client.</summary>
    public long? ContractSeq { get; init; }
}

/// <summary>Client → server: drain of the outbox, in priority order.</summary>
public sealed record SyncPushMessage : SyncMessage
{
    public override string Type => SyncMessageType.Push;
    public required string Device { get; init; }
    public List<PushOp> Ops { get; init; } = [];
}

/// <summary>A per-op conflict outcome: both diffs verbatim for the record.
/// Re-pushing an already-recorded op returns the same record — with its
/// resolution pointer once resolved, never a second evaluation.</summary>
public sealed record SyncConflict
{
    public required string Op { get; init; }
    public required string Agg { get; init; }
    public long Base { get; init; }
    public long Current { get; init; }
    public List<PatchOp>? TheirDiff { get; init; }
    public List<PatchOp>? OurDiff { get; init; }
    /// <summary>Server record id — the resolution pointer.</summary>
    public string? Id { get; init; }
    /// <summary>Record lifecycle state (open | claimed | resolved).</summary>
    public string? State { get; init; }
    /// <summary>Once resolved: theirs | ours | merge.</summary>
    public string? Mode { get; init; }
    /// <summary>Once resolved: the resolver's mandatory reason.</summary>
    public string? Reason { get; init; }
    /// <summary>Why the record was created — write-gate reject, intake
    /// reject, divergence, group abort. Carried on open records so the
    /// conflicting device can tell a rights rejection from real
    /// divergence; preserved on the server entity after resolution
    /// overwrites <see cref="Reason"/>.</summary>
    public string? Cause { get; init; }
}

/// <summary>Server → client: acks and conflict records for a push.</summary>
public sealed record SyncResultMessage : SyncMessage
{
    public override string Type => SyncMessageType.Result;
    public List<string> Acks { get; init; } = [];
    public List<SyncConflict> Conflicts { get; init; } = [];
}
