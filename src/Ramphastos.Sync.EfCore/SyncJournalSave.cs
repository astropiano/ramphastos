using Microsoft.EntityFrameworkCore;

namespace Ramphastos.Sync.EfCore;

/// <summary>
/// SaveChanges helpers for hosts whose unit of work journals through
/// <see cref="SyncJournalInterceptor"/>.
/// </summary>
public static class SyncJournalSave
{
    /// <summary>
    /// SaveChanges that retries the unit of work when two writers raced the
    /// same aggregate's journal seq: the unique
    /// (tenant, aggregate, aggregate_seq) index rejects the loser at commit —
    /// a retry re-seeds from the committed maxima and lands cleanly. Hosts
    /// with concurrent writes to one aggregate should prefer this over plain
    /// SaveChangesAsync (or their own execution strategy wrapping it).
    /// </summary>
    /// <param name="db">The host context.</param>
    /// <param name="maxAttempts">Bounded retries — each replays the full unit
    /// of work, staged journal rows included.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<int> SaveChangesWithSyncRetryAsync(this DbContext db,
        int maxAttempts = 5, CancellationToken ct = default)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException e)
                when (attempt < maxAttempts && IsJournalSeqConflict(e))
            {
            }
        }
    }

    /// <summary>Provider-agnostic sniff: a unique-constraint failure naming
    /// the sync_journal table (SQLite "UNIQUE constraint failed", Npgsql
    /// 23505, SqlServer 2601/2627). Typed provider fields are checked by
    /// reflection first — message text can be localized.</summary>
    private static bool IsJournalSeqConflict(DbUpdateException e)
    {
        for (Exception? x = e; x is not null; x = x.InnerException)
        {
            var msg = x.Message;
            if (!msg.Contains("sync_journal")) continue;
            var type = x.GetType();
            if (type.GetProperty("SqlState")?.GetValue(x) is "23505") return true;
            if (type.GetProperty("Number")?.GetValue(x) is int n && n is 2601 or 2627)
                return true;
            if (msg.Contains("unique", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("duplicate", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("23505") || msg.Contains("2601") || msg.Contains("2627"))
                return true;
        }
        return false;
    }
}
