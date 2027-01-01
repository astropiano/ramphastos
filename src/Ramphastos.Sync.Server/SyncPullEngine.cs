using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Ramphastos.Patch;
using Ramphastos.Sync.EfCore;
using Ramphastos.Sync.Protocol;

namespace Ramphastos.Sync.Server;

/// <summary>
/// Pull: journal rows after the client's cursor, filtered against the CURRENT
/// profile at delivery time — rights revoked mid-disconnect shrink the page.
/// Capability rows always precede data ops; the cursor advances past scanned
/// rows including filtered-out ones.
/// </summary>
public sealed class SyncPullEngine(
    SyncJournalStore store, ISyncIdentity identity, ISyncProfileProvider profiles,
    IContractMigrator? migrator = null)
{
    private const int DefaultOps = 500;

    /// <summary>Deliver one page: rows after <paramref name="pull"/>'s cursor,
    /// scope-filtered at delivery time, cursor advanced, capability ops first.</summary>
    public async Task<SyncPageMessage> PullAsync(SyncPullMessage pull, CancellationToken ct = default)
    {
        var profile = await profiles.ResolveAsync(identity, pull.Profile, ct);
        var limit = pull.Limits?.Ops ?? DefaultOps;
        var scanned = await store.PageAsync(identity.Tenant, pull.Cursor, limit + 1, ct);
        var last = scanned.Count <= limit;
        var page = scanned.Take(limit).ToList();

        // Terminal-rights delivery: within a page — and across the journal —
        // only the latest capability op per (scope, device-binding) carries
        // meaning. A revoke superseded by a later grant is stale history;
        // delivering it would purge replicas a resync just rebuilt.
        var capability = await TerminalCapabilityAsync(page, pull.Device, ct);

        // Resync points: a (re)gained scope needs its full history — revoke
        // purges the local base, so one seq before the scope's first data row
        // is the rewind floor the client's cursor drops to.
        var bumpScopes = profile.Version != pull.Profile
            ? profile.Scopes : (IReadOnlySet<string>)new HashSet<string>();
        var resync = await ResyncPointsAsync(capability, bumpScopes, ct);
        for (var i = 0; i < capability.Count; i++)
        {
            var grant = capability[i];
            if (grant.Op != CapabilityOpKind.Grant
                || !resync.TryGetValue(grant.Scope, out var from)
                || grant.Meta is not (null or JsonObject)) continue;
            var meta = grant.Meta as JsonObject ?? [];
            meta["from_seq"] = from;
            capability[i] = grant with { Meta = meta };
        }

        if (profile.Version != pull.Profile)
        {
            var meta = new JsonObject
            {
                ["version"] = profile.Version,
                ["scopes"] = new JsonArray(profile.Scopes.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray()),
            };
            var scoped = resync.Where(kv => profile.Scopes.Contains(kv.Key)).ToList();
            if (scoped.Count > 0)
                meta["resync"] = new JsonObject(scoped.Select(kv =>
                    new KeyValuePair<string, JsonNode?>(kv.Key, JsonValue.Create(kv.Value))));
            capability.Insert(0, new CapabilityOp
            {
                Op = CapabilityOpKind.ProfileBump,
                Scope = "profile",
                Meta = meta,
            });
        }

        // Client-requested repairs: emit a resync floor per requested scope
        // the profile may see — the client replays the scope whole below its
        // cursor, rebuilding a corrupt replica base.
        if (pull.Resync is { Count: > 0 })
        {
            var repair = await ResyncPointsAsync([],
                pull.Resync.Where(profile.Sees).ToHashSet(), ct);
            foreach (var (scope, floor) in repair)
                capability.Insert(0, new CapabilityOp
                {
                    Op = CapabilityOpKind.Resync,
                    Scope = scope,
                    Meta = new JsonObject { ["from_seq"] = floor },
                });
        }

        // Contract epochs: a data row stamped newer than the client's
        // manifest seq is not safely diff-deliverable — fold the aggregate's
        // in-page rows into a restamped add "" snapshot (doc-level migration,
        // never diffs — same shape as the scope-transition machinery).
        var restamp = new Dictionary<string, SyncJournalEntry>();
        foreach (var r in page)
            if (r.Kind == SyncJournalKind.Data && profile.Sees(r.Scope)
                && pull.ContractSeq is not null && r.ContractSeq is { } cs
                && cs > pull.ContractSeq)
                restamp[r.Aggregate] = r;
        var snapshots = new Dictionary<string, JsonObject>();
        foreach (var (agg, newest) in restamp)
        {
            var doc = await store.ReplayAsync(
                identity.Tenant, agg, newest.AggregateSeq, ct);
            snapshots[agg] = migrator?.Migrate(agg, doc, newest.ContractSeq!.Value)
                ?? doc;
        }

        var ops = new List<PageOp>();
        foreach (var r in page)
        {
            if (r.Kind is not (SyncJournalKind.Data or SyncJournalKind.Resolution)
                || !profile.Sees(r.Scope))
                continue;
            if (r.Kind == SyncJournalKind.Data
                && restamp.TryGetValue(r.Aggregate, out var folded))
            {
                // Every in-page row for the aggregate folds into one snapshot
                // positioned at the last — earlier rows' diffs are inside it,
                // row ordering keeps the seq monotonic for the client's apply.
                if (r.AggregateSeq != folded.AggregateSeq) continue;
                ops.Add(new PageOp
                {
                    Agg = r.Aggregate,
                    Seq = r.AggregateSeq,
                    Diff = [new PatchOp { Op = PatchOp.Add, Path = "",
                        Value = snapshots[r.Aggregate] }],
                    Scope = r.Scope,
                    ContractSeq = r.ContractSeq,
                });
                continue;
            }
            ops.Add(new PageOp
            {
                Agg = r.Aggregate,
                Seq = r.AggregateSeq,
                Diff = SyncJournalStore.DeserializeDiff(r).ToList(),
                Scope = r.Scope,
                ContractSeq = r.ContractSeq,
                Resolution = r.Kind == SyncJournalKind.Resolution
                    ? JsonSerializer.Deserialize<SyncResolution>(r.OpMeta ?? "{}",
                        SyncMessageSerializer.Options)
                    : null,
            });
        }

        var to = page.Count > 0 ? page[^1].Seq : pull.Cursor;
        await store.AdvanceCursorAsync(identity.Tenant, identity.User, pull.Device,
            profile.Version, to, ct);
        await store.Db.SaveChangesAsync(ct);

        return new SyncPageMessage
        {
            Profile = profile.Version,
            From = pull.Cursor,
            To = to,
            Last = last,
            Capability = capability,
            Ops = ops,
        };
    }

    /// <summary>Capability rows of the page, collapsed to the journal's
    /// terminal op per (scope, device-binding), then delivery-filtered.
    /// Superseded ops — a revoke a later grant undid — are stale history and
    /// never deliver, on first scan or on resync replays alike.</summary>
    private async Task<List<CapabilityOp>> TerminalCapabilityAsync(
        List<SyncJournalEntry> page, string device, CancellationToken ct)
    {
        var rows = page.Where(r => r.Kind == SyncJournalKind.Capability).ToList();
        if (rows.Count == 0) return [];
        var scopes = rows.Select(r => r.Scope ?? "").ToHashSet();
        var history = await store.Journal
            .Where(j => j.Tenant == identity.Tenant
                && j.Kind == SyncJournalKind.Capability && scopes.Contains(j.Scope!))
            .ToListAsync(ct);
        var latest = history
            .GroupBy(j => (j.Scope ?? "", Binding(j)))
            .ToDictionary(g => g.Key, g => g.Max(x => x.Seq));
        return rows
            .Where(r => r.Seq == latest[(r.Scope ?? "", Binding(r))])
            .Select(ToCapabilityOp)
            // Security: expired grants never deliver; device-bound grants reach
            // only the device they were issued to.
            .Where(c => Deliverable(c, device))
            .ToList();

        static string Binding(SyncJournalEntry row) =>
            ToCapabilityOp(row).Meta?["device"]?.GetValue<string>() ?? "";
    }

    /// <summary>One seq before each scope's first data row — the cursor floor
    /// for a (re)gained scope. Purge-on-revoke drops the local base, so the
    /// resync must replay the scope's whole history, not just rows since the
    /// grant.</summary>
    private async Task<IReadOnlyDictionary<string, long>> ResyncPointsAsync(
        List<CapabilityOp> capability, IReadOnlySet<string> profileScopes,
        CancellationToken ct)
    {
        var scopes = capability.Where(c => c.Op == CapabilityOpKind.Grant)
            .Select(c => c.Scope).Concat(profileScopes).ToHashSet();
        if (scopes.Count == 0) return new Dictionary<string, long>();
        return await store.Journal
            .Where(j => j.Tenant == identity.Tenant && j.Kind == SyncJournalKind.Data
                && j.Scope != null && scopes.Contains(j.Scope))
            .GroupBy(j => j.Scope!)
            .ToDictionaryAsync(g => g.Key, g => g.Min(x => x.Seq) - 1, ct);
    }

    /// <summary>Grant enforcement: <c>meta.expires</c> bounds validity,
    /// <c>meta.device</c> binds the op to one device.</summary>
    private static bool Deliverable(CapabilityOp cap, string device)
    {
        if (cap.Meta?["expires"] is { } e &&
            e.GetValue<DateTimeOffset>() <= DateTimeOffset.UtcNow)
            return false;
        if (cap.Meta?["device"] is { } d && d.GetValue<string>() != device)
            return false;
        return true;
    }

    private static CapabilityOp ToCapabilityOp(SyncJournalEntry row) =>
        JsonSerializer.Deserialize<CapabilityOp>(row.OpMeta ?? "{}", SyncMessageSerializer.Options)
        ?? new CapabilityOp { Op = "unknown", Scope = row.Scope ?? "" };
}
