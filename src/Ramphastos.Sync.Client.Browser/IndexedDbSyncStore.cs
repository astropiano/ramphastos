using System.Runtime.InteropServices.JavaScript;
using System.Text.Json;
using Ramphastos.Sync.Protocol;

namespace Ramphastos.Sync.Client.Browser;

/// <summary>
/// Thin marshalling layer over the JS module in
/// <c>ramphastos-sync-client/src/idb.ts</c>. Entities cross the boundary as
/// JSON strings — no JSObject pinning. The module is loaded by the host via
/// <c>JSHost.ImportAsync("idb", "/idb.js")</c> (or the bundled equivalent).
/// </summary>
internal static partial class Idb
{
    internal const string Module = "idb";

    [JSImport("idb.get", Module)]
    internal static partial Task<string?> Get(string store, string key);

    [JSImport("idb.getAll", Module)]
    internal static partial Task<string> GetAll(string store);

    /// <summary>Put a JSON entity whose key is the store's keyPath. Returns
    /// the assigned key as a string — auto-increment stores get a numeric
    /// key, keyPath stores (replicas, state) get a string key.</summary>
    [JSImport("idb.put", Module)]
    internal static partial Task<string> Put(string store, string json);

    [JSImport("idb.del", Module)]
    internal static partial Task Delete(string store, string key);

    /// <summary>Delete every record whose index equals key.</summary>
    [JSImport("idb.delByIndex", Module)]
    internal static partial Task DeleteByIndex(string store, string index, string key);

    [JSImport("idb.byIndex", Module)]
    internal static partial Task<string> ByIndex(string store, string index, string key);
}

/// <summary>
/// <see cref="ISyncStore"/> over IndexedDB — the browser-native store for the
/// WASM client build. Same four tables as <c>AddSyncClient()</c>, mapped to
/// object stores: replicas (keyPath aggregate), outbox (auto seq + opId index),
/// state (keyPath id), conflicts (auto seq + opId index).
/// </summary>
public sealed class IndexedDbSyncStore : ISyncStore
{
    private const string Replicas = "replicas";
    private const string Outbox = "outbox";
    private const string State = "state";
    private const string Conflicts = "conflicts";

    public async Task<ClientReplica?> GetReplicaAsync(string aggregate,
        CancellationToken ct = default) =>
        From<ClientReplica>(await Idb.Get(Replicas, aggregate));

    public async Task<List<ClientReplica>> GetReplicasAsync(
        CancellationToken ct = default) =>
        (await All<ClientReplica>(Replicas))
            .OrderBy(r => r.Aggregate, StringComparer.Ordinal).ToList();

    public async Task PutReplicaAsync(ClientReplica replica, CancellationToken ct = default)
    {
        replica.Updated = DateTimeOffset.UtcNow;
        await Idb.Put(Replicas, Ser(replica));
    }

    public Task DeleteReplicaAsync(string aggregate, CancellationToken ct = default) =>
        Idb.Delete(Replicas, aggregate);

    public async Task<ClientOutboxOp> EnqueueAsync(ClientOutboxOp op,
        CancellationToken ct = default)
    {
        op.Queued = DateTimeOffset.UtcNow;
        op.Seq = long.Parse(await Idb.Put(Outbox, Ser(op)));
        return op;
    }

    public async Task<List<ClientOutboxOp>> OutboxAsync(CancellationToken ct = default) =>
        [.. (await All<ClientOutboxOp>(Outbox)).OrderBy(o => o.Seq)];

    public Task RemoveFromOutboxAsync(string opId, CancellationToken ct = default) =>
        Idb.DeleteByIndex(Outbox, "opId", opId);

    public async Task<long> GetCursorAsync(CancellationToken ct = default) =>
        (await GetStateAsync()).CursorSeq;

    public async Task SetCursorAsync(long seq, int profileVersion,
        CancellationToken ct = default)
    {
        var state = await GetStateAsync();
        if (seq > state.CursorSeq) state.CursorSeq = seq;
        state.ProfileVersion = profileVersion;
        await Idb.Put(State, Ser(state));
    }

    public async Task ResyncFromAsync(long seq, IEnumerable<string>? resynced = null,
        CancellationToken ct = default)
    {
        var state = await GetStateAsync();
        if (seq < state.CursorSeq) state.CursorSeq = seq;
        if (resynced is not null)
        {
            var uncovered = Uncovered(state);
            uncovered.ExceptWith(resynced);
            state.UncoveredScopes = JsonSerializer.Serialize(uncovered.OrderBy(s => s));
        }
        await Idb.Put(State, Ser(state));
    }

