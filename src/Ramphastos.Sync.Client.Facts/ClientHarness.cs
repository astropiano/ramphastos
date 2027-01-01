using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Ramphastos.Sync.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Ramphastos.Sync.Server.Facts;

namespace Ramphastos.Sync.Client.Facts;

/// <summary>In-process transport: the client talks to the real server engines.</summary>
public sealed class LoopbackTransport(ServerScope server) : ISyncTransport
{
    public Task<SyncPageMessage> PullAsync(SyncPullMessage pull, CancellationToken ct = default) =>
        server.Pull.PullAsync(pull, ct);

    public Task<SyncResultMessage> PushAsync(SyncPushMessage push, CancellationToken ct = default) =>
        server.Intake.PushAsync(push, ct);
}

/// <summary>Full-stack harness: Sync.Server scope + SyncClient on its own store.</summary>
public sealed class ClientHarness : IAsyncDisposable
{
    private ClientHarness(ServerHost server, ServerScope scope,
        SyncClientDb clientDb, EfSyncStore store, SyncClient client)
    {
        Server = server;
        S = scope;
        ClientDb = clientDb;
        Store = store;
        Client = client;
    }

    public ServerHost Server { get; }
    /// <summary>Server-side scope (tenant t1).</summary>
    public ServerScope S { get; }
    public SyncClientDb ClientDb { get; }
    public EfSyncStore Store { get; }
    public SyncClient Client { get; }

    public static ClientHarness Create(
        Action<DbContextOptionsBuilder> serverConfigure,
        Action<DbContextOptionsBuilder> clientConfigure,
        string? contractManifest = null,
        Action<IServiceCollection>? serverServices = null)
    {
        var server = ServerHost.Create(serverConfigure, serverServices);
        var scope = server.Scope();

        var options = new DbContextOptionsBuilder<SyncClientDb>();
        clientConfigure(options);
        var clientDb = new SyncClientDb(options.Options);
        SyncClientSchema.EnsureAsync(clientDb).GetAwaiter().GetResult();

        var store = new EfSyncStore(clientDb);
        var client = new SyncClient(store, new LoopbackTransport(scope))
        {
            Device = "dev-1",
            ContractManifest = contractManifest,
        };
        return new ClientHarness(server, scope, clientDb, store, client);
    }

    /// <summary>Seed the server journal through EF capture.</summary>
    public async Task<WorkOrder> SeedServer(string title = "wo", string? dept = null)
    {
        var wo = new WorkOrder { Title = title, Dept = dept };
        S.Db.Orders.Add(wo);
        await S.Db.SaveChangesAsync();
        return wo;
    }

    public Task<JsonObject> ServerReplay(string aggregate) =>
        S.Store.ReplayAsync("t1", aggregate);

    public async ValueTask DisposeAsync()
    {
        await ClientDb.DisposeAsync();
        await S.DisposeAsync();
        await Server.DisposeAsync();
    }
}

/// <summary>Store wrapper that dies on the Nth cursor write — simulates a
/// kill between the page-commit's two store writes.</summary>
public sealed class FaultingStore(ISyncStore inner) : ISyncStore
{
    /// <summary>1-based cursor write that throws; -1 disables.</summary>
    public int KillOnCursorWrite { get; set; } = -1;
    private int _cursorWrites;

    private void GuardCursorWrite()
    {
        if (++_cursorWrites == KillOnCursorWrite)
            throw new InvalidOperationException("simulated kill mid-commit");
    }

    public Task<ClientReplica?> GetReplicaAsync(string aggregate, CancellationToken ct = default) =>
        inner.GetReplicaAsync(aggregate, ct);
    public Task<List<ClientReplica>> GetReplicasAsync(CancellationToken ct = default) =>
        inner.GetReplicasAsync(ct);
    public Task PutReplicaAsync(ClientReplica replica, CancellationToken ct = default) =>
        inner.PutReplicaAsync(replica, ct);
    public Task DeleteReplicaAsync(string aggregate, CancellationToken ct = default) =>
        inner.DeleteReplicaAsync(aggregate, ct);
    public Task<ClientOutboxOp> EnqueueAsync(ClientOutboxOp op, CancellationToken ct = default) =>
        inner.EnqueueAsync(op, ct);
    public Task<List<ClientOutboxOp>> OutboxAsync(CancellationToken ct = default) =>
        inner.OutboxAsync(ct);
    public Task RemoveFromOutboxAsync(string opId, CancellationToken ct = default) =>
        inner.RemoveFromOutboxAsync(opId, ct);
    public Task<long> GetCursorAsync(CancellationToken ct = default) =>
        inner.GetCursorAsync(ct);
    public Task SetCursorAsync(long seq, int profileVersion, CancellationToken ct = default)
    { GuardCursorWrite(); return inner.SetCursorAsync(seq, profileVersion, ct); }
    public Task ResyncFromAsync(long seq, IEnumerable<string>? resynced = null,
        CancellationToken ct = default)
    { GuardCursorWrite(); return inner.ResyncFromAsync(seq, resynced, ct); }
    public Task<HashSet<string>> GetUncoveredScopesAsync(CancellationToken ct = default) =>
        inner.GetUncoveredScopesAsync(ct);
    public Task MarkUncoveredAsync(IEnumerable<string> scopes, CancellationToken ct = default) =>
        inner.MarkUncoveredAsync(scopes, ct);
    public Task<(int Version, HashSet<string> Scopes)> GetProfileAsync(CancellationToken ct = default) =>
        inner.GetProfileAsync(ct);
    public Task SetProfileAsync(int version, IEnumerable<string> scopes, CancellationToken ct = default) =>
        inner.SetProfileAsync(version, scopes, ct);
    public Task<long?> GetContractSeqAsync(CancellationToken ct = default) =>
        inner.GetContractSeqAsync(ct);
    public Task SetContractSeqAsync(long seq, CancellationToken ct = default) =>
        inner.SetContractSeqAsync(seq, ct);
    public Task<ClientConflict> AddConflictAsync(ClientConflict conflict, CancellationToken ct = default) =>
        inner.AddConflictAsync(conflict, ct);
    public Task<List<ClientConflict>> GetConflictsAsync(CancellationToken ct = default) =>
        inner.GetConflictsAsync(ct);
    public Task<bool> ResolveConflictAsync(string opId, string outcome, string? reason,
        string? serverId, CancellationToken ct = default) =>
        inner.ResolveConflictAsync(opId, outcome, reason, serverId, ct);
}
