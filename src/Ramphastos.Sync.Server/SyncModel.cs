using Microsoft.EntityFrameworkCore;
using Ramphastos.Sync.EfCore;

namespace Ramphastos.Sync.Server;

/// <summary>
/// The server's record of what one (tenant, user, device, profile) replica has
/// received — the high-watermark delivered journal seq plus the profile version
/// it was delivered under.
/// </summary>
public sealed class SyncCursor
{
    public required string Tenant { get; set; }
    public required string User { get; set; }
    public required string Device { get; set; }
    public int Profile { get; set; }
    public long LastSeq { get; set; }
    public DateTimeOffset Updated { get; set; }
}

/// <summary>Lifecycle states of a conflict record (full lifecycle API lands in DS5).</summary>
public static class SyncConflictStates
{
    public const string Open = "open";
    public const string Claimed = "claimed";
    public const string Resolved = "resolved";
    public const string Abandoned = "abandoned";
}

/// <summary>Resolution modes — the losing op's fate.</summary>
public static class SyncResolutionMode
{
    /// <summary>Server state stands; the client's diff is declined.</summary>
    public const string Theirs = "theirs";
    /// <summary>The client's diff is applied as a new journal op.</summary>
    public const string Ours = "ours";
    /// <summary>The resolver's merged diff is applied as a new journal op.</summary>
    public const string Merge = "merge";
}

/// <summary>One lifecycle transition on a conflict record.</summary>
public sealed record SyncConflictEvent(string State, string Actor,
    DateTimeOffset At, string? Note = null);

/// <summary>
/// Persisted conflict: the client's pushed diff vs. the server diff it diverged
/// from — both verbatim, auditable. Re-push of the same op id returns this
/// record (with its resolution, once resolved) instead of a second evaluation.
/// </summary>
public sealed class SyncConflictEntry
{
    /// <summary>Monotonic store order — provider-agnostic ordering/paging key.</summary>
    public long Seq { get; set; }
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string Tenant { get; set; }
    public required string OpId { get; set; }
    public required string Aggregate { get; set; }
    /// <summary>The aggregate's scope tag — drives resolver rights + filtering.</summary>
    public string? Scope { get; set; }
    public long BaseSeq { get; set; }
    public long CurrentSeq { get; set; }
    /// <summary>The client's pushed ops, serialized PatchOp[].</summary>
    public required string ClientDiff { get; set; }
    /// <summary>The server ops since <see cref="BaseSeq"/>, serialized PatchOp[].</summary>
    public required string ServerDiff { get; set; }
    public string State { get; set; } = SyncConflictStates.Open;
    /// <summary>Why the op conflicted, or the mandatory resolution reason.</summary>
    public string? Reason { get; set; }
    /// <summary>The creation cause, immutable — <see cref="Reason"/> is
    /// overwritten by the resolution reason at resolve; this keeps why the
    /// record exists on the wire for open records.</summary>
    public string? Cause { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset Created { get; set; }
    public string? ClaimedBy { get; set; }
    /// <summary><see cref="SyncResolutionMode"/> — null until resolved.</summary>
    public string? ResolutionMode { get; set; }
    /// <summary>Mode <c>merge</c>: the resolver-composed diff, serialized.</summary>
    public string? ResolutionDiff { get; set; }
    public string? ResolvedBy { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    /// <summary>Lifecycle events as a serialized <see cref="SyncConflictEvent"/> array.</summary>
    public string History { get; set; } = "[]";
}

/// <summary>Resumable attachment blob: chunks append at the current length only.</summary>
public sealed class SyncBlobEntry
{
    public required string Tenant { get; set; }
    public required string Id { get; set; }
    public byte[] Data { get; set; } = [];
    public DateTimeOffset Created { get; set; }
}

public static class SyncServerModelExtensions
{
    /// <summary>Adds every sync table (<c>sync_journal</c>, <c>sync_cursors</c>,
    /// <c>sync_conflicts</c>, <c>sync_blobs</c>) to the host context's model.</summary>
    public static ModelBuilder AddSyncServer(this ModelBuilder modelBuilder)
    {
        modelBuilder.AddSyncJournal();
        modelBuilder.Entity<SyncCursor>(e =>
        {
            e.ToTable("sync_cursors");
            e.HasKey(x => new { x.Tenant, x.User, x.Device, x.Profile });
        });
        modelBuilder.Entity<SyncConflictEntry>(e =>
        {
            e.ToTable("sync_conflicts");
            e.HasKey(x => x.Seq);
            e.HasIndex(x => x.Id).IsUnique();
            e.HasIndex(x => new { x.Tenant, x.OpId });
            e.HasIndex(x => new { x.Tenant, x.State });
        });
        modelBuilder.Entity<SyncBlobEntry>(e =>
        {
            e.ToTable("sync_blobs");
            e.HasKey(x => new { x.Tenant, x.Id });
        });
        return modelBuilder;
    }
}
