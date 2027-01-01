using System.Text.Json.Nodes;

namespace Ramphastos.Sync.Server;

/// <summary>
/// Host hook for epoch-transition delivery: when a pull restamps journal
/// history as an <c>add ""</c> snapshot, the replayed doc passes through here
/// so the host can normalize it to the manifest's canonical shape at
/// <paramref name="docSeq"/> (e.g. fill fields introduced since the oldest
/// folded row was written). Optional — without a migrator the snapshot
/// carries the doc exactly as the journal replays it.
/// </summary>
public interface IContractMigrator
{
    /// <param name="aggregate">"kind/id" of the materialized aggregate.</param>
    /// <param name="doc">The doc replayed from the journal through the folded
    /// rows — shapes of every written epoch mixed in.</param>
    /// <param name="docSeq">The contract stamp of the newest folded row —
    /// the epoch the snapshot claims.</param>
    JsonObject Migrate(string aggregate, JsonObject doc, long docSeq);
}
