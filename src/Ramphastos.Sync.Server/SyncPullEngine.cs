using System.Text.Json;
using System.Text.Json.Nodes;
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
    SyncJournalStore store, ISyncIdentity identity, ISyncProfileProvider profiles)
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

        var capability = page.Where(r => r.Kind == SyncJournalKind.Capability)
            .Select(ToCapabilityOp)
            // Security: expired grants never deliver; device-bound grants reach
            // only the device they were issued to.
            .Where(c => Deliverable(c, pull.Device))
            .ToList();
        if (profile.Version != pull.Profile)
            capability.Insert(0, new CapabilityOp
            {
                Op = CapabilityOpKind.ProfileBump,
                Scope = "profile",
                Meta = new JsonObject
                {
                    ["version"] = profile.Version,
                    ["scopes"] = new JsonArray(profile.Scopes.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray()),
                },
            });

        var ops = page.Where(r => r.Kind is SyncJournalKind.Data or SyncJournalKind.Resolution
                && profile.Sees(r.Scope))
            .Select(r => new PageOp
            {
                Agg = r.Aggregate,
                Seq = r.AggregateSeq,
                Diff = SyncJournalStore.DeserializeDiff(r).ToList(),
                Scope = r.Scope,
                Resolution = r.Kind == SyncJournalKind.Resolution
                    ? JsonSerializer.Deserialize<SyncResolution>(r.OpMeta ?? "{}",
                        SyncMessageSerializer.Options)
                    : null,
            }).ToList();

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
