using Microsoft.EntityFrameworkCore;

namespace Ramphastos.Sync.EfCore;

/// <summary>Journal row kinds — capability rows are delivered ahead of data rows.</summary>
public static class SyncJournalKind
{
    public const string Data = "data";
    public const string Capability = "capability";
    /// <summary>HITL conflict-resolution marker — carries the outcome meta, no
    /// diff payload (the applied effect, if any, is a normal data row).</summary>
    public const string Resolution = "resolution";
}

/// <summary>
/// One row of the append-only per-tenant sync journal. <see cref="Seq"/> is the
/// global ordering; <see cref="AggregateSeq"/> versions a single aggregate.
/// <see cref="Diff"/> holds a serialized PatchOp[] against the aggregate's
/// projected DTO.
/// </summary>
public sealed class SyncJournalEntry
{
    public long Seq { get; set; }
    public required string Tenant { get; set; }
    /// <summary>Type-scoped aggregate identity, e.g. "wo/9f3e".</summary>
    public required string Aggregate { get; set; }
    public long AggregateSeq { get; set; }
    /// <summary><see cref="SyncJournalKind"/> — data or capability.</summary>
    public string Kind { get; set; } = SyncJournalKind.Data;
    /// <summary>Scope tag for delivery-time profile filtering; null = all profiles.</summary>
    public string? Scope { get; set; }
    /// <summary>Client op id for push idempotency; null for server-side capture.</summary>
    public string? OpId { get; set; }
    /// <summary>Atomic group marker — ops sharing it apply all-or-nothing.</summary>
    public string? GroupId { get; set; }
    public required string Diff { get; set; }
    /// <summary>Aggregate delete — a tombstone, not a payload diff.</summary>
    public bool Tombstone { get; set; }
    public string? OpMeta { get; set; }
    /// <summary>Contract epoch stamp: the host contract manifest's journal
    /// seq when this row was written — lets a pull tell "diff shaped for a
    /// contract you know" from "diff written against a newer manifest".
    /// Null on hosts without contract epochs and on pre-stamp history.</summary>
    public long? ContractSeq { get; set; }
    public DateTimeOffset Created { get; set; }
    /// <summary>Set by <see cref="SyncJournalInterceptor"/> on rows it staged —
    /// lets a retried SaveChanges drop its previous attempt's rows without
    /// touching journal entries the host added itself.</summary>
    internal bool InterceptorStaged { get; set; }
}

public static class SyncJournalModelExtensions
{
    /// <summary>Adds the <c>sync_journal</c> table to the host context's model.</summary>
    public static ModelBuilder AddSyncJournal(this ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SyncJournalEntry>(e =>
        {
            e.ToTable("sync_journal");
            e.HasKey(x => x.Seq);
            e.Property(x => x.Seq).ValueGeneratedOnAdd();
            e.Property(x => x.Tenant).IsRequired();
            e.Property(x => x.Aggregate).IsRequired();
            e.Property(x => x.Diff).IsRequired();
            // Unique: replay order is defined by AggregateSeq — two writers
            // racing the same aggregate must not journal the same seq twice.
            // The loser fails at commit; retrying the unit of work re-seeds.
            e.HasIndex(x => new { x.Tenant, x.Aggregate, x.AggregateSeq }).IsUnique();
            e.HasIndex(x => new { x.Tenant, x.Seq });
            e.HasIndex(x => x.OpId);
        });
        return modelBuilder;
    }
}
