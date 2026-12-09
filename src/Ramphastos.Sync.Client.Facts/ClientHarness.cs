using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Ramphastos.Sync.Protocol;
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
        Action<DbContextOptionsBuilder> clientConfigure)
    {
        var server = ServerHost.Create(serverConfigure);
        var scope = server.Scope();

        var options = new DbContextOptionsBuilder<SyncClientDb>();
        clientConfigure(options);
        var clientDb = new SyncClientDb(options.Options);
        clientDb.Database.EnsureCreated();

        var store = new EfSyncStore(clientDb);
        var client = new SyncClient(store, new LoopbackTransport(scope))
        {
            Device = "dev-1",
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