    public async Task<HashSet<string>> GetUncoveredScopesAsync(
        CancellationToken ct = default) => Uncovered(await GetStateAsync());

    public async Task MarkUncoveredAsync(IEnumerable<string> scopes,
        CancellationToken ct = default)
    {
        var state = await GetStateAsync();
        var uncovered = Uncovered(state);
        uncovered.UnionWith(scopes);
        state.UncoveredScopes = JsonSerializer.Serialize(uncovered.OrderBy(s => s));
        await Idb.Put(State, Ser(state));
    }

    private static HashSet<string> Uncovered(ClientSyncState state) =>
        [.. JsonSerializer.Deserialize<string[]>(state.UncoveredScopes) ?? []];

    public async Task<(int Version, HashSet<string> Scopes)> GetProfileAsync(
        CancellationToken ct = default)
    {
        var state = await GetStateAsync();
        return (state.ProfileVersion,
            [.. JsonSerializer.Deserialize<string[]>(state.Scopes) ?? []]);
    }

    public async Task SetProfileAsync(int version, IEnumerable<string> scopes,
        CancellationToken ct = default)
    {
        var state = await GetStateAsync();
        state.ProfileVersion = version;
        state.Scopes = JsonSerializer.Serialize(scopes.OrderBy(s => s));
        await Idb.Put(State, Ser(state));
    }

    public async Task<long?> GetContractSeqAsync(CancellationToken ct = default) =>
        (await GetStateAsync()).ContractSeq;

    public async Task SetContractSeqAsync(long seq, CancellationToken ct = default)
    {
        var state = await GetStateAsync();
        if (state.ContractSeq is { } cur && cur >= seq) return;
        state.ContractSeq = seq;
        await Idb.Put(State, Ser(state));
    }

    public async Task<ClientConflict> AddConflictAsync(ClientConflict conflict, CancellationToken ct = default)
    {
        // One row per op — a requeue bumps the attempt count instead of
        // appending a duplicate (the opId index makes the lookup cheap).
        var rows = JsonSerializer.Deserialize<List<ClientConflict>>(
            await Idb.ByIndex(Conflicts, "opId", conflict.OpId), JsonOpts) ?? [];
        var existing = rows.OrderByDescending(c => c.Seq).FirstOrDefault();
        if (existing is null)
        {
            conflict.Created = DateTimeOffset.UtcNow;
            if (conflict.Attempts == 0) conflict.Attempts = 1;
            conflict.Seq = long.Parse(await Idb.Put(Conflicts, Ser(conflict)));
            return conflict;
        }
        existing.Attempts++;
        existing.State = conflict.State;
        existing.OpSeq = conflict.OpSeq ?? existing.OpSeq;
        existing.ClientDiff = conflict.ClientDiff;
        existing.ServerDiff = conflict.ServerDiff ?? existing.ServerDiff;
        existing.Reason = conflict.Reason;
        existing.Outcome = conflict.Outcome;
        await Idb.Put(Conflicts, Ser(existing));
        return existing;
    }

    public async Task<List<ClientConflict>> GetConflictsAsync(
        CancellationToken ct = default) =>
        [.. (await All<ClientConflict>(Conflicts)).OrderByDescending(c => c.Seq)];

    public async Task<bool> ResolveConflictAsync(string opId, string outcome,
        string? reason, string? serverId, CancellationToken ct = default)
    {
        var rows = JsonSerializer.Deserialize<List<ClientConflict>>(
            await Idb.ByIndex(Conflicts, "opId", opId), JsonOpts) ?? [];
        var entry = rows.OrderByDescending(c => c.Seq).FirstOrDefault();
        if (entry is null) return false;
        entry.State = ClientConflictStates.Resolved;
        entry.Outcome = outcome;
        entry.Reason = reason;
        entry.ServerId = serverId ?? entry.ServerId;
        await Idb.Put(Conflicts, Ser(entry));
        return true;
    }

    private async Task<ClientSyncState> GetStateAsync()
    {
        var state = From<ClientSyncState>(await Idb.Get(State, "default"));
        if (state is null)
        {
            state = new ClientSyncState();
            await Idb.Put(State, Ser(state));
        }
        return state;
    }

    private static async Task<List<T>> All<T>(string store) =>
        JsonSerializer.Deserialize<List<T>>(await Idb.GetAll(store), JsonOpts) ?? [];

    private static T? From<T>(string? json) =>
        json is null ? default : JsonSerializer.Deserialize<T>(json, JsonOpts);

    private static string Ser<T>(T value) => JsonSerializer.Serialize(value, JsonOpts);

    // PascalCase ↔ camelCase: the store schema mirrors the .NET records but
    // travels as camelCase JSON (same convention as the wire serializer).
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };
}
