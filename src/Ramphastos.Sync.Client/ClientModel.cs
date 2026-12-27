using Microsoft.EntityFrameworkCore;

namespace Ramphastos.Sync.Client;

/// <summary>
/// The server's copy of one aggregate as this replica last knew it — the
/// <i>base</i> local pending diffs stack on. <see cref="Doc"/> holds the
/// serialized DTO; <see cref="BaseSeq"/> the aggregate's server seq at last
/// inbound apply.
/// </summary>
public sealed class ClientReplica
{
    public required string Aggregate { get; set; }
    public long BaseSeq { get; set; }
    public string? Scope { get; set; }
    public required string Doc { get; set; }
    public DateTimeOffset Updated { get; set; }
}

/// <summary>A locally authored diff stack awaiting push — FIFO by <see cref="Seq"/>.</summary>
public sealed class ClientOutboxOp
{
    public long Seq { get; set; }
    public required string OpId { get; set; }
    public required string Aggregate { get; set; }
    /// <summary>The aggregate base_seq the diff was authored against.</summary>
    public long BaseSeq { get; set; }
    public string? GroupId { get; set; }
    public required string Diff { get; set; }
    public DateTimeOffset Queued { get; set; }
}

/// <summary>Single-row sync state: journal cursor + current profile.</summary>
public sealed class ClientSyncState
{
    public string Id { get; set; } = "default";
    public long CursorSeq { get; set; }
    /// <summary>Starts at 0 so the first pull always receives the profile-bump
    /// — the client learns its scope set up front instead of treating every
    /// scope as newly gained on the first real bump.</summary>
    public int ProfileVersion { get; set; }
    /// <summary>Scopes this replica currently holds, as a JSON array.</summary>
    public string Scopes { get; set; } = "[]";
    /// <summary>Held scopes whose history is not (or no longer) downloaded —
    /// a resync has been decided but its rewind not yet committed. Also marks
    /// purged scopes. JSON array; doubles as the "which scopes are behind"
    /// observability surface.</summary>
    public string UncoveredScopes { get; set; } = "[]";
    /// <summary>Contract epoch this replica's manifest is at — the journal
    /// seq of the host's contracts-manifest aggregate at last apply. Sent on
    /// pull (server restamps newer diffs as snapshots) and stamped on pushes
    /// (stale-epoch writes are refused at intake). Null = unmanaged client —
    /// stamps pass through unchecked.</summary>
    public long? ContractSeq { get; set; }
}

/// <summary>States of a queued conflict on the client.</summary>
public static class ClientConflictStates
{
    /// <summary>Server-side conflict from a push.</summary>
    public const string Conflicted = "conflicted";
    /// <summary>Inbound page op collided with a local pending diff.</summary>
    public const string InboundCollision = "inbound-collision";
    /// <summary>Pending op purged because its scope was revoked.</summary>
    public const string Revoked = "revoked";
    /// <summary>Server resolution outcome (DS5).</summary>
    public const string Resolved = "resolved";
    /// <summary>Inbound op failed to apply (corrupt base) — repair resync requested.</summary>
    public const string RepairFailed = "repair-failed";
}

/// <summary>A conflict the client must surface: both diffs verbatim.</summary>
public sealed class ClientConflict
{
    /// <summary>Monotonic store order — SQLite-safe ordering key.</summary>
    public long Seq { get; set; }
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string OpId { get; set; }
    public required string Aggregate { get; set; }
    /// <summary>The inbound op's aggregate_seq when this row records an
    /// apply failure — the poison-pill skip matches on it.</summary>
    public long? OpSeq { get; set; }
    /// <summary>Times the op requeued — queueing dedupes on OpId and counts
    /// up; past the repair bound an op is terminal and skipped on replay.</summary>
    public int Attempts { get; set; }
    public required string ClientDiff { get; set; }
    public string? ServerDiff { get; set; }
    public required string State { get; set; }
    public string? Reason { get; set; }
    /// <summary>Once resolved: theirs | ours | merge.</summary>
    public string? Outcome { get; set; }
    /// <summary>Server-side conflict record id, when known.</summary>
    public string? ServerId { get; set; }
    public DateTimeOffset Created { get; set; }
}

public static class SyncClientModelExtensions
{
    /// <summary>Adds the client sync tables to the host context's model.</summary>
    public static ModelBuilder AddSyncClient(this ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ClientReplica>(e =>
        {
            e.ToTable("client_replicas");
            e.HasKey(x => x.Aggregate);
            e.HasIndex(x => x.Scope);
        });
        modelBuilder.Entity<ClientOutboxOp>(e =>
        {
            e.ToTable("client_outbox");
            e.HasKey(x => x.Seq);
            e.Property(x => x.Seq).ValueGeneratedOnAdd();
            e.HasIndex(x => x.OpId);
            e.HasIndex(x => x.Aggregate);
        });
        modelBuilder.Entity<ClientSyncState>(e =>
        {
            e.ToTable("client_sync_state");
            e.HasKey(x => x.Id);
            // DB defaults let schema rebuilds copy old rows that lack
            // NOT NULL columns added after their store's version.
            e.Property(x => x.Scopes).HasDefaultValue("[]");
            e.Property(x => x.UncoveredScopes).HasDefaultValue("[]");
        });
        modelBuilder.Entity<ClientConflict>(e =>
        {
            e.ToTable("client_conflicts");
            e.HasKey(x => x.Seq);
            e.HasIndex(x => x.Id).IsUnique();
            e.HasIndex(x => x.OpId);
            e.HasIndex(x => x.State);
            e.Property(x => x.Attempts).HasDefaultValue(0);
        });
        return modelBuilder;
    }
}

/// <summary>Ready-made context for the per-user client store.</summary>
public class SyncClientDb(DbContextOptions options) : DbContext(options)
{
    public DbSet<ClientReplica> Replicas => Set<ClientReplica>();
    public DbSet<ClientOutboxOp> Outbox => Set<ClientOutboxOp>();
    public DbSet<ClientSyncState> State => Set<ClientSyncState>();
    public DbSet<ClientConflict> Conflicts => Set<ClientConflict>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.AddSyncClient();
}
